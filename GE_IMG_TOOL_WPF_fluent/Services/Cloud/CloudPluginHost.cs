using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace GE_IMG_Tool;

// ============================================================================
//  云端补丁加载器
// ============================================================================
//
//  规则（刻意做得很窄，避免"任意 DLL 加载器"这种后门既视感）：
//    · 只从固定位置找：exe 同目录的 GE_IMG_Tool.Cloud.dll，或 plugins\ 子目录；
//      开发期可用环境变量 GEIMG_CLOUD_PLUGIN 指定绝对路径；
//    · 只认实现了 ICloudPlugin 的类型，且 ContractVersion 必须等于 CloudContract.Version；
//    · 加载/构造失败一律降级为离线，把原因写进日志与 LoadError，绝不半路抛异常；
//    · 不扫描其它目录、不按名字模糊匹配、不反射调用任意方法。
//
//  为什么需要它：开源仓库里不能有服务端地址与接口细节，但原版功能又要能回来，
//  所以把"联网实现"整体挪进补丁，宿主只保留这条缝。
// ============================================================================

internal static class CloudPluginHost
{
    private static bool _loaded;
    private static string? _loadError;
    private static string _pluginName = "";
    private static ICloudGateway _gateway = new OfflineCloudGateway();
    private static ICommentGateway _comments = new OfflineCommentGateway();

    /// <summary>当前生效的云端网关（永远是可用对象，绝不返回 null）。</summary>
    public static ICloudGateway Gateway => _gateway;

    /// <summary>当前生效的评论网关。</summary>
    public static ICommentGateway Comments => _comments;

    /// <summary>已加载补丁的显示名；离线为空串。</summary>
    public static string PluginName => _pluginName;

    /// <summary>加载失败的原因（给设置页"为什么没联网"用）。</summary>
    public static string? LoadError => _loadError;

    /// <summary>是否成功加载了补丁。</summary>
    public static bool HasPlugin => _gateway is not OfflineCloudGateway;

    /// <summary>补丁成功加载时触发（首次向导里热加载之后，界面要据此解除"离线"状态）。</summary>
    public static event Action? PluginLoaded;

    /// <summary>
    /// 重新查找并加载补丁（"首次使用"里导入补丁之后用，不需要重启进程）。
    ///
    /// 已经成功加载过补丁时直接返回，避免把同一份程序集重复加载进默认 ALC
    /// —— 那样类型会变成两份，`is ICloudGateway` 之类的判断会莫名其妙地失败。
    /// </summary>
    public static bool Reload()
    {
        if (HasPlugin) return true;

        _loaded = false;
        _loadError = null;
        LoadOnce();
        return HasPlugin;
    }

    /// <summary>幂等；可以在 App 启动时、也可以在任何一次取 Api 之前调用。</summary>
    public static void LoadOnce()
    {
        if (_loaded) return;
        _loaded = true;

        var path = ResolvePluginPath();
        if (path is null)
        {
            Log("未找到云端补丁，使用离线实现。");
            return;
        }

        try
        {
            var assembly = Assembly.LoadFrom(path);

            ICloudPlugin? entry = null;
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract || !type.IsClass) continue;
                if (!typeof(ICloudPlugin).IsAssignableFrom(type)) continue;
                if (type.GetConstructor(Type.EmptyTypes) is null) continue;

                entry = (ICloudPlugin?)Activator.CreateInstance(type);
                if (entry is not null) break;
            }

            if (entry is null)
            {
                _loadError = "补丁里没有可用的 ICloudPlugin 实现。";
                Log(_loadError);
                return;
            }

            if (entry.ContractVersion != CloudContract.Version)
            {
                _loadError = $"补丁契约版本 {entry.ContractVersion} 与本程序 {CloudContract.Version} 不匹配，已忽略。";
                Log(_loadError);
                return;
            }

            var host = new CloudHostInfo
            {
                AppVersion = App.Version,
                BaseDirectory = AppContext.BaseDirectory,
                ConfigDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool"),
                Is64Bit = Environment.Is64BitProcess,
            };

            var gateway = entry.CreateGateway(host);
            if (gateway is null)
            {
                _loadError = "补丁没有返回云端网关。";
                Log(_loadError);
                return;
            }

            _gateway = gateway;
            _pluginName = entry.Name;

            var comments = entry.CreateComments(gateway);
            if (comments is not null) _comments = comments;

            Log($"已加载云端补丁：{entry.Name}（契约 v{entry.ContractVersion}，{path}）");

            try { PluginLoaded?.Invoke(); } catch { }
        }
        catch (ReflectionTypeLoadException ex)
        {
            _loadError = "补丁类型加载失败：" + string.Join("; ", ex.LoaderExceptions
                .Where(e => e is not null).Select(e => e!.Message).Distinct());
            Log(_loadError);
        }
        catch (Exception ex)
        {
            _loadError = $"补丁加载失败：{ex.GetType().Name}: {ex.Message}";
            Log(_loadError);
        }
    }

    /// <summary>只在固定位置找补丁，不做目录扫描。</summary>
    /// <remarks>
    /// 顺序是有意的：env 覆盖（开发）→ 安装目录（管理员装的 / 随包发的，优先）
    /// → 安装目录的 plugins 子目录 → 用户目录（"首次使用"里导入的，不需要管理员权限）。
    /// </remarks>
    private static string? ResolvePluginPath()
    {
        try
        {
            var overridePath = Environment.GetEnvironmentVariable("GEIMG_CLOUD_PLUGIN");
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
                return Path.GetFullPath(overridePath);

            foreach (var name in CloudContract.PluginFileNames)
            {
                var candidate = Path.Combine(AppContext.BaseDirectory, name);
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                    return Path.GetFullPath(candidate);
            }

            // 用户目录：程序装在 Program Files 时 exe 旁边写不进去，
            // 所以"导入补丁"落到这里，不需要管理员权限。
            var userPlugin = Path.Combine(CloudPluginInstaller.InstallDirectory, CloudContract.PluginFileNames[0]);
            if (File.Exists(userPlugin) && new FileInfo(userPlugin).Length > 0)
                return Path.GetFullPath(userPlugin);
        }
        catch
        {
            // 路径解析失败就当作没有补丁
        }

        return null;
    }

    /// <summary>把加载结果写到 %LOCALAPPDATA%\GE_IMG_Tool\cloud-plugin.log（静默失败）。</summary>
    private static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "cloud-plugin.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进去不影响功能
        }
    }
}
