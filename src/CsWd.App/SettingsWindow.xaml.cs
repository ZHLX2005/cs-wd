using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CsWd;

public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    /// <summary>保存成功后触发（App 据此重注册热键、切主题、更新托盘文案）。</summary>
    public event Action<AppSettings>? Saved;

    private readonly AppSettings _settings;
    private string _pendingHotkey;
    private string _pendingJobsHotkey;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _pendingHotkey = settings.Hotkey;
        _pendingJobsHotkey = settings.JobsHotkey;

        HotkeyBox.Text = _pendingHotkey;
        JobsHotkeyBox.Text = _pendingJobsHotkey;
        AutoStartTgl.IsChecked = settings.AutoStart;
        SilentStartTgl.IsChecked = settings.SilentStart;
        (settings.Theme == ThemeService.Light ? LightRb : DarkRb).IsChecked = true;
        DataDirText.Text = AppSettings.DataDir;

        // 打开方式下拉：顺序即 PathLauncher.Presets 的索引
        foreach (var p in PathLauncher.Presets)
        {
            PrimaryCombo.Items.Add(p.Label);
            SecondaryCombo.Items.Add(p.Label);
        }
        PrimaryCombo.SelectedIndex = PathLauncher.IndexOf(PathLauncher.Parse(settings.OpenPrimary));
        SecondaryCombo.SelectedIndex = PathLauncher.IndexOf(PathLauncher.Parse(settings.OpenSecondary));
        CustomBox.Text = settings.OpenCustomCommand;
        UpdateCustomBoxState();
        (settings.CommandMode == AppSettings.SingletonMode ? SingletonRb : PrototypeRb).IsChecked = true;
    }

    // ---- 热键录制（两个输入框共用一套逻辑）----

    private const string RecordTip = "点击输入框后按下想要的组合键（需包含 Ctrl/Alt/Win 修饰），Esc 取消录制";
    private const string RecordingTip = "正在录制：按下组合键（需含 Ctrl/Alt/Win），Esc 取消";

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e) => BeginRecord(HotkeyBox, HotkeyHint);
    private void JobsHotkeyBox_GotFocus(object sender, RoutedEventArgs e) => BeginRecord(JobsHotkeyBox, JobsHotkeyHint);

    private void BeginRecord(Wpf.Ui.Controls.TextBox box, TextBlock hint)
    {
        hint.Text = RecordingTip;
        box.Clear();
    }

    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e) => EndRecord(HotkeyBox, HotkeyHint, _pendingHotkey);
    private void JobsHotkeyBox_LostFocus(object sender, RoutedEventArgs e) => EndRecord(JobsHotkeyBox, JobsHotkeyHint, _pendingJobsHotkey);

    private void EndRecord(Wpf.Ui.Controls.TextBox box, TextBlock hint, string pending)
    {
        box.Text = pending;
        hint.Text = RecordTip;
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        RecordKey(e, HotkeyBox, HotkeyHint, isJobs: false);

    private void JobsHotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        RecordKey(e, JobsHotkeyBox, JobsHotkeyHint, isJobs: true);

    private void RecordKey(System.Windows.Input.KeyEventArgs e, Wpf.Ui.Controls.TextBox box,
        TextBlock hint, bool isJobs)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (HotkeyPresets.IsModifier(key)) return; // 只按了修饰键，等主键

        if (key == Key.Escape) // 取消录制
        {
            Keyboard.ClearFocus();
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            return;
        }
        if (key is Key.Tab or Key.Return or Key.Enter) return;

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
        {
            hint.Text = "需要至少一个修饰键（Ctrl / Alt / Win，Shift 可叠加）";
            return;
        }

        var hotkey = HotkeyPresets.Format(mods, key);
        if (isJobs) _pendingJobsHotkey = hotkey; else _pendingHotkey = hotkey;
        box.Text = hotkey;
        hint.Text = "已录入，点击「保存」生效";
        Keyboard.ClearFocus();
        box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
    }

    // ---- 保存 ----

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var hotkey = string.IsNullOrWhiteSpace(HotkeyBox.Text) ? _pendingHotkey : HotkeyBox.Text;
        if (!HotkeyPresets.TryParse(hotkey, out _, out _))
        {
            HotkeyHint.Text = $"无法解析热键「{hotkey}」";
            return;
        }

        var jobsHotkey = string.IsNullOrWhiteSpace(JobsHotkeyBox.Text) ? _pendingJobsHotkey : JobsHotkeyBox.Text;
        if (!HotkeyPresets.TryParse(jobsHotkey, out _, out _))
        {
            JobsHotkeyHint.Text = $"无法解析热键「{jobsHotkey}」";
            return;
        }

        _settings.Hotkey = hotkey;
        _settings.JobsHotkey = jobsHotkey;
        _settings.Theme = (LightRb.IsChecked == true) ? ThemeService.Light : ThemeService.Dark;
        _settings.AutoStart = AutoStartTgl.IsChecked == true;
        _settings.SilentStart = SilentStartTgl.IsChecked == true;
        _settings.OpenPrimary = PresetAt(PrimaryCombo.SelectedIndex).ToString();
        _settings.OpenSecondary = PresetAt(SecondaryCombo.SelectedIndex).ToString();
        _settings.OpenCustomCommand = (CustomBox.Text ?? "").Trim();
        _settings.CommandMode = SingletonRb.IsChecked == true
            ? AppSettings.SingletonMode : AppSettings.PrototypeMode;
        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            HotkeyHint.Text = $"保存失败：{ex.Message}";
            return;
        }

        Saved?.Invoke(_settings);
        Close();
    }

    // ---- 打开方式 ----

    private void OpenWith_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCustomBoxState();

    /// <summary>只有某一侧选中「自定义命令」时才让模板框可编辑。</summary>
    private void UpdateCustomBoxState()
    {
        if (CustomBox is null || PrimaryCombo is null || SecondaryCombo is null) return; // InitializeComponent 期间
        CustomBox.IsEnabled =
            PresetAt(PrimaryCombo.SelectedIndex) == OpenWith.Custom ||
            PresetAt(SecondaryCombo.SelectedIndex) == OpenWith.Custom;
    }

    /// <summary>越界索引按第一项（资源管理器）处理，避免空选择写坏配置。</summary>
    private static OpenWith PresetAt(int index) =>
        index >= 0 && index < PathLauncher.Presets.Length
            ? PathLauncher.Presets[index].Kind
            : OpenWith.Explorer;

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>清空命令 / 链接历史（daemon op，异步 fire-and-forget）。</summary>
    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await DaemonClient.RequestAsync(new { op = "clear_history" });
            ClearHistoryBtn.Content = "已清空";
        }
        catch (Exception ex)
        {
            ClearHistoryBtn.Content = "清空失败";
            HotkeyHint.Text = $"清空历史失败：{ex.Message}";
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        OpenDir(Path.Combine(AppSettings.DataDir, "logs"));

    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenDir(AppSettings.DataDir);

    private static void OpenDir(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}
