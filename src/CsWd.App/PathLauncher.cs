using System.Diagnostics;
using System.IO;

namespace CsWd;

/// <summary>文件资源管理器里「打开一个文件夹」的方式。</summary>
public enum OpenWith
{
    Explorer,
    VSCode,
    PowerShell,
    WindowsTerminal,
    Cmd,
    Custom,
}

/// <summary>
/// 把「路径 + 打开方式」变成一次进程启动。
///
/// 内置方式各自找自己的 exe；<see cref="OpenWith.Custom"/> 用命令模板，
/// 模板里的 <c>{path}</c> 会被替换成目标文件夹。
/// 外部工具（VSCode / Windows Terminal）找不到时回退到资源管理器，
/// 不让「按了回车什么都没发生」这种事出现。
/// </summary>
public static class PathLauncher
{
    /// <summary>设置页下拉框的顺序与文案，顺序即 ComboBox 索引。</summary>
    public static readonly (OpenWith Kind, string Label)[] Presets =
    {
        (OpenWith.Explorer, "文件资源管理器"),
        (OpenWith.VSCode, "VSCode"),
        (OpenWith.PowerShell, "PowerShell"),
        (OpenWith.WindowsTerminal, "Windows Terminal"),
        (OpenWith.Cmd, "命令提示符"),
        (OpenWith.Custom, "自定义命令"),
    };

    public static int IndexOf(OpenWith kind)
    {
        for (int i = 0; i < Presets.Length; i++)
            if (Presets[i].Kind == kind) return i;
        return 0;
    }

    /// <summary>解析配置里存的字符串；认不出就当资源管理器。</summary>
    public static OpenWith Parse(string? raw) =>
        Enum.TryParse<OpenWith>(raw, ignoreCase: true, out var kind) ? kind : OpenWith.Explorer;

    /// <summary>按指定方式打开文件夹。启动失败会抛异常，由调用方写进状态栏。</summary>
    public static void Open(string path, OpenWith kind, string? customTemplate)
    {
        var template = (customTemplate ?? "").Trim();

        // 选了自定义却没配模板：退回资源管理器，而不是静默失败
        if (kind == OpenWith.Custom && template.Length == 0)
            kind = OpenWith.Explorer;

        switch (kind)
        {
            case OpenWith.VSCode:
                Start(ResolveVsCode(), $"\"{path}\"");
                break;

            case OpenWith.PowerShell:
                // 单引号里路径不用转义，只需把单引号自身翻倍
                Start(ResolvePowerShell(),
                      $"-NoExit -Command \"Set-Location -LiteralPath '{path.Replace("'", "''")}'\"");
                break;

            case OpenWith.WindowsTerminal:
                try { Start("wt.exe", $"-d \"{path}\""); }
                catch { Start("explorer.exe", $"\"{path}\""); }
                break;

            case OpenWith.Cmd:
                Start("cmd.exe", $"/k cd /d \"{path}\"");
                break;

            case OpenWith.Custom:
                var (exe, args) = SplitCommand(template.Replace("{path}", path));
                if (exe.Length == 0) { Start("explorer.exe", $"\"{path}\""); break; }
                Start(exe, args);
                break;

            default:
                Start("explorer.exe", $"\"{path}\"");
                break;
        }
    }

    // ---- exe 解析 ----

    /// <summary>
    /// 优先用 Code.exe 本体：<c>code</c> 其实是 .cmd 垫片，
    /// 走 ShellExecute 会闪一下控制台窗口。
    /// </summary>
    private static string ResolveVsCode()
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Microsoft VS Code", "Code.exe");
        if (File.Exists(local)) return local;

        var pf = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Microsoft VS Code", "Code.exe");
        if (File.Exists(pf)) return pf;

        return "code"; // 最后交给 PATH
    }

    private static string ResolvePowerShell()
    {
        var pwsh = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PowerShell", "7", "pwsh.exe");
        return File.Exists(pwsh) ? pwsh : "powershell.exe";
    }

    private static void Start(string exe, string args) =>
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });

    /// <summary>
    /// 把 <c>wt -d "{path}"</c> 拆成 exe + 参数。
    /// 只在第一个 token 上做处理，引号包裹的 exe 路径（含空格）也能正确切开。
    /// </summary>
    private static (string Exe, string Args) SplitCommand(string cmd)
    {
        cmd = cmd.Trim();
        if (cmd.Length == 0) return ("", "");

        if (cmd[0] == '"')
        {
            int end = cmd.IndexOf('"', 1);
            if (end < 0) return (cmd.Trim('"'), "");
            return (cmd[1..end], cmd[(end + 1)..].Trim());
        }

        int sp = cmd.IndexOf(' ');
        return sp < 0 ? (cmd, "") : (cmd[..sp], cmd[(sp + 1)..].Trim());
    }
}
