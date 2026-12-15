using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 自绘 Fluent 标题栏。
///
/// 参考实现（WinUI 3 的 SuperCalc）用 ExtendsContentIntoTitleBar + 32 DIP 自绘标题栏，
/// WPF 没有这个属性，等价做法是 WindowChrome + WindowStyle=None：
///   · CaptionHeight=32 的整条区域由系统按“标题栏”处理（拖动、双击最大化、贴边吸附全都保留）
///   · 右侧三个窗口按钮自绘，并用 IsHitTestVisibleInChrome 从标题栏区域里“抠”出来
///   · 客户区高度保持不变（窗口 Height 加 32），所以内容布局一点没动
///
/// 只在 Loaded 时挂一次，对所有窗口生效；AllowsTransparency 的分层窗口跳过
/// （它自己已经是无边框卡片，WindowChrome 与分层窗口不能叠加）。
/// </summary>
internal static class FluentWindowChrome
{
    private const double CaptionHeight = 32;
    private const string AttachedTag = "FluentChrome";

    // ==================== 窗口按钮的图形 ====================
    // 刻意不用图标字体：Win10 上没有 Segoe Fluent Icons（Win11 才有），
    // 字体回退一旦不生效就会渲染成缺字形方块；矢量路径则不受系统与 DPI 影响，
    // 而且 1px 描边在任意缩放下都是清晰的（和 Win11 原生标题栏一致）。
    private const string GeometryMinimize = "M 0,5 H 10";
    private const string GeometryMaximize = "M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z";
    private const string GeometryRestore = "M 2.5,0.5 H 9.5 V 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z";
    private const string GeometryClose = "M 0.5,0.5 L 9.5,9.5 M 9.5,0.5 L 0.5,9.5";

    private static ControlTemplate? _captionButtonTemplate;
    private static ControlTemplate? _closeButtonTemplate;

    public static void Attach(Window window)
    {
        try
        {
            if (window is null) return;
            if (!FluentOptions.UseCustomTitleBar) return;
            if (Equals(window.Tag, AttachedTag)) return;
            if (window.AllowsTransparency) return;              // 分层窗口自己处理无边框
            if (window.WindowStyle == WindowStyle.None) return;  // 已经是自绘窗口，不重复包装
            if (window.Content is not UIElement content) return;

            var bar = BuildCaptionBar(window);

            // 把原内容包进“标题栏 + 内容”两行里，内容布局本身不动
            window.Content = null;
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CaptionHeight) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(bar, 0);
            root.Children.Add(bar);
            Grid.SetRow(content, 1);
            root.Children.Add(content);

            // 1 DIP 窗口描边：WindowStyle=None 的窗口在 Win10 上没有系统边框，
            // 加这一圈才能和背后的窗口分离（对话框“分辨性不高”的主因之一）；
            // Win11 的 DWM 本来就会画，多这一圈也不违和。
            var frame = new Border { BorderThickness = new Thickness(1), Child = root };
            frame.SetResourceReference(Border.BorderBrushProperty, "BorderLightBrush");
            window.Content = frame;

            var resizable = window.ResizeMode == ResizeMode.CanResize || window.ResizeMode == ResizeMode.CanResizeWithGrip;
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = CaptionHeight,
                ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });

            window.WindowStyle = WindowStyle.None;

            // 客户区高度保持不变：多出来的 32 DIP 归标题栏，内容区域尺寸与改造前一致
            if (!double.IsNaN(window.Height) && !double.IsInfinity(window.Height)) window.Height += CaptionHeight;
            if (!double.IsNaN(window.MinHeight) && window.MinHeight > 0) window.MinHeight += CaptionHeight;

            window.Tag = AttachedTag;

            // 改 WindowStyle 会让 WPF 重建窗口句柄，所以 WndProc 必须在这之后挂
            if (PresentationSource.FromVisual(window) is HwndSource source)
            {
                source.AddHook(WindowProc);
            }
        }
        catch
        {
            // 自绘标题栏失败不应该影响窗口本身，静默跳过
        }
    }

    private static Grid BuildCaptionBar(Window window)
    {
        // 注意：这里必须自己刷一层主题底色，不能用 Transparent。
        // Transparent 意味着“让窗口底色透出来”，窗口底色在某些情况下是透明的
        // （材质启用时就是），一旦底下没有材质就会变成一条纯黑带 ——
        // 这正是 Win11 远程桌面下“标题栏一条黑”的成因。
        var bar = new Grid();
        bar.SetResourceReference(Panel.BackgroundProperty, "BackgroundBrush");
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                     // 图标
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                     // 标题
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });// 拖动区
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                     // 窗口按钮

        var icon = new Image
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(12, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Source = LoadAppIcon(),
        };
        Grid.SetColumn(icon, 0);
        bar.Children.Add(icon);

        var title = new TextBlock
        {
            Text = window.Title,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        title.SetResourceReference(TextBlock.FontFamilyProperty, "ThemeFontFamily");
        Grid.SetColumn(title, 1);
        bar.Children.Add(title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(buttons, 3);
        bar.Children.Add(buttons);

        // 按 ResizeMode 决定显示哪些按钮
        if (window.ResizeMode != ResizeMode.NoResize)
        {
            var minimize = MakeCaptionButton(GeometryMinimize, false);
            minimize.Click += (_, _) => SystemCommands.MinimizeWindow(window);
            buttons.Children.Add(minimize);
        }
        if (window.ResizeMode == ResizeMode.CanResize || window.ResizeMode == ResizeMode.CanResizeWithGrip)
        {
            var maximize = MakeCaptionButton(GeometryMaximize, false);
            var maximizePath = (Path)maximize.Content;
            maximize.Click += (_, _) =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            };
            window.StateChanged += (_, _) =>
            {
                maximizePath.Data = Geometry.Parse(
                    window.WindowState == WindowState.Maximized ? GeometryRestore : GeometryMaximize);
            };
            buttons.Children.Add(maximize);
        }

        var close = MakeCaptionButton(GeometryClose, true);
        close.Click += (_, _) => SystemCommands.CloseWindow(window);
        buttons.Children.Add(close);

        return bar;
    }

    private static Button MakeCaptionButton(string geometry, bool isClose)
    {
        _captionButtonTemplate ??= ParseTemplate(false);
        _closeButtonTemplate ??= ParseTemplate(true);

        var path = new Path
        {
            Data = Geometry.Parse(geometry),
            StrokeThickness = 1,
            Stretch = Stretch.None,
            SnapsToDevicePixels = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextPrimaryBrush");

        var button = new Button
        {
            Content = path,
            Width = 46,
            Height = CaptionHeight,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false,
            IsTabStop = false,
            Template = isClose ? _closeButtonTemplate : _captionButtonTemplate,
        };

        if (isClose)
        {
            // 关闭键悬停是固定的深红底，所以图标固定用白色（不跟强调色的反色走）
            button.MouseEnter += (_, _) => path.Stroke = Brushes.White;
            button.MouseLeave += (_, _) => path.SetResourceReference(Shape.StrokeProperty, "TextPrimaryBrush");
        }

        // 从标题栏命中区域里抠出来，否则点不到
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        return button;
    }

    private static ControlTemplate ParseTemplate(bool isClose)
    {
        var hover = isClose ? "#C42B1C" : null;
        var pressed = isClose ? "#B33A34" : null;
        var hoverSetter = isClose
            ? "<Setter TargetName=\"Bg\" Property=\"Background\" Value=\"" + hover + "\"/><Setter Property=\"Foreground\" Value=\"White\"/>"
            : "<Setter TargetName=\"Bg\" Property=\"Background\" Value=\"{DynamicResource HoverOverlayBrush}\"/>";
        var pressedSetter = isClose
            ? "<Setter TargetName=\"Bg\" Property=\"Background\" Value=\"" + pressed + "\"/>"
            : "<Setter TargetName=\"Bg\" Property=\"Background\" Value=\"{DynamicResource PressedOverlayBrush}\"/>";

        var xaml =
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"Button\">" +
            "<Border x:Name=\"Bg\" Background=\"{TemplateBinding Background}\">" +
            "<ContentPresenter HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" " +
            "TextBlock.Foreground=\"{TemplateBinding Foreground}\"/>" +
            "</Border>" +
            "<ControlTemplate.Triggers>" +
            "<Trigger Property=\"IsMouseOver\" Value=\"True\">" + hoverSetter + "</Trigger>" +
            "<Trigger Property=\"IsPressed\" Value=\"True\">" + pressedSetter + "</Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate>";

        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ImageSource? LoadAppIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (path is null) return null;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    // ==================== 最大化时不要盖住任务栏 ====================
    // WindowStyle=None 的窗口最大化会按“整屏”算，任务栏会被盖住；
    // 这里拦截 WM_GETMINMAXINFO，把最大化尺寸限制在显示器工作区内。

    private const int WmGetMinMaxInfo = 0x0024;
    private const int MonitorDefaultToNearest = 0x00000002;

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            ApplyWorkArea(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static void ApplyWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        try
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return;
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            var work = info.rcWork;
            var monitorRect = info.rcMonitor;
            mmi.ptMaxPosition.X = work.Left - monitorRect.Left;
            mmi.ptMaxPosition.Y = work.Top - monitorRect.Top;
            mmi.ptMaxSize.X = work.Right - work.Left;
            mmi.ptMaxSize.Y = work.Bottom - work.Top;
            Marshal.StructureToPtr(mmi, lParam, true);
        }
        catch
        {
            // 拿不到工作区就交给系统默认行为
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);
}
