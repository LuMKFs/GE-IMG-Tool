# GE-IMG Tool → 千星沙箱 Lua 数据集与后台命令方案

> 版本：v1 草案
> 日期：2026-09-19
> 适用范围：`GE_IMG_TOOL_WPF`（1.2.0 主线）
> 依据资料：`LUA对接资料/Lua 客户端 UI 脚本 API.pdf`（42 页，表格为截图，已逐表转录）、`LUA对接资料/千星沙箱客户端脚本使用指南.docx`
> 相关代码：`GE_IMG_TOOL_WPF/Services/FittingEngine.cs`、`ViewModels/Step4ViewModel.cs`、`Services/GiaApiClient.cs`

---

> 2026-12-28 更新　[千星沙箱实测](LPGS_1.4_千星沙箱实测.md)已验证指定中心锚点配置下的 8 图元校准和 3,000 图元明文、内联 GPSS 成图及重进。退出清理和框外裁剪仍待验证。以下保留原设计与分期计划。

## 0. 结论先行

**方向可行，且比现有 GIA 导出路径更优。** 三个关键判断：

1. **图元可以在运行时用脚本动态创建。** 已核实存在公开接口：
   `game.InstantiateClientUIControl(controlPrefabIndex: integer, parent: ClientUIBaseControl) → ClientUIBaseControl`。
   配套还有 `game.DestroyClientUIControl`、`game.GetClientUIControl`、`game.GetClientUIRoots`、`game.FindClientUIRoot`。
   这意味着 **不需要** 再把上千个图元预先烘焙进二进制 GIA，绕开了「界面控件组 >1500 对象分包顺序错乱」这个已知缺陷。

2. **图元的四种属性（位置 / 尺寸 / 旋转 / 颜色）全部有对应的可写脚本接口**，而且是标准的 Unity UGUI 式布局模型（anchorMin/anchorMax/pivot/anchoredPosition/sizeDelta），与 GEIMG 的图元模型几乎一一对应：

   | GEIMG `ShapeData` | Lua `ClientUIBaseControl` / `ClientUIImageControl` |
   |---|---|
   | `X, Y`（源图像素） | `SetAnchoredPosition(x, y)`（相对锚点） |
   | `Radius` 或 `Rx, Ry` | `SetSizeDelta(w, h)`（把圆形贴图非等比拉伸即得椭圆） |
   | `Angle`（弧度） | `SetLocalRotation(0, 0, z)` |
   | `R, G, B, A` | `imageColor = Color.FromRGBA(r, g, b, a)`（0–255，含 alpha，可 Tween） |
   | 绘制顺序（数组下标） | 同级排序索引 `SetSiblingIndex` / `SetAsLastSibling` |

   由于 `imageColor` 是**染色**而非贴图本身，**一张白色实心圆形贴图即可覆盖 circle / ellipse / line 三种基元**（正圆=等比、椭圆/线=非等比缩放），正好对应 LPGS 的基元集合。

3. **数据必须内联进脚本。** 沙箱 Lua 5.3 禁用了 `io.*`、`string.dump`，脚本无法读外部文件。所以数据集里的 Lua 产物必须是**自包含单文件**（数据以 table 字面量内联），这也顺带避免了运行时依赖与网络延迟（联机下服务器信号最低 100ms 延迟）。

**主要风险不在"能不能画"，而在"画出来像不像"。** GEIMG 的误差是按它自己的渲染器算的；沙箱用图片控件 + 引擎自带的抗锯齿与混合规则渲染。因此**必须在沙箱内做一次回环校验**（导入 → 截图 → 与 `preview.png` 比对），这才是真正的验收标准。方案把它列为独立阶段（P5），并且在 P0 就要实测合成差异。

---

## 1. 目标与产物

### 1.1 要做的两件事

| # | 功能 | 产物 |
|---|---|---|
| A | **输出数据集** | 一个自描述的目录：图元数据 + 拟合参数 + 预览图 + 可直接使用的 Lua 重建 guide |
| B | **后台命令（CLI）** | `GE_IMG_Tool.exe <command> …`，无界面执行拟合/优化/渲染/导出，输出机器可读 JSON，供 agent 调用 |

两者是互补的：CLI 让 agent 能反复"拟合 → 看结果 → 调参 → 再拟合"，数据集是每一步的落盘格式，Lua 导出是最终交付物。

### 1.2 数据集要解决什么

现有 GIA 导出链路的三个痛点，数据集格式要正面解决：

| 现有痛点 | 数据集方案 |
|---|---|
| 导出必须联网：要设备注册 + 申请对象索引 + 服务端烘焙 GIA（`Step4ViewModel.ExportGia` 依赖 `GetNextObjectIdAsync` 与 `GenerateGiaAsync`） | **数据集导出完全本地**，不联网、不消耗配额、不依赖 UID，agent 可离线高频迭代 |
| 图元数据被封进二进制，无法检查/复用/后处理 | `shapes.json` 是明文中间格式，人和 agent 都能读能改 |
| GIA 在 >1500 对象时分包顺序错乱、分组名丢失 | Lua 侧运行时实例化，按数组下标顺序 `SetSiblingIndex`，顺序完全可控 |

**架构原则：让"拟合结果"只有一个真相来源。** 引入 `DatasetExporter` 输出 `shapes.json`，GIA 导出与 Lua 导出都从它派生（GIA 走原有服务端链路，Lua 走新增本地生成器）。不要出现两套各自读 `Engine.AppliedShapes` 的逻辑。

---

## 2. 千星沙箱 Lua 能力现状（已核实，含出处）

> 下列接口全部来自 `Lua 客户端 UI 脚本 API.pdf` 的表格截图，已逐表转录。转录件见 `LUA对接资料/Lua_API_关键接口速查.md`。
> **注意**：PDF 的表格在 1480px 处被裁切，`说明` 列多为前半句；函数名、签名、类型、字段名完整。

### 2.1 运行时创建与层级

| 接口 | 说明 |
|---|---|
| `game.InstantiateClientUIControl(controlPrefabIndex: integer, parent: ClientUIBaseControl) → ClientUIBaseControl` | 按已配置的 UI 模板创建控件实例。`controlPrefabIndex` 即编辑器里显示的"索引"（如 1073741825） |
| `game.DestroyClientUIControl(control)` | 销毁指定客户端控件 |
| `game.GetClientUIControl(controlId: integer) → ClientUIBaseControl` | 按运行时 ID 查找 |
| `game.FindClientUIRoot(nodeName: string) → ClientUIBaseControl` | 按名称查找 UI 根控件 |
| `game.GetClientUIRoots() → ClientUIBaseControl[]` | 获取全部根控件 |
| `game.GetUICanvasSize() → x, y` | 获取 UI 画布宽高 |
| `game.GetCursorUIPos() → x, y` | 光标 UI 坐标 |
| `game.PrintClientUITree()` | 打印当前控件树（调试用） |

**《使用指南》的硬约束（原文）**：
> 仅存为模板的客户端控件的父节点，支持通过接口 `ClientUIBaseControl` 被实例化（即支持在运行时被脚本动态创建）。
> 挂载在主屏中的客户端控件，以及存为模板的客户端控件的子节点，均不支持通过脚本接口实例化。

→ 落地姿势：在编辑器里把「图片控件」**另存为模板**，脚本实例化该模板。这一点必须在 P0 实测确认。

### 2.2 布局与变换（`ClientUIBaseControl`，所有控件通用）

| 字段（读写、Tweenable） | 方法 |
|---|---|
| `anchoredPositionX`, `anchoredPositionY` | `SetAnchoredPosition(x, y)` / `GetAnchoredPosition()` |
| `sizeDeltaX`, `sizeDeltaY` | `SetSizeDelta(x, y)` / `GetSizeDelta()` |
| `anchorMinX/Y`, `anchorMaxX/Y` | `SetAnchorMin/Max(x, y)` / `GetAnchorMin/Max()` |
| `pivotX`, `pivotY` | `SetPivot(x, y)` / `GetPivot()` |
| `localScaleX/Y/Z` | `SetLocalScale(x, y, z)` / `GetLocalScale()` |
| `localRotationX/Y/Z` | `SetLocalRotation(x, y, z)` / `GetLocalRotation()` |

层级与可见性：
- `GetChildren() → ClientUIBaseControl[]`、`GetChild(name)`、`FindChild(path)`
- `SetActive(active)`（会停止脚本逻辑）、`SetVisible(visible)`（不影响脚本逻辑）
- `GetSiblingIndex() → integer`、`SetSiblingIndex(index) → boolean`、`SetAsFirstSibling()`、`SetAsLastSibling()`
- 只读字段：`alive`、`id`、`prefabIndex`、`active`、`activeInHierarchy`、`visible`
- 读写字段：`name`、`parent`、`canControllerFocus`

**注意两点**：① 没有 `zIndex`，绘制层序靠同级索引；② 基类**没有** `alpha`/`opacity` 字段，透明度只能走具体控件的颜色字段（如 `imageColor` 的 alpha 分量）。

### 2.3 图片控件（`ClientUIImageControl`）—— 图元的载体

字段：

| 字段 | 类型 | 访问 |
|---|---|---|
| `imageSource` | `ImageSource` | **只读** |
| `imageId` | `integer` | **只读** |
| `imageColor` | `ColorValue` | 读写、Tweenable |
| `imageType` | `ImageType` | 读写 |
| `enableMask` | `boolean` | 读写 |
| `enableSoftEdge` | `boolean` | 读写 |
| `softEdgeMode` | `ImageMaskSoftEdgeMode` | 读写 |
| `softEdgeWidthX`, `softEdgeWidthY` | `number` | 读写、Tweenable |
| `horizontalSoftRange`, `verticalSoftRange` | `number` | 读写、Tweenable |
| `reverseMaskArea` | `boolean` | 读写 |
| `fillType` | `ImageFillType` | 读写 |
| `fillHorizontalType` / `fillVerticalType` / `fillRadial90Type` / `fillRadialType` | 对应枚举 | 读写 |
| `fillAmount` | `number` | 读写、Tweenable |

方法：`SetImage(imageSource, imageId)`、`SetSoftEdgeWidth(widthX, widthY)`、`SetFillUnused()`、`SetFillHorizontal/Vertical/Radial90/180/360(...)`

关键枚举：
- `Enum.ImageType` = `Basic` / `Stretch`
- `Enum.ImageSource` = `StaticReference`(静态引用) / `Item` / `Equipment` / `Skill` / `UnitStatus` / `Faction` / `Currency` / `Prefab`(元件)
- `Enum.ImageFillType` = `Unused` / `Horizontal` / `Vertical` / `Radial90` / `Radial180` / `Radial360`
- `Enum.ImageMaskSoftEdgeMode` = `Percentage` / `Pixel`

> `imageSource` / `imageId` 是只读，**必须**用 `SetImage` 设置。

### 2.4 颜色 / 生命周期 / 脚本

- `Color(r, g, b, a?) → ColorValue`（**0–255**，`a` 可省）；`Color.FromRGB(r,g,b)`、`Color.FromRGBA(r,g,b,a?)`、`Color.ToRGBA(cv) → r,g,b,a`
- 生命周期回调（固定名称，运行时查找调用）：`OnInit()`、`OnStart()`、`OnEnable()`、`OnDisable()`、`OnUpdate(dt)`、`OnLevelUpdate(dt)`、`OnDestroy()`
- 脚本接口：`script:GetParam(name)`、`script:Invoke(funcName, ...)`、`script:EnableUpdate(enabled)`、`script:RegisterServerSignalHandler(name, cb)`、`script:RegisterCustomVariableChangedHandler(...)`
- 脚本字段：`alive`、`scriptMappingId`、`object`、`path`（只读）、`enabled`（读写）
  （2026-09-23 按官方在线版订正：`Script` **没有** `id`、`prefabId`，只有 `scriptMappingId`）
- 全局：`script`、`Enum`、`game`；`print` / `printerr` / `debug.traceback` / `typeof` / `math.isnan` / `math.isinf`

### 2.5 沙箱限制（影响设计的部分）

| 限制 | 对本方案的影响 |
|---|---|
| 无 `io.*`、无 `string.dump`；`os.*` 仅留 time/date/clock/difftime；`debug.*` 仅留 traceback | **数据必须内联进 .lua**；不能读 JSON/CSV/二进制 |
| Lua 5.3 | 可用整型、位运算、`string.pack`（若需要紧凑编码） |
| 客户端控件必须挂在「客户端控件容器」（服务器控件）内，容器隐藏/销毁则控件销毁 | 生成的 guide 必须以容器为根；必须在文档里写清前置配置 |
| 客户端控件容器在「界面布局」中必须存在，否则脚本与控件全部不生效 | 同上，属于交付前置条件 |
| 全局脚本运行时机早于普通 UI 控件 | guide 里查找根控件要允许重试（不能假设 `OnStart` 时容器已就位） |
| 联机下服务器信号最低 100ms 延迟 | 图元数据不要走服务器信号下发，必须内联 |
| 部分控件属性未开放给脚本，只能静态配置 | 交付文档必须提醒：模板的静态属性（如初始贴图）要在编辑器里配对 |
| 存在静态上限类报错（日志示例：`LevelScript:9722: 字号超出限制`） | 说明确实有硬限制；控件数量上限**未在文档中给出**，必须实测 |

---

## 3. 数据集格式设计（v1）

> **职责划分（2026-09-19 更新）**：本节定义数据集的**内容与字段**；而**导出命令**（`export dataset` / `import dataset` / `export validate`）与 agent 侧的调用流程定义在 `GEIMG_CLI后台命令台方案.md`，且已纳入其 **T0** 范围——因为按真实场景，数据集是流水线的中间产物而非可选增强。
> 此外该文档 §10 固化了「GEIMG → 其他本地脚本」的交接契约。**Lua 专属绑定参数（贴图资源 ID、图片控件模板索引（官方参数名 `controlPrefabIndex`）、容器名）不进数据集**：它们属于沙箱侧配置，由下游 Lua 生成脚本自己接命令行参数，数据集保持"纯几何 + 上下文"语义。

### 3.1 目录结构

```
<out>/                          # 一次拟合的产物目录
├── manifest.json               # 元信息：源图、拟合参数、质量指标、坐标系、Lua 绑定参数
├── shapes.json                 # 图元数组（规范数据，源图像素坐标系）
├── shapes.csv                  # 同内容的表格视图，便于 Excel / 人工检查
├── preview.png                 # 引擎按图元重绘的结果（无源图底）
├── preview_overlay.png         # 源图 + 图元叠加（看偏差）
├── diff.png                    # 误差热力图
├── metrics.json                # 机器可读指标 + 分块误差（agent 决策用）
└── lua/                        # 可直接导入沙箱的产物
    ├── README.md               # 编辑器侧配置步骤 + 待填参数清单
    ├── geimg_render.lua        # 自包含单文件：内联数据 + 实例化 + 变换 + 染色
    └── data.lua                # 与上面同源的数据部分（便于人工/agent 查看，可不导入）
```

### 3.2 `manifest.json`

```json
{
  "format": "geimg-dataset",
  "format_version": 1,
  "generator": { "app": "GE-IMG Tool", "version": "1.2.0", "created_at": "2026-09-19T12:00:00+08:00" },
  "source": {
    "file": "character.png", "width": 512, "height": 512,
    "original_width": 1024, "original_height": 1024, "has_alpha": true
  },
  "fit": {
    "mode": "transparent",
    "max_shapes": 800, "actual_shapes": 812, "precision_add_count": 50,
    "candidates": 64, "speed": 5, "reserve_ratio": 20,
    "kinds": { "circle": true, "ellipse": true, "line": false },
    "edge_aware": false, "alpha_threshold": 128,
    "max_dim": 500, "use_custom_max_dim": false, "max_dim_percent": 100,
    "use_alternate_bg": false, "alternate_interval": 30
  },
  "quality": { "rmse": 3.42, "match_percent": 96.8, "coverage_percent": 91.2, "elapsed_ms": 30960 },
  "canvas": {
    "space": "lua_ui",
    "width": 1600, "height": 900, "center_x": 800, "center_y": 450,
    "scale": 0.5, "offset_x": 106.0, "offset_y": 106.0, "flip_y": true,
    "anchors": "center", "pivot": [0.5, 0.5]
  },
  "lua": {
    "asset_source": "StaticReference",
    "circle_asset_id": 0,
    "image_type": "Stretch",
    "container_control_name": "GEIMG_Canvas",
    "image_template_prefab_id": 0,
    "instantiate_budget_per_frame": 40,
    "alpha_max": 255
  }
}
```

`canvas` 与 `lua` 两节里值为 `0` 或占位名的字段是**必须由实测填写的绑定参数**，见 §6 P0。

坐标系说明（来自 `FittingEngine.ComputeMapping` 与 `ExportToJson`，可作为 Lua 侧映射的参照）：

```
scale  = Settings.ScaleFactor>0 ? ScaleFactor : min(1120/origW, 630/origH)
offX   = 800 - origW*scale/2
offY   = 450 - origH*scale/2
giaX   = offX + (X - edgePad) * scale
giaY   = offY + (origH - (Y - edgePad)) * scale     ← 注意 Y 轴翻转
w,h    = circle: (R*2*scale, R*2*scale) ; 其他: (Rx*2*scale, Ry*2*scale)
rot    = -Angle * 180 / PI
```

GIA 画布是 1600×900、中心 (800,450)，安全框 1120×630（`SAFETY_RATIO = 0.7`）。而编辑器里「客户端控件容器」的默认变换正好是**位置 (800,450)、大小 1600×900**——两者坐标空间高度疑似一致。这一点是 P0 必须确认的第二个问题。

> 顺带一个机会点：GIA 需要 0.7 安全框是因为图元会溢出边界；Lua 的图片控件是矩形，可以裁剪（`enableMask`），因此 **Lua 路径可能不需要 0.7 安全框**，同样画布能容纳更大的有效画面 → 同等图元数下精度更高。值得在 P0 一并验证。

### 3.3 `shapes.json`（规范数据）

图元一律存**源图像素坐标**（与 `_appliedShapes` 一致，即缩放前），坐标系由 `manifest.canvas` 描述。这样同一份数据可以换不同画布映射复用。字段名刻意用短名以便内联进 Lua。

```json
{
  "format": "geimg-shapes",
  "format_version": 1,
  "space": "source_image_pixels",
  "count": 812,
  "shapes": [
    { "t": "circle",  "x": 412.3, "y": 147.8, "r": 12.5, "rgba": [255, 128, 0, 189] },
    { "t": "ellipse", "x": 88.1,  "y": 302.4, "rx": 30.1, "ry": 8.4, "a": 0.5236, "rgba": [12, 12, 12, 255] },
    { "t": "line",    "x": 210.0, "y": 88.0,  "rx": 44.0, "ry": 1.5, "a": 1.0472, "rgba": [0, 0, 0, 255] }
  ]
}
```

- `t`：`circle` | `ellipse` | `line`（与 `ShapeData.Type` 一致）
- `x`,`y`：中心点（源图像素）
- `r`：半径（仅 circle）；`rx`,`ry`：半轴（ellipse / line）
- `a`：弧度（与 `ShapeData.Angle` 一致，不做度数转换，转换放在生成器里）
- `rgba`：0–255 四元组，`A = round(ShapeData.A * 255)`
- **数组顺序即绘制顺序**（下标 0 在最底层），与 `_appliedShapes` 顺序一致

### 3.4 `metrics.json`（agent 的决策依据）

```json
{
  "rmse": 3.42, "match_percent": 96.8, "coverage_percent": 91.2,
  "shape_count": 812, "elapsed_ms": 30960,
  "error_grid": { "cols": 16, "rows": 16, "origin": "top_left", "values": [ /* 0..1 归一化误差，行优先 */ ] },
  "worst_tiles": [ { "col": 5, "row": 9, "error": 0.42 }, { "col": 6, "row": 9, "error": 0.31 } ]
}
```

`error_grid` 直接复用引擎已有的 `_errorGrid`（`GRID_SIZE = 16`），改动量极小，但它是 agent 闭环的关键：让 agent 能定位"哪块最差"，从而对局部做 ROI 追加拟合，而不是盲目加图元数。

---

## 4. Lua 重建 guide 设计

### 4.1 交付形态：自包含单文件

因为沙箱无 `io.*`，最终交付的 `geimg_render.lua` 必须**把图元数据内联**。数据部分用紧凑 string 数组 + 运行时解码，比 table 字面量更省编译时间与体积：

```lua
--[[ GE-IMG Tool 自动生成 —— 请勿手工编辑
     项目: character    图元数: 812    生成: 2026-09-19 12:00
     拟合参数摘要见文件末尾注释 ]]

local CFG = {
  containerName = "GEIMG_Canvas",                 -- 客户端控件容器 的名称
  imagePrefabId = 0,                              -- 图片控件模板索引ID (controlPrefabIndex)  ← 待填
  imageSource   = Enum.ImageSource.StaticReference,
  circleAssetId = 0,                              -- 圆形贴图资源ID              ← 待填
  budgetPerFrame = 40,                            -- 每帧实例化预算，防卡顿
}

-- 紧凑数据: "t|x|y|w|h|rot|rrggbbaa"，坐标为 Lua UI 画布空间，已换算
local RAW = {
  "c|412.3|147.8|25.0|25.0|0|ff8000bd",
  -- …
}

local root, pool, cursor, total

local function decode(s)
  local t, x, y, w, h, rot, hex = s:match("^(.-)|(.-)|(.-)|(.-)|(.-)|(.-)|(.*)$")
  return {
    x = tonumber(x), y = tonumber(y), w = tonumber(w), h = tonumber(h),
    rot = tonumber(rot),
    r = tonumber(hex:sub(1,2),16), g = tonumber(hex:sub(3,4),16),
    b = tonumber(hex:sub(5,6),16), a = tonumber(hex:sub(7,8),16),
  }
end

local function ensureRoot()
  if root and root.alive then return true end
  root = game.FindClientUIRoot(CFG.containerName)   -- 全局脚本早于 UI，需允许重试
  return root ~= nil
end

local function spawn(d)
  local c = game.InstantiateClientUIControl(CFG.imagePrefabId, root)
  if not c then return nil end
  c:SetAnchorMin(0.5, 0.5)
  c:SetAnchorMax(0.5, 0.5)
  c:SetPivot(0.5, 0.5)
  c:SetAnchoredPosition(d.x, d.y)
  c:SetSizeDelta(d.w, d.h)
  if d.rot ~= 0 then c:SetLocalRotation(0, 0, d.rot) end
  c:SetImage(CFG.imageSource, CFG.circleAssetId)
  c.imageType = Enum.ImageType.Stretch
  c.imageColor = Color.FromRGBA(d.r, d.g, d.b, d.a)
  c:SetVisible(true)
  return c
end

function OnStart()
  pool, cursor, total = {}, 1, #RAW
  ensureRoot()
  -- 逐帧开关**默认是关的**：不显式打开，OnUpdate 一帧都不会跑，图元铺不出来
  script:EnableUpdate(true)
end

function OnUpdate(dt)
  if not ensureRoot() then return end
  local budget = CFG.budgetPerFrame
  while cursor <= total and budget > 0 do
    local c = spawn(decode(RAW[cursor]))
    if c then pool[#pool + 1] = c end
    cursor = cursor + 1
    budget = budget - 1
  end
  if cursor > total then
    script:EnableUpdate(false)    -- 铺满后关闭逐帧回调，避免持续开销
  end
end

function OnDestroy()
  if pool then
    for i = 1, #pool do
      if pool[i] and pool[i].alive then game.DestroyClientUIControl(pool[i]) end
    end
  end
  pool = nil
end
```

设计要点：
- **分帧实例化**：`budgetPerFrame` 控制每帧创建数量，避免一次性 800+ 次实例化造成进关卡死（文档提到循环调用会导致加载变久或卡死且日志无法报告，故保守起步）。
- **完成后 `script:EnableUpdate(false)`**：常驻 `OnUpdate` 毫无必要（接口名以官方在线文档为准，只有 `EnableUpdate`；`EnableTick` 不在官方文档里）。
- **`ensureRoot` 允许重试**：全局脚本先于 UI 运行，`OnStart` 时容器可能还不存在。
- **`SetSiblingIndex`**：若实测发现实例化顺序 ≠ 绘制顺序，则显式按下标设置同级索引（painter's algorithm 的层序正确性依赖它）。

### 4.2 两种实例化策略，都要实测

| 策略 | 做法 | 优点 | 风险 |
|---|---|---|---|
| **A. 运行时实例化** | 容器里只放模板，脚本 `InstantiateClientUIControl` N 次 | 图元数不受编辑器预摆数量限制 | 大量实例化的耗时/上限未知 |
| **B. 预摆控件池** | 在容器画布设置里预先摆好 N 个图片控件（编辑器「客户端控件数量」可配），脚本只负责赋值变换 | 无实例化开销，进关最稳 | 受编辑器预摆数量上限约束；需要按名称/索引逐个取用 |

建议：**先做 A（P0 实测上限），若上限不足或卡顿则退化为 B**。生成的 guide 应把策略做成 `CFG.strategy = "instantiate" | "pool"` 可切换，两条路共用一个 `spawn/apply` 抽象。

### 4.3 `README.md`（随 Lua 一起交付）

必须写清的编辑器侧步骤（这些是文档里明确的硬约束）：

1. 在「界面控件组管理 → 界面布局」中，确认存在**客户端控件容器**，并处于开启（可见/激活）状态。容器隐藏或销毁会导致其中所有客户端控件与脚本失效。
2. 在容器「画布设置 → 前往编辑」中新增一个**图片控件**，配置好静态属性，然后**「另存为模板」**（仅模板的父节点可被脚本实例化）。
3. 记下该图片控件的**索引（`controlPrefabIndex`）**，以及要使用的**圆形贴图资源 ID**，填入 `CFG`。
4. 把 `geimg_render.lua` 映射到本地文件并挂载到**客户端控件容器 → 画布设置 → 脚本 → 添加脚本**。
5. 注意：只有在千星沙箱里建立了映射的 lua 文件才会被打包上传；需先保存脚本文件，再在沙箱侧保存并试玩。
6. 调试：日志窗口选择「客户端脚本」；若出现正常日志无法报告的错误，查看与脚本同目录的 `ErrorLog.txt`。

---

## 5. 后台命令（CLI）设计

> **本节已被 `GEIMG_CLI后台命令台方案.md` 取代（2026-09-19）。**
> 原因：CLI 的定位提升为 **T0 优先**，且要求"AI 像普通用户一样逐步操作软件、每步命令不同、不做无状态 render"。
> 那份文档基于 WPF 窗体与 ViewModel 的实际代码逐控件对齐，**命令命名、步骤门禁、退出码、会话模型一律以它为准**；本节仅保留早期思路（无状态 `fit/render/export` 命令面）作为背景，其中的 `render` 命令已**废弃**。
> 本文档余下章节（数据集格式、Lua 生成器、沙箱实测）不受影响，实施顺序排在该 CLI 方案之后。

### 5.1 命令面

```
GE_IMG_Tool.exe <command> [options] [--json] [--quiet]

info        输出能力清单（版本、支持命令、数据集格式版本、可用基元类型）
fit         对输入图执行拟合，产出数据集目录
refine      在已有数据集上做 ROI / 精度追加
render      从数据集离线渲染 PNG（校验与可视化，不启动界面）
export      数据集 → lua | gia | all
validate    校验数据集是否满足沙箱约束（图元数、贴图ID是否已填、坐标是否越界）

通用选项
  --out <dir>        输出目录（fit/refine/export 必需）
  --json             结构化结果输出到 stdout
  --quiet            抑制进度输出
  --log <file>       日志文件

fit 选项
  --input <path>            源图（必需）
  --mode standard|transparent          默认 transparent
  --shapes <n>              目标图元数
  --candidates <n>          默认 64
  --speed <n>               1..10，默认 5
  --reserve <pct>           默认 20
  --kinds circle,ellipse,line          默认 circle,ellipse
  --edge-aware | --no-edge-aware
  --alpha-threshold <n>     默认 128
  --max-dim <n> | --max-dim-percent <n>
  --alternate-bg | --no-alternate-bg  --alternate-interval <n>
  --seed <n>                固定随机种子，保证可复现
  --render                  fit 后直接输出 preview/diff/metrics

refine 选项
  --dataset <dir>           已有数据集（必需）
  --roi x,y,w,h             源图像素坐标的目标区域（可多次）
  --shapes <n>              追加图元数
  --mode append|replace     默认 append

export 选项
  --dataset <dir>           已有数据集（必需）
  --format lua|gia|all
  --asset-id <n>            圆形贴图资源 ID（lua 需要）
  --prefab-id <n>           图片控件模板索引 controlPrefabIndex
  --container <name>        容器名称，默认 GEIMG_Canvas

退出码
  0 成功 | 2 参数错误 | 3 拟合失败 | 4 导出/校验失败 | 5 授权或注册问题（仅 GIA 链路）
```

### 5.2 实现要点

**入口改造。** 现在 `App.xaml` 用 `StartupUri="Views/MainWindow.xaml"` 直接拉窗口。改为移除 `StartupUri`，在 `App.OnStartup` 里分流：

```csharp
protected override void OnStartup(StartupEventArgs e)
{
    base.OnStartup(e);
    if (CliRunner.IsCliInvocation(e.Args))
    {
        int code = CliRunner.Run(e.Args);       // 不创建任何窗口
        Shutdown(code);
        return;
    }
    new Views.MainWindow().Show();               // 原 GUI 路径
}
```

**控制台输出。** 输出类型是 `WinExe`，双击运行时没有控制台。两种情况都要照顾：
- 从终端调用 → 用 `AttachConsole(ATTACH_PARENT_PROCESS)` 复用父进程控制台；
- stdout 被重定向到管道（agent 抓取）→ 句柄已被继承，`Console.WriteLine` 直接可用。

补充 `--log <file>` 作为兜底，避免任何情况下拿不到结果。

**无头拟合的胶水层要抽出来。** 现在"引擎调用 + 进度订阅 + 指标汇总"这套胶水写在 `Step3ViewModel`（约 470 行）里，和 UI 耦合。CLI 要复用它，需要抽出 `Services/FittingSession.cs`：

```
FittingSession
  LoadImage(path)
  ApplySettings(FittingSettings)
  RunToCompletion(CancellationToken) → FitResult   // 内部用 TaskCompletionSource 等 OnCompleted
  OptimizeRoi(roi, addCount)
  RenderPreview() → Bitmap
  ExportDataset(dir) / ExportGiaJson(...) / ExportLua(dir)
```

关键是 **`FittingEngine` 本身没有 WPF 依赖**：它只用 `System.Drawing`，进度通过事件抛出，Dispatcher 封送是在 ViewModel 层做的（`MainViewModel`、`Step3ViewModel` 里才出现 `Application.Current.Dispatcher`）。所以无头执行时直接订阅事件即可，不需要消息泵。这是本条路径成本最低的部分。

**渲染 PNG 不需要窗口。** `FittingEngine.RenderShapes()` / `RenderShapesOnly()` 走 GDI+，可以直接 `Bitmap.Save(path, ImageFormat.Png)`。

**GIA 链路保持原样。** `export --format gia` 仍然需要注册 + 申请对象索引 + 服务端烘焙；`--format lua` 与数据集导出**完全不联网**。这个区别要在 `info` 的输出里写清楚，agent 才好决策。

### 5.3 与现有 GIA 导出的关系

```
                    ┌──────────────────────┐
   FittingEngine ──→│  DatasetExporter     │──→ shapes.json / manifest.json / preview / metrics
   (_appliedShapes) │  （唯一真相来源）     │
                    └──────────┬───────────┘
                               ├──→ GiaExporter  → ExportToJson → 云端生成服务 → .gia   （联网，需云端补丁）
                               └──→ LuaExporter  → geimg_render.lua（内联数据）          （本地）
```

`FittingEngine.ExportToJson` 继续为 GIA 服务；新增的 `DatasetExporter` 把同一份 `AppliedShapes` + `ComputeMapping()` 结果写成数据集。**不要**让 Lua 生成器去解析 GIA 的 JSON。

---

## 6. Agent 闭环：图像理解驱动的高精度拟合

### 6.1 目标工作流

```
1.  geimg info --json
      → 拿到能力清单、参数范围、默认值

2.  geimg fit --input character.png --mode transparent --shapes 600 \
              --edge-aware --seed 42 --out r1 --render --json
      → r1/manifest.json, shapes.json, preview.png, diff.png, metrics.json

3.  agent 读 r1/metrics.json + 看 r1/preview_overlay.png / r1/diff.png（视觉）
      → 判断：哪些 tile 误差最高？是整体图元不足，还是局部细节缺失？
             边缘是否糊？透明边缘是否漏覆盖？

4.  geimg refine --dataset r1 --roi 120,300,180,180 --roi 400,80,120,200 \
                 --shapes 250 --mode append --out r2 --render --json

5.  重复 3–4，直到 match_percent 收敛或达到图元预算

6.  geimg export --dataset r2 --format lua \
                --asset-id <实测> --prefab-id <实测> --out r2/lua

7.  人工/agent 在沙箱导入 → 截图 → 与 r2/preview.png 比对（回环校验，见 P5）
```

### 6.2 为什么这个闭环有意义

现有 GUI 流程是**一次性盲拟合**：用户点开始，等结束，看结果，只能整体加减图元或换模式。而 LPGS 这类随机搜索算法在局部细节（细线条、小高光、锐角）上天然容易欠拟合，用户没有手段"只修最差的那一块"。

CLI + 分块误差 + ROI 追加拟合把这件事变成可迭代的：agent 能用视觉判断"哪里不对"，再用 `refine --roi` 精确补图元，而不是把全局图元数翻倍（后者会更慢、更糊）。

同时，`--seed` 让结果可复现，这对"调参 → 比较 → 回退"是必要条件。

### 6.3 面向上层 agent 的约定（建议写进 `info` 输出）

```json
{
  "app": "GE-IMG Tool", "version": "1.2.0",
  "dataset_format_version": 1,
  "commands": ["info","fit","refine","render","export","validate"],
  "kinds": ["circle","ellipse","line"],
  "modes": ["standard","transparent"],
  "suggested_loop": ["fit","inspect metrics.json + diff.png","refine --roi","repeat","export --format lua"],
  "offline_commands": ["fit","refine","render","export --format lua","validate"],
  "network_required": ["export --format gia"],
  "notes": [
    "图元顺序即绘制顺序，下标 0 在最底层",
    "shapes.json 坐标为源图像素；画布映射参数在 manifest.canvas",
    "Lua 产物为自包含单文件，沙箱无 io 不能读外部数据"
  ]
}
```

---

## 7. 分期实施计划

### P0 · 沙箱能力实测（先做，不写任何产品代码）

**这是整个方案的前置条件。任何一项不通过，后面都要改设计。** 产出一份 `LUA对接资料/沙箱实测结论.md`。

需要实测并记录的 6 件事：

| # | 待验证问题 | 为什么关键 | 验证方法 |
|---|---|---|---|
| 1 | `SetImage(Enum.ImageSource.StaticReference, <任意ID>)` 能否在运行时换成**任意**资源 ID？还是只能用它自己在编辑器里配的那个"静态引用"？ | 决定"一张白圆贴图覆盖全部图元"是否成立。若不能换 ID，就得退回每个颜色/形状各做一个模板，方案成本剧增 | 一个脚本依次 `SetImage` 到 3 个不同 ID，截图看是否变化 |
| 2 | 是否存在**纯白、硬边**的圆形贴图资产？ID 是多少？ | 染色与边缘精度的基础。需要素材库标注 `Image_sample_by_id.json`（资料中提到但当前文件夹里没有，需索取） | 素材库检索 + 截图确认边缘是否硬 |
| 3 | `imageColor` 的 alpha 与沙箱合成结果，是否与 GEIMG 的 LPGS 混合一致？ | 决定图元颜色/透明度要不要做校准（可能需要 gamma 或 alpha 曲线补偿） | 叠 2 个半透明圆，与 GEIMG 渲染同参数结果逐像素比 |
| 4 | 运行时 `InstantiateClientUIControl` 的**可用规模与耗时**：500 / 1000 / 2000 个图片控件分别是否可接受？有无上限报错？ | 决定策略 A（运行时实例化）还是 B（预摆控件池）；也决定图元数上限 | 脚本分帧实例化到目标数量，打印耗时，观察是否卡死/报错 |
| 5 | 坐标空间是否与 GIA 的 1600×900 / 中心 (800,450) 一致？**Y 轴是否需要翻转**？`SetLocalRotation` 的**角度正方向**与 GIA 的 `-angle` 是否一致？ | 不一致会导致整体上下镜像/旋转反向，是最常见的"看起来全错"故障 | 画 3 个已知图元（左上、中心、右下各一个圆 + 一个 30° 长条），与预期坐标对照 |
| 6 | 是否仍需要 0.7 安全框？图元超出容器边界时是被裁剪、溢出显示、还是报错？ | 若不需要安全框，可提升有效分辨率 → 同图元数下精度更高 | 故意在边界外放图元，观察行为 |

建议的实测脚本（直接粘进沙箱，改 `CFG` 即可）：

```lua
local CFG = {
  containerName = "GEIMG_Canvas",
  imagePrefabId = 0,       -- 图片控件模板索引ID
  circleAssetId = 0,       -- 白圆贴图ID
  testCount     = 500,     -- 分批改成 500 / 1000 / 2000
  budgetPerFrame = 50,
}
local done, n, t0, root = false, 0, nil, nil

local function spawn(x, y, w, h, rot, col)
  local c = game.InstantiateClientUIControl(CFG.imagePrefabId, root)
  if not c then return nil end
  c:SetAnchorMin(0.5,0.5); c:SetAnchorMax(0.5,0.5); c:SetPivot(0.5,0.5)
  c:SetAnchoredPosition(x, y); c:SetSizeDelta(w, h)
  if rot ~= 0 then c:SetLocalRotation(0,0,rot) end
  c:SetImage(Enum.ImageSource.StaticReference, CFG.circleAssetId)
  c.imageType = Enum.ImageType.Stretch
  c.imageColor = col
  c:SetVisible(true)
  return c
end

function OnStart()
  root = game.FindClientUIRoot(CFG.containerName)
  if not root then printerr("[GEIMG] 找不到容器 "..CFG.containerName); return end
  local w, h = game.GetUICanvasSize()
  print(string.format("[GEIMG] canvas=%s x %s", tostring(w), tostring(h)))

  -- 坐标与 Y 轴验证：左上 / 中心 / 右下 各一个红圆
  spawn(-300, -200, 60, 60, 0, Color.FromRGBA(255,0,0,255))
  spawn(   0,    0, 60, 60, 0, Color.FromRGBA(0,255,0,255))
  spawn( 300,  200, 60, 60, 0, Color.FromRGBA(0,0,255,255))
  -- 旋转方向验证：一条 30° 长条
  spawn(0, -300, 200, 20, -30, Color.FromRGBA(255,255,0,255))
  -- 任意 ID 验证：故意换一个不同 ID，看是否生效
  local probe = spawn(300, -200, 80, 80, 0, Color.FromRGBA(255,255,255,255))
  if probe then probe:SetImage(Enum.ImageSource.StaticReference, CFG.circleAssetId + 1) end

  t0 = os.clock()
  print("[GEIMG] begin stress count="..CFG.testCount)
end

function OnUpdate(dt)
  if done or not root then return end
  local b = CFG.budgetPerFrame
  while n < CFG.testCount and b > 0 do
    spawn((n % 40 - 20) * 18, (math.floor(n / 40) % 40 - 20) * 18, 16, 16, 0,
          Color.FromRGBA(n % 255, 128, 255 - (n % 255), 200))
    n = n + 1; b = b - 1
  end
  if n >= CFG.testCount then
    print(string.format("[GEIMG] done n=%d elapsed=%.3fs", n, os.clock() - t0))
    game.PrintClientUITree()
    script:EnableUpdate(false)
    done = true
  end
end
```

### P1 · 数据集导出（纯本地）

- 新增 `Services/DatasetExporter.cs`：`shapes.json` / `manifest.json` / `shapes.csv` / `metrics.json`
- `Services/RenderExporter.cs`：`preview.png` / `preview_overlay.png` / `diff.png`
- `FittingEngine` 暴露只读 `ErrorGrid` 快照（供 `metrics.json`）
- Step4 界面加一个「导出数据集」按钮（与「导出 GIA」并列）
- 验收：导出的数据集能被 `render` 命令重放出一致图像

### P2 · Lua 生成器

- `Services/LuaExporter.cs`：按 §4.1 模板生成自包含 .lua + `README.md` + `data.lua`
- 坐标换算与 GIA 共用同一段映射逻辑（抽到 `CanvasMapping` 帮助类，避免两处各写一份）
- `validate` 命令：检查贴图 ID / prefab ID 是否已填、图元数是否超预算、坐标是否越界
- 验收：在沙箱里跑通，图像与 `preview.png` 视觉一致（P5 完成量化）

### P3 · 后台命令

- `Cli/CliRunner.cs` + 各命令实现；`App.xaml` 移除 `StartupUri`，`OnStartup` 分流
- 抽出 `Services/FittingSession.cs`（无 UI 依赖的拟合会话）
- `AttachConsole` + `--json` + `--log` + 退出码
- 验收：`fit` / `render` / `export --format lua` 三条命令可在无界面下跑通并被脚本抓取

### P4 · Agent 闭环

- `refine --roi`（复用引擎已有的 ROI 优化与精度追加能力）
- `--seed` 可复现
- `info` 能力清单输出
- 写一份《GEIMG CLI 使用说明（面向 Agent）》放进仓库

### P5 · 回环校验

- 沙箱内截图 → 与 `preview.png` 对齐（分辨率/坐标）→ 输出差异报告
- 据差异决定是否需要颜色/alpha 校准参数（写入 `manifest.lua` 的 `alpha_curve` / `gamma` 等）
- 这一步的结论反过来指导 P2 的生成器默认参数

---

## 8. 风险与对策

| 风险 | 影响 | 对策 |
|---|---|---|
| **渲染保真度差异**：沙箱的抗锯齿/混合与 GEIMG 渲染器不同，GEIMG 内 96% 匹配度 ≠ 沙箱里 96% | 方案的核心价值（"高精度拟合"）打折 | P0-3 先量化差异；必要时引入颜色/alpha 校准；P5 把回环校验固化为流程 |
| **`SetImage` 不能换任意资源 ID** | "一张白圆覆盖所有图元"的简化路径失效 | P0-1 必须验证。退路：按颜色/形状预置多个模板，或改用 `Enum.ImageSource.Prefab` 源；成本上升但仍可行 |
| **运行时实例化有数量上限或明显卡顿** | 图元数被卡住，达不到精度目标 | 策略 B（预摆控件池）兜底；`budgetPerFrame` 分帧；必要时按需加载/局部替换 |
| 素材库缺少硬边白圆 | 边缘发虚，细线条糊 | 索取 `Image_sample_by_id.json` 逐个筛选；或用软边 + `softEdgeWidth` 调参；最差用正方形贴图旋转 45° 近似 |
| 基类字段的"说明"列在 PDF 截图中被裁切，`sizeDelta` 的确切语义（是否叠加锚点区间）未 100% 确认 | 尺寸换算可能差一个系数 | P0-5 用已知尺寸图元实测反推；不要只靠文档 |
| 生成的 .lua 图元数过多导致编译/加载慢 | 进关卡顿 | 紧凑 string 编码；必要时分段（多脚本分摊）或降低图元数 |
| 沙箱版本升级导致接口变更 | guide 失效 | 生成器把 API 调用集中在一层适配函数里（`spawn/apply`），并输出所用 API 清单，便于比对升级差异 |

---

## 9. 我的评估与建议

**总体判断：这个方向值得做，而且优先级应该高于继续打磨 GIA 导出。**

理由：

1. **Lua 路径是"用公开接口做正向开发"，GIA 路径是"往逆向出来的二进制格式里塞数据"。** 前者有正式文档、有稳定的语义、有版本演进承诺；后者要一直追着格式变化跑，还背着 >1500 对象分包顺序错乱的缺陷。长期维护成本差距很大。

2. **运行时实例化把"图元数量"从编辑器配置里解放出来了。** GIA 模式下对象数量受分组/分包限制，而 Lua 侧数量只受性能约束。对"要提高精度就得多堆图元"的 LPGS 类算法，这是关键。

3. **布局模型几乎与图元模型同构**，所以映射层很薄：center + sizeDelta + rotationZ + tint。没有需要发明的东西。

4. **CLI + agent 闭环是比"输出数据集"更大的价值。** 它把 GEIMG 从"一个人对着界面点按钮的工具"变成"一个可以被程序编排的拟合服务"。一旦有了分块误差和 ROI 追加拟合，agent 就能做人类手工做不到的迭代密度——这恰好命中 LPGS 在局部细节上欠拟合的短板。

**我建议调整一下优先级顺序**：把 P0 实测提到最前面单独做掉，不要和产品开发并行。因为这 6 个问题里有 3 个（能否换任意贴图 ID、实例化规模、坐标/Y轴/旋转约定）是**会改变数据格式和生成器设计**的，先测清楚再写代码，比写完再返工便宜得多。

**两个我建议现在就做的具体改进**（都是低成本、高回报）：

- **`metrics.json` 的分块误差先行**。这是 agent 闭环的地基，而且引擎里已经有 `_errorGrid` 了，把它导出成 JSON 几乎是顺手的事。有了它，后面所有 ROI 迭代才有依据。
- **`--seed` 可复现先行**。随机搜索算法没有固定种子就无法做"改一个参数看差异"的对照实验，调参会变成玄学。

**一个要提前说清的期待管理**：Lua 路径解决的是"部署形态更自由、数量不受限"，但它**不会自动让拟合精度变高**——精度仍然取决于图元数量、候选数、边缘感知这些算法参数，以及沙箱渲染的保真度。真正的精度提升来自"能反复迭代 + 能局部补"，这正是 CLI 闭环要提供的。所以这两件事应该一起做，而不是先做数据集导出、把 CLI 留到以后。

**最后一点提醒**：`LUA对接资料` 里的 API PDF 是**表格截图**，且右侧被裁到 1480px（说明列文字不完整），`Lua 客户端 UI 脚本 API.md` 只有目录骨架。我已把关键表格转录成 `Lua_API_关键接口速查.md`，但**建议向沙箱方索取原始 HTML/在线文档或 annotation 文档**——指南里明确提到"部分控件的部分属性没有开放给脚本控制，只能静态控制，可以让 ai 自行查阅 annotation 文档以获取详情"，而那份 annotation 文档（以及 `Image_sample_by_id.json` 图片资产标注、`pixel-lua-reconstruction.zip` 参考实现）目前都不在手上，它们对 P0/P2 很关键。

---

## 10. 待办与待索取资料

**待索取**
- [ ] 沙箱 annotation 文档（标注了哪些控件属性未开放给脚本）
- [ ] `Image_sample_by_id.json`（界面控件组图片控件可用资产的数据标注）—— 决定白圆贴图与资源 ID
- [ ] 未裁切的 API 表格（或在线文档链接）
- [ ] `pixel-lua-reconstruction.zip`（官方的"从参考图解析 RGBA 点阵并用图片控件还原"技能）—— 与本方案高度重合，应作为参考实现
- [ ] 沙箱版本号（编辑器里显示 `CN 7.0.51.47562855`）与 API 版本的对应关系

**待实测（P0）**
- [ ] `SetImage` 是否接受任意资源 ID
- [ ] 是否存在硬边纯白圆形贴图
- [ ] `imageColor` alpha 合成是否与 GEIMG 一致
- [ ] 实例化规模上限与耗时（500/1000/2000）
- [ ] 坐标空间、Y 轴方向、旋转正方向
- [ ] 是否仍需 0.7 安全框

**待实现**
- [ ] P1 数据集导出（`DatasetExporter` / `RenderExporter` / Step4 按钮）
- [ ] P2 Lua 生成器（`LuaExporter` / `validate`）
- [ ] P3 CLI（`CliRunner` / `FittingSession` / AttachConsole）
- [ ] P4 agent 闭环（`refine --roi` / `--seed` / `info`）
- [ ] P5 沙箱回环校验
