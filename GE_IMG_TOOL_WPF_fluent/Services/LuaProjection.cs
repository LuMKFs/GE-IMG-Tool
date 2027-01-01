namespace GE_IMG_Tool.Services;

/// <summary>
/// Evaluates the numeric layer stack a Lua export will carry, at the fitting resolution.
/// Uses the same source-image unit conversion, quantization and alpha cap as the writer.
/// Device scaling, prefab texture and game-side rounding remain outside this simulation.
/// </summary>
internal readonly record struct LuaProjection(double XScale, double YScale, int Padding)
{
    public static LuaProjection FromEngine(FittingEngine engine) => new(
        engine.OriginalWidth / (double)Math.Max(1, engine.SourceOriginalWidth),
        engine.OriginalHeight / (double)Math.Max(1, engine.SourceOriginalHeight), engine.EdgePadding);

    public static List<Dictionary<string, object?>> CreateEntries(FittingEngine engine)
    {
        var shapes = engine.AppliedShapes;
        // ── 图元：换算到源图像素 ──
        var entries = new List<Dictionary<string, object?>>(shapes.Count);
        foreach (var shape in shapes)
        {
            var (x, y, w, h) = engine.ShapeToSource(shape);
            var entry = new Dictionary<string, object?>
            {
                ["t"] = shape.Type,
                ["x"] = Math.Round(x, 2),
                ["y"] = Math.Round(y, 2),
            };
            if (shape.Type == "circle") entry["r"] = Math.Round(w / 2, 2);
            else
            {
                entry["rx"] = Math.Round(w / 2, 2);
                entry["ry"] = Math.Round(h / 2, 2);
                entry["a"] = Math.Round(shape.Angle, 6);
            }
            entry["rgba"] = new[] { shape.R, shape.G, shape.B, (int)Math.Round(shape.A * 255) };
            entries.Add(entry);
        }
        return entries;
    }

    public ShapeData[] ToFittingSpace(IReadOnlyList<GpssShape> shapes, GpssOptions? options, int alphaMax)
    {
        if (alphaMax is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(alphaMax));
        var projected = new ShapeData[shapes.Count];
        for (int i = 0; i < projected.Length; i++)
        {
            var raw = shapes[i];
            // Plain Lua writes position and size to two decimal places in source units.
            var d = options != null ? GpssEncoder.Project(raw, options) :
                raw with { RotDeg = Math.Round(raw.RotDeg, 2) };
            projected[i] = new ShapeData
            {
                Type = "ellipse", X = d.X * XScale + Padding, Y = d.Y * YScale + Padding,
                Rx = .5 * d.W * XScale, Ry = .5 * d.H * YScale,
                Angle = -d.RotDeg * Math.PI / 180.0, R = d.R, G = d.G, B = d.B,
                A = (d.A * alphaMax / 255) / 255d,
            };
        }
        return projected;
    }
}
