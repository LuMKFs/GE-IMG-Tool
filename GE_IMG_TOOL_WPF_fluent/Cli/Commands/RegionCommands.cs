using System.Drawing;
using System.Globalization;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>region *</c>：命名区域的登记与管理。
/// </summary>
/// <remarks>
/// 区域坐标一律是<b>源图像素</b>——agent 从 <c>image view --grid</c> 的网格图上读到什么坐标，
/// 就用什么坐标登记。理由见 <see cref="RegionInfo"/>。
/// 支持追加、精简、定额精修和分区报告。
/// </remarks>
internal static class RegionCommands
{
    public static RegionInfo? Find(CliContext c, string name)
        => c.Session.Regions.FirstOrDefault(
            r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    public static Rectangle SourceRectOf(RegionInfo r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>把区域矩形换算到引擎的拟合分辨率坐标（供 ROI 与图元统计使用）。</summary>
    public static Rectangle FitRectOf(CliContext c, RegionInfo r, ImageComposer.FitMapping mapping)
        => mapping.SourceToFit(SourceRectOf(r));

    /// <summary>
    /// 把一次框选/区域操作写进活动流，供界面在右侧预览上直接画出这个矩形。
    /// </summary>
    /// <remarks>
    /// 这是"AI 操作步骤可视化"的一半（另一半是拟合进度，见 <see cref="FittingSession"/> 的
    /// <c>result.png</c> 与 <see cref="FitCommands"/> 的进度回报）。
    /// 画不画得出来不影响命令结果，所以这里的写入永不抛异常。
    /// </remarks>
    public static void EmitRoi(CliContext c, RegionInfo r, string state)
    {
        var img = c.Session.SourceImage;
        AiActivity.RecordRoi(c.Command, r.Name, state,
            r.X, r.Y, r.Width, r.Height,
            img?.Width ?? 0, img?.Height ?? 0, r.Kind);
    }

    /// <summary>登记区域：<c>region add &lt;名&gt; &lt;x,y,w,h&gt; [--kind k] [--note 说明]</c></summary>
    public static object? Add(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        var rawRect = c.RequireArg(1, "x,y,w,h");
        c.EnsureNoExtraArgs(2);

        if (Find(c, name) != null)
            throw CliFailureException.Usage($"区域名已存在: {name}", "改名用 region set，或先 region remove");

        var rect = ParseRect(rawRect);
        var kind = RegionKinds.Normalize(c.Invocation.Opt("kind"));
        if (!RegionKinds.IsValid(c.Invocation.Opt("kind")) && c.Invocation.Opt("kind") != null)
            throw CliFailureException.Usage(
                $"未知的区域类型: {c.Invocation.Opt("kind")}",
                RegionKinds.Hint);

        var region = new RegionInfo
        {
            Name = name,
            Kind = kind,
            X = rect.X,
            Y = rect.Y,
            Width = rect.Width,
            Height = rect.Height,
            Note = c.Invocation.Opt("note"),
            CreatedAt = DateTimeOffset.Now.ToString("O"),
        };

        WarnIfOutsideImage(c, region);
        c.Session.Regions.Add(region);
        EmitRoi(c, region, "select");

        return Describe(c, region);
    }

    /// <summary>改几何或改属性：<c>region set &lt;名&gt; [x,y,w,h] [--kind k] [--note n]</c></summary>
    public static object? Set(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

        bool changed = false;

        if (c.Args.Count > 1 && !c.Args[1].StartsWith("-", StringComparison.Ordinal))
        {
            var rect = ParseRect(c.Args[1]);
            region.X = rect.X;
            region.Y = rect.Y;
            region.Width = rect.Width;
            region.Height = rect.Height;
            changed = true;
            c.EnsureNoExtraArgs(2);
        }
        else
        {
            c.EnsureNoExtraArgs(1);
        }

        var kind = c.Invocation.Opt("kind");
        if (kind != null)
        {
            if (!RegionKinds.IsValid(kind))
                throw CliFailureException.Usage($"未知的区域类型: {kind}",
                    RegionKinds.Hint);
            region.Kind = RegionKinds.Normalize(kind);
            changed = true;
        }

        var note = c.Invocation.Opt("note");
        if (note != null)
        {
            region.Note = note;
            changed = true;
        }

        if (!changed)
            throw CliFailureException.Usage("没有给出任何要改的内容",
                "用法: region set <名> [x,y,w,h] [--kind k] [--note n]");

        WarnIfOutsideImage(c, region);

        // 几何一变，之前的视觉结论就不再对应这块区域
        if (region.ReviewVerdict != null) region.ReviewStale = true;

        EmitRoi(c, region, "select");

        return Describe(c, region);
    }

    public static object? List(CliContext c)
    {
        c.EnsureNoExtraArgs();

        return new Dictionary<string, object?>
        {
            ["count"] = c.Session.Regions.Count,
            ["coordinate_system"] = "源图像素（与 image view --grid 的刻度一致）",
            ["regions"] = c.Session.Regions.Select(r => (object?)new Dictionary<string, object?>
            {
                ["name"] = r.Name,
                ["kind"] = r.Kind,
                ["x"] = r.X,
                ["y"] = r.Y,
                ["width"] = r.Width,
                ["height"] = r.Height,
                ["note"] = r.Note,
                ["review"] = r.ReviewVerdict,
                ["review_stale"] = r.ReviewStale,
            }).ToList(),
        };
    }

    public static object? Show(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);
        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");
        return Describe(c, region);
    }

    public static object? Remove(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);
        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

        c.Session.Regions.Remove(region);
        EmitRoi(c, region, "clear");
        return new Dictionary<string, object?> { ["removed"] = region.Name, ["count"] = c.Session.Regions.Count };
    }

    public static object? Clear(CliContext c)
    {
        c.EnsureNoExtraArgs();
        int n = c.Session.Regions.Count;
        var removed = c.Session.Regions.ToList();
        c.Session.Regions.Clear();
        foreach (var r in removed) EmitRoi(c, r, "clear");
        return new Dictionary<string, object?> { ["removed"] = n, ["count"] = 0 };
    }

    // ────────────────────── 区域级操作（T0-4）──────────────────────

    /// <summary>
    /// <c>region report [&lt;名&gt;]</c>：分区域的像素差、图元数、密度。
    /// agent 据此判断"预算该从哪搬到哪"——注意这是**资源分布**信息，不是质量结论。
    /// </summary>
    public static object? Report(CliContext c)
    {
        string? only = null;
        if (c.Args.Count > 0)
        {
            only = c.Args[0];
            c.EnsureNoExtraArgs(1);
            if (Find(c, only) == null)
                throw CliFailureException.Usage($"没有这个区域: {only}", "用 region list 查看已登记的区域");
        }

        new FittingSession(c).Prepare(warnOnResume: false);
        var mapping = MappingOf(c);
        var stats = BuildStats(c, mapping);

        if (only != null)
            stats = stats.Where(s => string.Equals(s["name"] as string, only, StringComparison.OrdinalIgnoreCase)).ToList();

        return new Dictionary<string, object?>
        {
            ["count"] = stats.Count,
            ["regions"] = stats,
            ["overlap_warnings"] = OverlapWarnings(c),
            ["coordinate_system"] = "源图像素",
            ["note"] = "pixel_diff 与 density 用于发现资源分布失衡（图元花在哪、哪里还差），"
                       + "不是质量判据；是否可接受由视觉判断（方案 原则 E 与 §5.4）",
        };
    }

    /// <summary>
    /// 区域操作前的闸门：全局结构没立住时挡住。
    /// <para>
    /// 依据是 T0-4 的受控对照（方案 §9.8）：同一张图全局跑满 rmse 40.3，
    /// 而停在 80% 就跳去做区域精度拟合得 60.1。机制是初步阶段用大图元铺结构、
    /// 精度阶段的小图元只能补细节——**小图元补不了结构**。
    /// 所以"全局跑到目标"之前做区域操作通常是把结果做坏，需要显式 --force。
    /// </para>
    /// </summary>
    private static void RequireGlobalFitDone(CliContext c, string op)
    {
        var phase = c.Session.Fitting.Phase;
        if (phase == "done") return;
        if (c.Invocation.Options.ContainsKey("force"))
        {
            c.Warn($"全局拟合尚未跑满（phase={phase ?? "none"}），已按 --force 继续 {op}；"
                   + "若结果变差，请回退并先跑 fit start --until full");
            return;
        }

        var reason = phase switch
        {
            null => "还没有做过全局拟合",
            "initial" => "上次只跑到预留比例（--until initial），全局结构还没立住",
            "timed_out" => "上次全局拟合超时中止，结构可能没铺完",
            _ => $"上次拟合的 phase={phase}",
        };

        throw CliFailureException.NotAvailable(
            $"{reason}，此时做 {op} 通常会把整体做坏",
            "先 fit start --until full 把全局跑满（或 fit resume 续跑），再回来做区域操作；"
            + "确有把握要跳过，可加 --force。原因见方案 §9.8");
    }

    /// <summary>
    /// <c>region fit &lt;名&gt; [--shapes &lt;n&gt;]</c>：把图元投进该区域做精度拟合。
    /// </summary>
    public static object? Fit(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);

        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

        RequireGlobalFitDone(c, $"region fit {region.Name}");

        var fitting = new FittingSession(c);
        fitting.Prepare(warnOnResume: false);

        int before = c.Session.Fitting.ShapeCount;

        // --shapes 顺带抬高目标：这正是"把预算搬进这块区域"的写法
        if (c.Invocation.Opt("shapes") is string shapesRaw)
        {
            if (!int.TryParse(shapesRaw, out var target) || target <= 0)
                throw CliFailureException.Usage($"--shapes 需要正整数，收到: {shapesRaw}");
            if (target < before)
                throw CliFailureException.NotAvailable(
                    $"目标形状数（{target}）不能小于当前形状数（{before}）",
                    "软件只增不减；要减少图元请用 region optimize");

            c.Session.FitSettings.MaxShapes = target;
            c.Session.Fitting.TargetShapes = target;

            if (target > FittingEngine.ShapeCountCaution)
            {
                c.Warn($"目标 {target} 个图元超过 {FittingEngine.ShapeCountCaution} —— 每个图元在 UGC 沙箱里都是一个客户端控件，"
                     + "数量过大会让编辑器卡死甚至沙箱崩溃。导出时务必用分区加载（export.dataset --zone-size / --budget）。");
            }
        }

        int timeout = ParseTimeout(c);
        var mapping = MappingOf(c);
        var fitRect = FitRectOf(c, region, mapping);

        // 区域拟合也可能跑很久：和 fit start 一样，开跑前确保屏幕前有个窗口（见 VisibleWindow）
        var (windowKind, windowMessage) = VisibleWindow.Ensure(c.Invocation.NoGui);
        if (windowKind == VisibleWindow.Kind.Failed) c.Warn(windowMessage);

        // 开跑就先亮框：让旁观的人马上知道 AI 正在动哪一块（而不是等结果出来才知道）
        EmitRoi(c, region, "active");
        var outcome = fitting.RunRegionPrecision(fitRect, timeout, p => EmitProgress(c, p));
        fitting.Persist(outcome);
        ReviewCommands.InvalidateAll(c, $"region fit {region.Name}");

        return new Dictionary<string, object?>
        {
            ["region"] = region.Name,
            ["roi_source"] = RectDict(SourceRectOf(region)),
            ["roi_fit_resolution"] = RectDict(fitRect),
            ["shapes_before"] = before,
            ["shape_count"] = outcome.ShapeCount,
            ["target_shapes"] = outcome.TargetShapes,
            ["added"] = outcome.ShapeCount - before,
            ["improve_percent"] = Math.Round(outcome.ImprovePercent, 2),
            ["rmse"] = Math.Round(outcome.Rmse, 4),
            ["elapsed_ms"] = outcome.ElapsedMs,
            ["timed_out"] = outcome.TimedOut,
            ["window"] = new Dictionary<string, object?>
            {
                ["state"] = windowKind switch
                {
                    VisibleWindow.Kind.Disabled => "disabled",
                    VisibleWindow.Kind.AlreadyRunning => "already_running",
                    VisibleWindow.Kind.Opened => "opened",
                    _ => "failed",
                },
                ["note"] = windowMessage,
            },
            ["next"] = $"看图确认：inspect --region {region.Name}（必要时 inspect --compare 历史结果）",
        };
    }

    /// <summary>
    /// <c>region optimize &lt;名&gt; [--ratio 0.3]</c>：回收该区域内冗余图元（只删不补）。
    /// </summary>
    public static object? Optimize(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);

        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

        RequireGlobalFitDone(c, $"region optimize {region.Name}");

        var fitting = new FittingSession(c);
        fitting.Prepare(warnOnResume: false);

        if (c.Session.Fitting.ShapeCount <= 0)
            throw CliFailureException.NotAvailable("当前没有图元，无从优化", "先 fit start 拟合出图元");

        c.Warn("优先精简可见贡献较低的图元。请用 inspect --compare 检查该区域和整图的变化。");

        double ratio = 0.3;
        if (c.Invocation.Opt("ratio") is string ratioRaw)
        {
            if (!double.TryParse(ratioRaw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out ratio)
                || !double.IsFinite(ratio) || ratio <= 0 || ratio > 1)
                throw CliFailureException.Usage($"--ratio 需要 0 到 1 之间的小数，收到: {ratioRaw}");
        }

        int timeout = ParseTimeout(c);
        var mapping = MappingOf(c);
        var fitRect = FitRectOf(c, region, mapping);

        // 记下该区域改动前自身的样子：只报全局 improve_percent 会让 agent 看不见"这块付出了什么代价"
        double? diffBefore = RegionDiffOf(c, region.Name, mapping);

        EmitRoi(c, region, "active");
        var (outcome, removed) = fitting.OptimizeRegion(fitRect, ratio, timeout);
        fitting.Persist(outcome);
        ReviewCommands.InvalidateAll(c, $"region optimize {region.Name}");

        double? diffAfter = RegionDiffOf(c, region.Name, mapping);

        var result = new Dictionary<string, object?>
        {
            ["region"] = region.Name,
            ["roi_source"] = RectDict(SourceRectOf(region)),
            ["ratio"] = ratio,
            ["removed"] = removed,
            ["shape_count"] = outcome.ShapeCount,
            ["improve_percent"] = Math.Round(outcome.ImprovePercent, 2),
            ["rmse"] = Math.Round(outcome.Rmse, 4),
            ["region_pixel_diff_before"] = diffBefore,
            ["region_pixel_diff_after"] = diffAfter,
            ["note"] = "只移除选区内的低贡献图元，可用 region fit 将预算分配到重点位置。"
                       + "region_pixel_diff_* 是本区域自身的代价，看图确认这个代价可接受",
        };

        if (diffBefore.HasValue && diffAfter.HasValue && diffAfter > diffBefore)
            c.Warn($"该区域自身变差了（pixel_diff {diffBefore} → {diffAfter}）；"
                   + "若视觉上不可接受，用 region fit 补回去一些图元");

        if (removed == 0)
            c.Warn("该区域内没有可回收的图元（可能区域没框到东西，或区域内本来就没几个图元）");

        return result;
    }

    /// <summary><c>region inspect &lt;名&gt;</c>：等价于 <c>inspect --region &lt;名&gt;</c>。</summary>
    public static object? Inspect(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        if (Find(c, name) == null)
            throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

        // 区域名已被本命令消费掉，否则透传给 inspect 时会被判成"多余的参数"
        c.Args.RemoveAt(0);

        // 其余参数（--out/--mode/--zoom/--grid...）原样透传，只把区域固定下来
        return InspectCommand.Run(c, forcedRegion: name);
    }

    // ────────────────────── 共用统计 ──────────────────────

    public static ImageComposer.FitMapping MappingOf(CliContext c)
    {
        var img = c.Session.SourceImage;
        return img == null
            ? new ImageComposer.FitMapping(1.0, 0, 0, 0)
            : ImageComposer.MappingOf(c.Engine, img.Width, img.Height);
    }

    /// <summary>分区域的图元数 / 密度 / 像素差。inspect 与 region report 共用，避免两处算法漂移。</summary>
    public static List<Dictionary<string, object?>> BuildStats(CliContext c, ImageComposer.FitMapping mapping)
    {
        var list = new List<Dictionary<string, object?>>();
        if (c.Session.Regions.Count == 0) return list;

        var engine = c.Engine;
        bool canDiff = engine.TargetImage != null && engine.CurrentImage != null && engine.ShapeCount > 0;
        var shapes = engine.AppliedShapes;

        foreach (var r in c.Session.Regions)
        {
            var fitRect = ImageComposer.ClampToImage(mapping.SourceToFit(SourceRectOf(r)),
                Math.Max(1, engine.ImageWidth), Math.Max(1, engine.ImageHeight));

            int shapeCount = shapes.Count(s =>
                s.X >= fitRect.X && s.X <= fitRect.Right && s.Y >= fitRect.Y && s.Y <= fitRect.Bottom);

            double? diff = canDiff
                ? ImageComposer.RegionDiff(engine.TargetImage!, engine.CurrentImage!, fitRect)
                : null;

            double areaK = r.Width * (double)r.Height / 1000.0;

            list.Add(new Dictionary<string, object?>
            {
                ["name"] = r.Name,
                ["kind"] = r.Kind,
                ["roi"] = RectDict(SourceRectOf(r)),
                ["shapes"] = shapeCount,
                ["density_per_kpx"] = areaK > 0 ? Math.Round(shapeCount / areaK, 3) : null,
                ["pixel_diff"] = diff.HasValue ? Math.Round(diff.Value, 4) : null,
                ["review"] = r.ReviewVerdict,
                ["review_stale"] = r.ReviewStale,
            });
        }

        return list;
    }

    public static Dictionary<string, object?> RectDict(Rectangle rect) => new()
    {
        ["x"] = rect.X, ["y"] = rect.Y, ["width"] = rect.Width, ["height"] = rect.Height,
    };

    /// <summary>某区域自身的像素差（引擎已装载的前提下）。算不出来返回 null。</summary>
    private static double? RegionDiffOf(CliContext c, string regionName, ImageComposer.FitMapping mapping)
    {
        var engine = c.Engine;
        if (engine.TargetImage == null || engine.CurrentImage == null || engine.ShapeCount <= 0) return null;

        var region = Find(c, regionName);
        if (region == null) return null;

        var fitRect = ImageComposer.ClampToImage(mapping.SourceToFit(SourceRectOf(region)),
            Math.Max(1, engine.ImageWidth), Math.Max(1, engine.ImageHeight));

        return Math.Round(ImageComposer.RegionDiff(engine.TargetImage, engine.CurrentImage, fitRect), 4);
    }

    /// <summary>
    /// 区域互相包含/相交时的提醒。
    /// <para>
    /// 看到这条是因为我自己踩了：把「描边」框成一个大矩形、里面又框了「主体」，
    /// 于是两者的图元数**重复计算**（主体 + 描边的和远大于总数），
    /// 拿密度横向比较就会得出错误结论。工具不该替 agent 判断语义，但可以指出这个事实。
    /// </para>
    /// </summary>
    public static List<string> OverlapWarnings(CliContext c)
    {
        var warnings = new List<string>();
        var regions = c.Session.Regions;

        for (int i = 0; i < regions.Count; i++)
        {
            for (int j = i + 1; j < regions.Count; j++)
            {
                var a = SourceRectOf(regions[i]);
                var b = SourceRectOf(regions[j]);
                if (!a.IntersectsWith(b)) continue;

                int interArea = Rectangle.Intersect(a, b).Width * Rectangle.Intersect(a, b).Height;
                int minArea = Math.Min(a.Width * a.Height, b.Width * b.Height);
                bool contained = interArea >= minArea;   // 一个基本落在另一个里面

                warnings.Add($"「{regions[i].Name}」与「{regions[j].Name}」"
                    + (contained ? "互相包含" : "有重叠")
                    + "，两者的 shapes 会把重叠处的图元重复计入；横向比较密度时要留意");
            }
        }

        return warnings;
    }

    /// <summary>Move low-impact slots from the rest of the stack to a named region.</summary>
    public static object Refocus(CliContext c)
    {
        string name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);
        var region = Find(c, name)
            ?? throw CliFailureException.Usage($"未登记区域 {name}", "用 region list 查看区域");
        RequireGlobalFitDone(c, $"region refocus {region.Name}");
        if (c.Session.FitSettings.Extra.GetValueOrDefault("strategy") == "classic")
            throw CliFailureException.NotAvailable("定额精修需要细节搜索。");
        if (c.Invocation.Opt("shapes") != null)
            throw CliFailureException.Usage("定额精修保持总数。要追加图元请使用 region fit。");
        if (!double.TryParse(c.Invocation.Opt("ratio") ?? "0.05", NumberStyles.Float,
            CultureInfo.InvariantCulture, out var ratio) || !double.IsFinite(ratio) || ratio <= 0 || ratio > .25)
            throw CliFailureException.Usage("--ratio 应大于 0 且不超过 0.25。建议先试 0.05。");
        bool previewOnly = c.Invocation.Options.ContainsKey("dry-run");
        string? path = c.Invocation.Opt("out");
        if (path != null)
        {
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                throw CliFailureException.Usage("--out 需要一个用于保存拟合预览的 PNG 文件路径。");
            path = System.IO.Path.GetFullPath(path);
            if (System.IO.File.Exists(path))
                throw CliFailureException.Usage("预览文件已存在，请指定新文件名。");
        }
        var fitting = new FittingSession(c);
        fitting.Prepare(warnOnResume: false);
        var engine = c.Engine;
        var target = engine.TargetImage ?? throw CliFailureException.NotAvailable("缺少拟合图像。");
        var box = FitRectOf(c, region, MappingOf(c));
        int timeout = ParseTimeout(c);
        using var cancel = new CancellationTokenSource();
        if (timeout != 0) cancel.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeout, 4294967)));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        RegionProposal? proposal;
        try { proposal = engine.ProposeRegionAsync(box, ratio, cancel.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            throw new CliFailureException(ExitCode.Failed, "定额精修超时，保留原有图元。");
        }
        timer.Stop();
        if (proposal == null)
            throw CliFailureException.NotAvailable("没有足够的可调配图元或选区没有可拟合的内容。",
                "请检查透明边界、选择更大区域或调低 --ratio。");

        using var before = FittingEngine.RenderExportPreview(target.Size, engine.AppliedShapes);
        using var after = FittingEngine.RenderExportPreview(target.Size, proposal.CopyShapes());
        double localBefore = Lpgs.PerceptualQuality.Compare(target, before, box).Score;
        double localAfter = Lpgs.PerceptualQuality.Compare(target, after, box).Score;
        double fullBefore = Lpgs.PerceptualQuality.Compare(target, before).Score;
        double fullAfter = Lpgs.PerceptualQuality.Compare(target, after).Score;
        if (path != null)
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var stream = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write);
            after.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        }
        if (!previewOnly)
        {
            if (!engine.TryApplyRegionProposal(proposal))
                throw CliFailureException.NotAvailable("已有图元发生变化，请重新检查。");
            fitting.Persist(new FitOutcome
            {
                ShapeCount = engine.ShapeCount, TargetShapes = engine.Settings.MaxShapes,
                ImprovePercent = engine.Improvement, Rmse = engine.Rmse, ElapsedMs = timer.ElapsedMilliseconds,
                Phase = c.Session.Fitting.Phase ?? "done", InitialFitCompleted = c.Session.Fitting.InitialFitCompleted
            });
            ReviewCommands.InvalidateAll(c, $"region refocus {name}");
        }
        if (localAfter <= localBefore) c.Warn("选区感知分未提升，请观察实际预览。");
        if (fullAfter < fullBefore) c.Warn("整图感知分有所下降，请同时检查选区以外的细节。");
        return new
        {
            region = name, applied = !previewOnly, ratio, transferred = proposal.Reassigned,
            shape_count = proposal.Count, roi_source = RectDict(SourceRectOf(region)), roi_fit_resolution = RectDict(box),
            full_score_before = fullBefore, full_score_after = fullAfter,
            region_score_before = localBefore, region_score_after = localAfter,
            elapsed_ms = timer.ElapsedMilliseconds, preview = path,
        };
    }

    private static int ParseTimeout(CliContext c)
    {
        var raw = c.Invocation.Opt("timeout");
        if (raw == null) return 0;
        if (!int.TryParse(raw, out var v) || v <= 0)
            throw CliFailureException.Usage($"--timeout 需要正整数秒，收到: {raw}");
        return v;
    }

    private static void EmitProgress(CliContext c, FitProgress p)
    {
        // 与 fit * 一致：进度同时写进活动流，界面右侧/左侧才能看到它在推进
        AiActivity.RecordProgress(c.Command, p.Phase, p.Shapes, p.TargetShapes,
            p.ImprovePercent, p.ElapsedMs);

        if (c.Invocation.Quiet) return;

        if (c.Invocation.Json)
        {
            CliOutput.Progress(new Dictionary<string, object?>
            {
                ["ev"] = "progress",
                ["phase"] = p.Phase,
                ["shapes"] = p.Shapes,
                ["target_shapes"] = p.TargetShapes,
                ["improve_percent"] = Math.Round(p.ImprovePercent, 2),
                ["rmse"] = Math.Round(p.Rmse, 4),
                ["pct"] = p.Percent,
                ["elapsed_ms"] = p.ElapsedMs,
            });
        }
        else
        {
            ConsoleBridge.Out($"  [{p.Phase}] {p.Shapes}/{p.TargetShapes} 图元   改善 {p.ImprovePercent:F1}%");
        }
    }

    /// <summary>解析 <c>x,y,w,h</c>。</summary>
    public static Rectangle ParseRect(string raw)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
            throw CliFailureException.Usage($"矩形需要 4 个数字 x,y,w,h，收到: {raw}");

        var values = new int[4];
        for (int i = 0; i < 4; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                throw CliFailureException.Usage($"矩形第 {i + 1} 个值不是整数: {parts[i]}");
        }

        if (values[2] <= 0 || values[3] <= 0)
            throw CliFailureException.Usage($"宽高必须为正数，收到: {values[2]}×{values[3]}");

        return new Rectangle(values[0], values[1], values[2], values[3]);
    }

    private static void WarnIfOutsideImage(CliContext c, RegionInfo r)
    {
        var img = c.Session.SourceImage;
        if (img == null) return;

        if (r.X < 0 || r.Y < 0 || r.Right > img.Width || r.Bottom > img.Height)
        {
            c.Warn($"区域「{r.Name}」超出源图范围（源图 {img.Width}×{img.Height}，"
                   + $"区域 {r.X},{r.Y} {r.Width}×{r.Height}）；超出部分会被裁掉");
        }
    }

    private static Dictionary<string, object?> Describe(CliContext c, RegionInfo r)
    {
        var img = c.Session.SourceImage;
        double areaK = r.Width * (double)r.Height / 1000.0;

        return new Dictionary<string, object?>
        {
            ["name"] = r.Name,
            ["kind"] = r.Kind,
            ["rect"] = new Dictionary<string, object?>
            {
                ["x"] = r.X, ["y"] = r.Y, ["width"] = r.Width, ["height"] = r.Height,
            },
            ["coordinate_system"] = "源图像素",
            ["source_size"] = img == null ? null : $"{img.Width}×{img.Height}",
            ["area_ktimes"] = Math.Round(areaK, 1),
            ["note"] = r.Note,
            ["review"] = r.ReviewVerdict,
        };
    }
}
