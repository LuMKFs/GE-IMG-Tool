using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 透明度探测。
/// <para>
/// 单看 <c>PixelFormat</c> 不够用：一张 32bppArgb 的 PNG 完全可能每个像素都是不透明的，
/// 而"要不要用透明底模式"取决于**实际有没有透明像素**（见文档 §9.1 的模式选择）。
/// 所以这里按引擎的判定口径（alpha 低于阈值即视为透明）实测一遍。
/// </para>
/// </summary>
internal static class AlphaProbe
{
    /// <summary>返回 (是否存在透明像素, 透明像素占比)。无法探测时返回 (false, 0) 并退化为格式判断。</summary>
    public static (bool HasTransparentPixels, double Ratio) Analyze(System.Drawing.Bitmap bmp, int alphaThreshold)
    {
        bool formatHasAlpha = (bmp.PixelFormat & PixelFormat.Alpha) != 0
                           || (bmp.PixelFormat & PixelFormat.PAlpha) != 0;

        if ((bmp.PixelFormat & PixelFormat.Indexed) != 0)
            formatHasAlpha = bmp.Palette.Entries.Any(c => c.A < 255);
        if (!formatHasAlpha)
            return (false, 0);

        try
        {
            var rect = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                long total = (long)data.Width * data.Height;
                if (total <= 0) return (false, 0);

                var buffer = new byte[data.Width * 4];

                long transparent = 0;
                for (int y = 0; y < data.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, buffer, 0, buffer.Length);
                    for (int x = 0; x < data.Width; x++)
                    {
                        if (buffer[x * 4 + 3] < alphaThreshold) transparent++;
                    }
                }

                return (transparent > 0, transparent / (double)total);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        catch
        {
            // 探测失败时退回格式判断，宁可保守也不报错
            return (true, 0);
        }
    }
}
