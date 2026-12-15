using System.IO;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 向导导航：<c>next</c> / <c>back</c>。副作用逐条对齐
/// <c>MainViewModel.GoNext</c> / <c>GoBack</c> / <c>ResetToHome</c>。
/// </summary>
/// <remarks>
/// 与界面的根本差别：命令台"每条命令一个进程"，<c>FittingEngine</c> 活不过一次调用。
/// 因此界面里那些"顺手把引擎状态改掉"的副作用，在命令台里改为**改会话里的持久化状态**
/// （<see cref="CliSession.Fitting"/>），并且只在真正需要引擎的命令里才装载图片。
/// </remarks>
internal static class NavigationCommands
{
    /// <summary>
    /// <c>next</c>：等价于点界面上的"下一步"。
    /// 从步骤 4 前进即"回到首页"（MainViewModel.cs:176-181），会清空会话进度。
    /// </summary>
    public static object? Next(CliContext c)
    {
        c.EnsureNoExtraArgs();

        if (!Gates.CanGoNext(c))
            throw CliFailureException.NotAvailable(
                $"当前步骤（{c.Session.Step} {Steps.Title(c.Session.Step)}）不能前进",
                StateView.NextBlockedReason(c));

        int from = c.Session.Step;

        if (from == Steps.Export)
        {
            // 对齐 MainViewModel.ResetToHome：清空图元、源图与导出标记，回到步骤 1
            c.RequireYes("从导出步骤前进等于“回到首页”，会清空源图与全部拟合进度");
            ResetToHome(c);
        }
        else
        {
            c.Session.Step = from + 1;

            // 界面在进入步骤 3 时会把源图装进引擎（Step3ViewModel.OnEnterStep）。
            // 命令台不这么做：本进程马上就退出，装了也白装；装载推迟到真正要用引擎的
            // fit 命令里（T0-2 的 fit start），由 FittingSession 负责。
            if (c.Session.Step == Steps.Fitting && !c.Store.SourceFileExists(c.Session))
                c.Warn("会话里没有源图文件，拟合命令将无法执行；请回到步骤 2 重新 image add");
        }

        return new Dictionary<string, object?>
        {
            ["from_step"] = from,
            ["to_step"] = c.Session.Step,
            ["step_name"] = Steps.Name(c.Session.Step),
            ["step_title"] = Steps.Title(c.Session.Step),
        };
    }

    /// <summary>
    /// <c>back</c>：等价于点"← 上一步"。
    /// 从拟合步骤后退在界面上是破坏性的（MainViewModel.cs:154-161 会调 engine.Reset()，
    /// 清空图元并卸载图片），所以这里要求 --yes，并清掉会话里持久化的拟合进度。
    /// </summary>
    public static object? Back(CliContext c)
    {
        c.EnsureNoExtraArgs();

        if (!Gates.CanGoBack(c))
            throw CliFailureException.Usage("已经在步骤 1，没有上一步");

        int from = c.Session.Step;

        if (from == Steps.Fitting)
        {
            c.RequireYes("从拟合步骤后退会清空已拟合的图元（与界面上的“上一步”一致）");

            bool hadShapes = c.Session.Fitting.HasShapes;
            c.Session.Fitting = new FittingState();

            if (hadShapes)
                c.Warn("已清空会话中的拟合进度；源图仍保留，再次 next 后可重新拟合");
        }

        c.Session.Step = from - 1;

        return new Dictionary<string, object?>
        {
            ["from_step"] = from,
            ["to_step"] = c.Session.Step,
            ["step_name"] = Steps.Name(c.Session.Step),
            ["step_title"] = Steps.Title(c.Session.Step),
        };
    }

    /// <summary>对齐 MainViewModel.ResetToHome（MainViewModel.cs:253-263）。</summary>
    private static void ResetToHome(CliContext c)
    {
        var sourcePath = c.Store.SourceFileOf(c.Session.Name);
        try
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
        }
        catch (IOException ex)
        {
            c.Warn($"源图文件删除失败: {ex.Message}");
        }

        c.Session.SourceImage = null;
        c.Session.Fitting = new FittingState();
        c.Session.Step4 = new Step4State();
        c.Session.Step = Steps.Setup;
    }
}
