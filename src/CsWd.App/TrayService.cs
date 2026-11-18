using System.Drawing;
using System.Windows.Forms;

namespace CsWd;

/// <summary>
/// 系统托盘：常驻图标 + 右键菜单（唤起 / 后台任务 / 挂机黑屏 / 设置 / 退出）+ 左键唤起。
/// 图标在内存绘制，不依赖资产文件。
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _showItem;

    public event Action? ShowRequested;
    public event Action? JobsRequested;
    public event Action? BlackoutRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayService(string hotkeyLabel)
    {
        _icon = new NotifyIcon
        {
            Text = $"cs-wd（{hotkeyLabel}）",
            Icon = CreateIcon(),
            Visible = true,
        };

        _showItem = new ToolStripMenuItem($"唤起（{hotkeyLabel}）");
        _showItem.Click += (_, _) => ShowRequested?.Invoke();

        var jobsItem = new ToolStripMenuItem("后台任务…");
        jobsItem.Click += (_, _) => JobsRequested?.Invoke();

        var blackoutItem = new ToolStripMenuItem("挂机黑屏（任意键 / 点击退出）");
        blackoutItem.Click += (_, _) => BlackoutRequested?.Invoke();

        var settingsItem = new ToolStripMenuItem("设置…");
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _icon.ContextMenuStrip = new ContextMenuStrip();
        _icon.ContextMenuStrip.Items.Add(_showItem);
        _icon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        _icon.ContextMenuStrip.Items.Add(jobsItem);
        _icon.ContextMenuStrip.Items.Add(blackoutItem);
        _icon.ContextMenuStrip.Items.Add(settingsItem);
        _icon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        _icon.ContextMenuStrip.Items.Add(exitItem);
        // 只认左键：NotifyIcon.Click 左右键都会触发（右键先触发 Click 再弹菜单），
        // 会把「右键开菜单」误当成唤起。改用 MouseClick 判 Button，右键交给 ContextMenuStrip。
        // 重复唤起幂等，双击也无副作用。
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowRequested?.Invoke();
        };
    }

    /// <summary>设置页改热键后同步菜单文案。</summary>
    public void UpdateHotkeyLabel(string hotkey)
    {
        _showItem.Text = $"唤起（{hotkey}）";
        _icon.Text = $"cs-wd（{hotkey}）";
    }

    /// <summary>取 assets/cs-wd.ico 里的托盘尺寸帧；取不到就退回 exe 内嵌图标。</summary>
    private static Icon CreateIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/cs-wd.ico"));
            if (res?.Stream is not null)
            {
                using var stream = res.Stream;
                // 托盘用小尺寸帧（16/20，随系统 DPI）
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // 打包资源缺失时走回退
        }

        // 回退：exe 自身的图标（csproj ApplicationIcon 同一资产）
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe)) return Icon.ExtractAssociatedIcon(exe)!;
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
