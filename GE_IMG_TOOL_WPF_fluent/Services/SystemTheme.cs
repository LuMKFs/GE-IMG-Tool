using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 读取并监听 Windows 的“颜色”设置（设置 → 个性化 → 颜色）。
///
/// 两件事：
///   1. 模式（浅色 / 深色）：AppsUseLightTheme
///   2. 主题色（强调色）：DWM\AccentColor（ABGR）
///
/// 监听用 <c>WM_SETTINGCHANGE</c> 且 lParam 为 <c>ImmersiveColorSet</c>——
/// 这是系统在深色/浅色切换或改主题色时广播的消息，
/// 不需要额外的程序集（比 SystemEvents 或轮询注册表都干净）。
/// </summary>
internal static class SystemTheme
{
    private const int WmSettingChange = 0x001A;
    private static readonly HashSet<IntPtr> Hooked = [];

    /// <summary>系统当前是不是浅色模式。</summary>
    public static bool IsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value) return value != 0;
        }
        catch
        {
            // 读不到就按浅色处理（Win10/11 的默认值）
        }
        return true;
    }

    /// <summary>系统主题色（强调色）。</summary>
    public static Color GetAccentColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int raw)
            {
                // DWM 的 AccentColor 是 ABGR：低字节是红
                var value = unchecked((uint)raw);
                var r = (byte)(value & 0xFF);
                var g = (byte)((value >> 8) & 0xFF);
                var b = (byte)((value >> 16) & 0xFF);
                if (r + g + b > 30) return Color.FromRgb(r, g, b);
            }
        }
        catch
        {
        }

        try
        {
            return SystemParameters.WindowGlassColor;
        }
        catch
        {
            return Color.FromRgb(0x00, 0x78, 0xD4);
        }
    }

    public static string GetAccentHex()
    {
        var color = GetAccentColor();
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    /// <summary>挂上系统外观变化监听。每个窗口只挂一次，回调可能来自任意窗口的消息。</summary>
    public static void Watch(Window window, Action onChanged)
    {
        try
        {
            if (PresentationSource.FromVisual(window) is not HwndSource source) return;
            if (!Hooked.Add(source.Handle)) return;
            source.AddHook((IntPtr _, int msg, IntPtr _, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WmSettingChange)
                {
                    var area = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
                    if (string.IsNullOrEmpty(area) ||
                        area.Contains("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                    {
                        onChanged();
                    }
                }
                return IntPtr.Zero;
            });
        }
        catch
        {
            // 挂不上就退化成“只在启动时读一次”
        }
    }
}
