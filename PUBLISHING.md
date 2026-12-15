# 开源发布手册 / 变更记录

> 这份文件是**给未来的自己看的**。最容易被忘掉的是第 1 节那个布局约束，
> 忘了它 CI 就会莫名其妙地挂。

改造日期：2026-11-07
来源：从抢救仓库 `E:\GIA_proj` 里挑出该公开的部分，另建本目录

---

## 1. 为什么仓库根必须是「父目录」

**三条独立证据**（任何一条改了都要同步另外两条）：

```
① GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj
     <ProjectReference Include="..\LPGS_Core\LPGS.Core.csproj" />
     <ProjectReference Include="..\LPGS.Abstractions\LPGS.Abstractions.csproj" />

② GE_IMG_TOOL_WPF_fluent/scripts/build-lpgs-core.ps1
     $repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent   # scripts\ -> app\ -> repo root
     $app  = $repo\GE_IMG_TOOL_WPF_fluent

③ GE_IMG_TOOL_WPF_cloud/GE_IMG_Tool.Cloud.csproj（私有仓库）
     <ProjectReference Include="..\GE_IMG_TOOL_WPF_fluent\GE_IMG_Tool.WPF.csproj">
```

所以：

```
<仓库根>/
├─ GE_IMG_TOOL_WPF_fluent/    ← 主程序
├─ LPGS_Core/                 ← 核心
└─ LPGS.Abstractions/         ← 契约
```

**连带后果**：`.github/workflows/` 必须放在**仓库根**，且每条命令都要带
`GE_IMG_TOOL_WPF_fluent/` 前缀。放在 app 目录里 GitHub 根本不会执行。

---

## 2. 这次改了什么（对照表）

| # | 项目 | 改之前 | 改之后 |
|---|---|---|---|
| 1 | `build.yml` 位置 | `GE_IMG_TOOL_WPF_fluent/.github/workflows/` | **仓库根 `.github/workflows/`** |
| 2 | `build.yml` 命令 | `dotnet build GE_IMG_Tool.WPF.csproj` | `dotnet build GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj` |
| 3 | `build.yml` 密钥扫描 | `./scripts/check-no-secrets.ps1` | `./GE_IMG_TOOL_WPF_fluent/scripts/check-no-secrets.ps1` |
| 4 | `build.yml` 新增 | — | 多一步 `dotnet build LPGS_Core/LPGS.Core.csproj` |
| 5 | `release.yml` 位置 | 同上 | **仓库根 `.github/workflows/`** |
| 6 | `release.yml` publish | `dotnet publish GE_IMG_Tool.WPF.csproj` | `dotnet publish GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj` |
| 7 | `release.yml` 打包 | `Compress-Archive out\*` | 排除 `*.pdb`（PDB 含本地源码绝对路径） |
| 8 | `.gitignore` | 只在 app 目录、不排除测试图 | **根目录新建**，排除 bin/obj/**/*.exe/**/*.dll/**/*.zip + `LPGS_Core/KernelLab/images/` |
| 9 | `LICENSE` | 在 app 目录 | **挪到根**（GitHub 只认根） |
| 10 | `SECURITY.md` | 在 app 目录 | **挪到根** |
| 11 | `README.md` | 只有 app 的（讲主程序） | **根新建总览**，讲整体布局 + 如何构建 + 契约 v2 |
| 12 | 测试图片 | `KernelLab/images/` 116 MB 会入库 | **整目录不入库**，README 里写明"请自备" |
| 13 | `.bak` 文件 | `SettingsViewModel.cs.bak`、`SettingsDialog.xaml.bak` | 已删 |
| 14 | 运行期数据 | `sessions/`(6.7MB)、`artifacts/` | 不入库 |

体积：**300+ MB → 3.34 MB / 180 文件**。

---

## 3. 三件待你决定的事（我没法替你定）

| 项 | 现状 | 怎么办 |
|---|---|---|
| **许可证** | ✅ **已选定 MIT**（2026-11）；`LICENSE` 已是 MIT 正文，根 README 与 app README 的「许可」节已同步 | 无需再动 |
| **安全邮箱** | `SECURITY.md` 里是 `<在这里填你的安全邮箱>` | 填真实邮箱；或改成「用 GitHub Security → Report a vulnerability」并删掉邮件那行 |
| **公开仓库名** | 私有仓库的 `official-release.yml` 里 `PUBLIC_REPO: your-name/GE-IMG-Tool` 是占位符 | 改成真实的 `owner/repo`；同时要配 `SOURCE_TOKEN` secret |

---

## 4. 怎么发布

```powershell
cd E:\GIA_publish

git init
git add -A
git commit -m "初始提交：GE-IMG Tool 社区版（离线）+ LPGS 可加载核心（契约 v2）"

git remote add origin https://github.com/<你>/<仓库名>.git
git branch -M main
git push -u origin main
```

出 Release：

```powershell
git tag v1.3.0        # 与 csproj 的 <Version>1.3.0</Version> 对齐
git push origin v1.3.0
```

标签一推，`release.yml` 会产出 `GE-IMG-Tool-community-v1.3.0-win-x64.zip` + `SHA256SUMS.txt`。

> 官方版（含云端补丁）由**私有仓库** `GE_IMG_TOOL_WPF_cloud` 的 `official-release.yml` 产出，
> 它会把资产上传到公开仓库的 Release。那边要配 `PUBLIC_REPO` 和 `SOURCE_TOKEN`。

---

## 5. 本次已验证（不是猜的）

在 `E:\GIA_publish` 里实跑过：

| 命令 | 结果 |
|---|---|
| `dotnet build LPGS_Core/LPGS.Core.csproj -c Release` | **0 错误**（4.6 s） |
| `dotnet build GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj -c Release` | **0 错误** |
| `scripts/check-no-secrets.ps1` | **「干净：没有发现服务端地址、接口路径或凭证」** |
| `dotnet publish ... -c Release -o out` | **成功**，产出 `GE_IMG_Tool.exe` **75.2 MB** 单文件（自包含 win-x64） |
| `Compress-Archive`（排除 pdb） | **7 个文件 / 69.8 MB** |

`KernelLab.csproj` 不引用 `images/`，所以去掉图片不影响编译（已验证）。

---

## 6. 易忘点清单（踩过的坑）

1. **仓库根必须是父目录** —— 见第 1 节。忘了这条，CI 报的是「找不到 LPGS.Core.csproj」，很容易误判成路径写错。
2. **`.github/workflows/` 只认仓库根** —— 放在子目录里 silent no-op，界面上什么都不会发生。
3. **测试图有版权** —— 米哈游官方立绘、番剧截图都不能提交，且体积 116 MB。
4. **`%LOCALAPPDATA%` 在这台机器上写不进去** —— 本机做任何工具链（npm 缓存、会话目录）都要指到 E: 盘。
5. **`check-no-secrets.ps1` 只扫明文** —— 它扫不出已经提交进历史的东西。所以**第一次 commit 之前**就该跑。
6. **PDB 会泄露本地路径** —— 公开 release 里不要带 `*.pdb`。
7. **PowerShell 脚本必须存成 UTF-8 **带 BOM**** —— 否则 `powershell -File` 按 GBK 读，中文字符串和路径全乱（本机踩过一次，建出了 `E:\鍗冩槦娴嬭瘯` 这种乱码目录）。

---

## 7. 本目录从哪来 / 怎么重新生成

来源是抢救仓库 `E:\GIA_proj`（那块坏盘的数据）。重新生成：

```powershell
$src='E:\GIA_proj'; $dst='E:\GIA_publish'

robocopy "$src\GE_IMG_TOOL_WPF_fluent" "$dst\GE_IMG_TOOL_WPF_fluent" /E `
  /XD bin obj sessions artifacts .github /XF build.log
robocopy "$src\LPGS_Core" "$dst\LPGS_Core" /E `
  /XD bin obj "$src\LPGS_Core\KernelLab\images"
robocopy "$src\LPGS.Abstractions" "$dst\LPGS.Abstractions" /E /XD bin obj
```

然后手工补：根 `.gitignore` / `README.md` / `.gitattributes`，把 `LICENSE`、`SECURITY.md`
从 app 目录挪到根，`.github/workflows/` 按第 2 节改路径。

**注意**：`E:\GIA_proj` 里还有 `GE_IMG_TOOL_WPF_cloud`（私有补丁）、`_disk_recovered`、
`验收截图`、`故障报告` 等**不该公开**的内容，不要整目录推上去。

---

## 8. 第二次同步（2026-11，本次）

第一次建树之后又做了一轮功能改动，这次把源码同步过来，并把许可证定下来。

### 8.1 同步的代码

新增 3 个文件、更新 15 个文件。主要变化：

| 模块 | 改了什么 |
|---|---|
| `Services/LuaPackWriter.cs` | 新增内联启用判据 `ShouldUseInline()`（净节省 ≥ 2048 字符且 ≥ 明文×15%）、`InlineCrossoverShapes()` |
| `Services/LuaGenerator.cs` | 图元太少时**自动退回明文**，并在脚本头注明；`BuildRootReadme()` 生成输出根目录的 README.txt |
| `Services/DatasetExporter.cs` | 新增 `LuaFileName` / `ExportFullDataset`；只出 Lua 的分支；manifest 增 `algorithm` / `algorithm_version` |
| `res/geimg_pack.lua` | **解码器改流式读**（按行惰性解码），修宿主 `table.concat result too large`；`D:byte()` 走 reader |
| `res/lua_template.lua` | `blob = BLOB`（传表，不再 `table.concat`） |
| `Services/GpssBrand.cs`（新） | 品牌单一来源：名称/全称/中文名/徽标/标语/文档站 URL |
| `Views/ExportWizardDialog.xaml(.cs)`（新） | 三步导出向导：选类型 → GIA / Lua 设置；压缩用两个大按钮 + 对齐条形对比；教程入口固定在底栏 |
| `Views/Step4View.xaml` | 极简化：只留「缩放滑块 + 进行输出设置」 |
| `ViewModels/Step4ViewModel.cs` | 接向导、`PackAdvice` 建议文案、条形图分段、`FixedCircleAssetId = 100002` |
| `ViewModels/MainViewModel.cs` + `Views/MainWindow.xaml` | 导出页按步骤变宽（52:48），其余 35:65 |
| `Views/SettingsDialog.xaml(.cs)` | GPSS 卡片重写（品牌样式）+ 「打开 GPSS 文档站」按钮 |
| `Themes/Fluent/Tokens.Dark.xaml` | `AccentSubtle*` 系列统一到 `#5AA9FF` |
| `ViewModels/Step3ViewModel.cs` | 透明底默认开「黑色拟合 / 边缘感知」；新增 `PickWritableDir()`；预览克隆重试 |
| `App.xaml.cs` | 全局异常落盘 `crash.log`（`DispatcherUnhandledException` / `AppDomain` / `TaskScheduler`） |
| `Services/LocalProfile.cs` | `LuaCircleAssetId` 默认 `100002` |

### 8.2 许可证定案

| 项 | 状态 |
|---|---|
| `LICENSE` | 占位稿 → **MIT 正文**（Copyright (c) 2026 LumKFs） |
| 根 `README.md` 的「许可」节 | 改为 MIT，并补了一段选它的理由 |
| app `README.md` 的「许可」节 | 同步为 MIT |
| 结构图里那行「许可证尚未选定」 | 改成 MIT |

**为什么选 MIT**：决策点是有人来问授权（`savormundane/miliastra-wonderland-plugin`，GPL-3.0-only，用了 GEIMG 的图元链路并主动来问）。
给 MIT 可以让对方直接引入、不用改许可证；代价是允许闭源商用、且已发布版本不可撤回。

### 8.3 新增的文档入口

根 README 加了「文档」一节，指向三处线上 wiki：

- 工具用法 <https://docs.lumkfs.cn/GEIMG-WIKI/README/>
- 拟 Live2D 实例 <https://docs.lumkfs.cn/GEIMG-WIKI/EG-L2D/>
- GPSS 算法 <https://docs.lumkfs.cn/GEIMG-WIKI/GPSS-WIKI/>

### 8.4 仍然待办

| 项 | 位置 |
|---|---|
| 安全邮箱占位 | `SECURITY.md` |
| `PUBLIC_REPO` 占位 | 私有仓库 `official-release.yml` |
| 首次 `git init` + `push` + 打 `v1.3.0` tag | 由你来做 |