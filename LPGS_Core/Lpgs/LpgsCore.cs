using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using LPGS.Abstractions;

namespace GE_IMG_Tool.Lpgs;

/// <summary>
/// LPGS 的 <see cref="IFittingCore"/> 实现：把契约翻译成既有 <see cref="FittingEngine"/> 的调用。
/// 真正的算法在 FittingEngine 里；这里只做"进/出"的适配，不含任何拟合逻辑。
/// </summary>
public sealed class LpgsCore : IFittingCore
{
    public string Name => "LPGS";

    public string Version
    {
        get
        {
            var v = typeof(LpgsCore).Assembly.GetName().Version;
            return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public int ContractVersion => LpgsContract.Version;

    public FitCapabilities Capabilities => new(
        SupportsPause: true,
        SupportsRoi: true,
        SupportsUndo: false,          // undo/redo 属于 UI 关切，不进核心
        SupportsTransparency: true,
        SupportsRegions: true,         // v2：分区预算计划在引擎内自己跑完
        SupportsKernelSelection: true, // v2：hard / cone
        Kernels: new[] { "hard", "cone" })
    {
        // v2：本核心声明的可调参数 —— 宿主据此动态生成右栏控件。
        // 以后加模型只要往这里加一条，界面自动多一个控件。
        Params = new CoreParam[]
        {
            new()
            {
                Key = "kernel",
                Label = "边缘过渡",
                Kind = CoreParamKind.Choice,
                Description = "锐利：图元边缘干脆，速度快，细线可能出现锯齿。\n柔和：边缘渐变，线条更自然，但需要更多图元；当前仍在测试中。",
                DefaultValue = "hard",
                Options = new CoreOption[]
                {
                    new("hard", "锐利"),
                    new("cone", "柔和"),
                },
            },
        },
    };

    public FitResult Fit(FitRequest request, IProgress<FitProgress>? progress, CancellationToken ct)
    {
        if (request.Width <= 0 || request.Height <= 0)
            throw new ArgumentException("像素尺寸非法", nameof(request));

        var sw = Stopwatch.StartNew();
        using var engine = new FittingEngine { Settings = Map(request.Settings) };

        using (var bmp = ToBitmap(request))
            engine.LoadImage(bmp);

        var done = new ManualResetEventSlim(false);
        bool cancelled = false;

        engine.OnProgress += (_, count, rmse, improve, ms) =>
            progress?.Report(new FitProgress(count, request.Settings.MaxShapes, rmse, improve, ms));
        engine.OnCompleted += () => done.Set();

        // 关键：OnCompleted 触发时循环还没退出（它还要推预览、await Task.Delay(10) 才回到 while）。
        // 若此时立刻 StartPrecisionFit，旧循环会在 10ms 后醒来看到 _running==true 继续跑，
        // 造成两条循环并发写 _appliedShapes/_currentData。必须等 OnLoopExited。
        var loopExited = new ManualResetEventSlim(false);
        engine.OnLoopExited += () => loopExited.Set();

        // 两阶段：Start() 只跑"初步拟合"（停在预留比例），必须再跑一次精度阶段才到目标。
        // 早期版本漏了这一步，结果只剩大图元、rmse 明显更差。
        engine.Start();

        while (!done.Wait(50))
        {
            if (!ct.IsCancellationRequested) continue;
            cancelled = true;
            break;
        }

        if (!cancelled && engine.InitialFitCompleted && engine.ShapeCount < request.Settings.MaxShapes)
        {
            loopExited.Wait();                     // 旧循环彻底退出后，再开第二阶段
            done.Reset();
            loopExited.Reset();
            engine.StartPrecisionFit(0);          // 0 = 保持目标，只把预留的那部分补满
            while (!done.Wait(50))
            {
                if (!ct.IsCancellationRequested) continue;
                cancelled = true;
                break;
            }
        }

        // 取消时先取快照再收尾：Clear() 会把图元清掉，而契约要求"返回已经完成的形状"
        var shapes = engine.AppliedShapes.Select(Map).ToList();
        if (cancelled) engine.Clear();

        sw.Stop();
        double n = Math.Max(1, request.Width * request.Height * 3.0);
        double rmse = Math.Sqrt(Math.Max(0, engine.TotalError) / n);
        double improve = engine.InitialError > 0
            ? (1.0 - engine.TotalError / engine.InitialError) * 100.0
            : 0.0;

        var stats = new FitStats(
            shapes.Count,
            Math.Round(rmse, 4),
            Math.Round(improve, 2),
            sw.ElapsedMilliseconds,
            cancelled ? "cancelled" : engine.Converged ? "converged" : "target_reached");

        return new FitResult(shapes, stats);
    }

    // ── 契约 → 引擎 ──

    static FittingSettings Map(FitSettingsDto s) => new()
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
        // 优先读模型声明参数，回落到旧字段（老宿主不传 Extra 时仍可用）
        KernelId = s.Extra != null && s.Extra.TryGetValue("kernel", out var kv) && !string.IsNullOrWhiteSpace(kv)
            ? kv
            : (string.IsNullOrWhiteSpace(s.KernelId) ? "hard" : s.KernelId),
        Extra = s.Extra == null ? new() : new Dictionary<string, string>(s.Extra),
        RepairShare = s.RepairShare,
        Regions = s.Regions?.Select(MapRegion).ToList(),
    };

    static RegionSpec MapRegion(RegionSpecDto r) => new()
    {
        Name = r.Name, X = r.X, Y = r.Y, W = r.W, H = r.H,
        Weight = r.Weight, Share = r.Share, SizeScale = r.SizeScale,
    };

    // 圆用的是 Radius，椭圆/线用 Rx/Ry —— 契约只有 Rx/Ry，
    // 所以圆必须把 Radius 搬到两个轴上，否则传出去的是"半径 0 的圆"。
    static ShapeSpec Map(ShapeData d)
    {
        bool isCircle = d.Type == "circle";
        return new(
            d.Type, d.X, d.Y,
            isCircle ? d.Radius : d.Rx,
            isCircle ? d.Radius : d.Ry,
            d.Angle,
            (byte)Math.Clamp(d.R, 0, 255), (byte)Math.Clamp(d.G, 0, 255), (byte)Math.Clamp(d.B, 0, 255),
            Math.Clamp(d.A, 0, 1));
    }

    static Bitmap ToBitmap(FitRequest r)
    {
        var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[data.Stride];
            var src = r.Pixels.Span;
            int copy = Math.Min(data.Stride, r.Stride);
            for (int y = 0; y < r.Height; y++)
            {
                src.Slice(y * r.Stride, copy).CopyTo(row);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, copy);
            }
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }
}

/// <summary>
/// 插件入口约定：DLL 里必须有一个名为 <c>LpgsPlugin</c> 的类型，且有无参构造函数。
/// 宿主用反射找到它，调用 <see cref="Create"/> 拿到核心。
/// </summary>
public sealed class LpgsPlugin
{
    public IFittingCore Create() => new LpgsCore();
}
