namespace GE_IMG_Tool;

/// <summary>
/// 云端补丁的官方下载源。
///
/// <para>
/// 这是**唯一**需要填地址的地方。没有配置时，"下载补丁"按钮会退化成提示，
/// 用户仍可以用「导入本地补丁」手动装。
/// </para>
/// <para>
/// 发布时把 <see cref="Url"/> 指向你的发布页 / CDN 上的补丁文件，并把
/// <see cref="Sha256"/> 填成那个文件的 SHA-256（下载后会严格比对，不匹配直接丢弃）。
/// 计算方式（PowerShell）：
/// <code>Get-FileHash .\GE_IMG_Tool.Cloud.dll -Algorithm SHA256</code>
/// </para>
/// </summary>
public static class CloudPatchSource
{
    /// <summary>补丁下载地址。留空 = 未配置（会提示用户走本地导入）。</summary>
    public const string Url = "https://github.com/LuMKFs/GE-IMG-Tool/releases/download/cloud-patch/GE_IMG_Tool.Cloud.dll";   // secret-scan: allow 公开下载地址

    /// <summary>期望的 SHA-256（大写十六进制）。留空则不校验——不推荐。</summary>
    public const string Sha256 = "45A3679471721D1039EFBCF61A0EB6B851822C3C96ACD5575E9B1277E78AD1F1";

    /// <summary>补丁版本号的展示文本，例如 "1.0.3"。</summary>
    public const string DisplayVersion = "1.0.0";

    /// <summary>是否已经配置了可用的下载地址。</summary>
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Url);
}
