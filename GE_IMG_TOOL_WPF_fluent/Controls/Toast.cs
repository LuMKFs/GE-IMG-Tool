using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.Controls;

/// <summary>
/// 轻量 Toast 通知管理器。在指定 Panel 中显示自动消失的消息条。
/// Fluent 化要点：底色/文字/描边全部取自主题令牌，因此浅色主题下不再是“黑底白字”；
/// 左侧的语义色条跟随主题的语义色，Info 类型跟随用户选择的强调色。
/// </summary>
public static class Toast
{
    private static Panel? _container;
    private static readonly DispatcherTimer _cleanup = new() { Interval = TimeSpan.FromSeconds(0.5) };

    public static void Initialize(Panel container)
    {
        _container = container;
        _cleanup.Tick += CleanupTick;
        _cleanup.Start();
    }

    public enum ToastType { Info, Success, Warning, Error }

    public static void Show(string message, ToastType type = ToastType.Info, double duration = 3.0)
    {
        if (_container == null) return;
        _container.Dispatcher.Invoke(() =>
        {
            var toast = CreateToast(message, type);
            _container.Children.Add(toast);

            // 入场动画
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.2));
            toast.BeginAnimation(UIElement.OpacityProperty, fadeIn);

            // 定时移除
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(duration) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.3));
                fadeOut.Completed += (_, _) =>
                {
                    _container.Children.Remove(toast);
                    ReorderToasts();
                };
                toast.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            };
            timer.Start();
            ReorderToasts();
        });
    }

    /// <summary>按语义取色：Info 跟随强调色，其余取主题语义色。</summary>
    private static Brush AccentStripe(ToastType type)
    {
        var key = type switch
        {
            ToastType.Success => "SuccessBrush",
            ToastType.Warning => "WarningBrush",
            ToastType.Error => "ErrorBrush",
            _ => "AccentBrush"
        };
        if (Application.Current?.TryFindResource(key) is Brush brush) return brush;
        return new SolidColorBrush(ThemeColors.Accent);
    }

    private static Brush Themed(string key, Color fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static FontFamily ThemedFont()
        => Application.Current?.TryFindResource("ThemeFontFamily") as FontFamily
           ?? new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");

    private static Border CreateToast(string message, ToastType type)
    {
        var text = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = Themed("TextPrimaryBrush", ThemeColors.TextPrimary),
            FontFamily = ThemedFont(),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280,
        };

        return new Border
        {
            // Fluent 的浮出层观感：卡片底色 + 1px 描边 + 圆角 4 + 轻投影
            Background = Themed("CardBackgroundBrush", ThemeColors.CardBackground),
            BorderBrush = Themed("BorderBrush", ThemeColors.TextSecondary),
            BorderThickness = new Thickness(1, 1, 1, 1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = new Grid
            {
                // 左侧 3 DIP 语义色条
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(3) },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                },
                Children =
                {
                    new Border
                    {
                        Background = AccentStripe(type),
                        CornerRadius = new CornerRadius(1.5),
                        Margin = new Thickness(0, 0, 9, 0),
                    },
                    Place(text, 1)
                }
            },
            Opacity = 0,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.24,
                Color = Colors.Black,
            }
        };
    }

    private static TextBlock Place(TextBlock child, int column)
    {
        Grid.SetColumn(child, column);
        return child;
    }

    private static void ReorderToasts()
    {
        // StackPanel 自动排列子元素，无需手动定位
    }

    private static void CleanupTick(object? sender, EventArgs e)
    {
        // 定期清理已不可见的 toast（防泄漏）
        if (_container == null) return;
        var toRemove = _container.Children.OfType<UIElement>()
            .Where(c => c.Opacity == 0).ToList();
        foreach (var item in toRemove)
            _container.Children.Remove(item);
    }
}
