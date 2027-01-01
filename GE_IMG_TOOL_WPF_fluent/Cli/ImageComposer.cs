using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 视觉判据所需的图像加工：裁剪放大、并排对照、拼版、分块差异、坐标网格。
/// </summary>
/// <remarks>
/// <para>
/// <b>坐标系约定（只此一条，agent 只需记这个）</b>：对外暴露的坐标一律是<b>源图像素</b>。
/// 绘制阶段用的图可能是拟合分辨率（<c>max-dim</c> 缩放后），二者用
/// <see cref="FitMapping"/> 换算——网格线上的刻度也标成源图坐标，
/// 这样 agent 在源图或结果图上读到的数字含义相同。
/// </para>
/// <para>
/// <b>放大默认用最近邻</b>：判断"描边有没有断"要看真实像素，双三次插值会把断口糊成渐变，
/// 反而看不出来。想要好看的效果用 <c>--smooth</c>。
/// </para>
/// </remarks>
internal static class ImageComposer
{
    /// <summary>单张产物图的最大边长，防止 --zoom 把区域放大到离谱的尺寸。</summary>
    private const int MaxOutputEdge = 2400;

    /// <summary>源图像素 ↔ 拟合分辨率像素的换算。</summary>
    public readonly record struct FitMapping(double Scale, int EdgePadding, int SourceWidth, int SourceHeight)
    {
        public double VerticalScale { get; init; } = Scale;
        /// <summary>源图矩形 → 拟合分辨率矩形。</summary>
        public Rectangle SourceToFit(Rectangle src)
        {
            int x = EdgePadding + (int)Math.Round(src.X * Scale);
            int y = EdgePadding + (int)Math.Round(src.Y * VerticalScale);
            int w = Math.Max(1, (int)Math.Round(src.Width * Scale));
            int h = Math.Max(1, (int)Math.Round(src.Height * VerticalScale));
            return new Rectangle(x, y, w, h);
        }

        /// <summary>拟合分辨率矩形 → 源图矩形。</summary>
        public Rectangle FitToSource(Rectangle fit)
        {
            double inv = Scale > 0 ? 1.0 / Scale : 1.0;
            double invY = VerticalScale > 0 ? 1.0 / VerticalScale : 1.0;
            int x = (int)Math.Round((fit.X - EdgePadding) * inv);
            int y = (int)Math.Round((fit.Y - EdgePadding) * invY);
            int w = Math.Max(1, (int)Math.Round(fit.Width * inv));
            int h = Math.Max(1, (int)Math.Round(fit.Height * invY));
            return new Rectangle(x, y, w, h);
        }
    }

    /// <summary>按引擎当前状态推算换算关系。</summary>
    public static FitMapping MappingOf(FittingEngine engine, int sourceWidth, int sourceHeight)
    {
        int fitW = engine.OriginalWidth > 0 ? engine.OriginalWidth : sourceWidth;
        double scale = sourceWidth > 0 ? fitW / (double)sourceWidth : 1.0;
        return new FitMapping(scale, engine.EdgePadding, sourceWidth, sourceHeight)
        {
            VerticalScale = sourceHeight > 0 && engine.OriginalHeight > 0
                ? engine.OriginalHeight / (double)sourceHeight : scale
        };
    }

    /// <summary>CJK 可用的字体；拿不到就退回系统默认。</summary>
    public static Font CreateFont(float size, FontStyle style = FontStyle.Regular)
    {
        foreach (var name in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei" })
        {
            try
            {
                var f = new Font(name, size, style);
                if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
                f.Dispose();
            }
            catch
            {
                // 换下一个候选
            }
        }
        return new Font(SystemFonts.DefaultFont.FontFamily, size, style);
    }

    /// <summary>把 <paramref name="srcRect"/>（源图像素）放大导出。</summary>
    public static Bitmap Crop(Bitmap src, Rectangle srcRect, double zoom, bool smooth)
    {
        srcRect = ClampToImage(srcRect, src.Width, src.Height);

        double effectiveZoom = ClampZoom(srcRect, zoom);
        int dstW = Math.Max(1, (int)Math.Round(srcRect.Width * effectiveZoom));
        int dstH = Math.Max(1, (int)Math.Round(srcRect.Height * effectiveZoom));

        var dst = new Bitmap(dstW, dstH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = smooth ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = smooth ? PixelOffsetMode.HighQuality : PixelOffsetMode.Half;
        g.SmoothingMode = SmoothingMode.None;
        g.DrawImage(src, new Rectangle(0, 0, dstW, dstH), srcRect, GraphicsUnit.Pixel);
        return dst;
    }

    /// <summary>把矩形收进图像范围，并保证至少有 1×1。</summary>
    public static Rectangle ClampToImage(Rectangle rect, int width, int height)
    {
        int x = Math.Clamp(rect.X, 0, Math.Max(0, width - 1));
        int y = Math.Clamp(rect.Y, 0, Math.Max(0, height - 1));
        int w = Math.Clamp(rect.Width, 1, Math.Max(1, width - x));
        int h = Math.Clamp(rect.Height, 1, Math.Max(1, height - y));
        return new Rectangle(x, y, w, h);
    }

    /// <summary>放大倍数：目标是把裁剪放到约 600px 宽的可判读尺度。</summary>
    public static double AutoZoom(Rectangle rect, int preferredWidth = 600)
    {
        if (rect.Width <= 0) return 1.0;
        double z = preferredWidth / (double)rect.Width;
        // 太小的区域不必放到失真，太大的区域也别超过产物上限
        return Math.Clamp(z, 1.0, 12.0);
    }

    private static double ClampZoom(Rectangle srcRect, double zoom)
    {
        if (zoom <= 0) return AutoZoom(srcRect);
        double maxByWidth = MaxOutputEdge / (double)Math.Max(1, srcRect.Width);
        double maxByHeight = MaxOutputEdge / (double)Math.Max(1, srcRect.Height);
        return Math.Clamp(zoom, 0.05, Math.Max(0.05, Math.Min(maxByWidth, maxByHeight)));
    }

    /// <summary>
    /// 在图上叠加坐标网格。刻度标注的是<b>源图坐标</b>，
    /// <paramref name="scale"/><paramref name="offset"/> 把源图坐标映射到本图的像素坐标。
    /// </summary>
    public static void DrawGrid(Bitmap bmp, int step, double scale, double offset, Color? color = null)
    {
        if (step <= 0) step = 100;
        var lineColor = color ?? Color.FromArgb(150, 255, 64, 64);
        var labelColor = Color.FromArgb(230, 255, 255, 255);
        var labelBg = Color.FromArgb(180, 0, 0, 0);

        using var g = Graphics.FromImage(bmp);
        using var pen = new Pen(lineColor, 1f);
        using var font = CreateFont(11f, FontStyle.Bold);
        using var labelBrush = new SolidBrush(labelColor);
        using var bgBrush = new SolidBrush(labelBg);

        // 源图坐标范围（本图覆盖的源图区间）
        double invScale = scale > 0 ? 1.0 / scale : 1.0;
        int srcLeft = (int)Math.Floor(-offset * invScale);
        int srcTop = srcLeft;
        int srcRight = (int)Math.Ceiling((bmp.Width - 1 - offset) * invScale);
        int srcBottom = (int)Math.Ceiling((bmp.Height - 1 - offset) * invScale);

        int firstX = (int)Math.Floor(srcLeft / (double)step) * step;
        int firstY = (int)Math.Floor(srcTop / (double)step) * step;

        for (int sx = firstX; sx <= srcRight; sx += step)
        {
            float px = (float)(offset + sx * scale);
            if (px < -1 || px > bmp.Width) continue;
            g.DrawLine(pen, px, 0, px, bmp.Height);
            DrawLabel(g, font, labelBrush, bgBrush, sx.ToString(), px + 2, 2);
        }

        for (int sy = firstY; sy <= srcBottom; sy += step)
        {
            float py = (float)(offset + sy * scale);
            if (py < -1 || py > bmp.Height) continue;
            g.DrawLine(pen, 0, py, bmp.Width, py);
            DrawLabel(g, font, labelBrush, bgBrush, sy.ToString(), 2, py + 2);
        }
    }

    private static void DrawLabel(Graphics g, Font font, Brush textBrush, Brush bgBrush, string text, float x, float y)
    {
        var size = g.MeasureString(text, font);
        g.FillRectangle(bgBrush, x - 1, y - 1, size.Width + 2, size.Height + 2);
        g.DrawString(text, font, textBrush, x, y);
    }

    /// <summary>把若干张同高的图横向并排，每张上方带标签。</summary>
    public static Bitmap SideBySide(IReadOnlyList<(string Label, Bitmap Image)> parts, int gap = 8)
    {
        if (parts.Count == 0) throw new ArgumentException("没有可并排的图像", nameof(parts));

        int labelH = 22;
        var font = CreateFont(12f, FontStyle.Bold);
        try
        {
            int totalW = parts.Sum(p => p.Image.Width) + gap * (parts.Count - 1);
            int maxH = parts.Max(p => p.Image.Height);
            var dst = new Bitmap(totalW, maxH + labelH, PixelFormat.Format32bppArgb);

            using var g = Graphics.FromImage(dst);
            g.Clear(Color.FromArgb(255, 24, 26, 30));
            using var textBrush = new SolidBrush(Color.White);

            int x = 0;
            foreach (var (label, img) in parts)
            {
                g.DrawString(label, font, textBrush, x + 2, 3);
                g.DrawImage(img, x, labelH);
                x += img.Width + gap;
            }
            return dst;
        }
        finally
        {
            font.Dispose();
        }
    }

    /// <summary>把多张裁剪拼成网格（每格带标签），用于一次视觉调用看多处。</summary>
    public static Bitmap Sheet(IReadOnlyList<(string Label, Bitmap Image)> tiles, int columns = 2)
    {
        if (tiles.Count == 0) throw new ArgumentException("没有可拼版的图像", nameof(tiles));
        columns = Math.Clamp(columns, 1, tiles.Count);

        int labelH = 20;
        int gap = 8;
        var font = CreateFont(11f, FontStyle.Bold);
        try
        {
            int cellW = tiles.Max(t => t.Image.Width);
            int cellH = tiles.Max(t => t.Image.Height) + labelH;
            int rows = (int)Math.Ceiling(tiles.Count / (double)columns);

            var dst = new Bitmap(columns * cellW + (columns + 1) * gap,
                                 rows * cellH + (rows + 1) * gap,
                                 PixelFormat.Format32bppArgb);

            using var g = Graphics.FromImage(dst);
            g.Clear(Color.FromArgb(255, 24, 26, 30));
            using var textBrush = new SolidBrush(Color.White);

            for (int i = 0; i < tiles.Count; i++)
            {
                int col = i % columns;
                int row = i / columns;
                int cellX = gap + col * (cellW + gap);
                int cellY = gap + row * (cellH + gap);

                g.DrawString(tiles[i].Label, font, textBrush, cellX + 2, cellY + 2);
                g.DrawImage(tiles[i].Image, cellX, cellY + labelH);
            }
            return dst;
        }
        finally
        {
            font.Dispose();
        }
    }

    /// <summary>
    /// 逐块比较两张同尺寸图的平均绝对差（0..1，按 RGB 三通道平均）。
    /// 自己算而不是读引擎的误差网格：这里衡量的是<b>实际渲染出来的画面</b>差多少，
    /// 与引擎内部的采样网格无关，也不受其分辨率影响。
    /// </summary>
    public static double[] TileDiff(Bitmap a, Bitmap b, int columns, int rows)
    {
        int w = Math.Min(a.Width, b.Width);
        int h = Math.Min(a.Height, b.Height);
        var result = new double[columns * rows];

        using var ba = ToArgb32(a, w, h, out int strideA, out byte[] bufA);
        using var bb = ToArgb32(b, w, h, out int strideB, out byte[] bufB);

        var sum = new double[result.Length];
        var count = new long[result.Length];

        for (int y = 0; y < h; y++)
        {
            int rowIdx = Math.Min(rows - 1, y * rows / h);
            int rowStartA = y * strideA;
            int rowStartB = y * strideB;

            for (int x = 0; x < w; x++)
            {
                int colIdx = Math.Min(columns - 1, x * columns / w);
                int idx = rowIdx * columns + colIdx;

                int pa = rowStartA + x * 4;
                int pb = rowStartB + x * 4;

                int d = Math.Abs(bufA[pa] - bufB[pb])
                      + Math.Abs(bufA[pa + 1] - bufB[pb + 1])
                      + Math.Abs(bufA[pa + 2] - bufB[pb + 2]);

                sum[idx] += d / (3.0 * 255.0);
                count[idx]++;
            }
        }

        for (int i = 0; i < result.Length; i++)
            result[i] = count[i] > 0 ? sum[i] / count[i] : 0;

        return result;
    }

    /// <summary>指定矩形内的平均绝对差（0..1）。用于按区域比较。</summary>
    public static double RegionDiff(Bitmap a, Bitmap b, Rectangle rect)
    {
        int w = Math.Min(a.Width, b.Width);
        int h = Math.Min(a.Height, b.Height);
        var r = ClampToImage(rect, w, h);
        if (r.Width <= 0 || r.Height <= 0) return 0;

        using var ba = ToArgb32(a, w, h, out int strideA, out byte[] bufA);
        using var bb = ToArgb32(b, w, h, out int strideB, out byte[] bufB);

        double sum = 0;
        long count = 0;
        for (int y = r.Y; y < r.Bottom; y++)
        {
            int rowA = y * strideA;
            int rowB = y * strideB;
            for (int x = r.X; x < r.Right; x++)
            {
                int pa = rowA + x * 4;
                int pb = rowB + x * 4;
                sum += (Math.Abs(bufA[pa] - bufB[pb])
                      + Math.Abs(bufA[pa + 1] - bufB[pb + 1])
                      + Math.Abs(bufA[pa + 2] - bufB[pb + 2])) / (3.0 * 255.0);
                count++;
            }
        }

        return count > 0 ? sum / count : 0;
    }

    /// <summary>
    /// 逐像素绝对差的可视化（差异放大 3 倍便于肉眼定位）。
    /// 这是"找位置"的工具，不是质量判据——它高亮的地方有时在观感上完全无所谓。
    /// </summary>
    public static Bitmap Difference(Bitmap a, Bitmap b)
    {
        int w = Math.Min(a.Width, b.Width);
        int h = Math.Min(a.Height, b.Height);
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);

        using var ba = ToArgb32(a, w, h, out int strideA, out byte[] bufA);
        using var bb = ToArgb32(b, w, h, out int strideB, out byte[] bufB);

        var da = ba.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = bb.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dd = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int strideD = Math.Abs(dd.Stride);
            var bufD = new byte[strideD * h];

            for (int y = 0; y < h; y++)
            {
                int ra = y * strideA, rb = y * strideB, rd = y * strideD;
                for (int x = 0; x < w; x++)
                {
                    int pa = ra + x * 4, pb = rb + x * 4, pd = rd + x * 4;
                    bufD[pd] = (byte)Math.Min(255, Math.Abs(bufA[pa] - bufB[pb]) * 3);
                    bufD[pd + 1] = (byte)Math.Min(255, Math.Abs(bufA[pa + 1] - bufB[pb + 1]) * 3);
                    bufD[pd + 2] = (byte)Math.Min(255, Math.Abs(bufA[pa + 2] - bufB[pb + 2]) * 3);
                    bufD[pd + 3] = 255;
                }
            }

            Marshal.Copy(bufD, 0, dd.Scan0, bufD.Length);
        }
        finally
        {
            ba.UnlockBits(da);
            bb.UnlockBits(db);
            dst.UnlockBits(dd);
        }

        return dst;
    }

    /// <summary>把若干张 Bitmap 逐一放到调用方给的容器里，并释放它们。</summary>
    public static IDisposable Release(params Bitmap?[] bitmaps) => new BitmapBag(bitmaps);

    private sealed class BitmapBag : IDisposable
    {
        private readonly Bitmap?[] _bitmaps;
        public BitmapBag(Bitmap?[] bitmaps) => _bitmaps = bitmaps;
        public void Dispose()
        {
            foreach (var b in _bitmaps) b?.Dispose();
        }
    }

    /// <summary>统一取 32bppArgb 的像素缓冲（<paramref name="target"/> 需与返回的 bitmap 一起释放）。</summary>
    private static Bitmap ToArgb32(Bitmap src, int w, int h, out int stride, out byte[] buffer)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(src, new Rectangle(0, 0, w, h),
                new Rectangle(0, 0, w, h), GraphicsUnit.Pixel);
        }

        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            stride = Math.Abs(data.Stride);
            buffer = new byte[stride * h];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return bmp;
    }
}
