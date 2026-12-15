namespace GE_IMG_Tool.Cli;

/// <summary>
/// 命令台退出码。约定见 docs/GEIMG_CLI后台命令台方案.md §6.3。
/// </summary>
internal static class ExitCode
{
    /// <summary>成功</summary>
    public const int Ok = 0;

    /// <summary>参数错误：用法、取值越界、文件不存在、未实现的命令</summary>
    public const int Usage = 2;

    /// <summary>步骤错误：该命令不属于当前步骤</summary>
    public const int WrongStep = 3;

    /// <summary>前置条件不满足：属于当前步骤但此刻不可用</summary>
    public const int NotAvailable = 4;

    /// <summary>执行失败：解码失败、写盘失败、会话被占用</summary>
    public const int Failed = 5;

    /// <summary>需要网络或设备注册（T0-1 未使用，留给 export gia 与设置类命令）</summary>
    public const int NeedsNetwork = 6;

    /// <summary>被取消或超时</summary>
    public const int Cancelled = 7;
}
