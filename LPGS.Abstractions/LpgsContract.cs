namespace LPGS.Abstractions;

/// <summary>
/// 契约版本。任何破坏性改动都要 +1；宿主机只加载 ContractVersion 相同的插件。
/// </summary>
public static class LpgsContract
{
    public const int Version = 2;

    /// <summary>插件的元数据约定：DLL 里必须有 <c>LpgsPlugin</c> 这个类型，且有无参构造。</summary>
    public const string PluginTypeName = "LpgsPlugin";
}
