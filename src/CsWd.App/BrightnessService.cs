using System.Management;

namespace CsWd;

/// <summary>
/// 笔记本内屏亮度（WMI <c>WmiMonitorBrightness</c> / <c>WmiMonitorBrightnessMethods</c>）。
/// 只对支持该 WMI 类的屏幕生效（通常是内屏）；外接显示器 / 驱动不支持时静默跳过——
/// 黑屏窗口本身仍然挡光，不影响挂机模式。
/// </summary>
internal static class BrightnessService
{
    /// <summary>当前亮度（0-100）；读不到返回 null。</summary>
    public static int? Capture()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using var monitor = (ManagementObject)item;
                return Convert.ToInt32(monitor["CurrentBrightness"]);
            }
        }
        catch
        {
            // WMI 不可用：交给调用方继续保持黑屏
        }
        return null;
    }

    /// <summary>把亮度设为 0-100；不支持时返回 false。</summary>
    public static bool TrySet(int percent)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using var monitor = (ManagementObject)item;
                monitor.InvokeMethod("WmiSetBrightness",
                    new object[] { 1u, (byte)Math.Clamp(percent, 0, 100) });
                return true;
            }
        }
        catch
        {
            // 不支持就静默失败，不让挂机模式因为调光失败而崩溃
        }
        return false;
    }
}
