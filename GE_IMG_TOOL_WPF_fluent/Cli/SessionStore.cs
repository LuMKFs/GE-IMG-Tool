using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GE_IMG_Tool.Cli;

/// <summary>目标会话已被另一个进程占用。</summary>
internal sealed class SessionLockedException : Exception
{
    public SessionLockedException(string message) : base(message) { }
}

/// <summary>
/// 会话目录的读写。<br/>
/// 目录布局：<c>%LocalAppData%\GE_IMG_Tool\sessions\&lt;名&gt;\</c>，内含
/// <c>session.json</c>（状态）、<c>source.png</c>（规范化源图）、<c>session.lock</c>（占用锁）。
/// </summary>
/// <remarks>
/// 两处刻意与项目其余部分的风格不同：
/// 1. <b>原子写</b>：先写 .tmp 再 Move 覆盖。LocalProfile.Save() 是直接覆盖且整体 catch 吞掉，
///    会话状态不能沿用这种"可能写坏且静默"的做法。
/// 2. <b>不吞锁异常</b>：会话被占用必须让调用方看到（退出码 5），不能静默继续。
/// </remarks>
internal sealed class SessionStore : IDisposable
{
    public const string SessionFileName = "session.json";
    public const string SourceFileName = "source.png";
    private const string LockFileName = "session.lock";

    /// <summary>拟合产物子目录（图元、将来的 attempts / checkpoints）。</summary>
    public const string FittingDirName = "fitting";
    private const string ShapesFileName = "shapes.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>
    /// 图元序列化选项。<see cref="ShapeData"/> 的成员是**公有字段**而不是属性，
    /// 而 System.Text.Json 默认不序列化字段——少了 <c>IncludeFields</c> 会静默得到空数组。
    /// </summary>
    private static readonly JsonSerializerOptions ShapesJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IncludeFields = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private FileStream? _lockHandle;

    public string Root { get; }

    public SessionStore(string? rootOverride)
    {
        Root = string.IsNullOrWhiteSpace(rootOverride)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GE_IMG_Tool", "sessions")
            : Path.GetFullPath(rootOverride);
    }

    public string DirOf(string name) => Path.Combine(Root, SanitizeName(name));

    public string SessionFileOf(string name) => Path.Combine(DirOf(name), SessionFileName);

    public string SourceFileOf(string name) => Path.Combine(DirOf(name), SourceFileName);

    /// <summary>会话名的合法化：只留文件名安全字符，避免路径穿越。</summary>
    public static string SanitizeName(string name)
    {
        var cleaned = new string(name
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c))
            .ToArray())
            .Trim();

        return string.IsNullOrEmpty(cleaned) ? "default" : cleaned;
    }

    /// <summary>
    /// 独占占用会话。同一会话被第二个进程打开时抛 <see cref="SessionLockedException"/>。
    /// </summary>
    /// <remarks>
    /// 不额外做"PID 存活检查"：锁是文件句柄，进程崩溃时操作系统会释放句柄，
    /// 因此不存在需要接管的残留锁。文件里记录的 PID 仅用于报错时告知是谁占着。
    /// </remarks>
    public void AcquireLock(string name)
    {
        var dir = DirOf(name);
        Directory.CreateDirectory(dir);
        var lockPath = Path.Combine(dir, LockFileName);

        try
        {
            _lockHandle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            var holder = TryReadLockHolder(lockPath);
            throw new SessionLockedException(
                $"会话“{name}”正被另一个进程占用{(holder == null ? "" : $"（PID {holder}）")}: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SessionLockedException($"无法锁定会话“{name}”: {ex.Message}");
        }

        try
        {
            _lockHandle.SetLength(0);
            using var writer = new StreamWriter(_lockHandle, leaveOpen: true);
            writer.Write($"pid={Environment.ProcessId}\nat={DateTimeOffset.Now:O}\n");
            writer.Flush();
        }
        catch
        {
            // 写诊断信息失败不影响锁本身的语义
        }
    }

    private static string? TryReadLockHolder(string lockPath)
    {
        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var line = reader.ReadLine();
            return line?.StartsWith("pid=", StringComparison.Ordinal) == true ? line[4..] : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取会话；文件不存在时返回新建的默认会话（created=true）。</summary>
    public CliSession Load(string name, out bool created)
    {
        var path = SessionFileOf(name);
        created = false;

        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<CliSession>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Name = SanitizeName(name);
                    return loaded;
                }
            }
            catch (JsonException ex)
            {
                // 会话文件损坏不能静默重置——那等于悄悄丢掉用户/agent 的工作
                throw new InvalidOperationException(
                    $"会话文件损坏，无法解析: {path}\n{ex.Message}\n" +
                    "如确认可丢弃，请执行 session reset --yes 或删除该目录。", ex);
            }
        }

        created = true;
        var now = DateTimeOffset.Now.ToString("O");
        return new CliSession
        {
            Name = SanitizeName(name),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>原子写入会话状态。</summary>
    public void Save(CliSession session)
    {
        var dir = DirOf(session.Name);
        Directory.CreateDirectory(dir);

        session.UpdatedAt = DateTimeOffset.Now.ToString("O");
        if (string.IsNullOrEmpty(session.CreatedAt)) session.CreatedAt = session.UpdatedAt;

        var finalPath = SessionFileOf(session.Name);
        var tmpPath = finalPath + ".tmp";

        var json = JsonSerializer.Serialize(session, JsonOptions);
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, finalPath, overwrite: true);
    }

    /// <summary>列出已有的会话名（按目录名）。</summary>
    public IEnumerable<string> ListNames()
    {
        if (!Directory.Exists(Root)) yield break;

        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (File.Exists(Path.Combine(dir, SessionFileName)))
                yield return Path.GetFileName(dir);
        }
    }

    /// <summary>删除会话目录（含源图与锁文件）。</summary>
    public bool Delete(string name)
    {
        var dir = DirOf(name);
        if (!Directory.Exists(dir)) return false;

        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"删除会话目录失败（可能仍被占用）: {ex.Message}", ex);
        }
    }

    /// <summary>是否有可用的源图文件。</summary>
    public bool SourceFileExists(CliSession session)
        => session.SourceImage != null && File.Exists(SourceFileOf(session.Name));

    public string FittingDirOf(string name) => Path.Combine(DirOf(name), FittingDirName);

    public string ShapesFileOf(string name) => Path.Combine(FittingDirOf(name), ShapesFileName);

    /// <summary>
    /// 保存图元序列。这是跨命令传递拟合成果的唯一载体（引擎随进程消失），
    /// 供 fit resume / 撤销快照 / 数据集导出复用。
    /// </summary>
    public void SaveShapes(string name, IReadOnlyList<ShapeData> shapes)
    {
        var dir = FittingDirOf(name);
        Directory.CreateDirectory(dir);

        var finalPath = ShapesFileOf(name);
        var tmpPath = finalPath + ".tmp";

        File.WriteAllText(tmpPath, JsonSerializer.Serialize(shapes, ShapesJsonOptions));
        File.Move(tmpPath, finalPath, overwrite: true);
    }

    /// <summary>读取图元序列；不存在或无内容时返回空列表。</summary>
    public List<ShapeData> LoadShapes(string name)
    {
        var path = ShapesFileOf(name);
        if (!File.Exists(path)) return new List<ShapeData>();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<ShapeData>>(json, ShapesJsonOptions) ?? new List<ShapeData>();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"图元文件损坏，无法解析: {path}\n{ex.Message}\n" +
                "如确认可丢弃，请执行 fit clear 或 session reset --yes。", ex);
        }
    }

    /// <summary>删除图元文件（清空拟合成果）。</summary>
    public void ClearShapes(string name)
    {
        var path = ShapesFileOf(name);
        if (File.Exists(path)) File.Delete(path);
    }

    public void Dispose()
    {
        _lockHandle?.Dispose();
        _lockHandle = null;
    }
}
