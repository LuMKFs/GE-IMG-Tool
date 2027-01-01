using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>One pixel model shared by the search, replay, undo and diagnostic paths.</summary>
internal readonly struct LayerRaster
{
    public const float ClearDepth = -220.83648f;
    private readonly int _width, _height, _padding, _threshold;
    private readonly bool _useAlpha;
    public readonly bool Dual, Cone, Area;
    public readonly Vector4 Background;

    public LayerRaster(int width, int height, int padding, FittingSettings settings)
    {
        _width = width;
        _height = height;
        _padding = padding;
        _useAlpha = settings.PreserveTransparency || settings.BgColorIndex == 2 || settings.UseAlternateBg;
        _threshold = settings.Extra.GetValueOrDefault("matte") == "cutout" ? settings.AlphaThreshold : 0;
        Area = settings.KernelId == "aa";
        Dual = _useAlpha || padding != 0 || Area;
        Cone = settings.KernelId == "cone";
        // In opaque mode, a small coverage term steers the search towards covering the
        // whole canvas even on black regions. It is excluded from the reported RGB RMSE.
        Background = Dual ? new Vector4(127.5f, 127.5f, 127.5f, ClearDepth)
            : settings.BgColorIndex == 1 ? new Vector4(255, 255, 255, -90) : new Vector4(0, 0, 0, -90);
    }

    public Vector4 Target(byte[] source, int i, out float opacity)
    {
        int offset = i * 4;
        var rgb = new Vector4(source[offset + 2], source[offset + 1], source[offset], 0);
        byte a = source[offset + 3];
        opacity = _useAlpha ? (a < _threshold ? 0 : a / 255f) : 1;
        if (_padding != 0)
        {
            int x = i % _width, y = i / _width;
            if (x < _padding || y < _padding || x >= _width - _padding || y >= _height - _padding)
                opacity = 0;
        }
        return opacity == 1 ? rgb : Vector4.Lerp(Background, rgb, opacity);
    }

    public double PixelError(Vector4 target, Vector4 pixel)
    {
        var diff = target - pixel;
        if (!Dual) diff.W = 0;
        return diff.LengthSquared();
    }

    public double PreviewError(byte[] target, byte[] current, int i)
    {
        int p = i * 4;
        var rgb = new Vector4(current[p + 2], current[p + 1], current[p], 0);
        var visible = Dual ? Vector4.Lerp(Background, rgb, current[p + 3] / 255f) : rgb;
        return PixelError(Target(target, i, out _), visible);
    }

    public Vector4 Blend(Vector4 pixel, ShapeData shape, double opacity)
    {
        if (Dual)
            return Vector4.Lerp(pixel, new Vector4(shape.R, shape.G, shape.B, 0), (float)opacity);
        // Preserve the byte rounding of the original RGB renderer.
        return new Vector4(
            (float)Math.Round(pixel.X + opacity * (shape.R - pixel.X)),
            (float)Math.Round(pixel.Y + opacity * (shape.G - pixel.Y)),
            (float)Math.Round(pixel.Z + opacity * (shape.B - pixel.Z)), (float)(pixel.W * (1 - opacity)));
    }

    public void CopyPixels(Vector4[] canvas, byte[] destination)
    {
        for (int i = 0; i < canvas.Length; i++)
        {
            var pixel = canvas[i];
            float alpha = Dual ? 1 - pixel.W / ClearDepth : 1;
            if (alpha <= .5f / 255)
            {
                destination.AsSpan(i * 4, 4).Clear();
                continue;
            }
            if (alpha < 1) pixel = Background + (pixel - Background) / alpha;
            destination[i * 4] = ToByte(pixel.Z);
            destination[i * 4 + 1] = ToByte(pixel.Y);
            destination[i * 4 + 2] = ToByte(pixel.X);
            destination[i * 4 + 3] = ToByte(alpha * 255);
        }
        static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
    }

    // Replaying a saved session only needs the canvas, not the search tree or saliency map.
    public (double Initial, double Error) Render(IReadOnlyList<ShapeData> shapes, byte[]? source, byte[] output)
    {
        var canvas = new Vector4[_width * _height];
        Array.Fill(canvas, Background);
        foreach (var shape in shapes)
        {
            var footprint = new Footprint(shape, _height, Area);
            for (int y = footprint.Top; y < footprint.Bottom; y++)
            {
                var span = footprint.Row(y, _width);
                for (int x = span.Start; x < span.End; x++)
                {
                    int i = y * _width + x;
                    double alpha = shape.A * footprint.Weight(x, y, Cone, span);
                    if (alpha > 0) canvas[i] = Blend(canvas[i], shape, alpha);
                }
            }
        }
        CopyPixels(canvas, output);
        double initial = 0, error = 0;
        if (source != null)
        {
            for (int i = 0; i < canvas.Length; i++)
            {
                var target = Target(source, i, out _);
                initial += PixelError(target, Background);
                error += PixelError(target, canvas[i]);
            }
        }
        return (initial, error);
    }
}
