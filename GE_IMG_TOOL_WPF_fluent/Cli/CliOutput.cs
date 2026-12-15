using System.Collections;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GE_IMG_Tool.Cli;

/// <summary>失败信封里的 error 段。</summary>
internal sealed class CliError
{
    public int Code { get; init; }
    public string Message { get; init; } = "";
    public string? Hint { get; init; }
}

/// <summary>
/// 命令输出信封。字段名经 snake_case 策略落盘，与
/// docs/GEIMG_CLI后台命令台方案.md §6 的契约一致。
/// </summary>
internal sealed class CliEnvelope
{
    public bool Ok { get; set; }
    public string Command { get; set; } = "";
    public int Step { get; set; }
    public string StepName { get; set; } = "";
    public object? Data { get; set; }
    public object? State { get; set; }
    public List<string> Available { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public CliError? Error { get; set; }
}

/// <summary>
/// 输出层：<c>--json</c> 时给 agent 结构化信封，否则给人读的键值文本。
/// </summary>
internal static class CliOutput
{
    /// <summary>
    /// 序列化选项。<c>UnsafeRelaxedJsonEscaping</c> 是必须的——默认编码器会把中文转成 \uXXXX，
    /// 人不可读（项目内既有范例见 Services/FittingEngine.cs 的 ExportToJson）。
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Write(CliEnvelope env, bool json, bool quiet)
    {
        if (json)
        {
            ConsoleBridge.Out(JsonSerializer.Serialize(env, JsonOptions));
            return;
        }

        if (env.Ok)
        {
            if (!quiet && env.Data != null)
                RenderValue(env.Data, 0);
            if (!quiet)
                foreach (var w in env.Warnings) ConsoleBridge.Out($"! {w}");
            if (!quiet)
                ConsoleBridge.Out($"✓ {env.Command}  [步骤 {env.Step}/4 {env.StepName}]");
        }
        else
        {
            var err = env.Error;
            ConsoleBridge.Error($"✗ {env.Command}: {err?.Message}");
            if (!string.IsNullOrEmpty(err?.Hint)) ConsoleBridge.Error($"  提示: {err.Hint}");
            if (env.Available.Count > 0)
                ConsoleBridge.Error($"  当前可用: {string.Join("、", env.Available)}");
        }
    }

    /// <summary>NDJSON 进度行。逐行 JSON，便于 agent 边跑边解析。</summary>
    public static void Progress(object payload)
        => ConsoleBridge.Out(JsonSerializer.Serialize(payload, JsonOptions).Replace("\r\n", " ").Replace('\n', ' '));

    /// <summary>
    /// 人读渲染：字典按 key: value 展开，列表逐项，标量直接打。
    /// 只做一层缩进嵌套，够用且不会失控。
    /// </summary>
    private static void RenderValue(object? value, int indent)
    {
        var pad = new string(' ', indent * 2);

        switch (value)
        {
            case null:
                return;

            case string s:
                ConsoleBridge.Out(pad + s);
                return;

            case IDictionary dict:
                foreach (DictionaryEntry entry in dict)
                {
                    var key = entry.Key?.ToString() ?? "";
                    if (entry.Value is IDictionary or IEnumerable and not string)
                    {
                        ConsoleBridge.Out($"{pad}{key}:");
                        RenderValue(entry.Value, indent + 1);
                    }
                    else
                    {
                        ConsoleBridge.Out($"{pad}{key}: {Format(entry.Value)}");
                    }
                }
                return;

            case IEnumerable list:
                foreach (var item in list)
                {
                    if (item is IDictionary or IEnumerable and not string)
                    {
                        RenderValue(item, indent);
                        ConsoleBridge.Out("");
                    }
                    else
                    {
                        ConsoleBridge.Out(pad + "- " + Format(item));
                    }
                }
                return;

            default:
                ConsoleBridge.Out(pad + Format(value));
                return;
        }
    }

    private static string Format(object? value) => value switch
    {
        null => "-",
        bool b => b ? "是" : "否",
        double d => d.ToString("0.###"),
        float f => f.ToString("0.###"),
        _ => value.ToString() ?? "-",
    };
}
