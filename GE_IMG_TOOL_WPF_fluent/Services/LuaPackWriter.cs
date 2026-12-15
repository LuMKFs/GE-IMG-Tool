using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GE_IMG_Tool.Services;

/// <summary>Lua 产物里的数据落地方式。</summary>
public enum PackMode
{
    /// <summary>传统明文紧凑行（<c>"c|x|y|w|h|rotDeg|rrggbbaa"</c>）。体积是 GPSS 的 4.5 倍。</summary>
    Off,

    /// <summary>GPSS 紧凑包，解码器**内联**进同一个脚本（自包含单文件，推荐）。</summary>
    Inline,

    /// <summary>GPSS 紧凑包，解码器放在同目录的 <c>geimg_pack.lua</c>。
    /// 体积最优，但沙箱里要额外映射一个文件，且「同一容器下两个脚本是否共享全局」**未实测**。</summary>
    External,
}

/// <summary>一次 GPSS 编码的体积统计（给界面/CLI/manifest 用）。</summary>
public sealed record PackStats(int Shapes, int Bytes, int Chars, int LegacyChars)
{
    /// <summary>相对传统明文的压缩比（越大越好）。</summary>
    public double Ratio => Chars > 0 ? (double)LegacyChars / Chars : 1.0;

    /// <summary>base85 字符数 → Lua 源码里还要加引号与逗号，约 +4 字符/图元。</summary>
    public override string ToString()
        => $"{Shapes} 图元 {Bytes} 字节 → {Chars} 字符（明文 {LegacyChars} 字符，{Ratio:F2}x）";
}

/// <summary>
/// 把图元字典编成写进 Lua 的 GPSS 数据块（<c>PACK</c> + <c>BLOB</c>），并加载解码器源码。
/// </summary>
/// <remarks>
/// <para>
/// 单独抽出来的原因：<see cref="LuaGenerator"/> 里那部分与 <c>FittingEngine</c> 纠缠在一起，
/// 不好单测。这里全是纯函数（输入 = 图元字典 + 选项，输出 = 字符串），
/// 于是可以用一个控制台程序直接验证「图元 → Lua 源码 → 解码器还原」这条链。
/// </para>
/// <para>
/// 编码参数见 <see cref="GpssOptions"/>；格式规范见私有仓库 <c>docs/gpss/DESIGN_GPSS.md</c>。
/// </para>
/// </remarks>
public static class LuaPackWriter
{
    /// <summary>GPSS 码流里的格式版本，写进 <c>PACK.version</c>，解码端不认就报错。</summary>
    public const int FormatVersion = 1;

    /// <summary>内联时解码器在脚本里的行数上限（超过就建议改用 External）。</summary>
    public const int InlineDecoderBytes = 8853;

    /// <summary>内联压缩的净收益门槛（绝对量，字符）：省下来的必须比这个多才值得塞解码器。</summary>
    public const int InlineMinNetSavingChars = 2048;

    /// <summary>内联压缩的净收益门槛（相对量）：净节省还须达到明文的这个比例。</summary>
    public const double InlineMinNetSavingRatio = 0.15;

    /// <summary>内联压缩的净节省字符数 = 明文 − 压缩数据 − 内联解码器。为负说明压完反而更大。</summary>
    public static int InlineNetSaving(PackStats stats)
        => stats.LegacyChars - (stats.Chars + InlineDecoderBytes);

    /// <summary>
    /// 内联压缩到底划不划算。不划算时导出应退回明文（<see cref="PackMode.Off"/>）。
    /// </summary>
    /// <remarks>
    /// 口径（见私有仓库 docs/gpss/DESIGN_GPSS.md §4.1）：明文约 45.65 字符/图元，
    /// 压缩后约 10.14 字符/图元，净省约 35.5 字符/图元；而内联解码器固定占
    /// <see cref="InlineDecoderBytes"/> 字符。所以交叉点约 8853 / 35.5 ≈ 250 图元。
    /// 低于它再压缩就是净亏 —— 曾经 80 图元的样本"压缩"完从 4.3 KB 涨到 20.9 KB，
    /// 就是因为导出端没有这道判断（本方法就是补这个缺口）。
    /// 外置模式（<see cref="PackMode.External"/>）脚本里不含解码器，不受此限。
    /// </remarks>
    public static bool ShouldUseInline(PackStats stats)
    {
        int net = InlineNetSaving(stats);
        return net >= InlineMinNetSavingChars && net >= stats.LegacyChars * InlineMinNetSavingRatio;
    }

    /// <summary>明文紧凑行的实测字符/图元（全语料 179 文件 / 56731 图元）。</summary>
    public const double LegacyCharsPerShape = 45.65;

    /// <summary>GPSS base85 码流的实测字符/图元（同一测试集，不含每行的引号逗号）。</summary>
    public const double PackedCharsPerShape = 10.14;

    /// <summary>
    /// 内联划算的最小图元数（由 <see cref="ShouldUseInline"/> 反推，约 310 个）。
    /// 界面用它告诉用户「再补几个图元才值得压缩」。
    /// </summary>
    public static int InlineCrossoverShapes()
    {
        for (int n = 1; n <= 1_000_000; n++)
        {
            var st = new PackStats(n, 0,
                (int)(PackedCharsPerShape * n), (int)(LegacyCharsPerShape * n));
            if (ShouldUseInline(st)) return n;
        }
        return -1;
    }

    private static readonly GpssOptions Default = new();

    /// <summary>默认编码参数（实测最优组合）。</summary>
    public static GpssOptions DefaultOptions => Default;

    /// <summary>读嵌入的 Lua 解码器源码（<c>res/geimg_pack.lua</c>）。</summary>
    /// <remarks>
    /// 和解码模板一样用嵌入资源：无论程序从哪个目录启动都读得到，
    /// 同时 <c>res/geimg_pack.lua</c> 本身在仓库里可读可改可单独校验。
    /// </remarks>
    public static string LoadDecoder()
    {
        var asm = typeof(LuaPackWriter).Assembly;
        using var stream = asm.GetManifestResourceStream("geimg_pack.lua")
            ?? throw new InvalidOperationException(
                "找不到嵌入的 Lua 解码器 geimg_pack.lua：构建配置里漏了 EmbeddedResource？");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 生成要注入模板 <c>__PACK__</c> 位置的数据块。
    /// <paramref name="legacyChars"/> 传传统明文的字符数，用于统计压缩比。
    /// </summary>
    public static string BuildPackBlock(
        IReadOnlyList<Dictionary<string, object?>> entries,
        out PackStats stats,
        GpssOptions? options = null,
        int legacyChars = 0,
        int perLine = 100)
    {
        var o = options ?? Default;
        var shapes = GpssEncoder.FromEntries(entries);
        byte[] bytes = GpssEncoder.Encode(shapes, o);
        string blob = GpssEncoder.ToBase85(bytes);
        stats = new PackStats(entries.Count, bytes.Length, blob.Length, legacyChars);

        var sb = new StringBuilder(blob.Length + 512);
        sb.AppendLine("-- ── GPSS 紧凑数据（base85）────────────────────────────────────────");
        sb.AppendLine("-- 4 字节 → 5 个可打印字符；解码器：geimg_pack.lua（或本文件开头的内联副本）");
        sb.AppendLine("-- 参数与量化口径就写在下面的 PACK 表里；码流为 GPSS v1 区间编码");
        sb.AppendLine(GpssEncoder.BuildPackTable(o, entries.Count));
        sb.AppendLine();
        sb.AppendLine("local BLOB = {");
        foreach (var line in GpssEncoder.ChunkBlob(blob, perLine))
            sb.Append("  \"").Append(line).AppendLine("\",");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>把解码器包成一段可内联的语句（模板里当 <c>local Gpss</c> 用）。</summary>
    public static string WrapInlineDecoder(string decoderSource)
    {
        var sb = new StringBuilder(decoderSource.Length + 128);
        sb.AppendLine("-- ══ GPSS 解码器（内联副本；与 res/geimg_pack.lua 同源，改一处要一起改）══");
        sb.AppendLine("local Gpss = (function()");
        sb.Append(decoderSource);
        if (!decoderSource.EndsWith('\n')) sb.AppendLine();
        sb.AppendLine("end)()");
        return sb.ToString();
    }

    /// <summary>
    /// 去掉注释，给「内联」用——解码器里大半是说明文字，内联时没必要每个导出脚本都带一份
    /// （外置文件仍保持可读）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>必须按 Lua 词法删，不能按行删。</b>解码器的文件头是 <c>--[[ ... ]]</c> 长注释：
    /// 若按"行首是 <c>--</c> 就删"，那条 <c>--[[</c> 会被删掉、注释正文变成代码，
    /// 生成一份语法都不合法的脚本。真踩过：项目自带的 <c>scripts/check-lua.py</c> 报出
    /// "')' 没有对应的 '('、块结构不平衡（end 比开块多 1）"。
    /// </para>
    /// <para>
    /// 这里正确处理：长注释（整块删掉）、长字符串 <c>[[...]]</c>（原样保留）、
    /// 短字符串（原样保留，含转义）、行注释（删到行尾、保留换行以免行号错位）。
    /// </para>
    /// </remarks>
    public static string StripComments(string luaSource)
    {
        var sb = new StringBuilder(luaSource.Length);
        int i = 0, n = luaSource.Length;
        while (i < n)
        {
            char c = luaSource[i];

            // 注释：--[[ 长注释 ]] 或 -- 行注释
            if (c == '-' && i + 1 < n && luaSource[i + 1] == '-')
            {
                int body = LongBracketOpen(luaSource, i + 2);
                if (body > 0)
                {
                    int close = LongBracketClose(luaSource, body);
                    i = close < 0 ? n : close;
                    sb.Append('\n');
                    continue;
                }
                int eol = luaSource.IndexOf('\n', i);
                i = eol < 0 ? n : eol;      // 保留换行本身
                continue;
            }

            // 长字符串 [[ ... ]]：原样保留
            if (c == '[')
            {
                int body = LongBracketOpen(luaSource, i);
                if (body > 0)
                {
                    int close = LongBracketClose(luaSource, body);
                    if (close < 0) close = n;
                    sb.Append(luaSource, i, close - i);
                    i = close;
                    continue;
                }
            }

            // 短字符串 "..." / '...'：原样保留（含 \ 转义）
            if (c == '"' || c == '\'')
            {
                int j = i + 1;
                while (j < n)
                {
                    if (luaSource[j] == '\\') { j += 2; continue; }
                    if (luaSource[j] == c) { j++; break; }
                    j++;
                }
                if (j > n) j = n;
                sb.Append(luaSource, i, j - i);
                i = j;
                continue;
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 若 <paramref name="start"/> 处是长括号开头（<c>[</c> <c>=</c>* <c>[</c>），
    /// 返回内容起点（第二个 <c>[</c> 之后）；否则返回 -1。
    /// </summary>
    private static int LongBracketOpen(string s, int start)
    {
        if (start >= s.Length || s[start] != '[') return -1;
        int j = start + 1;
        while (j < s.Length && s[j] == '=') j++;
        if (j < s.Length && s[j] == '[') return j + 1;
        return -1;
    }

    /// <summary>从长括号内容起点找匹配的收尾（<c>]</c> <c>=</c>* <c>]</c>），返回其后一位；找不到返回 -1。</summary>
    private static int LongBracketClose(string s, int bodyStart)
    {
        int level = 0;
        int k = bodyStart - 2;
        while (k >= 0 && s[k] == '=') { level++; k--; }
        for (int i = bodyStart; i < s.Length; i++)
        {
            if (s[i] != ']') continue;
            int j = i + 1, eq = 0;
            while (j < s.Length && s[j] == '=') { eq++; j++; }
            if (eq == level && j < s.Length && s[j] == ']') return j + 1;
        }
        return -1;
    }

    /// <summary>把 <see cref="PackMode"/> 解析成命令行/配置里用的字符串。</summary>
    public static string ModeName(PackMode mode) => mode switch
    {
        PackMode.Inline => "inline",
        PackMode.External => "external",
        _ => "off",
    };

    /// <summary>解析模式名；空值给默认值，非法值抛（调用方转成 --help 提示）。</summary>
    public static PackMode ParseMode(string? raw, PackMode fallback = PackMode.Inline)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return raw.Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "0" or "false" => PackMode.Off,
            "inline" or "1" or "true" => PackMode.Inline,
            "external" or "shared" => PackMode.External,
            _ => throw new ArgumentException($"pack 只接受 off | inline | external，收到: {raw}"),
        };
    }

    /// <summary>
    /// 传统明文紧凑行的字符数（含引号与逗号），用来算压缩比。
    /// 与 <see cref="LuaGenerator"/> 的行格式一致。
    /// </summary>
    public static int LegacyCharCount(IReadOnlyList<Dictionary<string, object?>> entries)
    {
        int n = 0;
        foreach (var e in entries) n += LuaGenerator.EncodeRow(e).Length + 4;  // "…", 
        return n;
    }

    /// <summary>给 README/manifest 用的一句话说明。</summary>
    public static string Describe(PackMode mode, PackStats? stats) => mode switch
    {
        PackMode.Off => "传统明文紧凑行（体积大，但不需要任何解码器）",
        PackMode.Inline => stats is null
            ? "GPSS 紧凑包 + 内联解码器（自包含单文件）"
            : $"{GpssBrand.Badge} 内联解码器 · 自包含单文件（数据 {stats.Chars} 字符，{stats.Ratio:F2}x）",
        _ => stats is null
            ? "GPSS 紧凑包 + 同目录 geimg_pack.lua（需在沙箱里额外映射该文件）"
            : $"{GpssBrand.Badge} 外置解码器 · 需映射 geimg_pack.lua（数据 {stats.Chars} 字符，{stats.Ratio:F2}x）",
    };
}
