using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;

namespace S3Shelf
{
    internal sealed class CopyLocation
    {
        internal readonly Connection Connection;
        internal readonly string Bucket;
        internal readonly string Prefix;
        internal string Display => Connection.Name + " · s3://" + Bucket + "/" + Prefix;

        internal CopyLocation(Connection connection, string bucket, string prefix)
        {
            if (!Regex.IsMatch(bucket, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,254}\z"))
                throw new ArgumentException("请输入有效的存储桶名称。");
            // rclone on Windows turns backslashes into separators, changing the S3 key.
            if (prefix.Contains("\\"))
                throw new ArgumentException("Windows 复制不支持含反斜杠的前缀。请选择其他路径或使用 / 分隔目录。");
            if (prefix.Length > 0 && !prefix.EndsWith("/", StringComparison.Ordinal)) prefix += "/";
            if (prefix.Contains("\0") || (prefix.Length > 0 && prefix.Substring(0, prefix.Length - 1).Split('/')
                .Any(part => part.Length == 0 || part == "." || part == "..")))
                throw new ArgumentException("请填写完整的文件夹前缀。");
            Connection = connection;
            Bucket = bucket;
            Prefix = prefix;
        }

        internal bool Overlaps(CopyLocation other) => Bucket == other.Bucket &&
            (Connection == other.Connection || EndpointIdentity(Connection) == EndpointIdentity(other.Connection)) &&
            (Prefix.StartsWith(other.Prefix, StringComparison.Ordinal) || other.Prefix.StartsWith(Prefix, StringComparison.Ordinal));

        private static string EndpointIdentity(Connection connection)
        {
            var uri = Connection.ParseEndpoint(connection.Endpoint);
            if (uri == null || uri.IdnHost.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) ||
                uri.IdnHost.EndsWith(".amazonaws.com.cn", StringComparison.OrdinalIgnoreCase)) return "aws";
            return uri.IdnHost.ToLowerInvariant() + ":" + uri.Port + uri.AbsolutePath.TrimEnd('/');
        }
    }

    internal static class RemoteCopy
    {
        [DataContract]
        private sealed class LogEntry
        {
            [DataMember(Name = "level")] public string Level { get; set; }
            [DataMember(Name = "msg")] public string Message { get; set; }
            [DataMember(Name = "stats")] public Stats Progress { get; set; }
        }

        [DataContract]
        private sealed class Stats
        {
            [DataMember(Name = "listed")] public long Listed { get; set; }
            [DataMember(Name = "shelfSourceListed")] public long Source { get; set; }
            [DataMember(Name = "shelfTargetListed")] public long Target { get; set; }
            [DataMember(Name = "checks")] public long Checks { get; set; }
            [DataMember(Name = "totalChecks")] public long TotalChecks { get; set; }
            [DataMember(Name = "transfers")] public long Transfers { get; set; }
            [DataMember(Name = "totalTransfers")] public long TotalTransfers { get; set; }
            [DataMember(Name = "bytes")] public long Bytes { get; set; }
            [DataMember(Name = "totalBytes")] public long TotalBytes { get; set; }
            [DataMember(Name = "elapsedTime")] public double Elapsed { get; set; }
            [DataMember(Name = "speed")] public double BytesPerSecond { get; set; }

            internal string Status => TotalTransfers > Transfers ? "正在传输" : Listed > 0 ? "正在扫描和比对" :
                Elapsed >= 10 ? "仍在等待首批清单" : "正在读取清单";

            internal string Summary
            {
                get
                {
                    var scan = Listed > Source + Target ? $"扫描 {Listed:N0} · " :
                        Source + Target > 0 ? $"源端 {Source:N0} / 目标端 {Target:N0} · " : "";
                    var speed = BytesPerSecond > 0 ? $" · {BytesPerSecond / 1048576:N1} MiB/s" : "";
                    return scan + $"对比 {Checks:N0}/{TotalChecks:N0} · 传输 {Transfers:N0}/{TotalTransfers:N0} · {Bytes:N0}/{TotalBytes:N0} 字节" + speed;
                }
            }
        }

        internal static async Task RunAsync(CopyLocation source, CopyLocation target, bool metadata, int partMiB, long bytesPerSecond,
            TransferPreferences settings, Action<string, string> progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (source.Overlaps(target)) throw new InvalidOperationException("源和目标路径重叠。请选择不同的存储桶或前缀。");
            if (target.Connection.Authentication == Authentication.Anonymous)
                throw new InvalidOperationException("目标连接需要写入权限。");
            var arch = Environment.Is64BitOperatingSystem ? "amd64" : "386";
            var filename = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rclone-s3-" + arch + ".exe");
            if (!File.Exists(filename)) throw new InvalidOperationException("找不到 S3 传输组件，请使用完整的 s3Shelf 安装包。");
            var start = new ProcessStartInfo(filename) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
            var environment = start.EnvironmentVariables;
            foreach (var name in environment.Keys.Cast<string>().Where(key => key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
                environment.Remove(name);
            environment["AWS_IGNORE_CONFIGURED_ENDPOINT_URLS"] = "true";
            environment["S3SHELF_STREAM_COPY"] = environment["S3SHELF_CANCEL_STDIN"] = "1";
            var size = partMiB == 0 ? settings.PartMiB : partMiB;
            var args = new[] { "copy", "--config=" + (Environment.OSVersion.Platform == PlatformID.Win32NT ? "NUL" : "/dev/null"),
                "--use-json-log", "--log-level=NOTICE", "--stats=1s", "--stats-log-level=NOTICE", "--disable=Copy",
                "--s3-no-check-bucket", "--no-unicode-normalization", "--multi-thread-streams=0", "--contimeout=15s",
                "--transfers=" + settings.Concurrency.ToString(CultureInfo.InvariantCulture) }.ToList();
            if (metadata) args.Add("--metadata");
            var limit = new[] { settings.BytesPerSecond, bytesPerSecond }.Where(rate => rate > 0).DefaultIfEmpty(0).Min();
            if (limit > 0) args.Add("--bwlimit=" + limit.ToString(CultureInfo.InvariantCulture) + "B");
            args.Add("--");
            args.Add(Configure(start, source, "shelf_source"));
            args.Add(Configure(start, target, "shelf_target"));
            environment["RCLONE_CONFIG_SHELF_TARGET_CHUNK_SIZE"] = environment["RCLONE_CONFIG_SHELF_TARGET_UPLOAD_CUTOFF"] =
                size.ToString(CultureInfo.InvariantCulture) + "M";
            environment["RCLONE_CONFIG_SHELF_TARGET_UPLOAD_CONCURRENCY"] = size > 32 ? "1" : "4";
            start.Arguments = string.Join(" ", args.Select(QuoteArgument));

            using (var process = Process.Start(start))
            {
                var diagnostics = ReadLogsAsync(process.StandardError, progress);
                var exit = Task.Run(() => process.WaitForExit());
                var cancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => cancellation.TrySetResult(true)))
                {
                    if (await Task.WhenAny(exit, cancellation.Task).ConfigureAwait(false) == cancellation.Task)
                    {
                        try { process.StandardInput.Close(); }
                        catch (IOException) when (process.HasExited) { }
                        if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false) != exit)
                        {
                            try { process.Kill(); }
                            catch (InvalidOperationException) when (process.HasExited) { }
                        }
                    }
                    await exit.ConfigureAwait(false);
                    var error = await diagnostics.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException(error ?? $"S3 传输组件退出（{process.ExitCode}）。");
                }
            }
        }

        private static async Task<string> ReadLogsAsync(StreamReader logs, Action<string, string> progress)
        {
            var serializer = new DataContractJsonSerializer(typeof(LogEntry));
            string line;
            string error = null;
            while ((line = await logs.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (!line.StartsWith("{", StringComparison.Ordinal)) continue;
                LogEntry entry;
                try
                {
                    using (var data = new MemoryStream(Encoding.UTF8.GetBytes(line))) entry = (LogEntry)serializer.ReadObject(data);
                }
                catch (SerializationException) { continue; }
                if (entry.Progress != null) progress(entry.Progress.Status, entry.Progress.Summary);
                else if (!string.IsNullOrEmpty(entry.Message) && (entry.Level == "error" || entry.Level == "fatal" ||
                    entry.Message.StartsWith("Failed to copy", StringComparison.Ordinal)))
                    error = entry.Message.Substring(0, Math.Min(entry.Message.Length, 1000));
            }
            return error;
        }

        private static string Configure(ProcessStartInfo start, CopyLocation location, string alias)
        {
            var connection = location.Connection;
            var endpoint = Connection.ParseEndpoint(connection.Endpoint);
            var (credentials, profile) = connection.ResolveAuthentication();
            var prefix = "RCLONE_CONFIG_" + alias.ToUpperInvariant() + "_";
            var env = start.EnvironmentVariables;
            env[prefix + "TYPE"] = "s3";
            env[prefix + "PROVIDER"] = endpoint == null ? "AWS" : "Other";
            env[prefix + "ENDPOINT"] = endpoint?.AbsoluteUri ?? "";
            env[prefix + "REGION"] = connection.ResolveRegion(profile);
            env[prefix + "FORCE_PATH_STYLE"] = connection.PathStyle ? "true" : "false";
            env[prefix + "REQUESTER_PAYS"] = connection.Payer == null ? "false" : "true";
            env[prefix + "ENV_AUTH"] = "false";
            env[prefix + "V2_AUTH"] = connection.Signature == S3Signature.V2 &&
                connection.Authentication != Authentication.Anonymous ? "true" : "false";
            if (credentials is BasicAWSCredentials || credentials is SessionAWSCredentials)
            {
                // The Windows SDK Store can shadow a shared profile of the same name.
                var keys = credentials.GetCredentials();
                env[prefix + "ACCESS_KEY_ID"] = keys.AccessKey;
                env[prefix + "SECRET_ACCESS_KEY"] = keys.SecretKey;
                env[prefix + "SESSION_TOKEN"] = keys.Token ?? "";
            }
            else if (profile != null)
            {
                // Keep refreshable credentials live for long copies, including chained roles.
                var shared = SharedProfileFiles(profile);
                env["AWS_SHARED_CREDENTIALS_FILE"] = shared.FilePath;
                env["AWS_CONFIG_FILE"] = shared.ConfigFilePath;
                env[prefix + "ENV_AUTH"] = "true";
                env[prefix + "PROFILE"] = profile.Name;
            }
            if (endpoint?.Scheme == Uri.UriSchemeHttps && connection.SkipTlsVerification)
                alias += ",override.no_check_certificate=true";
            else if (endpoint?.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(connection.CaBundle))
            {
                var ca = "\"" + connection.CaBundle.Replace("\"", "\"\"") + "\"";
                alias += ",override.ca_cert='" + ca.Replace("'", "''") + "'";
            }
            return alias + ":" + location.Bucket + "/" + location.Prefix;
        }

        private static SharedCredentialsFile SharedProfileFiles(CredentialProfile profile)
        {
            var chain = new CredentialProfileStoreChain();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var current = profile;
            while (true)
            {
                if (!(current.CredentialProfileStore is SharedCredentialsFile shared))
                    throw new InvalidOperationException("S3 复制无法刷新 Windows SDK Store 中的配置「" + current.Name +
                        "」。请将该配置及其来源配置保存在 AWS 共享配置文件中。");
                var source = current.Options.SourceProfile;
                if (string.IsNullOrEmpty(source)) return shared;
                if (!seen.Add(current.Name) || !chain.TryGetProfile(source, out current))
                    throw new InvalidOperationException("无法解析 AWS Profile「" + profile.Name + "」的来源配置。");
            }
        }

        private static string QuoteArgument(string text) => "\"" + Regex.Replace(text, "(\\\\*)(\"|$)",
            match => match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Value == "\"" ? "\\\"" : "")) + "\"";
    }
}
