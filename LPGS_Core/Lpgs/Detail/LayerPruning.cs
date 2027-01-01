using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>
/// Remove a specified number of layers without changing the parameters or order of
/// survivors. A layer's cost is the predicted change in final SSD if we omit it.
/// Later layers attenuate its delta by their residual transmission. Recheck affected
/// choices as we remove earlier strokes so duplicate paint is not all removed at once.
/// </summary>
internal sealed class LayerPruning
{
    private readonly int _w, _h;
    private readonly LayerRaster _raster;
    private readonly Vector4[] _target, _canvas, _prefix;
    private readonly double[] _depth;
    private readonly CancellationToken _token;

    public LayerPruning(int width, int height, int pad, byte[] source, FittingSettings settings, CancellationToken token)
    {
        _w = width;
        _h = height;
        _raster = new LayerRaster(width, height, pad, settings);
        _token = token;
        int length = checked(width * height);
        _target = new Vector4[length];
        _canvas = new Vector4[length];
        _prefix = new Vector4[length];
        _depth = new double[length];
        for (int i = 0; i < length; i++)
            _target[i] = _raster.Target(source, i, out _);
    }

    public List<ShapeData> Reduce(List<ShapeData> layers, double ratio, Rectangle? scope,
        bool protectInside = false)
    {
        bool Eligible(ShapeData s) => scope is not { } r ||
            (s.X >= r.Left && s.X < r.Right && s.Y >= r.Top && s.Y < r.Bottom) != protectInside;
        int eligible = layers.Count(Eligible);
        if (eligible == 0 || ratio <= 0) return layers;
        // Reassignment expresses its share as a fraction of the complete budget.
        int pending = Math.Clamp((int)((protectInside ? layers.Count : eligible) * ratio), 1, eligible);
        if (pending == eligible) return layers.Where(s => !Eligible(s)).ToList();

        for (int pass = 0; pending > 0; pass++)
        {
            Array.Fill(_canvas, _raster.Background);
            Array.Clear(_depth);
            foreach (var s in layers) PaintAndCount(s);
            // Compute cost in the original stack. Keep index order as a stable tiebreaker.
            var ranking = new List<(double Cost, int Index)>();
            Array.Fill(_prefix, _raster.Background);
            var suffix = (double[])_depth.Clone();
            for (int i = 0; i < layers.Count; i++)
            {
                bool eligibleLayer = Eligible(layers[i]);
                double cost = Evaluate(layers[i], suffix, eligibleLayer);
                if (eligibleLayer) ranking.Add((cost, i));
                Commit(layers[i], remove: false);
            }
            ranking.Sort();
            var selected = new bool[layers.Count];
            for (int i = 0; i < pending; i++) selected[ranking[i].Index] = true;
            double limit = ranking[pending - 1].Cost;
            // After the first removal the background seen by subsequent layers can
            // change. Reject costly interactions and rank the shorter stack again.
            // A final bounded pass guarantees exactly the requested removal count.
            Array.Fill(_prefix, _raster.Background);
            var keep = new List<ShapeData>(layers.Count - pending);
            for (int i = 0; i < layers.Count; i++)
            {
                double cost = Evaluate(layers[i], _depth, selected[i]);
                bool remove = selected[i] && (pass >= 3 || cost <= limit + 1e-5 * (1 + Math.Abs(limit)));
                Commit(layers[i], remove);
                if (remove) pending--;
                else keep.Add(layers[i]);
            }
            layers = keep;
        }
        return layers;
    }

    private static double OpticalDepth(double alpha) => alpha >= 1 ? 64 : -Math.Log(1 - alpha);
    private static float Visibility(double depth) => depth > 25 ? 0 : (float)Math.Exp(-Math.Max(0, depth));

    private void PaintAndCount(ShapeData shape)
    {
        _token.ThrowIfCancellationRequested();
        var f = new Footprint(shape, _h, _raster.Area);
        for (int y = f.Top; y < f.Bottom; y++)
        {
            var span = f.Row(y, _w);
            for (int x = span.Start; x < span.End; x++)
            {
                double a = shape.A * f.Weight(x, y, _raster.Cone, span);
                if (a <= 0) continue;
                int p = y * _w + x;
                _depth[p] += OpticalDepth(a);
                _canvas[p] = _raster.Blend(_canvas[p], shape, a);
            }
        }
    }

    private double Evaluate(ShapeData shape, double[] suffix, bool measure)
    {
        _token.ThrowIfCancellationRequested();
        var f = new Footprint(shape, _h, _raster.Area);
        double cost = 0;
        for (int y = f.Top; y < f.Bottom; y++)
        {
            var span = f.Row(y, _w);
            for (int x = span.Start; x < span.End; x++)
            {
                double a = shape.A * f.Weight(x, y, _raster.Cone, span);
                if (a <= 0) continue;
                int p = y * _w + x;
                suffix[p] -= OpticalDepth(a);
                if (!measure || suffix[p] > 25) continue;
                var contribution = (_raster.Blend(_prefix[p], shape, a) - _prefix[p]) * Visibility(suffix[p]);
                // |residual - contribution|² - |residual|². For hard RGB use the
                // fitter's small fourth-channel coverage penalty to protect dark ink.
                cost += Vector4.Dot(contribution, contribution - 2 * (_canvas[p] - _target[p]));
            }
        }
        return cost;
    }

    private void Commit(ShapeData shape, bool remove)
    {
        var f = new Footprint(shape, _h, _raster.Area);
        for (int y = f.Top; y < f.Bottom; y++)
        {
            var span = f.Row(y, _w);
            for (int x = span.Start; x < span.End; x++)
            {
                double a = shape.A * f.Weight(x, y, _raster.Cone, span);
                if (a <= 0) continue;
                int p = y * _w + x;
                var after = _raster.Blend(_prefix[p], shape, a);
                if (remove) _canvas[p] -= (after - _prefix[p]) * Visibility(_depth[p]);
                else _prefix[p] = after;
            }
        }
    }
}
