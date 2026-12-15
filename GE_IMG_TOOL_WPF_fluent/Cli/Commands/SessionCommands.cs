using System.IO;

namespace GE_IMG_Tool.Cli;

/// <summary>会话管理命令。</summary>
internal static class SessionCommands
{
    /// <summary>
    /// <c>session new [--name &lt;名&gt;]</c>：把目标会话重置为全新状态。
    /// 不带 <c>--name</c> 时作用于当前会话。切换当前会话是靠 <c>--session</c> 参数或
    /// <c>GEIMG_SESSION</c> 环境变量，命令本身不改变"当前会话"。
    /// </summary>
    public static object? New(CliContext c)
    {
        c.EnsureNoExtraArgs();

        // --name 是文档里的写法（§2.3），--session 只用来选"当前会话"。
        // 之前只读 --session，于是 `session new --name demo` 里的 --name 被静默忽略，
        // 实际做的是"把当前会话原地重置"——看起来成功，其实什么都没新建（自测发现）。
        var rawName = c.Invocation.Opt("name");
        if (rawName != null && string.IsNullOrWhiteSpace(rawName))
            throw CliFailureException.Usage("--name 不能为空", "用法: session new --name <会话名>");

        var target = SessionStore.SanitizeName(rawName ?? c.Invocation.SessionName ?? c.Session.Name);

        if (target == c.Session.Name && rawName == null)
        {
            ResetInPlace(c);
            return new Dictionary<string, object?>
            {
                ["session"] = target,
                ["action"] = "reset_in_place",
                ["dir"] = c.Store.DirOf(target),
                ["step"] = c.Session.Step,
            };
        }

        // 目标不是当前会话：直接落一份全新的会话文件。
        // 不另加锁——若它正被别的进程占用，写盘会失败并以退出码 5 报出。
        var now = DateTimeOffset.Now.ToString("O");
        var fresh = new CliSession { Name = target, CreatedAt = now, UpdatedAt = now };
        c.Store.Save(fresh);

        c.Warn($"已创建会话“{target}”，但它不是当前会话；后续命令请加 --session {target}"
               + (c.Invocation.SessionName == null ? "（或设 GEIMG_SESSION）" : ""));

        return new Dictionary<string, object?>
        {
            ["session"] = target,
            ["action"] = "created",
            ["dir"] = c.Store.DirOf(target),
            ["step"] = fresh.Step,
            ["switch_hint"] = $"--session {target}",
        };
    }

    /// <summary><c>session list</c>：列出全部会话及其步骤摘要。</summary>
    public static object? List(CliContext c)
    {
        c.EnsureNoExtraArgs();
        var items = new List<Dictionary<string, object?>>();

        foreach (var name in c.Store.ListNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var item = new Dictionary<string, object?> { ["name"] = name };

            try
            {
                var s = c.Store.Load(name, out _);
                item["step"] = s.Step;
                item["step_name"] = Steps.Name(s.Step);
                item["project_name"] = s.ProjectName;
                item["project_type"] = s.ProjectType;
                item["has_image"] = s.HasImage;
                item["updated_at"] = s.UpdatedAt;
                item["is_current"] = name == c.Session.Name;
            }
            catch (Exception ex)
            {
                item["corrupt"] = true;
                item["error"] = ex.Message;
            }

            items.Add(item);
        }

        return new Dictionary<string, object?>
        {
            ["root"] = c.Store.Root,
            ["count"] = items.Count,
            ["sessions"] = items,
        };
    }

    /// <summary><c>session show</c>：当前会话摘要。</summary>
    public static object? Show(CliContext c)
    {
        c.EnsureNoExtraArgs();
        return new Dictionary<string, object?>
        {
            ["session"] = c.Session.Name,
            ["dir"] = c.Store.DirOf(c.Session.Name),
            ["session_file"] = c.Store.SessionFileOf(c.Session.Name),
            ["format_version"] = c.Session.FormatVersion,
            ["created_at"] = c.Session.CreatedAt,
            ["updated_at"] = c.Session.UpdatedAt,
            ["state"] = StateView.Build(c),
        };
    }

    /// <summary><c>session reset --yes</c>：清空当前会话并回到步骤 1（保留会话名与目录）。</summary>
    public static object? Reset(CliContext c)
    {
        c.EnsureNoExtraArgs();
        c.RequireYes("会话的项目设置、源图与步骤进度会被清空，回到步骤 1");

        ResetInPlace(c);

        return new Dictionary<string, object?>
        {
            ["session"] = c.Session.Name,
            ["action"] = "reset",
            ["step"] = c.Session.Step,
        };
    }

    /// <summary><c>session delete &lt;名&gt; --yes</c>：删除整个会话目录。</summary>
    public static object? Delete(CliContext c)
    {
        var name = SessionStore.SanitizeName(c.RequireArg(0, "会话名"));
        c.EnsureNoExtraArgs(1);
        c.RequireYes($"会话“{name}”的目录及其中的源图会被永久删除");

        if (name == c.Session.Name)
        {
            // 本进程正持有它的锁，Windows 下删除会失败并给出难懂的 IO 错误，这里直接挡掉
            throw CliFailureException.Usage(
                $"不能删除当前正在使用的会话“{name}”",
                "改用 session reset --yes 清空它，或先以 --session <其它名> 运行本命令");
        }

        if (!c.Store.Delete(name))
            throw CliFailureException.Usage($"没有这个会话: {name}", "用 session list 查看已有会话");

        return new Dictionary<string, object?>
        {
            ["session"] = name,
            ["action"] = "deleted",
        };
    }

    /// <summary>把当前会话清回初始状态（含删除规范化源图）。</summary>
    private static void ResetInPlace(CliContext c)
    {
        c.Session.Step = Steps.Setup;
        c.Session.ProjectName = "我的项目";
        c.Session.ProjectType = ProjectTypeNames.UiControl;
        c.Session.SourceImage = null;
        c.Session.Fitting = new FittingState();
        c.Session.Step4 = new Step4State();

        var sourcePath = c.Store.SourceFileOf(c.Session.Name);
        var fittingDir = c.Store.FittingDirOf(c.Session.Name);
        try
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);

            // 图元也必须一起清掉。它们是**针对上一张图**拟合出来的：
            // 只重置会话字段而留着 shapes.json，下一次 image add 之后 Prepare()
            // 会把这些图元重建到新图上，于是"新会话"一进来就带着上一个会话的成果
            // （自测时看到 shapes_before: 100，困惑了一阵）。
            if (Directory.Exists(fittingDir)) Directory.Delete(fittingDir, recursive: true);
        }
        catch (IOException ex)
        {
            c.Warn($"会话状态已重置，但旧文件删除失败: {ex.Message}");
        }
    }
}
