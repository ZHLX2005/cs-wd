using System.Windows;
using System.Windows.Interop;

namespace CsWd;

/// <summary>
/// 挂机黑屏：盖住整个虚拟桌面（多显示器一起黑），隐藏鼠标指针，并抢到前台焦点。
/// 解锁只认「键盘按下」和「鼠标按键按下」；鼠标移动 / 滚轮不算——床边误碰不会解除。
/// </summary>
public partial class BlackoutWindow : Window
{
    // 直接看窗口消息：比 WPF 路由事件可靠（不依赖控件焦点），且能明确忽略 WM_MOUSEMOVE
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmXButtonDown = 0x020B;

    private HwndSource? _source;
    private bool _dismissed;

    public BlackoutWindow()
    {
        InitializeComponent();

        // 虚拟桌面 = 所有显示器拼起来的包围盒
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    /// <summary>窗口已关闭（亮度恢复等收尾由宿主处理）。</summary>
    public event Action? Dismissed;

    /// <summary>显示并抢焦点；任何一次按键 / 点击都会立即关闭。</summary>
    public void Enter()
    {
        Show();
        Activate();
        Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmKeyDown:
            case WmSysKeyDown:
            case WmLButtonDown:
            case WmRButtonDown:
            case WmMButtonDown:
            case WmXButtonDown:
                Dismiss();
                handled = true;
                break;
            // WM_MOUSEMOVE(0x0200) / WM_MOUSEWHEEL 故意不处理：防误碰
        }
        return IntPtr.Zero;
    }

    private void Dismiss()
    {
        if (_dismissed) return;
        _dismissed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _source?.RemoveHook(WndProc);
        _source = null;
        base.OnClosed(e);
        Dismissed?.Invoke();
    }
}
