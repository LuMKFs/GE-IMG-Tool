using System.Globalization;
using System.IO;
using System.Text;

namespace GE_IMG_Tool.Services;

/// <summary>
/// 由图元生成千星沙箱可用的 Lua 脚本（自包含单文件）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要内联数据：沙箱**没有 `io.*`**，脚本没法读外部文件，所以图元必须写进脚本里。
/// 数据用紧凑字符串数组（<c>"t|x|y|w|h|rot|rrggbbaa"</c>）而不是 table 字面量——
/// 体积与编译时间都更小，且运行时解码的开销可以忽略。
/// </para>
/// <para>
/// 与方案 §4.1 的一处实现取舍：**数据保持源图像素**，画布映射放在 <c>CFG</c> 里由脚本运行时换算。
/// 这样同一份数据换画布映射不用重新导出，映射常量也集中在一处便于实测后修改
/// （那套映射沿用 GIA 画布，尚未在沙箱里验证过，见 manifest.canvas.verified）。
/// </para>
/// </remarks>
internal static class LuaGenerator
{
    /// <summary>把一行图元编码成紧凑字符串。尺寸用外接尺寸（宽×高），旋转用度。</summary>
    /// <remarks>internal 供 <see cref="LuaPackWriter.LegacyCharCount"/> 统计明文体积（算压缩比）。</remarks>
    internal static string EncodeRow(Dictionary<string, object?> entry)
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
        string hex = $"{rgba[0]:X2}{rgba[1]:X2}{rgba[2]:X2}{rgba[3]:X2}";

        char t = type switch { "circle" => 'c', "ellipse" => 'e', _ => 'l' };
        return string.Create(CultureInfo.InvariantCulture,
            $"{t}|{x:F2}|{y:F2}|{w:F2}|{h:F2}|{rotDeg:F2}|{hex}");
    }

    /// <summary>
    /// 读嵌入的 Lua 模板。
    /// </summary>
    /// <remarks>
    /// 模板放在 <c>res/lua_template.lua</c>（嵌入资源）而不是写成 C# 字符串字面量：
    /// 它本来就是 Lua，放在文件里可读、可改、可单独校验；写在 C# 里还要跟原始字符串
    /// 的引号与大括号规则较劲（这一版就为此卡了两轮）。
    /// </remarks>
    private static string LoadTemplate()
    {
        var asm = typeof(LuaGenerator).Assembly;
        using var stream = asm.GetManifestResourceStream("lua_template.lua")
            ?? throw new InvalidOperationException(
                "找不到嵌入的 Lua 模板 lua_template.lua：构建配置里漏了 EmbeddedResource？");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static int CountOccurrences(string text, string token)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }

    private static string BuildRawTable(IReadOnlyList<Dictionary<string, object?>> entries)
    {
        var sb = new StringBuilder();
        const int perLine = 4;
        for (int i = 0; i < entries.Count; i++)
        {
            if (i % perLine == 0) sb.Append("  ");
            sb.Append('"').Append(EncodeRow(entries[i])).Append('"');
            if (i < entries.Count - 1) sb.Append(',');
            sb.Append(i % perLine == perLine - 1 ? "\n" : " ");
        }
        if (entries.Count % perLine != 0) sb.Append('\n');
        return sb.ToString();
    }

    private static string BuildCfg(DatasetExportOptions opt, FittingEngine engine)
    {
        // 数据是源图像素，所以映射也必须以源图为基准（见 DatasetExporter.CanvasMappingFor）
        int srcW = engine.SourceOriginalWidth > 0 ? engine.SourceOriginalWidth : opt.SourceWidth;
        int srcH = engine.SourceOriginalHeight > 0 ? engine.SourceOriginalHeight : opt.SourceHeight;
        var (scale, offX, offY) = DatasetExporter.CanvasMappingFor(srcW, srcH, engine.Settings.ScaleFactor);
        var sb = new StringBuilder();
        sb.AppendLine("local CFG = {");
        sb.AppendLine($"  containerName = \"{opt.Lua.ContainerName}\",   -- 客户端控件容器的名称；脚本挂在别的层时会向上找同名祖先");
        sb.AppendLine($"  imagePrefabId = {opt.Lua.ImagePrefabId},   -- 图片控件模板索引ID（这个值会作为官方参数 controlPrefabIndex 传给 InstantiateClientUIControl）  ← 待填，见 README");
        sb.AppendLine($"  circleAssetId = {opt.Lua.CircleAssetId},   -- 图元用的圆形贴图资源ID           ← 待填，见 README");
        sb.AppendLine($"  strategy = \"{opt.Lua.Strategy}\",   -- instantiate = 运行时创建；pool = 用容器里预摆的控件");
        sb.AppendLine($"  budgetPerFrame = {opt.Lua.BudgetPerFrame},   -- 每帧实例化多少个，防进关卡顿");
        sb.AppendLine($"  zoneSize = {opt.Lua.ZoneSize},   -- 分区加载：每这么多图元算一块（0 = 不分块，一路铺到底）");
        sb.AppendLine($"  zoneDelayFrames = {opt.Lua.ZoneDelayFrames},   -- 块与块之间空出的帧数，给引擎留回收/渲染时间");
        sb.AppendLine($"  alphaMax = {opt.Lua.AlphaMax},   -- 图元不透明度的上限（0-255），调小整体更淡");
        sb.AppendLine();
        sb.AppendLine("  -- 画布映射：源图像素 → Lua UI 画布（1600x900、中心 800,450）。");
        sb.AppendLine("  -- 这套换算沿用 GIA 画布；「编辑器里容器默认变换是否正好等于它」还没实测过，");
        sb.AppendLine("  -- 实测后只改这几个数即可（不用重新导出数据）。");
        sb.AppendLine($"  scale = {scale.ToString("F6", CultureInfo.InvariantCulture)},");
        sb.AppendLine($"  offsetX = {offX.ToString("F3", CultureInfo.InvariantCulture)},");
        sb.AppendLine($"  offsetY = {offY.ToString("F3", CultureInfo.InvariantCulture)},");
        sb.AppendLine($"  sourceHeight = {srcH},");
        sb.AppendLine("  flipY = true,   -- 源图 Y 向下、UI 画布 Y 向上");
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>生成可直接挂到沙箱的自包含脚本。</summary>
    /// <remarks>
    /// <para>
    /// <c>opt.Lua.Pack</c> 决定数据落地方式（见 <see cref="PackMode"/>）：
    /// <list type="bullet">
    /// <item><c>Off</c>：传统明文紧凑行（<c>__RAW__</c>）；</item>
    /// <item><c>Inline</c>（默认）：GPSS 紧凑包 + 解码器内联进本脚本，仍是自包含单文件；</item>
    /// <item><c>External</c>：GPSS 紧凑包 + 解码器放同目录 <c>geimg_pack.lua</c>（体积最优，但沙箱里要多映射一个文件）。</item>
    /// </list>
    /// 两种模式共用同一份模板：空的那个数据块只是没有内容，不是语法错误。
    /// </para>
    /// </remarks>
    public static string BuildSelfContained(FittingEngine engine, DatasetExportOptions opt,
        IReadOnlyList<Dictionary<string, object?>> entries, out PackStats? packStats,
        out PackMode effectivePack, GpssOptions geometry)
    {
        var s = engine.Settings;
        var mode = opt.Lua.Pack;
        effectivePack = mode;
        bool downgraded = false;
        string packBlock = "", rawBlock = "";
        packStats = null;

        if (mode == PackMode.Off)
        {
            rawBlock = BuildRawTable(entries);
        }
        else
        {
            var packed = LuaPackWriter.BuildPackBlock(entries, out var stats,
                geometry, LuaPackWriter.LegacyCharCount(entries));
            packStats = stats;

            // 内联解码器固定占约 8.6 KB。图元太少时"压缩"反而更大
            // （实测 80 图元：明文 4.3 KB → 内联 20.9 KB），所以内联必须先过门槛。
            if (mode == PackMode.Inline && !LuaPackWriter.ShouldUseInline(stats))
            {
                effectivePack = PackMode.Off;
                downgraded = true;
                rawBlock = BuildRawTable(entries);
            }
            else
            {
                packBlock = packed;
                if (mode == PackMode.Inline)
                {
                    var decoder = LuaPackWriter.LoadDecoder();
                    if (opt.Lua.PackStripComments) decoder = LuaPackWriter.StripComments(decoder);
                    packBlock = LuaPackWriter.WrapInlineDecoder(decoder) + "\n" + packBlock;
                }
            }
        }

        var packNote = LuaPackWriter.Describe(effectivePack, packStats)
            + (downgraded ? "　⚠ 图元太少，内联压缩不划算，已自动退回明文" : "");

        var header = $"""
--[[ GE-IMG Tool 自动生成 —— 请勿手工编辑
     项目: {opt.ProjectName ?? "未命名"}    图元数: {entries.Count}    生成: {DateTime.Now:yyyy-MM-dd HH:mm}
     拟合: {(s.PreserveTransparency ? "透明底" : "标准")} / {engine.ShapeCount} 图元 / 边缘感知 {(s.EdgeAwareMode ? "开" : "关")}
           拟合分辨率 {engine.ImageWidth}x{engine.ImageHeight}（含边缘补齐 {engine.EdgePadding}px）
           原图 {(engine.SourceOriginalWidth > 0 ? engine.SourceOriginalWidth : opt.SourceWidth)}x{(engine.SourceOriginalHeight > 0 ? engine.SourceOriginalHeight : opt.SourceHeight)}，以下坐标即原图像素
     数据: {packNote}
     绑定参数（imagePrefabId / circleAssetId）是编辑器侧的东西，必须填了脚本才能跑，见同目录 README.md
]]
""";

        var body = LoadTemplate();

        // 注意 header 末尾没有换行（原始字符串不含收尾换行），拼接时要自己补，
        // 否则会生成 "]]-- ====" 这种把注释和正文黏在一起的东西
        // 占位标记必须**各出现一次**：模板的说明注释里若写到了这些字面量，
        // 替换会把整块配置/数据注进注释，生成一份"数据在注释里、正文跑不起来"的脚本
        // ——真发生过，靠 scripts/check-lua.py 才发现。宁可直接报错。
        const string cfgToken = "__CFG__", rawToken = "__RAW__", packToken = "__PACK__";
        int cfgCount = CountOccurrences(body, cfgToken);
        int rawCount = CountOccurrences(body, rawToken);
        int packCount = CountOccurrences(body, packToken);
        if (cfgCount != 1 || rawCount != 1 || packCount != 1)
            throw new InvalidOperationException(
                $"Lua 模板里的占位标记个数不对（配置 {cfgCount} 个、明文数据 {rawCount} 个、"
                + $"紧凑包 {packCount} 个，都应恰好 1 个）："
                + "检查 res/lua_template.lua 里是不是在别处也写出了这些标记");

        return header + "\n"
            + body.Replace(cfgToken, BuildCfg(opt, engine))
                  .Replace(packToken, packBlock)
                  .Replace(rawToken, rawBlock);
    }

    /// <summary>只含配置与数据的版本（便于人工/agent 查看，或自己写渲染逻辑）。</summary>
    public static string BuildDataOnly(DatasetExportOptions opt,
        IReadOnlyList<Dictionary<string, object?>> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("--[[ GE-IMG Tool 数据集：配置 + 图元数据（不含渲染逻辑）");
        sb.AppendLine("     图元 " + entries.Count + " 个，坐标是源图像素，顺序即绘制顺序。");
        sb.AppendLine("     画布换算见 CFG 里的 scale/offsetX/offsetY/sourceHeight/flipY。 ]]");
        sb.AppendLine();
        // 这里引擎只用来取映射；调用方传进来的就是同一次拟合的引擎
        sb.AppendLine("__CFG__");
        sb.AppendLine();
        sb.AppendLine("local RAW = {");
        sb.AppendLine("__RAW__");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("return { cfg = CFG, raw = RAW }");
        return sb.ToString()
            .Replace("__CFG__", BuildCfgSimple(opt))
            .Replace("__RAW__", BuildRawTable(entries));
    }

    private static string BuildCfgSimple(DatasetExportOptions opt)
    {
        var lua = opt.Lua;
        return $$"""
local CFG = {
  containerName = "{{lua.ContainerName}}",
  imagePrefabId = {{lua.ImagePrefabId}},
  circleAssetId = {{lua.CircleAssetId}},
  strategy = "{{lua.Strategy}}",
  budgetPerFrame = {{lua.BudgetPerFrame}},
  zoneSize = {{lua.ZoneSize}},
  zoneDelayFrames = {{lua.ZoneDelayFrames}},
  alphaMax = {{lua.AlphaMax}},
}
""";
    }

    /// <summary>编辑器侧的配置步骤与待填清单——这些是文档里明确的硬约束，不能省。</summary>
    /// <summary>
    /// 输出根目录的 README.txt：用大白话讲每个文件是干什么的、lua 怎么进沙箱。
    /// 和 lua/README.md（详细步骤）分工不同——这份是给"打开文件夹的人"看的。
    /// </summary>
    public static string BuildRootReadme(FittingEngine engine, DatasetExportOptions opt,
        int shapeCount, PackMode effectivePack, PackStats? stats)
    {
        var s = engine.Settings;
        var sb = new StringBuilder();
        sb.AppendLine("GE-IMG Tool 导出说明");
        sb.AppendLine("====================");
        sb.AppendLine();
        sb.AppendLine($"项目      : {opt.ProjectName ?? "未命名"}");
        sb.AppendLine($"图元数    : {shapeCount}");
        sb.AppendLine($"拟合方式  : {(s.PreserveTransparency ? "透明底" : "标准")}"
                    + $" / 边缘感知 {(s.EdgeAwareMode ? "开" : "关")}");
        sb.AppendLine($"拟合分辨率: {engine.ImageWidth}x{engine.ImageHeight}");
        sb.AppendLine($"导出时间  : {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"数据落地  : {LuaPackWriter.Describe(effectivePack, stats)}");
        if (effectivePack != PackMode.Off)
            sb.AppendLine($"压缩算法  : {GpssBrand.Badge} {GpssBrand.ChineseName}"
                        + $"（{GpssBrand.FullName}）—— {GpssBrand.Tagline}");
        sb.AppendLine();
        sb.AppendLine("文件清单");
        sb.AppendLine("--------");
        sb.AppendLine($"shapes.json          图元原始数据（源图像素），二次开发/写自己的渲染器用");
        sb.AppendLine($"shapes.csv           同上，CSV 版，方便用表格软件看");
        sb.AppendLine($"metrics.json         分块误差、图元感知分和 Lua 量化后感知分");
        sb.AppendLine($"manifest.json        拟合参数、画布映射、体积统计（含压缩是否启用/是否被自动退回）");
        sb.AppendLine("preview.png          仅按实心椭圆图元重绘的结果");
        sb.AppendLine("lua_preview.png      将 Lua 的量化坐标和透明度映回拟合分辨率，预估打包损失");
        sb.AppendLine("perceptual_diff.png  原图与 preview.png 的感知误差热图");
        sb.AppendLine($"preview_overlay.png  原图 + 图元半透明叠加——**看还原偏差就看这张**");
        sb.AppendLine($"diff.png             误差热力图，越红越差");
        sb.AppendLine($"lua\\{opt.Lua.LuaFileName}.lua       可以直接挂进千星沙箱的脚本  ← 真正要用的东西");
        sb.AppendLine($"lua\\README.md        这份脚本怎么接进沙箱的详细步骤");
        sb.AppendLine();
        sb.AppendLine("lua 怎么用（简版，详细见 lua\\README.md）");
        sb.AppendLine("----------------------------------------");
        sb.AppendLine("1. 在「界面控件组管理 → 界面布局」加一个「客户端控件容器」；");
        sb.AppendLine("2. 容器「画布设置 → 前往编辑」，把画布根节点命名为 GEIMG_Canvas；");
        sb.AppendLine("3. 在「界面控件组库 → 客户端控件模板」加一个「图片」控件并存为模板，记下它的");
        sb.AppendLine("   「控件模板索引 ID」，填进脚本顶部 CFG.imagePrefabId；");
        sb.AppendLine("4. 脚本映射进沙箱，挂到 GEIMG_Canvas 的「脚本」页签上，保存后单人试玩；");
        sb.AppendLine("5. 卡住了看千星「日志」窗口（要勾上「客户端脚本」）。");
        return sb.ToString();
    }

    public static string BuildReadme(FittingEngine engine, DatasetExportOptions opt, int count,
        PackMode? effectivePack = null)
    {
        // 导出链可能因为"内联不划算"把模式降级，README 要与实际落地方式一致
        var pack = effectivePack ?? opt.Lua.Pack;
        var s = engine.Settings;
        int srcW = engine.SourceOriginalWidth > 0 ? engine.SourceOriginalWidth : opt.SourceWidth;
        int srcH = engine.SourceOriginalHeight > 0 ? engine.SourceOriginalHeight : opt.SourceHeight;
        var (scale, offX, offY) = DatasetExporter.CanvasMappingFor(srcW, srcH, s.ScaleFactor);
        var sb = new StringBuilder();

        sb.AppendLine("# 这套 Lua 怎么用进千星沙箱");
        sb.AppendLine();
        sb.AppendLine($"图元 **{count}** 个 · 拟合方式 {(s.PreserveTransparency ? "透明底" : "标准")} · "
                      + $"边缘感知 {(s.EdgeAwareMode ? "开" : "关")} · "
                      + $"拟合分辨率 {engine.ImageWidth}×{engine.ImageHeight}"
                      + $"（原图 {engine.OriginalWidth}×{engine.OriginalHeight}）");
        sb.AppendLine();
        sb.AppendLine("## 先填两个参数（不填跑不起来）");
        sb.AppendLine();
        sb.AppendLine("| 参数 | 在哪 | 填什么 |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| `imagePrefabId` | 容器「画布设置 → 前往编辑」里那个图片控件的**索引** | 整数，编辑器里能看到 |");
        sb.AppendLine("| `circleAssetId` | 你要用的**圆形贴图资源 ID** | 整数 |");
        sb.AppendLine();
        sb.AppendLine("两个都填在 `geimg_render.lua` 顶部的 `CFG` 里。");
        sb.AppendLine();

        // 数据落地方式：内联 / 外置 —— 外置要多映射一个文件，这一步漏了脚本会直接报错
        sb.AppendLine("## 数据格式");
        sb.AppendLine();
        if (pack == PackMode.Off)
        {
            sb.AppendLine("图元数据是**明文紧凑行**（`\"c|x|y|w|h|rot|rrggbbaa\"`），脚本自己解析，不需要额外文件。");
        }
        else
        {
            sb.AppendLine("图元数据是 **GPSS 紧凑包**（base85 + 自适应区间编码），"
                          + "实测体积约为明文紧凑行的 **1/4.5**（179 个真实导出 / 56731 图元实测）。");
            sb.AppendLine();
            if (pack == PackMode.Inline)
            {
                sb.AppendLine("- 解码器**已内联在本脚本里**，不需要额外文件；");
                sb.AppendLine("- 代价：脚本固定多约 9 KB（解码器源码）。图元少时这部分会占大头，"
                              + "图元多时可忽略。");
            }
            else
            {
                sb.AppendLine("- ⚠️ 解码器在**同目录的 `geimg_pack.lua`**："
                              + "**必须把它也映射到沙箱并挂到同一个容器上**，否则脚本会打印"
                              + "「找不到解码器 Gpss」并且一个图元都铺不出来；");
                sb.AppendLine("- ⚠️ 该模式**尚未在沙箱里实测**（两个脚本是否共享全局环境未知）；"
                              + "求稳请改用内联模式；");
                sb.AppendLine("- 好处：多个零件共用一份解码器，零件越多越省。");
            }
            sb.AppendLine("- 量化口径：位置 0.5 源图像素、尺寸 0.25 像素、角度按尺寸自适应；"
                          + "**颜色与 alpha 无损**。角点误差实测平均 0.04px、最大 0.75px。");
        }
        sb.AppendLine();
        sb.AppendLine("## 编辑器侧步骤");
        sb.AppendLine();
        sb.AppendLine("1. 在「界面控件组管理 → 界面布局」中确认存在**客户端控件容器**，且处于开启（可见/激活）状态。");
        sb.AppendLine("   容器被隐藏或销毁，里面的客户端控件与脚本都会失效。");
        sb.AppendLine("2. 在容器的「画布设置 → 前往编辑」里新增一个**图片控件**，配好静态属性，然后**另存为模板**——");
        sb.AppendLine("   只有模板的父节点才能被脚本实例化。");
        sb.AppendLine("3. 记下该图片控件的**索引**（填 `imagePrefabId`），以及圆形贴图的**资源 ID**（填 `circleAssetId`）。");
        sb.AppendLine("4. 把 `geimg_render.lua` 映射到本地文件，挂到**客户端控件容器 → 画布设置 → 脚本 → 添加脚本**。"
                      + (opt.Lua.Pack == PackMode.External
                         ? "**再把 `geimg_pack.lua` 也映射并挂上**（外置解码器，漏了会报错）。"
                         : ""));
        sb.AppendLine("5. 只有在沙箱里建立了映射的 lua 文件才会被打包上传：**先保存脚本文件，再在沙箱侧保存并试玩**。");
        sb.AppendLine("6. 调试：日志窗口选「客户端脚本」；若正常日志报不出来，看脚本同目录的 `ErrorLog.txt`。");
        sb.AppendLine();
        sb.AppendLine("## 两种实例化策略");
        sb.AppendLine();
        sb.AppendLine("| `CFG.strategy` | 做法 | 什么时候用 |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| `instantiate`（默认） | 脚本用 `InstantiateClientUIControl` 逐个创建 | 图元多、编辑器里没预摆控件 |");
        sb.AppendLine("| `pool` | 用容器里**预先摆好**的图片控件，脚本只改变换与颜色 | 想避免实例化开销、进关更稳 |");
        sb.AppendLine();
        sb.AppendLine("`pool` 需要容器里的子控件数量 ≥ 图元数，脚本会检查并在不足时打印提示。");
        sb.AppendLine("两种策略都按 `CFG.budgetPerFrame` 分帧铺开（默认每帧 40 个）：");
        sb.AppendLine("`OnStart` 里先 `EnableUpdate(true)` 打开逐帧回调（**默认是关的，不打开 OnUpdate 一帧都不跑**），");
        sb.AppendLine("铺完自动 `EnableUpdate(false)` 关掉，避免常驻开销。");
        sb.AppendLine();
        sb.AppendLine("## 分区加载（图元多时**必须**用）");
        sb.AppendLine();
        sb.AppendLine("每个图元在沙箱里都是一个真实客户端控件。数量上去以后，一次性铺满会长时间占住主线程，"
                    + "轻则编辑器卡死，重则沙箱崩溃。分区加载把图元切成若干块，逐块铺、块间空几帧：");
        sb.AppendLine();
        sb.AppendLine("```lua");
        sb.AppendLine($"zoneSize = {opt.Lua.ZoneSize}          -- 每这么多图元算一块；0 = 不分块");
        sb.AppendLine($"zoneDelayFrames = {opt.Lua.ZoneDelayFrames}     -- 块与块之间空出的帧数");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("| 图元数 | 建议 zoneSize | 建议 budgetPerFrame |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| ≤ 2000 | 0（不分块） | 40 |");
        sb.AppendLine("| 2000 – 5000 | 1000 | 20 |");
        sb.AppendLine("| > 5000 | 500 | 10 |");
        sb.AppendLine();
        if (count > FittingEngine.ShapeCountCaution)
        {
            sb.AppendLine($"> ⚠ **这套数据有 {count} 个图元，已经超过 {FittingEngine.ShapeCountCaution} 的稳妥量级。**");
            sb.AppendLine("> 进沙箱前请先在低配机器上验证；如果出现卡顿/崩溃，优先：降低图元数 → 调小 `budgetPerFrame` → 调小 `zoneSize`。");
            sb.AppendLine();
        }
        sb.AppendLine("## 画布映射（**这一段还没在沙箱里实测过**）");
        sb.AppendLine();
        sb.AppendLine("数据里的坐标是**源图像素**，脚本运行时按下面这套换到 UI 画布：");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine($"luaX = {offX.ToString("F3", CultureInfo.InvariantCulture)} + srcX * {scale.ToString("F6", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"luaY = {offY.ToString("F3", CultureInfo.InvariantCulture)} + (原图高 {srcH} - srcY) * {scale.ToString("F6", CultureInfo.InvariantCulture)}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("它沿用 GIA 画布（1600×900、中心 800,450），位置与大小都按中心锚点/轴心设。");
        sb.AppendLine("**假设**是「编辑器里客户端控件容器的默认变换正好等价于这个画布」——这一点还没验证；");
        sb.AppendLine("如果进游戏后发现整体偏移或缩放不对，**只改 `CFG` 里那四个数**即可，不用重新导出数据。");
        sb.AppendLine();
        sb.AppendLine("## 其他文件");
        sb.AppendLine();
        sb.AppendLine("| 文件 | 看什么 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine("| `../preview.png` | 未量化的图元重绘 |");
        sb.AppendLine("| `../lua_preview.png` | Lua 参数按拟合分辨率重绘，实机效果还取决于控件与贴图 |");
        sb.AppendLine("| `../perceptual_diff.png` | 未量化预览的感知误差热图 |");
        sb.AppendLine("| `../preview_overlay.png` | 源图 + 图元叠加，**看偏差就看这张** |");
        sb.AppendLine("| `../diff.png` | 误差热力图（越红越差） |");
        sb.AppendLine("| `../shapes.json` / `../shapes.csv` | 图元原始数据（源图像素） |");
        sb.AppendLine("| `../manifest.json` | 拟合参数、坐标映射、质量指标 |");
        sb.AppendLine("| `../metrics.json` | 分块误差与最差块——要补精度就补那里 |");
        sb.AppendLine();
        sb.AppendLine("`data.lua` 与 `geimg_render.lua` 的数据部分同源，方便查看或自己写渲染逻辑，**不用**导入。");
        return sb.ToString();
    }
}
