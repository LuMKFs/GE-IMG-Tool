using System.Text.Json;
using System.Text.RegularExpressions;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 上传前的本地校验。
/// </summary>
/// <remarks>
/// <para>
/// 存在的理由很直接：服务端有质量闸门（必须有数字）、标签校验、字段长度、入站清洗（打码路径/凭据）、
/// 内容边界检查。每一条都在**上传之后**才告诉你，而上传有限流（每小时 2 次、每天 5 条）——
/// 本地先判一遍，能省掉一整轮往返。判断依据是服务端的规则，这里是它的**镜像**，不是替代。
/// </para>
/// <para>
/// 分两档：
/// <list type="bullet">
/// <item><b>errors</b>——确定性的规则（缺字段、超长、没数字、标签不合规、含路径/凭据/代码块）。
/// 这些本地就能判死，不必浪费一次上传。</item>
/// <item><b>warnings</b>——服务端用**关键词启发式**判的"是不是内部信息"。
/// 启发式会误报，所以这里只提醒、不拦；但提前知道"这条会被转人工"比传完再发现好。</item>
/// </list>
/// </para>
/// </remarks>
internal static class CommentGuard
{
    /// <summary>单字段字节上限（与服务端 FIELD_LIMITS 一致）。</summary>
    private static readonly Dictionary<string, int> FieldLimits = new()
    {
        ["situation"] = 512,
        ["action"] = 512,
        ["result"] = 512,
        ["evidence"] = 1024,
        ["advice"] = 512,
    };

    /// <summary>正文字段合计上限。</summary>
    private const int MaxBodyBytes = 4096;

    /// <summary>每个标签分类的数量上限（step/outcome/risk 各 1）。</summary>
    /// <remarks>
    /// 与契约的 <c>tags.categories</c> 对齐。**漏一个分类就会把合法标签判成「未知分类」而拦下**
    /// —— <c>material</c>（素材类型，v2.4.0 新增，单选**可空**）就是这么漏掉的：带它的经验在本地就被挡了。
    /// </remarks>
    private static readonly Dictionary<string, int> TagCategoryMax = new()
    {
        ["step"] = 1,
        ["material"] = 1,
        ["outcome"] = 1,
        ["risk"] = 1,
        ["issue"] = 3,
        ["feature"] = 3,
        ["env"] = 2,
    };

    private const int MaxTags = 8;

    // 确定性问题：这些内容在评论里必然不该出现（服务端会打码并拦下种子的这类条目）
    private static readonly (string Name, Regex Pattern)[] PiiRules =
    {
        ("Windows 路径", new Regex(@"[A-Za-z]:\\[^\s""'，。；）)]+")),
        ("Unix 路径", new Regex(@"/(?:home|Users|root|opt|var|tmp|mnt)/[^\s""'，。；）)]+")),
        ("链接", new Regex(@"https?://\S+")),
        ("JWT 形态的凭据", new Regex(@"\beyJ[A-Za-z0-9_\-]{8,}(?:\.[A-Za-z0-9_\-]{8,}){1,2}\b")),
        ("API 密钥形态的字符串", new Regex(@"\b(?:sk|ghp|gho|glpat|xox[baprs])[-_][A-Za-z0-9_\-]{12,}\b")),
        ("9 位数字（与账号标识同形）", new Regex(@"(?<!\d)\d{9}(?!\d)")),
        ("超长编码数据块", new Regex(@"[A-Za-z0-9+/]{120,}={0,2}")),
        ("代码块", new Regex(@"```[\s\S]*?```")),
        ("行内代码", new Regex(@"`[^`\n]{1,120}`")),
    };

    /// <summary>
    /// 服务端"内部信息"启发式的关键词——只用于**提醒**。
    /// </summary>
    /// <remarks>
    /// 这几个词是踩过的：把内部报告改写成"经验"时，最容易带出服务端架构、运维数据、
    /// 管理侧术语与文件格式细节。命中不会让上传失败（运行时会转人工），但改成用户视角更好。
    /// </remarks>
    private static readonly string[] InternalKeywords =
    {
        "WAF", "反向代理", "nginx", "负载均衡", "CDN", "边缘节点", "防火墙", "人机验证",
        "数据库", "数据表", "表结构", "存储池", "水位", "软删", "硬删",
        "环境变量", "容器", "镜像", "Docker", "部署脚本",
        "接口路径", "接口文档", "端点", "路由",
        "管理员", "管理端", "后台", "审核队列", "待审队列", "审核员",
        "用户数", "设备数", "注册用户", "活跃用户", "共享账号",
        "压测", "限流阈值", "并发数", "请求总量",
        "服务器节点", "节点列表",
        "protobuf", "varint", "字段编码", "基础索引",
        "密钥", "token",
    };

    internal sealed record Verdict(List<string> Errors, List<string> Warnings, int BodyBytes);

    /// <summary>
    /// 校验一条待上传的经验。
    /// </summary>
    /// <param name="fields">正文字段（situation/action/result/evidence/advice）。</param>
    /// <param name="tags">标签。</param>
    /// <param name="contractJson">本地缓存的契约；给了就能校验标签是否在固定集里。</param>
    /// <param name="step">v2.4.0 起是**独立字段**，且要与 <c>step:*</c> 标签指同一步（服务端会 400 STEP_MISMATCH）。</param>
    /// <param name="command">v2.4.0 起的受限命令字段（窄通道，见 §3.3.2）。</param>
    public static Verdict Validate(IReadOnlyDictionary<string, string?> fields,
        IReadOnlyList<string> tags, string? contractJson,
        string? step = null, string? command = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        // ① 必填
        foreach (var required in new[] { "situation", "action", "advice" })
        {
            if (string.IsNullOrWhiteSpace(fields.GetValueOrDefault(required)))
                errors.Add($"缺少必填字段：{required}（服务端要求 situation / action / advice 非空）");
        }

        // ② 长度
        int total = 0;
        foreach (var (name, limit) in FieldLimits)
        {
            int bytes = ByteLen(fields.GetValueOrDefault(name));
            total += bytes;
            if (bytes > limit)
                errors.Add($"{name} 超长：{bytes} 字节（上限 {limit}）");
        }
        if (total > MaxBodyBytes)
            errors.Add($"正文合计 {total} 字节，超过上限 {MaxBodyBytes}");

        // ③ 必须有数字（服务端的质量闸门）
        var combined = string.Join(" ", fields.Values.Where(v => !string.IsNullOrWhiteSpace(v)));
        if (!Regex.IsMatch(combined, @"\d"))
            errors.Add("正文里没有任何数字：服务端的质量闸门会直接打回。写具体些——"
                       + "版本号、参数值、分辨率、耗时、错误码都算");

        // ④ 标签
        ValidateTags(tags, contractJson, errors, warnings);

        // ④b step 字段与 step:* 标签要指同一步（v2.4.0 起服务端会 400 STEP_MISMATCH）
        ValidateStepField(step, tags, contractJson, errors);

        // ④c 受限命令字段（v2.4.0 起；写进正文会被清洗掉，所以只能走这个字段）
        ValidateCommand(command, contractJson, errors, warnings);

        // ⑤ 确定性问题（路径/凭据/代码块/超长编码）
        foreach (var (name, pattern) in PiiRules)
        {
            var m = pattern.Match(combined);
            if (m.Success)
                errors.Add($"正文含{name}：{Excerpt(m.Value)}　（服务端会打码；评论会下发给所有客户端 AI，这类内容不该出现）");
        }

        // ⑥ 服务端内部信息（启发式，只提醒）
        var hits = InternalKeywords.Where(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (hits.Count > 0)
            warnings.Add("正文命中这些词，服务端的关键词检查可能把它判为内部信息、转人工："
                         + string.Join("、", hits)
                         + "。判断标准是「用户和别的 AI 读到这条，会不会学到本该属于内部的信息」——"
                         + "把内部视角换成用户视角（什么现象、怎么做、结果如何）就不会命中");

        return new Verdict(errors, warnings, total);
    }

    private static void ValidateTags(IReadOnlyList<string> tags, string? contractJson,
        List<string> errors, List<string> warnings)
    {
        if (tags.Count == 0)
        {
            errors.Add("没有给标签：step 与 outcome 各必须选 1 个");
            return;
        }
        if (tags.Count > MaxTags)
            errors.Add($"标签 {tags.Count} 个，超过上限 {MaxTags} 个");

        var byCategory = new Dictionary<string, List<string>>();
        foreach (var tag in tags)
        {
            var idx = tag.IndexOf(':');
            if (idx <= 0)
            {
                errors.Add($"标签格式不对：{tag}（应为 分类:取值，如 step:fit）");
                continue;
            }
            var cat = tag[..idx];
            if (!byCategory.TryGetValue(cat, out var list)) byCategory[cat] = list = new List<string>();
            list.Add(tag[(idx + 1)..]);
        }

        foreach (var (cat, max) in TagCategoryMax)
        {
            if (byCategory.TryGetValue(cat, out var list) && list.Count > max)
                errors.Add($"标签分类 {cat} 有 {list.Count} 个，上限 {max} 个：{string.Join("、", list)}");
        }
        foreach (var cat in new[] { "step", "outcome" })
        {
            if (!byCategory.ContainsKey(cat))
                errors.Add($"缺 {cat} 标签：这一类是必选的");
        }
        foreach (var cat in byCategory.Keys.Where(c => !TagCategoryMax.ContainsKey(c)))
            errors.Add($"未知的标签分类：{cat}");

        // 在固定集里核对：契约是标签的唯一来源，不能自造
        var allowed = ExtractTagSlugs(contractJson);
        if (allowed.Count > 0)
        {
            var unknown = tags.Where(t => !allowed.Contains(t)).ToList();
            if (unknown.Count > 0)
                errors.Add("这些标签不在契约的固定集里（不能自造）：" + string.Join("、", unknown)
                           + "；用 comment contract 看完整可选值");
        }
        else if (contractJson == null)
        {
            warnings.Add("本地还没有契约缓存，只校验了标签的分类与数量，没核对取值是否合法；"
                         + "先跑一次 comment contract 就能本地核对");
        }
    }

    /// <summary>
    /// 从契约里把标签全集抠出来。
    /// </summary>
    /// <remarks>
    /// 契约的具体形状由服务端决定（文档只说到"标签全集"这一层），所以这里**容错解析**：
    /// 递归找所有 <c>slug</c> 字段，另外把形如 <c>分类:取值</c> 的字符串也收进来。
    /// 这样服务端换一种嵌套方式也不会让本地校验失效（失效也只是少一道提示，不会拦错）。
    /// </remarks>
    public static HashSet<string> ExtractTagSlugs(string? contractJson)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(contractJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(contractJson);
            Walk(doc.RootElement, result);
        }
        catch
        {
            // 契约坏了就当没缓存：少一道本地核对而已
        }
        return result;
    }

    private static void Walk(JsonElement el, HashSet<string> into)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.NameEquals("slug") && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var slug = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(slug)) into.Add(slug!);
                    }
                    Walk(prop.Value, into);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray()) Walk(item, into);
                break;
            case JsonValueKind.String:
                var s = el.GetString();
                // "step:fit" 这种形态直接收；用它兜住"契约只给了字符串列表"的情况
                if (!string.IsNullOrWhiteSpace(s) && s.Contains(':') && s.Length <= 40
                    && !s.Contains(' ') && s.Count(ch => ch == ':') == 1)
                    into.Add(s!);
                break;
        }
    }

    private static int ByteLen(string? s) => string.IsNullOrEmpty(s) ? 0 : System.Text.Encoding.UTF8.GetByteCount(s);

    private static string Excerpt(string s)
        => s.Length <= 40 ? s : s[..40] + "…";

    // ─────────── v2.4.0 起的两个新字段：step 一致性、受限命令 ───────────

    /// <summary>
    /// <c>step</c> 字段必须与 <c>step:*</c> 标签指向同一步（服务端 v2.4.0 起 400 STEP_MISMATCH）。
    /// </summary>
    /// <remarks>
    /// 为什么值得本地判：填错时**提交是成功的**，但那条经验按当前步骤永远查不到——
    /// 线上实测 3 条客户端上传里有 2 条填错，而且不报错（服务端后来才加了这道校验）。
    /// 判不出来的写法（既不是 <c>stepN_x</c> 也不是 <c>step:x</c>）就**不判**：宁可不提示，也不能给错提示。
    /// </remarks>
    private static void ValidateStepField(string? step, IReadOnlyList<string> tags,
        string? contractJson, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(step)) return;                        // 留空仍放行（兼容老客户端）
        var stepTag = tags.FirstOrDefault(t => t.StartsWith("step:", StringComparison.Ordinal));
        if (stepTag == null) return;                                        // 没有 step:* 标签时服务端只看字段

        var want = StepSlugOf(step!, contractJson);
        var have = stepTag["step:".Length..].Trim().ToLowerInvariant();
        if (want == null || have.Length == 0) return;
        if (string.Equals(want, have, StringComparison.OrdinalIgnoreCase)) return;

        var fixedValue = StepValueOf(have, contractJson);
        errors.Add($"step 字段（{step}）与标签（{stepTag}）对不上，服务端会返回 400 STEP_MISMATCH；"
                   + (fixedValue != null
                       ? $"两者指同一步才行——按标签算，step 该填 {fixedValue}"
                       : "两者指同一步才行（取值见契约的 step_values）"));
    }

    /// <summary>把 step1_import / step3_fit / fit 这类写法归一成 slug（import / fit）。认不出来返回 null。</summary>
    private static string? StepSlugOf(string step, string? contractJson)
    {
        var s = step.Trim().ToLowerInvariant();
        if (s.Contains(':')) s = s[(s.IndexOf(':') + 1)..];

        // 契约的 step_values（slug → 步骤值）是权威：先按它反查
        var map = StepValuesFromContract(contractJson);
        foreach (var (slug, value) in map)
            if (string.Equals(value, step.Trim(), StringComparison.OrdinalIgnoreCase)) return slug;

        var m = Regex.Match(s, @"^step\d*_(?<slug>[a-z0-9_]+)$");
        if (m.Success) return m.Groups["slug"].Value;
        return Regex.IsMatch(s, "^[a-z][a-z0-9_]*$") ? s : null;
    }

    /// <summary>反查：给定 slug，客户端该填的 step 字段值；契约没有、又不是四个会话步骤时返回 null。</summary>
    private static string? StepValueOf(string slug, string? contractJson)
    {
        var map = StepValuesFromContract(contractJson);
        if (map.TryGetValue(slug, out var v)) return v;
        return slug switch
        {
            "import" => "step1_import",
            "params" => "step2_params",
            "fit" => "step3_fit",
            "export" => "step4_export",
            _ => null,     // 别的步骤（startup/object_id/…）我们这边没有会话对应写法，不猜
        };
    }

    /// <summary>从契约里读 <c>step_values</c>（slug → 步骤值）；读不到就是空表。</summary>
    private static Dictionary<string, string> StepValuesFromContract(string? contractJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(contractJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(contractJson);
            if (!doc.RootElement.TryGetProperty("step_values", out var el)
                || el.ValueKind != JsonValueKind.Object) return result;
            foreach (var prop in el.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.String)
                    result[prop.Name] = prop.Value.GetString()!;
        }
        catch { /* 契约坏了就当没有：这里只是本地提示，不该因此拦人 */ }
        return result;
    }

    /// <summary>command 字段允许的命令族（文档 §3.3.2 的清单 + 本工具实际有的族）。</summary>
    /// <remarks>服务端以契约的 <c>command_spec.roots</c> 为准，这里只是镜像；两边不一致时服务端说了算。</remarks>
    private static readonly string[] DefaultCommandRoots =
    {
        "fit", "region", "inspect", "export", "advanced", "ai", "gui", "comment", "kb",
        "image", "review", "session", "set", "status", "info", "help", "next", "back", "show", "fit-sweep",
    };

    /// <summary>
    /// <c>command</c> 字段的本地校验（服务端 v2.4.0 起：≤120 字节、单行、受限字符集、首词必须是命令族）。
    /// </summary>
    /// <remarks>
    /// 这道闸门是**给命令开的一条窄通道**：正文里仍然禁止命令（防注入、防内部细节外流），
    /// 只有这个字段能放一条。所以本地照同一套规则判——尤其"看起来像路径/URL/UID 的东西进不来"，
    /// 那几条正是服务端用来防止这条通道被当成后门的。
    /// </remarks>
    private static void ValidateCommand(string? command, string? contractJson,
        List<string> errors, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        var cmd = command!;

        if (cmd.Contains('\n') || cmd.Contains('\r'))
            errors.Add("command 只能是单行（服务端限制）");
        if (ByteLen(cmd) > 120)
            errors.Add($"command 超长：{ByteLen(cmd)} 字节（上限 120）");
        if (Regex.IsMatch(cmd, @"[^\w\s.\-=/+]"))
            errors.Add("command 只允许字母、数字、空格与 . _ = / + - 这几种符号（引号、括号、管道、重定向、分号、"
                       + "反引号、$、~ 都不行）");
        if (cmd.Contains(".."))
            errors.Add("command 里不能出现 ..");
        if (Regex.IsMatch(cmd, @"^/") || Regex.IsMatch(cmd, @"(^|\s)[/\\]{2}"))
            errors.Add("command 不能以 / 开头、也不能构成 //（那会变成绝对路径或 URL）");
        if (Regex.IsMatch(cmd, @"[A-Za-z]:[\\/]"))
            errors.Add("command 里不能出现盘符路径");
        if (Regex.IsMatch(cmd, @"https?://", RegexOptions.IgnoreCase))
            errors.Add("command 里不能出现链接");
        if (Regex.IsMatch(cmd, @"(?<!\d)\d{9}(?!\d)"))
            errors.Add("command 里不能出现 9 位数字（与账号标识同形）");
        if (Regex.IsMatch(cmd, @":/"))
            errors.Add("command 里 / 不能跟在冒号后面");

        var first = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var roots = CommandRootsFromContract(contractJson);
        if (roots.Count > 0 && !roots.Contains(first))
            errors.Add($"command 的首词必须是本工具的命令族（收到 {first}）；可用：{string.Join(" / ", roots.Take(12))}…"
                       + "（完整清单见契约的 command_spec.roots）");

        warnings.Add("带 command 的条目服务端会**转人工审核**（可执行内容不交给自动流程判），"
                     + "所以它会比普通条目慢一些，这是刻意的，不要因为慢就不写");
    }

    /// <summary>从契约里读允许的命令族；读不到就用内置镜像。</summary>
    private static HashSet<string> CommandRootsFromContract(string? contractJson)
    {
        var fromContract = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(contractJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(contractJson);
                if (doc.RootElement.TryGetProperty("command_spec", out var spec)
                    && spec.ValueKind == JsonValueKind.Object
                    && spec.TryGetProperty("roots", out var roots)
                    && roots.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in roots.EnumerateArray())
                        if (r.ValueKind == JsonValueKind.String) fromContract.Add(r.GetString()!);
                }
            }
            catch { /* 契约坏了就用内置清单 */ }
        }
        return fromContract.Count > 0 ? fromContract : new HashSet<string>(DefaultCommandRoots, StringComparer.OrdinalIgnoreCase);
    }
}
