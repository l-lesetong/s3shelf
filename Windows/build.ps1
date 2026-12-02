[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [string]$Output = (Join-Path (Split-Path $PSScriptRoot -Parent) 'outputs'),
    [string]$MakeNSIS = 'makensis'
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'S3Shelf/S3Shelf.csproj'
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$null = New-Item -ItemType Directory -Path $Output -Force
$buildTime = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8))
$buildTimestamp = $buildTime.ToString('yyyyMMdd-HHmmss-fff', [Globalization.CultureInfo]::InvariantCulture) + '+0800'
if ($Version) {
    $artifactId = $Version
} else {
    $projectXml = [xml](Get-Content -LiteralPath $project -Raw)
    $Version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    $artifactId = $buildTimestamp
}

$msbuild = Get-Command msbuild -ErrorAction SilentlyContinue
$prefix = @()
if (-not $msbuild) {
    $msbuild = Get-Command dotnet
    $prefix = @('msbuild')
}
& $msbuild @prefix $project -restore -t:Build -p:Configuration=Release -p:RestoreLockedMode=true "-p:Version=$Version" -v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE." }

$release = Join-Path $PSScriptRoot 'S3Shelf/bin/Release/net48'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('s3shelf-' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $scratch 's3Shelf'
$null = New-Item -ItemType Directory -Path $payload
try {
    Copy-Item -LiteralPath @((Join-Path $release 's3Shelf.exe'), (Join-Path $release 's3Shelf.exe.config')) -Destination $payload
    $assets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'S3Shelf/obj/project.assets.json') -Raw | ConvertFrom-Json
    $packageEntries = $assets.targets.'.NETFramework,Version=v4.8'.PSObject.Properties | Sort-Object Name
    $notices = Join-Path $payload 'ThirdPartyNotices.txt'
    Set-Content -LiteralPath $notices -Value 's3Shelf includes the following NuGet packages.' -Encoding UTF8
    Add-Content -LiteralPath $notices -Value $packageEntries.Name -Encoding UTF8
    foreach ($name in @('AWS-LICENSE.txt', 'AWS-NOTICE.txt', 'Microsoft-LICENSE.txt')) {
        Add-Content -LiteralPath $notices -Value "`n$name`n" -Encoding UTF8
        Get-Content -LiteralPath (Join-Path $PSScriptRoot "S3Shelf/ThirdParty/$name") -Raw | Add-Content -LiteralPath $notices -Encoding UTF8
    }
    $seenNotices = @{}
    foreach ($package in $packageEntries) {
        $packagePath = $assets.libraries.PSObject.Properties[$package.Name].Value.path
        $packageDirectory = $assets.packageFolders.PSObject.Properties.Name | ForEach-Object { Join-Path $_ $packagePath } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (-not $packageDirectory) { throw "Unable to locate NuGet package $($package.Name)." }
        foreach ($asset in $package.Value.runtime.PSObject.Properties) {
            if ($asset.Name -like '*.dll') {
                $binary = Join-Path $release (Split-Path $asset.Name -Leaf)
                Copy-Item -LiteralPath $binary -Destination $payload
            }
        }
        foreach ($notice in Get-ChildItem -LiteralPath $packageDirectory -File | Where-Object { $_.Name -match '^(license|notice|third-party-notices)(\.|$)' }) {
            $hash = (Get-FileHash -LiteralPath $notice.FullName).Hash
            if ($seenNotices.ContainsKey($hash)) { continue }
            $seenNotices[$hash] = $true
            Add-Content -LiteralPath $notices -Value "`n$($package.Name) / $($notice.Name)`n" -Encoding UTF8
            Get-Content -LiteralPath $notice.FullName -Raw | Add-Content -LiteralPath $notices -Encoding UTF8
        }
    }
    $go = (Get-Command go -ErrorAction Stop).Source
    $git = (Get-Command git -ErrorAction Stop).Source
    $engine = Join-Path (Split-Path $PSScriptRoot -Parent) 'Tools/rclone-s3'
    $source = Join-Path $scratch 'rclone-source'
    $moduleFile = Join-Path $scratch 'rclone-build.mod'
    $savedGoEnvironment = @{}
    foreach ($variable in @('GOWORK', 'GOOS', 'GOARCH', 'CGO_ENABLED')) {
        $savedGoEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable)
    }
    Push-Location $engine
    try {
        $env:GOWORK = 'off'
        $env:GOOS = 'windows'
        $env:CGO_ENABLED = '0'
        & $go mod download github.com/rclone/rclone
        if ($LASTEXITCODE -ne 0) { throw 'Could not download rclone source.' }
        $module = & $go list -mod=readonly -m -f '{{.Dir}}' github.com/rclone/rclone
        if ($LASTEXITCODE -ne 0) { throw 'Could not find rclone source.' }
        Copy-Item -LiteralPath $module -Destination $source -Recurse
        # Go caches modules read-only. The copied Linux/macOS directories also need write access for git apply.
        if ([Environment]::OSVersion.Platform -eq 'Win32NT') { & attrib -R (Join-Path $source '*') /S /D }
        else { & chmod -R u+w $source }
        & $git -C $source apply (Join-Path $engine 'v2sign.patch') (Join-Path $engine 'stream-copy.patch')
        if ($LASTEXITCODE -ne 0) { throw 'Could not apply s3Shelf rclone changes.' }
        Copy-Item -Path (Join-Path $engine 'overlay/*') -Destination $source -Recurse -Force
        Copy-Item -LiteralPath (Join-Path $engine 'go.mod') -Destination $moduleFile
        Copy-Item -LiteralPath (Join-Path $engine 'go.sum') -Destination (Join-Path $scratch 'rclone-build.sum')
        & $go mod edit -modfile $moduleFile -replace "github.com/rclone/rclone=$source"
        if ($LASTEXITCODE -ne 0) { throw 'Could not configure rclone dependency.' }
        $modules = foreach ($arch in @('amd64', '386')) {
            $env:GOARCH = $arch
            & $go build -mod=readonly -modfile $moduleFile -trimpath '-ldflags=-s -w -X github.com/rclone/rclone/fs.VersionSuffix=s3shelf' -o (Join-Path $payload "rclone-s3-$arch.exe") .
            if ($LASTEXITCODE -ne 0) { throw "Could not build the S3 transfer component for $arch." }
            & $go list -mod=readonly -modfile $moduleFile -deps -f '{{with .Module}}{{if not .Main}}{{.Dir}}{{end}}{{end}}' .
            if ($LASTEXITCODE -ne 0) { throw 'Could not list rclone dependencies.' }
        }
        $goRoot = & $go env GOROOT
        $licenseRoots = (@($goRoot) + @($modules) | Where-Object { $_ } | Sort-Object -Unique)
        foreach ($directory in $licenseRoots) {
            foreach ($notice in Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Name -match '^(license|licence|copying|notice|patents|third[-_]party[-_]notices)(\.|$)' }) {
                $hash = (Get-FileHash -LiteralPath $notice.FullName).Hash
                if ($seenNotices.ContainsKey($hash)) { continue }
                $seenNotices[$hash] = $true
                Add-Content -LiteralPath $notices -Value "`n$($notice.Name)`n" -Encoding UTF8
                Get-Content -LiteralPath $notice.FullName -Raw | Add-Content -LiteralPath $notices -Encoding UTF8
            }
        }
    } finally {
        Pop-Location
        foreach ($variable in $savedGoEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($variable, $savedGoEnvironment[$variable])
        }
    }
    $files = Get-ChildItem -LiteralPath $payload -File | Sort-Object Name
    $list = Join-Path $scratch 'payload.nsh'
    $files | ForEach-Object { '!insertmacro PayloadFile "' + $_.Name + '"' } | Set-Content -LiteralPath $list -Encoding ASCII
    $base = "s3Shelf-$artifactId-Windows"
    $setup = Join-Path $scratch "$base-Setup.exe"
    $switch = if ([Environment]::OSVersion.Platform -eq 'Win32NT') { '/D' } else { '-D' }
    & $MakeNSIS "${switch}VERSION=$Version" "${switch}BUILD_TIMESTAMP=$buildTimestamp" "${switch}PAYLOAD=$payload" "${switch}PAYLOAD_LIST=$list" "${switch}SETUP=$setup" (Join-Path $PSScriptRoot 'installer/s3shelf.nsi')
    if ($LASTEXITCODE -ne 0) { throw "NSIS failed with exit code $LASTEXITCODE." }
    $zip = Join-Path $scratch "$base-Portable.zip"
    Compress-Archive -LiteralPath $payload -DestinationPath $zip
    Copy-Item -LiteralPath @($setup, $zip) -Destination $Output -Force
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
