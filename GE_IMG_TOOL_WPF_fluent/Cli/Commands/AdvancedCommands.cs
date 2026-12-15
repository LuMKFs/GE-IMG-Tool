using System.Globalization;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>advanced list|get|set</c>：读写会话自有的拟合参数（<see cref="FittingSettings"/>）。
/// 键名与界面上「高级参数…」对话框的条目一一对应。
/// </summary>
internal static class AdvancedCommands
{
    private sealed record KeyDef(
        string Key,
        string Type,
        string Desc,
        Func<FittingSettings, string> Get,
        Action<FittingSettings, string> Set);

    private static readonly List<KeyDef> Keys = new()
    {
        new("circle", "on/off", "形状选择：圆形（默认 on）",
            s => OnOff(s.EnableCircle), (s, v) => s.EnableCircle = ParseOnOff(v, "circle")),
        new("ellipse", "on/off", "形状选择：椭圆（默认 on）",
            s => OnOff(s.EnableEllipse), (s, v) => s.EnableEllipse = ParseOnOff(v, "ellipse")),
        new("line", "on/off", "形状选择：直线（默认 on）。描边类图像不要关掉它",
            s => OnOff(s.EnableLine), (s, v) => s.EnableLine = ParseOnOff(v, "line")),

        new("candidates", "int", "每帧尝试的候选形状数，越大精度越高但越慢（默认 64）",
            s => Num(s.Candidates), (s, v) => s.Candidates = ParseInt(v, "candidates", 1, 4096)),
        new("speed", "int", "每帧**做成**多少个图元（每帧另有 25ms 上限兜住 CPU），越大越快但 CPU 占用越高（默认 5）",
            s => Num(s.Speed), (s, v) => s.Speed = ParseInt(v, "speed", 1, 200)),
        new("reserve-ratio", "int", "为高精度拟合预留的形状比例 0-50（默认 20）。"
            + "它决定了初步拟合只跑到目标的百分之多少，见方案 §1.2",
            s => Num(s.ReserveRatio), (s, v) => s.ReserveRatio = ParseInt(v, "reserve-ratio", 0, 50)),

        new("preserve-transparency", "on/off", "透明区域参与拟合时按背景色处理（默认 off）",
            s => OnOff(s.PreserveTransparency), (s, v) => s.PreserveTransparency = ParseOnOff(v, "preserve-transparency")),
        new("alpha-threshold", "int", "小于该透明度的像素视为透明背景 0-255（默认 128）",
            s => Num(s.AlphaThreshold), (s, v) => s.AlphaThreshold = ParseInt(v, "alpha-threshold", 0, 255)),
        new("bg-color", "black|white|transparent", "背景颜色（默认 black）",
            s => BgName(s.BgColorIndex), (s, v) => s.BgColorIndex = ParseBg(v)),

        new("alternate-bg", "on/off", "拟合过程中周期性切换黑底/白底（默认 off）。"
            + "开启会显著变慢：它会让历史图元反复全量重放",
            s => OnOff(s.UseAlternateBg), (s, v) => s.UseAlternateBg = ParseOnOff(v, "alternate-bg")),
        new("alternate-interval", "int", "每添加 N 个形状切换一次底色，建议 20-50（默认 30）",
            s => Num(s.AlternateInterval), (s, v) => s.AlternateInterval = ParseInt(v, "alternate-interval", 1, 10000)),
        new("edge-aware", "on/off", "仅在透明边缘区域内拟合，避免形状跨出边界。"
            + "开了之后候选尺寸受边界限制、只能用更小的图元，覆盖同样面积需要更多图元；"
            + "实测不慢（被否决的候选不花评估成本），但同样图元数下内部会更糊（默认 off）",
            s => OnOff(s.EdgeAwareMode), (s, v) => s.EdgeAwareMode = ParseOnOff(v, "edge-aware")),

        new("max-dim", "int", "默认边长限制；0 表示不缩放（受 4096 硬上限保护）（默认 500）。"
            + "判据是让最细的特征在拟合分辨率下至少 2-3 像素宽",
            s => Num(s.MaxDim), (s, v) => s.MaxDim = ParseInt(v, "max-dim", 0, 4096)),
        new("use-custom-max-dim", "on/off", "改为按原图百分比缩放（默认 off）",
            s => OnOff(s.UseCustomMaxDim), (s, v) => s.UseCustomMaxDim = ParseOnOff(v, "use-custom-max-dim")),
        new("max-dim-percent", "int", "配合上一项的百分比 10-100（默认 100）",
            s => Num(s.MaxDimPercent), (s, v) => s.MaxDimPercent = ParseInt(v, "max-dim-percent", 10, 100)),
        new("scale-factor", "double", "0 = 自动计算；>0 时强制指定 GIA 坐标系缩放比（默认 0）",
            s => s.ScaleFactor.ToString("0.###", CultureInfo.InvariantCulture),
            (s, v) => s.ScaleFactor = ParseDouble(v, "scale-factor", 0, 100)),
    };

    private static readonly Dictionary<string, KeyDef> ByKey =
        Keys.ToDictionary(k => k.Key, StringComparer.OrdinalIgnoreCase);

    public static object? List(CliContext c)
    {
        c.EnsureNoExtraArgs();
        var s = c.Session.FitSettings;

        return new Dictionary<string, object?>
        {
            ["note"] = "这些是会话自有的参数，与界面上的用户偏好（LocalProfile）互不影响",
            ["settings"] = Keys.Select(k => new Dictionary<string, object?>
            {
                ["key"] = k.Key,
                ["value"] = k.Get(s),
                ["type"] = k.Type,
                ["desc"] = k.Desc,
            }).ToList(),
        };
    }

    public static object? Get(CliContext c)
    {
        var key = c.RequireArg(0, "参数名");
        c.EnsureNoExtraArgs(1);

        if (!ByKey.TryGetValue(key, out var def))
            throw CliFailureException.Usage($"未知参数: {key}", "用 advanced list 查看全部参数");

        return new Dictionary<string, object?>
        {
            ["key"] = def.Key,
            ["value"] = def.Get(c.Session.FitSettings),
            ["type"] = def.Type,
        };
    }

    public static object? Set(CliContext c)
    {
        var key = c.RequireArg(0, "参数名");
        var value = c.RequireArg(1, "取值");
        c.EnsureNoExtraArgs(2);

        if (!ByKey.TryGetValue(key, out var def))
            throw CliFailureException.Usage($"未知参数: {key}", "用 advanced list 查看全部参数");

        var s = c.Session.FitSettings;
        def.Set(s, value);   // 取值非法时抛参数错误

        // 分辨率三项会改变引擎的缩放，已有图元不再对应新分辨率，必须清掉
        if (def.Key is "max-dim" or "use-custom-max-dim" or "max-dim-percent")
        {
            if (c.Store.LoadShapes(c.Session.Name).Count > 0)
            {
                c.Store.ClearShapes(c.Session.Name);
                c.Session.Fitting = new FittingState();
                c.Warn("分辨率设置已更改，已清空已有图元（对齐界面上的“图片已重新装载”）");
            }
        }

        return new Dictionary<string, object?>
        {
            ["key"] = def.Key,
            ["value"] = def.Get(s),
        };
    }

    // ── 取值解析 ────────────────────────────────────────────────

    private static string OnOff(bool v) => v ? "on" : "off";

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string BgName(int index) => index switch
    {
        1 => "white",
        2 => "transparent",
        _ => "black",
    };

    private static bool ParseOnOff(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "yes" or "y" => true,
        "off" or "false" or "0" or "no" or "n" => false,
        _ => throw CliFailureException.Usage($"{key} 只接受 on/off，收到: {raw}"),
    };

    private static int ParseInt(string raw, string key, int min, int max)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            throw CliFailureException.Usage($"{key} 需要整数，收到: {raw}");
        if (v < min || v > max)
            throw CliFailureException.Usage($"{key} 取值范围 {min}..{max}，收到: {v}");
        return v;
    }

    private static double ParseDouble(string raw, string key, double min, double max)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            throw CliFailureException.Usage($"{key} 需要数字，收到: {raw}");
        if (v < min || v > max)
            throw CliFailureException.Usage($"{key} 取值范围 {min}..{max}，收到: {v}");
        return v;
    }

    private static int ParseBg(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "black" or "0" => 0,
        "white" or "1" => 1,
        "transparent" or "2" => 2,
        _ => throw CliFailureException.Usage($"bg-color 只接受 black/white/transparent，收到: {raw}"),
    };
}
