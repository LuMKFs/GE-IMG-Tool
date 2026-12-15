using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace GE_IMG_Tool.Services;

/// <summary>
/// Fluent 风格的模态提示框，用来替代 <see cref="System.Windows.MessageBox"/> 的弹窗调用。
/// </summary>
/// <remarks>
/// <para>
/// 调用形态与 <c>MessageBox.Show</c> 完全对齐，ViewModel 里只需把
/// <c>MessageBox.Show</c> 换成 <c>FluentDialog.Show</c>，参数一个字都不用改。
/// </para>
/// <para>
/// <b>为什么是"铺满 owner 的透明窗口 + 遮罩"，而不是别的东西？</b>
/// WPF 没有 WinUI 的 ContentDialog：它既能盖在宿主内容之上画出 smoke layer，
/// 又自带模态与按钮布局。要在现有工程里得到同样的观感，只有三条路：
/// </para>
/// <list type="number">
/// <item><description>
/// 把卡片插进宿主窗口的视觉树（Adorner / 顶层 Grid）——需要宿主暴露插入点，
/// 而调用点全在 ViewModel 里，ViewModel 拿不到也不该拿到窗口布局，侵入性最大。
/// </description></item>
/// <item><description>
/// 做一个普通的 <c>Window</c> 弹窗——系统边框 + 不透明背景，等于把 Win7 观感换个颜色，
/// 底下没有压暗的宿主，依旧不像 ContentDialog。
/// </description></item>
/// <item><description>
/// <b>本实现</b>：<c>WindowStyle=None</c> + <c>AllowsTransparency=true</c> 的透明窗口，
/// 用 <c>Owner</c> 绑定宿主、把 Left/Top/Width/Height 设成宿主的外框，
/// 于是它"看起来就是宿主内容上的一层"：第一层子元素是整窗遮罩（smoke layer），
/// 卡片在遮罩正中，<c>ShowDialog()</c> 又天然提供模态、禁用宿主输入。
/// </description></item>
/// </list>
/// <para>
/// 这条路的代价只是"窗口是独立 HWND"，而模态 + Owner 关系已经保证它不会被宿主盖住、
/// 也不会跑到别的应用前面去。
/// </para>
/// </remarks>
public static class FluentDialog
{
    // ── 图标字形（Segoe Fluent Icons / Segoe MDL2 Assets 共用同一批码点）──
    private const string GlyphInformation = "\uE946";
    private const string GlyphQuestion = "\uE897";
    private const string GlyphWarning = "\uE7BA";
    private const string GlyphError = "\uEA39";

    /// <summary>
    /// 弹出 Fluent 风格提示框，签名与 <see cref="System.Windows.MessageBox.Show(string, string, MessageBoxButton, MessageBoxImage)"/> 一致。
    /// </summary>
    /// <param name="messageBoxText">正文。</param>
    /// <param name="caption">标题；空字符串时不显示标题行。</param>
    /// <param name="button">按钮组合，决定按钮文案与返回值集合。</param>
    /// <param name="icon">图标；<see cref="MessageBoxImage.None"/> 时不显示。</param>
    /// <param name="defaultResult">
    /// 回车默认按钮（对应 MessageBox 的第 5 个参数）。<see cref="MessageBoxResult.None"/> 表示
    /// 交给主按钮，即与 4 参数调用完全一致的默认行为。
    /// </param>
    /// <returns>用户的选择；按 Esc 或用窗口关闭动作退出时，等价于"取消 / 否"。</returns>
    public static MessageBoxResult Show(
        string messageBoxText,
        string caption = "",
        MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        string text = messageBoxText ?? string.Empty;
        string title = caption ?? string.Empty;

        var app = Application.Current;

        // 没有 WPF 应用实例（例如 Cli.Program 直接驱动 ViewModel 的无界面模式）时，
        // Application.Resources 里没有主题字典，自绘卡片会变成透明空框，
        // 这种情况下退回系统对话框是唯一还能把消息传达出去的做法。
        if (app == null)
        {
            return defaultResult == MessageBoxResult.None
                ? MessageBox.Show(text, title, button, icon)
                : MessageBox.Show(text, title, button, icon, defaultResult);
        }

        // 后台线程（await 之后的续体、网络回调、定时器）直接 new Window / ShowDialog 会抛
        // InvalidOperationException（"调用线程必须为 STA"）。在入口统一转到 UI 线程，
        // 调用点就不必各自 Dispatcher.Invoke，也就不会漏掉某处。
        if (!app.Dispatcher.CheckAccess())
        {
            return app.Dispatcher.Invoke(() => ShowCore(text, title, button, icon, defaultResult));
        }

        return ShowCore(text, title, button, icon, defaultResult);
    }

    private static MessageBoxResult ShowCore(
        string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult)
    {
        var owner = ResolveOwner();
        var dialog = new DialogWindow(text, caption, button, icon, defaultResult, owner);
        dialog.ShowDialog();
        return dialog.Result;
    }

    /// <summary>
    /// 弹窗挂在谁身上：优先当前激活的窗口（用户正在操作谁就盖在谁上面），
    /// 否则退回主窗口。都拿不到时返回 null，由窗口自己居中到屏幕。
    /// </summary>
    private static Window? ResolveOwner()
    {
        var app = Application.Current;
        if (app == null) return null;

        var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible);
        if (active != null) return active;

        return app.MainWindow is { IsVisible: true } main ? main : null;
    }

    // ── 主题画刷 ──
    // 资源存在时一律用 DynamicResource：App.ApplyAccent 换强调色、切深浅主题时弹窗能实时跟随。
    // 资源缺失（旧皮肤缺某个键、主题字典还没挂上）时退回给定值，保证弹窗永远画得出来。

    /// <summary>给元素挂主题画刷，资源缺失时用 <paramref name="fallback"/>。</summary>
    private static void ApplyBrush(FrameworkElement element, DependencyProperty property, string resourceKey, Brush fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush)
            element.SetResourceReference(property, resourceKey);
        else
            element.SetValue(property, fallback);
    }

    /// <summary>语义色（警告 / 错误 / 强调）缺失时按规格退回主文字色。</summary>
    private static void ApplySemanticBrush(FrameworkElement element, DependencyProperty property, string resourceKey)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush)
            element.SetResourceReference(property, resourceKey);
        else
            ApplyBrush(element, property, "TextPrimaryBrush", new SolidColorBrush(ThemeColors.TextPrimary));
    }

    /// <summary>
    /// 遮罩画刷：Fluent 的 token 文件里本来就有 <c>OverlayScrimBrush</c>，优先用它。
    /// 旧皮肤（Themes/Legacy）没有这个键，就按底色明暗自己造一层黑遮罩：
    /// 深色主题 40% 黑、浅色主题 20% 黑——深色底需要更重的遮罩才能把宿主压下去。
    /// </summary>
    private static Brush CreateScrimBrush()
    {
        if (Application.Current?.TryFindResource("OverlayScrimBrush") is Brush scrim)
            return scrim;

        var background = ThemeColors.Background;
        double luminance = (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
        return new SolidColorBrush(luminance < 0.5
            ? Color.FromArgb(0x66, 0, 0, 0)
            : Color.FromArgb(0x33, 0, 0, 0));
    }

    /// <summary>图标 → (字形, 画刷键)。None 不显示图标。</summary>
    private static (string Glyph, string BrushKey)? GlyphFor(MessageBoxImage icon) => icon switch
    {
        // Exclamation/Asterisk/Hand/Stop 在枚举里与 Warning/Information/Error 同值，会一并命中
        MessageBoxImage.Information => (GlyphInformation, "AccentBrush"),
        MessageBoxImage.Question => (GlyphQuestion, "AccentBrush"),
        MessageBoxImage.Warning => (GlyphWarning, "WarningBrush"),
        MessageBoxImage.Error => (GlyphError, "ErrorBrush"),
        _ => null,
    };

    /// <summary>Esc 的语义：等价于"取消 / 否"（与系统对话框一致）。</summary>
    private static MessageBoxResult EscapeResultFor(MessageBoxButton button) => button switch
    {
        MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
        // 只有「确定」一个按钮时没有"取消"可言，Esc 与点击它等价
        _ => MessageBoxResult.OK,
    };

    /// <summary>
    /// 按钮组合 → 按钮列表。<c>Primary</c> 标记主操作（强调色实心 + 回车默认）。
    /// 顺序即 Fluent 约定：次要按钮在左、主按钮在右。
    /// </summary>
    private static List<(string Text, MessageBoxResult Result, bool Primary)> ButtonSpecsFor(MessageBoxButton button) => button switch
    {
        MessageBoxButton.OK => new()
        {
            ("确定", MessageBoxResult.OK, true),
        },
        MessageBoxButton.OKCancel => new()
        {
            ("取消", MessageBoxResult.Cancel, false),
            ("确定", MessageBoxResult.OK, true),
        },
        MessageBoxButton.YesNo => new()
        {
            ("否", MessageBoxResult.No, false),
            ("是", MessageBoxResult.Yes, true),
        },
        MessageBoxButton.YesNoCancel => new()
        {
            ("否", MessageBoxResult.No, false),
            ("取消", MessageBoxResult.Cancel, false),
            ("是", MessageBoxResult.Yes, true),
        },
        // 枚举只有以上四个值，这里只为穷尽 switch 兜底
        _ => new() { ("确定", MessageBoxResult.OK, true) },
    };

    /// <summary>承载卡片的那层透明窗口。</summary>
    private sealed class DialogWindow : Window
    {
        private readonly MessageBoxResult _escapeResult;
        private Button? _defaultButton;

        /// <summary>用户的最终选择；窗口被以任何方式关掉时都落在 Esc 语义上。</summary>
        public MessageBoxResult Result { get; private set; }

        public DialogWindow(
            string text, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, Window? owner)
        {
            _escapeResult = EscapeResultFor(button);
            Result = _escapeResult;

            // 无边框 + 全透明 + 手动定位：这样窗口本身不可见，看到的只有我们画的遮罩和卡片，
            // 效果等于宿主内容上浮出的一层 ContentDialog。
            Title = caption;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;              // 必需，否则 WindowStyle=None 也画不出圆角外的透明区
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Manual;
            WindowStartupLocation = WindowStartupLocation.Manual;

            // 字体走主题令牌并向下继承（Window.FontFamily 会传给所有子 TextBlock / Button）；
            // 键缺失时 SetResourceReference 不生效，保持系统默认字体。
            SetResourceReference(FontFamilyProperty, "ThemeFontFamily");

            Content = BuildContent(text, caption, icon, button, defaultResult);

            ApplyBounds(owner);

            // 句柄创建后再定位一次：跨 DPI 显示器时窗口的缩放比要到这时才确定，
            // 用那时的 DPI 换算才不会把遮罩放偏。
            SourceInitialized += (_, _) => ApplyBounds(owner);
            // 焦点落在默认按钮上，与系统对话框一致（回车/空格都作用在同一个按钮上）
            Loaded += (_, _) => _defaultButton?.Focus();
            PreviewKeyDown += OnPreviewKeyDown;
        }

        /// <summary>把窗口铺满 owner；没有 owner 就铺满屏幕工作区（卡片自然居中）。</summary>
        private void ApplyBounds(Window? owner)
        {
            if (owner is { IsVisible: true })
            {
                // Owner 必须在显示之前设置，且被设的窗口必须已经显示过，否则抛 InvalidOperationException。
                // SourceInitialized 里会再算一次位置，这里避免重复设置同一个 Owner。
                if (Owner != owner) Owner = owner;

                // 优先取 Win32 的真实外框：WPF 的 Left/Top/Width/Height 在窗口最大化时
                // 仍可能停留在"还原态"的值，直接拿来定位，遮罩会盖不住最大化的宿主边缘。
                if (TryGetOwnerScreenRect(owner, out var bounds))
                {
                    Left = bounds.Left;
                    Top = bounds.Top;
                    Width = bounds.Width;
                    Height = bounds.Height;
                    return;
                }

                // 拿不到句柄时的兜底：用 WPF 属性，并注意 Width/Height 可能是 NaN
                // （宿主用 SizeToContent 时就没设过显式尺寸）。
                Left = owner.Left;
                Top = owner.Top;
                Width = double.IsNaN(owner.Width) || owner.Width <= 0 ? owner.ActualWidth : owner.Width;
                Height = double.IsNaN(owner.Height) || owner.Height <= 0 ? owner.ActualHeight : owner.Height;
                return;
            }

            var workArea = SystemParameters.WorkArea;
            Left = workArea.Left;
            Top = workArea.Top;
            Width = workArea.Width;
            Height = workArea.Height;
        }

        /// <summary>
        /// 取 owner 当前真实的屏幕外框（DIP）。GetWindowRect 给的是物理像素，
        /// 按 owner 的缩放比换算成 WPF 的坐标单位，高 DPI 下才不会错位。
        /// </summary>
        private static bool TryGetOwnerScreenRect(Window owner, out Rect bounds)
        {
            bounds = Rect.Empty;

            var hwnd = new WindowInteropHelper(owner).Handle;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect)) return false;

            double width = rect.Right - rect.Left;
            double height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) return false;

            var dpi = VisualTreeHelper.GetDpi(owner);
            bounds = new Rect(
                rect.Left / dpi.DpiScaleX,
                rect.Top / dpi.DpiScaleY,
                width / dpi.DpiScaleX,
                height / dpi.DpiScaleY);
            return true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;

            // Esc = 取消 / 否；回车交给 IsDefault 按钮（见 BuildButtons）
            Result = _escapeResult;
            e.Handled = true;
            Close();
        }

        private UIElement BuildContent(
            string text, string caption, MessageBoxImage icon, MessageBoxButton button, MessageBoxResult defaultResult)
        {
            var root = new Grid();

            // 第一层：铺满整窗的遮罩，把底下的宿主界面压暗（ContentDialog 的 smoke layer）。
            // 它有非空 Background，因此点击会被挡在这里——弹窗是模态的，不应点穿到宿主。
            root.Children.Add(new Border { Background = CreateScrimBrush() });

            // 第二层：留 16 边距的卡片容器。宿主比卡片还窄时（MaxWidth=420 + 这圈边距），
            // 卡片会被可用宽度约束自然收缩，不会被切掉。
            var host = new Grid { Margin = new Thickness(16) };
            host.Children.Add(BuildCard(text, caption, icon, button, defaultResult));
            root.Children.Add(host);

            return root;
        }

        private Border BuildCard(
            string text, string caption, MessageBoxImage icon, MessageBoxButton button, MessageBoxResult defaultResult)
        {
            var stack = new StackPanel();

            var header = BuildHeader(caption, icon);
            if (header != null) stack.Children.Add(header);

            var body = new TextBlock
            {
                Text = text,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                // 标题行缺席时正文顶格
                Margin = new Thickness(0, header != null ? 8 : 0, 0, 0),
            };
            ApplyBrush(body, TextBlock.ForegroundProperty, "TextPrimaryBrush", new SolidColorBrush(ThemeColors.TextPrimary));
            stack.Children.Add(body);

            stack.Children.Add(BuildButtons(button, defaultResult));

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),     // 浮出层档的圆角约定
                BorderThickness = new Thickness(1),
                Padding = new Thickness(24),
                MaxWidth = 420,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = stack,
                // 卡片浮在遮罩之上，需要一点投影才有浮出层的层次（Fluent 的 Dialog 同样有阴影）
                Effect = new DropShadowEffect
                {
                    BlurRadius = 16,
                    ShadowDepth = 2,
                    Opacity = 0.3,
                    Direction = 270,                    // 270 = 向下
                    Color = Colors.Black,
                },
            };
            ApplyBrush(card, Border.BackgroundProperty, "CardBackgroundBrush", new SolidColorBrush(ThemeColors.CardBackground));
            ApplyBrush(card, Border.BorderBrushProperty, "BorderBrush", new SolidColorBrush(ThemeColors.TextSecondary));

            return card;
        }

        /// <summary>标题行：图标 + 标题。两者都没有就返回 null（不占位、不留多余间距）。</summary>
        private static UIElement? BuildHeader(string caption, MessageBoxImage icon)
        {
            var glyph = GlyphFor(icon);
            bool hasTitle = !string.IsNullOrWhiteSpace(caption);
            if (glyph == null && !hasTitle) return null;

            // 两列布局（Auto + *）而不是横向 StackPanel：横向 StackPanel 会以无限宽测量子元素，
            // 长标题永远不会换行，最后被卡片的 MaxWidth 裁掉。
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconBlock = new TextBlock
            {
                Text = glyph?.Glyph ?? string.Empty,
                // 图标字体把 Segoe MDL2 Assets 放第一位：Win10 / Win11 都有它，码点与
                // Segoe Fluent Icons 相同。反过来（Fluent Icons 优先）在 Win10 上要靠字体回退，
                // 实测在自绘标题栏那条路径上会退化成缺字形方块，这里不再冒这个险。
                FontFamily = new FontFamily("Segoe MDL2 Assets, Segoe Fluent Icons"),
                FontSize = 20,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, hasTitle ? 12 : 0, 0),
                Visibility = glyph == null ? Visibility.Collapsed : Visibility.Visible,
            };
            if (glyph != null)
                ApplySemanticBrush(iconBlock, TextBlock.ForegroundProperty, glyph.Value.BrushKey);
            Grid.SetColumn(iconBlock, 0);
            grid.Children.Add(iconBlock);

            var title = new TextBlock
            {
                Text = caption,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed,
            };
            ApplyBrush(title, TextBlock.ForegroundProperty, "TextPrimaryBrush", new SolidColorBrush(ThemeColors.TextPrimary));
            Grid.SetColumn(title, 1);
            grid.Children.Add(title);

            return grid;
        }

        /// <summary>按钮行：右对齐、间距 8，次要按钮在左、主按钮在右。</summary>
        private UIElement BuildButtons(MessageBoxButton button, MessageBoxResult defaultResult)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 20, 0, 0),
            };

            Button? primary = null;
            Button? explicitDefault = null;

            foreach (var (text, result, isPrimary) in ButtonSpecsFor(button))
            {
                var btn = new Button
                {
                    Content = text,
                    MinWidth = 88,
                    Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 0),
                };
                // 主按钮 = 强调色实心，次要按钮 = 描边。样式键缺失时退化成系统默认按钮，仍然可用。
                btn.SetResourceReference(StyleProperty, isPrimary ? "PclFilledButton" : "PclOutlinedButton");

                var chosen = result;
                btn.Click += (_, _) =>
                {
                    Result = chosen;
                    Close();
                };

                if (isPrimary) primary = btn;
                if (result == defaultResult) explicitDefault = btn;

                row.Children.Add(btn);
            }

            // 回车 = 主按钮；调用点显式指定了默认按钮（MessageBox 的第 5 个参数）时以它为准。
            _defaultButton = explicitDefault ?? primary;
            if (_defaultButton != null) _defaultButton.IsDefault = true;

            return row;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
}
