using System.Text.Json.Serialization;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 一次后台会话的持久化状态。相当于 GUI 里那份内存会话状态的落盘版本。
/// 字段名经 snake_case 策略写入 session.json，便于人工查看。
/// </summary>
internal sealed class CliSession
{
    /// <summary>会话文件格式版本。下游脚本/工具读取前应先校验。</summary>
    public int FormatVersion { get; set; } = 1;

    public string Name { get; set; } = "default";

    /// <summary>当前步骤，1..4。对应 MainViewModel.CurrentStep + 1。</summary>
    public int Step { get; set; } = 1;

    public string ProjectName { get; set; } = "我的项目";

    /// <summary>CLI 侧的项目类型记号：ui_control | asset_group。</summary>
    public string ProjectType { get; set; } = "ui_control";

    /// <summary>源图信息。为 null 表示尚未添加图片（等价于 SharedState.SourceImage == null）。</summary>
    public SourceImageInfo? SourceImage { get; set; }

    /// <summary>
    /// 拟合参数。会话自有，**不读取也不写回** <c>LocalProfile</c>——
    /// agent 的高频实验不该污染用户在界面上的偏好（见方案 §11.5）。
    /// <c>fit start</c> 会把这个实例直接交给引擎，因此 advanced set 的值就地生效。
    /// </summary>
    // New sessions match the WPF preview. Deserialization of an older FitSettings
    // object keeps the contract's legacy hard kernel unless it saved another choice.
    public FittingSettings FitSettings { get; set; } = new() { KernelId = "aa" };

    /// <summary>
    /// 拟合进度。**必须落盘**：命令台是"每条命令一个进程"，引擎对象活不过一次调用，
    /// 所以步骤门禁与 status 只能读这份持久化状态，不能读新建出来的空引擎。
    /// </summary>
    public FittingState Fitting { get; set; } = new();

    /// <summary>导出步骤的状态（T0-6 才会真正使用）。</summary>
    public Step4State Step4 { get; set; } = new();

    /// <summary>
    /// AI 评论（经验库）在本次会话里的痕迹。
    /// </summary>
    /// <remarks>
    /// 契约要求会话结束时上报"读了哪些、投了哪些票、结果如何"（只传 id 与结果，不传正文），
    /// 而命令台是"每条命令一个进程"——不落盘就凑不出这份汇总（同 §11.7 的道理）。
    /// </remarks>
    public CommentSessionState Comment { get; set; } = new();

    /// <summary>
    /// 命名区域。语义微调的单位（见方案 §7）：agent 识别出"这块是主体、那块是背景"后登记，
    /// 后续对它做 inspect / fit / optimize。
    /// </summary>
    public List<RegionInfo> Regions { get; set; } = new();

    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    [JsonIgnore]
    public bool HasImage => SourceImage != null;
}

/// <summary>
/// 源图元信息。实际像素数据存在会话目录的 <see cref="StoredFile"/>（规范化后的 PNG）。
/// </summary>
internal sealed class SourceImageInfo
{
    /// <summary>用户提供的原始文件路径（仅作记录，不依赖它仍然存在）。</summary>
    public string OriginalFile { get; set; } = "";

    /// <summary>会话目录内的规范化 PNG 文件名。引擎与预览都读它。</summary>
    public string StoredFile { get; set; } = "source.png";

    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>是否含 alpha 通道。由 PixelFormat 推断，属启发式（见文档 §3.3）。</summary>
    public bool HasAlpha { get; set; }

    /// <summary>解码后的 GDI+ 像素格式名，供排查用。</summary>
    public string PixelFormat { get; set; } = "";

    /// <summary>文件字节数。</summary>
    public long FileSize { get; set; }
}

/// <summary>
/// 拟合进度（持久化）。T0-1 只维护形状数与阶段，T0-2 起会补齐指标、误差网格与后台任务信息。
/// </summary>
internal sealed class FittingState
{
    /// <summary>已拟合的图元数。步骤 3→4 的门禁看它（对应界面的 Step3.ShapeCount）。</summary>
    public int ShapeCount { get; set; }

    /// <summary>目标图元数（对应界面的 Step3.MaxShapes）。</summary>
    public int TargetShapes { get; set; }

    /// <summary>initial | precision | done（对应引擎的两阶段拟合，见文档 §1.2）。</summary>
    public string? Phase { get; set; }

    /// <summary>是否已完成一次初步拟合。</summary>
    public bool InitialFitCompleted { get; set; }

    /// <summary>最近一次拟合的改善率（%）。仅作导航用，不是质量判据（方案 原则 E）。</summary>
    public double? ImprovePercent { get; set; }

    /// <summary>最近一次拟合的均方误差。同上，仅作导航用。</summary>
    public double? Rmse { get; set; }

    /// <summary>最近一次拟合耗时（毫秒）。</summary>
    public long? ElapsedMs { get; set; }

    public string? UpdatedAt { get; set; }

    [JsonIgnore]
    public bool HasShapes => ShapeCount > 0;
}

/// <summary>导出步骤状态。T0-1 只维护 IsExported，供步骤门禁使用。</summary>
internal sealed class Step4State
{
    public bool IsExported { get; set; }
}

/// <summary>
/// 一次会话里与「AI 评论」相关的痕迹。
/// </summary>
/// <remarks>
/// 这里存的都是**本地记账**，不是服务端状态：会话号由本地生成，
/// read/voted 是调用方自己记下的，上报时一并交出去（服务端只做聚合，不做身份绑定）。
/// </remarks>
internal sealed class CommentSessionState
{
    /// <summary>本地会话号。用于上报汇总，服务端对同一 session_id 重复上报是幂等的。</summary>
    public string? SessionId { get; set; }

    /// <summary>本次会话涉及的步骤（如 step3_fit），用于 session init 与上报。</summary>
    public List<string> Steps { get; set; } = new();

    /// <summary>读过的评论 id，按读取顺序。上报用。</summary>
    public List<string> ReadIds { get; set; } = new();

    /// <summary>投过票的评论 id。上报用。</summary>
    public List<string> VotedIds { get; set; } = new();

    /// <summary>最近一次拉到的契约版本，便于判断"读经验时的规范是不是现在这份"。</summary>
    public string? ContractVersion { get; set; }

    /// <summary>会话初始化时拉到的索引，按步骤分组缓存，避免每步都查一次（省额度）。</summary>
    public string? LastIndexJson { get; set; }

    public string? LastIndexAt { get; set; }
}

/// <summary>
/// 一个命名区域。
/// <para>
/// <b>坐标一律是源图像素</b>（不是拟合分辨率）——这是 agent 唯一要记住的坐标系：
/// 它从 <c>image view --grid</c> 的网格图上读到什么坐标，就用什么坐标登记与引用。
/// 拟合分辨率会随 <c>max-dim</c> 变化，源图坐标不会，所以它也天然不受分辨率调整影响。
/// </para>
/// </summary>
internal sealed class RegionInfo
{
    public string Name { get; set; } = "";

    /// <summary>subject | background | outline | detail | other。由 agent 给出，工具不推断语义。</summary>
    public string Kind { get; set; } = "other";

    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public string? Note { get; set; }

    /// <summary>视觉评审结论：ok | needs-work（T0-4 的 review 会写它）。</summary>
    public string? ReviewVerdict { get; set; }

    public string? ReviewNote { get; set; }

    /// <summary>对 §5.4 验收清单的逐项记录（自由文本，如"描边=ok,边界=needs-work"）。</summary>
    public string? ReviewChecklist { get; set; }

    public string? ReviewedAt { get; set; }

    /// <summary>图元变动后置真，提醒结论已过期（方案 §5.4）。</summary>
    public bool ReviewStale { get; set; }

    public string? CreatedAt { get; set; }

    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>区域类型的合法取值。</summary>
internal static class RegionKinds
{
    /// <summary>
    /// 区域类型。分两族：
    /// <list type="bullet">
    /// <item><b>资源类</b>（subject/background/outline/detail）——刻画"这块在图里承担什么角色"，
    /// 决定预算该往哪搬；</item>
    /// <item><b>语义类</b>（face/hair/eye/hand/body/clothes/accessory/prop/text/logo/shadow）——
    /// 刻画"这块画的是什么"，也就是 agent 看图后得到的判断（"这个坐标区域是人脸"）。
    /// 它本身不触发任何规则，但会被记进会话、显示在界面上，让人一眼看懂 AI 的意图。</item>
    /// </list>
    /// </summary>
    public static readonly string[] All =
    {
        "subject", "background", "outline", "detail",
        "face", "hair", "eye", "hand", "body", "clothes",
        "accessory", "prop", "text", "logo", "shadow",
        "other",
    };

    /// <summary>给 agent 看的可选值说明（分族，避免把两类混在一起读）。</summary>
    public const string Hint =
        "资源类: subject | background | outline | detail　"
        + "语义类: face | hair | eye | hand | body | clothes | accessory | prop | text | logo | shadow　"
        + "其他: other";

    public static bool IsValid(string? kind)
        => kind != null && All.Contains(kind, StringComparer.OrdinalIgnoreCase);

    public static string Normalize(string? kind)
        => IsValid(kind) ? kind!.ToLowerInvariant() : "other";
}

/// <summary>
/// 项目类型在 CLI 记号与 <see cref="GiaProjectType"/> 之间的换算。
/// CLI 记号与编辑器界面的用词一致（ui_control / asset_group）。
/// </summary>
internal static class ProjectTypeNames
{
    public const string UiControl = "ui_control";
    public const string AssetGroup = "asset_group";

    public static bool TryParse(string? text, out GiaProjectType type)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case UiControl:
            case "ui":
            case "uicontrol":
                type = GiaProjectType.UiControl;
                return true;

            case AssetGroup:
            case "asset":
            case "assetgroup":
                type = GiaProjectType.AssetGroup;
                return true;

            default:
                type = GiaProjectType.UiControl;
                return false;
        }
    }

    public static string ToCli(GiaProjectType type)
        => type == GiaProjectType.AssetGroup ? AssetGroup : UiControl;

    /// <summary>给人和 agent 看的说明文字，取自 Step1View 的界面文案。</summary>
    public static string Describe(GiaProjectType type) => type == GiaProjectType.AssetGroup
        ? "素材组 (Asset Group)"
        : "界面控件组 (UI Control Group)";
}

/// <summary>四个步骤的编号与名称。编号 1..4 与 MainViewModel.CurrentStep(0..3) 相差 1。</summary>
internal static class Steps
{
    public const int Setup = 1;
    public const int Image = 2;
    public const int Fitting = 3;
    public const int Export = 4;

    public const int Total = 4;

    /// <summary>机器可读的步骤名（对应设计文档 §3.1）。</summary>
    public static string Name(int step) => step switch
    {
        Setup => "setup",
        Image => "image",
        Fitting => "fitting",
        Export => "export",
        _ => "unknown",
    };

    /// <summary>界面上显示的步骤标题（取自 MainViewModel._stepNames）。</summary>
    public static string Title(int step) => step switch
    {
        Setup => "对象模式设置",
        Image => "添加图片",
        Fitting => "拟合",
        Export => "导出",
        _ => "未知",
    };
}
