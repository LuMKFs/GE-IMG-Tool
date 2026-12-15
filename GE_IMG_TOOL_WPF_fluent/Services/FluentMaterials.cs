using System.Windows;
using System.Windows.Media;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 背景材质对应的“半透明令牌层”。
///
/// 拿到 Mica / Acrylic 之后，窗口底下的系统材质才能真正透出来——前提是窗口自己别把底色刷满。
/// 做法是把 Tokens.*.xaml 里那组 Mica* 键覆盖到 Background/Surface/Card/Input 上，
/// 并把窗口背景设为透明。拿不到材质时什么都不做，界面保持不透明（观感不受影响）。
///
/// <para><b>Win11 的坑</b>：半透明令牌只有在“底下真有材质”时才好看。一旦材质没画出来
/// （远程桌面 / 透明效果关闭），这些 30%–80% 的 alpha 就全叠在黑底上，界面发闷发黑。
/// 所以启用与否由 <see cref="MaterialCapability"/> 判定，且这里提供 <see cref="SetEnabled"/>
/// 做**可逆**开关：关掉时把覆盖的键删掉，令牌自动落回不透明的那一份。</para>
/// </summary>
internal static class FluentMaterials
{
    /// <summary>当前是否启用了半透明令牌层（= 窗口透明、颜色带 alpha）。</summary>
    public static bool IsTranslucent { get; private set; }

    public static BackdropKind Applied { get; private set; } = BackdropKind.None;

    private static readonly string[] OverriddenKeys =
    [
        "BackgroundColor", "SurfaceColor", "CardBackgroundColor", "InputBackgroundColor",
        "BackgroundBrush", "SurfaceBrush", "CardBackgroundBrush", "InputBackgroundBrush",
    ];

    /// <summary>窗口 Loaded 时逐个应用：先按材质结果切令牌层，再决定这扇窗的底色。</summary>
    public static void EnableTranslucency(Window window, BackdropKind kind)
    {
        if (kind == BackdropKind.None)
        {
            // 拿不到材质：如果之前是透明的那一套，必须整体退回去。
            // 否则会留下“窗口透明但底下没材质”的黑洞状态（这正是 Win11 那个 bug 的后半段）。
            if (IsTranslucent) SetEnabled(false);
            else SetWindowOpaque(window);
            return;
        }

        Applied = kind;
        if (!IsTranslucent)
        {
            IsTranslucent = true;
            Refresh();
            // 通知界面：设置页的开关 / 说明文字要跟着变（真值只有这里一个）
            App.RaiseAppearanceChanged();
        }

        // 窗口自己不留底色，材质才透得出来
        window.Background = Brushes.Transparent;
    }

    /// <summary>
    /// 全局开关（设置页的「透明材质」开关走这里）。**可逆**：关掉时把 App 级的覆盖键删掉，
    /// 查找会自然落回 Tokens.*.xaml 里那份不透明令牌，不需要重新合并字典。
    /// </summary>
    public static void SetEnabled(bool enabled)
    {
        var app = Application.Current;
        if (app == null) return;

        if (enabled)
        {
            if (IsTranslucent) return;
            IsTranslucent = true;
            Applied = BackdropKind.Mica;
            Refresh();
        }
        else
        {
            if (!IsTranslucent) return;
            IsTranslucent = false;
            Applied = BackdropKind.None;
            foreach (var key in OverriddenKeys) app.Resources.Remove(key);
        }

        // 已经开着的窗口要一起换底色：透明 <-> 主题底色
        foreach (Window window in app.Windows)
        {
            if (window.AllowsTransparency) continue;   // 分层窗口（FluentDialog）自己管底色
            if (enabled) window.Background = Brushes.Transparent;
            else SetWindowOpaque(window);
        }

        App.RaiseAppearanceChanged();
    }

    /// <summary>
    /// 换主题之后必须重算：Mica* 那组键是各主题一份的，
    /// 复制过来的是 app 级覆盖，不重算就会把深色的半透明色留在浅色主题里。
    /// </summary>
    public static void Refresh()
    {
        var app = Application.Current;
        if (app == null || !IsTranslucent) return;

        Override(app, "MicaBackgroundColor", "BackgroundColor");
        Override(app, "MicaSurfaceColor", "SurfaceColor");
        Override(app, "MicaCardColor", "CardBackgroundColor");
        Override(app, "MicaInputColor", "InputBackgroundColor");
        OverrideBrush(app, "MicaBackgroundBrush", "BackgroundBrush");
        OverrideBrush(app, "MicaSurfaceBrush", "SurfaceBrush");
        OverrideBrush(app, "MicaCardBrush", "CardBackgroundBrush");
        OverrideBrush(app, "MicaInputBrush", "InputBackgroundBrush");
    }

    /// <summary>把一扇窗的底色还原成主题底色（DynamicResource，换主题也跟着走）。</summary>
    private static void SetWindowOpaque(Window window)
    {
        window.SetResourceReference(Window.BackgroundProperty, "BackgroundBrush");
    }

    private static void Override(Application app, string sourceKey, string targetKey)
    {
        if (app.TryFindResource(sourceKey) is Color color) app.Resources[targetKey] = color;
    }

    private static void OverrideBrush(Application app, string sourceKey, string targetKey)
    {
        if (app.TryFindResource(sourceKey) is Brush brush) app.Resources[targetKey] = brush;
    }
}
