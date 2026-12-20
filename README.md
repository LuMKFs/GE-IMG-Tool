# GE-IMG Tool

轻量化图像拟合工具（WPF · .NET 10）：把一张参考图拟合成一组半透明图元（圆 / 椭圆 / 直线），
再导出成 Lua 数据集或 GIA 界面控件树，用于在游戏里还原画面。

**本仓库是全离线版。** 联网相关的一切（服务端地址、接口、设备注册、配额、云端生成、AI 评论）
都不在仓库里，因此开源不会泄露任何服务端信息；需要的用户可以用一个私有补丁把原版功能接回来。

---

## 仓库结构

```
.
├─ GE_IMG_TOOL_WPF_fluent/    主程序（WPF，四步向导 + 命令台 CLI）
├─ LPGS_Core/                 拟合算法核心（可编译成可装载 DLL）
│   └─ KernelLab/             核形状实验台（独立小工具，不参与主程序构建）
├─ LPGS.Abstractions/         宿主 ↔ 核心的契约（接口 + DTO + 能力位）
├─ .github/workflows/         CI：冲编译 + 密钥扫描 / 打 tag 出 Release
├─ LICENSE                    MIT（版权声明 + 许可声明保留即可）
└─ SECURITY.md                安全边界与漏洞上报方式
```

> **为什么 app 和核心是同级目录而不是父子？**
> `GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj` 用 `..\LPGS_Core\LPGS.Core.csproj`
> 引用核心。改成子目录要连带改 csproj、`scripts/build-lpgs-core.ps1` 和 CI，
> 所以保持平级，CI 的命令统一带 `GE_IMG_TOOL_WPF_fluent/` 前缀。

---

## 构建

需要 .NET 10 SDK。

```powershell
# 主程序（会连带编 LPGS.Core 与 LPGS.Abstractions）
dotnet build GE_IMG_TOOL_WPF_fluent\GE_IMG_Tool.WPF.csproj -c Release

# 单文件自包含发布（csproj 里已设 PublishSingleFile + SelfContained + win-x64）
dotnet publish GE_IMG_TOOL_WPF_fluent\GE_IMG_Tool.WPF.csproj -c Release -o out
```

只想要算法核心：

```powershell
dotnet build LPGS_Core\LPGS.Core.csproj -c Release
# 产物 LPGS.Core.dll 丢进主程序的 lpgs\ 目录即可被装载，见下
```

---

## 能做什么（开箱即用，全部本地）

- 四步向导：项目 → 对象类型 → 拟合 → 导出
- 图像拟合引擎：软核覆盖、候选搜索、闭式解配色、高精度迭代
- 预览画布：叠加 / 对照、缩放、背景参考图、安全框
- **Lua 脚本 / 数据集导出**（`export dataset` 系列命令）
- 完整命令台：同一个 exe 带参数即进 CLI，适合脚本与 AI 代理调用

## 文档

- Wiki（工具用法、CLI、拟合开关、验收方法）：<https://docs.lumkfs.cn/GEIMG-WIKI/README/>
- 拟 Live2D 式数据的完整实例：<https://docs.lumkfs.cn/GEIMG-WIKI/EG-L2D/>
- **GPSS**（图元流压缩，本项目的自研压缩格式）：<https://docs.lumkfs.cn/GEIMG-WIKI/GPSS-WIKI/>

> 导出的 Lua 数据集里，图元数据默认用 **GPSS v1**（Geometric Primitive Stream Serialization）压缩，
> 体积约为明文紧凑行的 1/4.5、颜色无损；解码器是一段纯算术 Lua，内联在脚本里。
> 图元太少时（约 310 个以下）解码器开销反而更大，导出会自动退回明文。
## 需要补丁的功能（默认不可用，且会给出明确提示）

| 功能 | 为什么不在仓库里 |
|---|---|
| 生成 `.gia` 文件 | GIA 打包是服务端专有环节，客户端没有这段逻辑 |
| 设备注册 / 配额 / 授权 | 身份与服务端绑定 |
| 云端设置同步、公告、AI 评论 / 知识库 | 都属于联网服务 |

离线版遇到这些入口不会静默失败，而是说明原因并指出替代路径（例如改用 Lua 数据集导出）。

### 怎么装补丁（程序内一键，v1.3.1 起；v1.3.2 修了 `%TEMP%` / 用户目录不可写时的回退）

**设置 → 拓展功能 → 云端补丁 → 下载官方补丁**：自动下载 → 校验 SHA-256 → 热装载，不用重启。
（也保留「导入云端补丁…」手动装：把 `GE_IMG_Tool.Cloud.dll` 放到程序目录或 `plugins\` 后重启。）

---

## LPGS 可装载核心

算法核心与宿主之间只靠 `LPGS.Abstractions` 里的契约通信，**换算法 = 换一个 DLL**：

```csharp
public interface IFittingCore
{
    string Name { get; }
    string Version { get; }
    int ContractVersion { get; }        // 必须等于 LpgsContract.Version（当前 2）
    FitCapabilities Capabilities { get; }  // 声明能力位与可调参数
    FitResult Fit(FitRequest request, IProgress<FitProgress>? progress, CancellationToken ct);
}
```

宿主的加载顺序：环境变量 `GEIMG_LPGS_PLUGIN` → 程序目录 `lpgs\` → `%LOCALAPPDATA%\GE_IMG_Tool\lpgs\` → 内置。

### 契约 v2 的两点设计

1. **能力位驱动界面**：`FitCapabilities` 里有 `SupportsRegions` / `SupportsKernelSelection` 等开关，
   宿主按它们决定控件启停。装载一个不声明某能力的核心，对应控件会自动置灰，不会「点了没反应」。
2. **模型自己声明参数控件**：核心在 `Capabilities.Params` 里列出参数（下拉 / 开关 / 数字），
   宿主**动态生成**控件，取值经 `FitSettingsDto.Extra` 原样透传。
   新模型加参数只改核心，宿主机代码一行都不用动。

---

## ⚠️ 仓库里不含测试图片

`LPGS_Core/KernelLab/images/` 被 `.gitignore` 排除。那里的图是第三方作品
（官方立绘、番剧截图等），**不能随源码分发**。

想复现核形状实验，请自备图片放进该目录，文件名与 `KernelLab/Program.cs` 里的注册名对应
（`anime` / `base2` / `card` / `wall`）。同理，主程序的 `artifacts/` 与 `sessions/` 也不入库。

---

## 许可

**MIT**，详见 [`LICENSE`](LICENSE)。

一句话：随便用（包括闭源、商用），保留版权声明与许可声明即可。

> 为什么是 MIT：这套东西的价值在于**别人用得起来**。
> 别家项目（例如把图元转成拟 Live2D 数据的工具链）可以整段引入，只要按 MIT 保留声明——
> 这对原作者是引流，对用户是少一道门槛。

## 安全

见 [`SECURITY.md`](SECURITY.md)。**不要开公开 issue 报漏洞。**
