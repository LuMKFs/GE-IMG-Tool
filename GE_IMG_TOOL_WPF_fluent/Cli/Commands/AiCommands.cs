using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>ai.begin</c> / <c>ai.end</c> / <c>ai.status</c> / <c>gui.open</c>：
/// 让"AI 正在操作"这件事在界面上可见（方案 §11.8）。
/// </summary>
/// <remarks>
/// 触发信号是**显式开合 + 心跳兜底**：
/// <list type="bullet">
/// <item><c>ai.begin</c> 写 <c>active.json</c>（active=true）；<c>ai.end</c> 写 active=false。</item>
/// <item>每条命令都会刷新心跳；界面上当 active.json 不存在但心跳很新时也显示覆盖层，
/// 避免 agent 忘了 begin/end 就完全看不见（宽限期后自动退场，不会把用户永久锁住）。</item>
/// </list>
/// </remarks>
internal static class AiCommands
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static string ActiveFile => Services.AiPaths.ActiveFile;

    public static object? Begin(CliContext c)
    {
        c.EnsureNoExtraArgs();
        var note = c.Invocation.Opt("note");

        // 带上会话目录与源图：界面靠这两个路径把 AI 正在处理的那张图显示到右侧预览上。
        // 否则覆盖层只能说"有 AI 在操作"，但人看不到它到底在拟合什么（方案 §11.8）。
        // 注意：这两个字段只是**兜底**——真正跟的是每条命令刷新的 live.json（见 AiActivity.RecordLive），
        // 因为 begin 按约定发生在动手之前，那时会话里通常还没有源图。
        var sessionDir = c.Store.DirOf(c.Session.Name);
        var sourcePng = c.Store.SourceFileOf(c.Session.Name);
        bool hasSource = File.Exists(sourcePng);

        var payload = new Dictionary<string, object?>
        {
            ["active"] = true,
            ["pid"] = Environment.ProcessId,
            ["session"] = c.Session.Name,
            ["session_dir"] = sessionDir,
            ["source_png"] = hasSource ? sourcePng : null,
            // 没有源图就没有"结果"可言：会话目录里可能还躺着上一张图的 result.png，
            // 照直写过去，界面会在 begin 与 image add 之间挂出一张莫名其妙的拟合图。
            ["result_png"] = hasSource ? Path.Combine(sessionDir, Services.AiPaths.SessionResultFileName) : null,
            ["started_at"] = DateTimeOffset.Now.ToString("O"),
            ["note"] = note,
        };

        WriteActive(payload);
        AiActivity.TouchHeartbeat();

        return new Dictionary<string, object?>
        {
            ["active"] = true,
            ["session"] = c.Session.Name,
            ["note"] = note,
            ["active_file"] = ActiveFile,
            ["note_for_human"] = "界面左侧应出现「AI 操作中」覆盖层与实时命令流，"
                                 + "右侧预览会切到本会话的图，框选与拟合进度就地显示",
            ["remember"] = "收工时记得 ai.end，否则覆盖层要等心跳宽限（默认 60 秒）才自动退场",
        };
    }

    public static object? End(CliContext c)
    {
        c.EnsureNoExtraArgs();

        // 保留文件、置 active=false：显式结束要"立刻生效"，不能靠心跳过期来退场
        WriteActive(new Dictionary<string, object?>
        {
            ["active"] = false,
            ["pid"] = Environment.ProcessId,
            ["session"] = c.Session.Name,
            ["ended_at"] = DateTimeOffset.Now.ToString("O"),
        });

        return new Dictionary<string, object?>
        {
            ["active"] = false,
            ["active_file"] = ActiveFile,
        };
    }

    public static object? Status(CliContext c)
    {
        c.EnsureNoExtraArgs();

        bool? explicitActive = null;
        string? since = null;
        string? note = null;

        try
        {
            if (File.Exists(ActiveFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ActiveFile));
                var root = doc.RootElement;
                if (root.TryGetProperty("active", out var a)) explicitActive = a.GetBoolean();
                if (root.TryGetProperty("started_at", out var s)) since = s.GetString();
                if (root.TryGetProperty("note", out var n)) note = n.GetString();
            }
        }
        catch
        {
            // 文件坏了就当没有；覆盖层那边也是同样的容错
        }

        double? heartbeatAge = null;
        try
        {
            if (File.Exists(AiActivity.HeartbeatFile))
            {
                var age = DateTimeOffset.Now - File.GetLastWriteTime(AiActivity.HeartbeatFile);
                heartbeatAge = Math.Round(Math.Max(0, age.TotalSeconds), 1);
            }
        }
        catch
        {
            // 同上
        }

        string source = explicitActive switch
        {
            true => "explicit",
            false => "ended",
            null => "none",
        };

        return new Dictionary<string, object?>
        {
            ["active"] = explicitActive == true,
            ["source"] = source,
            ["since"] = since,
            ["note"] = note,
            ["heartbeat_age_seconds"] = heartbeatAge,
            ["active_file"] = ActiveFile,
            ["activity_file"] = AiActivity.ActivityFile,
            ["live_file"] = AiActivity.LiveFilePath,
            ["grace_seconds"] = 60,
            ["how_interface_decides"] =
                "active.json 存在且 active=true → 显示；active=false → 隐藏（ai.end/「停止 AI」立刻生效）；"
                + "active.json 不存在时，心跳 < 宽限期也显示（兜底 agent 忘了 begin 的情况）",
            ["how_preview_follows"] =
                "右侧预览显示哪张图，看 live.json（每条命令刷新）：里面的 session_dir / source_png / "
                + "result_png 就是本次命令处理的那个会话。所以**不需要**按顺序先 begin 再 image add，"
                + "加了图之后界面自己就会切过去；source_png 为 null 说明这个会话还没有源图",
        };
    }

    /// <summary><c>gui.open</c>：把图形界面拉起来，便于人旁观 AI 在做什么。</summary>
    public static object? OpenGui(CliContext c)
    {
        c.EnsureNoExtraArgs();

        if (!VisibleWindow.TryStartGui(out var error))
            throw new CliFailureException(ExitCode.Failed, $"打开界面失败: {error}");

        return new Dictionary<string, object?>
        {
            ["exe"] = Environment.ProcessPath,
            ["note"] = "已请求启动图形界面；界面会自行读取 ai/ 目录判断是否显示「AI 操作中」覆盖层",
        };
    }

    private static void WriteActive(Dictionary<string, object?> payload)
    {
        try
        {
            Directory.CreateDirectory(AiActivity.RootDir);
            File.WriteAllText(ActiveFile, JsonSerializer.Serialize(payload, JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            // 与活动流不同，这里是命令的主要作用，写不进去必须让调用方知道
            throw new CliFailureException(ExitCode.Failed, $"写入 {ActiveFile} 失败: {ex.Message}");
        }
    }
}
