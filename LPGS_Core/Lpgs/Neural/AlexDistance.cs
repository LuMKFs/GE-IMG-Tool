using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using GE_IMG_Tool.Lpgs.Neural;

namespace GE_IMG_Tool.Lpgs;

/// <summary>A learned distance, smaller is closer to the source. Values are not percentages.</summary>
public sealed record NeuralReport(double Distance, double Black, double White,
    int Width, int Height, bool Downsampled, bool EdgeExtended)
{
    public string Metric => AlexDistance.Version;
}

/// <summary>Optional CPU-only LPIPS-Alex v0.1 inference. The model contains only frozen parameters.
/// Does not access the network. Instances are immutable and may be shared between comparisons.</summary>
public sealed class AlexDistance
{
    public const string Version = "lpips-alex-v0.1";
    public const string FileName = "lpips-alex-v01.lpgsw";
    public const string ExpectedSha256 = "2AC4EF20226DDEFC641F58ECD751D03217667DFAB3EBEE7FE0694E9020D3D161";
    private const int FileLength = 9883410;
    private const int LongSide = 960;
    private readonly ConvLayer[] _layers;

    public static AlexDistance Load(string fileName)
    {
        using var stream = File.OpenRead(fileName);
        if (stream.Length != FileLength || !BitConverter.IsLittleEndian)
            throw new InvalidDataException("需要 LPIPS Alex v0.1 的 LPGS 本地权重文件。");
        var data = new byte[FileLength];
        stream.ReadExactly(data);
        if (Convert.ToHexString(SHA256.HashData(data)) != ExpectedSha256)
            throw new InvalidDataException("神经网络权重校验失败，请重新转换。");
        using var reader = new BinaryReader(new MemoryStream(data, writable: false));
        reader.BaseStream.Position = "LPGS-LPIPS01-ALEX\n"u8.Length;
        var model = new AlexDistance(reader);
        if (reader.BaseStream.Position != FileLength) throw new InvalidDataException();
        return model;
    }

    private AlexDistance(BinaryReader reader) => _layers =
    [
        new(reader, 3, 64, 11, 4, 2),
        new(reader, 64, 192, 5, 1, 2),
        new(reader, 192, 384, 3, 1, 1),
        new(reader, 384, 256, 3, 1, 1),
        new(reader, 256, 256, 3, 1, 1)
    ];

    /// <summary>Score the selected crop on black and white. Downsample large images in
    /// premultiplied space to at most 960 px. Extend short edges to 32 px if necessary.</summary>
    public NeuralReport Compare(Bitmap reference, Bitmap render, Rectangle? region = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Size != render.Size)
            throw new ArgumentException("Reference and render must have the same dimensions.");
        var box = region ?? new Rectangle(Point.Empty, reference.Size);
        if (box.X < 0 || box.Y < 0 || box.Width < 1 || box.Height < 1 ||
            box.Width > reference.Width - box.X || box.Height > reference.Height - box.Y)
            throw new ArgumentOutOfRangeException(nameof(region));
        double scale = Math.Min(1.0, LongSide / (double)Math.Max(box.Width, box.Height));
        int w = Math.Max(1, (int)Math.Round(box.Width * scale));
        int h = Math.Max(1, (int)Math.Round(box.Height * scale));
        var a = Read(reference, box, w, h, cancellationToken);
        var b = Read(render, box, w, h, cancellationToken);
        bool alpha = a.Any(p => p.W < 1f) || b.Any(p => p.W < 1f);
        double black = Distance(Prepare(a, w, h, false), Prepare(b, w, h, false), cancellationToken);
        double white = alpha
            ? Distance(Prepare(a, w, h, true), Prepare(b, w, h, true), cancellationToken)
            : black;
        return new NeuralReport((black + white) * .5, black, white, Math.Max(w, 32), Math.Max(h, 32),
            scale < 1, w < 32 || h < 32);
    }

    private double Distance(Features a, Features b, CancellationToken ct)
    {
        double distance = 0;
        for (int i = 0; i < _layers.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i is 1 or 2)
            {
                a = a.Pool(ct);
                b = b.Pool(ct);
            }
            a = _layers[i].Forward(a, ct);
            b = _layers[i].Forward(b, ct);
            distance += a.Distance(b, _layers[i].Linear, ct);
        }
        return distance;
    }

    private static Features Prepare(Vector4[] input, int w, int h, bool white)
    {
        int width = Math.Max(32, w), height = Math.Max(32, h);
        var data = new float[width * height * 3];
        int i = 0;
        for (int y = 0; y < height; y++)
        {
            int offset = Math.Clamp(y - (height - h) / 2, 0, h - 1) * w;
            for (int x = 0; x < width; x++)
            {
                var p = input[offset + Math.Clamp(x - (width - w) / 2, 0, w - 1)];
                var rgb = white ? p + Vector4.One - new Vector4(p.W) : p;
                data[i++] = (rgb.X * 2 - 1 + .030f) / .458f;
                data[i++] = (rgb.Y * 2 - 1 + .088f) / .448f;
                data[i++] = (rgb.Z * 2 - 1 + .188f) / .450f;
            }
        }
        return new Features(width, height, 3, data);
    }

    private static Vector4[] Read(Bitmap bitmap, Rectangle box, int w, int h, CancellationToken ct)
    {
        var result = new Vector4[w * h];
        int sw = box.Width, sh = box.Height;
        var row = new byte[checked(4 * sw)];
        var bits = bitmap.LockBits(box, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < sh; y++)
            {
                ct.ThrowIfCancellationRequested();
                Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
                if (w == sw && h == sh)
                {
                    for (int x = 0; x < w; x++) result[y * w + x] = Pixel(row, 4 * x);
                    continue;
                }
                // Pixel boundaries in integer units, normalized by the target cell area.
                long top = (long)y * h;
                int iy = (int)(top / sh);
                long next = (long)(iy + 1) * sh;
                int dy = (int)Math.Max(0, top + h - next);
                for (int x = 0; x < sw; x++)
                {
                    var pixel = Pixel(row, 4 * x);
                    long left = (long)x * w;
                    int ix = (int)(left / sw);
                    int dx = (int)Math.Max(0, left + w - (long)(ix + 1) * sw);
                    int p = iy * w + ix;
                    result[p] += pixel * ((w - dx) * (h - dy));
                    if (dx > 0) result[p + 1] += pixel * (dx * (h - dy));
                    if (dy == 0) continue;
                    result[p + w] += pixel * ((w - dx) * dy);
                    if (dx > 0) result[p + w + 1] += pixel * (dx * dy);
                }
            }
        }
        finally { bitmap.UnlockBits(bits); }
        if (w != sw || h != sh)
        {
            float area = (float)sw * sh;
            for (int i = 0; i < result.Length; i++) result[i] /= area;
        }
        return result;
    }

    private static Vector4 Pixel(byte[] row, int index)
    {
        float a = row[index + 3] / 255f;
        return new Vector4(row[index + 2] / 255f * a, row[index + 1] / 255f * a, row[index] / 255f * a, a);
    }
}
