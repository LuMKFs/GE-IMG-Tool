using System.IO;
using System.Text;
using System.Text.Json;

namespace GE_IMG_Tool;

/// <summary>
/// 评论契约的本地缓存。
/// </summary>
/// <remarks>
/// <para>
/// 契约（写评论/读评论的提示词、标签全集、术语表、限额、输出 schema）是"AI 行为规范"的唯一来源，
/// 客户端**不能硬编码**——否则服务端改一个字就要等客户端发版（接入清单第 1 条）。
/// </para>
/// <para>
/// 所以这里只做两件事：把服务端给的契约原样存下来 + 记下它的 etag，
/// 下次带 <c>If-None-Match</c> 去问，未变更就 304（省一次下载，也让"规范变了没有"可判断）。
/// </para>
/// <para>路径是每台机器一份的本地缓存，不是用户数据，坏了直接删掉重新拉即可。</para>
/// </remarks>
public static class CommentCache
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GE_IMG_Tool", "comments");

    private static readonly string ContractPath = Path.Combine(Dir, "contract.json");
    private static readonly string MetaPath = Path.Combine(Dir, "contract.meta.json");

    /// <summary>本地缓存的契约原文；没有则返回 null。</summary>
    public static string? LoadContract()
    {
        try
        {
            return File.Exists(ContractPath) ? File.ReadAllText(ContractPath, Encoding.UTF8) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>本地缓存的 etag（用于 If-None-Match）；没有则返回 null。</summary>
    public static string? LoadEtag()
    {
        try
        {
            if (!File.Exists(MetaPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(MetaPath, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("etag", out var el) ? el.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    public static DateTimeOffset? LoadFetchedAt()
    {
        try
        {
            if (!File.Exists(MetaPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(MetaPath, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("fetched_at", out var el)
                   && DateTimeOffset.TryParse(el.GetString(), out var t) ? t : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 契约里给标签校验用的那份：**以 <c>mock</c> 开头的契约版本不能用来校验**
    /// （接入清单原话）。实测踩过：机器上留着一份假服务端写的 <c>mock-etag-1</c> 契约，
    /// 标签集只有 21 个，拿它去核对"标签在不在固定集里"会把合法标签判成自造。
    /// </summary>
    /// <remarks>契约本身仍然照常存、照常展示（它能说明"联调过"），只是不进校验。</remarks>
    public static string? LoadContractForValidation()
    {
        var json = LoadContract();
        if (json == null) return null;
        var version = ReadContractVersion(json);
        if (version != null && version.StartsWith("mock", StringComparison.OrdinalIgnoreCase))
            return null;
        return json;
    }

    /// <summary>契约版本（<c>contract_version</c>），没有则 null。</summary>
    public static string? ReadContractVersion(string? json = null)
    {
        json ??= LoadContract();
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json!);
            return doc.RootElement.TryGetProperty("contract_version", out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>契约里声明的标签总数（<c>tag_count</c>）；没有就数一遍 tags 里的 slug。</summary>
    public static int? ReadTagCount(string? json = null)
    {
        json ??= LoadContract();
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json!);
            if (doc.RootElement.TryGetProperty("tag_count", out var el)
                && el.ValueKind == JsonValueKind.Number) return el.GetInt32();
        }
        catch { return null; }
        return null;
    }

    /// <summary>当前缓存是不是"假服务端写下的"契约（版本以 mock 开头）。</summary>
    public static bool IsMockContract(string? json = null)
        => ReadContractVersion(json) is { } v && v.StartsWith("mock", StringComparison.OrdinalIgnoreCase);

    /// <summary>存下契约与它的 etag。写失败不影响调用方（缓存只是加速）。</summary>
    public static void Save(string contractJson, string? etag)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(ContractPath, contractJson, new UTF8Encoding(false));
            File.WriteAllText(MetaPath,
                JsonSerializer.Serialize(new
                {
                    etag,
                    fetched_at = DateTimeOffset.Now.ToString("O"),
                    client_version = App.Version,
                }),
                new UTF8Encoding(false));
        }
        catch
        {
            // 缓存写不进去不是错误：下次再拉一次即可
        }
    }

    public static string CacheDir => Dir;

    public static string ContractFilePath => ContractPath;

    // ────────────────────────── 知识库目录的缓存（v2.4.0 起，§12.4） ──────────────────────────

    private static readonly string KbIndexPath = Path.Combine(Dir, "kb_index.json");

    /// <summary>知识库目录的 etag（用于 If-None-Match）；没有则 null。</summary>
    public static string? LoadKbEtag()
    {
        try
        {
            if (!File.Exists(KbIndexPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(KbIndexPath, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("etag", out var el) ? el.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取回缓存的知识库目录原文（304 时用它，省一次下载又不丢条目）。</summary>
    public static string? LoadKbIndexBody()
    {
        try
        {
            if (!File.Exists(KbIndexPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(KbIndexPath, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("body", out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    // ────────────────────────── 最近一次探测的结果（给 info 用） ──────────────────────────

    private static readonly string ProbePath = Path.Combine(Dir, "probe.json");

    /// <summary>
    /// 记下最近一次探测的结果。
    /// </summary>
    /// <remarks>
    /// 为什么要有它：接入清单要求 <c>info --json</c> 里带评论状态（"免得 AI 白跑一步才发现没接上"），
    /// 但 <c>info</c> 是最常被调用的命令，**不该在里面发网络请求**（最坏要等 15 秒超时）。
    /// 所以 info 报"上次已知"，实时状态仍由 <c>comment status</c> 探（它写完会更新这份）。
    /// </remarks>
    public static void SaveProbe(int status, bool reachable, bool featureEnabled)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(ProbePath, JsonSerializer.Serialize(new
            {
                status,
                reachable,
                feature_enabled = featureEnabled,
                at = DateTimeOffset.Now.ToString("O"),
            }), new UTF8Encoding(false));
        }
        catch { /* 记不下来只是信息少一点 */ }
    }

    /// <summary>最近一次探测的结果；没有则 null（表示"从没探过"）。</summary>
    public static (int Status, bool Reachable, bool FeatureEnabled, DateTimeOffset At)? LoadProbe()
    {
        try
        {
            if (!File.Exists(ProbePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(ProbePath, Encoding.UTF8));
            var r = doc.RootElement;
            if (!r.TryGetProperty("at", out var atEl)
                || !DateTimeOffset.TryParse(atEl.GetString(), out var at)) return null;
            return (r.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0,
                    r.TryGetProperty("reachable", out var re) && re.ValueKind == JsonValueKind.True,
                    r.TryGetProperty("feature_enabled", out var fe) && fe.ValueKind == JsonValueKind.True,
                    at);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>存下知识库目录与它的 etag。写失败不影响调用方。</summary>
    public static void SaveKbIndex(string json, string? etag)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            using var doc = JsonDocument.Parse(json);
            var payload = new Dictionary<string, object?> { ["etag"] = etag, ["body"] = json };
            File.WriteAllText(KbIndexPath, JsonSerializer.Serialize(payload), new UTF8Encoding(false));
        }
        catch
        {
            // 同上：缓存只是加速
        }
    }
}
