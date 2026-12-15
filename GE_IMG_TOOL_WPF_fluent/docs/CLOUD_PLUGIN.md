# 云端补丁（插件）协议

本程序的联网能力不在仓库里，而是由 exe 同目录的一个补丁程序集提供。
这份文档写给"要给离线版接回联网功能"的人：你自己、或者想接自建后端的第三方。

---

## 1. 契约在哪

| 内容 | 位置 |
|---|---|
| 接口与 ABI 版本 | [`Services/Cloud/ICloudGateway.cs`](../Services/Cloud/ICloudGateway.cs) |
| 数据形状（DTO） | [`Services/Cloud/CloudContracts.cs`](../Services/Cloud/CloudContracts.cs) |
| 离线实现（参考行为） | [`Services/Cloud/OfflineCloudGateway.cs`](../Services/Cloud/OfflineCloudGateway.cs) |
| 加载器 | [`Services/Cloud/CloudPluginHost.cs`](../Services/Cloud/CloudPluginHost.cs) |

宿主要求补丁实现三个类型之一（或全部）：

```csharp
public interface ICloudPlugin
{
    int ContractVersion { get; }                              // 必须等于 CloudContract.Version
    string Name { get; }                                      // 显示名，会写进日志
    ICloudGateway CreateGateway(CloudHostInfo host);          // 必须非 null
    ICommentGateway? CreateComments(ICloudGateway gateway);   // 不提供评论就返回 null
}
```

## 2. 最小可用的补丁

```csharp
using GE_IMG_Tool;

namespace MyCloud;

public sealed class Entry : ICloudPlugin
{
    public int ContractVersion => CloudContract.Version;
    public string Name => "我的自建后端";

    public ICloudGateway CreateGateway(CloudHostInfo host) => new MyGateway(host);

    public ICommentGateway? CreateComments(ICloudGateway gateway) => null;
}
```

`MyGateway` 实现 `ICloudGateway`。**约定：**

- 永远不要抛异常；失败就返回带 `Error` 的结果对象（离线版用的是 `NO_CLOUD`）。
- `IsAvailable` 返回 `true`（宿主据此显示联网入口）。
- `BaseUrl` 是你自己的地址，宿主不关心它长什么样。
- `GenerateGiaAsync` 返回 `GenerateResult`；成功时填 `GiaDataBase64`，宿主负责落盘。

## 3. 安装与加载

### 3.1 给用户的两条路

1. **首次使用的向导**（只弹一次）：左边「导入云端补丁…」选本地 DLL，右边「以离线模式运行」直接开工。
2. **设置 → 云端**：任何时候都能再导入 / 下载；上面会显示当前状态（已启用 / 已安装未启用 / 未安装）。

导入成功后**不需要重启**：宿主会就地热加载，随后引导设备注册。

### 3.2 补丁放在哪

宿主按下面顺序找（`AppContext.BaseDirectory` 即 exe 目录）：

1. 环境变量 `GEIMG_CLOUD_PLUGIN` 指向的绝对路径（开发期方便）
2. `GE_IMG_Tool.Cloud.dll`
3. `plugins\GE_IMG_Tool.Cloud.dll`
4. `%LOCALAPPDATA%\GE_IMG_Tool\plugins\GE_IMG_Tool.Cloud.dll` ← **导入功能写这里**

第 4 条是"用户自己装"的位置：程序常装在 `Program Files`，写 exe 旁边要管理员权限，
而"导入一个补丁"不该逼人提权。前三个位置优先，适合管理员预装或随包分发。

### 3.3 下载源

「下载官方补丁」的地址与校验值集中在一个文件里：[`Services/Cloud/CloudPatchSource.cs`](../Services/Cloud/CloudPatchSource.cs)

```csharp
public const string Url = "https://…/GE_IMG_Tool.Cloud.dll";
public const string Sha256 = "…";   // Get-FileHash .\GE_IMG_Tool.Cloud.dll -Algorithm SHA256
```

- 留空 = 未配置，按钮会直接告诉用户"去手动下载"；
- 只接受 HTTPS；
- 配了 `Sha256` 就严格比对，不匹配的文件**直接丢弃**，不会落到安装目录；
- 校验通过后仍然要过第 4 节的契约版本检查，双保险。

### 3.4 加载过程

找到后：

- 读取其类型，找第一个**实现了 `ICloudPlugin` 且有无参构造**的类；
- 校验 `ContractVersion == CloudContract.Version`，不等就忽略（不崩）；
- `CreateGateway(host)` 抛异常也会被捕获，降级为离线。

加载结果与失败原因写在：

```
%LOCALAPPDATA%\GE_IMG_Tool\cloud-plugin.log
```

"为什么没联上网"先看这个文件。

## 4. ABI 版本规则

- `CloudContract.Version` 是**唯一**的兼容性依据。
- 任何破坏性改动（加/改/删接口成员、改 DTO 字段含义）都必须 **+1**。
- 加了字段但不改语义，可以不升版本——宿主的 DTO 是宽松的普通类。
- 旧补丁遇到新宿主：版本不等 → 被忽略 → 界面安静地退回离线，不会出现"点一下崩一下"。

## 5. 安全提醒

- 加载外部 DLL 就是执行外部代码。宿主的做法是**只认固定位置 + 单一接口**，
  不是通用的插件市场。
- 补丁里不该放"客户端侧判定"（配额、授权）。那些必须由服务端核，
  否则改一个 `if` 就绕过去了。
- 分发补丁时建议签名；用户可以据此确认自己装的是谁的补丁。

## 6. 单文件发布下的注意事项

宿主用 `PublishSingleFile` 发布，补丁引用宿主程序集里的契约类型时，
宿主程序集已经在默认 `AssemblyLoadContext` 里，解析是正常的。
但补丁**不要**引用宿主以外的第三方依赖（除非把它们一起放在 exe 目录），
单文件包里没有那些文件。
