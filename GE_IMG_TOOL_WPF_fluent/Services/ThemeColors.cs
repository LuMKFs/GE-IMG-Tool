using System.Windows;
using MediaColor = System.Windows.Media.Color;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 供 C# 代码（自绘控件、动态创建的元素）读取主题令牌的入口。
/// XAML 里用 DynamicResource 就够了，但 PreviewCanvas 这类自绘画布没有 XAML 可挂，
/// 只能按需查表。查不到时回退到 Fluent 深色默认值，保证任何情况下都能画出来。
/// </summary>
internal static class ThemeColors
{
    /// <summary>应用底色。</summary>
    public static MediaColor Background => Get("BackgroundColor", MediaColor.FromRgb(0x20, 0x20, 0x20));

    /// <summary>卡片底色（浮出层用）。</summary>
    public static MediaColor CardBackground => Get("CardBackgroundColor", MediaColor.FromRgb(0x2B, 0x2B, 0x2B));

    /// <summary>面板底色。</summary>
    public static MediaColor Surface => Get("SurfaceColor", MediaColor.FromRgb(0x27, 0x27, 0x27));

    /// <summary>当前强调色（随时间/用户选择变化，所以每次都要查）。</summary>
    public static MediaColor Accent => Get("AccentColor", MediaColor.FromRgb(0x42, 0x85, 0xF4));

    /// <summary>主文字色。</summary>
    public static MediaColor TextPrimary => Get("TextPrimaryColor", MediaColor.FromRgb(0xFF, 0xFF, 0xFF));

    /// <summary>次级文字色。</summary>
    public static MediaColor TextSecondary => Get("TextSecondaryColor", MediaColor.FromRgb(0xC8, 0xC8, 0xC8));

    // ---- 图像画布专用令牌（深浅主题都保持深色，见 Themes/Fluent/Tokens.Dark.xaml 的说明）----
    public static MediaColor CanvasBackground => Get("CanvasBackgroundColor", MediaColor.FromRgb(0x15, 0x15, 0x15));
    public static MediaColor CanvasGrid => Get("CanvasGridColor", MediaColor.FromRgb(0x2D, 0x2D, 0x2D));
    public static MediaColor CanvasPrecision => Get("CanvasPrecisionColor", MediaColor.FromRgb(0xFF, 0xA5, 0x00));

    /// <summary>给颜色套一个 alpha（0-255）。</summary>
    public static MediaColor WithAlpha(MediaColor color, byte alpha) =>
        MediaColor.FromArgb(alpha, color.R, color.G, color.B);

    private static MediaColor Get(string key, MediaColor fallback)
    {
        try
        {
            return Application.Current?.TryFindResource(key) switch
            {
                MediaColor color => color,
                System.Windows.Media.SolidColorBrush brush => brush.Color,
                _ => fallback
            };
        }
        catch
        {
            return fallback;
        }
    }
}
