using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 源图的客观特征统计，用于给出**资源规划**类的参数建议。
/// </summary>
/// <remarks>
/// <para>
/// 这里只做"看清图是什么样"，不做"判断拟合得好不好"。区分很重要（方案 原则 E）：
/// 用像素指标当**质量判据**是不对的，但用它来估"这张图大概需要多少图元、要不要开某个开关"
/// 属于资源规划，是合理用途。
/// </para>
/// <para>
/// 所有指标都在**降采样后**的小图上算（长边 ≤ 400），所以统计很快，而且比值与分辨率无关。
/// </para>
/// </remarks>
public sealed class ImageStats
{
    private const int SampleLongEdge = 400;

    /// <summary>边缘判定：相邻像素亮度差超过该值算边缘。</summary>
    private const double EdgeThreshold = 22.0 / 255.0;

    /// <summary>平坦判定：3×3 邻域亮度极差小于该值算平坦。</summary>
    private const double FlatThreshold = 7.0 / 255.0;

    /// <summary>暗像素判定：亮度低于该值。</summary>
    private const double DarkThreshold = 64.0 / 255.0;

    /// <summary>颜色量化：每通道 5 bit（32 级）。</summary>
    private const int ColorBits = 5;

    /// <summary>某个量化色要占到该比例以上才算"用到的颜色"。</summary>
    private const double ColorShareThreshold = 0.0008;

    public int Width { get; init; }
    public int Height { get; init; }
    public bool HasAlpha { get; init; }

    /// <summary>透明像素占比（alpha 低于阈值）。</summary>
    public double TransparentRatio { get; init; }

    /// <summary>边缘像素占比。高 → 线稿/描边多。</summary>
    public double EdgeDensity { get; init; }

    /// <summary>平坦像素占比。高 → 大片平涂色块。</summary>
    public double FlatRatio { get; init; }

    /// <summary>量化后实际用到的颜色数。少 → 色板简单。</summary>
    public int DistinctColors { get; init; }

    /// <summary>暗像素占比。高 → 深色背景（影响是否值得开黑白交替）。</summary>
    public double DarkRatio { get; init; }

    /// <summary>平均亮度（只统计可见像素）。</summary>
    public double MeanLuma { get; init; }

    /// <summary>可见像素占全图比例（1 - 完全透明占比）。</summary>
    public double VisibleRatio { get; init; }

    /// <summary>
    /// 主色占比：出现最多的那个量化色占**可见像素**的比例。
    /// <para>
    /// 这是区分"平涂/色板简单"与"平滑渐变"的关键信号——两者都可能有大片低方差区域
    /// （<see cref="FlatRatio"/> 高），但平涂图会有一个压倒性的主色，渐变图则分摊到很多桶。
    /// 自测时正是因为缺这个信号，把厚涂插画误判成了平涂。
    /// </para>
    /// </summary>
    public double TopColorShare { get; init; }

    /// <summary>长边。</summary>
    public int LongEdge => Math.Max(Width, Height);

    public static ImageStats Analyze(Bitmap source, int alphaThreshold)
    {
        int sw, sh;
        if (Math.Max(source.Width, source.Height) > SampleLongEdge)
        {
            double k = SampleLongEdge / (double)Math.Max(source.Width, source.Height);
            sw = Math.Max(1, (int)Math.Round(source.Width * k));
            sh = Math.Max(1, (int)Math.Round(source.Height * k));
        }
        else
        {
            sw = source.Width;
            sh = source.Height;
        }

        // 统一到 32bppArgb 再取缓冲，后面所有统计都在这个缓冲上做
        using var small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(source, new Rectangle(0, 0, sw, sh));
        }

        var rect = new Rectangle(0, 0, sw, sh);
        var data = small.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] buf;
        int stride;
        try
        {
            stride = Math.Abs(data.Stride);
            buf = new byte[stride * sh];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
        }
        finally
        {
            small.UnlockBits(data);
        }

        int n = sw * sh;
        var luma = new double[n];
        var visible = new bool[n];
        var buckets = new Dictionary<int, int>();

        long transparent = 0, dark = 0, visibleCount = 0;
        double lumaSum = 0;

        for (int y = 0; y < sh; y++)
        {
            int row = y * stride;
            for (int x = 0; x < sw; x++)
            {
                int p = row + x * 4;
                byte b = buf[p], gg = buf[p + 1], r = buf[p + 2], a = buf[p + 3];
                int i = y * sw + x;

                // Rec.601 亮度
                double l = (0.299 * r + 0.587 * gg + 0.114 * b) / 255.0;
                luma[i] = l;

                // 透明像素不算"内容"：很多 PNG 的透明区在缓冲里是黑色，
                // 若把它算进去，整图会被记成"深色为主"、边缘与平坦占比也被带偏
                // （自测时 logo/文字/渐变都因此被误判，并错误建议了黑白交替）。
                if (a < alphaThreshold)
                {
                    transparent++;
                    continue;
                }

                visible[i] = true;
                visibleCount++;
                lumaSum += l;
                if (l < DarkThreshold) dark++;

                int shift = 8 - ColorBits;
                int key = (r >> shift) << (ColorBits * 2) | (gg >> shift) << ColorBits | (b >> shift);
                buckets.TryGetValue(key, out var c);
                buckets[key] = c + 1;
            }
        }

        long edge = 0, flat = 0, interior = 0;
        for (int y = 1; y < sh - 1; y++)
        {
            for (int x = 1; x < sw - 1; x++)
            {
                // 只看"自己与四邻都可见"的像素，避免透明边界被当成边缘
                if (!visible[y * sw + x] || !visible[y * sw + x - 1] || !visible[y * sw + x + 1]
                    || !visible[(y - 1) * sw + x] || !visible[(y + 1) * sw + x]) continue;

                double c = luma[y * sw + x];
                double min = c, max = c;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        double v = luma[(y + dy) * sw + (x + dx)];
                        if (v < min) min = v;
                        if (v > max) max = v;
                    }
                }

                interior++;
                if (max - min < FlatThreshold) flat++;
                // 与左/上邻居的差异，近似梯度幅值
                double gx = Math.Abs(c - luma[y * sw + x - 1]);
                double gy = Math.Abs(c - luma[(y - 1) * sw + x]);
                if (Math.Max(gx, gy) > EdgeThreshold) edge++;
            }
        }

        long visibleTotal = Math.Max(1, visibleCount);
        int minCount = Math.Max(1, (int)(visibleTotal * ColorShareThreshold));
        int distinct = buckets.Count(kv => kv.Value >= minCount);
        int topBucket = buckets.Count > 0 ? buckets.Values.Max() : 0;

        return new ImageStats
        {
            Width = source.Width,
            Height = source.Height,
            HasAlpha = transparent > 0,
            TransparentRatio = n > 0 ? transparent / (double)n : 0,
            VisibleRatio = n > 0 ? visibleCount / (double)n : 0,
            EdgeDensity = interior > 0 ? edge / (double)interior : 0,
            FlatRatio = interior > 0 ? flat / (double)interior : 0,
            DistinctColors = distinct,
            TopColorShare = topBucket / (double)visibleTotal,
            DarkRatio = dark / (double)visibleTotal,
            MeanLuma = lumaSum / visibleTotal,
        };
    }
}
