using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using LPGS.Abstractions;

namespace GE_IMG_Tool.Services.Lpgs;

/// <summary>
/// LPGS 核心的加载器：先找插件 DLL，找不到就用编译进来的内置实现。
/// </summary>
/// <remarks>
/// <para><b>为什么用 AssemblyLoadContext 而不是 Assembly.LoadFrom</b>：</para>
/// <list type="bullet">
///   <item>可卸载 —— 换一个版本不需要重启进程（<see cref="Reload"/>）；</item>
///   <item>可隔离 —— 两个版本的 LPGS 可以同时存在，互不覆盖；</item>
///   <item>类型身份可控 —— 契约程序集强制走默认上下文，避免插件自带一份
///         <c>LPGS.Abstractions</c> 导致 <c>IFittingCore</c> 变成两个不同的类型。</item>
/// </list>
/// <para><b>搜索顺序</b>：环境变量 <c>GEIMG_LPGS_PLUGIN</c> →
/// 程序目录 <c>lpgs\</c> → <c>%LOCALAPPDATA%\GE_IMG_Tool\lpgs\</c> → 内置。</para>
/// </remarks>
public static class LpgsCoreHost
{
    public const string EnvVar = "GEIMG_LPGS_PLUGIN";
    const string AbstractionsName = "LPGS.Abstractions";

    static readonly object Gate = new();
    static IFittingCore? _current;
    static string _source = "(未加载)";
    static string? _error;
    static PluginLoadContext? _alc;

    public static IFittingCore Current { get { EnsureLoaded(); return _current!; } }
    public static string Source { get { EnsureLoaded(); return _source; } }
    public static string? LoadError { get { EnsureLoaded(); return _error; } }

    /// <summary>true = 用的是外部插件；false = 内置实现。</summary>
    public static bool HasPlugin => !Source.StartsWith("built-in", StringComparison.Ordinal);

    public static void EnsureLoaded()
    {
        if (_current != null) return;
        lock (Gate)
        {
            if (_current != null) return;
            Load();
        }
    }

    /// <summary>卸掉当前插件并重新加载（换版本用；内置实现不受影响）。</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _current = null;
            try { _alc?.Unload(); } catch { /* 卸载失败不影响后续加载 */ }
            _alc = null;
            Load();
        }
    }

    // ── 用户选择的核（持久化）─────────────────────────────
    // 以前只能靠"把 DLL 丢进 lpgs\ 就自动用第一个"，多份核心共存时无法指定用哪个。
    // 这里记一个偏好文件，Load() 优先按它选。
    const string PreferenceFileName = "lpgs-core.txt";

    static string PreferenceFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GE_IMG_Tool", PreferenceFileName);

    /// <summary>当前偏好的核心：<c>"built-in"</c>、某个 DLL 全路径，或 null（未设置＝自动）。</summary>
    public static string? Preferred
    {
        get
        {
            try
            {
                var p = PreferenceFile;
                return File.Exists(p) ? File.ReadAllText(p).Trim() : null;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// 切换到指定核心并立即生效。<paramref name="pathOrBuiltIn"/> 传 <c>null</c>/<c>"built-in"</c> 表示用内置实现。
    /// </summary>
    public static void SwitchTo(string? pathOrBuiltIn)
    {
        try
        {
            var p = PreferenceFile;
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, string.IsNullOrWhiteSpace(pathOrBuiltIn) ? "built-in" : pathOrBuiltIn!);
        }
        catch { /* 写不进去也不该让切换失败，至少本次内存里换掉 */ }

        Reload();
    }

    /// <summary>可切换的核心清单：第一项永远是内置实现（Path=null）。</summary>
    public static IReadOnlyList<(string Label, string? Path)> AvailableCores()
    {
        var list = new List<(string, string?)> { ("内置实现（默认）", null) };
        foreach (var f in Discover())
            list.Add((Path.GetFileNameWithoutExtension(f), f));
        return list;
    }

    /// <summary>列出所有能发现的候选插件（不加载）。</summary>
    public static IReadOnlyList<string> Discover()
    {
        var list = new List<string>();
        foreach (var dir in SearchDirs())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "LPGS.*.dll"))
            {
                if (Path.GetFileName(f).Equals(AbstractionsName + ".dll", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(f);
            }
        }
        return list;
    }

    /// <summary>
    /// 只探测、不改变当前核心：把 DLL 载进一个临时上下文，读出名字/版本/契约，然后卸载。
    /// 用途：确认"我刚编译的那份到底被认成了什么"。
    /// </summary>
    public static Dictionary<string, object?> Probe(string path)
    {
        var result = new Dictionary<string, object?> { ["path"] = path };
        PluginLoadContext? alc = null;
        try
        {
            alc = new PluginLoadContext(path);
            var asm = alc.LoadFromAssemblyPath(Path.GetFullPath(path));
            var type = asm.GetTypes().FirstOrDefault(t => t.Name == LpgsContract.PluginTypeName);
            if (type == null)
            {
                result["ok"] = false;
                result["error"] = $"没有入口类型 {LpgsContract.PluginTypeName}";
                return result;
            }

            var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Instance);
            if (create == null || type.GetConstructor(Type.EmptyTypes) == null)
            {
                result["ok"] = false;
                result["error"] = "入口类型缺少无参构造或 Create()";
                return result;
            }

            var core = create.Invoke(Activator.CreateInstance(type), null) as IFittingCore;
            if (core == null)
            {
                result["ok"] = false;
                result["error"] = "Create() 没有返回 IFittingCore";
                return result;
            }

            result["ok"] = true;
            result["name"] = core.Name;
            result["version"] = core.Version;
            result["contract"] = core.ContractVersion;
            result["contract_ok"] = core.ContractVersion == LpgsContract.Version;
            return result;
        }
        catch (Exception ex)
        {
            result["ok"] = false;
            result["error"] = ex.GetBaseException().Message;
            return result;
        }
        finally
        {
            try { alc?.Unload(); } catch { }
        }
    }

    static IEnumerable<string> SearchDirs()
    {
        var exeDir = AppContext.BaseDirectory;
        yield return Path.Combine(exeDir, "lpgs");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "GE_IMG_Tool", "lpgs");
    }

    static void Load()
    {
        _error = null;

        // Explicit built-in mode must agree across fitting, diagnostics, and
        // dataset manifests even if a preferred or auto-discovered DLL exists.
        if (LpgsFitBridge.ForceBuiltIn)
        {
            _current = new GE_IMG_Tool.Lpgs.LpgsPlugin().Create();
            _source = "built-in";
            return;
        }

        var explicitPath = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            if (TryLoad(explicitPath, out var why)) return;
            _error = $"环境变量指定的插件加载失败：{why}";
        }
        else if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            _error = $"环境变量 {EnvVar} 指向的文件不存在：{explicitPath}";
        }

        // 用户选过的核优先（可用"内置"强制回到默认，避免插件坏了没法退）
        var pref = Preferred;
        if (!string.IsNullOrWhiteSpace(pref))
        {
            if (pref.Equals("built-in", StringComparison.OrdinalIgnoreCase))
            {
                _current = new GE_IMG_Tool.Lpgs.LpgsPlugin().Create();
                _source = "built-in";
                return;
            }
            if (File.Exists(pref))
            {
                if (TryLoad(pref, out var prefWhy)) return;
                _error = (_error == null ? "" : _error + "；") + $"已选核心加载失败：{prefWhy}";
            }
        }

        foreach (var candidate in Discover())
        {
            if (TryLoad(candidate, out var why)) return;
            _error = (_error == null ? "" : _error + "；") + $"{Path.GetFileName(candidate)}：{why}";
        }

        // 回退：编译进来的内置实现
        _current = new GE_IMG_Tool.Lpgs.LpgsPlugin().Create();
        _source = "built-in";
    }

    static bool TryLoad(string path, out string? why)
    {
        why = null;
        try
        {
            var full = Path.GetFullPath(path);
            var alc = new PluginLoadContext(full);
            var asm = alc.LoadFromAssemblyPath(full);

            var type = asm.GetTypes().FirstOrDefault(t => t.Name == LpgsContract.PluginTypeName);
            if (type == null) { why = $"没有找到入口类型 {LpgsContract.PluginTypeName}"; return false; }
            if (type.GetConstructor(Type.EmptyTypes) == null) { why = "入口类型缺少无参构造函数"; return false; }

            var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Instance);
            if (create == null) { why = "入口类型缺少 Create() 方法"; return false; }

            var plugin = Activator.CreateInstance(type);
            if (create.Invoke(plugin, null) is not IFittingCore core) { why = "Create() 没有返回 IFittingCore"; return false; }

            if (core.ContractVersion != LpgsContract.Version)
            {
                why = $"契约版本不匹配（插件 {core.ContractVersion}，宿主 {LpgsContract.Version}）";
                return false;
            }

            _alc = alc;
            _current = core;
            _source = full;
            return true;
        }
        catch (Exception ex)
        {
            why = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// 插件加载上下文：契约程序集一律交给默认上下文解析，其余从插件所在目录加载。
    /// 这是"类型身份"唯一正确的做法 —— 否则插件里那份 IFittingCore 和宿主这份不是同一个类型。
    /// </summary>
    sealed class PluginLoadContext : AssemblyLoadContext
    {
        readonly string _dir;
        public PluginLoadContext(string pluginPath) : base($"LPGS:{Path.GetFileName(pluginPath)}", isCollectible: true)
            => _dir = Path.GetDirectoryName(pluginPath)!;

        protected override Assembly? Load(AssemblyName name)
        {
            if (string.Equals(name.Name, AbstractionsName, StringComparison.OrdinalIgnoreCase))
                return null;                       // 交给默认上下文

            var candidate = Path.Combine(_dir, name.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
