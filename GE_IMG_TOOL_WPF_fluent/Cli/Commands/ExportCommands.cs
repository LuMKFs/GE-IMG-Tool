using System.Globalization;
using System.IO;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>export dataset</c>：把一次拟合导出成「数据集」——图元 + 重建参数 + 可直接用的 Lua。
/// </summary>
/// <remarks>
/// <para>
/// 与界面上的「导出为 GIA 对象组」不同：**它不需要联网**，产物是给人看、给 agent 读、
/// 给千星沙箱用的文件（JSON / CSV / PNG / Lua）。格式见
/// <c>LUA对接资料/GEIMG_Lua数据集与后台命令方案.md</c> §3。
/// </para>
/// <para>
/// 图元坐标是**源图像素**（引擎内部是拟合分辨率，导出时换算，见
/// <see cref="FittingEngine.ShapeToSource"/>），这样同一份数据能换画布映射复用。
/// </para>
/// </remarks>
internal static class ExportCommands
{
    public static object? Dataset(CliContext c)
    {
        c.EnsureNoExtraArgs();

        var outRaw = c.Invocation.Opt("out");
        if (string.IsNullOrWhiteSpace(outRaw))
            throw CliFailureException.Usage("缺少 --out <输出目录>",
                "例如 --out out/character");

        if (c.Session.Fitting.ShapeCount <= 0)
            throw CliFailureException.NotAvailable("会话里还没有图元，没有可导出的东西",
                "先在步骤 3 跑 fit start --until full");

        // 装载：载入源图 + 恢复已有图元（与 region/inspect 同一条路）
        new FittingSession(c).Prepare(warnOnResume: false);

        var engine = c.Engine;
        if (engine.AppliedShapes.Count == 0)
            throw CliFailureException.NotAvailable("引擎里没有图元，无法导出",
                "先 fit start --until full；若刚做过 fit clear，请重跑拟合");

        var src = c.Session.SourceImage!;
        var outDir = Path.GetFullPath(outRaw);

        // 目录非空不拦，但要说一声：导出会往里面写文件，别把别的东西盖了
        if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            c.Warn($"输出目录已存在且非空，同名文件会被覆盖: {outDir}");

        var lua = new DatasetLuaBinding
        {
            ContainerName = c.Invocation.Opt("container") ?? "GEIMG_Canvas",
            ImagePrefabId = ParseInt(c.Invocation.Opt("prefab-id"), 0, "prefab-id"),
            CircleAssetId = ParseInt(c.Invocation.Opt("asset-id"), 0, "asset-id"),
            BudgetPerFrame = ParseInt(c.Invocation.Opt("budget"), 40, "budget"),
            AlphaMax = ParseInt(c.Invocation.Opt("alpha-max"), 255, "alpha-max"),
            Strategy = (c.Invocation.Opt("strategy") ?? "instantiate").Trim().ToLowerInvariant(),
        };
        if (lua.Strategy is not ("instantiate" or "pool"))
            throw CliFailureException.Usage($"--strategy 只接受 instantiate | pool，收到: {lua.Strategy}");
        if (lua.AlphaMax is < 0 or > 255)
            throw CliFailureException.Usage("--alpha-max 范围为 0 至 255。");
        lua.PreciseGeometry = (c.Invocation.Opt("pack-quality") ?? "detail").Trim().ToLowerInvariant() switch
        {
            "detail" => true,
            "compact" => false,
            _ => throw CliFailureException.Usage("--pack-quality 仅支持 detail 或 compact。"),
        };

        // ── 分区加载 ──
        // 图元多时"一次性铺满"会把主线程占死。超过稳妥量级就默认切块、块间空帧；
        // 用户显式给了 --zone-size 就完全听用户的（0 = 明确不要分块）。
        int shapeCount = engine.ShapeCount;
        int zoneSize = ParseInt(c.Invocation.Opt("zone-size"), 0, "zone-size");
        int zoneDelay = ParseInt(c.Invocation.Opt("zone-delay"), 2, "zone-delay");
        bool budgetExplicit = c.Invocation.Opt("budget") != null;

        if (shapeCount > FittingEngine.ShapeCountCaution && c.Invocation.Opt("zone-size") == null)
        {
            zoneSize = 500;
            if (!budgetExplicit) lua.BudgetPerFrame = 10;
            c.Warn($"{shapeCount} 个图元超过 {FittingEngine.ShapeCountCaution}，已自动启用分区加载"
                 + $"（每块 {zoneSize} 个、每帧 {lua.BudgetPerFrame} 个、块间空 {zoneDelay} 帧）。"
                 + "图元在沙箱里都是真实控件，量太大可能让编辑器卡死或崩溃；"
                 + "要在低配机上更稳，把 --zone-size 和 --budget 再调小。");
        }
        lua.ZoneSize = zoneSize;
        lua.ZoneDelayFrames = zoneDelay;

        // --pack off|inline|external（默认 inline：自包含、不需要在沙箱多映射文件）
        try
        {
            lua.Pack = LuaPackWriter.ParseMode(c.Invocation.Opt("pack"), PackMode.Inline);
        }
        catch (ArgumentException ex)
        {
            throw CliFailureException.Usage(ex.Message,
                "off = 旧明文格式；inline = 解码器内联（默认）；external = 解码器放 lua/geimg_pack.lua");
        }

        var options = new DatasetExportOptions
        {
            OutDir = outDir,
            SourceFileName = src.OriginalFile ?? "source.png",
            SourceWidth = src.Width,
            SourceHeight = src.Height,
            OriginalWidth = engine.OriginalWidth,
            OriginalHeight = engine.OriginalHeight,
            HasAlpha = src.HasAlpha,
            ProjectName = c.Session.ProjectName,
            ElapsedMs = c.Session.Fitting.ElapsedMs ?? 0,
            WriteImages = !c.Invocation.Options.ContainsKey("no-images"),
            Lua = lua,
        };

        DatasetExportResult result;
        try
        {
            result = DatasetExporter.Export(engine, options);
        }
        catch (Exception ex)
        {
            throw new CliFailureException(ExitCode.Failed, $"导出数据集失败: {ex.Message}");
        }

        foreach (var w in result.Warnings) c.Warn(w);
        c.Session.Step4.IsExported = true;

        return new Dictionary<string, object?>
        {
            ["out"] = result.OutDir,
            ["shape_count"] = result.ShapeCount,
            ["files"] = result.Files,
            ["coordinate_system"] = "shapes.json / shapes.csv 里的坐标是**源图像素**；"
                                    + "画布换算的常量在 lua 里的 CFG（或 manifest.canvas）",
            ["quality"] = new Dictionary<string, object?>
            {
                ["rmse"] = result.Rmse,
                ["match_percent"] = result.MatchPercent,
                ["coverage_percent"] = result.CoveragePercent,
                ["perceptual"] = result.VisualScore,
                ["lua_perceptual"] = result.LuaVisualScore,
                ["note"] = "对照图元重绘与 Lua 实际参数重绘。实机还受控件和贴图影响。",
            },
            ["lua"] = new Dictionary<string, object?>
            {
                ["self_contained"] = Path.Combine(outDir, "lua", "geimg_render.lua"),
                ["data_only"] = Path.Combine(outDir, "lua", "data.lua"),
                ["decoder"] = result.DecoderPath,
                ["readme"] = Path.Combine(outDir, "lua", "README.md"),
                ["binding_filled"] = lua.ImagePrefabId != 0 && lua.CircleAssetId != 0,
                ["pack_mode"] = LuaPackWriter.ModeName(result.PackMode),
                ["pack_quality"] = result.Geometry == null ? null : lua.PreciseGeometry ? "detail" : "compact",
                ["q_pos"] = result.Geometry?.QPos,
                ["q_size"] = result.Geometry?.QSize,
                ["pack_data_chars"] = result.PackChars,
                ["legacy_data_chars"] = result.LegacyChars,
                ["pack_ratio"] = Math.Round(result.PackRatio, 2),
                ["script_chars"] = result.ScriptChars,
                ["how_to_use"] = "沙箱没有 io.*，所以图元数据已内联进脚本；"
                                 + "imagePrefabId 与 circleAssetId 是编辑器侧的绑定参数，"
                                 + "填好（见 lua/README.md）才能跑",
                ["map_files"] = result.PackMode == PackMode.External
                    ? new[] { "lua/geimg_render.lua", "lua/geimg_pack.lua" }
                    : new[] { "lua/geimg_render.lua" },
            },
            ["next"] = new[]
            {
                "看图确认偏差：inspect --mode overlay --out chk（或直接看数据集里的 preview_overlay.png）",
                "要补精度就补最差块：metrics.json 的 worst_tiles → region add + region fit",
                "装配到沙箱：按 lua/README.md 填绑定参数并挂脚本",
            },
        };
    }

    private static int ParseInt(string? raw, int fallback, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 0)
            throw CliFailureException.Usage($"--{name} 需要非负整数，收到: {raw}");
        return v;
    }
}
