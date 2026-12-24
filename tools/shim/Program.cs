using System.Diagnostics;
using System.IO;

// cs-wd 启动垫片：
//   开始菜单 / Win+S / Win+R / PATH 都指向本文件（稳定路径），由它解析并拉起当前最新的产物。
//   解析顺序：
//     1. %LOCALAPPDATA%\cs-wd\dev.txt —— 可选的「开发版」指针（由 tools\dev.ps1 -Mode link 写入），
//        指向仓库构建出的 CsWd.App.exe。存在即优先，方便开发时全局入口始终跑最新构建。
//     2. %LOCALAPPDATA%\cs-wd\latest.txt —— 发布脚本写入的 exe 路径（相对 dataDir 或绝对路径）
//     3. %LOCALAPPDATA%\cs-wd\releases\ —— 目录名以 yyyyMMdd-HHmmss 开头，倒序取第一个含 CsWd.App.exe 的
//   垫片本身不随版本变化，所以开始菜单入口永远不用迁移；换新版本只需要重新发布。
//   WinExe 子系统 → 不弹控制台；framework-dependent 单文件 → 依赖系统 .NET 8。
internal static class Program
{
    private const string AppExeName = "CsWd.App.exe";
    private const string ReleasesDirName = "releases";
    private const string LatestFileName = "latest.txt";
    private const string DevFileName = "dev.txt";

    private static void Main(string[] args)
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs-wd");

        var exe = ResolveDev(dataDir) ?? ResolveLatest(dataDir);
        if (exe is null)
        {
            // 无控制台窗口，错误落到临时文件，便于诊断而不是静默无反应
            File.WriteAllText(
                Path.Combine(Path.GetTempPath(), "cs-wd-shim-error.txt"),
                "cs-wd shim 找不到可启动的 release 产物。\n" +
                "开发指针: " + Path.Combine(dataDir, DevFileName) + "\n" +
                "指针文件: " + Path.Combine(dataDir, LatestFileName) + "\n" +
                "回退目录: " + Path.Combine(dataDir, ReleasesDirName) + "\n" +
                "请先运行 tools\\dev.ps1 或 tools\\publish.ps1。");
            return;
        }

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            // Process.Start 失败（文件锁 / SmartScreen / 杀软拦截）不能静默吞掉
            var logDir = Path.Combine(dataDir, "logs");
            try { Directory.CreateDirectory(logDir); } catch { /* 落不到日志目录就写临时文件 */ }
            File.AppendAllText(
                Path.Combine(logDir, "shim-error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] start failed: {exe}\n{ex}\n");
        }
    }

    /// <summary>dev.txt 里的路径存在就优先用它（全局入口直连最新开发构建）。</summary>
    private static string? ResolveDev(string dataDir)
    {
        var pointer = Path.Combine(dataDir, DevFileName);
        try
        {
            if (!File.Exists(pointer)) return null;
            var path = File.ReadAllText(pointer).Trim();
            if (path.Length == 0) return null;
            if (!Path.IsPathRooted(path)) path = Path.Combine(dataDir, path);
            path = Path.GetFullPath(path);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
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

        // 目录名以 yyyyMMdd-HHmmss 开头，按时间戳解析倒序（跳过手建/不规范的目录名）
        var parsed = new List<(DateTime Stamp, string Dir)>();
        foreach (var dir in Directory.EnumerateDirectories(releases))
        {
            var name = Path.GetFileName(dir);
            if (DateTime.TryParseExact(
                    name.AsSpan(0, Math.Min(15, name.Length)), "yyyyMMdd-HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var stamp))
                parsed.Add((stamp, dir));
        }
        foreach (var (_, dir) in parsed.OrderByDescending(x => x.Stamp))
        {
            var candidate = Path.Combine(dir, AppExeName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
