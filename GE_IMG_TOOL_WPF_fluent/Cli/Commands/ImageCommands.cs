using System.IO;
using System.Drawing;
using System.Drawing.Imaging;

namespace GE_IMG_Tool.Cli;

/// <summary>步骤 2（添加图片）的命令，对应 Step2View 的拖放区/选择文件与信息条。</summary>
internal static class ImageCommands
{
    /// <summary>
    /// <c>image add &lt;路径&gt;</c>：解码源图并规范化存进会话目录。
    /// <para>
    /// 刻意复刻 GUI 的链路（Step3ViewModel.cs:110-113 / 224-228 / 424-428）：
    /// GUI 是把 <c>SharedState.SourceImage</c> **存成 PNG 临时文件**再交给引擎，
    /// 而不是把用户原文件直接喂给 <c>Engine.LoadImage</c>。
    /// 重新编码这一步顺带把索引色/EXIF 旋转/位深差异归一化，行为才与界面一致。
    /// </para>
    /// </summary>
    public static object? Add(CliContext c)
    {
        var input = c.RequireArg(0, "图片路径");
        c.EnsureNoExtraArgs(1);

        var fullPath = Path.GetFullPath(input);
        if (!File.Exists(fullPath))
            throw CliFailureException.Usage($"找不到文件: {fullPath}");

        var storedPath = c.Store.SourceFileOf(c.Session.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(storedPath)!);

        SourceImageInfo info;
        try
        {
            using var bmp = new Bitmap(fullPath);

            bmp.Save(storedPath, ImageFormat.Png);

            // Report any transparency, including soft edges above the cutout threshold.
            var (hasTransparent, ratio) = AlphaProbe.Analyze(bmp, 255);

            info = new SourceImageInfo
            {
                OriginalFile = fullPath,
                StoredFile = SessionStore.SourceFileName,
                Width = bmp.Width,
                Height = bmp.Height,
                HasAlpha = hasTransparent,
                PixelFormat = bmp.PixelFormat.ToString(),
                FileSize = new FileInfo(storedPath).Length,
            };

            c.Session.SourceImage = info;

            // 换了图意味着之前的拟合结果不再对应当前源图，连同拟合进度一起清掉。
            // （界面在改分辨率时做同样的事，见 Step3ViewModel.ReloadSourceImage；
            //   这里提前到换图时做，避免"图换了但进度还挂着"的错配。）
            c.Session.Fitting = new FittingState();
            c.Store.ClearShapes(c.Session.Name);

            return Describe(c, info, ratio);
        }
        catch (CliFailureException) { throw; }
        catch (Exception ex)
        {
            throw new CliFailureException(ExitCode.Failed,
                $"无法解码或保存图片: {ex.Message}",
                "支持 PNG / JPG / BMP / GIF；若文件损坏请更换");
        }
    }

    /// <summary><c>image info</c>：源图信息，含按当前设置推算的拟合分辨率。</summary>
    public static object? Info(CliContext c)
    {
        c.EnsureNoExtraArgs();

        var info = c.Session.SourceImage
            ?? throw CliFailureException.Usage("当前会话没有源图", "先执行 image add <路径>");

        if (!File.Exists(c.Store.SourceFileOf(c.Session.Name)))
        {
            c.Warn("会话记录里有源图，但 source.png 已不存在；请重新 image add");
        }

        return Describe(c, info, null);
    }

    /// <summary>
    /// <c>image view --out &lt;路径&gt; [--grid] [--grid-step &lt;px&gt;]</c>：把源图导出成 PNG 便于查看。
    /// <para>
    /// <c>--grid</c> 叠加坐标网格，刻度标注的是<b>源图像素</b>——这是 agent 估区域坐标前的固定动作：
    /// 不看网格直接目测坐标，误差会大到让区域框白吃图元预算（方案 §7.5）。
    /// </para>
    /// </summary>
    public static object? View(CliContext c)
    {
        var outPath = c.Invocation.Opt("out")
            ?? throw CliFailureException.Usage("缺少 --out <路径>", $"用法见: help {c.Command}");
        c.EnsureNoExtraArgs();

        var sourcePath = c.Store.SourceFileOf(c.Session.Name);
        if (!File.Exists(sourcePath))
            throw new CliFailureException(ExitCode.Failed, "会话里没有源图文件", "先执行 image add <路径>");

        // --out 是目录（已存在，或没写扩展名）时写 source.png 进去；否则当作文件名。
        // 没扩展名按目录算，是为了让 --out outdir 这种最自然的写法得到预期结果。
        var target = Path.GetFullPath(outPath);
        if (Directory.Exists(target) || string.IsNullOrEmpty(Path.GetExtension(target)))
        {
            Directory.CreateDirectory(target);
            target = Path.Combine(target, "source.png");
        }

        bool grid = c.Invocation.Options.ContainsKey("grid");
        int gridStep = 100;
        if (c.Invocation.Opt("grid-step") is string stepRaw)
        {
            if (!int.TryParse(stepRaw, out gridStep) || gridStep <= 0)
                throw CliFailureException.Usage($"--grid-step 需要正整数，收到: {stepRaw}");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            if (!grid)
            {
                File.Copy(sourcePath, target, overwrite: true);
            }
            else
            {
                using var bmp = new Bitmap(sourcePath);
                ImageComposer.DrawGrid(bmp, gridStep, 1.0, 0.0);
                bmp.Save(target, ImageFormat.Png);
            }
        }
        catch (Exception ex)
        {
            throw new CliFailureException(ExitCode.Failed, $"写文件失败: {ex.Message}");
        }

        var result = new Dictionary<string, object?>
        {
            ["out"] = target,
            ["bytes"] = new FileInfo(target).Length,
        };

        if (grid)
        {
            result["grid_step"] = gridStep;
            result["coordinate_system"] = "源图像素（网格刻度即坐标）";
            result["how_to_use"] = "读出目标区域的 x,y,宽,高，再用 region add <名> x,y,w,h 登记";
        }
        else
        {
            result["note"] = "加 --grid 可叠加坐标网格，便于估算区域坐标";
        }

        return result;
    }

    /// <summary><c>image clear</c>：移除源图。</summary>
    public static object? Clear(CliContext c)
    {
        c.EnsureNoExtraArgs();

        var sourcePath = c.Store.SourceFileOf(c.Session.Name);
        if (File.Exists(sourcePath)) File.Delete(sourcePath);

        c.Session.SourceImage = null;
        c.Session.Fitting = new FittingState();
        c.Store.ClearShapes(c.Session.Name);

        return new Dictionary<string, object?>
        {
            ["has_image"] = false,
            ["note"] = "已回到“尚未添加图片”状态",
        };
    }

    /// <summary>组装源图信息。alphaRatio 为 null 表示本次未重新探测。</summary>
    private static Dictionary<string, object?> Describe(CliContext c, SourceImageInfo info, double? alphaRatio)
    {
        var fit = FittingEngine.ComputeFitSize(info.Width, info.Height, c.Session.FitSettings);
        int longEdge = Math.Max(info.Width, info.Height);

        // 模式建议直接来自文档 §9.1：有透明像素走透明底，否则走标准拟合
        string recommendedMode = info.HasAlpha ? "transparent" : "standard";

        var result = new Dictionary<string, object?>
        {
            ["original_file"] = info.OriginalFile,
            ["stored_file"] = c.Store.SourceFileOf(c.Session.Name),
            ["width"] = info.Width,
            ["height"] = info.Height,
            ["long_edge"] = longEdge,
            ["has_alpha"] = info.HasAlpha,
            ["pixel_format"] = info.PixelFormat,
            ["file_size"] = info.FileSize,
            ["fit_resolution"] = new[] { fit.ScaledWidth, fit.ScaledHeight },
            ["fit_resolution_with_padding"] = new[] { fit.Width, fit.Height },
            ["edge_padding"] = fit.EdgePadding,
            ["recommended_mode"] = recommendedMode,
            ["alpha_threshold"] = c.Session.FitSettings.AlphaThreshold,
            ["alpha_probe_below"] = 255,
        };

        if (alphaRatio.HasValue)
            result["alpha_ratio"] = Math.Round(alphaRatio.Value, 4);

        if (!info.HasAlpha)
        {
            result["mode_note"] = "未探测到透明像素 → 建议 fit mode standard（透明底模式适合已抠好的透明 PNG）";
        }

        // 高分辨率闸门按**拟合分辨率**长边判（与界面的弹窗同源，见 FittingEngine.GateLongEdge）：
        // 默认 max-dim=500 时它几乎不会触发，所以这里也要用同一个数，别拿原图长边吓唬人
        int gateEdge = Math.Max(fit.ScaledWidth, fit.ScaledHeight);
        if (gateEdge > FittingEngine.HighResLongEdgeThreshold)
            result["high_res_warning"] =
                $"当前参数下拟合分辨率长边 {gateEdge} > {FittingEngine.HighResLongEdgeThreshold}，"
                + $"fit start 会要求 --ack-high-res；不想确认就把上限降下来（advanced set max-dim "
                + $"{FittingEngine.HighResLongEdgeThreshold}）";

        return result;
    }
}
