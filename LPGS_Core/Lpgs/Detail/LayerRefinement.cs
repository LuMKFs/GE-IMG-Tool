using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

internal sealed partial class DetailFitter
{
    /// <summary>
    /// Revisit earlier strokes in painter order. Later layers attenuate any change to a pixel
    /// by T = product(1 - opacity * coverage). With the later layers held fixed the same
    /// color solve applies, using the canvas underneath and effective coverage T * g.
    /// </summary>
    public ShapeData[] Refine(ShapeData[] input, int start, int passes, Rectangle[] regions, CancellationToken token)
    {
        if (start >= input.Length || token.IsCancellationRequested) return input;
        // Snapshot all mutable search state. The UI may pause or discard this sweep at any
        // time. No partial canvas or random-number state is published back to the engine.
        var rng = new Random(unchecked(104729 * input.Length + start));
        var canvas = (Vector4[])_canvas.Clone();
        var prefix = new Vector4[_canvas.Length];
        var depth = new double[_canvas.Length];
        var visibility = new float[_canvas.Length];
        var best = input;
        double bestLoss = WeightedError(canvas);
        var alternate = passes >= 4 ? new ResidualSampler(_width, _height) : null;
        double size = Math.Max(1.4, Math.Sqrt(_contentArea / (best.Length + 6)));
        for (int pass = 0; pass < passes; pass++)
        {
            if (alternate != null) RefreshLoss(alternate, canvas);
            Array.Clear(depth);
            Array.Fill(prefix, _background);
            foreach (var shape in best)
            {
                if (token.IsCancellationRequested) return best;
                UpdateLayer(shape, canvas, prefix, depth, visibility, LayerAction.Count);
            }
            for (int i = 0; i < depth.Length; i++) visibility[i] = Transmission(depth[i]);
            var result = (ShapeData[])best.Clone();
            var image = new Rectangle(0, 0, _width, _height);
            for (int i = 0; i < result.Length; i++)
            {
                if (token.IsCancellationRequested) return best;
                var old = best[i];
                UpdateLayer(old, canvas, prefix, depth, visibility, LayerAction.Remove);
                var candidate = old with { };
                if (i >= start)
                {
                    var bounds = regions[i].IsEmpty ? image : regions[i];
                    double gain = EstimateLayer(candidate, canvas, prefix, visibility);
                    if (gain <= 0) candidate = old;
                    // A foreground stroke can hide an older layer almost completely.
                    // Try spending that slot elsewhere, subject to its original ROI
                    // and the same suffix visibility. No layers are added or reordered.
                    if (alternate != null && alternate.Total > 1e-4 && gain < 2 * bestLoss / best.Length)
                    {
                        for (int j = 0; j < 20; j++)
                        {
                            var proposed = Propose(bounds, size, alternate, canvas, rng);
                            double value = EstimateLayer(proposed, canvas, prefix, visibility);
                            if (value <= Math.Max(gain, 1e-6)) continue;
                            candidate = proposed;
                            gain = value;
                        }
                    }
                    // Spend most geometry updates on the fine strokes. Recolor large washes, too.
                    int attempts = new Footprint(candidate, _height, _area).Area <= 6000 ? 12 : 0;
                    for (int trial = 0; trial < attempts; trial++)
                    {
                        var next = Mutate(candidate, bounds, .28 / (1 + pass + .2 * trial), rng);
                        double value = EstimateLayer(next, canvas, prefix, visibility);
                        if (value <= gain) continue;
                        gain = value;
                        candidate = next;
                    }
                    int iterations = alternate == null ? 1 : 3;
                    for (int j = 0; j < iterations; j++)
                    {
                        var step = GeometryStep(candidate, bounds, canvas, prefix, visibility);
                        if (step == null) break;
                        double value = EstimateLayer(step, canvas, prefix, visibility);
                        if (value <= gain) break;
                        candidate = step;
                        gain = value;
                    }
                }
                result[i] = candidate;
                UpdateLayer(candidate, canvas, prefix, depth, visibility, LayerAction.Insert);
            }

            // The linear model ignores per-layer byte rounding. Check the actual replay
            // before publishing an entire sweep and never change the number or order of layers.
            double loss = WeightedError(prefix);
            if (loss >= bestLoss) break;
            if (pass + 1 < passes) Array.Copy(prefix, canvas, prefix.Length);
            best = result;
            bestLoss = loss;
        }
        return best;
    }

    private double WeightedError(Vector4[] pixels)
    {
        double sum = 0;
        for (int i = 0; i < pixels.Length; i++)
            sum += _importance[i] * Vector4.DistanceSquared(_target[i], pixels[i]);
        return sum;
    }

    // Use additive optical depth to recover the suffix even behind completely opaque layers.
    private static float Transmission(double depth) => depth > 25 ? 0 : (float)Math.Exp(-Math.Max(0, depth));

    private enum LayerAction { Count, Remove, Insert }

    private void UpdateLayer(ShapeData shape, Vector4[] canvas, Vector4[] prefix, double[] depth, float[] visibility, LayerAction action)
    {
        var footprint = new Footprint(shape, _height, _area);
        var color = new Vector4(shape.R, shape.G, shape.B, 0);
        for (int y = footprint.Top; y < footprint.Bottom; y++)
        {
            var span = footprint.Row(y, _width);
            int start = span.Start, end = span.End;
            for (int x = start; x < end; x++)
            {
                double alpha = shape.A * footprint.Weight(x, y, _cone, span);
                if (alpha <= 0) continue;
                int i = y * _width + x;
                if (action == LayerAction.Insert)
                {
                    canvas[i] += (color - prefix[i]) * (float)(alpha * visibility[i]);
                    prefix[i] = _raster.Blend(prefix[i], shape, alpha);
                    continue;
                }
                double absorption = alpha >= 1 ? 64 : -Math.Log(1 - alpha);
                if (action == LayerAction.Count)
                {
                    depth[i] += absorption;
                    continue;
                }
                depth[i] -= absorption;
                visibility[i] = Transmission(depth[i]);
                canvas[i] -= (color - prefix[i]) * (float)(alpha * visibility[i]);
            }
        }
    }

    private double EstimateLayer(ShapeData shape, Vector4[] canvas, Vector4[] prefix, float[] visibility)
    {
        var footprint = new Footprint(shape, _height, _area);
        var fit = new ColorFit();
        for (int y = footprint.Top; y < footprint.Bottom; y++)
        {
            var span = footprint.Row(y, _width);
            int start = span.Start, end = span.End;
            for (int x = start; x < end; x++)
            {
                int i = y * _width + x;
                double effective = visibility[i] * footprint.Weight(x, y, _cone, span);
                if (effective > 0)
                    fit.Add(prefix[i], _target[i] - canvas[i], effective, _importance[i]);
            }
        }
        return fit.Solve(shape);
    }
}
