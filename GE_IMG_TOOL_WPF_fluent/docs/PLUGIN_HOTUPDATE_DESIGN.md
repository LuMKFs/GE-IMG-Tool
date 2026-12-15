# GE-IMG Tool 插件架构热更新方案

## 1. 目标

在不重启应用的前提下，动态加载/卸载/更新功能模块（插件），实现：
- 拟合算法热更新（无需重启即可切换算法版本）
- UI 面板热更新（新增/替换步骤页面）
- API 客户端热更新（适配服务端协议变更）
- 主题/样式即时切换（已通过 DynamicResource 实现）

## 2. 技术基础

### .NET 8 AssemblyLoadContext (ALC)

.NET 8 的 `AssemblyLoadContext` 支持程序集的隔离加载和卸载：
- 每个 plugin 加载到独立的 `CollectibleAssemblyLoadContext` 中
- 卸载时调用 `ALC.Unload()`，GC 回收后程序集完全释放
- 文件不会被锁定（先读入内存再加载）

```csharp
// 核心加载逻辑
public class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath) : base(isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // 尝试解析插件依赖
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path != null ? LoadFromAssemblyPath(path) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
    }
}
```

## 3. 架构设计

### 3.1 整体架构

```
GE_IMG_Tool (宿主)
├── GE_IMG_Tool.Contracts (接口层, 稳定不变)
│   ├── IFittingEngine
│   ├── IApiClient
│   ├── IStepView
│   └── IPlugin
│
├── GE_IMG_Tool.Core (宿主核心)
│   ├── PluginManager
│   ├── PluginHost
│   └── EventBus
│
├── Plugins/ (插件目录)
│   ├── FittingEngine.Plugin.dll
│   ├── GiaApi.Plugin.dll
│   └── CustomView.Plugin.dll
│
└── GE_IMG_Tool.WPF (UI 层)
    ├── MainWindow (宿主 UI)
    └── ViewManager (动态加载视图)
```

### 3.2 插件接口定义

所有插件实现统一接口，宿主只依赖接口不依赖实现：

```csharp
namespace GE_IMG_Tool.Contracts;

/// <summary>插件元数据</summary>
public record PluginManifest(
    string Id,              // 唯一标识，如 "fitting-engine"
    string Name,            // 显示名称
    string Version,         // 语义化版本
    string EntryPoint,     // 实现类全名
    string[]? DependsOn     // 依赖的其他插件Id
);

/// <summary>插件生命周期接口</summary>
public interface IPlugin
{
    PluginManifest Manifest { get; }
    Task InitializeAsync(IPluginHost host);
    Task StartAsync();
    Task StopAsync();
}

/// <summary>插件宿主上下文</summary>
public interface IPluginHost
{
    T? GetService<T>();
    void RegisterService<T>(T service);
    void PublishEvent<T>(T @event);
    IDisposable SubscribeEvent<T>(Action<T> handler);
}
```

### 3.3 核心插件接口

```csharp
/// <summary>拟合引擎插件接口</summary>
public interface IFittingEnginePlugin : IPlugin
{
    IFittingEngine CreateEngine();
}

public interface IFittingEngine : IDisposable
{
    event Action<Bitmap?, int, double, double, int>? OnProgress;
    event Action? OnCompleted;
    void LoadImage(string path);
    void Start();
    void Pause();
    void Resume();
    void OptimizeExisting(double ratio, bool roiOnly);
    List<ShapeData> ExportShapes();
}

/// <summary>API 客户端插件接口</summary>
public interface IApiClientPlugin : IPlugin
{
    IApiClient CreateClient(string baseUrl);
}

/// <summary>步骤视图插件接口</summary>
public interface IStepViewPlugin : IPlugin
{
    FrameworkElement CreateView();
    object CreateViewModel(SharedState state);
    int StepIndex { get; }
}
```

## 4. 插件管理器

```csharp
public class PluginManager : IDisposable
{
    private readonly Dictionary<string, PluginEntry> _plugins = new();
    private readonly string _pluginDir;

    public PluginManager(string pluginDir)
    {
        _pluginDir = pluginDir;
        Directory.CreateDirectory(pluginDir);
    }

    /// <summary>扫描并加载所有插件</summary>
    public async Task LoadAllAsync(IPluginHost host)
    {
        foreach (var dll in Directory.GetFiles(_pluginDir, "*.dll"))
        {
            await TryLoadPlugin(dll, host);
        }
    }

    /// <summary>热加载单个插件（替换已有同Id插件）</summary>
    public async Task<bool> HotSwapAsync(string pluginPath, IPluginHost host)
    {
        // 1. 读取新插件的 Manifest
        var manifest = ReadManifest(pluginPath);
        if (manifest == null) return false;

        // 2. 如果已存在同Id插件，先卸载
        if (_plugins.TryGetValue(manifest.Id, out var oldEntry))
        {
            await oldEntry.Plugin.StopAsync();
            oldEntry.Context.Unload();
            _plugins.Remove(manifest.Id);
            // 等待 GC 回收
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // 3. 加载新插件
        return await TryLoadPlugin(pluginPath, host, manifest);
    }

    private async Task<bool> TryLoadPlugin(string path, IPluginHost host, PluginManifest? manifest = null)
    {
        try
        {
            // 读入内存避免文件锁
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var alc = new PluginLoadContext(path);
            var asm = alc.LoadFromStream(ms);

            manifest ??= ReadManifest(asm);
            if (manifest == null) return false;

            var type = asm.GetType(manifest.EntryPoint);
            if (type == null) return false;

            var plugin = (IPlugin)Activator.CreateInstance(type)!;
            await plugin.InitializeAsync(host);
            await plugin.StartAsync();

            _plugins[manifest.Id] = new PluginEntry(plugin, alc, manifest);
            return true;
        }
        catch (Exception ex)
        {
            // 记录日志
            return false;
        }
    }
}

record PluginEntry(IPlugin Plugin, PluginLoadContext Context, PluginManifest Manifest);
```

## 5. 热更新流程

```
用户操作                        系统行为
────────                        ────────
1. 下载新插件DLL到              2. PluginManager 监听 Plugins/ 目录变化
   Plugins/update/              FileSystemWatcher 检测到新文件
                                ↓
3. 确认更新                      4. 调用 HotSwapAsync()
                                ↓
                                5. 停止旧插件 (StopAsync)
                                ↓
                                6. 卸载旧 ALC (Unload)
                                ↓
                                7. GC 回收
                                ↓
                                8. 加载新 DLL (新 ALC)
                                ↓
                                9. 初始化新插件 (InitializeAsync)
                                ↓
                                10. 启动新插件 (StartAsync)
                                ↓
                                11. 发布 PluginUpdated 事件
                                ↓
                                12. UI 层订阅事件，刷新视图
```

## 6. 热更新触发方式

### 6.1 文件监视自动触发
```csharp
var watcher = new FileSystemWatcher(_pluginDir, "*.dll")
{
    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
    EnableRaisingEvents = true,
};
watcher.Created += async (s, e) =>
{
    // 等待文件写入完成
    await Task.Delay(500);
    await _pluginManager.HotSwapAsync(e.FullPath, _host);
};
```

### 6.2 手动触发（通过设置界面）
```csharp
// SettingsViewModel 中
[RelayCommand]
private async Task CheckPluginUpdates()
{
    // 从服务器查询插件版本
    var updates = await _api.CheckPluginVersionsAsync();
    foreach (var update in updates)
    {
        var path = await _api.DownloadPluginAsync(update.Url);
        await _pluginManager.HotSwapAsync(path, _host);
    }
}
```

## 7. 迁移路径（分阶段实施）

### 阶段一：接口抽取（不影响现有功能）
1. 创建 `GE_IMG_Tool.Contracts` 项目
2. 从 `FittingEngine` 提取 `IFittingEngine` 接口
3. 从 `GiaApiClient` 提取 `IApiClient` 接口
4. 现有代码实现这些接口，编译方式不变

### 阶段二：插件管理器（基础设施）
1. 创建 `PluginManager` 和 `PluginHost`
2. 实现插件加载/卸载逻辑
3. 将现有 FittingEngine 编译为独立 DLL 插件
4. 宿主通过 PluginManager 加载引擎

### 阶段三：热更新（核心功能）
1. 实现 `HotSwapAsync` 完整流程
2. 添加 FileSystemWatcher 自动检测
3. 添加服务器插件版本检查
4. UI 层订阅 `PluginUpdated` 事件刷新

### 阶段四：UI 插件化（可选）
1. 将 Step1-4 视图拆分为独立插件
2. 支持第三方开发自定义视图插件
3. 支持动态添加/移除步骤

## 8. 风险与对策

| 风险 | 影响 | 对策 |
|------|------|------|
| ALC 卸载不完全 | 内存泄漏 | 使用 WeakReference 监控，定期 GC |
| 插件依赖冲突 | 加载失败 | 隔离 ALC，每个插件独立依赖解析 |
| 插件异常崩溃 | 宿主崩溃 | 插件调用加 try-catch，异常隔离 |
| 热更新时状态丢失 | 用户数据丢失 | 热更新前序列化状态，加载后恢复 |
| 文件锁 | 无法替换 DLL | 内存加载 (ReadAllBytes + LoadFromStream) |

## 9. 当前项目适用性评估

| 模块 | 热更新价值 | 实施难度 | 建议 |
|------|-----------|---------|------|
| FittingEngine | 高（算法迭代频繁） | 中 | 优先实施 |
| GiaApiClient | 中（API 协议变更） | 低 | 第二步实施 |
| StepView | 低（UI 变更少） | 高 | 暂不实施 |
| 主题/样式 | 已实现 | - | DynamicResource 已满足 |
