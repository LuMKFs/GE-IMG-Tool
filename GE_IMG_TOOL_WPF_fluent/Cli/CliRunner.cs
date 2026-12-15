using System.IO;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 命令台的调度器：解析 → 定位命令 → 解析会话 → 步骤门禁 → 执行 → 输出 → 退出码。
/// </summary>
internal static class CliRunner
{
    /// <summary>会话名可用环境变量指定，省得每条命令都写 --session。</summary>
    public const string SessionEnvVar = "GEIMG_SESSION";

    private const string DefaultSessionName = "default";

    /// <summary>
    /// 是否走命令台。<b>带任何参数即视为命令台调用</b>——GUI 不接受参数，
    /// 所以这条规则没有歧义，也让 <c>--help</c> 之类的用法自然可用。
    /// </summary>
    public static bool IsCliInvocation(string[] args) => args.Length > 0;

    public static int Run(string[] args)
    {
        ConsoleBridge.EnsureAttached();

        if (!CliInvocation.TryParse(args, out var invocation, out var parseError))
        {
            ConsoleBridge.Error($"✗ 参数错误: {parseError}");
            ConsoleBridge.Error("  用 --help 查看用法");
            ConsoleBridge.Shutdown();
            return ExitCode.Usage;
        }

        if (invocation.Log != null) ConsoleBridge.EnableLogFile(invocation.Log);

        var info = new ActivityInfo();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int code = ExitCode.Failed;
        try
        {
            code = Dispatch(invocation, info);
        }
        finally
        {
            // 活动流是界面「AI 操作中」覆盖层的数据源；失败也不影响命令结果
            AiActivity.Record(info.Command, info.Step, info.Code ?? code, clock.ElapsedMilliseconds,
                info.Session, info.Note);

            // 实时会话指针：让界面右侧跟着"这条命令处理的那张图"，而不是 ai.begin 那一刻的快照。
            // 不发布的两种情况：① 这条命令本来就不属于任何会话（info/help/session list/fit-sweep）；
            // ② 这个会话还没有源图——没东西给人看，硬写反而会把预览从 AI 正在处理的会话上拽走。
            if (info.PublishLive)
                AiActivity.RecordLive(info.Command, info.Session, info.Step,
                    info.SessionDir, info.SourcePng, info.ResultPng);

            ConsoleBridge.Shutdown();
        }

        return code;
    }

    /// <summary>供活动流记录的、本次调用已确定的信息。</summary>
    private sealed class ActivityInfo
    {
        public string Command = "";
        public int Step;
        public string? Session;
        public string? Note;
        public int? Code;

        /// <summary>会话目录与两张图（实时会话指针用；见 AiActivity.RecordLive）。</summary>
        public string? SessionDir;
        public string? SourcePng;
        public string? ResultPng;

        /// <summary>本次命令是否该刷新实时会话指针（会话无关的命令不刷）。</summary>
        public bool PublishLive;
    }

    private static int Dispatch(CliInvocation invocation, ActivityInfo info)
    {
        if (invocation.Positional.Count == 0)
        {
            info.Command = "(none)";
            ConsoleBridge.Error("✗ 没有指定命令");
            ConsoleBridge.Error("  用 --help 查看用法；不带参数启动则进入图形界面");
            return ExitCode.Usage;
        }

        var def = CliCommandTable.Resolve(invocation.Positional, out int consumed);
        if (def == null)
        {
            info.Command = invocation.Positional[0];
            ConsoleBridge.Error($"✗ 未知命令: {info.Command}");
            ConsoleBridge.Error("  用 help --all 查看全部命令（含计划中的）");
            return ExitCode.Usage;
        }

        info.Command = def.Path;
        info.PublishLive = !def.SessionFree;

        var sessionName = SessionStore.SanitizeName(
            invocation.SessionName
            ?? Environment.GetEnvironmentVariable(SessionEnvVar)
            ?? DefaultSessionName);
        info.Session = sessionName;

        using var store = new SessionStore(invocation.SessionDir);

        CliSession session;
        try
        {
            // 纯查询命令（info/help/session list）不加锁、不建目录、不写回；
            // 其余命令独占会话，避免两个进程互相覆盖状态。
            if (!def.SessionFree) store.AcquireLock(sessionName);
            session = store.Load(sessionName, out _);
        }
        catch (SessionLockedException ex)
        {
            ConsoleBridge.Error($"✗ {ex.Message}");
            return ExitCode.Failed;
        }
        catch (InvalidOperationException ex)
        {
            ConsoleBridge.Error($"✗ {ex.Message}");
            return ExitCode.Failed;
        }

        info.Step = session.Step;

        // 实时会话指针要的三样东西：会话目录、源图、实时结果图
        //（结果图是拟合过程中才出现的，此处只给路径，存在性由界面判断）
        info.SessionDir = store.DirOf(sessionName);
        info.SourcePng = store.SourceFileOf(sessionName);
        info.ResultPng = Path.Combine(info.SessionDir, Services.AiPaths.SessionResultFileName);

        var ctx = new CliContext
        {
            Invocation = invocation,
            Session = session,
            Store = store,
            Command = def.Path,
            Args = invocation.Positional.Skip(consumed).ToList(),
        };

        try
        {
            // 1) 步骤门禁：命令不属于当前步骤
            if (def.Steps.Length > 0 && !def.Steps.Contains(session.Step))
            {
                throw new CliFailureException(ExitCode.WrongStep,
                    $"命令 {def.Path} 不属于当前步骤（{session.Step} {Steps.Title(session.Step)}）",
                    "它只能用于步骤 " + string.Join("、",
                        def.Steps.Select(s => $"{s} {Steps.Title(s)}")));
            }

            // 2) 计划中但未实现
            if (!def.Implemented)
            {
                throw CliFailureException.Usage($"命令 {def.Path} 尚未实现",
                    $"计划在 {def.Planned} 落地；当前能做什么见 status 的 available 字段");
            }

            // 3) 前置条件：等价于界面上按钮是否可点
            if (!def.Available(ctx))
            {
                var hint = def.UnavailableHint
                    ?? (def.Path == "next" ? StateView.NextBlockedReason(ctx) : null);
                throw CliFailureException.NotAvailable($"命令 {def.Path} 此刻不可用", hint);
            }

            var data = def.Execute(ctx);

            if (!def.SessionFree) store.Save(session);

            info.Note = BuildNote(def.Path, data);
            info.Code = ExitCode.Ok;

            Write(invocation, new CliEnvelope
            {
                Ok = true,
                Command = def.Path,
                Step = session.Step,
                StepName = Steps.Name(session.Step),
                Data = data,
                State = StateView.Build(ctx),
                Available = CliCommandTable.AvailableIn(ctx),
                Warnings = ctx.Warnings,
            });
            return ExitCode.Ok;
        }
        catch (CliFailureException ex)
        {
            info.Code = ex.Code;
            info.Note = ex.Message;

            Write(invocation, new CliEnvelope
            {
                Ok = false,
                Command = def.Path,
                Step = session.Step,
                StepName = Steps.Name(session.Step),
                Error = new CliError { Code = ex.Code, Message = ex.Message, Hint = ex.Hint },
                Available = CliCommandTable.AvailableIn(ctx),
                Warnings = ctx.Warnings,
            });
            return ex.Code;
        }
        catch (Exception ex)
        {
            // 未预期的异常也要以结构化方式报出，agent 才能区分"工具坏了"和"用法错了"
            info.Code = ExitCode.Failed;
            info.Note = $"{ex.GetType().Name}: {ex.Message}";

            Write(invocation, new CliEnvelope
            {
                Ok = false,
                Command = def.Path,
                Step = session.Step,
                StepName = Steps.Name(session.Step),
                Error = new CliError
                {
                    Code = ExitCode.Failed,
                    Message = $"执行失败: {ex.GetType().Name}: {ex.Message}",
                },
                Available = CliCommandTable.AvailableIn(ctx),
                Warnings = ctx.Warnings,
            });
            return ExitCode.Failed;
        }
    }

    /// <summary>
    /// 给活动流挑一句能说明"这步干了什么"的摘要，供界面上的命令流显示。
    /// 只取少量最有信息量的字段，避免活动流变成大杂烩。
    /// </summary>
    private static string? BuildNote(string path, object? data)
    {
        if (data is not Dictionary<string, object?> d) return null;

        switch (path)
        {
            case "fit.start" or "fit.resume":
            case "fit.status":
                return d.TryGetValue("shape_count", out var sc) && d.TryGetValue("improve_percent", out var ip)
                    ? $"图元 {sc}，改善 {ip}%"
                    : null;

            case "image.add" or "image.info":
                if (!d.TryGetValue("width", out var w) || !d.TryGetValue("height", out var h)) return null;
                bool alpha = d.TryGetValue("has_alpha", out var a) && a is true;
                return $"{w}×{h}{(alpha ? "（含透明）" : "（不透明）")}";

            case "next" or "back":
                return d.TryGetValue("to_step", out var ts) ? $"→ 步骤 {ts}" : null;
        }

        return null;
    }

    private static void Write(CliInvocation invocation, CliEnvelope envelope)
        => CliOutput.Write(envelope, invocation.Json, invocation.Quiet);
}

