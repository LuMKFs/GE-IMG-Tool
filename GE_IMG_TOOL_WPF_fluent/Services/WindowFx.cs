using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GE_IMG_Tool.Services;

/// <summary>窗口背景材质的类型。</summary>
internal enum BackdropKind
{
    None = 0,
    /// <summary>Win11 22H2+ 的云母材质。</summary>
    Mica,
    /// <summary>Win10 1803+ 的亚克力（非官方 API，作为 Mica 的替代）。</summary>
    Acrylic,
}

/// <summary>
/// 窗口层的 Fluent 化 —— 全部走系统底层接口，不依赖 .NET 9/10 的实验性
/// <c>Application.ThemeMode</c>（那个 API 还会以“隐式样式”的形式抢注控件样式，
/// 与项目自带的样式体系互相遮蔽，且运行时切换有已知缺陷）。
///
/// 兼容性策略：每个特性都是“探测 + 失败即忽略”，Win10 上能拿到什么就拿什么：
///   · 深色标题栏    Windows 10 1809+（先用 20 号属性，失败回退 19 号）
///   · 圆角窗口      Windows 11 才有，Win10 上静默无效
///   · Mica 材质     Windows 11 22H2+（38 号属性 = 2）
///   · Acrylic 材质  Windows 10 1803+，非官方 SetWindowCompositionAttribute（作为 Mica 替代）
/// </summary>
internal static class WindowFx
{
    // DWMWINDOWATTRIBUTE
    private const int DwmwaUseImmersiveDarkMode = 20;        // Win10 18985+
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;  // Win10 1809 ~ 1903
    private const int DwmwaBorderColor = 34;                 // Win11
    private const int DwmwaWindowCornerPreference = 33;      // Win11
    private const int DwmwaSystemBackdropType = 38;          // Win11 22H2+
    private const int DwmwaMicaEffect = 1029;                // Win11 21H2

    private const uint DwmColorNone = 0xFFFFFFFE;
    private const int DwmcpRound = 2;
    private const int DwmsbtMainWindow = 2;      // Mica

    // SetWindowCompositionAttribute（Win10 Acrylic 替代方案，未文档化）
    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll", PreserveSig = true)]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;   // ABGR
        public int AnimationId;
    }

    /// <summary>
    /// 把一个窗口的外观对齐当前主题与材质能力。可重复调用（幂等）。
    /// 返回实际拿到的背景材质类型；调用方据此决定要不要启用半透明令牌层。
    /// </summary>
    public static BackdropKind Apply(Window window)
    {
        var kind = BackdropKind.None;
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return BackdropKind.None;

            ApplyDarkMode(hwnd);
            // 去掉 Win11 在窗口边框上自动加的系统强调色描边，否则会和自绘的 1px 描边打架
            SetInt(hwnd, DwmwaBorderColor, unchecked((int)DwmColorNone));
            SetInt(hwnd, DwmwaWindowCornerPreference, DwmcpRound);

            kind = TryEnableBackdrop(hwnd);

            // 只有“没拿到材质”时才需要那个补投影的土办法（把框架往外扩 1 DIP）。
            // 拿到材质时不碰它：DwmExtendFrameIntoClientArea 和 DWMWA_SYSTEMBACKDROP_TYPE
            // 是两套机制，混用很容易把 Mica 顶掉，而 Win11 本来就会给圆角窗口画投影。
            if (kind == BackdropKind.None) EnableWindowShadow(hwnd);
        }
        catch
        {
            // 系统接口不可用时（老系统 / 远程会话）静默降级为不透明
        }
        return kind;
    }

    /// <summary>
    /// 让 DWM 给无边框窗口画标准投影。
    ///
    /// WindowStyle=None + WindowChrome 的窗口在 DWM 眼里是“没有边框”的，默认不投影，
    /// 于是对话框和背后的窗口糊在一起（用户反馈“弹窗没有投影效果、分辨性不高”）。
    /// 做法是把框架向外扩 1 DIP：DWM 认为窗口有边框了，就照普通窗口那样画阴影。
    /// </summary>
    private static void EnableWindowShadow(IntPtr hwnd)
    {
        try
        {
            var margins = new Margins { Left = 0, Right = 0, Top = 0, Bottom = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch
        {
            // 老系统上可能没有这个接口，忽略即可（没有阴影也不影响使用）
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    private static void ApplyDarkMode(IntPtr hwnd)
    {
        if (App.IsLightTheme)
        {
            SetInt(hwnd, DwmwaUseImmersiveDarkMode, 0);
            SetInt(hwnd, DwmwaUseImmersiveDarkModeLegacy, 0);
        }
        else if (!TrySet(hwnd, DwmwaUseImmersiveDarkMode, 1))
        {
            SetInt(hwnd, DwmwaUseImmersiveDarkModeLegacy, 1);
        }
    }

    /// <summary>
    /// 尝试启用背景材质，**先用环境事实挡掉画不出来的场景，再看 DWM 的返回值**。
    ///
    /// <para><b>为什么不能只信 DWM 的回读（Win11 实测）</b></para>
    /// <para>
    /// <c>DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE)</c> 只要参数合法就返回 S_OK，
    /// <c>DwmGetWindowAttribute</c> 也把你设的值原样回读 —— 两者都跟“DWM 到底画不画”无关。
    /// 远程桌面会话（以及关掉「透明效果」时）DWM 根本不画 backdrop，但回读依然成功。
    /// 于是窗口背景被设成透明之后底下什么都没有，只剩黑色，界面就“黑了一片”。
    /// </para>
    /// <para>
    /// 真正的可用性判定在 <see cref="MaterialCapability.MicaAllowed"/>：
    /// Win11 22H2+ / 非远程会话 / 透明效果开启，三者同时成立才继续。
    /// DWM 的返回值仍然保留，用来过滤老系统不支持该属性号的情况。
    /// </para>
    /// </summary>
    private static BackdropKind TryEnableBackdrop(IntPtr hwnd)
    {
        if (!FluentOptions.UseMicaOnWindows11 && !FluentOptions.UseAcrylicOnWindows10) return BackdropKind.None;

        // 环境判定：画不出来就别把窗口设成透明的（否则就是黑底）
        var micaAllowed = FluentOptions.UseMicaOnWindows11 && MaterialCapability.MicaAllowed;

        // Win11 22H2+：DwmwaSystemBackdropType = Mica，设置后回读确认（只用于过滤不支持的属性号）
        if (micaAllowed &&
            TrySet(hwnd, DwmwaSystemBackdropType, DwmsbtMainWindow) &&
            TryGet(hwnd, DwmwaSystemBackdropType, out var backdrop) &&
            backdrop == DwmsbtMainWindow)
        {
            return BackdropKind.Mica;
        }

        // Win11 21H2 的旧属性号，同样要过环境判定
        if (micaAllowed &&
            TrySet(hwnd, DwmwaMicaEffect, 1) &&
            TryGet(hwnd, DwmwaMicaEffect, out var mica) &&
            mica == 1)
        {
            return BackdropKind.Mica;
        }

        return TryEnableAcrylic(hwnd) ? BackdropKind.Acrylic : BackdropKind.None;
    }

    /// <summary>
    /// Win10 的亚克力替代：未文档化的 SetWindowCompositionAttribute。
    /// 需要窗口自身背景是透明的才看得见；但要注意拖动窗口时可能掉帧（Win10 的已知问题）。
    /// </summary>
    private static bool TryEnableAcrylic(IntPtr hwnd)
    {
        if (!FluentOptions.UseAcrylicOnWindows10) return false;
        // 远程会话里同样不画（上面 Mica 踩过的坑，Acrylic 一模一样）。
        // 只有用户手动强制 on 时才允许越过这条判断去试。
        if (MaterialCapability.IsRemoteSession && !MaterialCapability.IsForced) return false;
        try
        {
            // 渐变色的字节序是 ABGR；深色给一点深色底，浅色给一点白色底
            int gradient = App.IsLightTheme ? unchecked((int)0x99FFFFFF) : unchecked((int)0x99202020);
            var policy = new AccentPolicy
            {
                AccentState = AccentEnableAcrylicBlurBehind,
                AccentFlags = 2,
                GradientColor = gradient,
                AnimationId = 0,
            };
            var size = Marshal.SizeOf<AccentPolicy>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = ptr,
                    SizeOfData = size,
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return false;
        }
    }

    private static void SetInt(IntPtr hwnd, int attribute, int value) => TrySet(hwnd, attribute, value);

    private static bool TrySet(IntPtr hwnd, int attribute, int value)
    {
        try
        {
            return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGet(IntPtr hwnd, int attribute, out int value)
    {
        value = 0;
        try
        {
            return DwmGetWindowAttribute(hwnd, attribute, out value, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Fluent 层的可调开关。</summary>
internal static class FluentOptions
{
    /// <summary>
    /// Win11 上是否启用 Mica 云母材质（22H2+ 才有）。
    /// 注意：**光靠 DWM 的返回值不算“可用”**，真正判定在 <see cref="MaterialCapability.MicaAllowed"/>，
    /// 详见 <see cref="TryEnableBackdrop"/> 的注释。
    /// </summary>
    public static readonly bool UseMicaOnWindows11 = true;

    /// <summary>
    /// Win10 上是否用亚克力顶替 Mica（非官方 API）。
    ///
    /// **默认关闭**，因为实测不可靠：在虚拟机显示驱动 / 部分 Win10 版本上，
    /// 这个 API 会"返回成功但完全没有模糊效果"，而窗口背景此时已经透明，
    /// 结果就是界面发灰、标题栏一条黑——比不做材质更糟。
    /// 如果你确认自己的 Win10 环境支持（装上后窗口背景确实糊了），
    /// 把这里改成 true 即可；Win11 用户走的是 Mica，与此无关。
    /// </summary>
    public static readonly bool UseAcrylicOnWindows10 = false;

    /// <summary>是否启用自绘 Fluent 标题栏（32 DIP，图标 + 标题 + 自绘窗口按钮）。</summary>
    public static readonly bool UseCustomTitleBar = true;
}
