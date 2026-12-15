# GE-IMG Tool

轻量化图像拟合工具（WPF · .NET 10）。把一张参考图拟合成 GIA 的界面控件树，用于快速搭出还原度较高的界面。

> **本仓库是「全离线版」。** 联网相关的一切（服务端地址、接口、设备注册、配额、云端生成、AI 评论）
> 都不在仓库里，见下面「云端功能」一节。这样开源不会泄露任何服务端信息，
> 而需要的用户可以用一个补丁把原版功能接回来。

---

## 能做什么（开箱即用，全部本地）

- 四步向导：项目 → 对象类型 → 拟合 → 导出
- 图像拟合引擎：形状吸附、误差评估、高精度迭代
- 预览画布：叠加/对照、缩放、背景参考图、安全框
- **Lua 脚本 / 数据集导出**（命令台 `export` 系列命令）
- 完整命令台：同一 exe 带参数即进入 CLI，适合脚本与 AI 代理调用

## 需要补丁的功能（默认不可用，会给出明确提示）

| 功能 | 为什么不在仓库里 |
|---|---|
| 生成 `.gia` 文件 | GIA 打包是服务端专有环节，客户端没有这段逻辑 |
| 设备注册 / 配额 / 授权 | 身份与服务端绑定 |
| 云端设置同步、公告、AI 评论 / 知识库 | 都属于联网服务 |

离线版遇到这些入口时不会静默失败，而是说明原因并指出替代路径（例如改用 Lua 数据集导出）。

## 云端功能：补丁机制

**首次使用**会弹一个向导，两条路一眼看清：左边「导入云端补丁…」选本地 DLL，右边「以离线模式运行」直接开工。
导入成功后不重启就生效，并接着引导设备注册；选择会被记住，以后不再打扰。

宿主启动时会在 **exe 同目录** 查找 `GE_IMG_Tool.Cloud.dll`（或 `plugins\` 子目录），
也会找用户目录 `%LOCALAPPDATA%\GE_IMG_Tool\plugins\`（"导入"功能装到这里，不需要管理员权限）。
找到版本匹配的补丁就启用联网功能，否则安静地保持离线。

- 契约（宿主与补丁之间唯一的 ABI）：[Services/Cloud/ICloudGateway.cs](Services/Cloud/ICloudGateway.cs)
- 离线实现：[Services/Cloud/OfflineCloudGateway.cs](Services/Cloud/OfflineCloudGateway.cs)
- 加载器（只从固定位置加载、校验契约版本、失败即降级）：[Services/Cloud/CloudPluginHost.cs](Services/Cloud/CloudPluginHost.cs)
- 导入 / 下载 / 安装：[Services/Cloud/CloudPluginInstaller.cs](Services/Cloud/CloudPluginInstaller.cs)
- **下载源就一个文件**：[Services/Cloud/CloudPatchSource.cs](Services/Cloud/CloudPatchSource.cs)（填 URL + SHA-256）
- 写一个自己的补丁：[docs/CLOUD_PLUGIN.md](docs/CLOUD_PLUGIN.md)

加载结果写在 `%LOCALAPPDATA%\GE_IMG_Tool\cloud-plugin.log`，排查"为什么没联上网"先看它。

## 构建 / 运行

```powershell
# 需要 .NET 10 SDK
dotnet build GE_IMG_Tool.WPF.csproj -c Debug
.\bin\Debug\net10.0-windows\win-x64\GE_IMG_Tool.exe

# 命令台模式
.\bin\Debug\net10.0-windows\win-x64\GE_IMG_Tool.exe info
```

发布单文件（自包含）：

```powershell
dotnet publish GE_IMG_Tool.WPF.csproj -c Release
```

## 目录结构

```
Views/           窗口与视图（XAML）
ViewModels/      MVVM 视图模型
Controls/        自绘控件（预览画布、Toast）
Services/        拟合引擎、导出、主题、窗口材质
Services/Cloud/  云端契约 + 离线实现 + 补丁加载器（**无地址、无接口路径**）
Themes/          Fluent 主题令牌与控件模板
Cli/             命令台
docs/            设计文档
scripts/         自测脚本
```

## 界面主题

自实现的一套 Fluent 令牌 + 模板（不使用 .NET 的实验性 `Application.ThemeMode`），
深浅色即时切换、跟随系统、强调色可换、可选 Mica 材质（环境不支持时自动退回不透明）。
细节见 [docs/Fluent改造说明.md](docs/Fluent改造说明.md)。

## 许可

**MIT**，全文见仓库根目录的 [`LICENSE`](../LICENSE)。

随便用（含闭源、商用），保留版权声明与许可声明即可。

## 安全

见 [SECURITY.md](SECURITY.md)。仓库里刻意不含任何服务端地址与凭证，
提交前请跑一次 `scripts/check-no-secrets.ps1`。
