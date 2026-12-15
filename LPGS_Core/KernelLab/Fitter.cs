using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace KernelLab;

public sealed class ShapeData
{
    public string Type = "circle";
    public double X, Y, Radius, Rx, Ry, Angle;
    public int R, G, B;
    public double A;
    public double Offset;
    public bool OffsetAlong;
    public int R2, G2, B2;

    public ShapeData Clone() => new()
    {
        Type = Type, X = X, Y = Y, Radius = Radius, Rx = Rx, Ry = Ry, Angle = Angle,
        R = R, G = G, B = B, A = A, Offset = Offset, OffsetAlong = OffsetAlong,
        R2 = R2, G2 = G2, B2 = B2,
    };
}

internal struct EvalResult
{
    public ShapeData Shape;
    public double NewTotalSSD;
    public bool Ok;
}

/// <summary>
/// 照着 FittingEngine 的算法骨架复刻的最小拟合器。
/// 除「核」可换之外，还支持 P2 策略：大形状铺底 → 剪掉被遮住的无效图元 → 把腾出的预算
/// 按细节密度重新投放到视觉重点，再用小形状补细节。
/// </summary>
public sealed class Fitter : IDisposable
{
    readonly byte[] _t;
    readonly byte[] _c;
    readonly int _w, _h;
    readonly Kernel _k;
    readonly Random _rng;
    readonly double _initial;
    double _total;

    const int GridSize = 16;
    double[] _grid = Array.Empty<double>();      // 误差网格
    double[] _edgeGrid = Array.Empty<double>();  // 细节密度网格（|梯度|）
    int _gw, _gh;
    bool _gridDirty = true;

    readonly List<ShapeData> _shapes = new();

    // ── 外部可调策略开关 ──
    public static double SizeScale = 1.0;
    public static double SizeFloor = 0.0;
    public static Kernel? LineKernel = null;
    public static bool EnablePair = false;
    /// <summary>true = 按细节密度抽样（P2 第二阶段），false = 按误差网格抽样。</summary>
    public static bool UseEdgeSampling = false;
    /// <summary>视觉重点区（拟合分辨率坐标）。给了就按 EyeShare 的比例往这里投候选。</summary>
    public static Rectangle? EyeBox = null;
    public static double EyeShare = 0.80;
    /// <summary>达到该 psnr 就停（0 = 不停，按目标图元数跑）。</summary>
    public static double TargetPsnr = 0;
    /// <summary>精细阶段是否按细节密度采样。false = 用误差网格（= 原实现精度阶段的取样方式）。</summary>
    public static bool FineSampleByEdge = true;
    /// <summary>串行段耗时剖析（--profile）。</summary>
    public static bool Profile = false;
    public double MsResync, MsGrid;
    long _tResync, _tGrid;
    /// <summary>每多少个图元做一次全量对账。1 = 每步都对齐（旧行为）。</summary>
    public static int ResyncEvery = 64;
    int _sinceResync;

    static readonly double[] PairAlphas = { 0.30, 0.45, 0.60, 0.75, 0.88 };

    public Fitter(Bitmap target, Kernel kernel, int seed, int maxDim, (byte b, byte g, byte r)? bg = null)
    {
        var (bmp, w, h) = Resize(target, maxDim);
        _w = w; _h = h;
        _t = ToBytes(bmp);
        _c = new byte[_t.Length];
        var c0 = bg ?? (0, 0, 0);
        FillCanvas(c0.b, c0.g, c0.r);
        _k = kernel;
        _rng = new Random(seed);
        BuildEdgeGrid();
        _initial = ComputeTotalSSD();
        _total = _initial;
    }

    public void Dispose() => _shapes.Clear();

    public int ShapeCount => _shapes.Count;
    public int AppliedLayers { get; private set; }
    public int PrunedCount { get; private set; }
    public IReadOnlyList<ShapeData> Shapes => _shapes;
    public int Width => _w;
    public int Height => _h;

    /// <summary>拟合到目标层数（绝对目标，不是增量）。</summary>
    public void Fit(int targetLayers, int candidates, int mutations, int convergeTries = 2000)
    {
        int fails = 0;
        while (AppliedLayers < targetLayers)
        {
            if (TargetPsnr > 0 && Psnr >= TargetPsnr) break;
            var s = TryOneShape(targetLayers, candidates, mutations);
            if (s == null) { if (++fails >= convergeTries) break; continue; }
            fails = 0;
            _shapes.Add(s);
        }
    }

    /// <summary>
    /// P2：先大后小 + 剪枝重分配。
    /// phaseA 个大形状铺底 → 剪掉被后续图元完全遮住的（几乎不贡献的）图元 →
    /// 剩余预算按细节密度投放，用小形状补细节。
    /// </summary>
    public (int pruned, int phaseB) FitPruneRefit(int totalLayers, int phaseA,
                                                  int candidates, int mutations,
                                                  double pruneEps,
                                                  double coarseScale, double coarseFloor,
                                                  double fineScale, double fineFloor,
                                                  double repairShare = 0.0)
    {
        SizeScale = coarseScale; SizeFloor = coarseFloor; UseEdgeSampling = false;
        Fit(Math.Min(phaseA, totalLayers), candidates, mutations);

        int pruned = PruneInvisible(pruneEps);

        SizeScale = fineScale; SizeFloor = fineFloor; UseEdgeSampling = FineSampleByEdge;
        int before = AppliedLayers;
        // 第三阶段（可选）：撤掉重点区倾斜，按误差补一遍，把"只照顾眼睛"造成的
        // 全局损伤补回来。repairShare 是留给它的总预算比例。
        int eyeTarget = repairShare > 0 ? totalLayers - (int)(totalLayers * repairShare) : totalLayers;
        Fit(eyeTarget, candidates, mutations);
        if (repairShare > 0)
        {
            EyeBox = null; UseEdgeSampling = false;
            Fit(totalLayers, candidates, mutations);
        }
        return (pruned, AppliedLayers - before);
    }

    /// <summary>
    /// 从后往前扫一遍，按「可见贡献」判定图元是否已被后来者完全盖住。
    /// 逆序遍历时维护透射率 T（后续图元还剩多少空间），第 i 个图元在像素上的
    /// 可见贡献就是 w_i·T；T 里已经接近 0 的地方，这个图元加了等于没加。
    /// 一次遍历即可，不需要逐个试删。
    /// </summary>
    public int PruneInvisible(double eps)
    {
        if (_shapes.Count == 0) return 0;
        var trans = new double[_w * _h];
        Array.Fill(trans, 1.0);
        var keep = new bool[_shapes.Count];
        Array.Fill(keep, true);

        double support = _k.Support;
        for (int i = _shapes.Count - 1; i >= 0; i--)
        {
            var s = _shapes[i];
            var g0 = MakeGeom(s, 0, 0);
            var (x0, y0, x1, y1) = Bounds(g0, _w, _h, 0);
            double rMin = Math.Min(g0.A, g0.B);

            double sumW = 0, sumWT = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double g = WeightAt(g0, _k, x + 0.5, y + 0.5);
                    if (g <= 1e-6) continue;
                    double w = s.A * g;
                    sumW += w;
                    sumWT += w * trans[y * _w + x];
                }

            if (sumW > 0 && sumWT / sumW < eps) keep[i] = false;

            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int p = y * _w + x;
                    if (trans[p] <= 0) continue;
                    double g = WeightAt(g0, _k, x + 0.5, y + 0.5);
                    if (g <= 1e-6) continue;
                    trans[p] *= (1.0 - s.A * g);
                }
        }

        int removed = 0;
        for (int i = _shapes.Count - 1; i >= 0; i--)
            if (!keep[i]) { _shapes.RemoveAt(i); removed++; }
        PrunedCount += removed;
        RebuildCanvas();
        return removed;
    }

    /// <summary>按当前 _shapes 从底色重画一遍画布，并重算总误差。</summary>
    public void RebuildCanvas()
    {
        FillCanvas(0, 0, 0);
        AppliedLayers = 0;
        foreach (var s in _shapes)
        {
            if (s.Type == "pair")
            {
                var (ddx, ddy) = PairOffset(s);
                Blit(s, -ddx, -ddy, s.R, s.G, s.B);
                Blit(s, +ddx, +ddy, s.R2, s.G2, s.B2);
                AppliedLayers += 2;
            }
            else
            {
                Blit(s, 0, 0, s.R, s.G, s.B);
                AppliedLayers += 1;
            }
        }
        _total = ComputeTotalSSD();
        _gridDirty = true;
    }

    ShapeData? TryOneShape(int maxShapes, int candidates, int mutations)
    {
        var cands = new ShapeData[candidates];
        int n = 0;
        for (int i = 0; i < candidates; i++)
        {
            var s = RandomShape(maxShapes);
            if (s != null) cands[n++] = s;
        }
        if (n == 0) return null;

        var results = new EvalResult[n];
        Parallel.For(0, n, i => results[i] = Evaluate(cands[i]));

        int bestIdx = -1;
        double bestSSD = double.MaxValue;
        for (int i = 0; i < n; i++)
            if (results[i].Ok && results[i].NewTotalSSD < bestSSD)
            {
                bestSSD = results[i].NewTotalSSD;
                bestIdx = i;
            }
        if (bestIdx < 0) return null;

        var best = results[bestIdx].Shape;
        for (int j = 0; j < mutations; j++)
        {
            var m = Mutate(best);
            var r = Evaluate(m);
            if (r.Ok && r.NewTotalSSD < bestSSD) { bestSSD = r.NewTotalSSD; best = r.Shape; }
        }

        if (bestSSD >= _total) return null;
        Apply(best);
        // 全量对账不必每步都做：像素取整造成的漂移 300 步才 0.1%，
        // 每 ResyncEvery 步对齐一次即可（实测这是第二大串行开销，占 12.6% 墙钟）。
        if (++_sinceResync >= ResyncEvery)
        {
            long rt = Profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            _total = ComputeTotalSSD();
            if (Profile) _tResync += System.Diagnostics.Stopwatch.GetTimestamp() - rt;
            _sinceResync = 0;
        }
        return best;
    }

    // ---- 候选生成 ----

    ShapeData? RandomShape(int maxShapes)
    {
        var (x, y) = SamplePosition();
        double progress = AppliedLayers / (double)Math.Max(1, maxShapes);
        double sizeMult = Math.Max(SizeFloor, (1.0 - progress * 0.55) * SizeScale);
        double minDim = Math.Min(_w, _h);

        int types = EnablePair ? 4 : 3;
        int type = _rng.Next(types);
        return type switch
        {
            0 => new ShapeData
            {
                Type = "circle", X = x, Y = y,
                Radius = Math.Max(2, (4 + _rng.NextDouble() * minDim * 0.2) * sizeMult),
            },
            1 => new ShapeData
            {
                Type = "ellipse", X = x, Y = y,
                Rx = Math.Max(2, (5 + _rng.NextDouble() * _w * 0.16) * sizeMult),
                Ry = Math.Max(2, (3 + _rng.NextDouble() * _h * 0.16) * sizeMult),
                Angle = _rng.NextDouble() * Math.PI,
            },
            2 => new ShapeData
            {
                Type = "line", X = x, Y = y,
                Rx = Math.Max(4, (15 + _rng.NextDouble() * minDim * 0.35) * sizeMult),
                Ry = Math.Max(1, (1.5 + _rng.NextDouble() * 3) * sizeMult),
                Angle = LocalGradientAngle(x, y),
            },
            3 => new ShapeData
            {
                Type = "pair", X = x, Y = y,
                Rx = Math.Max(4, (15 + _rng.NextDouble() * minDim * 0.35) * sizeMult),
                Ry = Math.Max(1.5, (1.5 + _rng.NextDouble() * 2.5) * sizeMult),
                Angle = LocalGradientAngle(x, y),
                OffsetAlong = _rng.NextDouble() < 0.25,
                Offset = Math.Max(0.6, (0.3 + _rng.NextDouble() * 0.8) * sizeMult),
            },
            _ => null,
        };
    }

    ShapeData Mutate(ShapeData s)
    {
        var n = s.Clone();
        const double posStr = 0.3, sizeStr = 0.3;
        switch (n.Type)
        {
            case "circle":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Radius * posStr * 2, 0, _w);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Radius * posStr * 2, 0, _h);
                n.Radius = Math.Max(2, n.Radius * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                break;
            case "ellipse":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Rx * posStr * 2, 0, _w);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Ry * posStr * 2, 0, _h);
                n.Rx = Math.Max(2, n.Rx * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Ry = Math.Max(2, n.Ry * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Angle += (_rng.NextDouble() - 0.5) * 0.8;
                break;
            case "line":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Rx * posStr * 2, 0, _w);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Ry * posStr * 2, 0, _h);
                n.Rx = Math.Max(5, n.Rx * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Ry = Math.Max(1, n.Ry * (1 + (_rng.NextDouble() - 0.5) * 0.5));
                n.Angle += (_rng.NextDouble() - 0.5) * 0.6;
                break;
            case "pair":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Rx * posStr * 2, 0, _w);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Ry * posStr * 2, 0, _h);
                n.Rx = Math.Max(5, n.Rx * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Ry = Math.Max(1, n.Ry * (1 + (_rng.NextDouble() - 0.5) * 0.5));
                n.Offset = Math.Max(0.4, n.Offset * (1 + (_rng.NextDouble() - 0.5) * 0.6));
                n.Angle += (_rng.NextDouble() - 0.5) * 0.5;
                break;
        }
        return n;
    }

    // ---- 采样网格 ----

    void BuildGrid()
    {
        _gw = (_w + GridSize - 1) / GridSize;
        _gh = (_h + GridSize - 1) / GridSize;
        if (_grid.Length != _gw * _gh) _grid = new double[_gw * _gh];
        for (int gy = 0; gy < _gh; gy++)
            for (int gx = 0; gx < _gw; gx++)
            {
                int x0 = gx * GridSize, x1 = Math.Min(x0 + GridSize, _w);
                int y0 = gy * GridSize, y1 = Math.Min(y0 + GridSize, _h);
                double sum = 0; int cnt = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int o = (y * _w + x) * 4;
                        double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                        sum += db * db + dg * dg + dr * dr;
                        cnt++;
                    }
                _grid[gy * _gw + gx] = cnt > 0 ? sum / cnt : 0;
            }
        _gridDirty = false;
    }

    /// <summary>细节密度：每格的亮度梯度均值。用来把预算往面/线稿这类地方推。</summary>
    void BuildEdgeGrid()
    {
        _gw = (_w + GridSize - 1) / GridSize;
        _gh = (_h + GridSize - 1) / GridSize;
        _edgeGrid = new double[_gw * _gh];
        for (int gy = 0; gy < _gh; gy++)
            for (int gx = 0; gx < _gw; gx++)
            {
                int x0 = Math.Max(1, gx * GridSize), x1 = Math.Min(_w - 1, (gx + 1) * GridSize);
                int y0 = Math.Max(1, gy * GridSize), y1 = Math.Min(_h - 1, (gy + 1) * GridSize);
                double sum = 0; int cnt = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        double gxv = Math.Abs(Lum(_t, (y * _w + x) * 4) - Lum(_t, (y * _w + x - 1) * 4));
                        double gyv = Math.Abs(Lum(_t, (y * _w + x) * 4) - Lum(_t, ((y - 1) * _w + x) * 4));
                        sum += Math.Max(gxv, gyv);
                        cnt++;
                    }
                _edgeGrid[gy * _gw + gx] = cnt > 0 ? sum / cnt : 0;
            }
    }

    /// <summary>
    /// 只重算这个图元包围盒覆盖到的网格单元。
    /// 原先每加一个图元就 BuildGrid() 全图重扫一遍（O(整图)），实测占 14% 墙钟，
    /// 而且是串行的——Amdahl 直接把并行度按住。
    /// </summary>
    private void RefreshGridFor(ShapeData shape)
    {
        if (_grid.Length == 0 || _gw <= 0) { _gridDirty = true; return; }
        var g = MakeGeom(shape, 0, 0);
        var (x0, y0, x1, y1) = Bounds(g, _w, _h, shape.Type == "pair" ? shape.Offset : 0);
        if (x1 <= x0 || y1 <= y0) return;

        int gx0 = Math.Max(0, x0 / GridSize), gx1 = Math.Min(_gw - 1, (x1 - 1) / GridSize);
        int gy0 = Math.Max(0, y0 / GridSize), gy1 = Math.Min(_gh - 1, (y1 - 1) / GridSize);

        for (int gy = gy0; gy <= gy1; gy++)
            for (int gx = gx0; gx <= gx1; gx++)
            {
                int cx0 = gx * GridSize, cx1 = Math.Min(cx0 + GridSize, _w);
                int cy0 = gy * GridSize, cy1 = Math.Min(cy0 + GridSize, _h);
                double sum = 0; int cnt = 0;
                for (int y = cy0; y < cy1; y++)
                    for (int x = cx0; x < cx1; x++)
                    {
                        int o = (y * _w + x) * 4;
                        double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                        sum += db * db + dg * dg + dr * dr;
                        cnt++;
                    }
                _grid[gy * _gw + gx] = cnt > 0 ? sum / cnt : 0;
            }
    }

    (double x, double y) SamplePosition()
    {
        if (EyeBox is { } box && _rng.NextDouble() < EyeShare)
            return (box.X + _rng.NextDouble() * box.Width, box.Y + _rng.NextDouble() * box.Height);
        if (UseEdgeSampling && _edgeGrid.Length > 0) return Roulette(_edgeGrid);
        if (_gridDirty)
        {
            long gt = Profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            BuildGrid();
            if (Profile) _tGrid += System.Diagnostics.Stopwatch.GetTimestamp() - gt;
        }
        return Roulette(_grid);
    }

    (double x, double y) Roulette(double[] weights)
    {
        double total = 0;
        for (int i = 0; i < weights.Length; i++) total += weights[i];
        if (total < 1e-9) return (_rng.NextDouble() * _w, _rng.NextDouble() * _h);
        double r = _rng.NextDouble() * total, acc = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (acc >= r)
            {
                int gx = i % _gw, gy = i / _gw;
                return (Math.Clamp((gx + _rng.NextDouble()) * GridSize, 0, _w - 1),
                        Math.Clamp((gy + _rng.NextDouble()) * GridSize, 0, _h - 1));
            }
        }
        return (_rng.NextDouble() * _w, _rng.NextDouble() * _h);
    }

    double LocalGradientAngle(double x, double y)
    {
        int ix = Math.Clamp((int)x, 1, _w - 2);
        int iy = Math.Clamp((int)y, 1, _h - 2);
        double gx = 0, gy = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int o = ((iy + dy) * _w + (ix + dx)) * 4;
                double lum = _t[o] * 0.114 + _t[o + 1] * 0.587 + _t[o + 2] * 0.299;
                gx += lum * dx; gy += lum * dy;
            }
        if (gx * gx + gy * gy < 0.01) return _rng.NextDouble() * Math.PI;
        return Math.Atan2(gy, gx) + Math.PI / 2;
    }

    // ---- 几何 ----

    readonly record struct Geom(double Cos, double Sin, double A, double B,
                               string Type, double X, double Y, double Radius);

    static Geom MakeGeom(ShapeData s, double dx, double dy)
    {
        if (s.Type == "circle")
            return new Geom(1, 0, s.Radius, s.Radius, "circle", s.X + dx, s.Y + dy, s.Radius);
        return new Geom(Math.Cos(s.Angle), Math.Sin(s.Angle),
                        Math.Max(1e-6, s.Rx), Math.Max(1e-6, s.Ry), s.Type, s.X + dx, s.Y + dy, 0);
    }

    static (double dx, double dy) PairOffset(ShapeData s)
    {
        double c = Math.Cos(s.Angle), si = Math.Sin(s.Angle);
        double half = s.Offset * 0.5;
        return s.OffsetAlong ? (c * half, si * half) : (-si * half, c * half);
    }

    static double Q(in Geom g, double px, double py)
    {
        double dx = px - g.X, dy = py - g.Y;
        if (g.Type == "circle") return (dx * dx + dy * dy) / (g.A * g.A);
        double u = dx * g.Cos + dy * g.Sin;
        double v = -dx * g.Sin + dy * g.Cos;
        return (u * u) / (g.A * g.A) + (v * v) / (g.B * g.B);
    }

    /// <summary>
    /// 求某像素上的核权重。一次算出 q / u / v / A / B 交给核，
    /// 抗锯齿核需要它们把 q 换成像素距离；其余核只用 q。
    /// </summary>
    static double WeightAt(in Geom g, Kernel k, double px, double py)
    {
        double dx = px - g.X, dy = py - g.Y;
        double u, v, q;
        if (g.Type == "circle")
        {
            u = dx; v = dy;
            q = (dx * dx + dy * dy) / (g.A * g.A);
        }
        else
        {
            u = dx * g.Cos + dy * g.Sin;
            v = -dx * g.Sin + dy * g.Cos;
            q = (u * u) / (g.A * g.A) + (v * v) / (g.B * g.B);
        }
        if (q > k.Support) return 0;
        return k.G(new KernelArgs(q, Math.Max(1e-6, g.A), Math.Max(1e-6, g.B), u, v));
    }

    static (int x0, int y0, int x1, int y1) Bounds(in Geom g, int w, int h, double pad)
    {
        int x0, y0, x1, y1;
        if (g.Type == "circle")
        {
            x0 = (int)(g.X - g.Radius); y0 = (int)(g.Y - g.Radius);
            x1 = (int)Math.Ceiling(g.X + g.Radius); y1 = (int)Math.Ceiling(g.Y + g.Radius);
        }
        else
        {
            double ca = Math.Abs(g.Cos), sa = Math.Abs(g.Sin);
            double bw = g.A * ca + g.B * sa, bh = g.A * sa + g.B * ca;
            x0 = (int)(g.X - bw); y0 = (int)(g.Y - bh);
            x1 = (int)Math.Ceiling(g.X + bw); y1 = (int)Math.Ceiling(g.Y + bh);
        }
        pad += 2;
        return (Math.Max(0, x0 - (int)pad), Math.Max(0, y0 - (int)pad),
                Math.Min(w, x1 + (int)pad), Math.Min(h, y1 + (int)pad));
    }

    // ---- 评估 ----

    EvalResult Evaluate(ShapeData shape)
        => shape.Type == "pair" ? EvaluatePair(shape) : EvaluateSingle(shape);

    EvalResult EvaluateSingle(ShapeData shape)
    {
        var g0 = MakeGeom(shape, 0, 0);
        var (x0, y0, x1, y1) = Bounds(g0, _w, _h, 0);
        if (x1 <= x0 || y1 <= y0) return default;

        double sgg = 0;
        double sgdR = 0, sgdG = 0, sgdB = 0;
        double sggCR = 0, sggCG = 0, sggCB = 0;
        double sggCRR = 0, sggCGG = 0, sggCBB = 0;
        double sgCdR = 0, sgCdG = 0, sgCdB = 0;
        double sd2R = 0, sd2G = 0, sd2B = 0;
        double oldBBox = 0;

        var kk = (LineKernel is not null && g0.Type == "line") ? LineKernel! : _k;
        double support = kk.Support;
        double rMin = Math.Min(g0.A, g0.B);

        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int o = (y * _w + x) * 4;
                double cb = _c[o], cg = _c[o + 1], cr = _c[o + 2];
                double db = _t[o] - cb, dg = _t[o + 1] - cg, dr = _t[o + 2] - cr;
                oldBBox += db * db + dg * dg + dr * dr;

                double g = WeightAt(g0, kk, x + 0.5, y + 0.5);
                if (g <= 1e-6) continue;

                double g2 = g * g;
                sd2R += dr * dr; sd2G += dg * dg; sd2B += db * db;
                sgg += g2;
                sgdR += g * dr; sgdG += g * dg; sgdB += g * db;
                sggCR += g2 * cr; sggCG += g2 * cg; sggCB += g2 * cb;
                sggCRR += g2 * cr * cr; sggCGG += g2 * cg * cg; sggCBB += g2 * cb * cb;
                sgCdR += g * cr * dr; sgCdG += g * cg * dg; sgCdB += g * cb * db;
            }

        if (sgg < 1e-9) return default;
        double sd2In = sd2R + sd2G + sd2B;
        if (sd2In <= 0) return default;

        double sggCC = sggCRR + sggCGG + sggCBB;
        double A = (sggCR * sgdR + sggCG * sgdG + sggCB * sgdB) / sgg;
        double B = (sggCR * sggCR + sggCG * sggCG + sggCB * sggCB) / sgg;
        double Sd = sgCdR + sgCdG + sgCdB;
        double den = sggCC - B;
        double alpha = Math.Abs(den) > 1e-9 ? (A - Sd) / den : 0.5;
        alpha = Math.Clamp(alpha, 0.01, 0.99);

        var (r0, gv0, b0) = SolveColor(alpha);
        var (sR, sG, sB) = ClampColor(r0, gv0, b0);
        alpha = SolveAlpha(sR, sG, sB, alpha);
        alpha = Math.Clamp(alpha, 0.01, 0.99);
        var (r1, gv1, b1) = SolveColor(alpha);
        (sR, sG, sB) = ClampColor(r1, gv1, b1);

        double eIn = Chan(sd2R, sgdR, sgCdR, sggCR, sggCRR, alpha, sR)
                   + Chan(sd2G, sgdG, sgCdG, sggCG, sggCGG, alpha, sG)
                   + Chan(sd2B, sgdB, sgCdB, sggCB, sggCBB, alpha, sB);

        shape.R = (int)sR; shape.G = (int)sG; shape.B = (int)sB; shape.A = alpha;

        double newSSD = (oldBBox - sd2In) + eIn;
        if (oldBBox - newSSD <= 0) return default;

        return new EvalResult { Shape = shape, NewTotalSSD = _total - oldBBox + newSSD, Ok = true };

        double Chan(double sd2, double sgd, double sgCd, double sggC, double sggCCc, double a, double s)
            => sd2 - 2 * a * s * sgd + 2 * a * sgCd
                 + a * a * s * s * sgg - 2 * a * a * s * sggC + a * a * sggCCc;

        (double, double, double) SolveColor(double a)
            => ((sgdR + sggCR * a) / (sgg * a),
                (sgdG + sggCG * a) / (sgg * a),
                (sgdB + sggCB * a) / (sgg * a));

        double SolveAlpha(double r, double g, double b, double fallback)
        {
            double num = r * sgdR - sgCdR + g * sgdG - sgCdG + b * sgdB - sgCdB;
            double dd = r * r * sgg - 2 * r * sggCR + sggCRR
                      + g * g * sgg - 2 * g * sggCG + sggCGG
                      + b * b * sgg - 2 * b * sggCB + sggCBB;
            return dd > 1e-9 ? num / dd : fallback;
        }

        static (double, double, double) ClampColor(double r, double g, double b)
            => (Math.Clamp(Math.Round(r), 0, 255), Math.Clamp(Math.Round(g), 0, 255),
                Math.Clamp(Math.Round(b), 0, 255));
    }

    EvalResult EvaluatePair(ShapeData shape)
    {
        var (ddx, ddy) = PairOffset(shape);
        var gA = MakeGeom(shape, -ddx, -ddy);
        var gB = MakeGeom(shape, +ddx, +ddy);
        var bb = Bounds(gA, _w, _h, shape.Offset);
        var bb2 = Bounds(gB, _w, _h, shape.Offset);
        int x0 = Math.Min(bb.x0, bb2.x0), y0 = Math.Min(bb.y0, bb2.y0);
        int x1 = Math.Max(bb.x1, bb2.x1), y1 = Math.Max(bb.y1, bb2.y1);
        if (x1 <= x0 || y1 <= y0) return default;

        double support = _k.Support;
        double rMinA = Math.Min(gA.A, gA.B);
        double rMinB = Math.Min(gB.A, gB.B);

        double oldBBox = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int o = (y * _w + x) * 4;
                double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                oldBBox += db * db + dg * dg + dr * dr;
            }
        if (oldBBox <= 0) return default;

        EvalResult best = default;
        double bestSSD = double.MaxValue;

        foreach (double alpha in PairAlphas)
        {
            double k1uR = 0, k1uG = 0, k1uB = 0;
            double k2uR = 0, k2uG = 0, k2uB = 0;
            double k11R = 0, k11G = 0, k11B = 0;
            double k22R = 0, k22G = 0, k22B = 0;
            double k12R = 0, k12G = 0, k12B = 0;
            double uuR = 0, uuG = 0, uuB = 0;

            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double px = x + 0.5, py = y + 0.5;
                    double ga = WeightAt(gA, _k, px, py);
                    double gb = WeightAt(gB, _k, px, py);
                    if (ga <= 1e-6 && gb <= 1e-6) continue;

                    int o = (y * _w + x) * 4;
                    double cb = _c[o], cg = _c[o + 1], cr = _c[o + 2];
                    double tb = _t[o], tg = _t[o + 1], tr = _t[o + 2];

                    double a = alpha * ga, b = alpha * gb;
                    double k0 = (1 - a) * (1 - b), k1 = (1 - b) * a, k2 = b;

                    double uR = tr - k0 * cr, uG = tg - k0 * cg, uB = tb - k0 * cb;
                    k1uR += k1 * uR; k1uG += k1 * uG; k1uB += k1 * uB;
                    k2uR += k2 * uR; k2uG += k2 * uG; k2uB += k2 * uB;
                    k11R += k1 * k1; k11G += k1 * k1; k11B += k1 * k1;
                    k22R += k2 * k2; k22G += k2 * k2; k22B += k2 * k2;
                    k12R += k1 * k2; k12G += k1 * k2; k12B += k1 * k2;
                    uuR += uR * uR; uuG += uG * uG; uuB += uB * uB;
                }

            if (k11R < 1e-9) continue;

            var (saR, sbR) = Solve2(k1uR, k2uR, k11R, k22R, k12R);
            var (saG, sbG) = Solve2(k1uG, k2uG, k11G, k22G, k12G);
            var (saB, sbB) = Solve2(k1uB, k2uB, k11B, k22B, k12B);
            (saR, saG, saB) = ClampColor(saR, saG, saB);
            (sbR, sbG, sbB) = ClampColor(sbR, sbG, sbB);

            double eIn = 0;
            eIn += uuR - 2 * saR * k1uR - 2 * sbR * k2uR
                       + saR * saR * k11R + 2 * saR * sbR * k12R + sbR * sbR * k22R;
            eIn += uuG - 2 * saG * k1uG - 2 * sbG * k2uG
                       + saG * saG * k11G + 2 * saG * sbG * k12G + sbG * sbG * k22G;
            eIn += uuB - 2 * saB * k1uB - 2 * sbB * k2uB
                       + saB * saB * k11B + 2 * saB * sbB * k12B + sbB * sbB * k22B;

            double sd2In = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double px = x + 0.5, py = y + 0.5;
                    double ga = WeightAt(gA, _k, px, py);
                    double gb = WeightAt(gB, _k, px, py);
                    if (ga <= 1e-6 && gb <= 1e-6) continue;
                    int o = (y * _w + x) * 4;
                    double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                    sd2In += db * db + dg * dg + dr * dr;
                }

            double newSSD = (oldBBox - sd2In) + eIn;
            double ssd = _total - oldBBox + newSSD;
            if (ssd < bestSSD && oldBBox - newSSD > 0)
            {
                bestSSD = ssd;
                var s2 = shape.Clone();
                s2.A = alpha;
                s2.R = (int)saR; s2.G = (int)saG; s2.B = (int)saB;
                s2.R2 = (int)sbR; s2.G2 = (int)sbG; s2.B2 = (int)sbB;
                best = new EvalResult { Shape = s2, NewTotalSSD = ssd, Ok = true };
            }
        }

        return best;

        static (double, double) Solve2(double k1u, double k2u, double k11, double k22, double k12)
        {
            double det = k11 * k22 - k12 * k12;
            if (Math.Abs(det) < 1e-9) return (k1u / Math.Max(1e-9, k11), 0);
            return ((k1u * k22 - k2u * k12) / det, (k11 * k2u - k12 * k1u) / det);
        }

        static (double, double, double) ClampColor(double r, double g, double b)
            => (Math.Clamp(Math.Round(r), 0, 255), Math.Clamp(Math.Round(g), 0, 255),
                Math.Clamp(Math.Round(b), 0, 255));
    }

    // ---- 应用 ----

    void Apply(ShapeData shape)
    {
        if (shape.Type == "pair")
        {
            var (ddx, ddy) = PairOffset(shape);
            Blit(shape, -ddx, -ddy, shape.R, shape.G, shape.B);
            Blit(shape, +ddx, +ddy, shape.R2, shape.G2, shape.B2);
            AppliedLayers += 2;
            RefreshGridFor(shape);
            return;
        }
        Blit(shape, 0, 0, shape.R, shape.G, shape.B);
        AppliedLayers += 1;
        RefreshGridFor(shape);
    }

    void Blit(ShapeData shape, double dx, double dy, int sr, int sg, int sb)
    {
        var g0 = MakeGeom(shape, dx, dy);
        var (x0, y0, x1, y1) = Bounds(g0, _w, _h, shape.Type == "pair" ? shape.Offset : 0);
        double a = shape.A;
        var kk = (LineKernel is not null && g0.Type == "line") ? LineKernel! : _k;
        double support = kk.Support;
        double rMin = Math.Min(g0.A, g0.B);

        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                double g = WeightAt(g0, kk, x + 0.5, y + 0.5);
                if (g <= 1e-6) continue;
                double w = a * g;
                int o = (y * _w + x) * 4;
                _c[o] = (byte)Math.Round(_c[o] + w * (sb - _c[o]));
                _c[o + 1] = (byte)Math.Round(_c[o + 1] + w * (sg - _c[o + 1]));
                _c[o + 2] = (byte)Math.Round(_c[o + 2] + w * (sr - _c[o + 2]));
            }
    }

    // ---- 统计 ----

    /// <summary>目标图平均色，用作初始画布。</summary>
    public (byte b, byte g, byte r) MeanColor()
    {
        long sb = 0, sg = 0, sr = 0; long n = (long)_w * _h;
        for (int i = 0; i < _t.Length; i += 4) { sb += _t[i]; sg += _t[i + 1]; sr += _t[i + 2]; }
        return ((byte)(sb / n), (byte)(sg / n), (byte)(sr / n));
    }

    /// <summary>把累计的串行段 ticks 换算成毫秒。</summary>
    public void FlushProfile()
    {
        double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        MsResync = _tResync * f;
        MsGrid = _tGrid * f;
    }

    public double Rmse => Math.Sqrt(ComputeTotalSSD() / (_w * _h * 3.0));
    public double Psnr => Rmse <= 1e-9 ? 99 : 20 * Math.Log10(255.0 / Rmse);
    public double TotalError => _total;
    public double InitialError => _initial;

    /// <summary>指定矩形内的 rmse，用来衡量"视觉重点区"的拟合质量。</summary>
    public double RmseIn(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(_w, x1); y1 = Math.Min(_h, y1);
        double sum = 0; long n = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int o = (y * _w + x) * 4;
                double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                sum += db * db + dg * dg + dr * dr;
                n += 3;
            }
        return n > 0 ? Math.Sqrt(sum / n) : 0;
    }

    public double EdgeRmse()
    {
        double sum = 0; int n = 0;
        for (int y = 1; y < _h - 1; y++)
            for (int x = 1; x < _w - 1; x++)
            {
                int o = (y * _w + x) * 4;
                double l0 = Lum(_t, o);
                double gx = Math.Abs(l0 - Lum(_t, o - 4));
                double gy = Math.Abs(l0 - Lum(_t, o - _w * 4));
                if (Math.Max(gx, gy) < 22) continue;
                double db = _t[o] - _c[o], dg = _t[o + 1] - _c[o + 1], dr = _t[o + 2] - _c[o + 2];
                sum += db * db + dg * dg + dr * dr;
                n += 3;
            }
        return n > 0 ? Math.Sqrt(sum / n) : 0;
    }

    static double Lum(byte[] b, int o) => b[o] * 0.114 + b[o + 1] * 0.587 + b[o + 2] * 0.299;

    /// <summary>
    /// 亮度 SSIM（11×11 高斯窗，σ=1.5）。加它是因为这类拟合里
    /// PSNR 和肉眼常常打架：PSNR 奖励"大面积抹平"，SSIM 对结构更敏感。
    /// </summary>
    public double Ssim()
    {
        const int R = 5;
        const double C1 = 6.5025, C2 = 58.5225;   // (0.01*255)^2, (0.03*255)^2
        var kern = new double[2 * R + 1];
        double sum = 0;
        for (int i = -R; i <= R; i++) { kern[i + R] = Math.Exp(-(i * i) / (2 * 1.5 * 1.5)); sum += kern[i + R]; }
        for (int i = 0; i < kern.Length; i++) kern[i] /= sum;

        int w = _w, h = _h;
        var t = new double[w * h];
        var c = new double[w * h];
        for (int i = 0; i < w * h; i++) { t[i] = Lum(_t, i * 4); c[i] = Lum(_c, i * 4); }

        double total = 0; long n = 0;
        for (int y = R; y < h - R; y += 2)
            for (int x = R; x < w - R; x += 2)
            {
                double muT = 0, muC = 0, eTT = 0, eCC = 0, eTC = 0;
                for (int j = -R; j <= R; j++)
                {
                    double ky = kern[j + R];
                    int row = (y + j) * w;
                    for (int i = -R; i <= R; i++)
                    {
                        double wgt = ky * kern[i + R];
                        double tv = t[row + x + i], cv = c[row + x + i];
                        muT += wgt * tv; muC += wgt * cv;
                        eTT += wgt * tv * tv; eCC += wgt * cv * cv; eTC += wgt * tv * cv;
                    }
                }
                double vT = eTT - muT * muT, vC = eCC - muC * muC, cov = eTC - muT * muC;
                double s = ((2 * muT * muC + C1) * (2 * cov + C2))
                         / ((muT * muT + muC * muC + C1) * (vT + vC + C2));
                total += s; n++;
            }
        return n > 0 ? total / n : 0;
    }

    double ComputeTotalSSD()
    {
        double sum = 0;
        for (int i = 0; i < _t.Length; i += 4)
        {
            double db = _t[i] - _c[i], dg = _t[i + 1] - _c[i + 1], dr = _t[i + 2] - _c[i + 2];
            sum += db * db + dg * dg + dr * dr;
        }
        return sum;
    }

    public Bitmap ToBitmap() => BytesToBitmap(_c);

    public Bitmap TargetBitmap() => BytesToBitmap(_t);

    public static Bitmap RenderScaled(IReadOnlyList<ShapeData> shapes, int w, int h, double k,
                                      Kernel kernel, byte bgB = 0, byte bgG = 0, byte bgR = 0)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4) { buf[i] = bgB; buf[i + 1] = bgG; buf[i + 2] = bgR; buf[i + 3] = 255; }

        double support = kernel.Support;
        foreach (var src in shapes)
        {
            var s = src.Clone();
            s.X *= k; s.Y *= k; s.Radius *= k; s.Rx *= k; s.Ry *= k;
            if (s.Type == "pair") s.Offset *= k;
            var g0 = MakeGeom(s, 0, 0);
            var (x0, y0, x1, y1) = Bounds(g0, w, h, s.Type == "pair" ? s.Offset : 0);
            double a = s.A;
            int sr = s.R, sg = s.G, sb = s.B;
            double rMin = Math.Min(g0.A, g0.B);

            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double g = WeightAt(g0, kernel, x + 0.5, y + 0.5);
                    if (g <= 1e-6) continue;
                    double wgt = a * g;
                    int o = (y * w + x) * 4;
                    buf[o] = (byte)Math.Round(buf[o] + wgt * (sb - buf[o]));
                    buf[o + 1] = (byte)Math.Round(buf[o + 1] + wgt * (sg - buf[o + 1]));
                    buf[o + 2] = (byte)Math.Round(buf[o + 2] + wgt * (sr - buf[o + 2]));
                }
        }

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(buf, 0, d.Scan0, buf.Length); }
        finally { bmp.UnlockBits(d); }
        return bmp;
    }

    public static string ShapesToJson(IReadOnlyList<ShapeData> shapes, int w, int h)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"canvas\":[").Append(w).Append(',').Append(h).Append("],\"shapes\":[");
        for (int i = 0; i < shapes.Count; i++)
        {
            var s = shapes[i];
            if (i > 0) sb.Append(',');
            sb.Append('{').Append($"\"t\":\"{s.Type}\",\"x\":{s.X:F2},\"y\":{s.Y:F2}");
            if (s.Type == "circle") sb.Append($",\"r\":{s.Radius:F2}");
            else sb.Append($",\"rx\":{s.Rx:F2},\"ry\":{s.Ry:F2},\"a\":{s.Angle:F4}");
            sb.Append($",\"rgb\":[{s.R},{s.G},{s.B}],\"alpha\":{s.A:F3}");
            if (s.Type == "pair")
                sb.Append($",\"rgb2\":[{s.R2},{s.G2},{s.B2}],\"off\":{s.Offset:F2},\"along\":{(s.OffsetAlong ? 1 : 0)}");
            sb.Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    Bitmap BytesToBitmap(byte[] buf)
    {
        var bmp = new Bitmap(_w, _h, PixelFormat.Format32bppArgb);
        var d = bmp.LockBits(new Rectangle(0, 0, _w, _h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(buf, 0, d.Scan0, buf.Length); }
        finally { bmp.UnlockBits(d); }
        return bmp;
    }

    void FillCanvas(byte b, byte g, byte r)
    {
        for (int i = 0; i < _c.Length; i += 4) { _c[i] = b; _c[i + 1] = g; _c[i + 2] = r; _c[i + 3] = 255; }
    }

    static byte[] ToBytes(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var buf = new byte[w * h * 4];
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
                Marshal.Copy(d.Scan0 + y * d.Stride, buf, y * w * 4, w * 4);
        }
        finally { bmp.UnlockBits(d); }
        return buf;
    }

    static (Bitmap, int, int) Resize(Bitmap src, int maxDim)
    {
        if (maxDim <= 0 || Math.Max(src.Width, src.Height) <= maxDim) return (src, src.Width, src.Height);
        double k = maxDim / (double)Math.Max(src.Width, src.Height);
        int w = Math.Max(1, (int)Math.Round(src.Width * k));
        int h = Math.Max(1, (int)Math.Round(src.Height * k));
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.DrawImage(src, new Rectangle(0, 0, w, h));
        return (dst, w, h);
    }
}
