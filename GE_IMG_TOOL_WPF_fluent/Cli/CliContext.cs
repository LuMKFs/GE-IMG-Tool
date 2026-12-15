using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 预期内的失败（参数错、步骤错、前置条件不满足…）。处理器抛它，
/// 由 <see cref="CliRunner"/> 统一转成失败信封与退出码。
/// </summary>
internal sealed class CliFailureException : Exception
{
    public int Code { get; }
    public string? Hint { get; }

    public CliFailureException(int code, string message, string? hint = null) : base(message)
    {
        Code = code;
        Hint = hint;
    }

    public static CliFailureException Usage(string message, string? hint = null)
        => new(ExitCode.Usage, message, hint);

    public static CliFailureException NotAvailable(string message, string? hint = null)
        => new(ExitCode.NotAvailable, message, hint);
}

/// <summary>
/// 一次命令执行的上下文：解析结果、会话状态、存储、引擎入口。
/// </summary>
internal sealed class CliContext
{
    public required CliInvocation Invocation { get; init; }
    public required CliSession Session { get; init; }
    public required SessionStore Store { get; init; }

    /// <summary>归一化后的命令路径，如 <c>image.add</c>。</summary>
    public string Command { get; set; } = "";

    /// <summary>命令路径之后剩下的位置参数。</summary>
    public List<string> Args { get; init; } = new();

    public List<string> Warnings { get; } = new();

    /// <summary>
    /// 拟合引擎。与 GUI 共用同一个单例，因此行为一致。
    /// 注意：取它不会连带加载云端补丁（见 Services/AppServices.cs 与 Services/Cloud/CloudPluginHost.cs）。
    /// </summary>
    /// <remarks>
    /// 取引擎时顺手把**会话里的拟合设置**同步过去 —— 命令台的设置以会话为准
    /// （拟合开始时 <c>FittingSession.Prepare</c> 也是这么做的）。不同步的话，读引擎的命令
    /// （<c>image info</c> / <c>status</c>）会用**进程默认值**算出与实际拟合不符的分辨率：
    /// 实测 <c>advanced set max-dim 1000</c> 之后，<c>image info</c> 仍按 500 报，
    /// 于是"高分辨率警示"和真正的闸门各说各话。
    /// </remarks>
    public FittingEngine Engine
    {
        get
        {
            var engine = AppServices.Instance.Engine;
            if (!ReferenceEquals(engine.Settings, Session.FitSettings))
                engine.Settings = Session.FitSettings;
            return engine;
        }
    }

    public void Warn(string message) => Warnings.Add(message);

    /// <summary>取第 index 个位置参数；缺失即参数错误。</summary>
    public string RequireArg(int index, string name)
    {
        if (index >= Args.Count || string.IsNullOrWhiteSpace(Args[index]))
            throw CliFailureException.Usage($"缺少参数 <{name}>",
                $"用法见: help {Command}");
        return Args[index];
    }

    /// <summary>
    /// 确认没有多余的位置参数（防止把拼错的命令静默当成参数吞掉）。
    /// <paramref name="allowed"/> 是本命令自身要消费的参数个数。
    /// </summary>
    public void EnsureNoExtraArgs(int allowed = 0)
    {
        if (Args.Count > allowed)
            throw CliFailureException.Usage($"多余的参数: {string.Join(" ", Args.Skip(allowed))}",
                $"用法见: help {Command}");
    }

    /// <summary>
    /// 破坏性操作的确认闸门。<paramref name="consequence"/> 要写清"会丢掉什么"，
    /// 因为 agent 往往是在轮询/重试里误触。
    /// </summary>
    public void RequireYes(string consequence)
    {
        if (Invocation.Yes) return;

        throw CliFailureException.NotAvailable(
            $"这是破坏性操作，需要 --yes 确认：{consequence}",
            "确认可以丢失上述内容后，重新执行并加上 --yes");
    }
}
