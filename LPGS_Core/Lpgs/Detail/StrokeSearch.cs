using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

internal sealed partial class DetailFitter
{
    private readonly (ShapeData Shape, double Gain)[] _shortlist = new (ShapeData, double)[6];

    public ShapeData? Step(int count, Rectangle region, double sizeScale, CancellationToken token)
    {
        if (Finished) return null;
        if (region.IsEmpty) region = new Rectangle(0, 0, _width, _height);
        region.Intersect(new Rectangle(0, 0, _width, _height));
        if (region.Width == 0 || region.Height == 0) return null;

        // The area left per stroke shrinks rapidly at the beginning, then much more slowly.
        // Maintain proposals on both sides of this scale, even during regional refinement.
        double size = Math.Max(1.4, Math.Sqrt(_contentArea / (count + 6)) * sizeScale);
        int candidates = Math.Max(1, _settings.Candidates);
        Array.Clear(_shortlist);
        for (int i = 0; i < candidates; i++)
        {
            if ((i & 15) == 0 && token.IsCancellationRequested) return null;
            var candidate = Propose(region, size, _sampler, _canvas, _random);
            double score = Estimate(candidate, true);
            if (score <= _shortlist[^1].Gain) continue;
            int slot = _shortlist.Length - 1;
            while (slot > 0 && score > _shortlist[slot - 1].Gain)
            {
                _shortlist[slot] = _shortlist[slot - 1];
                slot--;
            }
            _shortlist[slot] = (candidate, score);
        }

        ShapeData? best = null;
        double gain = 0;
        foreach (var (stroke, estimate) in _shortlist)
        {
            if (estimate <= 0) break;
            double score = Estimate(stroke, false);
            if (score <= gain) continue;
            gain = score;
            best = stroke;
        }
        if (best == null) return null;

        int rounds = Math.Clamp(candidates / 2, 16, 64);
        for (int i = 0; i < rounds; i++)
        {
            if ((i & 7) == 0 && token.IsCancellationRequested) return null;
            var refined = Mutate(best, region, .55 * Math.Pow(.09, i / (double)rounds), _random);
            double score = Estimate(refined, false);
            if (score <= gain) continue;
            best = refined;
            gain = score;
        }
        for (int i = 0; i < 2; i++)
        {
            var refined = GeometryStep(best, region, _canvas, _canvas, null);
            if (refined == null) break;
            double score = Estimate(refined, false);
            if (score <= gain) break;
            best = refined;
            gain = score;
        }
        // The search uses continuous moments. Recheck the quantized renderer before committing.
        if (Paint(best, false, false) <= 1e-5) return null;
        Paint(best, true, true);
        return best;
    }

    private ShapeData Propose(Rectangle region, double size, ResidualSampler sampler, Vector4[] canvas, Random rng)
    {
        int pixel = region.Width == _width && region.Height == _height
            ? sampler.Sample(rng)
            : sampler.SampleRegion(rng, region);
        int x = pixel % _width, y = pixel / _width;
        var shape = new ShapeData { Type = _kinds[rng.Next(_kinds.Length)], X = x + .5, Y = y + .5 };
        double baseSize = size * (_cone ? 1.4 : 1);
        double scale = .085 * Math.Pow(24, rng.NextDouble());
        if (shape.Type == "circle")
        {
            shape.Radius = Math.Max(.58, baseSize * scale);
        }
        else
        {
            bool aligned = rng.NextDouble() < .78;
            shape.Angle = aligned ? Tangent(x, y, canvas, rng) : rng.NextDouble() * Math.PI;
            if (shape.Type == "line")
            {
                shape.Rx = Math.Max(2, baseSize * (scale + .22) * 1.7);
                shape.Ry = (_area ? .48 : 1) + Math.Pow(rng.NextDouble(), 2) * Math.Min(3, size * .24);
            }
            else
            {
                shape.Rx = Math.Max(1, baseSize * scale * 1.6);
                shape.Ry = Math.Max(1, shape.Rx * (.06 + .94 * rng.NextDouble()));
            }
            if (aligned && rng.NextDouble() < .45)
                TraceResidual(shape, pixel, canvas);
        }
        Limit(shape, region);
        return shape;
    }

    // The small eigenvector of the local structure tensor follows a contour.
    // The tensor retains direction on dark strokes whose two edges have opposite signs.
    private double Tangent(int x, int y, Vector4[] canvas, Random rng)
    {
        float xx = 0, xy = 0, yy = 0;
        bool residual = rng.Next(2) == 0;
        for (int py = Math.Max(1, y - 1); py <= Math.Min(_height - 2, y + 1); py++)
        {
            for (int px = Math.Max(1, x - 1); px <= Math.Min(_width - 2, x + 1); px++)
            {
                int i = py * _width + px;
                Vector4 gx = _target[i + 1] - _target[i - 1];
                Vector4 gy = _target[i + _width] - _target[i - _width];
                if (residual)
                {
                    gx -= canvas[i + 1] - canvas[i - 1];
                    gy -= canvas[i + _width] - canvas[i - _width];
                }
                xx += gx.LengthSquared();
                yy += gy.LengthSquared();
                xy += Vector4.Dot(gx, gy);
            }
        }
        if (xx + yy < 1e-3) return rng.NextDouble() * Math.PI;
        return .5 * Math.Atan2(-2 * xy, yy - xx);
    }

    // Extend the stroke while neighboring errors agree in color and sign.
    private void TraceResidual(ShapeData shape, int pixel, Vector4[] canvas)
    {
        var delta = _target[pixel] - canvas[pixel];
        float threshold = delta.LengthSquared() * .32f;
        if (threshold < 1e-5) return;
        double cos = Math.Cos(shape.Angle), sin = Math.Sin(shape.Angle);
        int limit = Math.Clamp((int)(shape.Rx * 3), 8, 96);
        int left = Reach(-cos, -sin, limit), right = Reach(cos, sin, limit);
        int top = Reach(sin, -cos, 16), bottom = Reach(-sin, cos, 16);
        shape.X += ((right - left) * cos - (bottom - top) * sin) * .5;
        shape.Y += ((right - left) * sin + (bottom - top) * cos) * .5;
        double factor = _cone ? .77 : .56;
        shape.Rx = (left + right + 1) * factor;
        shape.Ry = (top + bottom + 1) * factor;

        int Reach(double dx, double dy, int max)
        {
            for (int distance = 1; distance <= max; distance++)
            {
                int x = (int)Math.Floor(shape.X + dx * distance);
                int y = (int)Math.Floor(shape.Y + dy * distance);
                if ((uint)x >= _width || (uint)y >= _height) return distance - 1;
                int j = y * _width + x;
                if (Vector4.Dot(delta, _target[j] - canvas[j]) < threshold)
                    return distance - 1;
            }
            return max;
        }
    }

    private ShapeData Mutate(ShapeData basis, Rectangle region, double step, Random rng)
    {
        var s = basis with { };
        double delta = (2 * rng.NextDouble() - 1) * step;
        bool circle = s.Type == "circle";
        double rx = circle ? s.Radius : s.Rx, ry = circle ? s.Radius : s.Ry;
        double cos = Math.Cos(s.Angle), sin = Math.Sin(s.Angle);
        switch (rng.Next(circle ? 3 : 6))
        {
            case 0:
                s.X += delta * rx * cos;
                s.Y += delta * rx * sin;
                break;
            case 1:
                s.X -= delta * ry * sin;
                s.Y += delta * ry * cos;
                break;
            case 2:
                if (circle) s.Radius *= 1 + delta;
                else s.Rx *= 1 + delta;
                break;
            case 3:
                s.Ry *= 1 + delta;
                break;
            case 4:
                s.Angle += delta * Math.Min(1, 2 * ry / rx);
                break;
            case 5:
                s.Rx *= 1 + delta;
                double shift = rng.Next(2) == 0 ? delta : -delta;
                s.X += shift * rx * cos;
                s.Y += shift * rx * sin;
                break;
        }
        Limit(s, region);
        return s;
    }

    private void Limit(ShapeData shape, Rectangle region)
    {
        shape.X = Math.Clamp(shape.X, region.Left + .5, region.Right - .5);
        shape.Y = Math.Clamp(shape.Y, region.Top + .5, region.Bottom - .5);
        if (shape.Type == "circle")
        {
            shape.Radius = Math.Clamp(shape.Radius, .56, Math.Max(1, Math.Min(_width, _height) * .32));
            return;
        }
        double minimum = _area ? .43 : 1;
        shape.Rx = Math.Clamp(shape.Rx, minimum, Math.Max(1, .42 * Math.Max(_width, _height)));
        shape.Ry = Math.Clamp(shape.Ry, minimum, Math.Max(1, .32 * Math.Min(_width, _height)));
    }
}
