using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GE_IMG_Tool.Lpgs;

namespace GE_IMG_Tool.Services;

/// <summary>Lua 侧的绑定参数。这些属于沙箱配置，必须由人（或实测）填写。</summary>
public sealed class DatasetLuaBinding
{
    /// <summary>客户端控件容器的名称（脚本按名字找父节点）。</summary>
    public string ContainerName { get; set; } = "GEIMG_Canvas";

    /// <summary>图片控件模板的索引 ID（官方参数名 <c>controlPrefabIndex</c>）。0 表示未填。</summary>
    public int ImagePrefabId { get; set; }

    /// <summary>图元用的圆形贴图资源 ID。0 表示未填。</summary>
    public int CircleAssetId { get; set; }

    /// <summary>每帧实例化多少个，防进关卡顿。</summary>
    public int BudgetPerFrame { get; set; } = 40;

    /// <summary>
    /// 分区加载：每铺完这么多个图元算一块，块与块之间停 <see cref="ZoneDelayFrames"/> 帧。
    /// 0 表示不分块（老行为：一路按 budget 铺到底）。
    /// </summary>
    public int ZoneSize { get; set; }

    /// <summary>块与块之间空出的帧数，给引擎留出回收/渲染的时间。</summary>
    public int ZoneDelayFrames { get; set; } = 2;

    /// <summary>实例化策略：<c>instantiate</c> 运行时创建 / <c>pool</c> 用容器里预摆的控件。</summary>
    public string Strategy { get; set; } = "instantiate";

    public int AlphaMax { get; set; } = 255;

    /// <summary>
    /// 图元数据的落地方式（见 <see cref="PackMode"/>）。默认内联 GPSS：自包含单文件、不需要额外映射步骤。
    /// 图元少（&lt; ~800）时解码器那 9 KB 会占大头，但仍不亏；图元多时省得最多。
    /// </summary>
    public PackMode Pack { get; set; } = PackMode.Inline;

    /// <summary>导出的 Lua 文件名（不含扩展名）。沙箱里映射的就是它。</summary>
    public string LuaFileName { get; set; } = "geimg_render";

    /// <summary>
    /// true＝完整数据集（shapes/metrics/manifest/对照图 + lua + README）；
    /// false＝只写一份 Lua 脚本（用户只想拿去沙箱跑）。
    /// </summary>
    public bool ExportFullDataset { get; set; } = true;

    /// <summary>GPSS 编码参数；null 用实测最优的默认组合（见 <see cref="LuaPackWriter.DefaultOptions"/>）。</summary>
    public GpssOptions? PackOptions { get; set; }

    /// <summary>细线优先。在 v1 的位宽内，位置和尺寸尽量使用 1/16 源像素。显式 PackOptions 优先。</summary>
    public bool PreciseGeometry { get; set; } = true;

    /// <summary>内联解码器时是否去掉注释（省 ~1.1 KB，外置文件始终保留注释）。</summary>
    public bool PackStripComments { get; set; } = true;
}

/// <summary>数据集导出的一次调用参数。</summary>
public sealed class DatasetExportOptions
{
    public required string OutDir { get; init; }
    public string SourceFileName { get; init; } = "source.png";
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
    public bool HasAlpha { get; init; }
    public string? ProjectName { get; init; }

    /// <summary>本次拟合耗时（毫秒）。命令台从会话读，界面从计时器读。</summary>
    public long ElapsedMs { get; init; }

    /// <summary>不写三张 PNG（agent 只要数据时省时间）。</summary>
    public bool WriteImages { get; init; } = true;

    public DatasetLuaBinding Lua { get; init; } = new();
}

/// <summary>
/// 导出结果。字段是 settable 的：导出过程要边做边往里累积文件清单与告警，
/// 最后再补上汇总值——**不能最后 new 一个新的返回**，那样累积的东西全丢了
/// （第一版就这么错过，返回的 files 永远是空数组）。
/// </summary>
public sealed class DatasetExportResult
{
    public string OutDir { get; set; } = "";
    public List<string> Files { get; } = new();
    public List<string> Warnings { get; } = new();
    public int ShapeCount { get; set; }
    public double? VisualScore { get; set; }
    public double? LuaVisualScore { get; set; }
    public GpssOptions? Geometry { get; set; }
    public double Rmse { get; set; }
    public double MatchPercent { get; set; }
    public double CoveragePercent { get; set; }
    public string LuaPath { get; set; } = "";
    public string ManifestPath { get; set; } = "";
    public string ShapesPath { get; set; } = "";

    /// <summary>数据落地方式（Off/Inline/External）。</summary>
    public PackMode PackMode { get; set; } = PackMode.Off;

    /// <summary>GPSS 紧凑包的 base85 字符数（Off 模式为 0）。</summary>
    public int PackChars { get; set; }

    /// <summary>传统明文紧凑行的字符数，用来算压缩比。</summary>
    public int LegacyChars { get; set; }

    /// <summary>生成的 geimg_render.lua 的字符数（含图表头/解码器/数据）。</summary>
    public int ScriptChars { get; set; }

    /// <summary>外置模式下降码器文件的路径（内联/关闭时为 null）。</summary>
    public string? DecoderPath { get; set; }

    /// <summary>数据部分的压缩比（明文 / 紧凑包）。</summary>
    public double PackRatio => PackChars > 0 ? (double)LegacyChars / PackChars : 1.0;
}

/// <summary>
/// 把一次拟合导出成「数据集」：图元 + 重建参数 + 可直接用的 Lua。
/// </summary>
/// <remarks>
/// <para>
/// 与 <c>导出为 GIA 对象组</c>的区别：那条路要联网让服务端打包成 .gia；这里**纯本地**，
/// 产物是给人看、给 agent 读、给沙箱用的文件（JSON/CSV/PNG/Lua）。
/// </para>
/// <para>
/// 目录结构与字段见 <c>LUA对接资料/GEIMG_Lua数据集与后台命令方案.md</c> §3。两条实现取舍：
/// <list type="bullet">
/// <item><b>shapes.json 存源图像素</b>（与方案一致）——同一份数据能换不同画布映射复用；
/// 画布换算交给 Lua 侧运行时做（每图元四次算术，可忽略），映射常量集中在 <c>CFG</c> 里便于改。</item>
/// <item><b>图元坐标必须先从拟合分辨率换算回源图</b>：引擎里的图元是拟合分辨率下的，
/// 原图长边超过 max-dim 时两者差一个比例（见 <see cref="FittingEngine.ShapeToSource"/>）。</item>
/// </list>
/// </para>
/// </remarks>
public static class DatasetExporter
{
    private static readonly JsonSerializerOptions JsonPretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const int FormatVersion = 1;

    /// <summary>preview_overlay 里图元的不透明度：留一半给源图，偏差才看得出来。</summary>
    private const float OverlayShapeOpacity = 0.55f;

    /// <summary>
    /// 以**源图**为基准的画布映射（源图像素 → Lua UI 画布 1600×900）。
    /// </summary>
    /// <remarks>
    /// 不能直接用 <see cref="FittingEngine.ComputeMapping"/>：那个是用"拟合分辨率下的内容尺寸"
    /// 算的（GIA 导出需要的尺度），而数据集的坐标是源图像素，基准必须一致。
    /// 两者的**视觉效果相同**——各自把自己的基准铺满安全框，画面一样；但只有源图基准
    /// 才和数据集里的坐标自洽。
    /// </remarks>
    public static (double scale, double offX, double offY) CanvasMappingFor(
        int srcW, int srcH, double scaleFactor)
    {
        if (srcW <= 0) srcW = 1;
        if (srcH <= 0) srcH = 1;
        double auto = Math.Min(1120.0 / srcW, 630.0 / srcH);
        double scale = scaleFactor > 0 ? scaleFactor : auto;
        return (scale, 800 - srcW * scale / 2, 450 - srcH * scale / 2);
    }

    /// <summary>映射基准是源图还是用户指定的缩放（写进 manifest 便于追溯）。</summary>
    private static string MappingBasis(FittingEngine engine)
        => engine.Settings.ScaleFactor > 0 ? "settings.scale_factor" : "auto_fit_safe_frame";

    /// <summary>误差热力图的取色（0 好 → 1 差）。</summary>
    private static Color Heat(double t)
    {
        t = Math.Clamp(t, 0, 1);
        // 蓝 → 青 → 黄 → 红，够看出层次即可
        double r = Math.Clamp(3 * t - 1, 0, 1);
        double g = Math.Clamp(t < 0.5 ? 3 * t : 3 - 3 * t, 0, 1);
        double b = Math.Clamp(1 - 3 * t, 0, 1);
        return Color.FromArgb(255, (int)(r * 255), (int)(g * 255), (int)(b * 255));
    }

    public static DatasetExportResult Export(FittingEngine engine, DatasetExportOptions opt)
    {
        var result = new DatasetExportResult { OutDir = opt.OutDir };
        var shapes = engine.AppliedShapes;
        if (shapes.Count == 0)
            throw new InvalidOperationException("没有可导出的图元：先做一次拟合");

        Directory.CreateDirectory(opt.OutDir);

        if (opt.Lua.AlphaMax is < 0 or > 255)
            throw new ArgumentOutOfRangeException(nameof(opt.Lua.AlphaMax), "Alpha 上限范围为 0 至 255。");
        var entries = LuaProjection.CreateEntries(engine);
        var transport = GpssEncoder.FromEntries(entries);
        var geometry = opt.Lua.PackOptions ?? GpssEncoder.GeometryOptions(transport, opt.Lua.PreciseGeometry);
        // ── Lua 脚本内容先算出来（manifest 里要写数据体积；文件在下面统一落盘）──
        var builtLua = LuaGenerator.BuildSelfContained(engine, opt, entries, out var packStats, out var effectivePack, geometry);
        result.Geometry = effectivePack == PackMode.Off ? null : geometry;
        int legacyChars = LuaPackWriter.LegacyCharCount(entries);

        // ── 指标 ──
        double rmse = engine.Rmse;
        double match = engine.Improvement;

        double coverage = 0;
        Bitmap? preview = null;
        try
        {
            preview = engine.RenderShapesOnly();
            coverage = CoveragePercent(engine, preview);
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"算覆盖率失败：{ex.Message}");
        }

        using var previewOwner = preview;
        // ── 只要 Lua：不写 shapes/metrics/manifest/图，只出一份脚本 ──
        if (!opt.Lua.ExportFullDataset)
        {
            Directory.CreateDirectory(opt.OutDir);
            var onlyPath = Path.Combine(opt.OutDir, opt.Lua.LuaFileName + ".lua");
            File.WriteAllText(onlyPath, builtLua, new UTF8Encoding(false));
            result.Files.Add(onlyPath);
            result.PackMode = effectivePack;
            result.LegacyChars = legacyChars;
            result.ScriptChars = builtLua.Length;
            result.PackChars = effectivePack == PackMode.Off ? 0 : packStats?.Chars ?? 0;
            result.OutDir = opt.OutDir;
            result.LuaPath = onlyPath;
            result.ShapeCount = entries.Count;
            result.Rmse = Math.Round(rmse, 4);
            result.MatchPercent = Math.Round(match, 2);
            result.CoveragePercent = Math.Round(coverage, 2);
            if (opt.Lua.ImagePrefabId == 0 || opt.Lua.CircleAssetId == 0)
                result.Warnings.Add("绑定参数没填全（图片控件索引 / 贴图资源 ID）：脚本进沙箱跑不起来");
            if (effectivePack != opt.Lua.Pack && packStats is not null)
                result.Warnings.Add($"图元太少，内联压缩不划算（净省 {LuaPackWriter.InlineNetSaving(packStats)} 字符），"
                                    + "已自动改用明文紧凑行。");
            return result;
        }

        // ── shapes.json / shapes.csv ──
        var shapesPath = Path.Combine(opt.OutDir, "shapes.json");
        File.WriteAllText(shapesPath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["format"] = "geimg-shapes",
            ["format_version"] = FormatVersion,
            ["space"] = "source_image_pixels",
            ["count"] = entries.Count,
            ["note"] = "数组顺序即绘制顺序（下标 0 在最底层）；坐标是源图像素，画布换算见 manifest.canvas",
            ["shapes"] = entries,
        }, JsonPretty), new UTF8Encoding(false));
        result.Files.Add(shapesPath);

        var csvPath = Path.Combine(opt.OutDir, "shapes.csv");
        WriteCsv(csvPath, shapes, engine);
        result.Files.Add(csvPath);

        // ── metrics.json（agent 的决策依据）──
        var metricsPath = Path.Combine(opt.OutDir, "metrics.json");
        var metrics = BuildMetrics(engine, rmse, match, coverage, opt);
        // Fit loss describes the selected kernel. The visual report must measure
        // the actual ellipse preview saved below, including any missing coverage.
        if (preview != null && engine.TargetImage is { } reference)
        {
            try
            {
                using var heat = opt.WriteImages ? new Bitmap(preview.Width, preview.Height) : null;
                var visual = PerceptualQuality.Compare(reference, preview, heatmap: heat);
                metrics["perceptual"] = visual;
                result.VisualScore = visual.Score;
                metrics["perceptual_basis"] = "preview.png 与拟合分辨率原图，透明像素在黑白两种底色上分别比较";
                if (heat != null)
                {
                    string heatPath = Path.Combine(opt.OutDir, "perceptual_diff.png");
                    heat.Save(heatPath, ImageFormat.Png);
                    result.Files.Add(heatPath);
                }
                var layers = LuaProjection.FromEngine(engine).ToFittingSpace(transport, result.Geometry, opt.Lua.AlphaMax);
                using var luaPreview = FittingEngine.RenderExportPreview(reference.Size, layers);
                var luaReport = PerceptualQuality.Compare(reference, luaPreview);
                result.LuaVisualScore = luaReport.Score;
                metrics["lua_perceptual"] = luaReport;
                metrics["lua_perceptual_basis"] = "按 Lua 导出精度和 Alpha 上限重绘至拟合分辨率，未模拟实机控件与贴图。";
                if (opt.WriteImages)
                {
                    string imagePath = Path.Combine(opt.OutDir, "lua_preview.png");
                    luaPreview.Save(imagePath, ImageFormat.Png);
                    result.Files.Add(imagePath);
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"感知评估失败，保留其他导出结果。{ex.Message}");
            }
        }
        File.WriteAllText(metricsPath, JsonSerializer.Serialize(metrics, JsonPretty), new UTF8Encoding(false));
        result.Files.Add(metricsPath);

        // ── manifest.json ──
        var manifestPath = Path.Combine(opt.OutDir, "manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(
            BuildManifest(engine, opt, rmse, match, coverage, effectivePack, geometry, packStats, legacyChars, builtLua.Length),
            JsonPretty), new UTF8Encoding(false));
        result.Files.Add(manifestPath);

        // ── 三张图 ──
        if (opt.WriteImages)
        {
            try
            {
                if (preview != null)
                {
                    var previewPath = Path.Combine(opt.OutDir, "preview.png");
                    preview.Save(previewPath, ImageFormat.Png);
                    result.Files.Add(previewPath);

                    var target = engine.TargetImage;
                    if (target != null)
                    {
                        var overlayPath = Path.Combine(opt.OutDir, "preview_overlay.png");
                        using (var overlay = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppArgb))
                        {
                            using (var g = Graphics.FromImage(overlay))
                            {
                                g.DrawImage(target, 0, 0);
                                // 图元画成**半透明**：它的用途是"看偏差"，全不透明就把源图盖住了，
                                // 偏差反而看不见（第一版就是这样，看起来和 preview.png 没区别）
                                using var ia = new ImageAttributes();
                                ia.SetColorMatrix(new ColorMatrix { Matrix33 = OverlayShapeOpacity });
                                g.DrawImage(preview,
                                    new Rectangle(0, 0, overlay.Width, overlay.Height),
                                    0, 0, preview.Width, preview.Height, GraphicsUnit.Pixel, ia);
                            }
                            overlay.Save(overlayPath, ImageFormat.Png);
                        }
                        result.Files.Add(overlayPath);

                        var diffPath = Path.Combine(opt.OutDir, "diff.png");
                        using var diff = BuildDiff(target, preview);
                        diff.Save(diffPath, ImageFormat.Png);
                        result.Files.Add(diffPath);
                    }
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"出图失败（数据文件已写出）：{ex.Message}");
            }
        }

        // ── Lua ──
        var luaDir = Path.Combine(opt.OutDir, "lua");
        Directory.CreateDirectory(luaDir);
        var luaPath = Path.Combine(luaDir, opt.Lua.LuaFileName + ".lua");
        File.WriteAllText(luaPath, builtLua, new UTF8Encoding(false));
        result.Files.Add(luaPath);

        // 外置解码器：多交付一个文件（沙箱侧要额外映射它）
        string? decoderPath = null;
        if (effectivePack == PackMode.External)
        {
            decoderPath = Path.Combine(luaDir, "geimg_pack.lua");
            File.WriteAllText(decoderPath, LuaPackWriter.LoadDecoder(), new UTF8Encoding(false));
            result.Files.Add(decoderPath);
        }

        var dataPath = Path.Combine(luaDir, "data.lua");
        File.WriteAllText(dataPath, LuaGenerator.BuildDataOnly(opt, entries), new UTF8Encoding(false));
        result.Files.Add(dataPath);

        // 输出根目录再放一份纯文本说明：整套导出里每个文件是干什么的
        try
        {
            var rootReadme = Path.Combine(opt.OutDir, "README.txt");
            File.WriteAllText(rootReadme, LuaGenerator.BuildRootReadme(engine, opt, entries.Count, effectivePack, packStats),
                new UTF8Encoding(false));
            result.Files.Add(rootReadme);
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"写 README.txt 失败：{ex.Message}");
        }

        var readmePath = Path.Combine(luaDir, "README.md");
        File.WriteAllText(readmePath, LuaGenerator.BuildReadme(engine, opt, entries.Count, effectivePack), new UTF8Encoding(false));
        result.Files.Add(readmePath);

        // 体积统计：给界面/CLI/manifest 一个可核对的数字（agent 也看得到）
        result.PackMode = effectivePack;
        result.LegacyChars = legacyChars;
        result.ScriptChars = builtLua.Length;
        result.PackChars = effectivePack == PackMode.Off ? 0 : packStats?.Chars ?? 0;
        result.DecoderPath = decoderPath;

        if (opt.Lua.ImagePrefabId == 0 || opt.Lua.CircleAssetId == 0)
            result.Warnings.Add("Lua 绑定参数还没填全（图片控件模板索引 / 圆形贴图资源 ID）——"
                                + "它们是编辑器侧的东西，填好之前脚本跑不起来，见 lua/README.md");
        if (effectivePack != opt.Lua.Pack && packStats is not null)
            result.Warnings.Add($"图元太少，内联压缩不划算（净省 {LuaPackWriter.InlineNetSaving(packStats)} 字符 < 门槛 "
                                + $"{LuaPackWriter.InlineMinNetSavingChars}）：已自动改用明文紧凑行，"
                                + "脚本更大但不需要解码器。图元数上去后会自动回到内联。");
        if (effectivePack == PackMode.External)
            result.Warnings.Add("数据是 GPSS 外置解码器模式：沙箱里要把 geimg_pack.lua 一起映射并挂上，"
                                + "否则脚本会报「找不到解码器 Gpss」。求稳可改成内联模式。");

        result.OutDir = opt.OutDir;
        result.ShapeCount = entries.Count;
        result.Rmse = Math.Round(rmse, 4);
        result.MatchPercent = Math.Round(match, 2);
        result.CoveragePercent = Math.Round(coverage, 2);
        result.LuaPath = luaPath;
        result.ManifestPath = manifestPath;
        result.ShapesPath = shapesPath;
        return result;
    }

    // ────────────────────────── 各部分 ──────────────────────────

    private static Dictionary<string, object?> BuildManifest(FittingEngine engine, DatasetExportOptions opt,
        double rmse, double match, double coverage, PackMode effectivePack, GpssOptions geometry,
        PackStats? packStats = null, int legacyChars = 0, int scriptChars = 0)
    {
        var s = engine.Settings;
        int srcW = engine.SourceOriginalWidth > 0 ? engine.SourceOriginalWidth : opt.SourceWidth;
        int srcH = engine.SourceOriginalHeight > 0 ? engine.SourceOriginalHeight : opt.SourceHeight;
        var (scale, offX, offY) = CanvasMappingFor(srcW, srcH, s.ScaleFactor);

        return new Dictionary<string, object?>
        {
            ["format"] = "geimg-dataset",
            ["format_version"] = FormatVersion,
            ["generator"] = new Dictionary<string, object?>
            {
                ["app"] = "GE-IMG Tool",
                ["version"] = App.Version,
                ["created_at"] = DateTimeOffset.Now.ToString("O"),
            },
            ["source"] = new Dictionary<string, object?>
            {
                ["file"] = Path.GetFileName(opt.SourceFileName),
                ["width"] = opt.SourceWidth,
                ["height"] = opt.SourceHeight,
                ["original_width"] = opt.OriginalWidth,
                ["original_height"] = opt.OriginalHeight,
                ["has_alpha"] = opt.HasAlpha,
                ["fit_width"] = engine.ImageWidth,
                ["fit_height"] = engine.ImageHeight,
                ["edge_padding"] = engine.EdgePadding,
            },
            ["fit"] = new Dictionary<string, object?>
            {
                // 是哪个算法核心拟的 —— 换核之后必须能追溯回具体版本
                ["core"] = new Dictionary<string, object?>
                {
                    ["name"] = Services.Lpgs.LpgsCoreHost.Current.Name,
                    ["version"] = Services.Lpgs.LpgsCoreHost.Current.Version,
                    ["source"] = Services.Lpgs.LpgsCoreHost.HasPlugin ? "plugin" : "built-in",
                },
                ["mode"] = s.PreserveTransparency ? "transparent" : "standard",
                ["max_shapes"] = s.MaxShapes,
                ["actual_shapes"] = engine.ShapeCount,
                ["candidates"] = s.Candidates,
                ["speed"] = s.Speed,
                ["kernel"] = s.KernelId,
                ["seed"] = s.Seed,
                ["lpgs_options"] = s.Extra,
                ["regions"] = s.Regions?.Select(r => new
                {
                    name = r.Name, x = r.X, y = r.Y, w = r.W, h = r.H,
                    share = r.Share, weight = r.Weight, sizeScale = r.SizeScale,
                }).ToArray(),
                ["repair_share"] = s.RepairShare,
                ["reserve_ratio"] = s.ReserveRatio,
                ["kinds"] = new Dictionary<string, object?>
                {
                    ["circle"] = s.EnableCircle,
                    ["ellipse"] = s.EnableEllipse,
                    ["line"] = s.EnableLine,
                },
                ["edge_aware"] = s.EdgeAwareMode,
                ["alpha_threshold"] = s.AlphaThreshold,
                ["max_dim"] = s.MaxDim,
                ["use_custom_max_dim"] = s.UseCustomMaxDim,
                ["max_dim_percent"] = s.MaxDimPercent,
                ["use_alternate_bg"] = s.UseAlternateBg,
                ["alternate_interval"] = s.AlternateInterval,
            },
            ["quality"] = new Dictionary<string, object?>
            {
                ["rmse"] = Math.Round(rmse, 4),
                ["match_percent"] = Math.Round(match, 2),
                ["coverage_percent"] = Math.Round(coverage, 2),
                ["elapsed_ms"] = opt.ElapsedMs,
                ["note"] = "这些数字只用于定位与发现倒退，不是质量判据——是否可用要看 preview_overlay.png",
            },
            ["canvas"] = new Dictionary<string, object?>
            {
                ["space"] = "lua_ui",
                ["width"] = 1600,
                ["height"] = 900,
                ["center_x"] = 800,
                ["center_y"] = 450,
                ["scale"] = Math.Round(scale, 6),
                ["offset_x"] = Math.Round(offX, 3),
                ["offset_y"] = Math.Round(offY, 3),
                ["flip_y"] = true,
                ["anchors"] = "center",
                ["pivot"] = new[] { 0.5, 0.5 },
                ["basis"] = MappingBasis(engine),
                ["source_width"] = srcW,
                ["source_height"] = srcH,
                ["formula"] = new[]
                {
                    "luaX = offset_x + srcX * scale",
                    "luaY = offset_y + (原图高 - srcY) * scale      -- 注意 Y 轴翻转",
                },
                ["verified"] = false,
                ["note"] = "这套映射沿用 GIA 画布（1600×900、中心 800,450）。"
                           + "「编辑器里容器默认变换是否正好等于它」还没在沙箱里实测过（方案 §3.2 的 P0），"
                           + "所以 Lua 侧把映射放在 CFG 里、运行时换算，实测后改一处即可",
            },
            ["lua"] = new Dictionary<string, object?>
            {
                ["asset_source"] = "StaticReference",
                ["strategy"] = opt.Lua.Strategy,
                ["image_prefab_id"] = opt.Lua.ImagePrefabId,
                ["circle_asset_id"] = opt.Lua.CircleAssetId,
                ["container_control_name"] = opt.Lua.ContainerName,
                ["instantiate_budget_per_frame"] = opt.Lua.BudgetPerFrame,
                // 分区加载：图元按顺序切块，每块铺完给引擎留几帧喘息（避免一帧塞太猛把沙箱卡死）
                ["zone_size"] = opt.Lua.ZoneSize,
                ["zone_delay_frames"] = opt.Lua.ZoneDelayFrames,
                ["zone_count"] = opt.Lua.ZoneSize > 0 ? (int)Math.Ceiling(engine.ShapeCount / (double)opt.Lua.ZoneSize) : 1,
                ["alpha_max"] = opt.Lua.AlphaMax,
                ["unfilled_warning"] = opt.Lua.ImagePrefabId == 0 || opt.Lua.CircleAssetId == 0
                    ? "有 0 值：这些是编辑器侧的绑定参数，必须填了脚本才能跑"
                    : null,
                // 图元数据落地方式与体积（agent 据此判断要不要换模式）
                ["pack"] = new Dictionary<string, object?>
                {
                    ["mode"] = LuaPackWriter.ModeName(effectivePack),
                    // 品牌标识：这是自研算法 GPSS，不是通用压缩器
                    ["algorithm"] = effectivePack == PackMode.Off ? null : $"{GpssBrand.Name} {GpssBrand.FullName}",
                    ["algorithm_version"] = effectivePack == PackMode.Off ? null : LuaPackWriter.FormatVersion,
                    ["requested_mode"] = LuaPackWriter.ModeName(opt.Lua.Pack),
                    ["auto_downgraded"] = effectivePack != opt.Lua.Pack,
                    ["format"] = effectivePack == PackMode.Off ? "plain-rows" : "gpss",
                    ["format_version"] = effectivePack == PackMode.Off ? null : LuaPackWriter.FormatVersion,
                    ["q_pos"] = effectivePack == PackMode.Off ? null : geometry.QPos,
                    ["q_size"] = effectivePack == PackMode.Off ? null : geometry.QSize,
                    ["flags"] = effectivePack == PackMode.Off ? null : geometry.Flags,
                    ["decoder_file"] = effectivePack == PackMode.External ? "lua/geimg_pack.lua" : null,
                    ["decoder_inlined"] = effectivePack == PackMode.Inline,
                    ["data_chars"] = packStats?.Chars,
                    ["data_bytes"] = packStats?.Bytes,
                    ["legacy_chars"] = legacyChars,
                    ["ratio"] = packStats is { Chars: > 0 } ? Math.Round((double)legacyChars / packStats.Chars, 2) : null,
                    // 内联门槛：净省 < 门槛时导出会自动退回明文（见 LuaPackWriter.ShouldUseInline）
                    ["net_saving_chars"] = packStats is null ? null : LuaPackWriter.InlineNetSaving(packStats),
                    ["inline_min_net_saving"] = LuaPackWriter.InlineMinNetSavingChars,
                    ["script_chars"] = scriptChars,
                    ["note"] = effectivePack switch
                    {
                        PackMode.Inline => "解码器已内联，自包含单文件；代价是脚本固定多约 9 KB",
                        PackMode.External => "解码器在同目录 geimg_pack.lua，沙箱里必须一起映射（该模式未实测）",
                        _ when effectivePack != opt.Lua.Pack =>
                            "图元太少，内联压缩不划算（净省 " + (packStats is null ? 0 : LuaPackWriter.InlineNetSaving(packStats))
                            + " 字符 < 门槛 " + LuaPackWriter.InlineMinNetSavingChars + "），已自动退回明文",
                        _ => "明文紧凑行，无需解码器",
                    },
                },
            },
            ["files"] = new Dictionary<string, object?>
            {
                ["shapes"] = "shapes.json",
                ["shapes_table"] = "shapes.csv",
                ["metrics"] = "metrics.json",
                ["preview"] = opt.WriteImages ? "preview.png" : null,
                ["lua_preview"] = opt.WriteImages ? "lua_preview.png" : null,
                ["preview_overlay"] = opt.WriteImages ? "preview_overlay.png" : null,
                ["diff"] = opt.WriteImages ? "diff.png" : null,
                ["perceptual_diff"] = opt.WriteImages ? "perceptual_diff.png" : null,
                ["lua"] = "lua/geimg_render.lua",
                ["lua_decoder"] = opt.Lua.Pack == PackMode.External ? "lua/geimg_pack.lua" : null,
            },
        };
    }

    private static Dictionary<string, object?> BuildMetrics(FittingEngine engine, double rmse, double match,
        double coverage, DatasetExportOptions opt)
    {
        var grid = engine.GetErrorGridSnapshot(out int cols, out int rows);
        object? gridObj = null;
        List<Dictionary<string, object?>> worst = new();

        if (grid != null && cols > 0 && rows > 0)
        {
            double max = 0;
            foreach (var v in grid) max = Math.Max(max, v);
            var normalized = new double[grid.Length];
            for (int i = 0; i < grid.Length; i++)
                normalized[i] = max > 0 ? Math.Round(grid[i] / max, 4) : 0;

            // 格子换算：网格建在**拟合分辨率的 padded 空间**上（BuildErrorGrid 就是这么遍历的），
            // 所以换算到源图像素要走「减 padding → 乘原图/内容 的比例」两步。
            int cell = engine.ImageWidth > 0 && cols > 0
                ? (int)Math.Ceiling(engine.ImageWidth / (double)cols) : 0;
            double contentW = Math.Max(1, engine.ImageWidth - engine.EdgePadding * 2);
            double contentH = Math.Max(1, engine.ImageHeight - engine.EdgePadding * 2);
            int srcW = engine.SourceOriginalWidth > 0 ? engine.SourceOriginalWidth : opt.SourceWidth;
            int srcH = engine.SourceOriginalHeight > 0 ? engine.SourceOriginalHeight : opt.SourceHeight;
            double kx = srcW / contentW;
            double ky = srcH / contentH;

            gridObj = new Dictionary<string, object?>
            {
                ["cols"] = cols,
                ["rows"] = rows,
                ["origin"] = "top_left",
                ["normalized"] = true,
                ["max_value"] = Math.Round(max, 6),
                ["cell_size_px"] = cell,
                ["space"] = "fit_resolution_padded_pixels",
                ["to_source_pixels"] =
                    $"srcX = (col * {cell} - {engine.EdgePadding}) * {kx:F6}；"
                    + $"srcY = (row * {cell} - {engine.EdgePadding}) * {ky:F6}",
                ["values"] = normalized,
            };

            // 最差块直接给出**源图像素矩形**，agent 拿去就能 region add，不用自己换算
            worst = normalized
                .Select((v, i) => (v, i))
                .OrderByDescending(t => t.v)
                .Take(5)
                .Select(t =>
                {
                    int col = t.i % cols, row = t.i / cols;
                    double x = (col * (double)cell - engine.EdgePadding) * kx;
                    double y = (row * (double)cell - engine.EdgePadding) * ky;
                    double w = cell * kx, h = cell * ky;
                    return new Dictionary<string, object?>
                    {
                        ["col"] = col,
                        ["row"] = row,
                        ["error"] = t.v,
                        ["source_rect"] = new Dictionary<string, object?>
                        {
                            ["x"] = Math.Round(Math.Max(0, x), 1),
                            ["y"] = Math.Round(Math.Max(0, y), 1),
                            ["w"] = Math.Round(w, 1),
                            ["h"] = Math.Round(h, 1),
                        },
                        ["how_to_use"] = "把这四元组直接喂给 region add <名> x,y,w,h，再做 region fit",
                    };
                })
                .ToList();
        }

        return new Dictionary<string, object?>
        {
            ["format"] = "geimg-metrics",
            ["format_version"] = FormatVersion,
            ["kernel"] = engine.Settings.KernelId,
            ["search"] = engine.Settings.Extra.GetValueOrDefault("strategy", "detail"),
            ["rmse_basis"] = "每通道 RMSE，分母为拟合画布像素数 × 3。细节模式下的透明图使用黑白双底均方误差。",
            ["rmse"] = Math.Round(rmse, 4),
            ["match_percent"] = Math.Round(match, 2),
            ["coverage_percent"] = Math.Round(coverage, 2),
            ["shape_count"] = engine.ShapeCount,
            ["elapsed_ms"] = opt.ElapsedMs,
            ["error_grid"] = gridObj,
            ["worst_tiles"] = worst,
            ["how_to_use"] = "worst_tiles 指出最该补的地方：把那块的矩形登记成区域再做二次拟合，"
                             + "比整体加图元高效得多（实测同一块脸：定向 +300 图元降 51%，均匀 +400 只降 11%）",
        };
    }

    private static void WriteCsv(string path, IReadOnlyList<ShapeData> shapes, FittingEngine engine)
    {
        var sb = new StringBuilder();
        sb.AppendLine("index,type,x,y,width,height,rotation_deg,angle_rad,r,g,b,a_0_255,opacity_0_100");
        for (int i = 0; i < shapes.Count; i++)
        {
            var shape = shapes[i];
            var (x, y, w, h) = engine.ShapeToSource(shape);
            double rot = shape.Type == "circle" ? 0 : -shape.Angle * 180.0 / Math.PI;
            sb.AppendLine(string.Join(',',
                i.ToString(CultureInfo.InvariantCulture),
                shape.Type,
                x.ToString("F2", CultureInfo.InvariantCulture),
                y.ToString("F2", CultureInfo.InvariantCulture),
                w.ToString("F2", CultureInfo.InvariantCulture),
                h.ToString("F2", CultureInfo.InvariantCulture),
                rot.ToString("F2", CultureInfo.InvariantCulture),
                shape.Angle.ToString("F6", CultureInfo.InvariantCulture),
                shape.R.ToString(CultureInfo.InvariantCulture),
                shape.G.ToString(CultureInfo.InvariantCulture),
                shape.B.ToString(CultureInfo.InvariantCulture),
                ((int)Math.Round(shape.A * 255)).ToString(CultureInfo.InvariantCulture),
                ((int)Math.Round(shape.A * 100)).ToString(CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>覆盖率：源图可见像素里，有多少被图元真正盖住了（alpha ≥ 阈值）。</summary>
    private static double CoveragePercent(FittingEngine engine, Bitmap? shapesOnly)
    {
        var target = engine.TargetImage;
        if (target == null || shapesOnly == null) return 0;
        if (target.Width != shapesOnly.Width || target.Height != shapesOnly.Height) return 0;

        int threshold = Math.Max(1, engine.Settings.AlphaThreshold);
        long visible = 0, covered = 0;
        var tRect = new Rectangle(0, 0, target.Width, target.Height);
        var tData = target.LockBits(tRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var sData = shapesOnly.LockBits(tRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var tBytes = new byte[tData.Stride * target.Height];
            var sBytes = new byte[sData.Stride * shapesOnly.Height];
            System.Runtime.InteropServices.Marshal.Copy(tData.Scan0, tBytes, 0, tBytes.Length);
            System.Runtime.InteropServices.Marshal.Copy(sData.Scan0, sBytes, 0, sBytes.Length);

            for (int y = 0; y < target.Height; y++)
            {
                int tRow = y * tData.Stride, sRow = y * sData.Stride;
                for (int x = 0; x < target.Width; x++)
                {
                    if (tBytes[tRow + x * 4 + 3] < threshold) continue;   // 透明区不算
                    visible++;
                    if (sBytes[sRow + x * 4 + 3] >= threshold) covered++;
                }
            }
        }
        finally
        {
            target.UnlockBits(tData);
            shapesOnly.UnlockBits(sData);
        }

        return visible > 0 ? covered * 100.0 / visible : 0;
    }

    /// <summary>误差热力图：只看源图可见像素，|目标 - 当前| 归一化后上色。</summary>
    private static Bitmap BuildDiff(Bitmap target, Bitmap current)
    {
        var rect = new Rectangle(0, 0, target.Width, target.Height);
        var tData = target.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var diff = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppArgb);
        var dData = diff.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var tBytes = new byte[tData.Stride * target.Height];
            var cBytes = new byte[cData.Stride * current.Height];
            System.Runtime.InteropServices.Marshal.Copy(tData.Scan0, tBytes, 0, tBytes.Length);
            System.Runtime.InteropServices.Marshal.Copy(cData.Scan0, cBytes, 0, cBytes.Length);

            var dBytes = new byte[dData.Stride * diff.Height];
            double maxErr = 255.0 * Math.Sqrt(3);   // 单像素最大 RGB 距离

            for (int y = 0; y < target.Height; y++)
            {
                int tRow = y * tData.Stride, cRow = y * cData.Stride, dRow = y * dData.Stride;
                for (int x = 0; x < target.Width; x++)
                {
                    int o = x * 4;
                    if (tBytes[tRow + o + 3] < 128)
                    {
                        dBytes[dRow + o + 3] = 0;      // 透明区留白
                        continue;
                    }
                    double db = tBytes[tRow + o] - cBytes[cRow + o];
                    double dg = tBytes[tRow + o + 1] - cBytes[cRow + o + 1];
                    double dr = tBytes[tRow + o + 2] - cBytes[cRow + o + 2];
                    var color = Heat(Math.Sqrt(db * db + dg * dg + dr * dr) / maxErr);
                    dBytes[dRow + o] = color.B;
                    dBytes[dRow + o + 1] = color.G;
                    dBytes[dRow + o + 2] = color.R;
                    dBytes[dRow + o + 3] = 255;
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(dBytes, 0, dData.Scan0, dBytes.Length);
        }
        finally
        {
            target.UnlockBits(tData);
            current.UnlockBits(cData);
            diff.UnlockBits(dData);
        }
        return diff;
    }
}
