using System.IO;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>fit-sweep</c>：批量扫描"图元数 → 观感"的关系，产出可判读的对照图与数据表。
/// </summary>
/// <remarks>
/// <para>
/// 这是**标定工具**，不是普通用户的操作步骤——界面上没有对应按钮，也不参与四步向导，
/// 所以它是 <c>SessionFree</c> 的：自己建临时会话，不碰用户的会话。
/// </para>
/// <para>
/// 存在的理由（方案 §9.9）："先拟合到多少才算够"这个阈值必须**拿一批图铺出来**，
/// 而且判据是**看拼版图**，不是看 rmse 曲线。所以本命令的主要产物是
/// <c>sheets/&lt;图名&gt;.png</c>——每张图一行，横向是"源图 | N=100 | N=200 | …"，
/// 一眼就能看出结构在哪一档立住。
/// </para>
/// <para>
/// 每个 <c>(图, N)</c> 都用**全新会话从零拟合**，不做增量续跑：只为可比性——
/// 增量续跑会混入上一档的阶段分布，不同 N 之间就不可比了。
/// </para>
/// </remarks>
internal static class SweepCommand
{
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

    public static object? Run(CliContext c)
    {
        var corpus = c.Invocation.Opt("corpus")
            ?? throw CliFailureException.Usage("缺少 --corpus <图目录>（或单个图片文件）",
                "用法见: help fit-sweep");
        var outRoot = c.Invocation.Opt("out")
            ?? throw CliFailureException.Usage("缺少 --out <结果目录>", "用法见: help fit-sweep");
        c.EnsureNoExtraArgs();

        var corpusPath = Path.GetFullPath(corpus);
        var files = ResolveCorpus(corpusPath);
        if (files.Count == 0)
            throw CliFailureException.Usage($"语料目录里没有图片: {corpusPath}");

        if (c.Invocation.Opt("limit") is string limitRaw)
        {
            if (!int.TryParse(limitRaw, out var limit) || limit <= 0)
                throw CliFailureException.Usage($"--limit 需要正整数，收到: {limitRaw}");
            files = files.Take(limit).ToList();
        }

        var ladder = ParseLadder(c.Invocation.Opt("shapes"));
        int maxDim = ParseIntOption(c, "max-dim", 700, 0, 4096);
        int candidates = ParseIntOption(c, "candidates", 32, 1, 4096);
        int speed = ParseIntOption(c, "speed", 10, 1, 200);
        bool alternateBg = c.Invocation.Options.ContainsKey("alternate-bg");
        int timeoutSeconds = ParseIntOption(c, "timeout", 900, 1, 86400);

        var outDir = Path.GetFullPath(outRoot);
        var sheetsDir = Path.Combine(outDir, "sheets");
        Directory.CreateDirectory(sheetsDir);

        var rows = new List<SweepRow>();
        int imageIndex = 0;

        foreach (var (file, label) in files)
        {
            imageIndex++;
            Emit(c, $"=== [{imageIndex}/{files.Count}] {label} ===");

            var columnTiles = new List<(string, Bitmap)>();

            foreach (var n in ladder)
            {
                var row = RunOne(c, file, label, n, maxDim, candidates, speed, alternateBg,
                    timeoutSeconds, outDir, imageIndex);

                if (row == null) continue;   // 这张图这一步失败，跳过但继续
                rows.Add(row);

                // 标签留空：Tile 内部已画了「源图 | N=… rmse …」，外层再标一次是重复
                if (row.SheetTile != null) columnTiles.Add((string.Empty, row.SheetTile));

                Emit(c, $"  N={n,5}  实得 {row.ShapeCount,5}  rmse {row.Rmse,8:F2}  "
                       + $"改善 {row.ImprovePercent,6:F2}%  {row.ElapsedMs,7}ms"
                       + (row.TimedOut ? "  [超时]" : ""));
            }

            if (columnTiles.Count > 0)
            {
                try
                {
                    // 一列一张图：自上而下是源图与各档结果，贴着看就能判断"结构在哪档立住"
                    using var sheet = ImageComposer.Sheet(columnTiles, columns: 1);
                    var sheetPath = Path.Combine(sheetsDir, SafeName(label) + ".png");
                    sheet.Save(sheetPath, System.Drawing.Imaging.ImageFormat.Png);
                    Emit(c, $"  → 对照图 {sheetPath}");
                }
                catch (Exception ex)
                {
                    c.Warn($"{label} 的对照图生成失败: {ex.Message}");
                }
                finally
                {
                    foreach (var (_, bmp) in columnTiles) bmp.Dispose();
                }
            }
        }

        WriteResults(outDir, rows, ladder, maxDim, candidates, speed, alternateBg);

        var byLabel = rows.GroupBy(r => r.Label).ToList();
        return new Dictionary<string, object?>
        {
            ["corpus"] = corpusPath,
            ["out"] = outDir,
            ["images"] = byLabel.Count,
            ["shapes_ladder"] = ladder,
            ["fit_settings"] = new Dictionary<string, object?>
            {
                ["max_dim"] = maxDim,
                ["candidates"] = candidates,
                ["speed"] = speed,
                ["alternate_bg"] = alternateBg,
            },
            ["results_csv"] = Path.Combine(outDir, "results.csv"),
            ["results_json"] = Path.Combine(outDir, "results.json"),
            ["sheets_dir"] = sheetsDir,
            ["note"] = "判据是看 sheets/ 里的对照图（结构在哪一档立住），rmse 只用来找候选拐点",
            ["how_to_judge"] = "每张图一行：源图 | N=最小 | … | N=最大。逐个看结构（描边连续性、色块边界、"
                               + "主体可辨），记录「从哪一档开始可以接受」，这就是建议起始图元数",
        };
    }

    private sealed class SweepRow
    {
        public string Label = "";
        public int SourceWidth, SourceHeight, FitWidth, FitHeight;
        public int TargetShapes, ShapeCount;
        public double Rmse, ImprovePercent;
        public long ElapsedMs;
        public string Phase = "";
        public bool TimedOut;
        public Bitmap? SheetTile;    // 「源图 | 本档结果」的并排图，供上面拼版；用完由调用方释放
    }

    private static SweepRow? RunOne(CliContext c, string file, string label, int targetShapes,
        int maxDim, int candidates, int speed, bool alternateBg, int timeoutSeconds,
        string outDir, int imageIndex)
    {
        // 每个 (图, N) 一个独立会话目录，保证从零拟合、互不污染
        var sessionName = $"i{imageIndex:D2}_n{targetShapes}";
        var scratchRoot = Path.Combine(outDir, "sessions");
        using var store = new SessionStore(scratchRoot);
        var ctx = BuildScratchContext(c, store, sessionName);

        try
        {
            // 先把图片写进会话（等价于 image add），再让 FittingSession 走标准装载路径
            using (var img = new Bitmap(file))
            {
                var stored = store.SourceFileOf(sessionName);
                Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
                img.Save(stored, System.Drawing.Imaging.ImageFormat.Png);

                ctx.Session.SourceImage = new SourceImageInfo
                {
                    OriginalFile = file,
                    StoredFile = SessionStore.SourceFileName,
                    Width = img.Width,
                    Height = img.Height,
                };
                ctx.Session.FitSettings.MaxDim = maxDim;
                ctx.Session.FitSettings.Candidates = candidates;
                ctx.Session.FitSettings.Speed = speed;
                ctx.Session.FitSettings.UseAlternateBg = alternateBg;
                ctx.Session.FitSettings.MaxShapes = targetShapes;
            }

            var fitting = new FittingSession(ctx) { EmitIntervalMs = 2000 };

            // ★ 必须先把引擎清干净。
            // 引擎是单例（AppServices.Instance.Engine），而 Prepare() 只在 !HasImage 时才装载图片。
            // 少了这一步，第二张图之后都会沿用上一张的图与图元，于是"瞬间完成"并报出上一条的记录
            // （实测表现为每张每档都是同一个 rmse、用时 30ms）。
            ctx.Engine.Reset();

            fitting.Prepare(warnOnResume: false);

            var engine = ctx.Engine;
            int srcW = ctx.Session.SourceImage!.Width, srcH = ctx.Session.SourceImage!.Height;

            var outcome = fitting.Run(untilFull: true, timeoutSeconds, onProgress: null);
            fitting.Persist(outcome);

            var row = new SweepRow
            {
                Label = label,
                SourceWidth = srcW,
                SourceHeight = srcH,
                FitWidth = engine.ImageWidth,
                FitHeight = engine.ImageHeight,
                TargetShapes = targetShapes,
                ShapeCount = outcome.ShapeCount,
                Rmse = outcome.Rmse,
                ImprovePercent = outcome.ImprovePercent,
                ElapsedMs = outcome.ElapsedMs,
                Phase = outcome.Phase,
                TimedOut = outcome.TimedOut,
            };

            // 「源图 | 本档结果」并排，作为拼版里的一行
            if (engine.TargetImage != null && engine.CurrentImage != null)
            {
                var srcCopy = new Bitmap(engine.TargetImage);
                var resCopy = new Bitmap(engine.CurrentImage);
                try
                {
                    var tag = $"N={targetShapes}  实得{outcome.ShapeCount}  rmse {outcome.Rmse:F2}"
                              + $"  fit {engine.ImageWidth}x{engine.ImageHeight}";
                    row.SheetTile = ImageComposer.SideBySide(new (string, Bitmap)[]
                    {
                        ($"源图 {srcW}x{srcH}", srcCopy),
                        (tag, resCopy),
                    });
                }
                finally
                {
                    srcCopy.Dispose();
                    resCopy.Dispose();
                }
            }

            return row;
        }
        catch (CliFailureException ex)
        {
            c.Warn($"{label} @N={targetShapes} 跳过: {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            c.Warn($"{label} @N={targetShapes} 出错: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>造一个"占位会话"的上下文：借用当前调用的参数，但会话与存储在扫描目录下。</summary>
    private static CliContext BuildScratchContext(CliContext c, SessionStore store, string sessionName)
        => new()
        {
            Invocation = c.Invocation,
            Session = new CliSession { Name = sessionName },
            Store = store,
            Command = "fit-sweep",
        };

    private static List<(string File, string Label)> ResolveCorpus(string path)
    {
        var result = new List<(string, string)>();

        if (File.Exists(path))
        {
            result.Add((path, Path.GetFileNameWithoutExtension(path)));
            return result;
        }

        if (!Directory.Exists(path))
            throw CliFailureException.Usage($"语料路径不存在: {path}");

        foreach (var f in Directory.EnumerateFiles(path)
                     .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            result.Add((f, Path.GetFileNameWithoutExtension(f)));
        }

        return result;
    }

    private static List<int> ParseLadder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<int> { 100, 200, 400 };

        var list = new List<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var v) || v <= 0)
                throw CliFailureException.Usage($"--shapes 需要逗号分隔的正整数，收到: {raw}");
            list.Add(v);
        }

        if (list.Count == 0)
            throw CliFailureException.Usage($"--shapes 为空: {raw}");

        return list.Distinct().OrderBy(v => v).ToList();
    }

    private static int ParseIntOption(CliContext c, string key, int fallback, int min, int max)
    {
        var raw = c.Invocation.Opt(key);
        if (raw == null) return fallback;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < min || v > max)
            throw CliFailureException.Usage($"--{key} 需要 {min}..{max} 的整数，收到: {raw}");
        return v;
    }

    private static void WriteResults(string outDir, List<SweepRow> rows, List<int> ladder,
        int maxDim, int candidates, int speed, bool alternateBg)
    {
        // CSV：给人和表格工具
        var csv = new StringBuilder();
        csv.AppendLine("image,src_width,src_height,fit_width,fit_height,target_shapes,shape_count,"
                       + "rmse,improve_percent,elapsed_ms,phase,timed_out");
        foreach (var r in rows)
        {
            csv.AppendLine(string.Join(',',
                Csv(r.Label), r.SourceWidth, r.SourceHeight, r.FitWidth, r.FitHeight,
                r.TargetShapes, r.ShapeCount,
                r.Rmse.ToString("F4", CultureInfo.InvariantCulture),
                r.ImprovePercent.ToString("F2", CultureInfo.InvariantCulture),
                r.ElapsedMs, r.Phase, r.TimedOut ? "yes" : "no"));
        }
        File.WriteAllText(Path.Combine(outDir, "results.csv"), csv.ToString(), new UTF8Encoding(false));

        // JSON：给脚本与 agent
        var payload = new Dictionary<string, object?>
        {
            ["generated_at"] = DateTimeOffset.Now.ToString("O"),
            ["settings"] = new Dictionary<string, object?>
            {
                ["shapes_ladder"] = ladder,
                ["max_dim"] = maxDim,
                ["candidates"] = candidates,
                ["speed"] = speed,
                ["alternate_bg"] = alternateBg,
            },
            ["rows"] = rows.Select(r => (object?)new Dictionary<string, object?>
            {
                ["image"] = r.Label,
                ["source"] = new[] { r.SourceWidth, r.SourceHeight },
                ["fit_resolution"] = new[] { r.FitWidth, r.FitHeight },
                ["target_shapes"] = r.TargetShapes,
                ["shape_count"] = r.ShapeCount,
                ["rmse"] = Math.Round(r.Rmse, 4),
                ["improve_percent"] = Math.Round(r.ImprovePercent, 2),
                ["elapsed_ms"] = r.ElapsedMs,
                ["phase"] = r.Phase,
                ["timed_out"] = r.TimedOut,
            }).ToList(),
        };

        File.WriteAllText(Path.Combine(outDir, "results.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            }),
            new UTF8Encoding(false));
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"')
        ? '"' + s.Replace("\"", "\"\"") + '"'
        : s;

    private static string SafeName(string name)
    {
        var cleaned = new string(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "image" : cleaned;
    }

    private static void Emit(CliContext c, string line)
    {
        if (c.Invocation.Quiet) return;
        if (c.Invocation.Json) CliOutput.Progress(new Dictionary<string, object?> { ["ev"] = "sweep", ["text"] = line });
        else ConsoleBridge.Out(line);
    }
}
