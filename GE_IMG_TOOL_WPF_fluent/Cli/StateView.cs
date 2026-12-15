namespace GE_IMG_Tool.Cli;

/// <summary>
/// 会话与引擎状态的只读投影，用于信封的 <c>state</c> 段与 <c>status</c> 命令。
/// 字段名用 snake_case（字典键不受 PropertyNamingPolicy 影响，需手写）。
/// </summary>
internal static class StateView
{
    public static Dictionary<string, object?> Build(CliContext c)
    {
        var s = c.Session;

        return new Dictionary<string, object?>
        {
            ["session"] = s.Name,
            ["step"] = s.Step,
            ["step_name"] = Steps.Name(s.Step),
            ["step_title"] = Steps.Title(s.Step),
            ["project_name"] = s.ProjectName,
            ["project_type"] = s.ProjectType,
            ["has_image"] = s.HasImage,
            ["source"] = s.SourceImage == null ? null : SourceView(c),
            ["is_exported"] = s.Step4.IsExported,
            ["fitting"] = FittingView(c),
        };
    }

    private static Dictionary<string, object?> SourceView(CliContext c)
    {
        var img = c.Session.SourceImage!;
        var fit = FittingEngine.ComputeFitSize(img.Width, img.Height, c.Engine.Settings);

        return new Dictionary<string, object?>
        {
            ["original_file"] = img.OriginalFile,
            ["stored_file"] = img.StoredFile,
            ["width"] = img.Width,
            ["height"] = img.Height,
            ["long_edge"] = Math.Max(img.Width, img.Height),
            ["has_alpha"] = img.HasAlpha,
            ["pixel_format"] = img.PixelFormat,
            ["file_size"] = img.FileSize,
            // 与 FittingEngine.LoadImage 同源推算，agent 可据此判断细节够不够（见文档 §9.2）
            ["fit_resolution"] = new[] { fit.ScaledWidth, fit.ScaledHeight },
            ["fit_resolution_with_padding"] = new[] { fit.Width, fit.Height },
            ["edge_padding"] = fit.EdgePadding,
        };
    }

    /// <summary>
    /// 拟合进度。读的是**会话里持久化的状态**，不是当前进程的引擎——
    /// 命令台每条命令一个进程，引擎随进程结束就没了，读它只会得到"永远为空"的假象。
    /// </summary>
    private static Dictionary<string, object?> FittingView(CliContext c)
    {
        var f = c.Session.Fitting;

        return new Dictionary<string, object?>
        {
            ["shape_count"] = f.ShapeCount,
            ["target_shapes"] = f.TargetShapes,
            ["phase"] = f.Phase,
            ["initial_fit_completed"] = f.InitialFitCompleted,
            ["has_shapes"] = f.HasShapes,
            ["updated_at"] = f.UpdatedAt,
            ["note"] = "由 fit * 写入并持久化在本会话里；新会话/新图片从 0 开始。"
                       + "phase=initial 表示只跑到预留比例，用 fit resume 跑满；"
                       + "形状数只增不减，要减少得先 fit clear --yes",
        };
    }

    /// <summary>
    /// <c>next</c> 被挡住的原因，用作失败信封的 hint。
    /// 与 <see cref="Gates.CanGoNext"/> 的分支一一对应。
    /// </summary>
    /// <remarks>
    /// 这里说的必须是「现在**能用**的命令」：曾经写着"fit 命令属于 T0-2，尚未实现"，
    /// 而那时 fit 早就落地了——agent 看到这种提示会直接放弃这条路。
    /// 批次说明统一看 <see cref="Scope"/>，本文件不提批次号。
    /// </remarks>
    public static string? NextBlockedReason(CliContext c) => c.Session.Step switch
    {
        Steps.Image => "尚未添加图片，先执行 image add <路径>",
        Steps.Fitting => "拟合步骤还没有图元：先 fit start --until full（想先看参数建议用 fit recommend）；"
                         + "也可以 back 回步骤 2 换图",
        Steps.Export => "还没有导出：export dataset --out <目录> 就能走完这一步"
                        + "（export gia 是计划中的 T0-6，尚未实现）；也可以 back 回步骤 3 继续改拟合",
        _ => null,
    };
}
