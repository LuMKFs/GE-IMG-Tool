# GE-IMG Tool 设计文档

本目录存放 GEIMG 的设计与规划文档，随代码一起纳入版本管理。

| 文档 | 内容 | 状态 |
|---|---|---|
| [GEIMG_CLI后台命令台方案.md](GEIMG_CLI后台命令台方案.md) | **当前实施依据（T0）**。后台命令台的设计：四步向导的命令映射与门禁、`inspect` 视觉判据接口、`region *` 语义区域微调、`review *` 视觉验收、输出契约、实施方案 T0-1…T0-8 | v4，进行中 |
| [GEIMG_Lua数据集与后台命令方案.md](GEIMG_Lua数据集与后台命令方案.md) | 数据集格式（`shapes.json` / `manifest.json`）、Lua 重建 guide、沙箱能力实测计划（P0）。**命令面部分已被 CLI 方案取代**，产物内容仍以本文为准 | 待排期 |
| [LPGS 1.4 千星沙箱实测](LPGS_1.4_千星沙箱实测.md) | 8 图元校准、3,000 图元明文与内联 GPSS、脚本体积、4K 截图、退出与边界复测 | 部分通过 |
| [Lua_API_关键接口速查.md](Lua_API_关键接口速查.md) | 千星沙箱客户端 Lua UI 脚本 API 的转录速查（原 PDF 的表格全是图片且被裁切，此为逐表转录件） | 参考资料 |
| [PLUGIN_HOTUPDATE_DESIGN.md](PLUGIN_HOTUPDATE_DESIGN.md) | 插件架构热更新方案（ALC 加载/卸载）。**仅为设计提案，未落地** | 未实施 |

## 关于文档来源

CLI 方案、Lua 数据集方案和 API 速查原先位于工作区的 `LUA对接资料/`，在建仓时复制进来以便随代码做版本管理。

**后续约定**：本目录为版本控制下去的工作副本，修改在此进行；`LUA对接资料/` 保留为需求原始资料（内含 API 的 PDF、docx 与截图）不再同步。若两边内容出现分歧，以本目录为准。

## 相关代码

- `Services/FittingEngine.cs` —— 拟合引擎（LPGS）。CLI 方案的绝大多数行为约束来自对它的实际代码核对，不是推测。
- `Services/GiaApiClient.cs` —— 服务端通信。`export gia` 走它，需设备注册并消耗对象配额。
- `ViewModels/MainViewModel.cs` —— 四步向导的状态机与门禁（`CanGoNext` / `CanGoBack`），CLI 的步骤门禁照抄此处。
- `ViewModels/Step3ViewModel.cs` —— 拟合步骤的全部操作（开始/暂停/清空/撤销/重做/优化/ROI），CLI 的 `fit *` 与之对应。
- `ViewModels/Step4ViewModel.cs` —— 导出步骤。
