using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>inspect</c>：以视觉为核心的观察接口（方案 §5）。
/// 产物以**图片**为主，JSON 只是附带导航信息——数值不承担质量判据的职责。
/// </summary>
/// <remarks>
/// 坐标对外一律是源图像素；<c>--zoom</c> 也以源图像素为基准（100% = 一个源像素对一个输出像素），
/// 这样无论是在原图上还是拟合分辨率的结果上裁剪，"放大多少"的含义都一致。
/// </remarks>
internal static class InspectCommand
{
    /// <summary>auto 缩放时想要的目标宽度（px）。约 600px 是视觉模型能判读细节的尺度。</summary>
    private const int TargetCropWidth = 600;

    private static readonly string[] ValidModes = { "result", "source", "overlay", "split", "diff" };

    public static object? Run(CliContext c, string? forcedRegion = null)
    {
        c.EnsureNoExtraArgs();

        var srcInfo = c.Session.SourceImage
            ?? throw CliFailureException.NotAvailable("会话里没有源图，无法观察",
                "先回到步骤 2 执行 image add <路径>");

        // 只读装载：要判断的正是当前拟合结果的画面，所以需要引擎里同时有源图与图元
        new FittingSession(c).Prepare(warnOnResume: false);

        var engine = c.Engine;
        var mapping = ImageComposer.MappingOf(engine, srcInfo.Width, srcInfo.Height);

        // ── 观察范围（源图坐标）──
        var (scopeRect, scopeLabel, scopeRegion) = ResolveScope(c, forcedRegion);

        // ── 输出目录 ──
        var outDir = c.Invocation.Opt("out");
        if (outDir != null)
        {
            try { Directory.CreateDirectory(Path.GetFullPath(outDir)); }
            catch (Exception ex) { throw new CliFailureException(ExitCode.Failed, $"无法创建输出目录: {ex.Message}"); }
        }
        else
        {
            c.Warn("没有给 --out，本次不产出任何图片；视觉判据需要图片，建议加 --out <目录>");
        }

        var mode = (c.Invocation.Opt("mode") ?? "result").ToLowerInvariant();
        if (!ValidModes.Contains(mode))
            throw CliFailureException.Usage($"未知的 --mode: {mode}", "可选: " + string.Join(" | ", ValidModes));

        bool smooth = c.Invocation.Options.ContainsKey("smooth");
        bool grid = c.Invocation.Options.ContainsKey("grid");
        int gridStep = ParseGridStep(c);
        double zoomSource = ResolveZoom(c, scopeRect);

        int columns = 2, rows = 2;
        if (c.Invocation.Opt("tiles") is string tilesRaw) ParseTiles(tilesRaw, out columns, out rows);
        int worstN = ParseIntOpt(c, "worst", 4, 0, 64);

        var images = new Dictionary<string, object?>();

        try
        {
            // ── 主视图 ──
            if (outDir != null)
            {
                using var composed = Compose(c, engine, mapping, srcInfo, scopeRect, zoomSource, mode, smooth, grid, gridStep);
                if (composed != null)
                {
                    var path = SaveTo(outDir, composed, $"{SafeName(scopeLabel)}_{mode}");
                    images[mode == "result" ? "result" : mode] = path;
                }
            }

            // ── 并排对照（源图 vs 结果，或源图 vs 之前保存的结果）──
            if (outDir != null && (mode == "split" || c.Invocation.Opt("compare") != null))
            {
                var path = BuildComparison(c, engine, mapping, srcInfo, scopeRect, zoomSource, smooth, grid, gridStep, outDir, scopeLabel);
                if (path != null) images["side_by_side"] = path;
            }

            // ── 分块：找出最差的几块 ──
            var worstTiles = new List<Dictionary<string, object?>>();
            double[]? tileDiff = null;
            if (engine.TargetImage != null && engine.CurrentImage != null && engine.ShapeCount > 0)
            {
                var fitScope = mapping.SourceToFit(scopeRect);
                tileDiff = ImageComposer.TileDiff(engine.TargetImage, engine.CurrentImage, columns, rows);
                worstTiles = ExtractWorstTiles(tileDiff, columns, rows, worstN, fitScope, mapping);

                if (outDir != null)
                {
                    foreach (var tile in worstTiles)
                    {
                        var roi = (Rectangle)tile["roi_rectangle"]!;
                        using var crop = CropForDisplay(c, engine, mapping, srcInfo, roi, zoomSource, "result", smooth, grid, gridStep);
                        if (crop == null) continue;
                        tile["crop"] = SaveTo(outDir, crop, $"{SafeName(scopeLabel)}_worst_t{tile["col"]}_{tile["row"]}");
                    }
                }

                // 内部用的矩形对象不进 JSON
                foreach (var tile in worstTiles) tile.Remove("roi_rectangle");
            }

            // ── 拼版：一次视觉调用看多处 ──
            if (outDir != null && c.Invocation.Options.ContainsKey("sheet"))
            {
                var path = BuildSheet(c, engine, mapping, srcInfo, zoomSource, smooth, grid, gridStep, outDir, scopeRect, worstTiles);
                if (path != null) images["sheet"] = path;
            }

            // ── 区域统计与提示 ──
            // 与 region report 共用同一份实现，避免两处算法漂移
            var regionStats = RegionCommands.BuildStats(c, mapping);
            var hints = BuildHints(c, regionStats, worstTiles, scopeRegion);

            return new Dictionary<string, object?>
            {
                ["images"] = images.Count > 0 ? images : null,
                ["navigation"] = new Dictionary<string, object?>
                {
                    ["scope"] = new Dictionary<string, object?>
                    {
                        ["label"] = scopeLabel,
                        ["rect"] = Rect(c, scopeRect),
                        ["coordinate_system"] = "源图像素",
                        ["zoom_percent"] = Math.Round(zoomSource * 100, 1),
                        ["tiles"] = c.Invocation.Opt("tiles") ?? "2x2（默认）",
                    },
                    ["worst_tiles"] = worstTiles,
                    ["worst_regions"] = regionStats
                        .Where(r => r["pixel_diff"] != null)
                        .OrderByDescending(r => Convert.ToDouble(r["pixel_diff"]))
                        .Take(3).Select(r => r["name"]).ToList(),
                    ["regions"] = regionStats,
                },
                ["progress"] = new Dictionary<string, object?>
                {
                    ["phase"] = c.Session.Fitting.Phase ?? "none",
                    ["shape_count"] = engine.ShapeCount,
                    ["target_shapes"] = c.Session.FitSettings.MaxShapes,
                    ["improve_percent"] = c.Session.Fitting.ImprovePercent,
                    ["rmse"] = c.Session.Fitting.Rmse,
                    ["fit_resolution"] = new[] { engine.ImageWidth, engine.ImageHeight },
                    ["source_resolution"] = new[] { srcInfo.Width, srcInfo.Height },
                    ["fit_scale"] = Math.Round(mapping.Scale, 4),
                },
                ["hints"] = hints,
                ["note"] = "pixel_diff / worst_tiles 只用来说明该先看哪儿，不是质量判据；"
                           + "是否可接受由视觉判断（方案 原则 E 与 §5.4 验收清单）",
            };
        }
        finally
        {
        }
    }

    // ────────────────────────── 范围与缩放 ──────────────────────────

    private static (Rectangle Rect, string Label, RegionInfo? Region) ResolveScope(
        CliContext c, string? forcedRegion)
    {
        var regionName = forcedRegion ?? c.Invocation.Opt("region");
        var roiRaw = c.Invocation.Opt("roi");

        if (regionName != null && roiRaw != null && forcedRegion == null)
            throw CliFailureException.Usage("--region 与 --roi 只能给一个");

        if (regionName != null)
        {
            var region = RegionCommands.Find(c, regionName)
                ?? throw CliFailureException.Usage($"没有这个区域: {regionName}", "用 region list 查看已登记的区域");
            // 看哪里就在界面上亮哪里：旁观者能跟着 agent 的注意力走
            RegionCommands.EmitRoi(c, region, "select");
            return (RegionCommands.SourceRectOf(region), region.Name, region);
        }

        if (roiRaw != null)
            return (RegionCommands.ParseRect(roiRaw), "roi", null);

        var img = c.Session.SourceImage!;
        return (new Rectangle(0, 0, img.Width, img.Height), "full", null);
    }

    private static double ResolveZoom(CliContext c, Rectangle scopeRect)
    {
        var raw = c.Invocation.Opt("zoom");
        if (raw == null || raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp(TargetCropWidth / (double)Math.Max(1, scopeRect.Width), 1.0, 12.0);

        var text = raw.TrimEnd('%');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || pct <= 0)
            throw CliFailureException.Usage($"--zoom 需要 auto 或正数百分比，收到: {raw}");

        return Math.Clamp(pct / 100.0, 0.05, 12.0);
    }

    private static int ParseGridStep(CliContext c)
    {
        var raw = c.Invocation.Opt("grid-step");
        if (raw == null) return 100;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v <= 0)
            throw CliFailureException.Usage($"--grid-step 需要正整数，收到: {raw}");
        return v;
    }

    private static int ParseIntOpt(CliContext c, string key, int fallback, int min, int max)
    {
        var raw = c.Invocation.Opt(key);
        if (raw == null) return fallback;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < min || v > max)
            throw CliFailureException.Usage($"--{key} 需要 {min}..{max} 的整数，收到: {raw}");
        return v;
    }

    private static void ParseTiles(string raw, out int columns, out int rows)
    {
        var parts = raw.ToLowerInvariant().Split('x', StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !int.TryParse(parts[0], out columns) || !int.TryParse(parts[1], out rows)
            || columns < 1 || rows < 1 || columns > 16 || rows > 16)
        {
            throw CliFailureException.Usage($"--tiles 需要 NxM（1..16），收到: {raw}");
        }
    }

    // ────────────────────────── 裁剪与合成 ──────────────────────────

    /// <summary>按源图矩形从指定底图裁剪，并把"源像素放大倍数"换算成该底图自己的缩放。</summary>
    private static Bitmap? CropForDisplay(CliContext c, FittingEngine engine, ImageComposer.FitMapping mapping,
        SourceImageInfo srcInfo, Rectangle srcRect, double zoomSource, string which, bool smooth, bool grid, int gridStep)
    {
        switch (which)
        {
            case "result":
                if (engine.CurrentImage == null) return null;
                return CropFromFit(engine.CurrentImage, mapping, srcRect, zoomSource, smooth, grid, gridStep);

            case "target":
                if (engine.TargetImage == null) return null;
                return CropFromFit(engine.TargetImage, mapping, srcRect, zoomSource, smooth, grid, gridStep);

            case "source":
            {
                // 用会话里的原图（全分辨率），与结果对比时按同一源图区域裁剪并归一到同样的输出宽度
                var path = c.Store.SourceFileOf(c.Session.Name);
                if (!File.Exists(path)) return null;
                using var full = new Bitmap(path);
                var rect = ImageComposer.ClampToImage(srcRect, full.Width, full.Height);
                var bmp = ImageComposer.Crop(full, rect, zoomSource, smooth);
                if (grid) ImageComposer.DrawGrid(bmp, gridStep, 1.0, 0.0);
                return bmp;
            }

            default:
                return null;
        }
    }

    /// <summary>从拟合分辨率的底图裁剪：源图矩形先换算到拟合坐标，缩放按 1/scale 放大以保持源像素语义。</summary>
    private static Bitmap CropFromFit(Bitmap fitBmp, ImageComposer.FitMapping mapping, Rectangle srcRect,
        double zoomSource, bool smooth, bool grid, int gridStep)
    {
        var fitRect = ImageComposer.ClampToImage(mapping.SourceToFit(srcRect), fitBmp.Width, fitBmp.Height);
        double zoomInBmp = mapping.Scale > 0 ? zoomSource / mapping.Scale : zoomSource;
        var bmp = ImageComposer.Crop(fitBmp, fitRect, zoomInBmp, smooth);

        if (grid)
        {
            // 网格刻度标成源图坐标：本图覆盖的源图区域左上角即 srcRect.X/Y
            double actual = bmp.Width / (double)Math.Max(1, srcRect.Width);
            ImageComposer.DrawGrid(bmp, gridStep, actual, -srcRect.X * actual);
        }

        return bmp;
    }

    /// <summary>按 --mode 合成主视图。</summary>
    private static Bitmap? Compose(CliContext c, FittingEngine engine, ImageComposer.FitMapping mapping,
        SourceImageInfo srcInfo, Rectangle scopeRect, double zoomSource, string mode, bool smooth, bool grid, int gridStep)
    {
        switch (mode)
        {
            case "result":
                return CropForDisplay(c, engine, mapping, srcInfo, scopeRect, zoomSource, "result", smooth, grid, gridStep);

            case "source":
                return CropForDisplay(c, engine, mapping, srcInfo, scopeRect, zoomSource, "source", smooth, grid, gridStep);

            case "overlay":
            case "diff":
            {
                if (engine.TargetImage == null || engine.CurrentImage == null) return null;
                using var derived = mode == "overlay"
                    ? Blend(engine.TargetImage, engine.CurrentImage, 0.5)
                    : ImageComposer.Difference(engine.TargetImage, engine.CurrentImage);
                return CropFromFit(derived, mapping, scopeRect, zoomSource, smooth, grid, gridStep);
            }

            case "split":
                return null;   // 由 BuildComparison 负责

            default:
                return null;
        }
    }

    /// <summary>源图 | [历史结果...] | 当前结果 的并排对照。</summary>
    private static string? BuildComparison(CliContext c, FittingEngine engine, ImageComposer.FitMapping mapping,
        SourceImageInfo srcInfo, Rectangle scopeRect, double zoomSource, bool smooth, bool grid, int gridStep,
        string outDir, string scopeLabel)
    {
        var parts = new List<(string, Bitmap)>();
        var owned = new List<Bitmap>();

        try
        {
            var src = CropForDisplay(c, engine, mapping, srcInfo, scopeRect, zoomSource, "source", smooth, grid, gridStep);
            if (src != null) { parts.Add(("源图", src)); owned.Add(src); }

            foreach (var (label, bmp) in LoadComparisonImages(c, engine, mapping, scopeRect, zoomSource, smooth, grid, gridStep))
            {
                parts.Add((label, bmp));
                owned.Add(bmp);
            }

            var cur = CropForDisplay(c, engine, mapping, srcInfo, scopeRect, zoomSource, "result", smooth, grid, gridStep);
            if (cur != null) { parts.Add(("当前", cur)); owned.Add(cur); }

            if (parts.Count < 2) return null;

            using var composed = ImageComposer.SideBySide(parts);
            return SaveTo(outDir, composed, $"{SafeName(scopeLabel)}_sbs");
        }
        finally
        {
            // 并排合成已完成，底图可以释放
            foreach (var b in owned) b.Dispose();
        }
    }

    /// <summary>读取 --compare 指定的历史结果图，缩放到与当前结果同尺寸后裁剪同一区域。</summary>
    private static IEnumerable<(string, Bitmap)> LoadComparisonImages(CliContext c, FittingEngine engine,
        ImageComposer.FitMapping mapping, Rectangle scopeRect, double zoomSource, bool smooth, bool grid, int gridStep)
    {
        var raw = c.Invocation.Opt("compare");
        if (raw == null) yield break;

        var items = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < items.Length; i++)
        {
            var path = Path.GetFullPath(items[i]);
            if (Directory.Exists(path)) path = Path.Combine(path, "result.png");
            if (!File.Exists(path))
            {
                c.Warn($"对照图不存在，已跳过: {path}");
                continue;
            }

            // 单一持有者：无论是否需要缩放对齐，最终都只由 source 指着底图
            Bitmap? source = null;
            try
            {
                try
                {
                    source = new Bitmap(path);
                }
                catch (Exception ex)
                {
                    c.Warn($"对照图无法解码，已跳过: {path}（{ex.Message}）");
                    continue;
                }

                // 历史结果可能是别的 max-dim 下跑出来的；尺寸不同就缩放对齐，并明确告知
                var fitW = engine.ImageWidth;
                var fitH = engine.ImageHeight;
                if (source.Width != fitW || source.Height != fitH)
                {
                    c.Warn($"对照图尺寸 {source.Width}×{source.Height} 与当前拟合分辨率 {fitW}×{fitH} 不同，"
                           + "已缩放对齐（细节可能有差异，仅供粗略比较）");

                    var resized = new Bitmap(fitW, fitH, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(resized))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(source, new Rectangle(0, 0, fitW, fitH));
                    }

                    source.Dispose();
                    source = resized;
                }

                var crop = CropFromFit(source, mapping, scopeRect, zoomSource, smooth, grid, gridStep);

                // crop 已是独立成图，底图可以立刻释放
                source.Dispose();
                source = null;

                yield return ($"历史{i + 1}", crop);
            }
            finally
            {
                source?.Dispose();
            }
        }
    }

    /// <summary>拼版：把最差几块与各区域拼成一张图。</summary>
    private static string? BuildSheet(CliContext c, FittingEngine engine, ImageComposer.FitMapping mapping,
        SourceImageInfo srcInfo, double zoomSource, bool smooth, bool grid, int gridStep,
        string outDir, Rectangle scopeRect, List<Dictionary<string, object?>> worstTiles)
    {
        var tiles = new List<(string, Bitmap)>();
        var owned = new List<Bitmap>();

        try
        {
            // --regions a,b 指定区域；不给就用最差块
            var regionsRaw = c.Invocation.Opt("regions");
            if (regionsRaw != null)
            {
                foreach (var name in regionsRaw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var region = RegionCommands.Find(c, name);
                    if (region == null) { c.Warn($"跳过未登记的区域: {name}"); continue; }
                    var bmp = CropForDisplay(c, engine, mapping, srcInfo, RegionCommands.SourceRectOf(region),
                        zoomSource, "result", smooth, grid, gridStep);
                    if (bmp == null) continue;
                    tiles.Add(($"{region.Name}({region.Kind})", bmp));
                    owned.Add(bmp);
                }
            }

            if (tiles.Count == 0)
            {
                foreach (var t in worstTiles.Take(6))
                {
                    var roi = t.TryGetValue("roi", out var r) ? r as Dictionary<string, object?> : null;
                    if (roi == null) continue;
                    var rect = new Rectangle(Convert.ToInt32(roi["x"]), Convert.ToInt32(roi["y"]),
                        Convert.ToInt32(roi["width"]), Convert.ToInt32(roi["height"]));
                    var bmp = CropForDisplay(c, engine, mapping, srcInfo, rect, zoomSource, "result", smooth, grid, gridStep);
                    if (bmp == null) continue;
                    tiles.Add(($"块 {t["col"]},{t["row"]} diff={t["pixel_diff"]}", bmp));
                    owned.Add(bmp);
                }
            }

            if (tiles.Count == 0) return null;

            using var sheet = ImageComposer.Sheet(tiles, columns: tiles.Count <= 2 ? tiles.Count : 2);
            return SaveTo(outDir, sheet, "sheet");
        }
        finally
        {
            foreach (var b in owned) b.Dispose();
        }
    }

    // ────────────────────────── 分块与区域统计 ──────────────────────────

    private static List<Dictionary<string, object?>> ExtractWorstTiles(double[] diff, int columns, int rows,
        int worstN, Rectangle fitScope, ImageComposer.FitMapping mapping)
    {
        var all = new List<(int Index, double Value)>();
        for (int i = 0; i < diff.Length; i++) all.Add((i, diff[i]));

        return all.OrderByDescending(t => t.Value).Take(worstN).Select(t =>
        {
            int col = t.Index % columns;
            int row = t.Index / columns;

            // 该块在拟合分辨率下的矩形
            var fitRect = new Rectangle(
                fitScope.X + fitScope.Width * col / columns,
                fitScope.Y + fitScope.Height * row / rows,
                Math.Max(1, fitScope.Width / columns),
                Math.Max(1, fitScope.Height / rows));

            var srcRect = mapping.FitToSource(fitRect);

            return new Dictionary<string, object?>
            {
                ["col"] = col,
                ["row"] = row,
                ["pixel_diff"] = Math.Round(t.Value, 4),
                ["roi"] = Rect(null, srcRect),
                ["roi_rectangle"] = srcRect,   // 内部用，输出前移除
            };
        }).ToList();
    }

    private static List<string> BuildHints(CliContext c, List<Dictionary<string, object?>> regionStats,
        List<Dictionary<string, object?>> worstTiles, RegionInfo? scopeRegion)
    {
        var hints = new List<string>();

        // 资源分布失衡提示：只看"图元花得多、像素差还高"和"图元花得多、却已经很好"两类
        var withDiff = regionStats.Where(r => r["pixel_diff"] != null
            && Convert.ToDouble(r["pixel_diff"]) > 0.0001).ToList();
        if (withDiff.Count >= 2)
        {
            var worst = withDiff.OrderByDescending(r => Convert.ToDouble(r["pixel_diff"])).First();
            var best = withDiff.OrderBy(r => Convert.ToDouble(r["pixel_diff"])).First();
            int worstShapes = Convert.ToInt32(worst["shapes"]);
            int bestShapes = Convert.ToInt32(best["shapes"]);

            if (bestShapes > worstShapes)
            {
                hints.Add($"「{best["name"]}」pixel_diff {best["pixel_diff"]} 却用了 {bestShapes} 个图元，"
                          + $"「{worst["name"]}」pixel_diff {worst["pixel_diff"]} 只用了 {worstShapes} 个 → "
                          + "可考虑把预算从前者搬到后者（region optimize / region fit，T0-4 落地）");
            }
        }

        if (worstTiles.Count > 0)
        {
            var roi = worstTiles[0]["roi"] as Dictionary<string, object?>;
            if (roi != null)
            {
                hints.Add($"最差块在源图 ({roi["x"]},{roi["y"]}) {roi["width"]}×{roi["height"]}，"
                          + $"pixel_diff {worstTiles[0]["pixel_diff"]}，可先看它的 crop");
            }
        }

        if (scopeRegion == null && c.Session.Regions.Count > 0)
            hints.Add("可用 --region <名> 只看某个已登记的区域");

        if (c.Session.Fitting.ShapeCount > 0 && !c.Invocation.Options.ContainsKey("grid"))
            hints.Add("判断坐标时加 --grid，网格刻度即源图像素坐标");

        // 重叠区域会把图元重复计入统计（自测时踩过），指出这个事实避免密度被误读
        hints.AddRange(RegionCommands.OverlapWarnings(c));

        return hints;
    }

    // ────────────────────────── 小工具 ──────────────────────────

    private static Dictionary<string, object?> Rect(CliContext? c, Rectangle rect) => new()
    {
        ["x"] = rect.X, ["y"] = rect.Y, ["width"] = rect.Width, ["height"] = rect.Height,
    };

    private static string SaveTo(string outDir, Bitmap bmp, string name)
    {
        var path = Path.Combine(Path.GetFullPath(outDir), SafeName(name) + ".png");
        try
        {
            bmp.Save(path, ImageFormat.Png);
        }
        catch (Exception ex)
        {
            throw new CliFailureException(ExitCode.Failed, $"写图片失败: {path}（{ex.Message}）");
        }
        return path;
    }

    private static string SafeName(string name)
    {
        var cleaned = new string(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "view" : cleaned;
    }

    /// <summary>把两张同尺寸图按比例混合（结果叠在源图上）。</summary>
    private static Bitmap Blend(Bitmap a, Bitmap b, double amountB)
    {
        int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.DrawImage(a, new Rectangle(0, 0, w, h));
        using var attrs = new ImageAttributes();
        var matrix = new ColorMatrix { Matrix33 = (float)Math.Clamp(amountB, 0, 1) };
        attrs.SetColorMatrix(matrix);
        g.DrawImage(b, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attrs);
        return dst;
    }

    /// <summary>两图逐像素绝对差，放大 3 倍便于肉眼看出差异位置。</summary>
    private static Bitmap Difference(Bitmap a, Bitmap b)
    {
        int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var diff = ImageComposer.TileDiff(a, b, 1, 1);   // 触发一次像素拷贝仅用于尺寸检查，下面自行计算

        using var ga = Graphics.FromImage(dst);
        ga.DrawImage(a, new Rectangle(0, 0, w, h));
        // 直接逐像素写
        var rect = new Rectangle(0, 0, w, h);
        var da = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dd = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int strideA = Math.Abs(da.Stride), strideB = Math.Abs(db.Stride), strideD = Math.Abs(dd.Stride);
            var bufA = new byte[strideA * h];
            var bufB = new byte[strideB * h];
            var bufD = new byte[strideD * h];
            System.Runtime.InteropServices.Marshal.Copy(da.Scan0, bufA, 0, bufA.Length);
            System.Runtime.InteropServices.Marshal.Copy(db.Scan0, bufB, 0, bufB.Length);

            for (int y = 0; y < h; y++)
            {
                int ra = y * strideA, rb = y * strideB, rd = y * strideD;
                for (int x = 0; x < w; x++)
                {
                    int pa = ra + x * 4, pb = rb + x * 4, pd = rd + x * 4;
                    byte d0 = (byte)Math.Min(255, Math.Abs(bufA[pa] - bufB[pb]) * 3);
                    byte d1 = (byte)Math.Min(255, Math.Abs(bufA[pa + 1] - bufB[pb + 1]) * 3);
                    byte d2 = (byte)Math.Min(255, Math.Abs(bufA[pa + 2] - bufB[pb + 2]) * 3);
                    bufD[pd] = d0; bufD[pd + 1] = d1; bufD[pd + 2] = d2; bufD[pd + 3] = 255;
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(bufD, 0, dd.Scan0, bufD.Length);
        }
        finally
        {
            a.UnlockBits(da); b.UnlockBits(db); dst.UnlockBits(dd);
        }

        return dst;
    }
}
