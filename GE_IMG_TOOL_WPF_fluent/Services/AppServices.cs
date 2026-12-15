namespace GE_IMG_Tool.Services;

/// <summary>
/// 全局共享服务持有者。在 App 启动时创建，注入到各 ViewModel。
/// </summary>
/// <remarks>
/// 云端能力被抽成了网关（<see cref="ICloudGateway"/>）：
/// 默认拿到的是离线实现，exe 同目录存在版本匹配的补丁时由补丁提供真实实现。
/// 调用方一律面向接口，因此"有没有云端"不会散落到各个 ViewModel 里。
/// </remarks>
public sealed class AppServices
{
    public static AppServices Instance { get; } = new();

    public FittingEngine Engine { get; } = new();

    /// <summary>
    /// 云端网关。**永远非 null**：没装补丁时是离线实现（所有方法正常返回、带 NO_CLOUD 错误码），
    /// 所以调用方不需要到处判空。
    /// </summary>
    public ICloudGateway Api => CloudPluginHost.Gateway;

    /// <summary>AI 评论 / 知识库网关。同一份补丁提供；离线时为不可用实现。</summary>
    public ICommentGateway Comments => CloudPluginHost.Comments;

    private AppServices() { }
}
