using System.IO;
namespace GE_IMG_Tool.Services;

/// <summary>
/// AI 活动目录的路径契约。
/// </summary>
/// <remarks>
/// 这是**命令台与图形界面之间唯一的共享约定**：命令台往里写，界面读它决定是否显示
/// 「AI 操作中」覆盖层。两边必须用同一份定义——各算各的路径迟早会漂移
/// （方案 §11.8）。
/// </remarks>
public static class AiPaths
{
    /// <summary>活动目录：<c>%LocalAppData%\GE_IMG_Tool\ai\</c></summary>
    public static string RootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GE_IMG_Tool", "ai");

    /// <summary>活动流：每行一条命令记录（jsonl）。</summary>
    public static string ActivityFile { get; } = Path.Combine(RootDir, "activity.jsonl");

    /// <summary>心跳：每次命令调用刷新它，用于"agent 崩溃"时的兜底退场。</summary>
    public static string HeartbeatFile { get; } = Path.Combine(RootDir, "heartbeat");

    /// <summary>显式开合标记：<c>ai.begin</c> 写 active=true，<c>ai.end</c> 写 active=false。</summary>
    public static string ActiveFile { get; } = Path.Combine(RootDir, "active.json");

    /// <summary>
    /// 实时会话指针：**每条命令**都刷新它，内容是"此刻这个会话的目录、源图、实时结果图"。
    /// </summary>
    /// <remarks>
    /// 为什么要单独一个文件：<c>active.json</c> 只在 <c>ai.begin</c> 那一刻写一次，
    /// 而 <c>ai.begin</c> 按约定发生在**动手之前**——那时会话里往往还没有源图，
    /// 于是 <c>source_png</c> 永远是 null，界面右侧就一直看不到 AI 到底在处理哪张图
    /// （"AI 正在努力中"覆盖层亮着、进度在涨，画面却停在别的图上）。
    /// 这个文件跟着心跳一起刷，最新一次命令里会话长什么样就写什么样，界面跟着它走。
    /// </remarks>
    public static string LiveFile { get; } = Path.Combine(RootDir, "live.json");

    /// <summary>实时结果图与它的元数据在会话目录里的文件名（<c>live.json</c> 只存路径）。</summary>
    public const string ResultFileName = SessionResultFileName;

    /// <summary>
    /// AI 会话目录里的实时结果图与它的元数据。
    /// </summary>
    /// <remarks>
    /// 元数据里带 <c>pad</c>（边缘感知补出来的边框宽度）与源图尺寸：
    /// 界面把结果图摆到画面里、并把框选坐标换算到图上时都需要它，
    /// 而这两件事只靠图片本身推不出来。
    /// </remarks>
    public const string SessionResultFileName = "result.png";

    public const string SessionResultMetaName = "result.json";

    /// <summary>心跳宽限期（秒）。超过它且没有显式标记时，覆盖层退场。</summary>
    public const int GraceSeconds = 60;

    /// <summary>界面上最多显示多少条命令。</summary>
    public const int MaxCommandsShown = 30;

    /// <summary>读取时最多往回看多少行（比显示上限多留一些余量）。</summary>
    public const int MaxLinesToRead = 200;

    /// <summary>活动流超过该大小就轮转，只保留最后若干行。</summary>
    public const long RotateThresholdBytes = 1024 * 1024;

    /// <summary>轮转后保留的行数。</summary>
    public const int RotateKeepLines = 500;
}
