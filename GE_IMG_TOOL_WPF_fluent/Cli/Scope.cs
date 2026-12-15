namespace GE_IMG_Tool.Cli;

/// <summary>
/// 当前实现范围的自述。
/// </summary>
/// <remarks>
/// 这个字符串会出现在 <c>info</c> 与 <c>status</c> 里，是 agent 判断"工具现在能做什么"的依据之一。
/// T0-1 时它是硬编码的，后续批次忘了更新就会**误导 agent**（我自测时就踩到了：
/// 明明 T0-4 已经能用，info 还写着"T0-1 步骤 1/2 命令"）。
/// 所以：批次说明放这里统一维护，命令条数从命令表实时读，不再写死。
/// </remarks>
internal static class Scope
{
    /// <summary>当前批次。每完成一批改这一行。</summary>
    public const string CurrentBatch =
        "T0-6（部分）：步骤 4 与数据集交接 —— export dataset 已可用，export gia/import/validate 待做";

    /// <summary>已覆盖的批次，按顺序。</summary>
    public static readonly string[] Batches =
    {
        "T0-1 双模式入口 + 向导骨架 + 步骤 1/2 命令",
        "T0-2 步骤 3 参数与两阶段拟合",
        "T0-2b 「AI 操作中」的界面呈现",
        "T0-3 inspect 视觉观察 + 坐标网格 + 命名区域",
        "T0-4 区域级微调与视觉评审",
        "T0-4b fit-sweep 批量标定",
        "T0-4c AI 操作步骤可视化",
        "T0-5 AI 评论（Agent 经验库）客户端接入",
        "T0-6（部分）数据集导出 export dataset",
    };

    public static string Describe()
        => $"{CurrentBatch}；已实现 {CliCommandTable.Implemented().Count} 条命令，"
         + $"计划中 {CliCommandTable.NotImplemented().Count} 条（见 info 的 not_implemented）";
}
