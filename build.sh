#!/bin/bash
set -euo pipefail
project="$(cd "$(dirname "$0")" && pwd)"
test_tag=false
if [[ "${1:-}" == --test-tag ]]; then
  test_tag=true
  shift
fi
if [[ $# -lt 1 || $# -gt 2 ]]; then
  echo 'Usage: build.sh [--test-tag] BUILD_DIRECTORY [AWS_CLI_V2_PACKAGE]' >&2
  exit 2
fi
if ! command -v go >/dev/null; then
  echo 'Go 1.26 or a Go installation with automatic toolchain downloads is required.' >&2
  exit 1
fi
build_dir="$1"
mkdir -p "$build_dir"
build_dir="$(cd "$build_dir" && pwd)"
stamp="$(python3 -c '
from datetime import datetime, timedelta, timezone

now = datetime.now(timezone(timedelta(hours=8)))
print(now.strftime("%Y%m%d-%H%M%S-") + now.strftime("%f")[:3] + now.strftime("%z"),
      now.isoformat(timespec="milliseconds"))
')"
read -r build_timestamp build_time <<< "$stamp"
if $test_tag; then
  if [[ -n "$(git -C "$project" status --porcelain)" ]]; then
    echo 'A clean Git working tree is required for a test tag.' >&2
    exit 1
  fi
  test_commit="$(git -C "$project" rev-parse --verify HEAD)"
fi
package="${2:-$build_dir/AWSCLIV2-2.42.3.pkg}"
if [[ ! -f "$package" ]]; then
  curl --fail --location --silent --show-error \
    'https://awscli.amazonaws.com/AWSCLIV2-2.42.3.pkg' --output "$package"
fi
signature="$(pkgutil --check-signature "$package")"
if [[ "$signature" != *'Developer ID Installer: AMZN Mobile LLC (94KV3E626L)'* || "$signature" != *'Notarization: trusted'* ]]; then
  echo 'AWS CLI installer signature did not match Amazon.' >&2
  exit 1
fi
scratch="$(mktemp -d "$build_dir/cloudshelf.XXXXXXXX")"
trap 'rm -rf "$scratch"' EXIT
pkgutil --expand-full "$package" "$scratch/aws"
cli="$scratch/aws/aws-cli.pkg/Payload/aws-cli"
app="$scratch/s3Shelf.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$project/Info.plist" "$app/Contents/Info.plist"
/usr/bin/plutil -insert S3ShelfBuildTime -string "$build_time" "$app/Contents/Info.plist"
cp "$project/Resources/AppIcon.icns" "$app/Contents/Resources/AppIcon.icns"
python3 "$project/catalog.py" "$cli" "$app/Contents/Resources/operations.json"
ditto "$cli" "$app/Contents/Resources/aws-cli"
mkdir -p "$app/Contents/Resources/aws-cli-plugins"
cp "$project/Resources/aws-cli-plugins/s3shelf_sigv2.py" "$app/Contents/Resources/aws-cli-plugins/"
cp "$scratch/aws/Resources/LICENSE.txt" "$app/Contents/Resources/AWS-CLI-LICENSE.txt"
(
  cd "$project/Tools/rclone-s3"
  export GOWORK=off CGO_ENABLED=0 GOOS=darwin
  go mod download github.com/rclone/rclone
  rclone_module="$(go list -mod=readonly -m -f '{{.Dir}}' github.com/rclone/rclone)"
  rclone_source="$scratch/rclone-source"
  cp -R "$rclone_module" "$rclone_source"
  find "$rclone_source" -type d -exec chmod u+w {} +
  patch -s -d "$rclone_source" -p1 < "$project/Tools/rclone-s3/v2sign.patch"
  patch -s -d "$rclone_source" -p1 < "$project/Tools/rclone-s3/stream-copy.patch"
  cp -R "$project/Tools/rclone-s3/overlay/." "$rclone_source/"
  rclone_modfile="$scratch/rclone-build.mod"
  cp go.mod "$rclone_modfile"
  cp go.sum "$scratch/rclone-build.sum"
  go mod edit -modfile "$rclone_modfile" -replace "github.com/rclone/rclone=$rclone_source"
  for arch in arm64 amd64; do
    GOARCH="$arch" go build -mod=readonly -modfile "$rclone_modfile" -trimpath \
      -ldflags='-s -w -X github.com/rclone/rclone/fs.VersionSuffix=s3shelf' \
      -o "$scratch/rclone-$arch" .
    GOARCH="$arch" go list -mod=readonly -modfile "$rclone_modfile" -deps -f '{{with .Module}}{{if not .Main}}{{.Path}} {{.Dir}}{{end}}{{end}}' . \
      >> "$scratch/rclone-linked-modules"
  done
  notices="$app/Contents/Resources/RCLONE-THIRD-PARTY.txt"
  goroot="$(go env GOROOT)"
  cat "$goroot/LICENSE" "$goroot/PATENTS" > "$notices"
  sort -u "$scratch/rclone-linked-modules" | while read -r module directory; do
    [[ -n "$module" ]] || continue
    for notice_file in "$directory"/{LICENSE,LICENCE,COPYING,NOTICE,THIRD_PARTY_NOTICES}{,.*}; do
      if [[ -f "$notice_file" ]]; then
        printf '\n\n%s / %s\n\n' "$module" "${notice_file##*/}"
        cat "$notice_file"
      fi
    done
  done >> "$notices"
)
xcrun lipo -create "$scratch/rclone-arm64" "$scratch/rclone-amd64" -output "$app/Contents/Resources/rclone"
chmod 755 "$app/Contents/Resources/rclone"
codesign --force --sign - "$app/Contents/Resources/rclone"
cp "$project/Resources/RCLONE-LICENSE.txt" "$app/Contents/Resources/RCLONE-LICENSE.txt"
swift_jobs=()
for arch in arm64 x86_64; do
  xcrun swiftc -swift-version 6 -O -target "$arch-apple-macosx14.0" -sdk "$(xcrun --sdk macosx --show-sdk-path)" \
    -o "$scratch/s3Shelf-$arch" "$project"/Sources/*.swift &
  swift_jobs+=("$!")
done
build_status=0
for job in "${swift_jobs[@]}"; do wait "$job" || build_status=1; done
if [[ "$build_status" -ne 0 ]]; then exit 1; fi
xcrun lipo -create "$scratch/s3Shelf-arm64" "$scratch/s3Shelf-x86_64" -output "$app/Contents/MacOS/s3Shelf"
destination_dir="$build_dir/$build_timestamp"
if $test_tag; then
  test_version="$(python3 "$project/build_version.py" "$app/Contents/Info.plist" "$project")"
  read -r version build_number <<< "$test_version"
  tag="v$version-test.1"
  destination_dir="$build_dir/$tag"
fi
codesign --force --sign - "$app"
codesign --verify --strict "$app"
if $test_tag; then
  source_changes="$(git -C "$project" status --porcelain -- \
    Info.plist Sources Resources Tools catalog.py build.sh build_version.py)"
  if [[ "$(git -C "$project" rev-parse HEAD)" != "$test_commit" || -n "$source_changes" ]]; then
    echo 'The Git working tree changed during the test build.' >&2
    exit 1
  fi
fi
mkdir "$destination_dir"
destination="$destination_dir/s3Shelf.app"
mv "$app" "$destination"
printf 's3Shelf (%s): %s\n' "$build_time" "$destination"
if $test_tag; then
  git -C "$project" tag -a "$tag" "$test_commit" -m "测试构建 s3Shelf $version" -m "Build-Number: $build_number"
  printf 'Created local test tag %s\n' "$tag"
fi
