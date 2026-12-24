using System.IO;
using Microsoft.Win32;

namespace CsWd;

/// <summary>
/// 应用设置：%LOCALAPPDATA%\cs-wd\settings.json。
/// 热键组合 + 开机自启（HKCU Run 键）。
/// </summary>
public class AppSettings
{
    public string Hotkey { get; set; } = "Alt+Space";

    /// <summary>打开后台任务窗口的全局热键（默认 Ctrl+Shift+J，J=Jobs）。</summary>
    public string JobsHotkey { get; set; } = "Ctrl+Shift+J";

    /// <summary>命令执行模式：每次新起一个进程（默认）。</summary>
    public const string PrototypeMode = "prototype";

    /// <summary>命令执行模式：同一条命令先结束旧实例再启动。</summary>
    public const string SingletonMode = "singleton";

    /// <summary>同一命令再次执行时的处理方式（<see cref="PrototypeMode"/> / <see cref="SingletonMode"/>）。</summary>
    public string CommandMode { get; set; } = PrototypeMode;

    public string Theme { get; set; } = "dark";
    public bool AutoStart { get; set; }

    /// <summary>静默启动：开机/手动启动时只驻留托盘，不弹出搜索框。</summary>
    public bool SilentStart { get; set; }

    /// <summary>回车 / 双击打开文件夹的方式（<see cref="OpenWith"/> 的名字）。</summary>
    public string OpenPrimary { get; set; } = nameof(OpenWith.Explorer);

    /// <summary>Ctrl+回车 / Ctrl+点击打开文件夹的方式。</summary>
    public string OpenSecondary { get; set; } = nameof(OpenWith.PowerShell);

    /// <summary>选「自定义命令」时用的模板，<c>{path}</c> 替换成目标文件夹。</summary>
    public string OpenCustomCommand { get; set; } = "";

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs-wd");

    private static string FilePath => Path.Combine(DataDir, "settings.json");

    private static readonly System.Text.Json.JsonSerializerOptions JsonOpts =
        new() { WriteIndented = true, PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts) ?? new AppSettings();
        }
        catch { /* 损坏就用默认值 */ }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(this, JsonOpts));
        ApplyAutoStart();
    }

    /// <summary>按当前 AutoStart 同步 HKCU Run 键。</summary>
    public void ApplyAutoStart()
    {
        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (k is null) return;
            if (AutoStart)
            {
                // 优先指向稳定的 shim 入口：这样发布新 release 后开机自启也会拉起最新版本；
                // 没有 shim（开发期直接跑 bin）才退回当前进程路径。
                var shim = Path.Combine(DataDir, "cs-wd.exe");
                var exe = File.Exists(shim) ? shim : Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) k.SetValue("CsWd", $"\"{exe}\"");
            }
            else
            {
                k.DeleteValue("CsWd", throwOnMissingValue: false);
            }
        }
        catch { /* 注册表写不进就忽略 */ }
    }
}
