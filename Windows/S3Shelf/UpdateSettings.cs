using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace S3Shelf
{
    internal sealed class WindowsRelease
    {
        private const string Repository = "l-lesetong/s3shelf";
        private const int PageSize = 100;
        private static readonly Regex VersionTag = new Regex(@"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z",
            RegexOptions.CultureInvariant);
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        private static readonly Version BuildVersion = typeof(WindowsRelease).Assembly.GetName().Version;
        internal static readonly Version InstalledVersion = new Version(BuildVersion.Major, BuildVersion.Minor, BuildVersion.Build);

        private WindowsRelease(Version version, string tag)
        {
            Version = version;
            Url = new Uri($"https://github.com/{Repository}/releases/tag/{tag}");
        }

        internal Version Version { get; }
        internal Uri Url { get; }
        internal bool IsNewer => Version > InstalledVersion;

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "tag_name", IsRequired = true)] public string Tag { get; set; }
            [DataMember(Name = "draft", IsRequired = true)] public bool Draft { get; set; }
            [DataMember(Name = "prerelease", IsRequired = true)] public bool Prerelease { get; set; }
            [DataMember(Name = "assets", IsRequired = true)] public Asset[] Assets { get; set; }

            internal Version WindowsVersion
            {
                get
                {
                    if (Draft || Prerelease || string.IsNullOrEmpty(Tag) || !VersionTag.IsMatch(Tag) ||
                        !Version.TryParse(Tag.TrimStart('v'), out var version)) return null;
                    return Assets != null && Assets.Any(asset => asset?.IsWindowsPackage == true) ? version : null;
                }
            }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "state")] public string State { get; set; }

            internal bool IsWindowsPackage => State == "uploaded" && Name != null &&
                (Name.EndsWith("-Windows-Setup.exe", StringComparison.OrdinalIgnoreCase) ||
                 Name.EndsWith("-Windows-Portable.zip", StringComparison.OrdinalIgnoreCase));
        }

        internal static async Task<WindowsRelease> NewestAsync(CancellationToken token, HttpClient client = null)
        {
            client = client ?? Client;
            var serializer = new DataContractJsonSerializer(typeof(Release[]));
            WindowsRelease best = null;
            for (var page = 1; ; page++)
            {
                var url = $"https://api.github.com/repos/{Repository}/releases?per_page={PageSize}&page={page}";
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Accept.ParseAdd("application/vnd.github+json");
                    request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                    request.Headers.UserAgent.ParseAdd($"s3Shelf/{InstalledVersion} (Windows)");
                    using (var response = await client.SendAsync(request, token).ConfigureAwait(false))
                    {
                        if ((int)response.StatusCode == 429 || (response.StatusCode == HttpStatusCode.Forbidden &&
                            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
                            throw new UpdateCheckException("GitHub 暂时限制了检查次数，请稍后重试。");
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new UpdateCheckException("GitHub 暂时无法提供版本信息，请稍后重试。");
                        Release[] releases;
                        using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            releases = (Release[])serializer.ReadObject(body);
                        if (releases == null) throw new UpdateCheckException("GitHub 返回的版本信息无效，请稍后重试。");
                        foreach (var release in releases)
                        {
                            var version = release?.WindowsVersion;
                            if (version != null && (best == null || version > best.Version))
                                best = new WindowsRelease(version, release.Tag);
                        }
                        if (!response.Headers.TryGetValues("Link", out var links) ||
                            !links.Any(link => link.Contains("rel=\"next\""))) return best;
                    }
                }
            }
        }
    }

    internal sealed class UpdateCheckException : Exception
    {
        internal UpdateCheckException(string message) : base(message) { }
    }

    internal sealed class UpdateSettings : Panel
    {
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly ShelfLabel status = Theme.Label("", true);
        private readonly ShelfButton check = Theme.Button("检查更新", Glyph.Refresh);
        private readonly ShelfButton download = Theme.Button("前往 GitHub 下载", Glyph.Download);
        private bool started;
        private WindowsRelease release;

        internal UpdateSettings()
        {
            Theme.Paint(this, Fill.Surface);
            var rows = Theme.Paint(new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(5, 8, 0, 0) }, Fill.Surface);
            var current = Theme.Label($"当前版本  {WindowsRelease.InstalledVersion}");
            current.Font = Theme.Semibold;
            current.AutoSize = status.AutoSize = true;
            current.Margin = status.Margin = new Padding(0, 0, 0, 9);
            status.MaximumSize = new Size(450, 0);
            status.AccessibleName = "更新状态";
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            actions.Controls.AddRange(new Control[] { check, download });
            rows.Controls.AddRange(new Control[] { current, status, actions });
            Controls.Add(rows);
            download.Visible = false;
            download.Emphasized = true;
            check.Click += async (sender, args) => await CheckAsync();
            download.Click += (sender, args) =>
            {
                if (release?.IsNewer != true) return;
                try
                {
                    using (Process.Start(new ProcessStartInfo(release.Url.AbsoluteUri) { UseShellExecute = true })) { }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    status.Text = "无法打开默认浏览器，请检查系统的浏览器设置。";
                }
            };
        }

        protected override async void OnVisibleChanged(EventArgs args)
        {
            base.OnVisibleChanged(args);
            if (started || !Visible || FindForm()?.Visible != true) return;
            started = true;
            await CheckAsync();
        }

        private async Task CheckAsync()
        {
            if (!check.Enabled) return;
            var token = lifetime.Token;
            check.Enabled = false;
            download.Visible = false;
            release = null;
            status.Text = "正在检查更新…";
            try
            {
                release = await WindowsRelease.NewestAsync(token);
                if (token.IsCancellationRequested) return;
                status.Text = release == null ? "GitHub 暂无 Windows 正式安装包。" : release.IsNewer
                    ? $"发现新版本 {release.Version}。" : $"没有可用更新。GitHub 最新版本为 {release.Version}。";
                download.Visible = release?.IsNewer == true;
            }
            catch (UpdateCheckException error) { if (!token.IsCancellationRequested) status.Text = error.Message; }
            catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException ||
                error is SerializationException || error is System.Xml.XmlException)
            {
                if (!token.IsCancellationRequested) status.Text = "检查更新失败，请检查网络后重试。";
            }
            finally { if (!token.IsCancellationRequested) check.Enabled = true; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                lifetime.Cancel();
                lifetime.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
