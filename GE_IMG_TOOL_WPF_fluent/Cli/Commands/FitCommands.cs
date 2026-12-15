using System.Drawing;
using System.Globalization;
using System.IO;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 步骤 3 的参数与拟合命令。
/// </summary>
/// <remarks>
/// <c>fit resume</c> 与 <c>fit start --until full</c> 在这里是同一件事：
/// 命令台每次都是新进程，所谓"继续"只能是"读回会话里的图元，接着练到目标"。
/// 这正是界面两阶段流程在命令行里的自然表达。
/// </remarks>
internal static class FitCommands
{
    /// <summary><c>fit mode standard|transparent</c>：对齐界面上的两个拟合方式单选。</summary>
    public static object? Mode(CliContext c)
    {
        var text = c.RequireArg(0, "拟合方式");
        c.EnsureNoExtraArgs(1);

        bool transparent = text.Trim().ToLowerInvariant() switch
        {
            "transparent" or "trans" => true,
            "standard" or "std" or "normal" => false,
            _ => throw CliFailureException.Usage(
                $"无法识别的拟合方式: {text}", "可选: standard（标准拟合）| transparent（透明底，界面推荐）"),
        };

        var s = c.Session.FitSettings;
        s.PreserveTransparency = transparent;

        // 与界面的配对关系一致（Step3ViewModel.CycleBgColor: IsTransparentMode = BgColorIndex == 2）。
        // 想单独调底色用 advanced set bg-color。
        s.BgColorIndex = transparent ? 2 : 0;

        var data = new Dictionary<string, object?>
        {
            ["mode"] = transparent ? "transparent" : "standard",
            ["preserve_transparency"] = s.PreserveTransparency,
            ["bg_color"] = transparent ? "transparent" : "black",
            ["note"] = transparent
                ? "透明底模式适合已抠好的透明 PNG"
                : "标准拟合适合不透明图；大色块会被圆形色块填充，可能超出原图边界",
        };

        // 透明底 + 深色内容 + 未开交替底色 = 拟合"看不见"内容，会静默地一个图元都拟不出来。
        // 机制：透明底模式下画布缓冲的底色是黑，而误差只比 RGB、且只数可见像素，
        // 深色内容与黑底几乎无差 → 初始误差≈0 → 任何候选都"无增益"。
        // 这是"黑字消失"那类问题的另一个实例，alternate-bg 正是它的解药。
        if (transparent && !s.UseAlternateBg && DarkContentRatio(c) >= 0.25)
        {
            data["warning"] = "这张图的可见内容里深色占多数，而透明底模式下画布底是黑的、"
                + "误差只比 RGB——深色内容与黑底几乎无差，拟合会**看不见**它们"
                + "（表现为改善 0%、一个图元都拟不出来）。请先 advanced set alternate-bg on";
            data["warning_kind"] = "dark_content_invisible_on_transparent_bg";
        }

        return data;
    }

    /// <summary><c>fit shapes &lt;n&gt;</c>：目标图元数。软件只增不减。</summary>
    public static object? Shapes(CliContext c)
    {
        var raw = c.RequireArg(0, "目标形状数");
        c.EnsureNoExtraArgs(1);

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0)
            throw CliFailureException.Usage($"目标形状数需要正整数，收到: {raw}");

        int current = c.Session.Fitting.ShapeCount;
        if (n < current)
            throw CliFailureException.NotAvailable(
                $"目标形状数（{n}）不能小于当前形状数（{current}）",
                "软件只增不减；要减少图元请用 optimize（T0-5）");

        c.Session.FitSettings.MaxShapes = n;
        c.Session.Fitting.TargetShapes = n;

        // 5000 以上不再是"禁止"，而是"你要知道代价"。终端里说清楚，别到沙箱里才炸。
        if (n > FittingEngine.ShapeCountCaution)
        {
            c.Warn($"目标 {n} 个图元超过 {FittingEngine.ShapeCountCaution} —— 每个图元在 UGC 沙箱里都是一个客户端控件，"
                 + "数量过大可能导致编辑器卡死或沙箱崩溃。导出时请用分区加载（export.dataset --zone-size / --budget），"
                 + "并先在低配机器上验证。");
        }

        return new Dictionary<string, object?>
        {
            ["target_shapes"] = n,
            ["current_shapes"] = current,
            ["over_caution"] = n > FittingEngine.ShapeCountCaution,
        };
    }

    /// <summary><c>fit start</c>：前台跑到收敛。</summary>
    public static object? Start(CliContext c) => RunFit(c, defaultUntil: "full", isResume: false);

    /// <summary><c>fit resume</c>：从会话里已有的图元继续跑到目标。</summary>
    public static object? Resume(CliContext c)
    {
        if (c.Session.Fitting.ShapeCount <= 0)
            throw CliFailureException.NotAvailable("会话里还没有图元，没有可继续的拟合",
                "用 fit start 从头开始");

        return RunFit(c, defaultUntil: "full", isResume: true);
    }

    private static object? RunFit(CliContext c, string defaultUntil, bool isResume)
    {
        c.EnsureNoExtraArgs();

        var s = c.Session.FitSettings;

        // 目标数必须不小于已有图元数（对齐 Step3ViewModel.ValidateTargetCount 的文案）
        if (s.MaxShapes < c.Session.Fitting.ShapeCount)
            throw CliFailureException.NotAvailable(
                $"目标形状数（{s.MaxShapes}）不能小于当前形状数（{c.Session.Fitting.ShapeCount}）",
                "先用 fit shapes <更大的数> 抬高目标");

        var until = (c.Invocation.Opt("until") ?? defaultUntil).Trim().ToLowerInvariant();
        if (until is not ("full" or "initial"))
            throw CliFailureException.Usage($"--until 只接受 full|initial，收到: {until}");

        RequireHighResAck(c);

        // 拟合是这里唯一"要跑很久、又只有日志"的操作：开跑前确保屏幕前有个窗口，
        // 否则人会以为工具卡住了（--no-gui 或环境变量可关掉）。失败不影响拟合。
        var (windowKind, windowMessage) = VisibleWindow.Ensure(c.Invocation.NoGui);
        if (windowKind == VisibleWindow.Kind.Failed) c.Warn(windowMessage);

        int timeoutSeconds = 0;
        var timeoutRaw = c.Invocation.Opt("timeout");
        if (timeoutRaw != null)
        {
            if (!int.TryParse(timeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSeconds)
                || timeoutSeconds <= 0)
                throw CliFailureException.Usage($"--timeout 需要正整数秒，收到: {timeoutRaw}");
        }

        var fitting = new FittingSession(c)
        {
            // JSON 模式给 agent 更细的进度；人读模式放慢，免得刷屏
            EmitIntervalMs = c.Invocation.Json ? 250 : 1000,
        };

        int beforeShapes = c.Session.Fitting.ShapeCount;
        fitting.Prepare();

        // 让 agent 一眼看出"这次会分几段跑、第一阶段跑到多少"
        EmitPhasePlan(c, until, s, beforeShapes);

        var outcome = fitting.Run(
            untilFull: until == "full",
            timeoutSeconds: timeoutSeconds,
            onProgress: p => EmitProgress(c, p));

        fitting.Persist(outcome);
        ReviewCommands.InvalidateAll(c, until == "full" ? "fit start" : "fit start --until initial");

        var data = new Dictionary<string, object?>
        {
            ["until"] = until,
            ["is_resume"] = isResume,
            ["phase"] = outcome.Phase,
            ["phases_run"] = outcome.PhasesRun,
            ["shapes_before"] = beforeShapes,
            ["shape_count"] = outcome.ShapeCount,
            ["target_shapes"] = outcome.TargetShapes,
            ["initial_fit_completed"] = outcome.InitialFitCompleted,
            ["improve_percent"] = Math.Round(outcome.ImprovePercent, 2),
            ["rmse"] = Math.Round(outcome.Rmse, 4),
            ["elapsed_ms"] = outcome.ElapsedMs,
            ["timed_out"] = outcome.TimedOut,
            ["converged"] = outcome.Converged,
            ["stopped_reason"] = outcome.TimedOut ? "timeout"
                : outcome.NothingToFit ? "nothing_to_fit"
                : outcome.Converged ? "converged"
                : "target_reached",
            ["shapes_file"] = c.Store.ShapesFileOf(c.Session.Name),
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
                ["note_for_human"] = "界面右侧会跟着显示这次拟合的图与实时结果（约每 1.5 秒一帧），"
                                     + "左侧是实时命令流与进度读数",
            },
            ["note"] = "improve_percent / rmse 只用于定位该看哪里，不是质量判据；"
                       + "是否收工由视觉判断（方案 原则 E）",
        };

        // 一个图元都没拟出来，且初始误差为 0 —— 算法认为"无处可改"。
        // 这不是"跑得慢"，也不是"图太简单"，而是**拟合看不见内容**：
        // 误差只比 RGB、画布底是黑，所以深色内容与底色的差为 0。
        // 不诊断的话，调用方只会看到"改善 0.0%"，然后去调参数、加时长，白跑好几轮。
        if (outcome.ShapeCount == 0 && !outcome.TimedOut && c.Engine.InitialError <= 0)
        {
            data["diagnosis"] = "初始误差为 0：算法认为整张图没有任何可改的地方，所以一个图元都没生成。"
                + "最常见的原因是在透明底模式下、内容本身是深色——画布底是黑的、误差只比 RGB，"
                + "深色内容与黑底几乎无差，拟合等于看不见它（黑色 logo/文字最典型）。";
            data["diagnosis_fix"] = c.Session.FitSettings.PreserveTransparency
                ? "先 advanced set alternate-bg on（黑白交替让深色在浅底那一拍被看见）；"
                  + "或改用 fit mode standard 并接受透明区被当黑色内容处理"
                : "检查图里是否真的有内容（全透明/纯背景色会得到同样的结果）";
            data["diagnosis_kind"] = "zero_initial_error";
            c.Warn("一个图元都没拟出来：初始误差为 0，算法认为无处可改——"
                   + "透明底模式下深色内容最容易被这样'看不见'，先试 advanced set alternate-bg on");
        }
        else if (outcome.TimedOut)
        {
            c.Warn($"已达 --timeout {timeoutSeconds} 秒，拟合被中止；图元已保存，可再次 fit start 继续");
        }
        else if (outcome.Converged)
        {
            c.Warn($"改不动了：连续 {2000} 次候选都无增益，提前收工（{outcome.ShapeCount}/{outcome.TargetShapes} 图元）。"
                   + "这通常不是「图太简单」，而是**拟合看不见内容**——见 data.diagnosis；"
                   + "也可能只是这张图在当前参数下已到极限（可试更多图元或 region fit 定向补）");
        }
        else if (outcome.InitialFitCompleted && until == "initial")
        {
            c.Warn("只完成了初步拟合（预留比例生效）。继续跑满请执行 fit resume 或 fit start --until full");
        }

        EmitDone(c, outcome);

        return data;
    }

    /// <summary>
    /// 高分辨率确认闸门，判据与界面**完全一致**：拟合分辨率的长边（不是原图像素）。
    /// </summary>
    /// <remarks>
    /// 界面 <c>Step3ViewModel.CheckHighResWarning</c> 读的是 <c>engine.OriginalWidth</c>
    /// （缩放后、不含边缘补齐的宽），这里用 <see cref="FittingEngine.GateLongEdge"/> 从会话设置
    /// 推同一个数，阈值也共用 <see cref="FittingEngine.HighResLongEdgeThreshold"/>。
    /// 两边各写各的判据，就会出"界面放行、命令行拦下"的场面（实测踩过）。
    /// </remarks>
    private static void RequireHighResAck(CliContext c)
    {
        var info = c.Session.SourceImage;
        if (info == null) return;

        var settings = c.Session.FitSettings;   // 与 FittingSession.Prepare 交给引擎的是同一份
        int longEdge = FittingEngine.GateLongEdge(info.Width, info.Height, settings);
        if (longEdge <= FittingEngine.HighResLongEdgeThreshold) return;
        if (c.Invocation.Options.ContainsKey("ack-high-res")) return;

        throw CliFailureException.NotAvailable(
            $"当前参数下拟合分辨率长边 {longEdge} > {FittingEngine.HighResLongEdgeThreshold}"
            + $"（原图 {info.Width}×{info.Height}），拟合会明显更慢、更吃内存",
            HighResHint(settings));
    }

    /// <summary>
    /// 提示必须给**真的能摘掉这道闸门**的动作。
    /// </summary>
    /// <remarks>
    /// 旧文案一律说"把 max-dim 设为 500"，但当 max-dim 已经是 500、闸门却按原图长边判时，
    /// 照做毫无作用 —— agent 会在这里反复重试。现在按当前设置分支。
    /// </remarks>
    private static string HighResHint(FittingSettings s)
    {
        int limit = FittingEngine.HighResLongEdgeThreshold;
        string lever = s.UseCustomMaxDim
            ? $"改用固定上限：advanced set use-custom-max-dim off 再 advanced set max-dim {limit}"
              + $"（当前按百分比 {s.MaxDimPercent}% 缩放）"
            : s.MaxDim > limit
                ? $"把上限调下来：advanced set max-dim {limit}（当前 {s.MaxDim}）"
                : $"把上限调下来：advanced set max-dim {limit}";
        return $"确认继续请加 --ack-high-res；或{lever}";
    }

    /// <summary><c>fit clear --yes</c>：清空图元。</summary>
    public static object? Clear(CliContext c)
    {
        c.EnsureNoExtraArgs();

        int count = c.Session.Fitting.ShapeCount;
        if (count <= 0 && c.Store.LoadShapes(c.Session.Name).Count == 0)
            throw CliFailureException.NotAvailable("当前没有图元，无需清空");

        c.RequireYes($"会删除已拟合的 {count} 个图元");

        c.Store.ClearShapes(c.Session.Name);
        c.Session.Fitting = new FittingState();
        ReviewCommands.InvalidateAll(c, "fit clear");

        return new Dictionary<string, object?>
        {
            ["shape_count"] = 0,
            ["removed"] = count,
        };
    }

    /// <summary><c>fit status</c>：读会话里持久化的拟合进度。</summary>
    public static object? Status(CliContext c)
    {
        c.EnsureNoExtraArgs();
        var f = c.Session.Fitting;
        var s = c.Session.FitSettings;

        return new Dictionary<string, object?>
        {
            ["phase"] = f.Phase ?? "none",
            ["shape_count"] = f.ShapeCount,
            ["target_shapes"] = f.TargetShapes > 0 ? f.TargetShapes : s.MaxShapes,
            ["initial_fit_completed"] = f.InitialFitCompleted,
            ["improve_percent"] = f.ImprovePercent.HasValue ? Math.Round(f.ImprovePercent.Value, 2) : null,
            ["rmse"] = f.Rmse.HasValue ? Math.Round(f.Rmse.Value, 4) : null,
            ["elapsed_ms"] = f.ElapsedMs,
            ["updated_at"] = f.UpdatedAt,
            ["mode"] = s.PreserveTransparency ? "transparent" : "standard",
            ["reserve_ratio"] = s.ReserveRatio,
            ["shapes_file"] = c.Store.ShapesFileOf(c.Session.Name),
            ["note"] = "这些是像素域数字，只用于定位与发现倒退，不是质量判据（方案 原则 E）",
        };
    }

    // ── 进度输出 ────────────────────────────────────────────────

    private static void EmitPhasePlan(CliContext c, string until, FittingSettings s, int currentShapes)
    {
        if (c.Invocation.Quiet || !c.Invocation.Json) return;

        int target = s.MaxShapes;
        int initialTarget = s.ReserveRatio > 0
            ? (int)(target * (1.0 - s.ReserveRatio / 100.0))
            : target;

        CliOutput.Progress(new Dictionary<string, object?>
        {
            ["ev"] = "phase",
            ["phase"] = "initial",
            ["until"] = until,
            ["target_shapes"] = initialTarget,
            ["final_target"] = target,
            ["from_shapes"] = currentShapes,
            ["note"] = s.ReserveRatio > 0
                ? $"预留比例 {s.ReserveRatio}%，初步拟合只跑到 {initialTarget} 个图元"
                : "预留比例为 0，一次跑满",
        });
    }

    private static void EmitProgress(CliContext c, FitProgress p)
    {
        // 进度同时写进活动流：界面上的「AI 使用中」覆盖层靠它显示"正在推进到哪"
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
            ConsoleBridge.Out(
                $"  [{p.Phase}] {p.Shapes}/{p.TargetShapes} 图元   改善 {p.ImprovePercent:F1}%   rmse {p.Rmse:F4}");
        }
    }

    /// <summary>可见像素里深色占比；取不到图时返回 0（不告警）。</summary>
    private static double DarkContentRatio(CliContext c)
    {
        try
        {
            var path = c.Store.SourceFileOf(c.Session.Name);
            if (!File.Exists(path)) return 0;
            using var bmp = new Bitmap(path);
            return ImageStats.Analyze(bmp, c.Session.FitSettings.AlphaThreshold).DarkRatio;
        }
        catch
        {
            return 0;
        }
    }

    private static void EmitDone(CliContext c, FitOutcome o)
    {
        if (c.Invocation.Quiet || !c.Invocation.Json) return;

        CliOutput.Progress(new Dictionary<string, object?>
        {
            ["ev"] = "done",
            ["phase"] = o.Phase,
            ["shape_count"] = o.ShapeCount,
            ["improve_percent"] = Math.Round(o.ImprovePercent, 2),
            ["rmse"] = Math.Round(o.Rmse, 4),
            ["elapsed_ms"] = o.ElapsedMs,
            ["timed_out"] = o.TimedOut,
            ["next"] = "看图判断质量：inspect --region <区域>（T0-3 落地）",
        });
    }
}
