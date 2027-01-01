using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.Views;

public enum ExportKind { None, Gia, Lua }

/// <summary>导出向导收集到的设置。</summary>
public sealed class ExportWizardResult
{
    public ExportKind Kind { get; set; } = ExportKind.None;

    // GIA 侧
    public string ObjectName { get; set; } = "";
    public bool IsAssetGroup { get; set; }

    // Lua 侧
    public string FileName { get; set; } = "geimg_render";
    public int PrefabId { get; set; }
    public int AssetId { get; set; } = 100002;
    public string PackMode { get; set; } = "inline";
    public bool FullDataset { get; set; } = true;
    public bool PreciseGeometry { get; set; } = true;
}

/// <summary>
/// 输出设置向导：一个窗口、三步面板，照首启向导那套（大卡片按钮 + 同栅格）来做。
///   1) 选类型（GIA / Lua）  2) GIA 设置  3) Lua 设置
/// 只负责收集设置；真正的导出仍由 Step4ViewModel 执行。
/// </summary>
public partial class ExportWizardDialog : Window
{
    private const double BarMaxPx = 356;
    private const double PipelineChars = 6400;          // 图头 + 渲染模板
    private const double LegacyPerShape = 45.65;        // 明文紧凑行
    private const double PackedPerShape = 10.75;        // GPSS + 每行引号逗号

    private readonly int _shapeCount;
    private readonly bool _cloudAvailable;
    private sealed record SizePreview(GpssOptions Grid, PackStats Pack);
    private SizePreview? _compact, _detail;

    public ExportWizardResult Result { get; } = new();

    public ExportWizardDialog(int shapeCount, bool cloudAvailable,
        string defaultFileName, int prefabId, int assetId, string packMode, bool fullDataset,
        bool preciseGeometry = true, IReadOnlyList<Dictionary<string, object?>>? entries = null)
    {
        InitializeComponent();
        _shapeCount = shapeCount;
        _cloudAvailable = cloudAvailable;

        TxtFileName.Text = defaultFileName;
        TxtPrefabId.Text = prefabId > 0 ? prefabId.ToString() : "";
        TxtAssetId.Text = assetId.ToString();
        ChkFull.IsChecked = fullDataset;
        Result.FileName = defaultFileName;
        Result.PrefabId = prefabId;
        Result.AssetId = assetId;
        // 外置解码器没做过实机验证，界面不再提供；历史配置里的 external 一律按内联处理
        if (string.Equals(packMode, "external", StringComparison.OrdinalIgnoreCase)) packMode = "inline";
        Result.PackMode = packMode;
        Result.FullDataset = fullDataset;
        ChkPrecision.IsChecked = Result.PreciseGeometry = preciseGeometry;
        if (entries != null) Loaded += async (_, _) => await MeasureAsync(entries);

        ClampToWorkArea();
        BuildGiaCard();
        BuildPackCards(packMode);
    }

    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(Width, wa.Width - 24);
        Height = Math.Min(Height, wa.Height - 24);
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;
    }

    // ── 第 1 步 ────────────────────────────────────────────────
    private void BuildGiaCard()
    {
        if (_cloudAvailable)
        {
            CardGia.IsEnabled = true;
            GiaHint.Text = "已检测到联网补丁  →";
            GiaHint.Foreground = (Brush)FindResource("AccentLightBrush");
        }
        else
        {
            CardGia.IsEnabled = false;
            GiaHint.Text = "离线版不可用：需要 GE_IMG_Tool.Cloud.dll";
            GiaHint.Foreground = (Brush)FindResource("TextTertiaryBrush");
        }
    }

    // ── 第 3 步：三种压缩的体积柱状图 ──────────────────────────
    private async Task MeasureAsync(IReadOnlyList<Dictionary<string, object?>> entries)
    {
        try
        {
            (_compact, _detail) = await Task.Run(() =>
            {
                var shapes = GpssEncoder.FromEntries(entries);
                int plain = LuaPackWriter.LegacyCharCount(entries);
                SizePreview Measure(bool precise)
                {
                    var grid = GpssEncoder.GeometryOptions(shapes, precise);
                    var bytes = GpssEncoder.Encode(shapes, grid);
                    int characters = GpssEncoder.ToBase85(bytes).Length;
                    return new SizePreview(grid, new PackStats(shapes.Count, bytes.Length, characters, plain));
                }
                return (Measure(false), Measure(true));
            });
            BuildPackCards(Result.PackMode);
        }
        catch (Exception ex)
        {
            LblPrecision.Text = $"无法预估精度和体积。{ex.Message}";
        }
    }

    private void OnPrecisionChanged(object sender, RoutedEventArgs e)
    {
        Result.PreciseGeometry = ChkPrecision.IsChecked == true;
        BuildPackCards(Result.PackMode);
    }

    private void BuildPackCards(string current)
    {
        int n = Math.Max(1, _shapeCount);
        var estimate = Result.PreciseGeometry ? _detail : _compact;
        double plain = PipelineChars + (estimate?.Pack.LegacyChars ?? (LegacyPerShape * n));
        // Quotes, commas and line breaks add a little overhead to the base85 table.
        double packed = PipelineChars + (estimate == null ? PackedPerShape * n : 1.06 * estimate.Pack.Chars);
        double inline = packed + LuaPackWriter.InlineDecoderBytes;
        double external = packed;
        double max = Math.Max(plain, Math.Max(inline, external));
        double Px(double v) => Math.Max(2, BarMaxPx * v / max);
        string K(double v) => $"{v / 1024:F1}K";

        // 两根柱子共用一条轨道、同一个刻度，长度可以直接横着比
        double savedPct = plain > 0 ? (plain - inline) / plain * 100 : 0;

        BarOff.Width = Px(plain);
        LblOff.Text = $"{K(plain)} 字符";

        BarInlineData.Width = Px(packed);
        BarInlineDec.Width = Px(LuaPackWriter.InlineDecoderBytes);
        LblInline.Text = savedPct >= 0
            ? $"{K(inline)} 字符 · 省 {savedPct:F0}%"
            : $"{K(inline)} 字符 · 反而多 {K(-(plain - inline))}";


        var st = estimate?.Pack ?? new PackStats(n, 0, (int)(LuaPackWriter.PackedCharsPerShape * n),
            (int)(LuaPackWriter.LegacyCharsPerShape * n));
        bool worth = LuaPackWriter.ShouldUseInline(st);
        LblPackAdvice.Text = worth
            ? $"按 {n:N0} 个图元估算，内联 GPSS 可节省约 {K(plain - inline)} 字符。"
            : "当前内联压缩的收益较小。导出时将按实际字符数决定是否改用明文。";
        LblPackAdvice.Foreground = (Brush)FindResource(worth ? "TextSecondaryBrush" : "TextTertiaryBrush");

        SelectPackCard(current);
    }

    private void SelectPackCard(string mode)
    {
        if (string.Equals(mode, "external", StringComparison.OrdinalIgnoreCase)) mode = "inline";
        Highlight(CardOff, mode == "off");
        Highlight(CardInline, mode != "off");
        Result.PackMode = mode;
        ChkPrecision.IsEnabled = mode != "off";
        var choice = Result.PreciseGeometry ? _detail : _compact;
        LblPrecision.Text = mode == "off" ? "明文保留两位小数，精度开关仅适用于 GPSS。"
            : choice == null || _compact == null || _detail == null ? "细线模式适合眼睛、发梢和轮廓，取消勾选可减小脚本。"
            : $"位置步长 {choice.Grid.QPos:G} 像素，尺寸步长 {choice.Grid.QSize:G} 像素。"
              + $"数据部分共 {choice.Pack.Chars:N0} 字符，细线与紧凑相差 {Math.Abs(_detail.Pack.Chars - _compact.Pack.Chars):N0} 字符。";
    }

    /// <summary>
    /// 选中态靠模板里的 Tag 触发器实现：模板内的 Border 是自绘的，
    /// 直接改 Button.BorderBrush/BorderThickness 根本不会生效（第一版就这么写过，几乎看不出来）。
    /// </summary>
    private static void Highlight(Button b, bool on)
    {
        b.Tag = on ? "selected" : null;
        b.Opacity = on ? 1.0 : 0.62;
    }

    // ── 交互 ──────────────────────────────────────────────────
    private void ShowStep(Grid show)
    {
        StepType.Visibility = Visibility.Collapsed;
        StepGia.Visibility = Visibility.Collapsed;
        StepLua.Visibility = Visibility.Collapsed;
        show.Visibility = Visibility.Visible;
    }

    private void OnChooseGia(object sender, RoutedEventArgs e)
    {
        if (!_cloudAvailable) return;
        ShowStep(StepGia);
    }

    private void OnChooseLua(object sender, RoutedEventArgs e) => ShowStep(StepLua);

    private void OnBackToType(object sender, RoutedEventArgs e) => ShowStep(StepType);

    private void OnPickOff(object sender, RoutedEventArgs e) => SelectPackCard("off");
    private void OnPickInline(object sender, RoutedEventArgs e) => SelectPackCard("inline");


    /// <summary>
    /// 接入步骤单独开一页。放在弹窗底栏而不是滚动区里 ——
    /// 之前放在滚动区末尾，窗口一小就被挤出去看不见了（用户实测反馈）。
    /// </summary>
    private void OnShowGuide(object sender, RoutedEventArgs e)
    {
        var wa = SystemParameters.WorkArea;

        var body = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 21,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
        };
        void Line(string s, bool bold = false)
        {
            body.Inlines.Add(new Run(s) { FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
            body.Inlines.Add(new LineBreak());
        }

        Line("① 建容器", true);
        Line("界面控件组管理 → 界面布局 → 默认布局 → 添加界面控件 → 客户端控件容器。");
        Line("② 命名根节点", true);
        Line("选中容器 → 画布设置 → 前往编辑 → 把根「容器节点」改名 GEIMG_Canvas（脚本按这个名字找容器）。");
        Line("③ 建图片模板", true);
        Line("界面控件组库 → 客户端控件模板 → 添加「图片」→ 另存为模板 → 记下「控件模板索引 ID」，填到向导里的「图片控件索引」。");
        Line("④ 映射脚本", true);
        Line("千星沙箱 → 客户端脚本资源管理器 → 客户端脚本映射 → 新建脚本映射 → 选导出的 .lua 文件。");
        Line("⑤ 挂上试玩", true);
        Line("回到 GEIMG_Canvas → 右侧「脚本」页签 → 添加脚本 → 选第 ④ 步的映射 → 保存关卡 → 单人试玩。");
        Line("");
        Line("卡住了先看这几条", true);
        Line("· 只有草地、看不到图元：确认外层「客户端控件容器」在试玩时是开启且可见的。");
        Line("· 日志：千星「日志」窗口里要勾上「客户端脚本」，再试玩一次才有输出。");
        Line("· 图元数为 0 或很少：多半是「图片控件索引」填错，脚本创建控件失败。");
        Line("· 报 table.concat result too large：用的是旧版脚本，用当前版本重新导出即可。");
        Line("· 画面空白但日志显示铺满了：检查贴图资源 ID、画布位置、容器可见性。");

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Max(240, wa.Height - 220),
            Margin = new Thickness(18, 10, 18, 12),
        };

        var ok = new Button
        {
            Content = "知道了",
            Padding = new Thickness(22, 8, 22, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(18, 0, 18, 14),
            Style = (Style)FindResource("PclFilledButton"),
            IsDefault = true,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "在千星沙箱里接入这份 Lua",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(18, 16, 18, 0),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
        };
        Grid.SetRow(title, 0); root.Children.Add(title);
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        Grid.SetRow(ok, 2); root.Children.Add(ok);

        var win = new Window
        {
            Title = "接入步骤",
            Content = root,
            Width = 560,
            Height = Math.Min(560, wa.Height - 60),
            ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)FindResource("BackgroundBrush"),
        };
        win.Left = wa.Left + (wa.Width - win.Width) / 2;
        win.Top = wa.Top + (wa.Height - win.Height) / 2;
        ok.Click += (_, _) => win.Close();
        win.ShowDialog();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnConfirmGia(object sender, RoutedEventArgs e)
    {
        Result.Kind = ExportKind.Gia;
        Result.ObjectName = string.IsNullOrWhiteSpace(TxtObjectName.Text) ? "我的项目" : TxtObjectName.Text.Trim();
        Result.IsAssetGroup = RdoAsset.IsChecked == true;
        DialogResult = true;
    }

    private void OnConfirmLua(object sender, RoutedEventArgs e)
    {
        Result.Kind = ExportKind.Lua;
        var name = (TxtFileName.Text ?? "").Trim();
        if (name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        Result.FileName = string.IsNullOrWhiteSpace(name) ? "geimg_render" : name;
        Result.PrefabId = int.TryParse(TxtPrefabId.Text?.Trim(), out var pid) ? pid : 0;
        Result.AssetId = int.TryParse(TxtAssetId.Text?.Trim(), out var aid) ? aid : 100002;
        Result.FullDataset = ChkFull.IsChecked == true;
        Result.PreciseGeometry = ChkPrecision.IsChecked == true;
        DialogResult = true;
    }
}
