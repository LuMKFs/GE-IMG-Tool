using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>
/// Render an ordinary stack of filled ellipses on a clear background. Use an independent
/// premultiplied BGRA canvas and 16 subrows per pixel (four times the fitting density).
/// This previews ideal ellipses, not a screenshot of a particular game texture or device.
/// </summary>
internal static class ExportRaster
{
    public static byte[] Render(Size size, IReadOnlyList<ShapeData> shapes)
    {
        int width = size.Width, height = size.Height;
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var bytes = new byte[checked(width * height * 4)];
        var canvas = new Vector4[width * height];
        var coverage = new float[width];
        foreach (var shape in shapes)
        {
            var ellipse = new Footprint(shape, height, true);
            float alpha = (float)Math.Clamp(shape.A, 0, 1);
            var color = new Vector4(shape.B, shape.G, shape.R, 255);
            for (int y = ellipse.Top; y < ellipse.Bottom; y++)
            {
                int start = width, end = 0;
                // Interleave four shifted 4-row quadrature rules. Composite once per
                // pixel, after summing the covered area, never once per subsample.
                for (int k = 0; k < 4; k++)
                {
                    var span = ellipse.AreaRow(y + (k - 1.5) / 16, width);
                    start = Math.Min(start, span.Start);
                    end = Math.Max(end, span.End);
                    for (int x = span.Start; x < span.End; x++) coverage[x] += span.Coverage(x);
                }
                for (int x = start; x < end; x++)
                {
                    int i = y * width + x;
                    canvas[i] = Vector4.Lerp(canvas[i], color, .25f * coverage[x] * alpha);
                    coverage[x] = 0;
                }
            }
        }
        for (int i = 0; i < canvas.Length; i++)
        {
            var p = canvas[i];
            if (p.W < .5f) continue;
            float inverse = 255 / p.W;
            bytes[4 * i] = Round(p.X * inverse);
            bytes[4 * i + 1] = Round(p.Y * inverse);
            bytes[4 * i + 2] = Round(p.Z * inverse);
            bytes[4 * i + 3] = Round(p.W);
        }
        return bytes;
        static byte Round(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
    }
}
