namespace GE_IMG_Tool.Services;

/// <summary>
/// GPSS 的品牌定义（单一来源）。界面上任何要显示这个名字的地方都从这里取，
/// 免得一处写「GPSS」、一处写「紧凑包」、一处写「压缩数据」——那样看着就不像个技术产品。
///
/// 命名由来：Geometric Primitive Stream Serialization
///   Geometric    几何形状
///   Primitive    图元（圆 / 椭圆 / 线）
///   Stream       一条只向前走的码流（可逐帧解码）
///   Serialization 序列化
/// 中文名：图元流压缩。
/// </summary>
public static class GpssBrand
{
    /// <summary>缩写。对外一律用这个，不再叫"紧凑包"。</summary>
    public const string Name = "GPSS";

    /// <summary>英文全称。</summary>
    public const string FullName = "Geometric Primitive Stream Serialization";

    /// <summary>中文名。</summary>
    public const string ChineseName = "图元流压缩";

    /// <summary>格式版本徽标（如 GPSS v1）。</summary>
    public const string Badge = "GPSS v1";

    /// <summary>一句话定位：短、能记住。</summary>
    public const string Tagline = "把上万个图元压进一个脚本";

    /// <summary>三个硬指标，用在卡片副标题上。</summary>
    public const string Highlights = "自研算法 · 数据 ~1/4.5 · 纯 Lua 解码 · 零依赖";

    /// <summary>GPSS 文档站（软件里所有"了解 GPSS"的入口都指向这里）。</summary>
    public const string DocsUrl = "https://docs.lumkfs.cn/GEIMG-WIKI/GPSS-WIKI/";   // secret-scan: allow 公开文档站

    /// <summary>界面上"不用 GPSS"的那个选项该叫什么。</summary>
    public const string PlainLabel = "原始明文";

    /// <summary>带品牌的完整称呼，例如写进脚本头注释。</summary>
    public static string Title => $"{Name} {ChineseName}";
}