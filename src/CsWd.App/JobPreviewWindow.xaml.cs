using System.Text.Json;
using System.Windows;

namespace CsWd;

/// <summary>
/// 运行中任务的日志预览：前 5 行 + 后 5 行，中段以省略行占位。
/// 完整内容交给 LogViewerWindow（同一份日志文件）。
/// </summary>
public partial class JobPreviewWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int Head = 5;
    private const int Tail = 5;

    private readonly long _jobId;
    private readonly string _cmd;
    private readonly string _logPath;

    public JobPreviewWindow(long jobId, string cmd, string logPath)
    {
        InitializeComponent();
        _jobId = jobId;
        _cmd = cmd;
        _logPath = logPath;
        Title = $"运行中 #{jobId} — {cmd}";
        MetaText.Text = logPath;
        Loaded += (_, _) => _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            var data = await DaemonClient.RequestAsync(new
            {
                op = "log", id = _jobId, head = Head, tail = Tail
            });
            LogBox.Text = Format(data);
        }
        catch (Exception ex)
        {
            LogBox.Text = $"读取失败：{ex.Message}\n日志文件：{_logPath}";
        }
        LogBox.ScrollToEnd();
    }

    /// <summary>head + 省略提示 + tail 拼成预览；行数不多时 daemon 会把全部放进 head。</summary>
    private static string Format(JsonElement data)
    {
        int total = data.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number
            ? t.GetInt32() : 0;
        var head = Lines(data, "head");
        var tail = Lines(data, "tail");
        if (head.Count == 0 && tail.Count == 0) return "（暂无输出）";
        if (tail.Count == 0) return string.Join('\n', head);

        int skipped = Math.Max(0, total - head.Count - tail.Count);
        return string.Join('\n', head)
               + $"\n… 省略 {skipped} 行（共 {total} 行）…\n"
               + string.Join('\n', tail);
    }

    private static List<string> Lines(JsonElement data, string name) =>
        data.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(l => l.GetString() ?? "").ToList()
            : new List<string>();

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private void FullLog_Click(object sender, RoutedEventArgs e) =>
        new LogViewerWindow(_jobId, _cmd, _logPath).Show();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(LogBox.Text);
        MetaText.Text = "已复制到剪贴板 · " + _logPath;
    }
}
