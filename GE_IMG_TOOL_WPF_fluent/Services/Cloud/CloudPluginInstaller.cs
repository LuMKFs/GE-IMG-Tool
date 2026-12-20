using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace GE_IMG_Tool;

/// <summary>一次补丁安装的结果。</summary>
public sealed class PluginInstallResult
{
    public bool Success { get; init; }

    /// <summary>是否在本次进程里就直接生效了（不需要重启）。</summary>
    public bool HotLoaded { get; init; }

    public string Message { get; init; } = "";

    /// <summary>装到哪儿了（成功时）。</summary>
    public string? InstalledPath { get; init; }
}

/// <summary>
/// 云端补丁的导入 / 下载 / 安装。
///
/// <para>
/// 装到**用户目录**而不是 exe 旁边：程序常装在 Program Files，写入需要管理员权限，
/// 而"导入一个补丁"不该逼人提权。用户目录同时也是加载器的最后一个查找位置。
/// </para>
/// <para>
/// 下载装补丁属于"远程代码执行"，所以：
/// 只允许 HTTPS；<see cref="CloudPatchSource.Sha256"/> 配了就必须匹配，不匹配直接丢弃；
/// 校验通过也只是落到本地目录，是否真的加载由 <see cref="CloudPluginHost"/> 再判一次契约版本。
/// </para>
/// </summary>
public static class CloudPluginInstaller
{
    /// <summary>
    /// 补丁安装目录。优先 <c>%LOCALAPPDATA%\GE_IMG_Tool\plugins</c>（程序装在 Program Files 时 exe 旁写不进）；
    /// **写不进就退到 exe 同目录**——加载器（CloudPluginHost.ResolvePluginPath）第一顺位就找 exe 旁的。
    /// 用实写探针判定，不靠猜权限（本机 %LOCALAPPDATA% 对程序就是不可写的）。
    /// </summary>
    public static string InstallDirectory
    {
        get
        {
            var user = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool", "plugins");
            if (CanWriteDir(user)) return user;
            var exeDir = AppContext.BaseDirectory;
            if (CanWriteDir(exeDir)) return exeDir;
            return user;   // 两处都不行 → 原样返回，让调用点照旧报错
        }
    }

    /// <summary>实写一个探针文件判定目录是否可写（会按需创建目录）。</summary>
    private static bool CanWriteDir(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".geimg-probe-{Guid.NewGuid():N}");
            using (var fs = File.Create(probe)) fs.WriteByte(0);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>已安装补丁的完整路径（不管存在与否）。</summary>
    public static string InstalledPath =>
        Path.Combine(InstallDirectory, CloudContract.PluginFileNames[0]);

    /// <summary>是否已经装了一份（不看有没有被加载）。</summary>
    public static bool IsInstalled => File.Exists(InstalledPath);

    /// <summary>读一下已安装补丁的版本号（读不出来返回 null，不会加载它）。</summary>
    public static string? InstalledVersion
    {
        get
        {
            try
            {
                return File.Exists(InstalledPath)
                    ? AssemblyName.GetAssemblyName(InstalledPath).Version?.ToString()
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 用户在"导入本地补丁"里选了文件之后走这里。
    /// 先做最小校验（是不是托管 DLL），再复制到安装目录，最后尝试热加载。
    /// </summary>
    public static PluginInstallResult ImportFromFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return Fail("找不到补丁文件。");

        if (!string.Equals(Path.GetExtension(sourcePath), ".dll", StringComparison.OrdinalIgnoreCase))
            return Fail("这不是一个 .dll 文件。补丁是一个托管程序集（GE_IMG_Tool.Cloud.dll）。");

        try
        {
            // 只读元数据，不执行任何代码：不是托管程序集会在这里就抛，避免把垃圾文件装进去。
            var name = AssemblyName.GetAssemblyName(sourcePath);
            if (name.Name is null)
                return Fail("这个文件没有程序集名，不是有效的 .NET 程序集。");
        }
        catch (BadImageFormatException)
        {
            return Fail("这个 DLL 不是 .NET 程序集（可能是原生库或已损坏）。");
        }
        catch (Exception ex)
        {
            return Fail($"读取补丁信息失败：{ex.Message}");
        }

        string target;
        try
        {
            Directory.CreateDirectory(InstallDirectory);
            target = InstalledPath;

            // 目标被占用 = 已经有一份正在用；覆盖不了，直接说清楚
            try
            {
                File.Copy(sourcePath, target, overwrite: true);
            }
            catch (IOException)
            {
                return Fail("安装目录里的补丁正在被占用（大概是你已经导入过一次）。\n" +
                            "关掉本程序后再替换，或者直接删除：\n" + target);
            }
            catch (UnauthorizedAccessException)
            {
                return Fail($"没有写入权限（用户目录和 exe 目录都试过）：{InstallDirectory}\n" +
                            "如果程序装在受保护目录，请把补丁放到 exe 同目录，或联系管理员。");
            }
        }
        catch (Exception ex)
        {
            return Fail($"复制补丁失败：{ex.Message}");
        }

        // 复制成功之后再尝试加载：加载失败要如实说出来，而不是"看起来装好了其实没生效"
        var loaded = CloudPluginHost.Reload();
        if (loaded)
        {
            return new PluginInstallResult
            {
                Success = true,
                HotLoaded = true,
                InstalledPath = target,
                Message = $"已启用：{CloudPluginHost.PluginName}",
            };
        }

        var reason = CloudPluginHost.LoadError ?? "补丁没有提供可用的云端实现。";
        return new PluginInstallResult
        {
            Success = false,
            HotLoaded = false,
            InstalledPath = target,
            Message = $"文件已复制，但没能启用。\n原因：{reason}\n\n" +
                      "如果这是旧版本补丁，请换一个与当前程序版本匹配的；" +
                      "确认不了就直接删掉这个文件：\n" + target,
        };
    }

    /// <summary>
    /// 从官方源下载并安装。地址与校验值在 <see cref="CloudPatchSource"/>。
    /// </summary>
    public static async Task<PluginInstallResult> DownloadAndInstallAsync(
        IProgress<double>? progress = null,
        Action<string>? onStage = null,
        CancellationToken cancellation = default)
    {
        if (!CloudPatchSource.IsConfigured)
            return Fail("这个版本没有配置补丁下载地址。\n" +
                        "可以到项目的发布页手动下载 GE_IMG_Tool.Cloud.dll，再用「导入本地补丁」。");

        if (!Uri.TryCreate(CloudPatchSource.Url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("下载地址必须是 HTTPS。");
        }

        // %TEMP% 在部分机器上对程序不可写（本机就是：Access denied）→ 先实写探针挑一个能写的目录。
        var temp = Path.Combine(PickScratchDir(), $"geimg-cloud-{Guid.NewGuid():N}.dll");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"GEIMG/{App.Version}");

            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Fail($"下载失败：HTTP {(int)response.StatusCode}。");

            var total = response.Content.Headers.ContentLength ?? -1;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), cancellation).ConfigureAwait(false);
                    read += n;
                    if (total > 0) progress?.Report((double)read / total);
                }
            }

            onStage?.Invoke("正在校验文件完整性…");
            var hash = await Sha256Async(temp, cancellation).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(CloudPatchSource.Sha256))
            {
                if (!string.Equals(hash, CloudPatchSource.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Fail("下载到的文件校验值不对（可能被篡改或下载不完整），已丢弃。\n" +
                                $"实际：{hash}\n应有：{CloudPatchSource.Sha256}");
            }

            onStage?.Invoke("正在安装补丁…");
            return ImportFromFile(temp);
        }
        catch (OperationCanceledException)
        {
            return Fail("下载已取消。");
        }
        catch (Exception ex)
        {
            return Fail($"下载失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>
    /// 挑一个当前进程真能写的目录来放临时文件。
    /// 本机实测：%TEMP%（= %LOCALAPPDATA%\Temp）对程序不可写，直接写会抛
    /// UnauthorizedAccessException（和 Step3ViewModel 那次是同一个坑）。
    /// 顺序：exe 目录 → %LOCALAPPDATA%\GE_IMG_Tool → %TEMP%，用探针实写验证，不靠猜权限。
    /// </summary>
    private static string PickScratchDir()
    {
        foreach (var dir in new[]
        {
            AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool"),
            Path.GetTempPath(),
        })
        {
            if (CanWriteDir(dir)) return dir;
        }
        return Path.GetTempPath();
    }
    /// <summary>删除已安装的补丁（下次启动回到离线；当前进程已加载的仍在内存里）。</summary>
    public static bool Uninstall(out string message)
    {
        try
        {
            if (!File.Exists(InstalledPath))
            {
                message = "没有安装补丁。";
                return false;
            }

            File.Delete(InstalledPath);
            message = "已删除补丁文件，重启后回到离线版。";
            return true;
        }
        catch (IOException)
        {
            message = "补丁正在被占用（本次进程已加载它）。关掉程序后再删除。";
            return false;
        }
        catch (Exception ex)
        {
            message = $"删除失败：{ex.Message}";
            return false;
        }
    }

    private static PluginInstallResult Fail(string message) => new() { Success = false, Message = message };

    private static async Task<string> Sha256Async(string path, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }
}
