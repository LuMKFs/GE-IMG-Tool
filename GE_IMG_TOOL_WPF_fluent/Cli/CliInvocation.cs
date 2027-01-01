namespace GE_IMG_Tool.Cli;

/// <summary>
/// 一次命令调用的解析结果：把 <c>--选项</c> 与位置参数分开，并暴露几个全局开关。
/// 命令路径的匹配（可能是多段，如 <c>session new</c>）由 <see cref="CliRunner"/> 用命令表完成，
/// 本类只负责词法层面的拆分，不依赖命令表。
/// </summary>
internal sealed class CliInvocation
{
    /// <summary>需要跟一个取值的选项名（不含 -- 前缀）。</summary>
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "log", "session", "session-dir", "name", "out", "note", "kind",
        // T0-2 起：
        "until", "timeout", "shapes", "ratio",
        // LPGS 对账：--image 指定源图、--seed 固定随机种子
        "image", "seed",
        // T0-3 起（inspect / region）：
        "region", "regions", "roi", "mode", "zoom", "tiles", "worst",
        "compare", "grid-step",
        // T0-4 起（review）：
        "verdict", "checklist",
        // T0-4b 起（fit-sweep / 参数建议）：
        "corpus", "limit", "max-dim", "candidates", "speed", "input",
        // T0-5 起（AI 评论 / 经验库）：
        "prompt", "steps", "step", "situation", "action", "result", "evidence", "advice", "command", "offset", "version",
        "tags", "outcome",
        // T0-6 起（数据集导出）：
        "prefab-id", "asset-id", "container", "budget", "strategy", "alpha-max",
        // GPSS 数据落地方式：off | inline | external
        "pack", "pack-quality",
        "version-min", "version-max", "caveat", "caveat-source", "fail-step",
        "reason", "category",
    };

    /// <summary>布尔开关（不含 -- 前缀）。</summary>
    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "quiet", "yes", "all", "help",
        // T0-2 起：
        "ack-high-res", "detach", "force",
        // T0-3 起：
        "grid", "sheet", "smooth", "with-roi",
        // T0-5 起（AI 评论 / 经验库）：
        "up", "down", "refresh", "dry-run", "offline",
        // T0-6 起：
        "no-images",
        // 长时间命令自动开界面（见 VisibleWindow）
        "no-gui",
    };

    /// <summary>位置参数，按原顺序。第一段（或多段）用于匹配命令。</summary>
    public List<string> Positional { get; } = new();

    /// <summary>选项名（小写）→ 取值；布尔开关的取值为 null。</summary>
    public Dictionary<string, string?> Options { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Json => Options.ContainsKey("json");
    public bool Quiet => Options.ContainsKey("quiet");
    public bool Yes => Options.ContainsKey("yes");
    public bool All => Options.ContainsKey("all");
    public bool Help => Options.ContainsKey("help");

    /// <summary><c>--no-gui</c>：长时间命令不自动打开界面（批处理/无人值守用）。</summary>
    public bool NoGui => Options.ContainsKey("no-gui");

    public string? Log => Opt("log");
    public string? SessionName => Opt("session");
    public string? SessionDir => Opt("session-dir");

    public string? Opt(string key) => Options.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// 解析参数。失败时返回 false 并给出人类可读的原因（调用方转成退出码 2）。
    /// </summary>
    public static bool TryParse(string[] args, out CliInvocation invocation, out string? error)
    {
        invocation = new CliInvocation();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];

            if (token.Length == 0)
                continue;

            // -h 是 --help 的短写；其余以 - 开头的都必须是已知选项
            if (token == "-h") { invocation.Options["help"] = null; continue; }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var body = token[2..];
                string? inlineValue = null;

                var eq = body.IndexOf('=');
                if (eq >= 0)
                {
                    inlineValue = body[(eq + 1)..];
                    body = body[..eq];
                }

                if (ValueOptions.Contains(body))
                {
                    if (inlineValue != null)
                    {
                        invocation.Options[body] = inlineValue;
                    }
                    else if (i + 1 < args.Length)
                    {
                        invocation.Options[body] = args[++i];
                    }
                    else
                    {
                        error = $"选项 --{body} 缺少取值";
                        return false;
                    }
                }
                else if (FlagOptions.Contains(body) && inlineValue == null)
                {
                    invocation.Options[body] = null;
                }
                else if (FlagOptions.Contains(body))
                {
                    error = $"选项 --{body} 是开关，不接受取值";
                    return false;
                }
                else
                {
                    error = $"未知选项: --{body}";
                    return false;
                }

                continue;
            }

            if (token.StartsWith('-'))
            {
                error = $"未知选项: {token}";
                return false;
            }

            invocation.Positional.Add(token);
        }

        return true;
    }
}
