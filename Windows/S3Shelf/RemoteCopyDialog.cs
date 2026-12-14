using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Amazon.S3.Model;

namespace S3Shelf
{
    internal sealed class RemoteCopyRequest
    {
        internal CopyLocation Target;
        internal bool Metadata;
        internal int PartMiB;
        internal long BytesPerSecond;
    }

    internal static class RemoteCopyDialog
    {
        internal static RemoteCopyRequest Show(MainWindow owner, CopyLocation source, IEnumerable<Connection> connections)
        {
            using (var dialog = new Dialog("S3 → S3 · Copy 复制"))
            {
                var options = connections.Where(connection => connection.Authentication != Authentication.Anonymous).ToArray();
                var connectionPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
                connectionPicker.Items.AddRange(options);
                var bucket = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, MaxDropDownItems = 12 };
                var prefix = new TextBox();
                var browse = Theme.Button("浏览存储桶");
                var feedback = Theme.Label("可输入桶名，也可浏览目标连接的桶。", true);
                feedback.AutoSize = true;
                var metadata = new CheckBox { Text = "保留元数据", AutoSize = true, Checked = true };
                var part = new TextBox();
                var limit = new NumericUpDown { Minimum = 0, Maximum = 1000000, DecimalPlaces = 2, Increment = 0.1m };
                var sourceLabel = Theme.Label(source.Display);
                sourceLabel.AutoEllipsis = true;
                sourceLabel.Height = 23;
                dialog.Field("源路径", sourceLabel);
                dialog.Field("目标连接", connectionPicker);
                dialog.Field("目标存储桶", bucket);
                dialog.Field("", browse);
                dialog.Field("目标前缀", prefix);
                dialog.Field("元数据", metadata);
                dialog.Field("分片大小（MiB）", part);
                dialog.Field("任务限速（MiB/s）", limit);
                var hint = Theme.Label("分片留空沿用全局设置。任务限速为 0 时沿用全局设置。", true);
                hint.AutoSize = true;
                dialog.Content(hint);
                dialog.Content(feedback);
                dialog.Confirm.Text = "开始复制";

                CancellationTokenSource listing = null;
                string cursor = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                RemoteCopyRequest request = null;
                connectionPicker.SelectedIndexChanged += (sender, args) =>
                {
                    listing?.Cancel();
                    listing = null;
                    cursor = null;
                    seen.Clear();
                    bucket.Items.Clear();
                    bucket.Text = ((Connection)connectionPicker.SelectedItem)?.PreferredBucket ?? "";
                    browse.Text = "浏览存储桶";
                    browse.Enabled = connectionPicker.SelectedItem != null;
                    feedback.Text = "可输入桶名，也可浏览目标连接的桶。";
                };
                browse.Click += async (sender, args) =>
                {
                    var connection = (Connection)connectionPicker.SelectedItem;
                    if (connection == null || listing != null) return;
                    using (var operation = new CancellationTokenSource())
                    {
                        listing = operation;
                        browse.Enabled = false;
                        feedback.Text = "正在读取存储桶…";
                        try
                        {
                            using (var client = connection.Open())
                            {
                                var page = await client.ListBucketsAsync(new ListBucketsRequest { MaxBuckets = 1000, ContinuationToken = cursor }, operation.Token);
                                if (operation.IsCancellationRequested || dialog.IsDisposed) return;
                                if (cursor == null) bucket.Items.Clear();
                                foreach (var item in page.Buckets ?? new List<S3Bucket>()) bucket.Items.Add(item.BucketName);
                                cursor = !string.IsNullOrEmpty(page.ContinuationToken) && seen.Add(page.ContinuationToken) ? page.ContinuationToken : null;
                                browse.Text = cursor == null ? "刷新存储桶" : "加载更多存储桶";
                                if (cursor == null) seen.Clear();
                                feedback.Text = $"已读取 {bucket.Items.Count:N0} 个存储桶。";
                                if (bucket.Items.Count > 0) bucket.DroppedDown = true;
                            }
                        }
                        catch (Exception error)
                        {
                            if (!operation.IsCancellationRequested && !dialog.IsDisposed)
                                feedback.Text = "无法读取桶列表，可手动输入桶名。" + MainWindow.Describe(error);
                        }
                        finally
                        {
                            if (listing == operation)
                            {
                                listing = null;
                                if (!dialog.IsDisposed) browse.Enabled = true;
                            }
                        }
                    }
                };
                dialog.FormClosed += (sender, args) => listing?.Cancel();
                dialog.Confirm.Click += (sender, args) =>
                {
                    try
                    {
                        var target = new CopyLocation((Connection)connectionPicker.SelectedItem, bucket.Text.Trim(), prefix.Text);
                        if (source.Overlaps(target)) throw new ArgumentException("源和目标路径重叠。请选择不同的存储桶或前缀。");
                        var size = 0;
                        if (part.Text.Trim().Length > 0 && (!int.TryParse(part.Text, out size) || size < 5 || size > 5120))
                            throw new ArgumentException("分片大小须为 5–5120 MiB 的整数，也可留空。");
                        request = new RemoteCopyRequest { Target = target, Metadata = metadata.Checked, PartMiB = size,
                            BytesPerSecond = (long)(limit.Value * 1048576) };
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (ArgumentException error) { feedback.Text = error.Message; }
                };
                if (options.Length > 0) connectionPicker.SelectedIndex = Math.Max(0, Array.IndexOf(options, source.Connection));
                else
                {
                    browse.Enabled = dialog.Confirm.Enabled = false;
                    feedback.Text = "请先配置一个具备写入权限的目标连接。";
                }
                return dialog.ShowDialog(owner) == DialogResult.OK ? request : null;
            }
        }
    }
}
