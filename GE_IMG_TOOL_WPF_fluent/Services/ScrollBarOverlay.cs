using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GE_IMG_Tool.Services;

/// <summary>
/// Fluent 的“覆盖式滚动条”行为。
///
/// WinUI 的滚动条平时几乎看不见，鼠标移上去或滚动时才浮出来——WPF 的默认行为是常驻，
/// 这是最容易暴露“这是老 WPF 应用”的一处细节。
///
/// 做法：全局挂 ScrollViewer 的类处理器（不用改任何 XAML），
/// 滚动时把 PART_VerticalScrollBar / PART_HorizontalScrollBar 淡入，
/// 空闲 1.2 秒后淡回半透明。鼠标停在滚动区域内则一直保持可见。
///
/// 半透明而不是完全隐藏，是有意的保守取值：万一某个 ScrollViewer 没被处理到，
/// 滚动条仍然是可见的，不会出现“滚不动也看不见”的可用性问题。
/// </summary>
internal static class ScrollBarOverlay
{
    private const double IdleOpacity = 0.45;
    private const double ActiveOpacity = 1.0;
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(1200);

    private static readonly Dictionary<ScrollBar, DispatcherTimer> IdleTimers = [];

    public static void Initialize()
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((sender, _) => Flash(sender as ScrollViewer, keepVisible: false)));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), Mouse.MouseEnterEvent,
            new MouseEventHandler((sender, _) => Flash(sender as ScrollViewer, keepVisible: true)));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), Mouse.MouseLeaveEvent,
            new MouseEventHandler((sender, _) => Flash(sender as ScrollViewer, keepVisible: false)));
    }

    private static void Flash(ScrollViewer? viewer, bool keepVisible)
    {
        if (viewer is null) return;
        foreach (var bar in EnumerateBars(viewer))
        {
            Fade(bar, ActiveOpacity);
            if (keepVisible) StopTimer(bar);
            else RestartTimer(bar);
        }
    }

    private static IEnumerable<ScrollBar> EnumerateBars(ScrollViewer viewer)
    {
        // 模板还没套上时 FindName 会是 null，直接跳过（滚动过程中还会再触发）
        if (viewer.Template?.FindName("PART_VerticalScrollBar", viewer) is ScrollBar vertical) yield return vertical;
        if (viewer.Template?.FindName("PART_HorizontalScrollBar", viewer) is ScrollBar horizontal) yield return horizontal;
    }

    private static void Fade(ScrollBar bar, double to)
    {
        var animation = new DoubleAnimation(to, FadeDuration)
        {
            FillBehavior = FillBehavior.HoldEnd,
        };
        bar.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    private static void StopTimer(ScrollBar bar)
    {
        if (IdleTimers.TryGetValue(bar, out var timer)) timer.Stop();
    }

    private static void RestartTimer(ScrollBar bar)
    {
        if (!IdleTimers.TryGetValue(bar, out var timer))
        {
            timer = new DispatcherTimer { Interval = IdleDelay };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Fade(bar, IdleOpacity);
            };
            IdleTimers[bar] = timer;
        }
        timer.Stop();
        timer.Start();
    }
}
