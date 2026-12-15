using System.IO;
using System.Text;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// 控制台接管。本程序输出类型是 WinExe，进程不自带控制台，
/// 直接 Console.Write 在"从终端手动运行时"什么都看不到。
///
/// 分两种情况，顺序不能颠倒：
/// 1. stdout/stderr 已被重定向（agent 抓管道、或 shell 的 &gt; / |）——句柄已继承，直接写即可，
///    此时<b>不能</b>调 AttachConsole，否则可能顶掉已继承的句柄；
/// 2. 未重定向（用户在终端里手敲）——挂到父进程的控制台上。
///
/// 另外必须显式设 UTF-8：父控制台默认是 OEM 代码页（简体中文下为 936），
/// 不设会把中文写成乱码。
/// </summary>
internal static class ConsoleBridge
{
    private const int AttachParentProcess = -1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static bool _initialized;
    private static TextWriter? _logWriter;

    /// <summary>挂接控制台并统一编码。多次调用只生效一次。</summary>
    public static void EnsureAttached()
    {
        if (_initialized) return;
        _initialized = true;

        if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
            AttachConsole(AttachParentProcess);

        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch
        {
            // 无控制台句柄时设置编码会抛异常，忽略即可（重定向场景下不影响字节流）
        }
    }

    /// <summary>把输出同时镜像到日志文件，供 --log 兜底。</summary>
    public static void EnableLogFile(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _logWriter = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _logWriter = null;
        }
    }

    /// <summary>写一行到 stdout（并镜像进日志）。</summary>
    public static void Out(string line)
    {
        Console.Out.Write(line);
        Console.Out.Write('\n');
        _logWriter?.WriteLine(line);
    }

    /// <summary>写一行到 stderr（并镜像进日志）。</summary>
    public static void Error(string line)
    {
        Console.Error.Write(line);
        Console.Error.Write('\n');
        _logWriter?.WriteLine(line);
    }

    public static void Shutdown()
    {
        _logWriter?.Flush();
        _logWriter?.Dispose();
        _logWriter = null;
    }
}
