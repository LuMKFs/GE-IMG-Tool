using System.Windows;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Media;
using GE_IMG_Tool.Services;
using LPGS.Abstractions;
using GE_IMG_Tool.Services.Lpgs;

namespace GE_IMG_Tool.Views;

public partial class AdvancedParamsDialog : Window
{
    public FittingSettings Settings { get; }

    public AdvancedParamsDialog(FittingSettings settings)
    {
        Settings = settings;
        InitializeComponent();
        DataContext = Settings;
        PercentSlider.ValueChanged += (_, _) => UpdateResHint();
        // UseCustomMaxDim 变化时刷新提示（滑块启用状态由绑定控制）
        Loaded += (_, _) => UpdateResHint();
        DataContextChanged += (_, _) => UpdateResHint();
        Loaded += (_, _) => BuildModelPanel();
        Loaded += (_, _) => ClampToWorkArea();
    }

    /// <summary>
    /// 把窗口钳进可用工作区。高 DPI（本机 200%）下 DIP 会被放大成两倍物理像素，
    /// 写死尺寸很容易超出屏幕；这里按工作区实际大小收敛，任何 DPI 都不会跑出去。
    /// </summary>
    private void ClampToWorkArea()
    {
        // 高 DPI 下 1 DIP 会变成多个物理像素（本机 200%），写死尺寸会变成"一堵墙"。
        // 这里按工作区比例取尺寸，并设下限，保证任何缩放比例下都是一个正常大小的对话框。
        var wa = SystemParameters.WorkArea;

        // 尺寸跟主窗口挂钩：固定取主窗口的 ~82%，保证弹窗永远比主窗口小一圈；
        // 主窗口尚未测量时按工作区兜底。
        const double MinW = 420, MinH = 320;
        double ow = Owner?.ActualWidth > 200 ? Owner.ActualWidth : wa.Width * 0.6;
        double oh = Owner?.ActualHeight > 200 ? Owner.ActualHeight : wa.Height * 0.6;
        double wantW = ow * 0.82;
        double wantH = oh * 0.86;

        Width = Math.Clamp(wantW, MinW, Math.Max(MinW, wa.Width - 24));
        Height = Math.Clamp(wantH, MinH, Math.Max(MinH, wa.Height - 24));

        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;

        double maxH = wa.Height - 24, maxW = wa.Width - 24;
        if (Height > maxH) Height = Math.Max(360, maxH);
        if (Width > maxW) Width = Math.Max(420, maxW);
        if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height - 8);
        if (Left + Width > wa.Right) Left = Math.Max(wa.Left, wa.Right - Width - 8);
    }

    /// <summary>
    /// 右栏由**核心声明的参数**驱动：Capabilities.Params 有几条就生成几个控件。
    /// 新模型加参数不需要改宿主代码；不声明就什么都不显示。
    /// </summary>
    private void BuildModelPanel()
    {
        var core = LpgsCoreHost.Current;
        var caps = core.Capabilities;

        ModelVersionText.Text = $"{core.Name}  v{core.Version}";
        ModelNote.Text = "此处的可调选项来自当前加载的 LPGS 模型。更换模型或版本后，这一栏会跟着变。";

        ModelParamsPanel.Children.Clear();
        var list = caps.Params;
        bool any = false;
        if (list != null)
        {
            foreach (var p in list)
            {
                string cur = Settings.Extra.TryGetValue(p.Key, out var v) && !string.IsNullOrWhiteSpace(v)
                    ? v
                    : p.Key == "kernel" ? Settings.KernelId : (p.DefaultValue ?? "");
                ModelParamsPanel.Children.Add(BuildOneParam(p, cur));
                any = true;
            }
        }
        NoParamsHint.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>按一条参数声明生成控件（下拉 / 开关 / 数字）。</summary>
    private FrameworkElement BuildOneParam(CoreParam p, string current)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };

        sp.Children.Add(new TextBlock
        {
            Text = p.Label,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 8),
        });

        switch (p.Kind)
        {
            case CoreParamKind.Choice:
                {
                    var cb = new ComboBox { SelectedValuePath = "Tag", Margin = new Thickness(0, 0, 0, 8) };
                    foreach (var o in p.Options ?? Array.Empty<CoreOption>())
                        cb.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Value });
                    cb.SelectedValue = current;
                    cb.SelectionChanged += (_, _) =>
                    {
                        if (cb.SelectedValue is not string s) return;
                        Settings.Extra[p.Key] = s;
                        if (p.Key == "kernel") Settings.KernelId = s;
                    };
                    sp.Children.Add(cb);
                    break;
                }
            case CoreParamKind.Toggle:
                {
                    var chk = new CheckBox
                    {
                        Content = "启用",
                        IsChecked = current is "1" || current.Equals("true", StringComparison.OrdinalIgnoreCase),
                        Margin = new Thickness(0, 0, 0, 8),
                    };
                    chk.Checked += (_, _) => Settings.Extra[p.Key] = "1";
                    chk.Unchecked += (_, _) => Settings.Extra[p.Key] = "0";
                    sp.Children.Add(chk);
                    break;
                }
            case CoreParamKind.Number:
                {
                    var tb = new TextBox { Text = current, Padding = new Thickness(4), Margin = new Thickness(0, 0, 0, 8) };
                    tb.TextChanged += (_, _) => Settings.Extra[p.Key] = tb.Text;
                    sp.Children.Add(tb);
                    break;
                }
        }

        if (!string.IsNullOrWhiteSpace(p.Description))
        {
            sp.Children.Add(new TextBlock
            {
                Text = p.Description,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("TextSecondaryBrush"),
            });
        }
        return sp;
    }

    private void UpdateResHint()
    {
        if (PercentHint == null) return;
        var e = AppServices.Instance.Engine;
        int ow = e.SourceOriginalWidth, oh = e.SourceOriginalHeight;
        if (Settings.UseCustomMaxDim)
        {
            if (ow <= 0 || oh <= 0)
            {
                PercentHint.Text = "请先在拟合页加载图片后查看实际像素";
                return;
            }
            int pct = Math.Clamp(Settings.MaxDimPercent, 10, 100);
            int target = Math.Max(1, (int)Math.Round(Math.Max(ow, oh) * pct / 100.0));
            PercentHint.Text = $"原图 {ow}×{oh}，按 {pct}% → 最长边约 {target}px";
        }
        else
        {
            PercentHint.Text = Settings.MaxDim <= 0
                ? "当前：不缩放（原始分辨率，受 4096px 上限保护）"
                : $"当前：最长边限制 {Settings.MaxDim}px";
        }
    }

    private void OnResetDefaults(object sender, RoutedEventArgs e)
    {
        Settings.MaxShapes = 500;
        Settings.Candidates = 64;
        Settings.Speed = 5;
        Settings.ReserveRatio = 20;
        Settings.EnableCircle = true;
        Settings.EnableEllipse = true;
        Settings.EnableLine = true;
        Settings.PreserveTransparency = false;
        Settings.BgColorIndex = 0;
        Settings.AlphaThreshold = 128;
        Settings.EdgeAwareMode = false;
        Settings.ScaleFactor = 0;
        Settings.UseAlternateBg = false;
        Settings.AlternateInterval = 30;
        Settings.MaxDim = 500;
        Settings.UseCustomMaxDim = false;
        Settings.MaxDimPercent = 100;
        Settings.KernelId = LpgsCoreHost.Current.Capabilities.Kernels?.Contains("aa") == true ? "aa" : "hard";
        Settings.Extra.Clear();
        BuildModelPanel();
        // 强制刷新绑定
        DataContext = null;
        DataContext = Settings;
        UpdateResHint();
    }

    /// <summary>由宿主注入：关闭本对话框后跳转到「设置 → 拓展功能」里的 LPGS 模型切换。</summary>
    public Action? OpenModelSettings { get; set; }

    private void OnOpenModelSettings(object sender, RoutedEventArgs e)
    {
        DialogResult = false;      // 先关掉自身，免得设置窗口被盖住
        OpenModelSettings?.Invoke();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
    // ── 模态提示：点后方主窗口时闪烁本窗口 ──────────────────────
    // WPF 用 ShowDialog 会把 Owner 禁用，但点被禁用的窗口**没有任何反馈**
    //（原生模态会闪一下标题栏）。这里挂一个低级鼠标钩子：点到弹窗外就闪自己。
    private IntPtr _mouseHook = IntPtr.Zero;
    private NativeMethods.LowLevelMouseProc? _mouseProc;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _mouseProc = ModalMouseHook;
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc,
            NativeMethods.GetModuleHandle(null), 0);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        base.OnClosed(e);
    }

    private IntPtr ModalMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN
                || msg == NativeMethods.WM_NCLBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                var hit = NativeMethods.WindowFromPoint(info.pt);
                var root = hit == IntPtr.Zero ? IntPtr.Zero : NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
                var self = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (root != self) FlashSelf();
            }
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void FlashSelf()
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        var fw = new NativeMethods.FLASHWINFO
        {
            hwnd = h,
            dwFlags = NativeMethods.FLASHW_ALL,
            uCount = 3,
            dwTimeout = 90,
        };
        fw.cbSize = (uint)Marshal.SizeOf(fw);
        NativeMethods.FlashWindowEx(ref fw);
        System.Media.SystemSounds.Beep.Play();
    }

    private static class NativeMethods
    {
        public const int WH_MOUSE_LL = 14;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const uint GA_ROOT = 2;
        public const uint FLASHW_ALL = 3;

        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags, uCount, dwTimeout; }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FLASHWINFO pfwi);
    }
}
