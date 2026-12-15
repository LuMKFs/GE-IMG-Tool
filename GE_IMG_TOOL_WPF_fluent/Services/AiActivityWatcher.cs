using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace GE_IMG_Tool.Services;

/// <summary>活动流里的一条命令记录。</summary>
public sealed class AiCommandEntry
{
    /// <summary>cmd = 一条命令做完；progress = 拟合进行中的一次进度回报；roi = 一次框选。</summary>
    public string Ev { get; init; } = "cmd";

    public string Time { get; init; } = "";
    public string Command { get; init; } = "";
    public int Code { get; init; }
    public long Ms { get; init; }
    public string? Note { get; init; }

    // 进度专用（Ev == "progress"）
    public string? Phase { get; init; }
    public int Shapes { get; init; }
    public int Target { get; init; }
    public double ImprovePercent { get; init; }

    // 框选专用（Ev == "roi"），坐标是源图像素
    public string? State { get; init; }
    public string? Label { get; init; }
    public string? Kind { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }

    /// <summary>进度行的产生时刻，用于判断"还在推进"（见 LatestProgressUsable）。</summary>
    public DateTimeOffset At { get; init; }

    public bool IsError => Code != 0;

    /// <summary>界面上显示的一行：时刻 · 命令 · 耗时（· 备注）。</summary>
    public string Display
    {
        get
        {
            var head = string.IsNullOrEmpty(Time) ? Command : $"{Time}  {Command}";
            var tail = Ms > 0 ? $"{Ms} ms" : "";
            if (IsError) tail = string.IsNullOrEmpty(tail) ? $"失败({Code})" : $"{tail} · 失败({Code})";
            var note = string.IsNullOrWhiteSpace(Note) ? "" : $"  {Note}";
            return string.IsNullOrEmpty(tail) ? head + note : $"{head}{note}   {tail}";
        }
    }

    // ==================== 界面上"人话"的三件套 ====================
    // 原则：界面说"做了什么"，原始命令只放 ToolTip。
    // 之前直接把 "fit.refine --rounds 3" 加时间戳糊在 Consolas 里，用户读到的是语法，不是进度。

    /// <summary>命令名 → 用户看得懂的动词。</summary>
    public string Verb => AiCommandVerb.Translate(this);

    /// <summary>单行模式下右对齐的元信息（时刻 / 耗时 / 失败码）。</summary>
    public string Meta
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Time)) parts.Add(Time);
            if (Ms > 0) parts.Add($"{Ms} ms");
            if (IsError) parts.Add($"失败({Code})");
            return string.Join("  ", parts);
        }
    }

    /// <summary>时间线模式下行的第二行：结果摘要。</summary>
    public string Detail
    {
        get
        {
            if (Ev == "progress")
            {
                var count = Target > 0 ? $"{Shapes} / {Target} 个图元" : $"{Shapes} 个图元";
                return ImprovePercent > 0 ? $"{count} · 提升 {ImprovePercent:F1}%" : count;
            }

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Note)) parts.Add(Note!.Trim());
            if (Ms > 0) parts.Add($"{Ms} ms");
            if (IsError) parts.Add($"失败({Code})");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>悬停时显示原始命令（agent 要复制命令时仍然拿得到）。</summary>
    public string RawTooltip
    {
        get
        {
            var head = string.IsNullOrEmpty(Time) ? Command : $"{Time}  {Command}";
            return string.IsNullOrWhiteSpace(Note) ? head : $"{head}{Environment.NewLine}{Note}";
        }
    }
}

/// <summary>
/// 内部命令名 → 界面动词。
/// 查不到的（未来的新命令）原样显示，不会因为漏登记而变成空白。
/// </summary>
internal static class AiCommandVerb
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image.add"] = "载入图像",
        ["image.load"] = "载入图像",
        ["image.view"] = "查看图像",
        ["image.info"] = "读取图像信息",
        ["image.clear"] = "清空图像",
        ["roi.select"] = "框选区域",
        ["roi.clear"] = "取消框选",
        ["fit.start"] = "开始拟合",
        ["fit.refine"] = "高精度微调",
        ["fit.optimize"] = "优化拟合",
        ["fit.step"] = "拟合迭代",
        ["fit.status"] = "查询拟合状态",
        ["fit.shapes"] = "设定目标图元数",
        ["fit.mode"] = "切换拟合模式",
        ["fit.pause"] = "暂停拟合",
        ["fit.resume"] = "继续拟合",
        ["fit.undo"] = "撤销图元",
        ["fit.redo"] = "重做图元",
        ["fit.clear"] = "清空图元",
        ["export.dataset"] = "导出数据集",
        ["export.lua"] = "导出 Lua 数据集",
        ["export.gia"] = "导出 GIA",
        ["export.image"] = "导出图片",
        ["export.validate"] = "校验导出结果",
        ["session.new"] = "新建会话",
        ["session.show"] = "查看会话",
        ["session.list"] = "列出会话",
        ["session.reset"] = "重置会话",
        ["session.delete"] = "删除会话",
        ["gui.open"] = "打开界面",
        ["advanced.set"] = "调整拟合参数",
        ["advanced.get"] = "读取拟合参数",
        ["advanced.list"] = "列出拟合参数",
        ["region.add"] = "登记区域",
        ["region.fit"] = "区域拟合",
        ["region.optimize"] = "区域优化",
        ["region.clear"] = "清空区域",
        ["region.report"] = "区域报告",
        ["inspect"] = "目视比对",
        ["review.set"] = "记录人工结论",
        ["help"] = "查询帮助",
        ["status"] = "查询状态",
        ["info"] = "查询能力",
        ["show"] = "查看当前设置",
        ["next"] = "进入下一步",
        ["back"] = "返回上一步",
        ["ai.begin"] = "AI 接管",
        ["ai.end"] = "AI 交还控制",
    };

    public static string Translate(AiCommandEntry e)
    {
        if (e.Ev == "progress")
            return string.IsNullOrWhiteSpace(e.Phase) ? "拟合进行中" : $"拟合进行中 · {e.Phase}";

        if (e.Ev == "roi")
        {
            return e.State switch
            {
                "select" => "框选区域",
                "clear" => "取消框选",
                _ => "区域操作",
            };
        }

        if (!string.IsNullOrWhiteSpace(e.Command) && Map.TryGetValue(e.Command, out var verb)) return verb;
        return string.IsNullOrWhiteSpace(e.Command) ? "（未知操作）" : e.Command;
    }
}

/// <summary>AI 正在处理的一块区域（框选可视化用）。坐标是源图像素。</summary>
public sealed class AiRoiInfo
{
    /// <summary>select = 刚登记 / active = 正在这块区域上拟合 / clear = 撤销。</summary>
    public string State { get; init; } = "select";

    public string? Label { get; init; }
    public string? Kind { get; init; }
    public string Command { get; init; } = "";

    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>记录这条框选的时刻，以及当时的源图尺寸（用于判断坐标是否还对得上当前显示的图）。</summary>
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }

    public DateTimeOffset At { get; init; }

    public bool Matches(int imageWidth, int imageHeight)
        => ImageWidth <= 0 || ImageHeight <= 0
           || (ImageWidth == imageWidth && ImageHeight == imageHeight);

    /// <summary>界面上显示的一行摘要。</summary>
    public string Display
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(Label) ? "区域" : Label!;
            var kind = string.IsNullOrWhiteSpace(Kind) ? "" : $"（{Kind}）";
            return $"{name}{kind}  {X},{Y}  {Width}×{Height}";
        }
    }
}

/// <summary>
/// 监视 <c>ai/</c> 目录，回答"现在是否有 AI 在操作、最近发了哪些命令"。
/// 设计依据见方案 §11.8。
/// </summary>
/// <remarks>
/// <para>
/// 判定规则（与 <c>ai.status</c> 的自述一致）：
/// <list type="number">
/// <item><c>active.json</c> 存在且 active=true → 显示（正常路径，确定性）；</item>
/// <item>active.json 存在且 active=false → 隐藏（<c>ai.end</c> 要立刻生效）；</item>
/// <item>active.json 不存在但心跳很新 → 仍显示（兜底：agent 忘了 begin）；</item>
/// <item>心跳超过宽限期 → 隐藏（兜底：agent 崩了，不能把用户永久锁在界面外）。</item>
/// </list>
/// </para>
/// <para>
/// 刷新用**定时轮询 + 变更检测**，不用 FileSystemWatcher 事件直接驱动：
/// watcher 的事件在线程池线程上，直接改 UI 要处处封送；而且单靠事件会漏掉
/// "文件没变但心跳已超时"这种情况。代价是轮询，所以先用文件时间/长度做变更检测，没事就不解析。
/// </para>
/// </remarks>
public sealed class AiActivityWatcher : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly List<AiCommandEntry> _commands = new();

    private DateTime _lastActivityWrite = DateTime.MinValue;
    private long _lastActivityLength = -1;
    private DateTime _lastHeartbeatWrite = DateTime.MinValue;
    private bool _lastActiveFileExists;
    private DateTime _lastActiveFileWrite = DateTime.MinValue;
    private DateTime _lastLiveFileWrite = DateTime.MinValue;
    private DateTime _lastRefreshUtc = DateTime.MinValue;

    /// <summary>状态或命令列表有变化时触发（已在 UI 线程上）。</summary>
    public event Action? Changed;

    public bool IsActive { get; private set; }

    public string? ActiveNote { get; private set; }

    /// <summary>判定来源：explicit（显式 begin）/ heartbeat（兜底）/ ended / none。</summary>
    public string Source { get; private set; } = "none";

    public IReadOnlyList<AiCommandEntry> Commands => _commands;

    /// <summary>最近一次拟合进度；超过 <see cref="ProgressFreshSeconds"/> 没更新就视为已结束（null）。</summary>
    public AiCommandEntry? LatestProgress { get; private set; }

    /// <summary>
    /// 最近一次框选；界面在右侧画布上把它画成矩形。
    /// <c>state=clear</c>、AI 已收工、或记录太旧时为 null。
    /// </summary>
    public AiRoiInfo? LatestRoi { get; private set; }

    /// <summary>AI 会话的目录与两张图（源图 / 实时结果图），来自 active.json。</summary>
    public string? SessionDir { get; private set; }

    public string? SessionSourcePng { get; private set; }

    public string? SessionResultPng { get; private set; }

    /// <summary>结果图的边缘补齐宽度（来自 result.json；读不到就是 0）。</summary>
    public int ResultPad { get; private set; }

    /// <summary>进度视为"仍在推进"的时间窗（秒）。进度每 250ms 一条，所以这个窗足够宽。</summary>
    private const int ProgressFreshSeconds = 8;

    /// <summary>框选视为仍然有效的上限（秒）。AI 长期开着时，太旧的框不再显示。</summary>
    private const int RoiFreshSeconds = 900;

    /// <summary>没有文件变化时的兜底重算间隔（秒），用于让进度条能自然过期退场。</summary>
    private const int IdleRecheckSeconds = 3;

    public AiActivityWatcher()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        _timer.Tick += (_, _) => RefreshIfChanged();
    }

    public void Start()
    {
        Refresh();      // 先来一次，界面一打开就与真实状态一致
        _timer.Start();
    }

    /// <summary>立刻重算一次（界面上点了「接管」后不想等下一拍轮询）。</summary>
    public void RefreshNow() => Refresh();

    private void RefreshIfChanged()
    {
        bool changed = false;

        try
        {
            // 活动流：看时间与长度，任一变化才重新解析
            var act = new FileInfo(AiPaths.ActivityFile);
            if (act.Exists && (act.LastWriteTimeUtc != _lastActivityWrite || act.Length != _lastActivityLength))
            {
                _lastActivityWrite = act.LastWriteTimeUtc;
                _lastActivityLength = act.Length;
                changed = true;
            }

            var hb = new FileInfo(AiPaths.HeartbeatFile);
            if (hb.Exists && hb.LastWriteTimeUtc != _lastHeartbeatWrite)
            {
                _lastHeartbeatWrite = hb.LastWriteTimeUtc;
                changed = true;
            }

            var af = new FileInfo(AiPaths.ActiveFile);
            if (af.Exists != _lastActiveFileExists ||
                (af.Exists && af.LastWriteTimeUtc != _lastActiveFileWrite))
            {
                _lastActiveFileExists = af.Exists;
                _lastActiveFileWrite = af.Exists ? af.LastWriteTimeUtc : DateTime.MinValue;
                changed = true;
            }

            // 实时会话指针：每条命令都会刷新它（AI 换了会话、刚 image add、结果图换位置都在这）
            var lf = new FileInfo(AiPaths.LiveFile);
            if (lf.Exists && lf.LastWriteTimeUtc != _lastLiveFileWrite)
            {
                _lastLiveFileWrite = lf.LastWriteTimeUtc;
                changed = true;
            }

            // 心跳到期也要重算（否则"文件没变"就永远不会退场）
            if (!changed && IsActive && HeartbeatAge() > AiPaths.GraceSeconds) changed = true;

            // 进度/框选有"过期"语义：文件没变也得隔一会儿重算一次，
            // 否则一次拟合结束后进度条会永远停在最后一帧。
            if (!changed && (LatestProgress != null || IsActive)
                && (DateTime.UtcNow - _lastRefreshUtc).TotalSeconds >= IdleRecheckSeconds)
                changed = true;
        }
        catch
        {
            // 文件正被命令台写入时可能短暂拿不到；下一拍再试
            return;
        }

        if (changed) Refresh();
    }

    private void Refresh()
    {
        _lastRefreshUtc = DateTime.UtcNow;
        var (explicitActive, note, sessionDir, sourcePng, resultPng) = ReadActiveFile();

        // 实时指针优先：它由**每条命令**刷新，代表"此刻 AI 在处理哪张图"。
        // active.json 只是 ai.begin 那一刻的快照（那时通常还没 image add，source_png 是 null）。
        var (liveDir, liveSource, liveResult) = ReadLiveFile();
        if (liveDir != null) sessionDir = liveDir;
        if (liveSource != null) sourcePng = liveSource;
        if (liveResult != null) resultPng = liveResult;

        double heartbeatAge = HeartbeatAge();

        bool active;
        string source;

        if (explicitActive.HasValue)
        {
            active = explicitActive.Value;
            source = active ? "explicit" : "ended";
        }
        else if (heartbeatAge <= AiPaths.GraceSeconds)
        {
            active = true;
            source = "heartbeat";
        }
        else
        {
            active = false;
            source = "none";
        }

        LoadCommands();

        IsActive = active;
        Source = source;
        ActiveNote = note;

        // 路径不在这里做存在性过滤：结果图是**拟合过程中才出现**的，
        // 界面要靠这个路径去"等它出现"（按修改时间重载），过滤掉就永远等不到了。
        // 真读不到图时 TryLoadImage 自己会返回 null。
        SessionDir = sessionDir;
        SessionSourcePng = sourcePng;
        SessionResultPng = resultPng;
        ResultPad = resultPng != null
            ? ReadResultPad(Path.Combine(Path.GetDirectoryName(resultPng)!, AiPaths.SessionResultMetaName))
            : 0;

        // 框选只在"AI 正在操作"期间显示；收工了就把框收掉，免得留下一个无主的矩形
        if (!active) LatestRoi = null;

        // Refresh 只在"确有变化"或首次启动时被调用，所以这里直接通知即可
        Changed?.Invoke();
    }

    private (bool? Active, string? Note, string? SessionDir, string? SourcePng, string? ResultPng) ReadActiveFile()
    {
        try
        {
            if (!File.Exists(AiPaths.ActiveFile)) return (null, null, null, null, null);

            using var doc = JsonDocument.Parse(File.ReadAllText(AiPaths.ActiveFile));
            var root = doc.RootElement;

            bool? active = root.TryGetProperty("active", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? a.GetBoolean()
                : null;

            string? note = root.TryGetProperty("note", out var n) ? n.GetString() : null;
            string? dir = root.TryGetProperty("session_dir", out var d) ? d.GetString() : null;
            string? src = root.TryGetProperty("source_png", out var sp) ? sp.GetString() : null;
            string? res = root.TryGetProperty("result_png", out var rp) ? rp.GetString() : null;

            return (active, note, dir, src, res);
        }
        catch
        {
            return (null, null, null, null, null);
        }
    }

    /// <summary>
    /// 读实时会话指针（<c>live.json</c>，每条命令刷新一次）：会话目录 / 源图 / 实时结果图。
    /// 读不到或坏掉都返回 null，让调用方回落到 active.json 的值。
    /// </summary>
    private static (string? Dir, string? Source, string? Result) ReadLiveFile()
    {
        try
        {
            if (!File.Exists(AiPaths.LiveFile)) return (null, null, null);

            // 共享读：命令台正在"写临时文件再替换"，撞上也只影响这一拍
            using var fs = new FileStream(AiPaths.LiveFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;

            string? dir = root.TryGetProperty("session_dir", out var d) ? d.GetString() : null;
            string? src = root.TryGetProperty("source_png", out var sp) ? sp.GetString() : null;
            string? res = root.TryGetProperty("result_png", out var rp) ? rp.GetString() : null;
            return (dir, src, res);
        }
        catch
        {
            return (null, null, null);
        }
    }

    /// <summary>读 result.json 里的 pad；文件不在/坏掉都按 0 处理（画面略偏但不崩）。</summary>
    private static int ReadResultPad(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return 0;
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            return doc.RootElement.TryGetProperty("pad", out var p) && p.TryGetInt32(out var v) ? v : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static double HeartbeatAge()
    {
        try
        {
            if (!File.Exists(AiPaths.HeartbeatFile)) return double.MaxValue;
            return (DateTime.Now - File.GetLastWriteTime(AiPaths.HeartbeatFile)).TotalSeconds;
        }
        catch
        {
            return double.MaxValue;
        }
    }

    /// <summary>只读活动流尾部若干行；容忍半行（命令台正在追加）。</summary>
    private void LoadCommands()
    {
        _commands.Clear();

        try
        {
            if (!File.Exists(AiPaths.ActivityFile)) return;

            var lines = ReadTailLines(AiPaths.ActivityFile, AiPaths.MaxLinesToRead);
            var parsed = new List<AiCommandEntry>();

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var entry = ParseLine(line);
                if (entry != null) parsed.Add(entry);
            }

            // 命令流只显示"命令"记录；进度与框选行单独拎出来用，
            // 否则一次拟合会往列表里灌几十行，把命令流冲掉。
            var latestProgress = parsed.LastOrDefault(e => e.Ev == "progress");
            LatestProgress = latestProgress != null
                             && (DateTimeOffset.Now - latestProgress.At).TotalSeconds <= ProgressFreshSeconds
                ? latestProgress : null;

            var latestRoi = parsed.LastOrDefault(e => e.Ev == "roi");
            if (latestRoi != null)
            {
                bool usable = !string.Equals(latestRoi.State, "clear", StringComparison.OrdinalIgnoreCase)
                              && (DateTimeOffset.Now - latestRoi.At).TotalSeconds <= RoiFreshSeconds;
                LatestRoi = usable
                    ? new AiRoiInfo
                    {
                        State = latestRoi.State ?? "select",
                        Label = latestRoi.Label,
                        Kind = latestRoi.Kind,
                        Command = latestRoi.Command,
                        X = latestRoi.X,
                        Y = latestRoi.Y,
                        Width = latestRoi.Width,
                        Height = latestRoi.Height,
                        ImageWidth = latestRoi.ImageWidth,
                        ImageHeight = latestRoi.ImageHeight,
                        At = latestRoi.At,
                    }
                    : null;
            }
            else
            {
                LatestRoi = null;
            }

            var commandLines = parsed.Where(e => e.Ev is not ("progress" or "roi")).ToList();
            commandLines.Reverse();
            _commands.AddRange(commandLines.Take(AiPaths.MaxCommandsShown));
        }
        catch
        {
            // 列表读不到就空着，不影响覆盖层本身的显示
        }
    }

    private static AiCommandEntry? ParseLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            var at = root.TryGetProperty("at", out var a) ? a.GetString() : null;
            string time = "";
            var atParsed = DateTimeOffset.MinValue;
            if (DateTimeOffset.TryParse(at, out var dto)) { time = dto.ToString("HH:mm:ss"); atParsed = dto; }

            return new AiCommandEntry
            {
                Ev = root.TryGetProperty("ev", out var ev) ? ev.GetString() ?? "cmd" : "cmd",
                At = atParsed,
                Phase = root.TryGetProperty("phase", out var ph) ? ph.GetString() : null,
                Shapes = root.TryGetProperty("shapes", out var sh) && sh.TryGetInt32(out var shv) ? shv : 0,
                Target = root.TryGetProperty("target", out var tg) && tg.TryGetInt32(out var tgv) ? tgv : 0,
                ImprovePercent = root.TryGetProperty("improve_percent", out var ipv) && ipv.TryGetDouble(out var ipd) ? ipd : 0,
                State = root.TryGetProperty("state", out var st) ? st.GetString() : null,
                Label = root.TryGetProperty("label", out var lb) ? lb.GetString() : null,
                Kind = root.TryGetProperty("kind", out var kd) ? kd.GetString() : null,
                X = IntOf(root, "x"),
                Y = IntOf(root, "y"),
                Width = IntOf(root, "w"),
                Height = IntOf(root, "h"),
                ImageWidth = IntOf(root, "img_w"),
                ImageHeight = IntOf(root, "img_h"),
                Time = time,
                Command = root.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "",
                // 命令台用 code 表示退出码；活动流里失败也要能看出来
                Code = root.TryGetProperty("code", out var code) && code.TryGetInt32(out var cv) ? cv : 0,
                Ms = root.TryGetProperty("ms", out var ms) && ms.TryGetInt64(out var mv) ? mv : 0,
                Note = root.TryGetProperty("note", out var n) ? n.GetString() : null,
            };
        }
        catch
        {
            return null;   // 半行/坏行直接跳过
        }
    }

    private static int IntOf(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static List<string> ReadTailLines(string path, int maxLines)
    {
        // 活动流是追加写的，用共享读打开避免与写入冲突
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);

        var buffer = new Queue<string>(maxLines);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            buffer.Enqueue(line);
            if (buffer.Count > maxLines) buffer.Dequeue();
        }
        return buffer.ToList();
    }

    /// <summary>界面上的「停止 AI / 接管」：写 active=false，覆盖层立刻退场。</summary>
    public static bool RequestStop()
    {
        try
        {
            Directory.CreateDirectory(AiPaths.RootDir);
            File.WriteAllText(AiPaths.ActiveFile,
                $"{{\n  \"active\": false,\n  \"ended_at\": \"{DateTimeOffset.Now:O}\",\n  \"ended_by\": \"gui\"\n}}\n");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
    }
}
