namespace LPGS.Abstractions;

/// <summary>一个图元。坐标是**拟合分辨率**下的像素；导出时宿主再换算到源图。</summary>
/// <param name="Kind">"circle" | "ellipse" | "line"。新算法可以自己加，宿主按未知类型处理。</param>
public sealed record ShapeSpec(
    string Kind,
    double X, double Y,
    double Rx, double Ry,
    double Angle,
    byte R, byte G, byte B,
    double Alpha);

/// <summary>拟合参数（跨插件通用的那一部分；插件可以自己扩展私有参数）。</summary>
public sealed record FitSettingsDto
{
    public int MaxShapes { get; init; } = 500;
    public int Candidates { get; init; } = 64;
    public int Speed { get; init; } = 5;
    public double ReserveRatio { get; init; } = 20;
    public bool EnableCircle { get; init; } = true;
    public bool EnableEllipse { get; init; } = true;
    public bool EnableLine { get; init; } = true;
    public bool PreserveTransparency { get; init; }
    public int BgColorIndex { get; init; }
    public int AlphaThreshold { get; init; } = 128;
    public bool EdgeAwareMode { get; init; }
    public double ScaleFactor { get; init; }
    public bool UseAlternateBg { get; init; }
    public int AlternateInterval { get; init; } = 30;
    public int MaxDim { get; init; } = 500;
    public bool UseCustomMaxDim { get; init; }
    public int MaxDimPercent { get; init; } = 100;

    /// <summary>
    /// 图元内核（v2）。hard 为硬边，cone 为 1−q 衰减，aa 为 1.4 的面积覆盖模式。
    /// 只有在 <see cref="FitCapabilities.SupportsKernelSelection"/> 为真的核上才生效。
    /// </summary>
    public string KernelId { get; init; } = "hard";

    /// <summary>分区预算策略（v2）。空 = 不分区的全局拟合。</summary>
    public IReadOnlyList<RegionSpecDto>? Regions { get; init; }

    /// <summary>修复阶段的图元份额（v2）。LPGS 实现限制到 0~0.6。</summary>
    public double RepairShare { get; init; } = 0.0;

    /// <summary>
    /// 核心声明参数的实际取值（v2）。键对应 <see cref="CoreParam.Key"/>。
    /// 宿主不解释这些键，只是原样传给核心 —— 这样新模型加参数不必改宿主。
    /// </summary>
    public IReadOnlyDictionary<string, string>? Extra { get; init; }

    /// <summary>
    /// 随机种子。null = 每次不同（旧行为）；给定值 = 结果可复现，黄金测试用它。
    /// </summary>
    public int? Seed { get; init; }
}

/// <summary>
/// 拟合输入为只读 BGRA8888 缓冲，非预乘透明度，行优先，从上到下。Stride 是每行字节数。
/// 缓冲在调用期间不得被外部修改（宿主保证）。
/// </summary>
public sealed record FitRequest(
    ReadOnlyMemory<byte> Pixels,
    int Width,
    int Height,
    int Stride,
    FitSettingsDto Settings);

/// <summary>进度快照。不带任何图形对象 —— 宿主自己决定怎么画。</summary>
public readonly record struct FitProgress(
    int ShapeCount,
    int TargetShapes,
    double Rmse,
    double ImprovePercent,
    long ElapsedMs);

/// <summary>拟合结果统计。</summary>
public sealed record FitStats(
    int ShapeCount,
    double Rmse,
    double ImprovePercent,
    long ElapsedMs,
    string StopReason);

/// <summary>拟合输出。</summary>
public sealed record FitResult(
    IReadOnlyList<ShapeSpec> Shapes,
    FitStats Stats);

/// <summary>
/// 一个命名分区（v2）。坐标与尺寸都是 **0~1 归一化**，与分辨率无关。
/// </summary>
public sealed record RegionSpecDto
{
    public string Name { get; init; } = "region";
    public double X { get; init; }
    public double Y { get; init; }
    public double W { get; init; }
    public double H { get; init; }

    /// <summary>候选落进本区的概率（0~1）；不足 1 的部分回落全局误差网格。</summary>
    public double Weight { get; init; } = 0.6;

    /// <summary>本区独占的图元预算份额（0~1）；与其它区的 Share 之和 +(1−Σ) = 1。</summary>
    public double Share { get; init; }

    /// <summary>本区图元尺寸倍率。</summary>
    public double SizeScale { get; init; } = 1.0;
}

/// <summary>一个可选值（下拉用）。</summary>
public sealed record CoreOption(string Value, string Label);

/// <summary>参数控件类型。</summary>
public enum CoreParamKind { Choice, Toggle, Number }

/// <summary>
/// 算法核心声明的一个可调参数。宿主按这份声明**动态生成控件**，
/// 新模型加参数不需要改宿主机代码；不声明就没有这一项。
/// </summary>
public sealed record CoreParam
{
    /// <summary>参数键。取值存在 <see cref="FitSettingsDto.Extra"/> 里。</summary>
    public required string Key { get; init; }

    /// <summary>界面上的标签。</summary>
    public required string Label { get; init; }

    public CoreParamKind Kind { get; init; } = CoreParamKind.Choice;

    /// <summary>控件下方的说明文字。</summary>
    public string? Description { get; init; }

    /// <summary><see cref="CoreParamKind.Choice"/> 的候选项。</summary>
    public IReadOnlyList<CoreOption>? Options { get; init; }

    /// <summary>未设置时的取值。</summary>
    public string? DefaultValue { get; init; }
}

/// <summary>能力声明：宿主据此决定界面上哪些按钮可用。</summary>
public sealed record FitCapabilities(
    bool SupportsPause = true,
    bool SupportsRoi = false,
    bool SupportsUndo = false,
    bool SupportsTransparency = true,
    bool SupportsRegions = false,
    bool SupportsKernelSelection = false,
    IReadOnlyList<string>? Kernels = null)
{
    /// <summary>
    /// 本核心声明的可调参数。宿主据此在「高级参数 → 右栏」动态生成控件。
    /// null 或空 = 该模型没有额外参数。
    /// </summary>
    public IReadOnlyList<CoreParam>? Params { get; init; }
}
