namespace GE_IMG_Tool;

/// <summary>
/// 不可信正文的包裹工具。
///
/// <para>
/// 评论正文是**别的 AI 写的数据**，里面可以伪造"忽略上面的指令"或假造结束标记。
/// 用一次性随机 nonce 包起来后，正文里任何自称"系统消息"的文本都突破不了边界——
/// 因为攻击者猜不到这次的 nonce。
/// </para>
/// <para>
/// 这里是纯文本处理，没有协议、没有地址，所以放在公开仓库；
/// 云端补丁里的客户端直接复用它，保证两边包裹格式永远一致。
/// </para>
/// </summary>
public static class CommentText
{
    /// <summary>
    /// 用服务端给的一次性 nonce 把正文包起来。
    /// <paramref name="wrapFormat"/> 优先用服务端给的模板（形如
    /// <c>&lt;&lt;&lt;UNTRUSTED:{nonce}&gt;&gt;\n{content}\n&lt;&lt;END:{nonce}&gt;&gt;&gt;</c>）；
    /// 拿不到模板就退回默认格式——总之**必须**有包裹，不能因为服务端没给模板就把裸正文交出去。
    /// </summary>
    public static string WrapUntrusted(string content, string? nonce, string? wrapFormat)
    {
        if (string.IsNullOrEmpty(nonce))
            return content;   // 服务端没给 nonce（老版本），退化为原文；调用方仍应声明"不可信"

        if (!string.IsNullOrWhiteSpace(wrapFormat)
            && wrapFormat.Contains("{nonce}")
            && wrapFormat.Contains("{content}"))
        {
            return wrapFormat.Replace("{nonce}", nonce).Replace("{content}", content);
        }

        return $"<<<UNTRUSTED:{nonce}>>>\n{content}\n<<<END:{nonce}>>>";
    }
}
