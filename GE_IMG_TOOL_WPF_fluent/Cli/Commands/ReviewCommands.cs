namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>review *</c>：把"眼睛的判断"落成可追溯的记录。
/// </summary>
/// <remarks>
/// 方案 §5.4 的立场是"视觉是唯一的质量判据"，所以要有一样东西回答"评审做完了吗"——
/// 那就是 <c>review status</c>，它也是收工判据（而不是某个数值到没到阈值）。
/// 本类只记录判断，不做判断。
/// </remarks>
internal static class ReviewCommands
{
    private static readonly string[] ValidVerdicts = { "ok", "needs-work" };

    /// <summary>
    /// 图元一变，之前的视觉结论就不再对应眼前的画面，全部标为过期。
    /// 由所有会改动图元的命令在成功后调用。
    /// </summary>
    public static void InvalidateAll(CliContext c, string reason)
    {
        int n = 0;
        foreach (var r in c.Session.Regions)
        {
            if (r.ReviewVerdict == null) continue;
            r.ReviewStale = true;
            n++;
        }

        if (n > 0) c.Warn($"图元已变动（{reason}），{n} 个区域的视觉评审结论已标记为过期，需重新评审");
    }

    public static object? Set(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);

        var region = RegionCommands.Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}",
                "视觉评审以区域为单位，先用 region add 登记");

        var verdict = c.Invocation.Opt("verdict")
            ?? throw CliFailureException.Usage("缺少 --verdict", "可选: ok | needs-work");

        verdict = verdict.Trim().ToLowerInvariant().Replace('_', '-');
        if (!ValidVerdicts.Contains(verdict))
            throw CliFailureException.Usage($"未知的结论: {verdict}", "可选: ok | needs-work");

        region.ReviewVerdict = verdict;
        region.ReviewNote = c.Invocation.Opt("note");
        region.ReviewChecklist = c.Invocation.Opt("checklist");
        region.ReviewStale = false;
        region.ReviewedAt = DateTimeOffset.Now.ToString("O");

        return Describe(c, region);
    }

    public static object? List(CliContext c)
    {
        c.EnsureNoExtraArgs();

        return new Dictionary<string, object?>
        {
            ["count"] = c.Session.Regions.Count(r => r.ReviewVerdict != null),
            ["regions"] = c.Session.Regions.Select(r => (object?)Describe(c, r)).ToList(),
        };
    }

    public static object? Show(CliContext c)
    {
        var name = c.RequireArg(0, "区域名");
        c.EnsureNoExtraArgs(1);
        var region = RegionCommands.Find(c, name)
            ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");
        return Describe(c, region);
    }

    /// <summary><c>review clear [&lt;名&gt;]</c>：清除一个区域或全部的评审结论。</summary>
    public static object? Clear(CliContext c)
    {
        if (c.Args.Count > 0)
        {
            var name = c.Args[0];
            c.EnsureNoExtraArgs(1);
            var region = RegionCommands.Find(c, name)
                ?? throw CliFailureException.Usage($"没有这个区域: {name}", "用 region list 查看已登记的区域");

            region.ReviewVerdict = null;
            region.ReviewNote = null;
            region.ReviewChecklist = null;
            region.ReviewStale = false;
            region.ReviewedAt = null;

            return new Dictionary<string, object?> { ["cleared"] = region.Name };
        }

        c.EnsureNoExtraArgs();
        int n = 0;
        foreach (var r in c.Session.Regions)
        {
            if (r.ReviewVerdict == null) continue;
            r.ReviewVerdict = null;
            r.ReviewNote = null;
            r.ReviewChecklist = null;
            r.ReviewStale = false;
            r.ReviewedAt = null;
            n++;
        }
        return new Dictionary<string, object?> { ["cleared"] = n };
    }

    /// <summary>
    /// <c>review status</c>：收工判据。全部区域都 ok 且无过期，才算可以结束。
    /// </summary>
    public static object? Status(CliContext c)
    {
        c.EnsureNoExtraArgs();

        var ok = new List<string>();
        var needsWork = new List<string>();
        var stale = new List<string>();
        var unreviewed = new List<string>();

        foreach (var r in c.Session.Regions)
        {
            if (r.ReviewVerdict == null) { unreviewed.Add(r.Name); continue; }
            if (r.ReviewStale) { stale.Add(r.Name); continue; }
            if (r.ReviewVerdict == "ok") ok.Add(r.Name);
            else needsWork.Add(r.Name);
        }

        bool hasRegions = c.Session.Regions.Count > 0;
        bool canFinish = hasRegions && ok.Count == c.Session.Regions.Count;

        string summary;
        if (!hasRegions)
        {
            summary = "尚未登记任何区域。视觉验收以区域为单位——"
                    + "用 image view --grid 读坐标后 region add 登记（只判整体也行，登记一个覆盖全图的区域）";
        }
        else if (canFinish)
        {
            summary = $"全部 {ok.Count} 个区域已通过视觉评审，可以收工";
        }
        else
        {
            var parts = new List<string>();
            if (needsWork.Count > 0) parts.Add($"待改 {needsWork.Count}（{string.Join("、", needsWork)}）");
            if (stale.Count > 0) parts.Add($"结论过期 {stale.Count}（{string.Join("、", stale)}）");
            if (unreviewed.Count > 0) parts.Add($"未评审 {unreviewed.Count}（{string.Join("、", unreviewed)}）");
            summary = "还不能收工：" + string.Join("；", parts)
                    + "。看图判断后用 review set <名> --verdict ok|needs-work --note <说明> 记录";
        }

        return new Dictionary<string, object?>
        {
            ["can_finish"] = canFinish,
            ["counts"] = new Dictionary<string, object?>
            {
                ["total"] = c.Session.Regions.Count,
                ["ok"] = ok.Count,
                ["needs_work"] = needsWork.Count,
                ["stale"] = stale.Count,
                ["unreviewed"] = unreviewed.Count,
            },
            ["ok"] = ok,
            ["needs_work"] = needsWork,
            ["stale"] = stale,
            ["unreviewed"] = unreviewed,
            ["summary"] = summary,
            ["checklist_reference"] = "方案 §5.4：描边连续性 / 色块边界 / 主体可辨 / 无伪影 / 无整体色偏 / 背景不抢戏 / 未过度拟合噪声",
        };
    }

    private static Dictionary<string, object?> Describe(CliContext c, RegionInfo r) => new()
    {
        ["name"] = r.Name,
        ["kind"] = r.Kind,
        ["verdict"] = r.ReviewVerdict,
        ["stale"] = r.ReviewStale,
        ["note"] = r.ReviewNote,
        ["checklist"] = r.ReviewChecklist,
        ["reviewed_at"] = r.ReviewedAt,
        ["rect"] = new Dictionary<string, object?>
        {
            ["x"] = r.X, ["y"] = r.Y, ["width"] = r.Width, ["height"] = r.Height,
        },
    };
}
