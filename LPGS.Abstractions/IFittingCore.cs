namespace LPGS.Abstractions;

/// <summary>
/// 拟合算法核心。宿主机（WPF/CLI）只通过这个接口使用算法 —— 换算法 = 换一个 DLL。
/// </summary>
/// <remarks>
/// <para><b>线程契约（实现方必须遵守）</b></para>
/// <list type="number">
///   <item>实例之间完全独立：不同实例可以并发调用 <see cref="Fit"/>。</item>
///   <item>同一实例不可重入：一个实例同时只跑一次 <see cref="Fit"/>。</item>
///   <item><b>结果只由入参决定</b>：给定相同 (像素, 设置, Seed)，输出必须逐字节一致，
///         与线程数、机器核数无关。这是黄金测试与并行化的前提。</item>
///   <item>不得回调 UI / SynchronizationContext；进度只走 <see cref="IProgress{T}"/>，
///         由调用方自己 marshal。</item>
///   <item><see cref="FitRequest.Pixels"/> 在调用期间只读，实现方不得改写。</item>
/// </list>
/// <para><b>生命周期</b>：<see cref="Fit"/> 是同步阻塞的（内部可以用线程），
/// 取消走 <see cref="CancellationToken"/>，返回已完成的形状（不是抛异常）。</para>
/// </remarks>
public interface IFittingCore
{
    /// <summary>算法名，例如 "LPGS"。</summary>
    string Name { get; }

    /// <summary>算法版本，写进导出 manifest，便于复现"这张图是哪个版本拟的"。</summary>
    string Version { get; }

    /// <summary>契约版本，必须等于 <see cref="LpgsContract.Version"/>。</summary>
    int ContractVersion { get; }

    /// <summary>能力声明。</summary>
    FitCapabilities Capabilities { get; }

    /// <summary>跑一次拟合。同步返回。</summary>
    FitResult Fit(FitRequest request, IProgress<FitProgress>? progress, CancellationToken ct);
}
