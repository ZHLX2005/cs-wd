using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace CsWd;

public partial class MainWindow : Window
{
    private HotkeyService? _hotkey;
    private HotkeyService? _jobsHotkey;
    private bool _hooked;
    private int _seq;
    private AppSettings _settings = new();

    /// <summary>命令模式前缀：`!` 后面的内容转后台执行（替代旧的 `>`）。</summary>
    private const string CmdPrefix = "!";

    /// <summary>后台任务热键按下（App 据此打开后台窗口）。</summary>
    public event Action? JobsRequested;

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>保存设置引用——打开方式在每次执行时才读取，改完即时生效。</summary>
    public void ApplySettings(AppSettings settings) => _settings = settings;

    /// <summary>按设置注册/更换全局热键（主唤起 + 后台任务）。失败时各自回退默认。</summary>
    public void ApplyHotkey(AppSettings settings)
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();

        if (!_hooked)
        {
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProcHook);
            _hooked = true;
        }

        _hotkey?.Dispose();
        _hotkey = RegisterOrFallback(hwnd, settings.Hotkey, HotkeyService.ModAlt, 0x20u,
            HotkeyService.MainHotkeyId, "Alt+Space");

        _jobsHotkey?.Dispose();
        _jobsHotkey = RegisterOrFallback(hwnd, settings.JobsHotkey,
            HotkeyService.ModControl | HotkeyService.ModShift, 0x4Au /* J */,
            HotkeyService.JobsHotkeyId, "Ctrl+Shift+J");
    }

    /// <summary>注册一个全局热键；解析失败或被占用都回退到给定默认组合。</summary>
    private HotkeyService? RegisterOrFallback(IntPtr hwnd, string spec, uint defMods, uint defVk,
        int id, string defLabel)
    {
        if (!HotkeyPresets.TryParse(spec, out var mods, out var vk))
            (mods, vk) = (defMods, defVk);
        try
        {
            return new HotkeyService(hwnd, mods, vk, id);
        }
        catch
        {
            try
            {
                return new HotkeyService(hwnd, defMods, defVk, id);
            }
            catch
            {
                StatusText.Text = $"热键 {spec} 与默认 {defLabel} 均被占用，未注册";
                return null;
            }
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == HotkeyService.WmHotkey)
        {
            switch (wParam.ToInt32())
            {
                case HotkeyService.JobsHotkeyId:
                    JobsRequested?.Invoke();
                    break;
                default:
                    ToggleVisibility();
                    break;
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ---- 唤起 / 隐藏 ----

    private void ToggleVisibility()
    {
        if (IsVisible) Hide();
        else ShowAndFocus();
    }

    public void ShowAndFocus()
    {
        PositionOnActiveScreen();
        Show();
        Activate();
        InputBox.Clear();
        StatusText.Text = DaemonClient.Alive ? "ready" : "daemon 未启动";
        _ = RefreshAsync();
        InputBox.Focus();
    }

    private void PositionOnActiveScreen()
    {
        var wa = SystemParameters.WorkArea; // MVP：主屏工作区
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + wa.Height * 0.18;
    }

    private void Window_Deactivated(object sender, EventArgs e) => Hide();

    // ---- 输入与搜索 ----

    private async void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = string.IsNullOrEmpty(InputBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        var cmdText = InputBox.Text.StartsWith(CmdPrefix) ? InputBox.Text[1..].Trim() : "";
        ModeHint.Text = InputBox.Text.StartsWith(CmdPrefix)
            ? (cmdText.Length == 0 ? "历史命令" : "后台执行") : "";
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        int seq = ++_seq;
        string q = InputBox.Text.Trim();
        var items = new List<ResultItem>();
        try
        {
            if (q.StartsWith(CmdPrefix))
            {
                var cmd = q[1..].Trim();
                // 即时命令永远排第一（用户输入什么就执行什么）
                if (cmd.Length > 0) items.Add(ResultItem.RunCommand(cmd));

                // 正在运行的后台任务（monitor 项），排在历史命令之前
                items.AddRange(await FetchRunningJobsAsync(cmd));

                // 命令模式：拉历史命令。空输入=列出全部，有输入=子串匹配，去重后置后。
                var hist = await DaemonClient.RequestAsync(new
                {
                    op = "history", kind = "command", query = cmd, limit = 30
                });
                AppendHistoryCommands(items, hist);
            }
            else
            {
                var data = await DaemonClient.RequestAsync(new { op = "search", query = q });
                var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in data.GetProperty("items").EnumerateArray())
                {
                    // daemon 未带 kind 时按旧的「目录」处理，保持向后兼容
                    var kind = it.TryGetProperty("kind", out var k) ? k.GetString() ?? "directory" : "directory";
                    if (kind == "link")
                    {
                        var title = it.GetProperty("title").GetString() ?? "";
                        var url = it.GetProperty("url").GetString() ?? "";
                        var subtitle = it.TryGetProperty("subtitle", out var sb) ? sb.GetString() ?? "" : "";
                        if (url.Length == 0 || !seenLinks.Add(url)) continue;
                        items.Add(ResultItem.Link(title, url, subtitle));
                    }
                    else if (kind == "command")
                    {
                        var past = it.GetProperty("cmd").GetString() ?? "";
                        var sub = it.TryGetProperty("subtitle", out var sb) ? sb.GetString() ?? "" : "";
                        if (past.Length > 0) items.Add(ResultItem.Command(past, sub));
                    }
                    else
                    {
                        var path = it.GetProperty("path").GetString() ?? "";
                        var count = it.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
                        items.Add(ResultItem.Directory(path, count));
                    }
                }

                // 正在运行的后台任务也作为搜索结果（monitor 项），排在静态结果之后
                items.AddRange(await FetchRunningJobsAsync(q));

                // 无输入时也列出历史命令（排在最近目录 / 运行中任务之后）
                if (q.Length == 0)
                {
                    try
                    {
                        var hist = await DaemonClient.RequestAsync(new
                        {
                            op = "history", kind = "command", query = "", limit = 20
                        });
                        AppendHistoryCommands(items, hist);
                    }
                    catch { /* 历史拉不到不影响目录结果 */ }
                }

                // 直接输入一个已存在的目录路径时也能打开：搜索结果不必依赖历史 / VSCode 最近
                AddTypedPath(items, q);
            }
        }
        catch (Exception ex)
        {
            items.Add(ResultItem.Error($"daemon 不可用：{ex.Message}"));
        }
        if (seq != _seq) return; // 过期响应

        ResultList.ItemsSource = items;
        if (items.Count > 0) ResultList.SelectedIndex = 0;
    }

    /// <summary>把 daemon 的 history 响应追加成历史命令项（与已有命令去重）。</summary>
    private static void AppendHistoryCommands(List<ResultItem> items, JsonElement hist)
    {
        if (!hist.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var it in arr.EnumerateArray())
        {
            var past = it.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";
            if (past.Length == 0) continue;
            if (items.Any(i => string.Equals(i.Cmd, past, StringComparison.OrdinalIgnoreCase))) continue;
            var sub = it.TryGetProperty("subtitle", out var sb) ? sb.GetString() ?? "" : "";
            items.Add(ResultItem.Command(past, sub));
        }
    }

    /// <summary>
    /// 正在运行的后台任务（monitor 项）。query 为空列全部，否则按命令子串过滤；
    /// 查不到（daemon 不可用）时返回空表，不影响其它结果。
    /// </summary>
    private static async Task<List<ResultItem>> FetchRunningJobsAsync(string query)
    {
        var items = new List<ResultItem>();
        JsonElement data;
        try
        {
            data = await DaemonClient.RequestAsync(new { op = "jobs" });
        }
        catch
        {
            return items;
        }
        if (!data.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array) return items;

        foreach (var j in arr.EnumerateArray())
        {
            if (j.TryGetProperty("exited", out var ex) && ex.ValueKind == JsonValueKind.True) continue;
            var cmd = j.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";
            if (cmd.Length == 0) continue;
            if (query.Length > 0 && !cmd.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var id = j.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
            long? pid = j.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : null;
            var log = j.TryGetProperty("log", out var l) ? l.GetString() ?? "" : "";
            items.Add(ResultItem.RunningJob(id, cmd, pid, log, JobMemory.Short(j)));
            if (items.Count >= 10) break; // 列表不虚拟化，给 monitor 项设个上限
        }
        return items;
    }

    /// <summary>
    /// 输入的直接是存在的目录路径时，把它作为首条结果插入：
    /// 打开路径不必依赖历史记录 / VSCode 最近。
    /// </summary>
    private static void AddTypedPath(List<ResultItem> items, string query)
    {
        var path = query.Trim().Trim('"');
        if (!Path.IsPathRooted(path) || !Directory.Exists(path)) return;

        var normalized = path.TrimEnd('\\', '/');
        if (items.Any(i => i.Kind == ResultKind.Directory &&
                           string.Equals(i.Path.TrimEnd('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase)))
            return;

        items.Insert(0, ResultItem.DirectPath(path));
    }

    // ---- 键盘 ----

    private void InputBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(+1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                _ = ExecuteCurrent(secondary: Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control));
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (ResultList.Items.Count == 0) return;
        int i = Math.Clamp(ResultList.SelectedIndex + delta, 0, ResultList.Items.Count - 1);
        ResultList.SelectedIndex = i;
        ResultList.ScrollIntoView(ResultList.SelectedItem);
    }

    private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _ = ExecuteCurrent();

    /// <summary>单击运行中任务 → 日志预览；Ctrl + 左键点击目录项 → 用「Ctrl+点击」配置的方式打开。</summary>
    private void ResultList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ResultList.ContainerFromElement(e.OriginalSource as System.Windows.DependencyObject) is not ListBoxItem { Content: ResultItem it }) return;

        if (it.Kind == ResultKind.Job)
        {
            OpenJobPreview(it);
            e.Handled = true;
            return;
        }

        if (!Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)) return;
        if (it.Kind != ResultKind.Directory) return;
        OpenPath(it.Path, secondary: true);
        e.Handled = true;
    }

    // ---- 执行 ----

    private async Task ExecuteCurrent(bool secondary = false)
    {
        if (ResultList.SelectedItem is not ResultItem it) return;
        try
        {
            switch (it.Kind)
            {
                case ResultKind.Directory:
                {
                    // 打开方式由设置决定：Enter/双击 走主方式，Ctrl+Enter/Ctrl+点击 走副方式
                    _ = DaemonClient.RequestAsync(new { op = "record", path = it.Path });
                    OpenPath(it.Path, secondary);
                    Hide();
                    break;
                }
                case ResultKind.RunCommand:
                case ResultKind.Command:
                {
                    // 即时命令与历史命令都走后台执行；daemon 的 run 自动记入命令历史。
                    // mode 来自设置：prototype=每次新起一个，singleton=同命令先结束旧实例
                    var data = await DaemonClient.RequestAsync(new
                    {
                        op = "run", cmd = it.Cmd, mode = _settings.CommandMode
                    });
                    var job = data.GetProperty("job");
                    int id = job.GetProperty("id").GetInt32();
                    int? pid = job.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
                    string log = job.TryGetProperty("log", out var l) ? l.GetString() ?? "" : "";
                    StatusText.Text = $"job #{id} 已转后台 (pid {pid})  日志: {log}";
                    break;
                }
                case ResultKind.Job:
                    // 运行中任务的 monitor 项：只看日志，绝不重新执行
                    OpenJobPreview(it);
                    break;
                case ResultKind.Link:
                {
                    // 记录打开过的链接（fire-and-forget），供后续优先匹配
                    _ = DaemonClient.RequestAsync(new
                    {
                        op = "record_activity", kind = "link", value = it.Url, title = it.Title
                    });
                    // UseShellExecute=true → 交给系统默认浏览器，不硬编码 chrome/edge
                    Process.Start(new ProcessStartInfo(it.Url) { UseShellExecute = true });
                    Hide();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"错误：{ex.Message}";
        }
    }

    /// <summary>打开运行中任务的日志预览（前 5 行 + 后 5 行），不重新执行命令。</summary>
    private void OpenJobPreview(ResultItem it)
    {
        // 搜索框是 Topmost，不先隐藏会盖住预览窗
        Hide();
        new JobPreviewWindow(it.JobId, it.Cmd, it.LogPath).Show();
    }

    /// <summary>按设置里的主/副打开方式打开文件夹。</summary>
    private void OpenPath(string path, bool secondary)
    {
        var kind = PathLauncher.Parse(secondary ? _settings.OpenSecondary : _settings.OpenPrimary);
        PathLauncher.Open(path, kind, _settings.OpenCustomCommand);
    }
}
