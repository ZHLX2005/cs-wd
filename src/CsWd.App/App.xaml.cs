using System.Windows;
using System.Windows.Interop;

namespace CsWd;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWin;
    private TrayService? _tray;
    private SettingsWindow? _settingsWin;
    private AppSettings _settings = new();
    private System.Threading.Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 全局异常兜底：写日志到 %LOCALAPPDATA%\cs-wd\logs\app-*.log，UI 线程异常不让进程死
        DispatcherUnhandledException += (_, e) =>
        {
            LogCrash(e.Exception);
            System.Windows.Forms.MessageBox.Show(
                $"出现错误（已写入日志，程序继续运行）：\n{e.Exception.Message}",
                "cs-wd", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Warning);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };

        // 单实例保护：重复启动时激活已有实例并退出
        _singleInstanceMutex = new System.Threading.Mutex(true, @"Local\cs-wd-single-instance", out var isNew);
        if (!isNew)
        {
            System.Windows.Forms.MessageBox.Show(
                "cs-wd 已在运行（右下角托盘图标）。\n双击托盘图标或按热键唤起。",
                "cs-wd", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Information);
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        ThemeService.Apply(_settings.Theme);
        // 拉起 daemon（幂等：daemon 自带单实例探测）
        DaemonClient.EnsureDaemon();

        var win = new MainWindow();
        _mainWin = win;
        // 静默启动：只驻留托盘 + 注册热键，不弹出搜索框（非静默时照旧唤起）。
        if (!_settings.SilentStart) win.ShowAndFocus();
        win.ApplySettings(_settings);
        win.ApplyHotkey(_settings);
        win.JobsRequested += OpenJobs;

        // 托盘常驻
        _tray = new TrayService(_settings.Hotkey);
        _tray.ShowRequested += win.ShowAndFocus;
        _tray.JobsRequested += OpenJobs;
        _tray.BlackoutRequested += EnterBlackout;
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += ExitApp;
    }

    private BlackoutWindow? _blackoutWin;
    private int? _brightnessBeforeBlackout;

    /// <summary>
    /// 挂机黑屏：全屏纯黑 + 内屏亮度压到最低；任意键 / 鼠标点击退出并恢复亮度。
    /// 亮度读不到（台式机 / 外接屏）也照常黑屏，只是不调光。
    /// </summary>
    private void EnterBlackout()
    {
        if (_blackoutWin != null)
        {
            _blackoutWin.Activate();
            return;
        }

        _brightnessBeforeBlackout = BrightnessService.Capture();

        var bw = new BlackoutWindow();
        _blackoutWin = bw;
        bw.Dismissed += () =>
        {
            _blackoutWin = null;
            RestoreBrightness();
        };

        bw.Enter();            // 先把屏幕盖黑（即时见效）
        BrightnessService.TrySet(0); // 再压亮度（WMI 调用有百毫秒级开销，此时已经全黑）
    }

    /// <summary>恢复进入挂机模式前的亮度；没读到过就什么都不做（幂等）。</summary>
    private void RestoreBrightness()
    {
        if (_brightnessBeforeBlackout is not int brightness) return;
        _brightnessBeforeBlackout = null;
        BrightnessService.TrySet(brightness);
    }

    private JobsWindow? _jobsWin;

    private void OpenJobs()
    {
        if (_jobsWin != null)
        {
            _jobsWin.Activate();
            return;
        }
        _jobsWin = new JobsWindow();
        _jobsWin.Closed += (_, _) => _jobsWin = null;
        _jobsWin.Show();
    }

    private void OpenSettings()
    {
        if (_settingsWin != null)
        {
            _settingsWin.Activate();
            return;
        }
        var sw = new SettingsWindow(_settings);
        sw.Saved += s =>
        {
            _settings = s;
            ThemeService.Apply(s.Theme);
            _mainWin?.ApplySettings(s);
            _mainWin?.ApplyHotkey(s);
            _tray?.UpdateHotkeyLabel(s.Hotkey);
        };
        sw.Closed += (_, _) => _settingsWin = null;
        sw.Show();
    }

    private void ExitApp()
    {
        _blackoutWin?.Close(); // 窗口关闭时恢复亮度
        RestoreBrightness();   // 兜底：窗口已不在也把亮度还原
        _tray?.Dispose();
        // 退出即收尾：daemon 结束全部后台任务（整棵进程树）后自行退出，避免残留
        DaemonClient.Shutdown();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        RestoreBrightness(); // 任何路径退出都不把屏幕留在最暗
        base.OnExit(e);
    }

    internal static void LogCrash(object exception)
    {
        try
        {
            var dir = System.IO.Path.Combine(AppSettings.DataDir, "logs");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log"),
                $"\n===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\n{exception}\n");
        }
        catch { /* 日志写不进去就算了，别再抛 */ }
    }
}
