using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using LPGS.Abstractions;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>lpgs.parity</c>：同一张图、同一个种子，分别走「原生引擎」与「契约核心」，
/// 把两套图元各自渲染出来与源图比 PSNR —— 用来区分"质量真差"和"rmse 口径不同"。
/// </summary>
internal static class LpgsParity
{
    public static object? Run(CliContext c)
    {
        var imageOpt = c.Invocation.Opt("image");
        var path = !string.IsNullOrWhiteSpace(imageOpt)
            ? imageOpt
            : c.Store.SourceFileOf(c.Session.Name);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw CliFailureException.Usage("找不到源图", "用 --image <路径> 指定，或先在会话里 image add");

        int seed = int.TryParse(c.Invocation.Opt("seed"), out var sd) ? sd : 12345;

        var baseSettings = CloneSettings(c.Session.FitSettings);
        if (int.TryParse(c.Invocation.Opt("shapes"), out var n) && n > 0) baseSettings.MaxShapes = n;
        baseSettings.Seed = seed;

        var native = RunNative(path, CloneSettings(baseSettings));
        var core = RunCore(path, CloneSettings(baseSettings));

        return new Dictionary<string, object?>
        {
            ["image"] = path,
            ["seed"] = seed,
            ["target_shapes"] = baseSettings.MaxShapes,
            ["native"] = native,
            ["contract"] = core,
            ["verdict"] = Verdict(native, core),
        };
    }

    // ── 原生路径 ──

    static Dictionary<string, object?> RunNative(string path, FittingSettings settings)
    {
        var sw = Stopwatch.StartNew();
        using var engine = new FittingEngine { Settings = settings };
        engine.LoadImage(path);

        var done = new ManualResetEventSlim(false);
        engine.OnCompleted += () => done.Set();

        engine.Start();
        done.Wait();
        if (engine.InitialFitCompleted && engine.ShapeCount < settings.MaxShapes)
        {
            done.Reset();
            engine.StartPrecisionFit(0);
            done.Wait();
        }
        sw.Stop();

        var shapes = engine.AppliedShapes.ToList();
        return new Dictionary<string, object?>
        {
            ["shapes"] = shapes.Count,
            ["rmse_reported"] = Math.Round(Math.Sqrt(Math.Max(0, engine.TotalError) / (engine.ImageWidth * engine.ImageHeight * 3.0)), 4),
            ["psnr_vs_source"] = Psnr(engine.RenderShapes(shapes), engine.TargetImage),
            ["elapsed_ms"] = sw.ElapsedMilliseconds,
        };
    }

    // ── 契约路径 ──

    static Dictionary<string, object?> RunCore(string path, FittingSettings settings)
    {
        var sw = Stopwatch.StartNew();
        using var source = new Bitmap(path);
        var (pixels, w, h) = ToBgra(source);

        var dto = new FitSettingsDto
        {
            MaxShapes = settings.MaxShapes,
            Candidates = settings.Candidates,
            Speed = settings.Speed,
            ReserveRatio = settings.ReserveRatio,
            EnableCircle = settings.EnableCircle,
            EnableEllipse = settings.EnableEllipse,
            EnableLine = settings.EnableLine,
            PreserveTransparency = settings.PreserveTransparency,
            BgColorIndex = settings.BgColorIndex,
            AlphaThreshold = settings.AlphaThreshold,
            EdgeAwareMode = settings.EdgeAwareMode,
            ScaleFactor = settings.ScaleFactor,
            UseAlternateBg = settings.UseAlternateBg,
            AlternateInterval = settings.AlternateInterval,
            MaxDim = settings.MaxDim,
            UseCustomMaxDim = settings.UseCustomMaxDim,
            MaxDimPercent = settings.MaxDimPercent,
            Seed = settings.Seed,
        };

        var core = Services.Lpgs.LpgsCoreHost.Current;
        var result = core.Fit(new FitRequest(pixels, w, h, w * 4, dto), null, CancellationToken.None);
        sw.Stop();

        // 用同一台引擎把契约返回的图元渲染出来，口径才对得上
        using var renderer = new FittingEngine { Settings = settings };
        renderer.LoadImage(path);
        var back = result.Shapes.Select(s => new ShapeData
        {
            Type = s.Kind,
            X = s.X, Y = s.Y, Radius = s.Rx, Rx = s.Rx, Ry = s.Ry, Angle = s.Angle,
            R = s.R, G = s.G, B = s.B, A = s.Alpha,
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["core"] = $"{core.Name} {core.Version}",
            ["shapes"] = back.Count,
            ["rmse_reported"] = result.Stats.Rmse,
            ["psnr_vs_source"] = Psnr(renderer.RenderShapes(back), renderer.TargetImage),
            ["elapsed_ms"] = sw.ElapsedMilliseconds,
        };
    }

    // ── 工具 ──

    static string Verdict(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        double pa = (double)a["psnr_vs_source"]!, pb = (double)b["psnr_vs_source"]!;
        int sa = (int)a["shapes"]!, sb = (int)b["shapes"]!;
        double diff = pb - pa;
        if (sa != sb) return $"图元数不一致（{sa} vs {sb}）——先修数量，再谈质量";
        if (Math.Abs(diff) <= 0.5) return $"两条路径质量等价（PSNR 差 {diff:F2} dB）——rmse 差异只是报数口径";
        return diff < 0
            ? $"契约路径更差（PSNR {diff:F2} dB），需要查阶段/画布参数"
            : $"契约路径更好（PSNR +{diff:F2} dB）";
    }

    static double Psnr(Bitmap? cand, Bitmap? target)
    {
        if (cand == null || target == null) return 0;
        int w = Math.Min(cand.Width, target.Width), h = Math.Min(cand.Height, target.Height);
        var da = cand.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = target.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] pa = new byte[da.Stride * h], pb = new byte[db.Stride * h];
        System.Runtime.InteropServices.Marshal.Copy(da.Scan0, pa, 0, pa.Length);
        System.Runtime.InteropServices.Marshal.Copy(db.Scan0, pb, 0, pb.Length);
        cand.UnlockBits(da); target.UnlockBits(db);

        double mse = 0; long n = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o1 = y * da.Stride + x * 4, o2 = y * db.Stride + x * 4;
                for (int k = 0; k < 3; k++) { double d = pa[o1 + k] - pb[o2 + k]; mse += d * d; n++; }
            }
        mse /= Math.Max(1, n);
        return Math.Round(10 * Math.Log10(255.0 * 255.0 / Math.Max(1e-9, mse)), 2);
    }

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

    static FittingSettings CloneSettings(FittingSettings s) => new()
    {
        MaxShapes = s.MaxShapes,
        Candidates = s.Candidates,
        Speed = s.Speed,
        ReserveRatio = s.ReserveRatio,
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
        Seed = s.Seed,
    };
}
