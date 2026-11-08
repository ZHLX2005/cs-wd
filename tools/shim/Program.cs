using System.Diagnostics;
using System.IO;

// cs-wd 启动垫片：
//   开始菜单 / Win+S / Win+R 都指向本文件（稳定路径），由它解析并拉起当前最新的 release 产物。
//   解析顺序：
//     1. %LOCALAPPDATA%\cs-wd\latest.txt —— 发布脚本写入的 exe 路径（相对 dataDir 或绝对路径）
//     2. %LOCALAPPDATA%\cs-wd\releases\ —— 目录名以 yyyyMMdd-HHmmss 开头，倒序取第一个含 CsWd.App.exe 的
//   垫片本身不随版本变化，所以开始菜单入口永远不用迁移；换新版本只需要重新发布。
//   WinExe 子系统 → 不弹控制台；framework-dependent 单文件 → 依赖系统 .NET 8。
internal static class Program
{
    private const string AppExeName = "CsWd.App.exe";
    private const string ReleasesDirName = "releases";
    private const string LatestFileName = "latest.txt";

    private static void Main()
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs-wd");

        var exe = ResolveLatest(dataDir);
        if (exe is null)
        {
            // 无控制台窗口，错误落到临时文件，便于诊断而不是静默无反应
            File.WriteAllText(
                Path.Combine(Path.GetTempPath(), "cs-wd-shim-error.txt"),
                "cs-wd shim 找不到可启动的 release 产物。\n" +
                "指针文件: " + Path.Combine(dataDir, LatestFileName) + "\n" +
                "回退目录: " + Path.Combine(dataDir, ReleasesDirName) + "\n" +
                "请先在仓库里运行 tools\\publish.ps1 发布 release。");
            return;
        }

        Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
        });
    }

    private static string? ResolveLatest(string dataDir)
    {
        var pointer = Path.Combine(dataDir, LatestFileName);
        try
        {
            if (File.Exists(pointer))
            {
                var path = File.ReadAllText(pointer).Trim();
                if (path.Length > 0)
                {
                    if (!Path.IsPathRooted(path)) path = Path.Combine(dataDir, path);
                    path = Path.GetFullPath(path);
                    if (File.Exists(path)) return path;
                }
            }
        }
        catch
        {
            // 指针文件损坏 / 被占用：退回目录扫描
        }

        var releases = Path.Combine(dataDir, ReleasesDirName);
        if (!Directory.Exists(releases)) return null;

        // 目录名以时间戳开头，按名称倒序即最新在前
        foreach (var dir in Directory.EnumerateDirectories(releases)
                     .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(dir, AppExeName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
