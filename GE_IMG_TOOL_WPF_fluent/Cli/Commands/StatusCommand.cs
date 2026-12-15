namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>status</c>：一次调用回答"我在哪一步、手里有什么、现在能做什么"。
/// agent 的主力接口——不需要靠记忆猜下一步。
/// </summary>
/// <remarks>
/// data 里刻意带上一份**紧凑的会话概要**（项目名、源图、拟合进度、能否前进后退），
/// 这样人读模式下 `status` 一眼就有用；信封的 <c>state</c> 段仍是完整的机器视图。
/// 两者有少量重叠，但各自服务不同读者。
/// </remarks>
internal static class StatusCommand
{
    public static object? Run(CliContext c)
    {
        var s = c.Session;

        return new Dictionary<string, object?>
        {
            ["session"] = s.Name,
            ["step"] = s.Step,
            ["step_name"] = Steps.Name(s.Step),
            ["step_title"] = Steps.Title(s.Step),
            ["total_steps"] = Steps.Total,
            ["project_name"] = s.ProjectName,
            ["project_type"] = s.ProjectType,
            ["has_image"] = s.HasImage,
            ["source"] = s.SourceImage == null
                ? null
                : $"{s.SourceImage.Width}×{s.SourceImage.Height}"
                  + $"{(s.SourceImage.HasAlpha ? "（含透明）" : "（不透明）")}",
            ["fitting"] = $"{s.Fitting.ShapeCount}/{s.Fitting.TargetShapes} 图元"
                          + (string.IsNullOrEmpty(s.Fitting.Phase) ? "" : $"（{s.Fitting.Phase}）"),
            ["can_go_next"] = Gates.CanGoNext(c),
            ["can_go_back"] = Gates.CanGoBack(c),
            ["next_blocked_reason"] = Gates.CanGoNext(c) ? null : StateView.NextBlockedReason(c),
            ["implemented_scope"] = Scope.Describe(),
        };
    }
}
