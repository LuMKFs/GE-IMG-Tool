using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using LPGS.Abstractions;
using GE_IMG_Tool.Cli;

namespace GE_IMG_Tool.Services.Lpgs;

/// <summary>
/// 把「CLI/UI 已准备好的拟合引擎」接到外挂算法核心上。
/// </summary>
/// <remarks>
/// <para>
/// 分工：<b>引擎负责准备</b>（解码源图、按 fit 分辨率缩放、铺底色/边距、把结果重建回图像状态），
/// <b>核心负责计算</b>（返回图元列表）。这样切换算法时，图像处理与持久化一行都不用改。
/// </para>
/// <para>
/// 加载了插件时，新图使用插件。设置 <c>GEIMG_LPGS_CORE=builtin</c> 可强制使用内置核心。
/// </para>
/// </remarks>
internal static class LpgsFitBridge
{
    public const string SwitchEnvVar = "GEIMG_LPGS_CORE";

    internal static bool UsesLegacyLpgs => Enabled && LpgsCoreHost.Current.Name == "LPGS"
        && LpgsCoreHost.Current.Capabilities.Kernels?.Contains("aa") != true;

    /// <summary>
    /// 是否走算法核心：**有插件就用，没有就走原生引擎**。
    /// 想强制走原生：设 <c>GEIMG_LPGS_CORE=builtin</c>（排查问题用）。
    /// </summary>
    internal static bool ForceBuiltIn
    {
        get
        {
            var v = Environment.GetEnvironmentVariable(SwitchEnvVar);
            return v is "0" || string.Equals(v, "builtin", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool Enabled => !ForceBuiltIn && LpgsCoreHost.HasPlugin;

    /// <summary>用外挂核心跑一次；返回与原生路径同构的结果。</summary>
    public static FitOutcome Run(FittingEngine engine, bool untilFull, long budgetMs,
                                 Action<GE_IMG_Tool.Cli.FitProgress>? onProgress)
    {
        var sw = Stopwatch.StartNew();

        // 关键：喂**源图**而不是引擎准备好的目标图。
        // 目标图已经带过边距/底色，再喂给核心会被二次加边距，坐标与画布全错位。
        using var source = LoadSource(engine);
        var (pixels, w, h) = ToBgra(source);
        var dto = Map(engine.Settings, untilFull);

        using var cts = budgetMs == Timeout.Infinite
            ? new CancellationTokenSource()
            : new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, budgetMs)));

        // 契约进度 → CLI 进度（字段不同名，这里做一次翻译）
        IProgress<LPGS.Abstractions.FitProgress>? progress = onProgress == null ? null : new InlineProgress(p =>
            onProgress(new GE_IMG_Tool.Cli.FitProgress(
                p.ShapeCount,
                p.TargetShapes,
                "fit",
                p.ImprovePercent,
                p.Rmse,
                p.TargetShapes > 0 ? (int)Math.Clamp(p.ShapeCount * 100.0 / p.TargetShapes, 0, 100) : 0,
                p.ElapsedMs)));

        var result = LpgsCoreHost.Current.Fit(new FitRequest(pixels, w, h, w * 4, dto), progress, cts.Token);

        // 把核心算出的图元装回引擎：之后的预览、落盘、导出全部沿用原路径
        engine.RebuildFromShapes(result.Shapes.Select(Map).ToList());

        bool timedOut = result.Stats.StopReason == "cancelled";
        bool initial = !timedOut && dto.MaxShapes < engine.Settings.MaxShapes && result.Stats.StopReason == "target_reached";

        return new FitOutcome
        {
            Phase = timedOut ? "timed_out" : initial ? "initial" : "done",
            ShapeCount = engine.ShapeCount,
            TargetShapes = engine.Settings.MaxShapes,
            ImprovePercent = Math.Round(engine.Improvement, 2),
            Rmse = Math.Round(engine.Rmse, 4),
            ElapsedMs = sw.ElapsedMilliseconds,
            Converged = result.Stats.StopReason == "converged",
            InitialFitCompleted = initial,
            TimedOut = timedOut,
            NothingToFit = engine.ShapeCount == 0 && engine.InitialError == 0 && !timedOut,
        };
    }

    private sealed class InlineProgress(Action<LPGS.Abstractions.FitProgress> callback)
        : IProgress<LPGS.Abstractions.FitProgress>
    {
        public void Report(LPGS.Abstractions.FitProgress value) => callback(value);
    }

    /// <summary>
    /// The UI owns the engine and its bitmaps. Copy the input on that thread, solve in
    /// isolation, and only import the resulting list if the same document is still open.
    /// </summary>
    public static Task<FitResult> FitNewImageAsync(Bitmap source, FittingSettings settings,
        IProgress<LPGS.Abstractions.FitProgress> progress, CancellationToken token)
    {
        var core = LpgsCoreHost.Current;
        var (pixels, w, h) = ToBgra(source);
        var request = new FitRequest(pixels, w, h, w * 4, Map(settings, untilFull: false));
        return Task.Run(() => core.Fit(request, progress, token));
    }

    public static void Import(FittingEngine engine, FitResult result)
    {
        bool initial = result.Stats.StopReason == "target_reached" && result.Shapes.Count < engine.Settings.MaxShapes;
        engine.ImportFit(result.Shapes.Select(Map).ToList(), initial, result.Stats.StopReason == "converged");
    }

    static FitSettingsDto Map(FittingSettings s, bool untilFull) => new()
    {
        MaxShapes = untilFull || s.Regions is { Count: > 0 } ? s.MaxShapes :
            Math.Max(1, (int)(s.MaxShapes * (1 - Math.Clamp(s.ReserveRatio, 0, 100) / 100.0))),
        Candidates = s.Candidates,
        Speed = s.Speed,
        ReserveRatio = untilFull ? s.ReserveRatio : 0,
        EnableCircle = s.EnableCircle,
        EnableEllipse = s.EnableEllipse,
        EnableLine = s.EnableLine,
        PreserveTransparency = s.PreserveTransparency,
        BgColorIndex = s.BgColorIndex,
        AlphaThreshold = s.AlphaThreshold,
        EdgeAwareMode = s.EdgeAwareMode,
        ScaleFactor = s.ScaleFactor,
        UseAlternateBg = s.UseAlternateBg,
        AlternateInterval = s.AlternateInterval,
        MaxDim = s.MaxDim,
        UseCustomMaxDim = s.UseCustomMaxDim,
        MaxDimPercent = s.MaxDimPercent,
        Seed = int.TryParse(Environment.GetEnvironmentVariable("GEIMG_LPGS_SEED"), out var sd) ? sd : s.Seed,
        // —— 契约 v2 ——
        KernelId = s.KernelId,
        RepairShare = s.RepairShare,
        Regions = s.Regions?.Select(MapRegion).ToList(),
        Extra = s.Extra == null ? null : new Dictionary<string, string>(s.Extra),
    };

    static RegionSpecDto MapRegion(RegionSpec r) => new()
    {
        Name = r.Name, X = r.X, Y = r.Y, W = r.W, H = r.H,
        Weight = r.Weight, Share = r.Share, SizeScale = r.SizeScale,
    };

    static ShapeData Map(ShapeSpec s) => new()
    {
        Type = s.Kind,
        X = s.X, Y = s.Y,
        Radius = s.Rx,
        Rx = s.Rx, Ry = s.Ry,
        Angle = s.Angle,
        R = s.R, G = s.G, B = s.B,
        A = s.Alpha,
    };

    /// <summary>拿回源图：优先用引擎记下的源路径，没有就退回目标图。</summary>
    static Bitmap LoadSource(FittingEngine engine)
    {
        var path = engine.SourcePath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return new Bitmap(path);
        return engine.TargetImage?.Clone() as Bitmap
            ?? throw new InvalidOperationException("引擎既没有源图路径，也没有目标图");
    }

    /// <summary>目标图 → BGRA 缓冲（与 Format32bppArgb 的内存布局一致）。</summary>
    static (byte[] Pixels, int W, int H) ToBgra(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * w * 4, w * 4);
            return (buf, w, h);
        }
        finally { bmp.UnlockBits(data); }
    }
}
