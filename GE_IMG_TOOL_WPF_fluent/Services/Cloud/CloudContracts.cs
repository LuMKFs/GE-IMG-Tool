namespace GE_IMG_Tool;

// ============================================================================
//  云端功能的「数据形状」——公开契约
// ============================================================================
//
//  这里只放数据类型，不放任何地址、路径、协议细节。
//  之所以公开：离线版也需要这些类型来显示"没有云端时是什么状态"，
//  补丁（插件）则用同一份类型把真实数据填进来。
//
//  放在 namespace GE_IMG_Tool（而不是 .Services）是有意的：
//  现有 ViewModel / CLI 都在 GE_IMG_Tool.* 下，父命名空间可直接找到这些类型，
//  不用给几十个调用点补 using。
// ============================================================================

/// <summary>一个服务端节点（多节点测速用）。</summary>
public class ServerNode
{
    public string Url { get; set; } = "";
    public string Label { get; set; } = "";
    public int Priority { get; set; }
}

public class GenerateResult
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string TaskId { get; set; } = "";
    public int Position { get; set; }
    public double EstimatedWaitSeconds { get; set; }
    public string? GiaDataBase64 { get; set; }
    public int GiaSize { get; set; }
    public int QuotaRemaining { get; set; }
    public int QuotaTotal { get; set; }
    public uint ObjectIdStart { get; set; }
    public uint NextObjectIdStart { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public string? NextResetTime { get; set; }
    public string? GeneratedAt { get; set; }
}

public class QuotaResult
{
    public string? Uid { get; set; }
    public int QuotaTotal { get; set; }
    public int QuotaUsed { get; set; }
    public int QuotaRemaining { get; set; }
    public double QuotaResetInHours { get; set; }
    public string? NextResetTime { get; set; }
}

public class LicenseCheckResult
{
    public bool Success { get; set; }
    public bool Licensed { get; set; }
    public string? Uid { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public string? LatestVersion { get; set; }
    public bool ForceUpdate { get; set; }
    public string? UpdateUrl { get; set; }
    public string? UpdateMessage { get; set; }
    public uint NextObjectIdStart { get; set; }
}

public class ObjectIdNextResult
{
    public uint ObjectIdStart { get; set; }
    public uint NextObjectIdStart { get; set; }
    public int Step { get; set; }
    public string? Hex { get; set; }
}

public class UserSettingsResult
{
    public Dictionary<string, object> Settings { get; set; } = new();
    public string? SyncedAt { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class SettingsUpdateResult
{
    public bool Success { get; set; }
    public List<string> UpdatedKeys { get; set; } = new();
    public string? SyncedAt { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class SettingsDeleteResult
{
    public bool Success { get; set; }
    public string? DeletedKey { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class SettingsSyncResult
{
    public Dictionary<string, object> Settings { get; set; } = new();
    public bool HasMore { get; set; }
    public string? ServerTime { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class AnnouncementsResult
{
    public List<AnnouncementItem> Announcements { get; set; } = new();
    public int Total { get; set; }
    public int UnreadCount { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class AnnouncementItem
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public int Id { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string? Title { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("content")]
    public string? Content { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("level")]
    public string? Level { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("urgent")]
    public bool Urgent { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("read")]
    public bool IsRead { get; set; }
}

public class AnnouncementReadResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class AnnouncementReadAllResult
{
    public bool Success { get; set; }
    public int MarkedCount { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
}

public class HealthResult
{
    public string Status { get; set; } = "";
    public string? ServerVersion { get; set; }
    public string? LpgsAlgorithmVersion { get; set; }
    public long UptimeSeconds { get; set; }
    public int UsersCount { get; set; }
    public string? Database { get; set; }
    public string? Error { get; set; }
}

/// <summary>评论接口的一次调用结果。永不抛异常，失败时 <see cref="Error"/> 非空。</summary>
public sealed class CommentResult
{
    public bool Ok { get; init; }

    /// <summary>HTTP 状态码；网络层就失败时为 0。</summary>
    public int Status { get; init; }

    /// <summary>服务端错误码；成功时为 null。</summary>
    public string? Error { get; init; }

    /// <summary>人读的说明。</summary>
    public string? Message { get; init; }

    /// <summary>整段响应体（成功时是 data 那段 JSON 文本）。</summary>
    public string? Body { get; init; }

    /// <summary>解析后的响应根对象（成功时）。</summary>
    public System.Text.Json.JsonElement? Root { get; init; }

    /// <summary>限流等待秒数。</summary>
    public double? RetryAfterSeconds { get; init; }

    /// <summary>给 agent 看的下一步提示。</summary>
    public string? Hint { get; init; }

    public static CommentResult Fail(int status, string error, string? message, string? hint = null,
        double? retryAfter = null)
        => new() { Ok = false, Status = status, Error = error, Message = message, Hint = hint, RetryAfterSeconds = retryAfter };

    public static CommentResult Fail(string error, string? message, string? hint = null)
        => Fail(0, error, message, hint);
}
