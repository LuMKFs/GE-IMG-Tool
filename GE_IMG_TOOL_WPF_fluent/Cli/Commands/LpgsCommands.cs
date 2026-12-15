using System.Diagnostics;
using LPGS.Abstractions;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// LPGS 相关命令：<c>lpgs.selftest</c> —— 用当前装载的算法核心跑一次真实拟合，
/// 验证「契约 → 适配器 → 算法」这条链路是通的（而不是只加载成功）。
/// </summary>
internal static class LpgsCommands
{
    public static object? SelfTest(CliContext c)
    {
        c.EnsureNoExtraArgs();

        Services.Lpgs.LpgsCoreHost.EnsureLoaded();
        var core = Services.Lpgs.LpgsCoreHost.Current;

        // 合成一张小图：横向渐变 + 一个深色圆。不依赖外部文件，任何机器都能跑。
        const int w = 160, h = 120;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                byte v = (byte)(60 + 150 * x / w);
                px[o] = v; px[o + 1] = (byte)(v * 0.7); px[o + 2] = (byte)(255 - v); px[o + 3] = 255;
                double dx = x - 80.0, dy = y - 60.0;
                if (dx * dx + dy * dy < 30 * 30) { px[o] = 20; px[o + 1] = 20; px[o + 2] = 30; }
            }

        var settings = new FitSettingsDto
        {
            MaxShapes = 300,
            MaxDim = 0,          // 0 = 不缩放，直接用给定尺寸
            Speed = 20,
            Seed = 20261020,     // 固定种子：结果可复现
        };

        var sw = Stopwatch.StartNew();
        var result = core.Fit(
            new FitRequest(px, w, h, w * 4, settings),
            progress: null,
            ct: CancellationToken.None);
        sw.Stop();

        return new Dictionary<string, object?>
        {
            ["core"] = core.Name,
            ["version"] = core.Version,
            ["contract"] = core.ContractVersion,
            ["source"] = Services.Lpgs.LpgsCoreHost.HasPlugin ? "plugin" : "built-in",
            ["path"] = Services.Lpgs.LpgsCoreHost.Source,
            ["load_error"] = Services.Lpgs.LpgsCoreHost.LoadError,
            ["image"] = $"{w}x{h}",
            ["shapes"] = result.Stats.ShapeCount,
            ["rmse"] = result.Stats.Rmse,
            ["improve_percent"] = result.Stats.ImprovePercent,
            ["elapsed_ms"] = sw.ElapsedMilliseconds,
            ["stop_reason"] = result.Stats.StopReason,
            ["sample"] = result.Shapes
                .Take(3)
                .Select(s => $"{s.Kind} ({s.X:F1},{s.Y:F1}) r={s.Rx:F1} a={s.Alpha:F2}")
                .ToArray(),
        };
    }
    /// <summary><c>lpgs.list</c>：列出所有能发现的候选插件及其元数据（不改当前核心）。</summary>
    public static object? List(CliContext c)
    {
        c.EnsureNoExtraArgs();
        Services.Lpgs.LpgsCoreHost.EnsureLoaded();

        var candidates = new List<object?>();
        foreach (var path in Services.Lpgs.LpgsCoreHost.Discover())
            candidates.Add(Services.Lpgs.LpgsCoreHost.Probe(path));

        var current = Services.Lpgs.LpgsCoreHost.Current;
        return new Dictionary<string, object?>
        {
            ["current"] = new Dictionary<string, object?>
            {
                ["name"] = current.Name,
                ["version"] = current.Version,
                ["source"] = Services.Lpgs.LpgsCoreHost.HasPlugin ? "plugin" : "built-in",
                ["path"] = Services.Lpgs.LpgsCoreHost.Source,
                ["error"] = Services.Lpgs.LpgsCoreHost.LoadError,
            },
            ["candidates"] = candidates,
            ["search_note"] = "环境变量 GEIMG_LPGS_PLUGIN → exe\\lpgs → %LOCALAPPDATA%\\GE_IMG_Tool\\lpgs",
        };
    }

    /// <summary><c>lpgs.reload</c>：卸载并重新加载（换完 DLL 不用重启进程）。</summary>
    public static object? Reload(CliContext c)
    {
        c.EnsureNoExtraArgs();
        Services.Lpgs.LpgsCoreHost.Reload();
        var core = Services.Lpgs.LpgsCoreHost.Current;
        return new Dictionary<string, object?>
        {
            ["name"] = core.Name,
            ["version"] = core.Version,
            ["contract"] = core.ContractVersion,
            ["source"] = Services.Lpgs.LpgsCoreHost.HasPlugin ? "plugin" : "built-in",
            ["path"] = Services.Lpgs.LpgsCoreHost.Source,
            ["error"] = Services.Lpgs.LpgsCoreHost.LoadError,
        };
    }
}