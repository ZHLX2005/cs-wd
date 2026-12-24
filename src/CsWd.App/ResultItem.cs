namespace CsWd;

public enum ResultKind { Directory, RunCommand, Command, Job, Link, Info }

public class ResultItem
{
    public string Icon { get; init; } = "•";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string TagText { get; init; } = "";
    public ResultKind Kind { get; init; }
    public string Path { get; init; } = "";
    public string Cmd { get; init; } = "";
    public string Url { get; init; } = "";

    /// <summary>运行中后台任务 id（Kind=Job 时有效）。</summary>
    public long JobId { get; init; }

    /// <summary>任务日志文件路径（Kind=Job 时有效）。</summary>
    public string LogPath { get; init; } = "";

    public static ResultItem Directory(string path, int count) => new()
    {
        Icon = "📁", Kind = ResultKind.Directory, Path = path, TagText = "文件夹",
        Title = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path,
        Subtitle = count > 0
            ? $"{path}   ({count}x)"
            : $"{path}   · VSCode 最近",
    };

    /// <summary>用户直接输入的目录路径（不来自历史 / VSCode 最近）。</summary>
    public static ResultItem DirectPath(string path) => new()
    {
        Icon = "📁", Kind = ResultKind.Directory, Path = path, TagText = "文件夹",
        Title = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path,
        Subtitle = path,
    };

    public static ResultItem RunCommand(string cmd) => new()
    {
        Icon = "⚡", Kind = ResultKind.RunCommand, Cmd = cmd, TagText = "后台",
        Title = cmd,
        Subtitle = "在后台执行，输出写入日志",
    };

    /// <summary>历史命令（> 模式下回看）；回车直接重新执行该命令。</summary>
    public static ResultItem Command(string cmd, string subtitle) => new()
    {
        Icon = "⌘", Kind = ResultKind.Command, Cmd = cmd, TagText = "历史命令",
        Title = cmd, Subtitle = subtitle,
    };

    /// <summary>正在运行的后台任务（monitor）：回车 / 单击看日志预览，绝不重新执行。</summary>
    public static ResultItem RunningJob(long id, string cmd, long? pid, string logPath, string memText = "") => new()
    {
        Icon = "▶", Kind = ResultKind.Job, Cmd = cmd, JobId = id, LogPath = logPath,
        TagText = "运行中",
        Title = cmd,
        Subtitle = $"后台任务 #{id} · PID {(pid is long p ? p.ToString() : "-")}"
                   + (memText.Length > 0 ? $" · {memText}" : "")
                   + " · 回车查看日志预览",
    };

    /// <summary>br-tb 数据湖里的链接；回车交给系统默认浏览器。</summary>
    public static ResultItem Link(string title, string url, string subtitle) => new()
    {
        Icon = "🌐", Kind = ResultKind.Link, Url = url, TagText = "链接",
        Title = string.IsNullOrWhiteSpace(title) ? url : title,
        Subtitle = subtitle,
    };

    public static ResultItem Error(string msg) => new()
    {
        Icon = "⚠", Kind = ResultKind.Info, Title = msg, Subtitle = "",
    };
}
