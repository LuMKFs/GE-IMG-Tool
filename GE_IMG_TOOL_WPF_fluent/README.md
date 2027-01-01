# GE-IMG Tool 桌面端

Windows x64 桌面程序使用 WPF 和 .NET 10。v1.3.3 内置 LPGS 1.4.0，支持本地图像拟合、原图对比、定额精修和 Lua 数据集导出。

[下载与升级](../README.md#快速开始) · [核心参数](../LPGS_Core/README.md) · [命令行文档](docs/README.md)

## 运行

在本目录打开 PowerShell。构建需要 .NET 10 SDK。

```powershell
dotnet build GE_IMG_Tool.WPF.csproj -c Debug
.\bin\Debug\net10.0-windows\win-x64\GE_IMG_Tool.exe
.\bin\Debug\net10.0-windows\win-x64\GE_IMG_Tool.exe --no-gui --json info
```

## 发布与验证

```powershell
dotnet publish GE_IMG_Tool.WPF.csproj -c Release -o ../out/GE-IMG-Tool
./scripts/verify-lpgs.ps1 -Exe ../out/GE-IMG-Tool/GE_IMG_Tool.exe
```

验证脚本使用独立会话，检查内置核心、透明图像拟合、定额精修和 Lua 导出。追加 `-Plugin` 和外部 DLL 路径可以单独验证插件。

## 插件

算法核心与云端补丁相互独立，可在「设置 → 拓展功能」中管理。

- **算法核心**支持切换内置实现和契约 v2 的外部 DLL。程序目录的 `lpgs\` 用于存放外部核心。
- **云端补丁**提供 GIA 生成和云端同步等联网功能，可在程序中下载或从本地导入。程序会检查同目录、`plugins\` 和 `%LOCALAPPDATA%\GE_IMG_Tool\plugins\` 中的 `GE_IMG_Tool.Cloud.dll`。

## 模块

| 目录 | 用途 |
| --- | --- |
| `Views`、`ViewModels` | 窗口、四步向导与状态管理 |
| `Controls`、`Themes` | 预览画布、控件和界面主题 |
| `Services` | 核心加载、图像处理、导出和云端接口 |
| `Cli` | 命令行入口和会话管理 |
| `scripts` | 构建和验证脚本 |

[MIT 许可证](../LICENSE) · [安全问题报告方式](../SECURITY.md)
