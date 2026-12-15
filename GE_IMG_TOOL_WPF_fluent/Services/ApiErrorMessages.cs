using System.Collections.Generic;

namespace GE_IMG_Tool;

/// <summary>
/// API错误码到中文含义的映射
/// </summary>
public static class ApiErrorMessages
{
    private static readonly Dictionary<string, string> _messages = new()
    {
        // 网络相关
        ["NETWORK_ERROR"] = "网络连接失败，请检查网络",
        ["NETWORK_TIMEOUT"] = "网络请求超时，请稍后重试",
        ["SERVER_ERROR"] = "服务异常，请稍后重试",
        ["WAF_BLOCKED"] = "请求被WAF拦截",

        // 离线版（没有云端补丁）：所有网关方法都返回这个码。
        // 放在这里是为了让任何"漏了守卫"的调用点也能显示一句人话，而不是 [NO_CLOUD] 加一段空白。
        ["NO_CLOUD"] = "离线版没有云端功能（把云端补丁放到程序目录后可用）",

        // 认证相关
        ["UNAUTHORIZED"] = "未授权，请先注册设备",
        ["FORBIDDEN"] = "禁止访问",
        ["AUTH_FAILED"] = "认证失败",

        // 设备相关
        ["DEVICE_NOT_REGISTERED"] = "设备未注册，请先完成注册",
        ["DEVICE_NOT_FOUND"] = "设备未找到",
        ["DEVICE_BANNED"] = "设备已被禁用",
        ["DEVICE_LIMIT_EXCEEDED"] = "设备数量已达上限",
        // 注册时服务端会核对"输入的 UID"与"GIA 文件里的 UID"是否一致；不一致就是这条。
        // 服务端的 message 会写明两个 UID，界面优先显示它，这里只是兜底。
        ["UID_MISMATCH"] = "UID 不符：输入的 UID 与 GIA 文件里的 UID 不一致，请核对后重填",
        ["CLIENT_ERROR"] = "客户端处理失败（不是网络问题），详见提示信息",
        ["NETWORK_TIMEOUT"] = "请求超时，请稍后重试",

        // 用户相关
        ["USER_NOT_FOUND"] = "用户不存在",
        ["USER_BANNED"] = "用户已被禁用",

        // 请求相关
        ["INVALID_REQUEST"] = "请求参数无效",
        ["INVALID_CLIENT_TYPE"] = "客户端类型无效",
        ["INVALID_GIA_FILE"] = "GIA文件格式无效",
        ["INVALID_RESULT"] = "处理结果无效",
        ["INVALID_TOKEN"] = "令牌无效",
        ["INVALID_DEVICE_KEY"] = "设备密钥无效",
        ["MISSING_PARAMETER"] = "缺少必填参数",

        // 配额相关
        ["QUOTA_EXCEEDED"] = "配额已用完，请等待重置",
        ["RATE_LIMIT"] = "请求频率过高，请稍后重试",

        // 设置相关
        ["SETTINGS_NOT_AVAILABLE"] = "公共账号不支持设置同步",
        ["SETTINGS_SYNC_FAILED"] = "设置同步失败",

        // 公告相关
        ["ANNOUNCEMENT_NOT_FOUND"] = "公告不存在",

        // 版本相关
        ["UPDATE_REQUIRED"] = "版本过低，请更新",
        ["VERSION_TOO_OLD"] = "版本过旧，不支持此功能",

        // 文件相关
        ["FILE_TOO_LARGE"] = "文件过大",
        ["FILE_INVALID"] = "文件无效",
    };

    /// <summary>获取错误码对应的中文消息</summary>
    public static string GetMessage(string? error, string? fallbackMessage = null)
    {
        if (string.IsNullOrEmpty(error))
            return fallbackMessage ?? "未知错误";

        if (_messages.TryGetValue(error, out var msg))
            return msg;

        // 未知错误码，返回原始信息
        return fallbackMessage ?? error;
    }

    /// <summary>获取错误码对应的中文消息（带错误码前缀）</summary>
    public static string GetMessageWithCode(string? error, string? fallbackMessage = null)
    {
        if (string.IsNullOrEmpty(error))
            return fallbackMessage ?? "未知错误";

        var msg = GetMessage(error, fallbackMessage);
        if (_messages.ContainsKey(error))
            return msg; // 已知错误，只显示中文
        return $"[{error}] {msg}"; // 未知错误，显示错误码+消息
    }
}
