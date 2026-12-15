using System.Diagnostics;
using System.IO;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 「让这次拟合有人看得见」：长时间命令（<c>fit start</c> / <c>fit resume</c> / <c>region fit</c>）
/// 开跑前，如果这台机器上还没有 GEIMG 的界面窗口，就把它拉起来。
/// </summary>
/// <remarks>
/// <para>
/// 为什么由工具自己开：命令台是在别人的进程里跑的，屏幕前的人除了滚动的日志什么都看不到，
/// 而拟合动辄几十秒到几十分钟——"看不见的过程"等于没有过程。文档确实要求 agent 先
/// <c>gui.open</c>，但那是约定，忘了就静默地什么都看不见；这里把它变成默认行为。
/// </para>
/// <para>
/// 不想被开窗的地方（批处理、无人值守）：加 <c>--no-gui</c>，或设环境变量
/// <c>GEIMG_NO_AUTO_GUI=1</c>。开窗失败**绝不影响拟合**——它只是给人看的。
/// </para>
/// </remarks>
internal static class VisibleWindow
{
    public const string DisableEnvVar = "GEIMG_NO_AUTO_GUI";

    /// <summary>界面进程名，与 <c>&lt;AssemblyName&gt;</c> 一致。</summary>
    private const string ProcessName = "GE_IMG_Tool";

    /// <summary>
    /// 跨进程串行化"检查 + 启动"。并行跑多个拟合（例如多部件批拟合）时，
    /// 没有它就会每个进程各开一个窗口。
    /// </summary>
    private static readonly Mutex Gate = new(false, @"Local\GE_IMG_Tool_gui_launch");

    public enum Kind
    {
        /// <summary>调用方明确不要开窗。</summary>
        Disabled,

        /// <summary>已经有窗口在屏幕上（agent 先前开过，或人自己开的）。</summary>
        AlreadyRunning,

        /// <summary>这次把它开起来了。</summary>
        Opened,

        /// <summary>没开起来（取不到 exe 路径、或被系统拦下）。</summary>
        Failed,
    }

    /// <summary>确保屏幕前有一个能看见拟合过程的窗口。永不抛异常。</summary>
    public static (Kind Kind, string Message) Ensure(bool disabled)
    {
        if (disabled) return (Kind.Disabled, "已用 --no-gui 关掉自动开界面");
        if (IsTruthy(Environment.GetEnvironmentVariable(DisableEnvVar)))
            return (Kind.Disabled, $"环境变量 {DisableEnvVar} 已设，不自动开界面");

        try
        {
            // WaitOne 超时返回 false：**不能**再 ReleaseMutex（那会抛"不拥有该互斥体"）
            if (!Gate.WaitOne(TimeSpan.FromSeconds(20)))
                return (Kind.Failed, "等其它进程开界面超时，这次不自动开窗（不影响拟合）");

            try
            {
                if (HasWindow()) return (Kind.AlreadyRunning, "界面已经在运行，人可以直接在窗口里看这次拟合");

                if (!TryStartGui(out var error))
                    return (Kind.Failed, $"自动打开界面失败：{error}");

                // 等主窗口真的建出来再放手：自解压要几秒，期间并行的第二个进程会以为"没有窗口"
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(200);
                    if (HasWindow())
                        return (Kind.Opened, "这次拟合要跑一会儿，已自动打开界面："
                                             + "右侧会跟着显示这张图与实时结果，左侧是实时命令流");
                }

                return (Kind.Opened, "已请求打开界面，但 6 秒内没看到窗口——可能是首次自解压较慢，或被系统拦下了");
            }
            finally
            {
                Gate.ReleaseMutex();
            }
        }
        catch (Exception ex)
        {
            return (Kind.Failed, $"自动打开界面失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 以图形界面方式启动同一个可执行文件（<c>gui.open</c> 也走这里，避免两份实现漂移）。
    /// </summary>
    public static bool TryStartGui(out string error)
    {
        error = "";

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            error = "取不到自身可执行文件路径";
            return false;
        }

        try
        {
            // 不带参数启动即图形界面（见 Cli/Program.cs 的分流规则）
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>屏幕上是否已经有一个 GEIMG 主窗口（不含本进程）。</summary>
    private static bool HasWindow()
    {
        try
        {
            int self = Environment.ProcessId;
            foreach (var p in Process.GetProcessesByName(ProcessName))
            {
                using (p)
                {
                    if (p.Id == self) continue;
                    if (p.MainWindowHandle != IntPtr.Zero) return true;
                }
            }
        }
        catch
        {
            // 查不到进程就当没有窗口：最多多开一个，不算故障
        }

        return false;
    }

    private static bool IsTruthy(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Trim().ToLowerInvariant() is not ("0" or "off" or "false" or "no");
}
