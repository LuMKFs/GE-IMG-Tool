using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace GE_IMG_Tool.Lpgs;

/// <summary>
/// Full-reference image diagnostics. The component scores and Score are on [0,100].
/// This is a reproducible heuristic, not a calibrated human mean opinion score.
/// </summary>
public sealed record QualityReport(
    double Score, double Structure, double Contours, double Color, double AlphaOverlap, double WeakestDecile,
    double MeanOklabDistance, double BlackRmse, double WhiteRmse, QualityPatch? WorstPatch, double MatteFactor)
{
    public string Metric => PerceptualQuality.Version;
}

/// <summary>Optional personal weights. The standard score is retained for comparisons.</summary>
public sealed record QualityWeights(double Structure, double Contours, double Color, double WeakestDecile)
{
    public static QualityWeights Default { get; } = new(.304, .272, .224, .2);

    public double Evaluate(QualityReport report)
    {
        double sum = Structure + Contours + Color + WeakestDecile;
        if (!double.IsFinite(sum) || sum <= 0 || Structure < 0 || Contours < 0 || Color < 0 || WeakestDecile < 0)
            throw new ArgumentException("Weights must be finite, nonnegative and have positive sum.");
        double weighted = Structure / sum * report.Structure + Contours / sum * report.Contours
                        + Color / sum * report.Color + WeakestDecile / sum * report.WeakestDecile;
        return Math.Round(Math.Clamp(report.MatteFactor * weighted, 0, 100), 3);
    }
}

/// <summary>Worst substantially visible tile. Coordinates are in the original bitmap, even for an ROI.</summary>
public sealed record QualityPatch(int X, int Y, int Width, int Height, double Score);

/// <summary>
/// Compare actual rendered pixels, independently of LPGS search and its running loss.
/// See the quality notes for weights, compositing convention and limitations.
/// </summary>
public static class PerceptualQuality
{
    public const string Version = "lpgs-visual-1";
    private const double StructureWeight = .38;
    private const double ContourWeight = .34;
    private const double ColorWeight = .28;
    private static readonly double[] ScaleWeights = [.5, .3, .2];
    private static readonly float[] LinearRgb = Enumerable.Range(0, 256).Select(i =>
    {
        double x = i / 255.0;
        return (float)(x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4));
    }).ToArray();

    /// <param name="reference">Source image at the evaluation resolution.</param>
    /// <param name="render">Rendered output at the same resolution, with straight alpha.</param>
    /// <param name="region">Optional crop in pixels. Its boundaries act as image edges.</param>
    /// <param name="heatmap">Optional output bitmap the size of the evaluated crop. Hotter colors indicate more error.</param>
    public static QualityReport Compare(Bitmap reference, Bitmap render, Rectangle? region = null, Bitmap? heatmap = null)
    {
        if (reference.Size != render.Size)
            throw new ArgumentException("Reference and render must have the same dimensions.");
        var bounds = new Rectangle(Point.Empty, reference.Size);
        Rectangle rect = region ?? bounds;
        if (rect.Width < 1 || rect.Height < 1 || !bounds.Contains(rect))
            throw new ArgumentOutOfRangeException(nameof(region));
        if (heatmap != null && (heatmap.Size != rect.Size || heatmap == reference || heatmap == render))
            throw new ArgumentException("Supply a separate heatmap bitmap the size of the crop.", nameof(heatmap));

        var target = Read(reference, rect);
        var output = Read(render, rect);
        int count = rect.Width * rect.Height;
        long intersection = 0, union = 0;
        int peakAlpha = 0;
        bool transparent = false;
        for (int i = 3; i < target.Length; i += 4)
        {
            intersection += Math.Min(target[i], output[i]);
            union += Math.Max(target[i], output[i]);
            peakAlpha = Math.Max(peakAlpha, Math.Max(target[i], output[i]));
            transparent |= target[i] < 255 || output[i] < 255;
        }
        double overlap = union == 0 ? 1 : (double)intersection / union;
        var loss = new float[count];
        var black = Measure(target, output, rect.Width, rect.Height, 0, loss);
        var white = transparent ? Measure(target, output, rect.Width, rect.Height, 255, loss) : black;
        var (tail, worst) = PoolTiles(target, output, rect, loss, transparent ? 2 : 1);
        if (heatmap != null) WriteMap(heatmap, loss, transparent ? 2 : 1);

        double structure = (black.Structure + white.Structure) / 2;
        double contours = (black.Contours + white.Contours) / 2;
        double color = (black.Color + white.Color) / 2;
        double mean = StructureWeight * structure + ContourWeight * contours + ColorWeight * color;
        // A missing silhouette can be invisible on one background. Reduce the matte
        // penalty for almost invisible content instead of treating alpha 1 as alpha 255.
        double matte = 1 - Math.Min(1, peakAlpha / 64.0) * (1 - Math.Sqrt(overlap));
        double score = (.8 * mean + .2 * tail) * matte;
        return new QualityReport(Percent(score), Percent(structure), Percent(contours), Percent(color),
            Percent(overlap), Percent(tail), Math.Round((black.Distance + white.Distance) / 2, 6),
            Math.Round(black.Rmse, 4), Math.Round(white.Rmse, 4), worst, Math.Round(matte, 8));
    }

    private static double Percent(double v) => Math.Round(100 * Math.Clamp(v, 0, 1), 3);

    // Average the worst 10% by visible area, including a fractional last tile. A single
    // damaged feature should not disappear into a large, easy-to-fit background.
    private static (double, QualityPatch?) PoolTiles(byte[] a, byte[] b, Rectangle rect, float[] loss, int backgrounds)
    {
        int w = rect.Width, h = rect.Height;
        int side = Math.Clamp(Math.Max(w, h) / 32, 8, 32);
        int cols = Math.Max(1, w / side), rows = Math.Max(1, h / side);
        var tiles = new List<(double Mass, double Error, Rectangle Bounds)>(cols * rows);
        double total = 0, maxMass = 0;
        for (int ty = 0; ty < rows; ty++)
        {
            int top = ty * h / rows, bottom = (ty + 1) * h / rows;
            for (int tx = 0; tx < cols; tx++)
            {
                int left = tx * w / cols, right = (tx + 1) * w / cols;
                double mass = 0, error = 0;
                for (int y = top; y < bottom; y++)
                    for (int x = left; x < right; x++)
                    {
                        int i = y * w + x;
                        double alpha = Math.Max(a[4 * i + 3], b[4 * i + 3]) / 255.0;
                        mass += alpha;
                        error += alpha * Math.Min(1, loss[i] / backgrounds);
                    }
                if (mass == 0) continue;
                tiles.Add((mass, error / mass, new Rectangle(rect.X + left, rect.Y + top, right - left, bottom - top)));
                total += mass;
                maxMass = Math.Max(maxMass, mass);
            }
        }
        if (total == 0) return (1, null);
        tiles.Sort((x, y) => y.Error.CompareTo(x.Error));
        double tail = total * .1, remaining = tail, sum = 0;
        QualityPatch? worst = null;
        foreach (var (mass, error, box) in tiles)
        {
            if (worst == null && mass >= .1 * maxMass && error > 1e-6)
                worst = new QualityPatch(box.X, box.Y, box.Width, box.Height, Percent(1 - error));
            double used = Math.Min(remaining, mass);
            sum += used * error;
            remaining -= used;
            if (remaining <= 0 && worst != null) break;
        }
        return (1 - sum / tail, worst);
    }

    private readonly record struct Measurement(double Structure, double Contours, double Color,
        double Distance, double Rmse);

    private static Measurement Measure(byte[] target, byte[] output, int width, int height, int background, float[]? loss)
    {
        // X = reference luma, Y = output luma, Z = visible support.
        var level = new Vector3[width * height];
        double ssd = 0, color = 0, distance = 0, total = 0;
        for (int i = 0; i < level.Length; i++)
        {
            int p = i * 4;
            var a = Composite(target, p, background);
            var b = Composite(output, p, background);
            ssd += Vector3.DistanceSquared(a, b);
            float visible = Math.Max(target[p + 3], output[p + 3]) / 255f;
            level[i] = new Vector3(Luma(a), Luma(b), visible);
            float delta = Vector3.Distance(Oklab(a), Oklab(b));
            double similarity = 1 / (1 + Math.Pow(delta / .09, 1.5));
            total += visible;
            color += visible * similarity;
            distance += visible * delta;
            if (loss != null)
            {
                double matteLoss = Math.Abs(target[p + 3] - output[p + 3]) / 255.0;
                loss[i] += (float)(ColorWeight * (1 - similarity) + .25 * matteLoss);
            }
        }
        if (total == 0) return new Measurement(1, 1, 1, 0, 0);
        double structure = 0, contours = 0;
        int w = width, h = height;
        for (int k = 0; k < ScaleWeights.Length; k++)
        {
            var metrics = AnalyzeLevel(level, w, h, k == 0 ? loss : null);
            structure += ScaleWeights[k] * metrics.Structure;
            contours += ScaleWeights[k] * metrics.Contours;
            if (k == ScaleWeights.Length - 1) break;
            Downsample(level, w, h);
            w = (w + 1) / 2;
            h = (h + 1) / 2;
        }
        return new Measurement(structure, contours, color / total, distance / total,
            Math.Sqrt(ssd / (3.0 * width * height)));
    }

    private static void Downsample(Vector3[] level, int width, int height)
    {
        int next = 0;
        for (int y = 0; y < height; y += 2)
        {
            int top = y * width, bottom = Math.Min(y + 1, height - 1) * width;
            for (int x = 0; x < width; x += 2)
            {
                int right = Math.Min(x + 1, width - 1);
                level[next++] = (level[top + x] + level[top + right] + level[bottom + x] + level[bottom + right]) * .25f;
            }
        }
    }

    private struct Moments
    {
        private double _a, _b, _aa, _bb, _ab;

        public void Add(Vector3 p, int sign)
        {
            double x = p.X, y = p.Y;
            _a += sign * x;
            _b += sign * y;
            _aa += sign * x * x;
            _bb += sign * y * y;
            _ab += sign * x * y;
        }

        public void Merge(Moments other, int sign)
        {
            _a += sign * other._a;
            _b += sign * other._b;
            _aa += sign * other._aa;
            _bb += sign * other._bb;
            _ab += sign * other._ab;
        }

        public readonly double Similarity()
        {
            const double n = 49;
            double a = _a / n, b = _b / n;
            double variance = Math.Max(0, (_aa + _bb) / n - a * a - b * b);
            double covariance = _ab / n - a * b;
            double brightness = (2 * a * b + 6.5025) / (a * a + b * b + 6.5025);
            return Math.Clamp(brightness * (2 * covariance + 58.5225) / (variance + 58.5225), 0, 1);
        }
    }

    private static (double Structure, double Contours) AnalyzeLevel(Vector3[] level, int w, int h, float[]? loss)
    {
        // A sliding 7x7 window avoids a full set of integral images on high-resolution inputs.
        var columns = new Moments[w];
        for (int dy = -3; dy <= 3; dy++)
            for (int x = 0; x < w; x++)
                columns[x].Add(level[Math.Clamp(dy, 0, h - 1) * w + x], 1);

        double structure = 0, structureMass = 0, contours = 0, contourMass = 0;
        for (int y = 0; y < h; y++)
        {
            if (y > 0)
            {
                int remove = Math.Max(y - 4, 0) * w, add = Math.Min(y + 3, h - 1) * w;
                for (int x = 0; x < w; x++)
                {
                    columns[x].Add(level[remove + x], -1);
                    columns[x].Add(level[add + x], 1);
                }
            }
            Moments window = default;
            for (int dx = -3; dx <= 3; dx++)
                window.Merge(columns[Math.Clamp(dx, 0, w - 1)], 1);
            int up = Math.Max(0, y - 1) * w, row = y * w, down = Math.Min(h - 1, y + 1) * w;
            for (int x = 0; x < w; x++)
            {
                if (x > 0)
                {
                    window.Merge(columns[Math.Max(x - 4, 0)], -1);
                    window.Merge(columns[Math.Min(x + 3, w - 1)], 1);
                }
                int left = Math.Max(x - 1, 0), right = Math.Min(w - 1, x + 1);
                // Signed Prewitt components penalize missing strokes, spurious edges and polarity reversals.
                Vector3 gx = (level[up + right] - level[up + left] + level[row + right] - level[row + left]
                            + level[down + right] - level[down + left]) / 3;
                Vector3 gy = (level[down + left] - level[up + left] + level[down + x] - level[up + x]
                            + level[down + right] - level[up + right]) / 3;
                double a2 = gx.X * gx.X + gy.X * gy.X;
                double b2 = gx.Y * gx.Y + gy.Y * gy.Y;
                double dot = gx.X * gx.Y + gy.X * gy.Y;
                double gradient = Math.Clamp((2 * dot + 170) / (a2 + b2 + 170), 0, 1);
                double strength = Math.Sqrt(Math.Max(a2, b2));
                double edge = strength / (strength + 24);
                double support = level[row + x].Z;
                double lineWeight = edge * edge + .006 * support;
                double structureWeight = support * (1 + 2 * edge);
                double similarity = window.Similarity();
                structure += similarity * structureWeight;
                structureMass += structureWeight;
                contours += gradient * lineWeight;
                contourMass += lineWeight;
                if (loss != null)
                    loss[row + x] += (float)(StructureWeight * (1 - similarity) + ContourWeight * (1 - gradient));
            }
        }
        return (structureMass == 0 ? 1 : structure / structureMass, contourMass == 0 ? 1 : contours / contourMass);
    }

    private static Vector3 Composite(byte[] bgra, int offset, int background)
    {
        int alpha = bgra[offset + 3];
        int bias = background * (255 - alpha) + 127;
        return new Vector3((bgra[offset + 2] * alpha + bias) / 255,
            (bgra[offset + 1] * alpha + bias) / 255, (bgra[offset] * alpha + bias) / 255);
    }

    private static float Luma(Vector3 rgb) => .2126f * rgb.X + .7152f * rgb.Y + .0722f * rgb.Z;

    private static Vector3 Oklab(Vector3 rgb)
    {
        float r = LinearRgb[(int)rgb.X], g = LinearRgb[(int)rgb.Y], b = LinearRgb[(int)rgb.Z];
        float l = MathF.Cbrt(.412221471f * r + .536332536f * g + .051445993f * b);
        float m = MathF.Cbrt(.211903498f * r + .680699545f * g + .107396957f * b);
        float s = MathF.Cbrt(.088302462f * r + .281718838f * g + .629978701f * b);
        return new Vector3(.210454255f * l + .793617785f * m - .004072047f * s,
            1.977998495f * l - 2.428592205f * m + .450593710f * s,
            .025904037f * l + .782771766f * m - .808675766f * s);
    }

    private static byte[] Read(Bitmap image, Rectangle rect)
    {
        var bytes = new byte[checked(rect.Width * rect.Height * 4)];
        var data = image.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < rect.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * rect.Width * 4, rect.Width * 4);
        }
        finally { image.UnlockBits(data); }
        return bytes;
    }

    private static void WriteMap(Bitmap image, float[] loss, int backgrounds)
    {
        var row = new byte[4 * image.Width];
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    float t = Math.Clamp(loss[y * image.Width + x] / backgrounds, 0, 1);
                    row[4 * x] = (byte)(35 + 95 * Math.Min(1, 4 * t) * (1 - t));
                    row[4 * x + 1] = (byte)(18 + 215 * Math.Max(0, 1 - Math.Abs(2 * t - 1)));
                    row[4 * x + 2] = (byte)(13 + 242 * Math.Min(1, t * 2));
                    row[4 * x + 3] = 255;
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally { image.UnlockBits(data); }
    }
}
