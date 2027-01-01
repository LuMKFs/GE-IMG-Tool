using System.Runtime.CompilerServices;
using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>Rotated ellipse in pixel space. Only visit the interval covered on each scanline.</summary>
internal readonly struct Footprint
{
    private readonly double _cx, _cy, _cos, _sin, _rx2, _ry2;
    private readonly double _slope, _halfSpan, _height2;
    private readonly bool _circle, _area;
    public readonly struct RowSpan(int start, int end, Vector4 left = default, Vector4 right = default)
    {
        public readonly int Start = start, End = end;
        private readonly Vector4 _left = left, _right = right;

        // Integrate the horizontal interval exactly at four vertical locations. This works
        // on subpixel strokes as well as oblique edges, without sampling the entire image.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Coverage(int x)
        {
            var edge = new Vector4(x + 1);
            var overlap = Vector4.Clamp(edge - _left, Vector4.Zero, Vector4.One)
                        - Vector4.Clamp(edge - _right, Vector4.Zero, Vector4.One);
            return Vector4.Dot(overlap, new Vector4(.25f));
        }
    }

    public readonly int Top, Bottom;
    public readonly double Area;

    public Footprint(ShapeData shape, int height, bool area = false)
    {
        _cx = shape.X;
        _cy = shape.Y;
        _area = area;
        _circle = shape.Type == "circle";
        double rx = _circle ? shape.Radius : shape.Rx;
        double ry = _circle ? shape.Radius : shape.Ry;
        if (!(rx > 0 && ry > 0) || !double.IsFinite(rx + ry + _cx + _cy + shape.Angle)
            || !_circle && (shape.Type is not ("ellipse" or "line") || !area && (rx < 1 || ry < 1)))
        {
            this = default;
            return;
        }
        _rx2 = rx * rx;
        _ry2 = ry * ry;
        _cos = _circle ? 1 : Math.Cos(shape.Angle);
        _sin = _circle ? 0 : Math.Sin(shape.Angle);
        _height2 = _rx2 * _sin * _sin + _ry2 * _cos * _cos;
        double extent = Math.Sqrt(_height2);
        Top = Math.Max(0, (int)Math.Floor(_cy - extent));
        Bottom = Math.Min(height, (int)Math.Ceiling(_cy + extent));
        _slope = (_rx2 - _ry2) * _sin * _cos / _height2;
        _halfSpan = rx * ry / extent;
        Area = Math.PI * rx * ry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RowSpan Row(int y, int width)
    {
        if (_area) return AreaRow(y, width);
        double dy = y + .5 - _cy;
        double q = 1 - dy * dy / _height2;
        if (q < -1e-12) return default;
        double center = _cx - .5 + dy * _slope;
        double half = _halfSpan * Math.Sqrt(Math.Max(0, q));
        // Include boundary pixels despite rounding in the conic roots. Weight does the final test.
        int start = Math.Max(0, (int)Math.Ceiling(center - half - 1e-8));
        int end = Math.Min(width, (int)Math.Floor(center + half + 1e-8) + 1);
        return new(start, end);
    }

    public RowSpan AreaRow(double y, int width)
    {
        float min = width, max = 0;
        Vector4 left = default, right = default;
        for (int k = 0; k < 4; k++)
        {
            double dy = y + .125 + .25 * k - _cy;
            double q = 1 - dy * dy / _height2;
            if (q <= 0) continue;
            double center = _cx + dy * _slope, half = _halfSpan * Math.Sqrt(q);
            left[k] = (float)(center - half);
            right[k] = (float)(center + half);
            min = MathF.Min(min, left[k]);
            max = MathF.Max(max, right[k]);
        }
        return new(Math.Max(0, (int)MathF.Floor(min)), Math.Min(width, (int)MathF.Ceiling(max)), left, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Weight(int x, int y, bool cone, in RowSpan span)
    {
        if (_area) return span.Coverage(x);
        double dx = x + .5 - _cx, dy = y + .5 - _cy;
        if (_circle)
        {
            double distance2 = dx * dx + dy * dy;
            if (distance2 > _rx2) return 0;
            return cone ? 1 - distance2 / _rx2 : 1;
        }
        double u = dx * _cos + dy * _sin;
        double v = -dx * _sin + dy * _cos;
        double q = u * u / _rx2 + v * v / _ry2;
        return q > 1 ? 0 : cone ? 1 - q : 1;
    }
}
