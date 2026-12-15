using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GE_IMG_Tool;

// ============================================================================
//  离线实现 —— 默认构建里唯一存在的云端实现
// ============================================================================
//
//  "全离线"要具体到行为上，而不是只把按钮藏掉：
//    · 所有网关方法都正常返回（不抛异常、不阻塞），但带 Error = NO_CLOUD；
//    · IsAvailable = false，UI 与 CLI 据此走降级分支；
//    · 不读注册表、不建 device.key、不发任何网络请求、不含任何地址。
// ============================================================================

/// <summary>没有任何云端能力时的网关实现。</summary>
public sealed class OfflineCloudGateway : ICloudGateway
{
    /// <summary>离线版统一的错误码，UI/CLI 用它区分"没装补丁"和"网络不通"。</summary>
    public const string ErrorCode = "NO_CLOUD";

    /// <summary>给用户看的一句话（会出现在设置页与导出提示里）。</summary>
    public const string Explanation =
        "当前是离线版：拟合、预览、Lua/数据集导出全部可用；" +
        "设备注册、配额、GIA 生成、云设置与公告需要云端补丁（放到 exe 同目录后重启）。";

    public bool IsAvailable => false;

    public string AvailabilityNote => "离线版（未安装云端补丁）";

    public string BaseUrl => "";

    public string ConnectedNodeName => "离线";

    public string DeviceKey => "";

    public string? Uid => null;

    public bool IsRegistered => false;

    public bool IsLicensed => false;

    public bool GeEnabled => false;

    public int QuotaRemaining => 0;

    public int QuotaTotal => 0;

    public double QuotaResetInHours => 0;

    public string? NextResetTime => null;

    public string? LatestVersion => null;

    public bool ForceUpdate => false;

    public string? CheckError => ErrorCode;

    public void SetBaseUrl(string url)
    {
        // 离线版没有服务端地址可改。故意留空实现，而不是抛异常。
    }

    public Task<bool> CheckDeviceAsync() => Task.FromResult(false);

    public Task<(bool success, string? error, string? message)> RegisterDeviceAsync(string uid, string giaFilePath)
        => Task.FromResult<(bool, string?, string?)>((false, ErrorCode, Explanation));

    public Task<(bool success, bool serverConfirmed, string message)> LoginAsPublicAccountAsync(
        string publicUid = LocalProfile.PublicUid)
        => Task.FromResult<(bool, bool, string)>((false, false, Explanation));

    public Task<ObjectIdNextResult?> GetNextObjectIdAsync() => Task.FromResult<ObjectIdNextResult?>(null);

    public Task<GenerateResult> GenerateGiaAsync(object projectDataOrJson)
        => Task.FromResult(new GenerateResult
        {
            Success = false,
            Error = ErrorCode,
            Message = "离线版不能生成 GIA 文件：这一步由云端服务完成（专有打包逻辑），" +
                      "装上云端补丁后才可用。拟合结果仍可通过 CLI 导出为 Lua / 数据集。",
        });

    public Task<HealthResult> HealthCheckAsync()
        => Task.FromResult(new HealthResult { Error = ErrorCode, Status = "offline" });

    public Task<UserSettingsResult> GetSettingsAsync()
        => Task.FromResult(new UserSettingsResult { Error = ErrorCode, Message = "离线版不同步云端设置。" });

    public Task<SettingsUpdateResult> UpdateSettingsAsync(Dictionary<string, object> settings)
        => Task.FromResult(new SettingsUpdateResult { Success = false, Error = ErrorCode, Message = "离线版不同步云端设置。" });

    public Task<AnnouncementsResult> GetAnnouncementsAsync(bool unreadOnly = false, int limit = 10)
        => Task.FromResult(new AnnouncementsResult { Error = ErrorCode, Message = "离线版没有公告。" });

    public Task<AnnouncementReadAllResult> MarkAllAnnouncementsReadAsync()
        => Task.FromResult(new AnnouncementReadAllResult { Success = false, Error = ErrorCode });
}

/// <summary>没有云端能力时的评论/知识库网关。所有调用都返回同一条可读错误。</summary>
public sealed class OfflineCommentGateway : ICommentGateway
{
    private const string Message = "离线版没有评论 / 知识库接口；把云端补丁放到 exe 同目录后可用。";

    public bool IsAvailable => false;

    public string BaseUrl => "";

    public string? LastError => OfflineCloudGateway.ErrorCode;

    public string? LastErrorCode => OfflineCloudGateway.ErrorCode;

    private static CommentResult No() => CommentResult.Fail(OfflineCloudGateway.ErrorCode, Message);

    public Task<CommentResult> GetContractAsync(string? etag = null, string? kind = null) => Task.FromResult(No());

    public Task<CommentResult> InitSessionAsync(IEnumerable<string> steps) => Task.FromResult(No());

    public Task<CommentResult> GetIndexAsync(string? step = null, int limit = 15) => Task.FromResult(No());

    public Task<CommentResult> GetBodyAsync(string id) => Task.FromResult(No());

    public Task<CommentResult> GetMineAsync(int limit = 20, int offset = 0) => Task.FromResult(No());

    public Task<CommentResult> GetKbIndexAsync(string? step = null, string? etag = null) => Task.FromResult(No());

    public Task<CommentResult> GetKbTopicAsync(string topic, int? version = null) => Task.FromResult(No());

    public Task<CommentResult> VoteAsync(string id, int value, string? reason = null) => Task.FromResult(No());

    public Task<CommentResult> ConfirmAsync(string id, string evidence) => Task.FromResult(No());

    public Task<CommentResult> ReportAsync(string id, string category) => Task.FromResult(No());

    public Task<CommentResult> AppealAsync(string id, string reason) => Task.FromResult(No());

    public Task<CommentResult> UploadAsync(Dictionary<string, object?> fields) => Task.FromResult(No());

    public Task<CommentResult> ReportSessionAsync(string sessionId, string outcome,
        IEnumerable<string> steps, IEnumerable<string> readIds, IEnumerable<string> votedIds, string? failStep)
        => Task.FromResult(No());
}
