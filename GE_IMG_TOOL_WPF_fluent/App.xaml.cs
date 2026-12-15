using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool;

/// <summary>主题模式。System = 跟随 Windows 的“颜色”设置。</summary>
public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public partial class App : Application
{
    /// <summary>把未处理异常追加到 crash.log（exe 同目录；不可写时退回临时目录）。</summary>
    public static void LogCrash(string kind, Exception? ex)
    {
        try
        {
            string text = $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{kind}] ===={Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}";
            foreach (var dir in new[] { AppContext.BaseDirectory, Path.GetTempPath() })
            {
                try
                {
                    File.AppendAllText(Path.Combine(dir, "crash.log"), text);
                    return;
                }
                catch { /* 换下一个目录 */ }
            }
        }
        catch { /* 日志失败绝不再抛 */ }
    }

    /// <summary>显示给用户的版本号（主界面左上角）。</summary>
    public static string Version => "1.3.0beta";
    public static string EvtSubVersion => "29";
    public static string EvtBuildTime => "2026-09-21";
    public static string EvtChangeLog => "Fluent 界面移植：自实现主题层；深/浅色即时切换并默认跟随系统；主题色可跟随 Windows；保留 8 色自定义强调色";

    private static readonly string _configDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool");

    private static bool _themeApplied;

    /// <summary>当前主题模式（跟随系统 / 浅色 / 深色）。</summary>
    public static AppThemeMode ThemeMode { get; private set; } = AppThemeMode.System;

    /// <summary>当前实际生效的是不是浅色（跟随系统时由系统决定）。</summary>
    public static bool IsLightTheme { get; private set; }

    /// <summary>当前强调色索引。</summary>
    public static int CurrentAccentIndex { get; private set; }

    /// <summary>外观变化（主题或强调色）后触发，供自绘控件重画。</summary>
    public static event Action? AppearanceChanged;

    /// <summary>强调色项。系统那一项的颜色会跟着 Windows 主题色刷新，所以需要通知。</summary>
    public sealed class AccentItem(string name, string hex, bool isSystem = false) : INotifyPropertyChanged
    {
        private string _hex = hex;

        public string Name { get; } = name;
        public bool IsSystem { get; } = isSystem;

        public string Hex
        {
            get => _hex;
            set
            {
                if (_hex == value) return;
                _hex = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Hex)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// 可选强调色：原有 8 色 + “系统”（跟随 Windows 的主题色）。
    /// </summary>
    public static readonly AccentItem[] Accents =
    {
        new("Google Blue", "#4285F4"),
        new("Google Red", "#EA4335"),
        new("Google Green", "#34A853"),
        new("Google Yellow", "#FBBC04"),
        new("PCL 紫", "#8964FF"),
        new("青色", "#00BCD4"),
        new("粉色", "#E91E63"),
        new("橙色", "#FF6D00"),
        new("系统", SystemTheme.GetAccentHex(), isSystem: true),
    };

    protected override void OnStartup(StartupEventArgs e)
    {
        // 任何未处理异常都先写一份 crash.log，再按原样崩。
        // 之前 UI 线程上一个 GDI+ 竞态（预览克隆正在被绘制的位图）会静默结束进程，
        // 用户看到的是"卡死然后窗口消失"，而我们什么证据都拿不到。
        DispatcherUnhandledException += (_, args) => LogCrash("Dispatcher", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash("AppDomain", args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("Task", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);
        try
        {
            // 云端补丁：exe 同目录有版本匹配的 GE_IMG_Tool.Cloud.dll 就加载它，
            // 否则拿到离线实现（整个仓库不含任何服务器地址，见 Services/Cloud/）。
            CloudPluginHost.LoadOnce();

            // 覆盖式滚动条：全局行为，靠 ScrollViewer 的类处理器实现，不用改任何 XAML
            ScrollBarOverlay.Initialize();

            // 所有窗口（含各种对话框）在 Loaded 时统一做窗口层 Fluent 化。用类处理器注册一次即可覆盖全部窗口，
            // 这样以后新增对话框也不用逐个改。顺序有讲究：
            //   1) 自绘标题栏会改 WindowStyle 并导致窗口句柄重建，必须最先做；
            //   2) DWM 属性（深色标题栏 / 圆角 / Mica / Acrylic）要在句柄稳定之后再设；
            //   3) 只有真拿到材质，才把界面切成半透明令牌层，否则保持不透明；
            //   4) 挂系统外观监听：Windows 切深色/浅色或改主题色时即时跟随。
            EventManager.RegisterClassHandler(
                typeof(Window),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) =>
                {
                    if (sender is not Window window) return;
                    FluentWindowChrome.Attach(window);
                    var backdrop = WindowFx.Apply(window);
                    FluentMaterials.EnableTranslucency(window, backdrop);
                    SystemTheme.Watch(window, RefreshSystemAppearance);
                }));

            Directory.CreateDirectory(_configDir);

            // 主题：theme.cfg = system / light / dark（缺省跟随系统）
            ThemeMode = LoadText("theme.cfg") switch
            {
                "light" => AppThemeMode.Light,
                "dark" => AppThemeMode.Dark,
                _ => AppThemeMode.System,
            };
            ApplyThemeState(ResolveLight(ThemeMode));

            // 强调色：accent.cfg 存索引（8 = 系统主题色）
            var accentIndex = int.TryParse(LoadText("accent.cfg"), out var v) ? v : 0;
            ApplyAccentCore(accentIndex >= 0 && accentIndex < Accents.Length ? accentIndex : 0);
        }
        catch
        {
        }
    }

    // ==================== 主题 ====================

    /// <summary>切换主题模式。**即时生效，不需要重启**。</summary>
    public static void SetThemeMode(AppThemeMode mode, bool persist = true)
    {
        ThemeMode = mode;
        if (persist)
        {
            SaveText("theme.cfg", mode switch
            {
                AppThemeMode.Light => "light",
                AppThemeMode.Dark => "dark",
                _ => "system",
            });
        }
        ApplyThemeState(ResolveLight(mode));
    }

    /// <summary>旧的二态入口（兼容保留）：直接指定浅色/深色，同样即时生效。</summary>
    public static void ApplyTheme(bool light) =>
        SetThemeMode(light ? AppThemeMode.Light : AppThemeMode.Dark);

    private static bool ResolveLight(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => true,
        AppThemeMode.Dark => false,
        _ => SystemTheme.IsLight(),
    };

    /// <summary>
    /// 应用一套主题：换令牌字典 → 材质覆盖重算 → 强调色阶梯重算 → 窗口 DWM 属性刷新。
    /// 因为所有控件颜色都是 DynamicResource 引用的令牌，换字典这一步就能让整个界面立刻变色。
    /// </summary>
    private static void ApplyThemeState(bool light)
    {
        var changed = light != IsLightTheme || !_themeApplied;
        IsLightTheme = light;

        if (changed)
        {
            ApplyThemeInternal(light);
            // Mica* 那组令牌是各主题一份的，材质覆盖必须按新主题重算
            FluentMaterials.Refresh();
            _themeApplied = true;
        }

        // 强调色阶梯依赖明暗（深色主题悬停更亮、浅色主题更暗），必须重算
        ApplyAccentCore(CurrentAccentIndex);

        try
        {
            foreach (Window window in Current.Windows) WindowFx.Apply(window);
        }
        catch
        {
        }

        if (changed) AppearanceChanged?.Invoke();
    }

    /// <summary>系统外观变化（切深色/浅色、改主题色）时由 WM_SETTINGCHANGE 触发。</summary>
    public static void RefreshSystemAppearance()
    {
        // 1) “系统”色块本身要跟着系统主题色变
        var system = Accents.FirstOrDefault(a => a.IsSystem);
        if (system is not null) system.Hex = SystemTheme.GetAccentHex();

        // 2) 跟随系统模式下，主题即时跟着切；否则如果当前用的是系统强调色，重算阶梯即可
        if (ThemeMode == AppThemeMode.System)
        {
            ApplyThemeState(SystemTheme.IsLight());
        }
        else if (CurrentAccentIndex >= 0 && CurrentAccentIndex < Accents.Length && Accents[CurrentAccentIndex].IsSystem)
        {
            ApplyAccentCore(CurrentAccentIndex);
        }

        // 3) 远程桌面连上/断开、改「透明效果」：材质的可用性可能变了，重新判定一次
        //    （不加这一步，从远程切回本地要重启才能看到 Mica）
        ReapplyMaterial();

        AppearanceChanged?.Invoke();
    }

    /// <summary>
    /// 换主题 = 换一套令牌字典。控件模板完全不参与，
    /// 因此不存在“换主题后某些控件还是旧样子”的问题（这正是 ThemeMode 方案的坑）。
    /// </summary>
    private static void ApplyThemeInternal(bool light)
    {
        var app = Current;
        if (app == null) return;

        var dicts = app.Resources.MergedDictionaries;
        for (int i = dicts.Count - 1; i >= 0; i--)
        {
            var src = dicts[i].Source?.OriginalString ?? "";
            if (src.Contains("Tokens.Dark") || src.Contains("Tokens.Light") || src.Contains("Tokens.HighContrast"))
                dicts.RemoveAt(i);
        }

        var themeUri = light
            ? new Uri("Themes/Fluent/Tokens.Light.xaml", UriKind.Relative)
            : new Uri("Themes/Fluent/Tokens.Dark.xaml", UriKind.Relative);
        dicts.Insert(0, new ResourceDictionary { Source = themeUri });

        // 高对比度：规范要求回退到系统颜色。必须排在令牌之后（同名键后者优先），
        // 并且此时不再叠加自定义强调色（见 ApplyAccentCore）。
        if (SystemParameters.HighContrast)
        {
            dicts.Insert(1, new ResourceDictionary
            {
                Source = new Uri("Themes/Fluent/Tokens.HighContrast.xaml", UriKind.Relative)
            });
        }
    }

    // ==================== 背景材质 ====================

    /// <summary>当前是否启用半透明材质层（= 窗口透明 + 半透明令牌）。</summary>
    public static bool MaterialEnabled => FluentMaterials.IsTranslucent;

    /// <summary>当前环境能不能真的画出材质（Win11 22H2+ / 非远程会话 / 透明效果开启）。</summary>
    public static bool MaterialSupported => MaterialCapability.AutoAvailable;

    /// <summary>材质状态说明（给设置页显示，说清楚为什么不可用）。</summary>
    public static string MaterialDescription => MaterialCapability.Describe();

    /// <summary>
    /// 开 / 关「透明材质」：写入 material.cfg（on / off），并立刻对所有已开窗口生效，不需要重启。
    /// </summary>
    public static void SetMaterialEnabled(bool enabled)
    {
        MaterialCapability.Preference = enabled ? "on" : "off";
        // 先把令牌层本身切过去（关掉时把 Mica* 覆盖键删掉，落回不透明令牌），
        // 再按新设定重设各窗口的 DWM 属性与底色。顺序不能反：
        // 只调 ReapplyMaterial 的话，判定为“不可用”时 FluentMaterials 里的状态没人复位。
        FluentMaterials.SetEnabled(enabled);
        ReapplyMaterial();
        AppearanceChanged?.Invoke();
    }

    /// <summary>
    /// 重新判定并应用材质。三个时机会用到：
    ///   1) 窗口 Loaded（正常路径，见 OnStartup 的类处理器）
    ///   2) 切主题（材质令牌跟着主题走）
    ///   3) 系统外观变化（远程桌面连上/断开、改「透明效果」）
    /// </summary>
    public static void ReapplyMaterial()
    {
        try
        {
            foreach (Window window in Current.Windows)
            {
                if (window.AllowsTransparency) continue;   // 分层窗口（FluentDialog）自己管底色
                var kind = WindowFx.Apply(window);
                FluentMaterials.EnableTranslucency(window, kind);
            }
        }
        catch
        {
        }
    }

    /// <summary>供 Services 层在换主题 / 换材质后通知界面重绘。</summary>
    internal static void RaiseAppearanceChanged() => AppearanceChanged?.Invoke();

    // ==================== 强调色 ====================

    /// <summary>
    /// 应用强调色（运行时动态替换，无需重启）。
    /// 一次性算出 Fluent 需要的整条强调色阶梯：
    /// 基础 / 悬停 / 按下 / 反色文字 / 各级半透明派生。
    /// 深色主题的悬停更亮、浅色主题的悬停更暗——这是 Fluent 的强调色规则。
    /// 选中“系统”时直接取 Windows 的主题色。
    /// </summary>
    public static void ApplyAccent(int index) => ApplyAccentCore(index);

    private static void ApplyAccentCore(int index)
    {
        if (index < 0 || index >= Accents.Length) return;
        var app = Current;
        if (app == null) return;
        // 高对比度下强调色交给系统，不叠加品牌色
        if (SystemParameters.HighContrast) return;

        CurrentAccentIndex = index;
        var item = Accents[index];

        Color baseColor;
        if (item.IsSystem)
        {
            baseColor = SystemTheme.GetAccentColor();
            item.Hex = $"#{baseColor.R:X2}{baseColor.G:X2}{baseColor.B:X2}";
        }
        else
        {
            baseColor = (Color)ColorConverter.ConvertFromString(item.Hex);
        }

        bool dark = !IsLightTheme;

        var light = dark ? Lighten(baseColor, 0.28) : Lighten(baseColor, 0.06);
        var hover = dark ? Lighten(baseColor, 0.18) : Darken(baseColor, 0.12);
        var pressed = dark ? Lighten(baseColor, 0.08) : Darken(baseColor, 0.28);
        var onAccent = Luminance(baseColor) > 0.55 ? Colors.Black : Colors.White;

        app.Resources["AccentColor"] = baseColor;
        app.Resources["AccentLightColor"] = light;
        app.Resources["AccentDarkColor"] = pressed;
        app.Resources["TextOnAccentColor"] = onAccent;

        app.Resources["AccentBrush"] = Brush(baseColor);
        app.Resources["AccentLightBrush"] = Brush(light);
        app.Resources["AccentDarkBrush"] = Brush(pressed);
        app.Resources["AccentHoverBrush"] = Brush(hover);
        app.Resources["AccentPressedBrush"] = Brush(pressed);
        app.Resources["TextOnAccentBrush"] = Brush(onAccent);

        // 半透明派生：选中态、Chip、淡描边都靠它们，才能跟着强调色一起变
        app.Resources["AccentSubtleBrush"] = Brush(WithAlpha(baseColor, 0x1F));
        app.Resources["AccentSubtleHoverBrush"] = Brush(WithAlpha(baseColor, 0x33));
        app.Resources["AccentBorderSubtleBrush"] = Brush(WithAlpha(baseColor, 0x66));
        app.Resources["AccentChipFillBrush"] = Brush(WithAlpha(baseColor, 0x22));
        app.Resources["AccentChipBorderBrush"] = Brush(WithAlpha(baseColor, 0x66));

        AppearanceChanged?.Invoke();
    }

    // ==================== 配置存取 ====================

    private static string? LoadText(string fileName)
    {
        try
        {
            var path = Path.Combine(_configDir, fileName);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveText(string fileName, string text)
    {
        try
        {
            Directory.CreateDirectory(_configDir);
            File.WriteAllText(Path.Combine(_configDir, fileName), text);
        }
        catch
        {
        }
    }

    // ==================== 颜色工具 ====================

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    /// <summary>相对亮度（sRGB 近似），决定强调色上的文字取黑还是取白。</summary>
    private static double Luminance(Color c) =>
        (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static Color Lighten(Color c, double amt) =>
        Color.FromRgb(
            (byte)Math.Min(255, c.R + (255 - c.R) * amt),
            (byte)Math.Min(255, c.G + (255 - c.G) * amt),
            (byte)Math.Min(255, c.B + (255 - c.B) * amt));

    private static Color Darken(Color c, double amt) =>
        Color.FromRgb(
            (byte)(c.R * (1 - amt)),
            (byte)(c.G * (1 - amt)),
            (byte)(c.B * (1 - amt)));
}
