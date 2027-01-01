# GE-IMG Tool

将图片拟合为半透明的圆、椭圆和线条，导出 Lua 脚本或图元数据集，在《原神》千星奇域中重建画面。

**v1.3.3 · Windows x64 · 内置 [LPGS 1.4.0](https://github.com/LuMKFs/LPGS/releases/tag/v1.4.0)**

[国内镜像下载](https://lumkfs.cn/downloads/ge-img-tool/v1.3.3/GE-IMG-Tool-community-v1.3.3-win-x64.zip) · [GitHub 下载](https://github.com/LuMKFs/GE-IMG-Tool/releases/download/v1.3.3/GE-IMG-Tool-community-v1.3.3-win-x64.zip) · [SHA-256](https://github.com/LuMKFs/GE-IMG-Tool/releases/download/v1.3.3/SHA256SUMS.txt) · [使用手册](https://docs.lumkfs.cn/GEIMG-WIKI/README/)

## 快速开始

1. 将 ZIP 解压到新目录，运行 `GE_IMG_Tool.exe`。社区版自带运行时，拟合、预览和 Lua 导出均可离线完成。
2. 新建项目，导入图片，设置目标图元数。带有透明边缘的图片可以切换黑白底检查效果。
3. 拟合完成后，打开「原图对比与误差图」检查细节，再从导出向导选择 Lua 脚本或完整数据集。
4. 在千星奇域中绑定自己项目的图片控件模板和画布。建议先用少量图元确认位置、方向和层级。

**从旧版升级**　无需另装核心。若曾选择外部 DLL，软件会保留该选择。在「设置 → 拓展功能 → 算法核心」中选择「内置实现（默认）」并点击「切换」，可启用随包附带的 1.4.0。

## v1.3.3 更新

| 功能 | 用法 |
| --- | --- |
| 细节搜索与面积抗锯齿 | 在高级参数中选择拟合方式，改善细线、发丝和透明边缘。 |
| 原图对比与误差图 | 拖动分隔线对照画面，按住 Shift 框选区域查看局部得分。 |
| 定额精修 | 在「原始图元」视图中框选重点区域，调配 5%、10% 或 15% 的图元。可预览、采用或撤销，总数不变。 |
| GPSS 导出预览 | 对比细线与紧凑模式。完整数据集提供 `lua_preview.png` 和 `metrics.json` 中的 `lua_perceptual`，用于检查量化影响。 |

可选的 LPIPS Alex 评分需要另行载入本地模型权重。常规评分和热图可直接使用。

[千星沙箱实测记录](GE_IMG_TOOL_WPF_fluent/docs/LPGS_1.4_千星沙箱实测.md)中，3,000 图元的明文和 GPSS 脚本均完成了绘制与重新进入测试。部分图元超出画框，退出时有控件销毁警告。GPSS 压缩脚本中的数据，游戏内控件数量保持不变。

## 云端补丁

生成 GIA 文件、设备注册、配额、设置同步和公告需要云端补丁。在「设置 → 拓展功能 → 云端补丁」中点击「下载官方补丁」，程序会校验 SHA-256 并加载。已有 `GE_IMG_Tool.Cloud.dll` 的用户也可以选择本地导入。

## 命令行与文档

在解压目录打开 PowerShell，查看当前核心并运行自检。

```powershell
.\GE_IMG_Tool.exe --no-gui --json info
.\GE_IMG_Tool.exe --no-gui --json lpgs.selftest
```

- [GPSS 图元流压缩](https://docs.lumkfs.cn/GEIMG-WIKI/GPSS-WIKI/) · [拟 Live2D 实例](https://docs.lumkfs.cn/GEIMG-WIKI/EG-L2D/)
- [桌面端与命令行](GE_IMG_TOOL_WPF_fluent/README.md) · [LPGS 核心与参数](LPGS_Core/README.md) · [质量评估与盲测](LPGS.Quality/README.md)

## 从源码构建

在 Windows 上安装 .NET 10 SDK，从仓库根目录运行以下命令。最后一条命令需要 PowerShell 7。

```powershell
dotnet build GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj -c Release
dotnet run --project LPGS.Tests -c Release
dotnet publish GE_IMG_TOOL_WPF_fluent/GE_IMG_Tool.WPF.csproj -c Release -o out/GE-IMG-Tool
./GE_IMG_TOOL_WPF_fluent/scripts/verify-lpgs.ps1 -Exe ./out/GE-IMG-Tool/GE_IMG_Tool.exe
```

- 主程序通过项目引用编译内置核心。外部核心使用 `LPGS.Abstractions` 契约 v2，只需部署 `LPGS.Core.dll`。可用环境变量 `GEIMG_LPGS_CORE=builtin` 临时指定内置核心。
- 初次使用时会读取旧的 `profile.json`，将新拟合参数另存到 `%LOCALAPPDATA%\GE_IMG_Tool\profile-lpgs14.json`。
- `LPGS_Core/KernelLab` 是独立实验工具，测试图片需自行放入其 `images` 目录。

## 许可与安全

[MIT 许可证](LICENSE) · [安全问题报告方式](SECURITY.md)
