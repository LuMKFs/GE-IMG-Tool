using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GE_IMG_Tool;

// ============================================================================
//  云端能力契约 —— 宿主与「补丁」之间的唯一 ABI
// ============================================================================
//
//  设计目标：
//    · 仓库里**不含任何服务器地址、接口路径、协议细节**；
//    · 默认构建（社区版）只有离线实现，联网功能明确不可用；
//    · 用户把补丁 DLL 放到 exe 同目录（或 plugins\）后，宿主加载它并启用云端功能。
//
//  为什么把契约放在宿主里而不是单独的程序集：
//    发布是 PublishSingleFile 自包含单文件。补丁引用宿主程序集里的这些类型时，
//    宿主程序集已经在默认 AssemblyLoadContext 里加载好了，解析不会失败。
//    少一个程序集 = 少一处打包/版本错位的坑。
//
//  ABI 约定：
//    · 补丁实现 ICloudPlugin，并用 [CloudPluginContract] 标注它编译时对应的版本；
//    · 宿主只接受 ContractVersion == CloudContract.Version 的补丁，其它一律忽略并降级为离线；
//    · 改接口就要 +1 版本号（旧补丁会被安全地忽略，而不是崩在半路上）。
// ============================================================================

/// <summary>契约版本。任何破坏性改动都必须递增。</summary>
public static class CloudContract
{
    /// <summary>当前 ABI 版本。</summary>
    public const int Version = 1;

    /// <summary>补丁文件默认的查找顺序（相对 exe 目录）。</summary>
    public static readonly string[] PluginFileNames =
    {
        "GE_IMG_Tool.Cloud.dll",
        @"plugins\GE_IMG_Tool.Cloud.dll",
    };
}

/// <summary>宿主传给补丁的环境信息。补丁不该去猜这些。</summary>
public sealed class CloudHostInfo
{
    /// <summary>宿主版本号（与界面显示的一致）。</summary>
    public string AppVersion { get; init; } = "";

    /// <summary>exe 所在目录（补丁的配置、缓存一般放这里或子目录）。</summary>
    public string BaseDirectory { get; init; } = "";

    /// <summary>用户配置目录（%LOCALAPPDATA%\GE_IMG_Tool）。</summary>
    public string ConfigDirectory { get; init; } = "";

    /// <summary>是否 64 位进程。</summary>
    public bool Is64Bit { get; init; } = Environment.Is64BitProcess;
}

/// <summary>
/// 云端网关：注册 / 授权 / 配额 / 对象索引 / GIA 生成 / 云设置 / 公告。
/// 离线实现里这些全部返回"不可用"，<see cref="IsAvailable"/> 恒为 false。
/// </summary>
public interface ICloudGateway
{
    /// <summary>云端能力是否可用（= 加载到了版本匹配的补丁）。UI 用它决定要不要显示联网入口。</summary>
    bool IsAvailable { get; }

    /// <summary>一句话说明当前云端状态（给状态栏 / 设置页显示）。</summary>
    string AvailabilityNote { get; }

    /// <summary>当前服务端地址。离线实现返回空串——**离线版没有任何默认地址**。</summary>
    string BaseUrl { get; }

    /// <summary>当前连接的节点显示名。</summary>
    string ConnectedNodeName { get; }

    /// <summary>本机设备密钥（由补丁生成/持久化）。</summary>
    string DeviceKey { get; }

    /// <summary>当前身份 UID；未登录为 null。</summary>
    string? Uid { get; }

    /// <summary>是否已完成设备注册。</summary>
    bool IsRegistered { get; }

    /// <summary>是否已获授权。</summary>
    bool IsLicensed { get; }

    /// <summary>GIA 导出相关能力是否开放。</summary>
    bool GeEnabled { get; }

    int QuotaRemaining { get; }
    int QuotaTotal { get; }
    double QuotaResetInHours { get; }

    /// <summary>配额下次刷新的时间（服务端给的可读文本）。</summary>
    string? NextResetTime { get; }

    string? LatestVersion { get; }
    bool ForceUpdate { get; }

    /// <summary>最近一次检查的错误码（<c>OFFLINE</c> 表示网络不通）。</summary>
    string? CheckError { get; }

    /// <summary>改写服务端地址（设置页"服务器"用）。离线实现忽略。</summary>
    void SetBaseUrl(string url);

    Task<bool> CheckDeviceAsync();

    Task<(bool success, string? error, string? message)> RegisterDeviceAsync(string uid, string giaFilePath);

    Task<(bool success, bool serverConfirmed, string message)> LoginAsPublicAccountAsync(
        string publicUid = LocalProfile.PublicUid);

    Task<ObjectIdNextResult?> GetNextObjectIdAsync();

    Task<GenerateResult> GenerateGiaAsync(object projectDataOrJson);

    Task<HealthResult> HealthCheckAsync();

    Task<UserSettingsResult> GetSettingsAsync();

    Task<SettingsUpdateResult> UpdateSettingsAsync(Dictionary<string, object> settings);

    Task<AnnouncementsResult> GetAnnouncementsAsync(bool unreadOnly = false, int limit = 10);

    Task<AnnouncementReadAllResult> MarkAllAnnouncementsReadAsync();
}

/// <summary>AI 评论 / 知识库网关（CLI 的 <c>comment.*</c> 与 <c>kb.*</c> 走这里）。</summary>
public interface ICommentGateway
{
    bool IsAvailable { get; }

    string BaseUrl { get; }

    string? LastError { get; }
    string? LastErrorCode { get; }

    Task<CommentResult> GetContractAsync(string? etag = null, string? kind = null);
    Task<CommentResult> InitSessionAsync(IEnumerable<string> steps);
    Task<CommentResult> GetIndexAsync(string? step = null, int limit = 15);
    Task<CommentResult> GetBodyAsync(string id);
    Task<CommentResult> GetMineAsync(int limit = 20, int offset = 0);
    Task<CommentResult> GetKbIndexAsync(string? step = null, string? etag = null);
    Task<CommentResult> GetKbTopicAsync(string topic, int? version = null);
    Task<CommentResult> VoteAsync(string id, int value, string? reason = null);
    Task<CommentResult> ConfirmAsync(string id, string evidence);
    Task<CommentResult> ReportAsync(string id, string category);
    Task<CommentResult> AppealAsync(string id, string reason);
    Task<CommentResult> UploadAsync(Dictionary<string, object?> fields);
    Task<CommentResult> ReportSessionAsync(string sessionId, string outcome,
        IEnumerable<string> steps, IEnumerable<string> readIds, IEnumerable<string> votedIds, string? failStep);
}

/// <summary>
/// 补丁入口。补丁程序集里必须恰好有一个无参构造的类型实现本接口。
/// </summary>
public interface ICloudPlugin
{
    /// <summary>补丁编译时对应的契约版本；与 <see cref="CloudContract.Version"/> 不等则被忽略。</summary>
    int ContractVersion { get; }

    /// <summary>补丁显示名（写进日志与设置页）。</summary>
    string Name { get; }

    /// <summary>创建云端网关。抛异常会被宿主捕获并降级为离线。</summary>
    ICloudGateway CreateGateway(CloudHostInfo host);

    /// <summary>创建评论网关；补丁不提供评论功能时返回 null。</summary>
    ICommentGateway? CreateComments(ICloudGateway gateway);
}
