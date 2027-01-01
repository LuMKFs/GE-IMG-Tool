using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 一行图元（已完成与 <see cref="LuaGenerator"/> 一致的换算：源图像素 / 度 / 0-255）。
/// </summary>
/// <remarks>
/// 字段与旧的紧凑行 <c>"t|x|y|w|h|rotDeg|rrggbbaa"</c> 语义完全一致，只是不再序列化成文本：
/// <list type="bullet">
/// <item><c>W/H</c> 是**外接尺寸**（圆 = 2r，椭圆/线 = 2rx × 2ry），不是半径；</item>
/// <item><c>RotDeg</c> 是**最终值**（顺时针度，圆恒为 0），运行时不再取负。</item>
/// </list>
/// </remarks>
public readonly record struct GpssShape(
    string Type, double X, double Y, double W, double H, double RotDeg,
    int R, int G, int B, int A);

/// <summary>GPSS 编码参数。默认值 = 在 179 个真实导出 / 56731 个图元上实测选出的组合。</summary>
/// <remarks>
/// 这些值必须与解码端（<c>geimg_pack.lua</c> 的 <c>PACK</c> 表）逐字段一致，
/// 否则码流解不出来。<c>Layout()</c> 的模型槽位数也必须与 Lua 的 <c>build_layout</c> 相同。
/// </remarks>
public sealed class GpssOptions
{
    /// <summary>位置量化步长（源图像素）。0.5 ⇒ 最大误差 0.25px。</summary>
    public double QPos { get; init; } = 0.5;

    /// <summary>尺寸量化步长。0.25 ⇒ 细线厚度误差 ≤0.125px。</summary>
    public double QSize { get; init; } = 0.25;

    /// <summary>位置用「前一个图元」做预测（残差编码）。</summary>
    public bool PosDelta { get; init; } = true;

    /// <summary>位置残差 bit-length 树的上下文数（1 = 不分上下文）。实测分上下文更差。</summary>
    public int PosCtx { get; init; } = 1;

    /// <summary>尺寸模型是否按类型分开（1 = 共用 / 3 = 分开）。实测持平。</summary>
    public int SizeCtx { get; init; } = 1;

    /// <summary>h 的上下文是否按 w 的量级分（1 = 不分）。实测持平。</summary>
    public int HWCtx { get; init; } = 1;

    /// <summary>颜色模型：<c>c1</c> = G + (R-G) + (B-G)（推荐）；<c>c0</c> = 三通道独立；<c>c1b</c>/<c>c2</c> = 更细上下文（实测更差，仅留作对照）。</summary>
    public string Color { get; init; } = "c1";

    /// <summary>alpha 上下文：<c>none</c>（推荐）/ <c>type</c> / <c>w16</c> / <c>h16</c>。</summary>
    public string Alpha { get; init; } = "none";

    /// <summary>角度归一化：<c>canon</c> 折到 [0,90)（推荐）；<c>raw</c> 保留 [0,360)。</summary>
    public string RotMode { get; init; } = "canon";

    /// <summary>写进 PACK 表、供解码端校验的位域（见私有仓库 docs/gpss/DESIGN_GPSS.md §3.5）。</summary>
    public int Flags
    {
        get
        {
            int f = 0;
            if (Color != "c1") f |= 1;
            if (RotMode != "canon") f |= 2;
            f |= Alpha switch { "none" => 0, "type" => 1 << 2, "w16" => 2 << 2, "h16" => 3 << 2, _ => 0 };
            if (!PosDelta) f |= 1 << 4;
            return f;
        }
    }

    internal void Validate()
    {
        if (!double.IsFinite(QPos) || !double.IsFinite(QSize) || QPos <= 0 || QSize <= 0) throw new ArgumentException("GPSS: q_pos/q_size 必须为正");
        if (PosCtx is not (1 or 4)) throw new ArgumentException("GPSS: pos_ctx 只支持 1 或 4");
        if (SizeCtx is not (1 or 3)) throw new ArgumentException("GPSS: size_ctx 只支持 1 或 3");
        if (HWCtx is not (1 or 4)) throw new ArgumentException("GPSS: h_wctx 只支持 1 或 4");
        if (Color is not ("c0" or "c1" or "c1b" or "c2")) throw new ArgumentException($"GPSS: 未知 color {Color}");
        if (Alpha is not ("none" or "type" or "w16" or "h16")) throw new ArgumentException($"GPSS: 未知 alpha {Alpha}");
        if (RotMode is not ("canon" or "raw")) throw new ArgumentException($"GPSS: 未知 rot_mode {RotMode}");
    }
}

/// <summary>
/// GPSS 编码器：图元数组 → 二进制码流 → base85 字符串。
/// </summary>
/// <remarks>
/// <para>
/// 设计见私有仓库 <c>GE_IMG_TOOL_WPF_cloud/docs/gpss/DESIGN_GPSS.md</c>。压缩比实测 **4.5x**（45.65 → 10.14 字符/图元），
/// 实测数据：179 个真实导出 / 56731 个图元。
/// </para>
/// <para>
/// <b>位精确性要求</b>：本编码器与沙箱侧 <c>geimg_pack.lua</c> 解码器必须逐位一致，
/// 任何一处不同都会导致整段码流解错。四处容易踩的坑（都已在下面处理）：
/// <list type="number">
/// <item>取整用 <see cref="Math.Round(double)"/>（默认 ToEven = Python 的 <c>round()</c>）。
/// 不要用 <c>Math.Round(v, MidpointRounding.AwayFromZero)</c>，q_pos=0.5 时会产生半整数，
/// 两种舍入会给出不同的整数。</item>
/// <item>角度取模要用 <see cref="Mod"/>（Python 语义：结果符号随除数）。
/// C# 的 <c>%</c> 对 -52.5 % 180 给 -52.5，而 Python 给 127.5 —— 直接用 <c>%</c> 会错。</item>
/// <item><c>(range &gt;&gt; 11) * p</c> 必须用 <c>ulong</c> 中间量：两个 uint 相乘会静默溢出 32 位。</item>
/// <item>模型更新 <c>p += (2048 - p) &gt;&gt; 5</c> 中 p 必须保持 int 且为正。</item>
/// </list>
/// </para>
/// </remarks>
public static class GpssEncoder
{
    // ── 区间编码器常量（与 Lua 解码器逐字对应） ──
    private const int ProbBits = 11;
    private const int ProbInit = 1 << (ProbBits - 1);   // 1024
    private const int Half = 1 << ProbBits;             // 2048
    private const int Move = 5;
    private const uint Top = 1u << 24;
    private const uint Mask32 = 0xFFFFFFFFu;
    private const int Version = 1;

    /// <summary>base85 字母表：可打印 ASCII(0x21–0x7E) 去掉 <c>"</c> 与 <c>\</c>，共 85 个。</summary>
    private const string Alpha85 =
        "!#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvw";

    private static readonly string[] TypeNames = { "circle", "ellipse", "line" };

    // ─────────────────────────────────────────────────────────── 区间编码器

    private sealed class RangeEncoder
    {
        private ulong _low;
        private uint _range = Mask32;
        private byte _cache;
        private int _cacheSize = 1;
        private readonly List<byte> _out = new(1 << 16);

        public void EncodeBit(int[] probs, int i, int bit)
        {
            int p = probs[i];
            // 必须用 ulong： (range>>11) 最大 2^21-1，乘 p(≤2047) 接近 2^32，uint*uint 会溢出
            uint bound = (uint)((ulong)(_range >> ProbBits) * (ulong)p);
            if (bit == 0)
            {
                _range = bound;
                probs[i] = p + ((Half - p) >> Move);
            }
            else
            {
                _low += bound;
                _range -= bound;
                probs[i] = p - (p >> Move);
            }
            while (_range < Top)
            {
                _range <<= 8;
                ShiftLow();
            }
        }

        public void EncodeDirect(int value, int nbits)
        {
            for (int i = nbits - 1; i >= 0; i--)
            {
                _range >>= 1;
                if (((value >> i) & 1) != 0) _low += _range;
                while (_range < Top)
                {
                    _range <<= 8;
                    ShiftLow();
                }
            }
        }

        private void ShiftLow()
        {
            if (_low < 0xFF000000UL || _low > Mask32)
            {
                ulong carry = _low >> 32;
                _out.Add((byte)(_cache + carry));
                for (int k = 1; k < _cacheSize; k++) _out.Add((byte)(0xFF + carry));
                _cache = (byte)((_low >> 24) & 0xFF);
                _cacheSize = 0;
            }
            _cacheSize++;
            _low = (_low & 0xFFFFFFUL) << 8;
        }

        public byte[] Finish()
        {
            for (int i = 0; i < 5; i++) ShiftLow();   // 固定 5 次，解码端固定读 5 字节
            return _out.ToArray();
        }
    }

    // ─────────────────────────────────────────────────────────── 模型布局

    /// <summary>模型基址（0 基）与总槽位数。必须与 <c>geimg_pack.lua</c> 的 <c>build_layout</c> 一致。</summary>
    internal static (Dictionary<string, int> Bases, int Count) Layout(GpssOptions o)
    {
        var b = new Dictionary<string, int>();
        int off = 0;
        void Add(string name, int size) { b[name] = off; off += size; }

        Add("type", 4);
        Add("px", 16 * o.PosCtx);
        Add("py", 16 * o.PosCtx);
        Add("w", 16 * o.SizeCtx);
        Add("h", 16 * o.SizeCtx * o.HWCtx);
        Add("rot", 256);
        Add("g", 256);
        switch (o.Color)
        {
            case "c0":
                Add("r", 256); Add("b", 256); Add("dr", 0); Add("db", 0);
                break;
            case "c1":
                Add("dr", 16 * 512); Add("db", 16 * 512);
                break;
            case "c1b":
                Add("dr", 32 * 512); Add("db", 32 * 512);
                break;
            default: // c2
                Add("dr", 16 * 512); Add("db", 16 * 4 * 512);
                break;
        }
        Add("a", o.Alpha switch { "type" => 3, "w16" => 16, "h16" => 16, _ => 1 } * 256);
        return (b, off);
    }

    // ─────────────────────────────────────────────────────────── 二值化

    private static void Tree(RangeEncoder rc, int[] probs, int baseIdx, int nbits, int value)
    {
        int m = 1;
        for (int i = nbits - 1; i >= 0; i--)
        {
            int bit = (value >> i) & 1;
            rc.EncodeBit(probs, baseIdx + m, bit);
            m = (m << 1) | bit;
        }
    }

    /// <summary>无符号量：4bit 树编 bit-length，其余低位直通。</summary>
    private static void UInt(RangeEncoder rc, int[] probs, int baseIdx, int value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "GPSS 无符号字段不能为负。");
        int nb = BitLen(value);
        if (nb > 15) throw new ArgumentOutOfRangeException(nameof(value), $"GPSS: 值 {value} 超出 15 位表示范围");
        Tree(rc, probs, baseIdx, 4, nb);
        if (nb > 1) rc.EncodeDirect(value - (1 << (nb - 1)), nb - 1);
    }

    private static int BitLen(int v)
    {
        int n = 0;
        while (v > 0) { v >>= 1; n++; }
        return n;
    }

    private static int Zig(int v) => v >= 0 ? v << 1 : ((-v) << 1) - 1;

    /// <summary>Python 语义的取模（结果符号随除数）。C# 的 <c>%</c> 语义不同，必须用这个。</summary>
    internal static double Mod(double a, double b) => a - b * Math.Floor(a / b);

    // GPSS v1 writes a four-bit length. Position deltas use zigzag, so the
    // safe range for either sign is half the width/height range. Select each
    // grid independently and preserve the existing v1 wire format.
    public static GpssOptions GeometryOptions(IReadOnlyList<GpssShape> shapes, bool precise)
    {
        double positionStep = precise ? .0625 : .5;
        double sizeStep = precise ? .0625 : .25;
        double previousX = 0, previousY = 0;
        foreach (var s in shapes)
        {
            if (!double.IsFinite(s.X) || !double.IsFinite(s.Y) ||
                !double.IsFinite(s.W) || !double.IsFinite(s.H) || s.W < 0 || s.H < 0)
                throw new ArgumentOutOfRangeException(nameof(shapes), "图元坐标或尺寸无效。");
            // Allow one rounding unit when two adjacent centers round apart.
            double delta = Math.Max(Math.Abs(s.X - previousX), Math.Abs(s.Y - previousY));
            while (delta > 16382 * positionStep || Math.Max(Math.Abs(s.X), Math.Abs(s.Y)) > int.MaxValue * .5 * positionStep)
                positionStep *= 2;
            while (Math.Max(s.W, s.H) > 32767 * sizeStep) sizeStep *= 2;
            previousX = s.X;
            previousY = s.Y;
        }
        return new GpssOptions { QPos = positionStep, QSize = sizeStep };
    }

    private readonly record struct Geometry(int X, int Y, int W, int H, int Rotation, int Bits);

    private static Geometry Quantize(GpssShape s, GpssOptions o)
    {
        int x = checked((int)Math.Round(s.X / o.QPos));
        int y = checked((int)Math.Round(s.Y / o.QPos));
        int w = checked((int)Math.Round(s.W / o.QSize));
        int h = checked((int)Math.Round(s.H / o.QSize));
        if (s.Type == "circle") return new(x, y, w, w, 0, 8);

        bool canon = o.RotMode == "canon";
        double angle = Mod(s.RotDeg, canon ? 180.0 : 360.0);
        if (canon && angle >= 90.0) { angle -= 90.0; (w, h) = (h, w); }
        double span = canon ? 90.0 : 360.0;
        double limit = (span / 90.0) * 2.62 * (w * o.QSize);
        int bits = 8;
        while (bits < 13 && (1 << bits) < limit) bits++;
        double step = span / (1 << bits);
        int value = Math.Min((int)Math.Round(angle / step), (1 << bits) - 1);
        return new(x, y, w, h, value, bits);
    }

    /// <summary>使用与编码器相同的量化，恢复 Lua 解码器得到的源图像素坐标与角度。</summary>
    public static GpssShape Project(GpssShape s, GpssOptions options)
    {
        var g = Quantize(s, options);
        double step = (options.RotMode == "canon" ? 90.0 : 360.0) / (1 << g.Bits);
        return s with { X = g.X * options.QPos, Y = g.Y * options.QPos,
            W = g.W * options.QSize, H = g.H * options.QSize, RotDeg = g.Rotation * step };
    }

    // ─────────────────────────────────────────────────────────── 主流程

    /// <summary>编码成二进制码流。</summary>
    public static byte[] Encode(IReadOnlyList<GpssShape> shapes, GpssOptions? options = null)
    {
        var o = options ?? new GpssOptions();
        o.Validate();
        var (b, n) = Layout(o);
        var probs = new int[n];
        for (int i = 0; i < n; i++) probs[i] = ProbInit;
        var rc = new RangeEncoder();

        int prevX = 0, prevY = 0, zx = 0, zy = 0;
        foreach (var s in shapes)
        {
            int tp = Array.IndexOf(TypeNames, s.Type);
            if (tp < 0) throw new ArgumentException($"GPSS: 未知图元类型 {s.Type}");
            Tree(rc, probs, b["type"], 2, tp);

            // ── 位置（相对前一个图元的残差）
            var geo = Quantize(s, o);
            int x = geo.X, y = geo.Y;
            int cbx = Math.Min(o.PosCtx - 1, BitLen(zx) / 3) * 16;
            UInt(rc, probs, b["px"] + cbx, o.PosDelta ? Zig(x - prevX) : x);
            zx = Math.Abs(x - prevX);
            int cby = Math.Min(o.PosCtx - 1, BitLen(zy) / 3) * 16;
            UInt(rc, probs, b["py"] + cby, o.PosDelta ? Zig(y - prevY) : y);
            zy = Math.Abs(y - prevY);
            prevX = x; prevY = y;

            // ── 尺寸 + 角度归一化
            int w = geo.W, h = geo.H;
            int tc = o.SizeCtx == 3 ? tp : 0;
            UInt(rc, probs, b["w"] + tc * 16, w);
            if (s.Type != "circle")
            {
                int hb = o.HWCtx > 1 ? Math.Min(o.HWCtx - 1, BitLen(w) / 3) : 0;
                UInt(rc, probs, b["h"] + (tc * o.HWCtx + hb) * 16, h);

                int extra = geo.Bits - 8, v = geo.Rotation;
                Tree(rc, probs, b["rot"], 8, v >> extra);
                rc.EncodeDirect(v & ((1 << extra) - 1), extra);
            }

            // ── 颜色：G 先编，再编 (R-G)、(B-G)——通道相关性很强，这样比三通道独立省 4%
            Tree(rc, probs, b["g"], 8, s.G);
            if (o.Color == "c0")
            {
                Tree(rc, probs, b["r"], 8, s.R);
                Tree(rc, probs, b["b"], 8, s.B);
            }
            else
            {
                int sh = o.Color is "c1" or "c2" ? 4 : 3;
                int dr = s.R - s.G + 255;
                Tree(rc, probs, b["dr"] + (s.G >> sh) * 512, 9, dr);
                int ctx = s.G >> sh;
                if (o.Color == "c2") ctx = ctx * 4 + (dr >> 7);
                Tree(rc, probs, b["db"] + ctx * 512, 9, s.B - s.G + 255);
            }

            // ── alpha
            int actx = o.Alpha switch
            {
                "type" => tp,
                "w16" => Math.Min(15, BitLen(w) * 2),
                "h16" => Math.Min(15, BitLen(h) * 2),
                _ => 0,
            };
            Tree(rc, probs, b["a"] + actx * 256, 8, s.A);
        }
        return rc.Finish();
    }

    // ─────────────────────────────────────────────────────────── 运输层

    /// <summary>4 字节 → 5 个 base85 字符；末尾补 0 字节到 4 的倍数（解码端靠 count 截断）。</summary>
    public static string ToBase85(ReadOnlySpan<byte> data)
    {
        int pad = (4 - data.Length % 4) % 4;
        var sb = new StringBuilder((data.Length + pad) / 4 * 5 + 8);
        Span<char> c = stackalloc char[5];
        for (int i = 0; i < data.Length + pad; i += 4)
        {
            uint v = 0;
            for (int k = 0; k < 4; k++)
            {
                int idx = i + k;
                v = (v << 8) | (idx < data.Length ? data[idx] : (byte)0);
            }
            for (int k = 4; k >= 0; k--)
            {
                c[k] = Alpha85[(int)(v % 85)];
                v /= 85;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>把 base85 串切成 Lua 源码里的字符串数组（每行 ≤ perLine 字符）。</summary>
    public static string[] ChunkBlob(string blob85, int perLine = 100)
    {
        if (perLine < 5) perLine = 5;
        int lines = (blob85.Length + perLine - 1) / perLine;
        var result = new string[lines];
        for (int i = 0; i < lines; i++)
            result[i] = blob85.Substring(i * perLine, Math.Min(perLine, blob85.Length - i * perLine));
        return result;
    }

    /// <summary>一步到位：编码 + base85。</summary>
    public static string EncodeBase85(IReadOnlyList<GpssShape> shapes, GpssOptions? options = null)
        => ToBase85(Encode(shapes, options));

    /// <summary>生成写进 Lua 的 <c>PACK</c> 表（参数 + count，解码端据此建模型）。</summary>
    public static string BuildPackTable(GpssOptions o, int count)
    {
        var sb = new StringBuilder();
        sb.Append("local PACK = {\n");
        sb.Append($"  version = {Version},\n");
        sb.Append($"  count   = {count},\n");
        sb.Append("  q_pos   = ").Append(o.QPos.ToString("0.####", CultureInfo.InvariantCulture)).Append(",\n");
        sb.Append("  q_size  = ").Append(o.QSize.ToString("0.####", CultureInfo.InvariantCulture)).Append(",\n");
        sb.Append($"  flags   = {o.Flags},\n");
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>
    /// 由数据集里的图元字典（<c>DatasetExporter</c> 产出的 entries）换算成编码输入。
    /// </summary>
    /// <remarks>
    /// 换算规则与 <see cref="LuaGenerator"/> 的紧凑行**完全一致**：
    /// 圆用 <c>r</c>，椭圆/线用 <c>rx/ry/a</c>；<c>a</c> 是弧度，导出成度并取负；
    /// <c>w/h</c> 存外接尺寸。这样两种导出格式在画布上等价。
    /// </remarks>
    public static GpssShape FromEntry(Dictionary<string, object?> entry)
    {
        string type = (string)(entry["t"] ?? "circle");
        double x = Convert.ToDouble(entry["x"], CultureInfo.InvariantCulture);
        double y = Convert.ToDouble(entry["y"], CultureInfo.InvariantCulture);
        double w, h;
        if (type == "circle")
        {
            w = h = Convert.ToDouble(entry["r"], CultureInfo.InvariantCulture) * 2;
        }
        else
        {
            w = Convert.ToDouble(entry["rx"], CultureInfo.InvariantCulture) * 2;
            h = Convert.ToDouble(entry["ry"], CultureInfo.InvariantCulture) * 2;
        }
        double angle = type == "circle" ? 0 : Convert.ToDouble(entry["a"] ?? 0.0, CultureInfo.InvariantCulture);
        double rotDeg = type == "circle" ? 0 : -angle * 180.0 / Math.PI;

        var rgba = (int[])(entry["rgba"] ?? new[] { 0, 0, 0, 255 });
        return new GpssShape(type, x, y, w, h, rotDeg, rgba[0], rgba[1], rgba[2], rgba[3]);
    }

    /// <summary>批量换算。</summary>
    public static List<GpssShape> FromEntries(IReadOnlyList<Dictionary<string, object?>> entries)
    {
        var list = new List<GpssShape>(entries.Count);
        foreach (var e in entries) list.Add(FromEntry(e));
        return list;
    }

    /// <summary>模型槽位数（内存占用 ≈ 3 字节/槽位；默认 17220 槽 ≈ 70KB，另加数组头）。</summary>
    public static int ModelCount(GpssOptions? options = null) => Layout(options ?? new GpssOptions()).Count;

    /// <summary>按 GPSS v1 规范 §3.5 的 flags 位域解析（规范见私有仓库 docs/gpss/DESIGN_GPSS.md；这里给校验用）。</summary>
    public static string Describe(GpssOptions o, int count)
        => $"GPSS v{Version} count={count} q_pos={o.QPos} q_size={o.QSize} "
           + $"color={o.Color} alpha={o.Alpha} rot={o.RotMode} pos_delta={o.PosDelta} flags={o.Flags}";
}
