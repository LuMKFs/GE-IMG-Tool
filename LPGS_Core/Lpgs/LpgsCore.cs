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
        SupportsKernelSelection: true, // v2：hard / aa / cone
        Kernels: new[] { "hard", "aa", "cone" })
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
                Description = "锐利保留硬边。抗锯齿按像素覆盖面积拟合，推荐 GE-IMG 导出。柔和需支持 1−q 的渲染器。",
                DefaultValue = "hard",
                Options = new CoreOption[]
                {
                    new("hard", "锐利"),
                    new("aa", "抗锯齿"),
                    new("cone", "柔和"),
                },
            },
            new()
            {
                Key = "strategy",
                Label = "候选搜索",
                Description = "细节模式沿轮廓搜索，兼顾线条、色块与透明边缘。",
                DefaultValue = "detail",
                Options = [new("detail", "细节"), new("classic", "经典 1.3")],
            },
            new()
            {
                Key = "refine",
                Label = "图层精修",
                Description = "按遮挡关系重新调整已绘图元的颜色、透明度和位置。高精度模式耗时更长。",
                DefaultValue = "normal",
                Options = [new("off", "关闭"), new("normal", "标准"), new("high", "高精度")],
            },
            new()
            {
                Key = "matte",
                Label = "透明底处理",
                Description = "细节模式同时对照深浅底色。保留半透明渐变，或按透明度阈值裁去淡边。",
                DefaultValue = "continuous",
                Options = [new("continuous", "保留渐变"), new("cutout", "阈值裁边")],
            },
        },
    };

    public FitResult Fit(FitRequest request, IProgress<FitProgress>? progress, CancellationToken ct)
    {
        if (request.Width <= 0 || request.Height <= 0)
            throw new ArgumentException("像素尺寸非法", nameof(request));

        if (request.Stride < (long)request.Width * 4 ||
            request.Pixels.Length < (long)(request.Height - 1) * request.Stride + 4L * request.Width)
            throw new ArgumentException("输入缓冲区或行跨度不足。", nameof(request));
        if (ct.IsCancellationRequested || request.Settings.MaxShapes <= 0)
            return new FitResult([], new FitStats(0, 0, 0, 0, ct.IsCancellationRequested ? "cancelled" : "target_reached"));

        var sw = Stopwatch.StartNew();
        using var engine = new FittingEngine { Settings = Map(request.Settings) };

        using (var bmp = ToBitmap(request))
            engine.LoadImage(bmp);

        engine.FitToBudget(progress, sw, ct);
        var shapes = engine.AppliedShapes.Select(Map).ToList();
        var stats = new FitStats(
            shapes.Count,
            Math.Round(engine.Rmse, 4),
            Math.Round(engine.Improvement, 2),
            sw.ElapsedMilliseconds,
            ct.IsCancellationRequested ? "cancelled" : engine.Converged ? "converged" : "target_reached");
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
        KernelId = s.KernelId,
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
