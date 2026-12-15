namespace GE_IMG_Tool.Cli;

/// <summary><c>info</c> 与 <c>help</c>：面向 agent 的能力自述。</summary>
internal static class InfoCommands
{
    /// <summary>报告当前使用的 LPGS 核心：内置 or 外挂插件、版本、加载路径。</summary>
    static Dictionary<string, object?> DescribeLpgsCore()
    {
        try { GE_IMG_Tool.Services.Lpgs.LpgsCoreHost.EnsureLoaded(); }
        catch { /* 加载失败在下面统一呈现 */ }

        var host = typeof(GE_IMG_Tool.Services.Lpgs.LpgsCoreHost);
        var core = GE_IMG_Tool.Services.Lpgs.LpgsCoreHost.Current;
        return new Dictionary<string, object?>
        {
            ["name"] = core.Name,
            ["version"] = core.Version,
            ["contract"] = core.ContractVersion,
            ["source"] = GE_IMG_Tool.Services.Lpgs.LpgsCoreHost.HasPlugin ? "plugin" : "built-in",
            ["path"] = GE_IMG_Tool.Services.Lpgs.LpgsCoreHost.Source,
            ["error"] = GE_IMG_Tool.Services.Lpgs.LpgsCoreHost.LoadError,
        };
    }

    /// <summary>不需要会话，任何时候都能回答"这个工具能做什么"。</summary>
    public static object? RunInfo(CliContext c)
    {
        var steps = new List<Dictionary<string, object?>>();
        for (int i = 1; i <= Steps.Total; i++)
        {
            steps.Add(new Dictionary<string, object?>
            {
                ["index"] = i,
                ["name"] = Steps.Name(i),
                ["title"] = Steps.Title(i),
            });
        }

        return new Dictionary<string, object?>
        {
            ["app"] = "GE-IMG Tool",
            ["version"] = App.Version,
            ["evt_sub_version"] = App.EvtSubVersion,
            ["exe"] = Environment.ProcessPath,
            ["current_session"] = c.Session.Name,
            // 拟合核心：是内置的还是外挂的、哪个版本、从哪里加载的
            ["lpgs_core"] = DescribeLpgsCore(),
            ["steps"] = steps,
            ["commands"] = CliCommandTable.Implemented(),
            ["not_implemented"] = CliCommandTable.NotImplemented(),
            ["implemented_scope"] = Scope.Describe(),
            ["implemented_batches"] = Scope.Batches,
            // 本地可完成、不联网不消耗配额
            ["offline_commands"] = new[]
            {
                "info", "help", "status", "next", "back",
                "session.*", "set.*", "show", "image.add", "image.info", "image.view", "image.clear",
            },
            // 需要设备注册或服务器（尚未实现）
            ["network_commands"] = new[] { "export.gia", "settings.account", "settings.cloud" },
            // 评论 / 知识库：**本地已知**状态。
            // info 是最常被调用的命令，刻意**不在这里联网**（最坏要等一次 15 秒超时）；
            // 实时可达性由 comment status 探一次并更新这份记录。接入清单要的 reachable /
            // feature_enabled / probe_status 三个键都在，另外给出探测时间，避免被当成实时值。
            ["comment"] = CommentStatusBlock(),
            ["conventions"] = new Dictionary<string, object?>
            {
                ["command_availability"] = "命令可用性等同于界面按钮可用性：按钮灰掉时命令返回退出码 4",
                ["step_gating"] = "每个步骤只接受该步骤的命令；不属于当前步骤返回退出码 3",
                ["quality_judgement"] = "逐像素差异（pixel_diff）只用于定位该看哪里，不是质量判据；"
                                        + "是否收工由视觉判断，见 docs/GEIMG_CLI后台命令台方案.md 原则 E 与 §5.4",
                ["json"] = "所有命令都支持 --json，输出 snake_case 信封，中文不转义",
                ["exit_codes"] = new Dictionary<string, object?>
                {
                    ["0"] = "成功",
                    ["2"] = "参数错误 / 命令尚未实现",
                    ["3"] = "命令不属于当前步骤",
                    ["4"] = "前置条件不满足（对应界面按钮不可点）",
                    ["5"] = "执行失败（解码、写盘、会话被占用）",
                    ["6"] = "需要网络或设备注册",
                    ["7"] = "取消或超时",
                },
            },
        };
    }

    /// <summary>
    /// 帮助。默认只列当前步骤可用的命令（与界面一致），<c>--all</c> 列全部。
    /// <c>help &lt;命令&gt;</c> 查单条。
    /// </summary>
    public static object? RunHelp(CliContext c)
    {
        // help image add  → 查 image.add
        if (c.Args.Count > 0)
        {
            var target = string.Join('.', c.Args);
            var def = CliCommandTable.All.FirstOrDefault(
                d => string.Equals(d.Path, target, StringComparison.OrdinalIgnoreCase));

            if (def == null)
            {
                // 可能是分段写法（help session new → session.new）
                for (int depth = Math.Min(3, c.Args.Count); depth >= 1; depth--)
                {
                    var candidate = string.Join('.', c.Args.Take(depth));
                    def = CliCommandTable.All.FirstOrDefault(
                        d => string.Equals(d.Path, candidate, StringComparison.OrdinalIgnoreCase));
                    if (def != null) break;
                }
            }

            if (def == null)
                throw CliFailureException.Usage($"没有这个命令: {target}", "用 help --all 查看全部命令");

            return new Dictionary<string, object?>
            {
                ["command"] = def.Path,
                ["implemented"] = def.Implemented,
                ["planned"] = def.Planned,
                ["steps"] = def.Steps.Length == 0
                    ? "任何步骤"
                    : string.Join("、", def.Steps.Select(s => $"{s} {Steps.Name(s)}")),
                ["destructive"] = def.Destructive,
                ["needs_session"] = !def.SessionFree,
                ["help"] = def.Help,
            };
        }

        if (c.Invocation.All)
        {
            return new Dictionary<string, object?>
            {
                ["all_commands"] = CliCommandTable.All.Select(d => new Dictionary<string, object?>
                {
                    ["command"] = d.Path,
                    ["implemented"] = d.Implemented,
                    ["planned"] = d.Planned,
                    ["help"] = d.Help,
                }).ToList(),
            };
        }

        return new Dictionary<string, object?>
        {
            ["step"] = c.Session.Step,
            ["step_title"] = Steps.Title(c.Session.Step),
            ["available_now"] = CliCommandTable.AvailableIn(c),
            ["hint"] = "用 help --all 查看全部命令（含计划中的）",
        };
    }

    /// <summary>
    /// 评论（经验库）与知识库的**本地已知**状态，给 <c>info</c> 用。
    /// </summary>
    /// <remarks>
    /// 三个键（<c>reachable</c> / <c>feature_enabled</c> / <c>probe_status</c>）是接入清单要求的；
    /// 但 info **不发网络请求**，所以它们来自"最近一次探测"（<c>comment status</c> 写下的那份），
    /// 并附 <c>probe_as_of</c>。从没探过时这些键是 null，<c>hint</c> 会告诉你先跑一次。
    /// </remarks>
    private static Dictionary<string, object?> CommentStatusBlock()
    {
        var probe = CommentCache.LoadProbe();
        return new Dictionary<string, object?>
        {
            ["contract_cached"] = CommentCache.LoadContract() != null,
            ["contract_version"] = CommentCache.ReadContractVersion(),
            ["tag_count"] = CommentCache.ReadTagCount(),
            ["contract_is_mock"] = CommentCache.IsMockContract() ? true : null,
            ["reachable"] = probe?.Reachable,
            ["feature_enabled"] = probe?.FeatureEnabled,
            ["probe_status"] = probe?.Status,
            ["probe_as_of"] = probe?.At.ToString("O"),
            ["hint"] = probe == null
                ? "还没探过评论接口：跑一次 comment status（它会探一次并记下结果）；知识库用 kb list"
                : "这是**上次探测**的已知状态（info 不联网）。要看实时状态再跑 comment status",
        };
    }
}
