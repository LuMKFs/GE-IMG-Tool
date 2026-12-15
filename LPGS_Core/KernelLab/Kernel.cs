namespace KernelLab;

/// <summary>核在某个像素上的求值上下文。</summary>
public readonly record struct KernelArgs(double Q, double A, double B, double U, double V);

/// <summary>
/// 一个"核"是 q 的一维函数：q = (u/A)² + (v/B)² 是归一化半径平方。
/// 抗锯齿核额外需要 A/B/u/v，把 q 换成**像素距离**。
/// 之所以能只用 q 的一维函数：GIA 那侧是拿同一张圆形贴图按 w×h 非等比拉伸的，
/// 真实边缘剖面必然是 f(q)。
/// </summary>
public sealed class Kernel
{
    public required string Name { get; init; }
    public required Func<KernelArgs, double> G { get; init; }

    /// <summary>最大 q（支撑边界）。抗锯齿核需要越过边界，取大值由 G 自己截断为 0。</summary>
    public double Support { get; init; } = 1.0;

    public override string ToString() => Name;

    // ── 覆盖率（抗锯齿）──────────────────────────────────────

    /// <summary>
    /// 到椭圆边界的**像素距离**（一阶近似，梯度归一化）：
    /// <code>d = (1 - sqrt(q)) / |∇sqrt(q)|</code>，|∇s| = sqrt((u/A²)²+(v/B²)²)/s。
    /// <para>
    /// 这比早年那种 <c>(1-sqrt(q)) * min(A,B)</c> 正确得多：后者对细长形状会把整条内部
    /// 都算成"贴着边界"（100×1.5 的线在 u=50 处真实距离 50px，它只给 0.75px），
    /// 于是细线被整体压成半透明——当年 AA 在 lineart 上数值变差就是这个原因。
    /// </para>
    /// </summary>
    static double SdfPixels(double q, double a, double b, double u, double v)
    {
        if (q <= 1e-12) return double.MaxValue;          // 深处内部：满覆盖
        double s = Math.Sqrt(q);
        double gx = u / (a * a), gy = v / (b * b);
        double gradS = Math.Sqrt(gx * gx + gy * gy) / s;
        if (gradS < 1e-12) return double.MaxValue;
        return (1.0 - s) / gradS;
    }

    /// <summary>硬边 + 1px 盒滤波覆盖率，用**正确**的像素距离。</summary>
    public static Kernel HardAA(double px = 1.0) => new()
    {
        Name = "hard+AA(sdf)",
        Support = 1e9,
        G = k =>
        {
            double d = SdfPixels(k.Q, k.A, k.B, k.U, k.V);
            if (d == double.MaxValue) return 1.0;
            return Math.Clamp(0.5 + d / px, 0.0, 1.0);
        },
    };

    /// <summary>旧版径向近似距离，仅作对照。</summary>
    public static Kernel HardAARadial(double px = 1.0) => new()
    {
        Name = "hard+AA(radial)",
        Support = 1e9,
        G = k =>
        {
            double d = (1.0 - Math.Sqrt(Math.Min(k.Q, 1.0))) * Math.Min(k.A, k.B);
            return Math.Clamp(0.5 + d / px, 0.0, 1.0);
        },
    };

    // ── 其余候选族 ──────────────────────────────────────────

    public static readonly Kernel Hard = new()
    {
        Name = "hard(mask)",
        G = k => k.Q <= 1.0 ? 1.0 : 0.0,
    };

    public static Kernel Cone() => new()
    {
        Name = "cone(1-q)",
        G = k => k.Q <= 1.0 ? 1.0 - k.Q : 0.0,
    };

    public static Kernel Gauss(double a = 2.0) => new()
    {
        Name = $"gauss(a={a:0.##})",
        G = k => k.Q <= 1.0 ? Math.Exp(-a * k.Q) : 0.0,
    };

    public static Kernel Pow(double m) => new()
    {
        Name = $"pow(m={m:0.##})",
        G = k => k.Q <= 1.0 ? Math.Pow(1.0 - k.Q, m) : 0.0,
    };

    public static Kernel Smooth(double lo = 0.30) => new()
    {
        Name = $"smooth(lo={lo:0.##})",
        G = k =>
        {
            if (k.Q >= 1.0) return 0.0;
            if (k.Q <= lo) return 1.0;
            double t = (k.Q - lo) / (1.0 - lo);
            return 1.0 - t * t * (3.0 - 2.0 * t);
        },
    };
}
