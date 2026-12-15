using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// AI 活动流：每次命令调用追加一行 jsonl，并刷新心跳。
/// 这是界面上「AI 操作中」覆盖层的数据源（设计见方案 §11.8）。
/// </summary>
/// <remarks>
/// 所有写盘失败一律静默——活动流是给界面看的辅助信息，
/// <b>绝不能因为它写不进去就让命令失败</b>。这与会话状态的处理正好相反。
/// </remarks>
internal static class AiActivity
{
    private const long RotateThresholdBytes = Services.AiPaths.RotateThresholdBytes;
    private const int RotateKeepLines = Services.AiPaths.RotateKeepLines;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 路径与阈值统一放在 Services/AiPaths.cs —— 界面读的是同一份约定，不能各算各的
    public static string RootDir => Services.AiPaths.RootDir;

    public static string ActivityFile => Services.AiPaths.ActivityFile;

    public static string HeartbeatFile => Services.AiPaths.HeartbeatFile;

    public static string LiveFilePath => Services.AiPaths.LiveFile;

    /// <summary>记录一次命令调用，并刷新心跳。永不抛异常。</summary>
    public static void Record(string command, int step, int code, long elapsedMs, string? session, string? note)
    {
        try
        {
            Directory.CreateDirectory(RootDir);

            var record = new Dictionary<string, object?>
            {
                ["ev"] = "cmd",
                ["at"] = DateTimeOffset.Now.ToString("O"),
                ["cmd"] = command,
                ["step"] = step,
                ["code"] = code,
                ["ms"] = elapsedMs,
                ["session"] = session,
                ["note"] = note,
            };

            RotateIfNeeded();
            File.AppendAllText(ActivityFile, JsonSerializer.Serialize(record, JsonOptions) + "\n",
                new UTF8Encoding(false));

            TouchHeartbeat();
        }
        catch
        {
            // 有意静默
        }
    }

    /// <summary>
    /// 记录一条**进行中**的进度（拟合跑到多少图元、当前误差）。
    /// 与 <see cref="Record"/> 分开是因为：命令记录是"一步做完记一条"，
    /// 而拟合要跑几十秒，界面上需要看到它**正在推进**（方案 §11.8 的"AI 操作步骤可视化"）。
    /// 同样永不抛异常，写不进去不能影响拟合。
    /// </summary>
    public static void RecordProgress(string command, string phase, int shapes, int target,
        double improvePercent, long elapsedMs, string? note = null)
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var record = new Dictionary<string, object?>
            {
                ["ev"] = "progress",
                ["at"] = DateTimeOffset.Now.ToString("O"),
                ["cmd"] = command,
                ["phase"] = phase,
                ["shapes"] = shapes,
                ["target"] = target,
                ["improve_percent"] = Math.Round(improvePercent, 2),
                ["elapsed_ms"] = elapsedMs,
                ["note"] = note,
            };
            RotateIfNeeded();
            File.AppendAllText(ActivityFile, JsonSerializer.Serialize(record, JsonOptions) + "\n",
                new UTF8Encoding(false));
            TouchHeartbeat();
        }
        catch
        {
            // 有意静默
        }
    }

    /// <summary>
    /// 记录一次**框选**：agent 划定了（或正在处理、或撤销了）某个区域。
    /// </summary>
    /// <remarks>
    /// 界面右侧画布把它画成真实的矩形——这是"AI 操作步骤可视化"里
    /// 与拟合进度并列的另一半（用户原话：包括框选和拟合的进度）。
    /// 坐标一律是**源图像素**，与 <c>region *</c> 命令的坐标同一套；
    /// 界面拿它和会话源图对齐，所以这里必须带上 <c>img_w/img_h</c> 便于校验。
    /// </remarks>
    /// <param name="state">
    /// <c>select</c> = 刚登记（界面播放一次框选动画）；
    /// <c>active</c> = 正在对这块区域做拟合/优化；
    /// <c>clear</c> = 撤销/清除（界面把框去掉）。
    /// </param>
    public static void RecordRoi(string command, string? label, string state,
        int x, int y, int w, int h, int imgW, int imgH, string? kind = null)
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var record = new Dictionary<string, object?>
            {
                ["ev"] = "roi",
                ["at"] = DateTimeOffset.Now.ToString("O"),
                ["cmd"] = command,
                ["label"] = label,
                ["kind"] = kind,
                ["state"] = state,
                ["x"] = x,
                ["y"] = y,
                ["w"] = w,
                ["h"] = h,
                ["img_w"] = imgW,
                ["img_h"] = imgH,
            };
            RotateIfNeeded();
            File.AppendAllText(ActivityFile, JsonSerializer.Serialize(record, JsonOptions) + "\n",
                new UTF8Encoding(false));
            TouchHeartbeat();
        }
        catch
        {
            // 有意静默
        }
    }

    /// <summary>
    /// 刷新「实时会话指针」（<c>live.json</c>）：这次命令处理的会话目录、源图、实时结果图。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与心跳同一节奏（每条命令都写），界面据此把右侧预览切到 AI 正在处理的那张图。
    /// 只写 <c>ai.begin</c> 是不够的：begin 按约定发生在动手之前，那一刻会话里还没有源图，
    /// 于是界面永远拿不到 <c>source_png</c>——表现为"覆盖层亮着、进度在涨，但画面是别的图"。
    /// </para>
    /// <para>
    /// 与活动流一样永不抛异常：它只是给界面看的，写不进去不能影响命令结果。
    /// </para>
    /// </remarks>
    public static void RecordLive(string command, string? session, int step, string? sessionDir,
        string? sourcePng, string? resultPng)
    {
        try
        {
            if (string.IsNullOrEmpty(sessionDir)) return;
            if (sourcePng == null || !File.Exists(sourcePng)) return;   // 还没有源图就没有可显示的东西

            Directory.CreateDirectory(RootDir);

            var record = new Dictionary<string, object?>
            {
                ["session"] = session,
                ["cmd"] = command,
                ["step"] = step,
                ["session_dir"] = sessionDir,
                ["source_png"] = sourcePng,
                ["result_png"] = resultPng,
                ["at"] = DateTimeOffset.Now.ToString("O"),
            };

            // 先写临时文件再替换：界面随时可能在读，半个 json 会让它这一拍解析失败
            var tmp = LiveFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions), new UTF8Encoding(false));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, LiveFilePath, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(20);
                }
            }
        }
        catch
        {
            // 有意静默
        }
    }

    /// <summary>刷新心跳时间戳。界面上用它判断"AI 是否还在干活"（宽限期内不隐藏覆盖层）。</summary>
    public static void TouchHeartbeat()
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(HeartbeatFile,
                $"{Environment.ProcessId}\n{DateTimeOffset.Now:O}\n", new UTF8Encoding(false));
        }
        catch
        {
            // 有意静默
        }
    }

    /// <summary>超过阈值时只保留最后若干行，避免文件无限增长。</summary>
    private static void RotateIfNeeded()
    {
        var info = new FileInfo(ActivityFile);
        if (!info.Exists || info.Length < RotateThresholdBytes) return;

        var lines = File.ReadAllLines(ActivityFile);
        var tail = lines.Length > RotateKeepLines ? lines[^RotateKeepLines..] : lines;
        File.WriteAllLines(ActivityFile, tail, new UTF8Encoding(false));
    }
}
