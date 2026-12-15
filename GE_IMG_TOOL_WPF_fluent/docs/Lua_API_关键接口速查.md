# Lua 客户端 UI 脚本 API · 关键接口速查（转录件）

> **权威来源已更新（2026-09-23）**：官方在线文档已抓取为全文，
> 见同目录 **`客户端控件API文档_官方在线版.md`** —— 那是**未被裁切**的官方原文，
> 含 75 张表的 699 行全部单元格与 753 个标识符，已逐项交叉校验。
> **凡本文件与那份冲突，以那份为准；引用「说明」文字请直接引那份。**
>
> 本文件是给写脚本时翻的**速查摘录**，来源为
> `LUA对接资料/Lua 客户端 UI 脚本 API.pdf`（42 页，表格是位图，**在 x=1480 处被硬切**）。
> 2026-09-23 已用官方在线版逐项校订，修正了 **7 处字段/方法/参数名错误**（见文末「校订记录」），
> 并补齐了此前缺失的 `Enum.KeyboardKeyCode` / `Enum.ControllerKeyCode` / `Enum.KeyEventType`。
> 拆页图仍存于 `LUA对接资料/api_pages/`。

---

## 一、运行时环境

- Lua **5.3**
- 不可用：`string.dump`、`io.*`、**`coroutine.*`**、除 `os.time`/`os.date`/`os.clock`/`os.difftime` 外的 `os.*`、除 `debug.traceback` 外的 `debug.*`
- 全局变量：`script`（当前脚本实例）、`Enum`（所有枚举的命名空间）、`game`（客户端运行时提供的全局表，函数用点号调用）

## 二、脚本生命周期（运行时按固定名称查找并调用）

| 函数 | 参数 | 功能 |
|---|---|---|
| `OnInit()` | 无 | 脚本初始化时调用 |
| `OnStart()` | 无 | 脚本启动时调用 |
| `OnEnable()` | 无 | 脚本启用时调用 |
| `OnDisable()` | 无 | 脚本停用时调用 |
| `OnUpdate(dt)` | `dt: number` | 脚本逐帧更新时调用，**不受关卡时停影响** |
| `OnLevelUpdate(dt)` | `dt: number` | 关卡逐帧更新时调用，**受关卡时停影响** |
| `OnDestroy()` | 无 | 脚本销毁时调用 |

> 没有 `OnTick`，逐帧回调叫 `OnUpdate`。

### 逐帧控制

| 方法 | 返回值 | 说明 |
|---|---|---|
| `script:EnableUpdate(enabled: boolean)` | — | 控制当前脚本的逐帧更新；`false` 关闭，`true` 重新启用 |

## 三、全局 API

### 类型 / 日志 / 数值

| 函数 | 返回值 | 说明 |
|---|---|---|
| `typeof(value)` | string | 返回运行时类型名称；用于识别宿主对象 |
| `print(...)` | — | 写入普通级别日志；不阻断运行 |
| `printerr(...)` | — | 写入错误级别日志；不抛出 Lua 错误，也不阻断运行 |
| `debug.traceback([message[, level]])` | string | 生成并返回调用栈文本；仅返回文本，不自动写日志 |
| `game.PrintClientUITree()` | — | 将当前客户端控件树按父子层级写入日志 |
| `math.isnan(n)` | boolean | 判断数值是否为 NaN |
| `math.isinf(n)` | boolean | 判断数值是否为正负无穷 |

### 全局变量

| 名称 | 类型 | 说明 |
|---|---|---|
| `script` | `Script` | 当前脚本 |
| `Enum` | `Enum` | 枚举 |

## 四、Color

| 签名 | 返回值 | 说明 |
|---|---|---|
| `Color(r, g, b, a?)` | `ColorValue` | 由 **0~255** RGBA 创建；`a` 可省 / 传 nil，nil 等同 255 |
| `Color.FromRGB(r, g, b)` | `ColorValue` | 0~255 RGB |
| `Color.FromRGBA(r, g, b, a?)` | `ColorValue` | 0~255 RGBA；nil 等同 255 |
| `Color.ToRGBA(colorValue)` | `r, g, b, a: number` | 拆分为四个 0~255 分量 |

> `ColorValue` 不暴露 r/g/b/a 字段，只能用上述构造/拆分函数。**范围是 0~255，不是 0~1**。

## 五、Script

### 字段

| 字段 | 类型 | 访问 | 说明 |
|---|---|---|---|
| `alive` | boolean | 只读 | 脚本实例是否存活 |
| `scriptMappingId` | integer | 只读 | 脚本映射 ID |
| `object` | any | 只读 | 脚本所挂载的宿主对象 |
| `path` | string | 只读 | 脚本路径 |
| `enabled` | boolean | 读写 | 脚本启用状态 |

> ⚠️ **没有 `id`、`prefabId`** —— 旧转录件把这两个写成了字段，官方只有 `scriptMappingId`。

### 方法

| 方法 | 返回值 | 说明 |
|---|---|---|
| `script:GetParam(paramName: string)` | any | 按变量名称读取当前脚本内对应变量的参数 |
| `script:Invoke(funcName: string, ...: any)` | — | 调用当前脚本中名称为 funcName 的函数；参数应使用运行时支持的可传递类型 |
| `script:EnableUpdate(enabled: boolean)` | — | 控制当前脚本的 Tick 更新；`false` 关闭，`true` 重新启用 |
| `script:RegisterServerSignalHandler(signalName: string, callback: fun(signalName: string, signalParams: any[]))` | — | 注册服务器信号监听；回调参数依次为信号名称和信号参数数组 |
| `script:UnregisterServerSignalHandler(signalName: string)` | — | 移除指定名称监听 |
| `script:RegisterCustomVariableChangedHandler(entityType, customVariableName: string, callback: fun(entityType, customVariableName: string))` | — | 监听全局自定义变量变化；回调只给实体类型与变量名，**当前值需自己用 `game.GetGlobalCustomVariableValue` 读** |
| `script:UnregisterCustomVariableChangedHandler(entityType, customVariableName: string)` | — | 移除监听 |

> ⚠️ **方法名是 `EnableUpdate`，不是 `EnableTick`**。

## 六、game

### UI 与层级 ★ 运行时动态创建控件的核心

| 函数 | 返回值 | 说明 |
|---|---|---|
| `game.InstantiateClientUIControl(controlPrefabIndex: integer, parent: ClientUIBaseControl)` | `ClientUIBaseControl` | 根据已配置的**控件模板索引**，在 parent 下创建控件实例 |
| `game.DestroyClientUIControl(control)` | — | 销毁指定客户端控件实例 |
| `game.GetClientUIControl(controlId: integer)` | `ClientUIBaseControl` | 按客户端控件**运行时 ID** 获取控件 |
| `game.FindClientUIRoot(nodeName: string)` | `ClientUIBaseControl` | 按名称查找 UI 根控件 |
| `game.GetClientUIRoots()` | `ClientUIBaseControl[]` | 全部 UI 根控件（即画布中的默认容器节点） |
| `game.GetUICanvasSize()` | `x, y: number` | 获取 UI 画布宽高 |
| `game.GetCursorUIPos()` | `x, y: number` | 获取光标 UI 坐标 |

> ⚠️ 第一个参数是 **`controlPrefabIndex`（控件模板索引）**，旧转录件写的 `uiPrefabId` 不是官方参数名。

### 输入与聚焦

| 函数 | 返回值 | 说明 |
|---|---|---|
| `game.GetDevice()` | `Device` | 当前输入设备类型 |
| `game.SetControllerFocus(control)` | — | 设置手柄当前聚焦控件 |
| `game.GetControllerFocus()` | `ClientUIBaseControl` | 获取当前聚焦控件 |
| `game.GetControllerLeftStickAxis()` | `horizontal, vertical: number` | 左摇杆轴值 |
| `game.GetControllerRightStickAxis()` | `horizontal, vertical: number` | 右摇杆轴值 |

### Tween / 信号 / 自定义变量

| 函数 | 返回值 | 说明 |
|---|---|---|
| `game.Tween(object: any, tweenDataTable: table, duration: number)` | `Tween` | 为对象的 Tweenable 字段创建补间动画（表格式见 `10-补间动画-Tween.md`） |
| `game.TweenSequence()` | `TweenSequence` | 创建空的补间动画序列 |
| `game.ServerSignal(signalName: string)` | `ServerSignal` | 按名称创建服务器信号 |
| `game.GetGlobalCustomVariableValue(entityType, customVariableName)` | any | 读取全局自定义变量，支持复杂结构（列表、字典、结构体） |

### 关卡 / 音频 / 本地化

| 函数 | 返回值 | 说明 |
|---|---|---|
| `game.PauseLevelTime(pause: boolean)` | — | 单人模式下设置关卡时停；**不暂停脚本自身** |
| `game.IsLevelTimePaused()` | boolean | 查询是否处于关卡时停 |
| `game.PlayAudio2D(audioId: integer)` | integer | 播放 2D 音效，返回音效实例 ID |
| `game.StopAudio(audioInstanceId: integer)` | — | 停止指定音效实例 |
| `game.IsAudioAlive(audioInstanceId: integer)` | boolean | 查询音效实例是否存活 |
| `game.GetLanguageType()` | `LanguageType` | 获取当前语言 |
| `game.GetStageMode()` | `StageMode` | 获取当前关卡模式 |
| `game.IsTestPlay()` | boolean | 是否处于测试游玩状态 |
| `game.GetText(textMapId: string)` | string | 按已配置的文本映射 ID 取本地化文本 |

## 七、Tween / TweenSequence / ServerSignal

### Tween 方法

`SetEase(easeType) → Tween`、`SetRelative(relative: boolean) → Tween`、`Play() → Tween`、`Pause()`、`Resume()`、`Restart()`、`Complete()`、`Kill(complete: boolean)`、`SetOnComplete(fn) → Tween`、`SetOnStepComplete(fn) → Tween`、`SetLoops(times: integer) → Tween`

- `SetRelative(false)` = 绝对目标值；`SetRelative(true)` = 相对当前值的**增量**
- `Kill(true)` = 先切到结束状态并触发完成回调；`Kill(false)` = 保持当前状态结束且**不**触发回调
- `SetLoops` 负数 = 无限循环

### TweenSequence 方法

`Append(tween) → TweenSequence`、`AppendInterval(interval) → TweenSequence`、`AppendCallback(fn) → TweenSequence`、`Join(tween) → TweenSequence`、`Insert(time, tween) → TweenSequence`、`InsertCallback(time, fn) → TweenSequence`、`Play() → TweenSequence`、`Pause()`、`Resume()`、`Restart()`、`Complete()`、`Kill(complete)`、`SetOnComplete(fn)`、`SetOnStepComplete(fn)`、`SetLoops(times)`

- `Join` = 与当前队尾步骤**同时**播放，该步骤以最晚结束者为准

### ServerSignal 方法

`AddParam(paramType: ParamType, paramValue: any)`、`SendSignal()`
以及类型化快捷方法：`AddInt` / `AddIntList` / `AddFloat` / `AddFloatList` / `AddString` / `AddStringList` / `AddVector3` / `AddVector3List` / `AddBool` / `AddBoolList` / `AddGuid` / `AddGuidList` / `AddEntity` / `AddEntityList` / `AddPrefabId` / `AddPrefabIdList` / `AddConfigId` / `AddConfigIdList`

## 八、客户端控件

### 8.1 控件类型对照

| 类型 | 中文名 |
|---|---|
| `ClientUIBaseControl` | 客户端控件基类（所有具体控件的父类） |
| `ClientUIImageControl` | 图片 |
| `ClientUITextBoxControl` | 文本框 |
| `ClientUITextWindowControl` | 文本视窗 |
| `ClientUIPresetButtonControl` | 预设按钮 |
| `ClientUICursorEventAreaControl` | 光标检测区域 |
| `ClientUIGridScrollerControl` | 网格视窗 |
| `ClientUIKeyHintControl` | 按键提示 |
| `ClientUIAnimationControl` | 界面动效 |
| `ClientUIFullscreenAnimationControl` | 全屏动效 |
| `ClientUIContainerControl` | 容器节点 |
| `ClientUIReferenceControl` | 模板引用控件 |

### 8.2 `ClientUIBaseControl`（基类）

**字段**

| 字段 | 类型 | 访问 | 说明 |
|---|---|---|---|
| `alive` | boolean | 只读 | 控件是否存活 |
| `id` | integer | 只读 | 运行时 ID |
| `prefabIndex` | integer | 只读 | 控件模板索引 |
| `active` | boolean | 只读 | 激活状态；`true` 时控件可见且挂载脚本逻辑运行，`false` 时不可见且脚本逻辑停止运行。**默认 false** |
| `activeInHierarchy` | boolean | 只读 | 计入全部父级后的实际激活状态 |
| `visible` | boolean | 只读 | 仅控制可见性，不改变激活状态或脚本逻辑运行状态 |
| `name` | string | 读写 | 控件名称 |
| `parent` | `ClientUIBaseControl` | 读写 | 父控件 |
| `anchoredPositionX`, `anchoredPositionY` | number | 读写、Tweenable | 位置 |
| `sizeDeltaX`, `sizeDeltaY` | number | 读写、Tweenable | 大小差异 |
| `anchorMinX`, `anchorMinY` | number | 读写、Tweenable | 最小锚点 |
| `anchorMaxX`, `anchorMaxY` | number | 读写、Tweenable | 最大锚点 |
| `pivotX`, `pivotY` | number | 读写、Tweenable | 中心 |
| `localScaleX`, `localScaleY`, `localScaleZ` | number | 读写、Tweenable | 缩放 |
| `localRotationX`, `localRotationY`, `localRotationZ` | number | 读写、Tweenable | 旋转 |
| `canControllerFocus` | boolean | 读写 | 可被手柄导航摇杆聚焦 |

> ⚠️ 旧转录件把模板索引字段写成 `prefabId`，官方是 **`prefabIndex`**。
> **没有** `alpha` / `opacity` / `zIndex` 字段：透明度走具体控件的颜色字段；层序走同级索引。

**层级与可见性**

| 方法 | 返回值 | 说明 |
|---|---|---|
| `GetChildren()` | `ClientUIBaseControl[]` | 获取直接子控件 |
| `GetChild(name)` | `ClientUIBaseControl` | 获取名称为 `name` 的**直接**子控件 |
| `FindChild(path)` | `ClientUIBaseControl` | 按路径查找子控件 |
| `SetActive(active)` | — | 设置激活状态；**关闭后控件不可见且挂载脚本逻辑停止运行** |
| `SetVisible(visible)` | — | 仅设置可见性，不改变激活状态，也不停止脚本逻辑 |
| `GetSiblingIndex()` | integer | 同级排序索引；范围 0 到「父控件子控件数 − 1」 |
| `SetSiblingIndex(index)` | boolean | 设置同级排序索引；数值越大通常越靠后、**显示越靠上** |
| `SetAsFirstSibling()` | boolean | 移到同级首位 |
| `SetAsLastSibling()` | boolean | 移到同级末位 |

**布局与变换**

| 方法 | 返回值 | 说明 |
|---|---|---|
| `GetAnchoredPosition()` / `SetAnchoredPosition(x, y)` | `x, y` / — | 无父层级时以**画布左下**为原点；有父层级时是与**父层级中心**的相对偏移 |
| `GetSizeDelta()` / `SetSizeDelta(x, y)` | `x, y` / — | 获取 / 设置大小 |
| `GetAnchorMin()` / `SetAnchorMin(x, y)` | `x, y` / — | 获取 / 设置最小锚点 |
| `GetAnchorMax()` / `SetAnchorMax(x, y)` | `x, y` / — | 获取 / 设置最大锚点 |
| `GetPivot()` / `SetPivot(x, y)` | `x, y` / — | 获取 / 设置**中心**（官方原文就只写「中心」二字） |
| `GetLocalScale()` / `SetLocalScale(x, y, z)` | `x, y, z` / — | 获取 / 设置缩放 |
| `GetLocalRotation()` / `SetLocalRotation(x, y, z)` | `x, y, z` / — | 获取 / 设置旋转 |

**脚本访问**

| 方法 | 返回值 | 说明 |
|---|---|---|
| `GetScriptByPath(scriptPath)` | `Script` | 按路径获取挂载脚本 |
| `GetScript(scriptMappingId)` | `Script` | 按**脚本映射 ID** 获取脚本（旧转录件写的 `scriptPrefabId` 不是官方参数名） |
| `GetScripts()` | `Script[]` | 获取控件上全部脚本 |

> 返回的脚本实例可能因销毁而不再存活，使用前检查 `script.alive`。

**按键 / 手柄事件**

| 方法 | 说明 |
|---|---|
| `AddKeyEventListener(eventType, callback)` | 注册按键事件；**回调返回 `boolean`**；移除单个监听时需保留该回调引用 |
| `RemoveKeyEventListener(eventType, callback)` | 移除指定监听；回调必须与注册时**引用相同** |
| `RemoveKeyEventListeners(eventType)` | 移除指定事件的全部监听 |
| `RemoveAllKeyEventListeners()` | 移除全部按键监听 |
| `AddNavigationEventListener(eventType, callback)` | 注册手柄导航事件 |
| `RemoveNavigationEventListener(eventType, callback)` | 移除指定监听 |
| `RemoveNavigationEventListeners(eventType)` | 移除指定导航事件监听 |
| `RemoveAllNavigationEventListeners()` | 移除全部导航监听 |
| `SetControllerNavigation(navigationDir, navigationMode, navigationTarget)` | 设置指定方向的导航模式与目标控件；目标可为 `nil` |
| `GetControllerNavigation(navigationDir)` → `navigationMode, navigationTarget` | 返回指定方向的导航配置 |

> **事件穿透语义（官方原文）**：同一个容器中，如果交互按键事件被 lua 回调响应并标记为已处理，
> 容器内的其他按键**不会**也响应此次按键事件。

### 8.3 `ClientUIImageControl`（图片）★ 图元渲染的载体

**字段**

| 字段 | 类型 | 访问 | 说明 |
|---|---|---|---|
| `imageSource` | `ImageSource` | **只读** | 图片来源 |
| `imageId` | `integer` | **只读** | 图片 ID |
| `imageColor` | `ColorValue` | 读写、Tweenable | 图片颜色 |
| `imageType` | `ImageType` | 读写 | 基础或拉伸类型 |
| `enableMask` | `boolean` | 读写 | 是否启用遮罩 |
| `enableSoftEdge` | `boolean` | 读写 | 是否启用边缘羽化 |
| `softEdgeMode` | `ImageMaskSoftEdgeMode` | 读写 | 边缘羽化模式 |
| `softEdgeWidthX` | number | 读写、Tweenable | 水平边缘羽化宽度 |
| `softEdgeWidthY` | number | 读写、Tweenable | 垂直边缘羽化宽度 |
| `horizontalSoftRange` | number | 读写、Tweenable | 水平边缘羽化范围 |
| `verticalSoftRange` | number | 读写、Tweenable | 垂直边缘羽化范围 |
| `reverseMaskArea` | `boolean` | 读写 | 是否反转遮罩区域 |
| `fillType` | `ImageFillType` | 读写 | 当前填充方式 |
| `fillHorizontalType` | `ImageFillHorizontalType` | 读写 | 水平填充方向 |
| `fillVerticalType` | `ImageFillVerticalType` | 读写 | 垂直填充方向 |
| `fillRadial90Type` | `ImageFillRadial90Type` | 读写 | 90 度环绕起点 |
| `fillRadialType` | `ImageFillRadialType` | 读写 | 180/360 度环绕的起点 |
| `fillAmount` | number | 读写、Tweenable | 进度 |

**方法**

| 方法 | 返回值 | 说明 |
|---|---|---|
| `SetImage(imageSource, imageId)` | — | 设置图片来源与图片 ID |
| `SetSoftEdgeWidth(widthX, widthY)` | — | 设置水平与垂直边缘羽化宽度 |
| `SetFillUnused()` | — | 设置为不使用填充 |
| `SetFillHorizontal(fillHorizontalType, fillAmount)` | — | 设置水平填充 |
| `SetFillVertical(fillVerticalType, fillAmount)` | — | 设置垂直填充 |
| `SetFillRadial90(fillRadial90Type, fillAmount)` | — | 设置 90 度环绕填充 |
| `SetFillRadial180(fillRadialType, fillAmount)` | — | 设置 180 度环绕填充 |
| `SetFillRadial360(fillRadialType, fillAmount)` | — | 设置 360 度环绕填充 |

### 8.4 其他控件

**`ClientUITextBoxControl`（文本框）字段**：`text`(string, 显示文本)、`fontSize`(integer, Tweenable)、`fontColor`(ColorValue, Tweenable)、`bgColor`(ColorValue, Tweenable)、`enableOutline`(boolean)、`outlineColor`(ColorValue, Tweenable)、`horizontalAlignment`(TextHorizontalAlignment)、`verticalAlignment`(TextVerticalAlignment)、`adaptiveFontSize`(boolean)、`minimumFontSize`(integer, Tweenable)

**`ClientUITextWindowControl`（文本视窗）字段**：`interactable`(boolean，**与 `showScrollBar` 同时为 `false` 时手柄无法滚动**)、`showScrollBar`(boolean)、`text`、`fontSize`、`fontColor`、`bgColor`、`enableOutline`、`outlineColor`、`horizontalAlignment`、`verticalAlignment`、`adaptiveFontSize`、`minimumFontSize`

**`ClientUIPresetButtonControl`（预设按钮）字段**：`interactable`(boolean)、`clickAudioId`(integer)、`raycastTarget`(boolean) —— **无图片字段**（四态表现与每态节点显隐为编辑器静态配置）

**`ClientUICursorEventAreaControl`（光标检测区域）字段**：`raycastTarget`(boolean)

**`CursorEventData`（光标事件数据）**
- 字段：`dragging`(boolean, 只读)、`touchId`(integer, 只读)
- 方法：`GetUIPos() → x, y`（**以画布左下角为原点**，坐标比例与布局坐标一致）、`GetPressUIPos() → x, y`、`GetUIPosDelta() → x, y`

**光标事件方法**（预设按钮 / 光标检测区域共有）：`AddCursorEventListener(eventType, callback)`（回调接收 `CursorEventData`）、`RemoveCursorEventListener`、`RemoveCursorEventListeners`、`RemoveAllCursorEventListeners`、`SimulateCursorClick()`（按顺序模拟 `CursorDown`、`CursorUp`、`CursorClick`）

**`ClientUIGridScrollerControl`（网格视窗）**
- 字段：`itemCount`(integer, 只读)、**`itemPrefabIndex`**(integer, 读写，旧转录件误作 `itemPrefabId`)、`raycastTarget`、`showScrollBar`、`interactable`、`scrollDirection`(ScrollDirection, 只读)、`layoutConstraint`(ScrollLayoutConstraint, 只读)、`layoutConstraintFixedCount`(number, 只读)、`scrollProgress`(number, 读写、Tweenable)
- 方法：`RefreshItems(itemCount, refreshCallback)`（回调签名 `fun(control: ClientUIBaseControl, index: integer)`）、`GetItemIndex(control) → integer`、`GetItemSize() → x, y`、`GetItemSpacing() → x, y`、`GetPadding() → top, bottom, left, right`、`ScrollToItemAt(index, scrollAlignType)`、`GetContentLength() → number`

**`ClientUIKeyHintControl`（按键提示）字段**：`keyboardKeyCode`(KeyboardKeyCode, 读写)、`controllerKeyCode`(ControllerKeyCode, 读写) —— 仅影响视觉，不影响响应事件

**`ClientUIAnimationControl`（界面动效）**
- 字段：`animationId`(integer)、`playSoundEffect`(boolean)、`layer`(UIAnimationLayer)
- 方法：`PlayAnimation()`、`StopAnimation()`

**`ClientUIFullscreenAnimationControl`（全屏动效）字段**：`animationId`(integer)、`playSoundEffect`(boolean)

**`ClientUIContainerControl`（容器节点）字段**：`isolateNavigation`(boolean)、`disableKeyEventPassthrough`(boolean)、`disableCursorEventPassthrough`(boolean)、`showCursor`(boolean)
> ⚠️ **`showCursor` 是关键开关**：官方原文写明「CursorEvent 相关方法都需设置该参数为真后才可正常使用」。
> 做拖动条 / 点击热区时，若容器 `showCursor` 为假，光标事件很可能根本不触发。
> **没有** `children` / `childCount`。子控件只能走基类的 `GetChildren()` / `GetChild(name)` / `FindChild(path)`，以及读写字段 `parent`。

**`ClientUIReferenceControl`（模板引用控件）字段**：**`referencedPrefabIndex`**(integer, **只读**，旧转录件误作 `referencedPrefabId`)
> 运行时**无法**切换所引用的模板。指南另注明「控件中部分属性暂不支持脚本调用」。

## 九、枚举

| 枚举名 | 值 |
|---|---|
| `Enum.EaseType` | `Linear`, `InSine`, `OutSine`, `InOutSine`, `InQuad`, `OutQuad`, `InOutQuad`, `InCubic`, `OutCubic`, `InOutCubic`, `InQuart`, `OutQuart`, `InOutQuart`, `InQuint`, `OutQuint`, `InOutQuint`, `InExpo`, `OutExpo`, `InOutExpo`, `InCirc`, `OutCirc`, `InOutCirc`, `InBack`, `OutBack`, `InOutBack`, `InElastic`, `OutElastic`, `InOutElastic`, `InBounce`, `OutBounce`, `InOutBounce`（**共 31 项**，官方表格确认到此为止；映射为 0~30） |
| `Enum.CustomVariableEntityType` | `Level`(关卡), `PlayerSelf`(玩家自身), `AvatarSelf`(角色自身) |
| `Enum.Device` | `KeyboardAndMouse`(键鼠), `Mobile`(移动端触屏), `Controller`(主机手柄), `MobileController`(移动端手柄) |
| `Enum.StageMode` | `Beyond`(超限模式), `Classic`(经典模式) |
| `Enum.LanguageType` | `LanguageNone`, `LanguageEng`, `LanguageChs`, `LanguageCht`, `LanguageFra`, `LanguageDeu`, `LanguageSpa`, `LanguagePor`, `LanguageRus`, `LanguageJpn`, `LanguageKor`, `LanguageTha`, `LanguageVie`, `LanguageInd`, `LanguageTur`, `LanguageIta` |
| `Enum.ParamType` | `Entity`, `EntityList`, `Int`, `IntList`, `Bool`, `BoolList`, `Float`, `FloatList`, `String`, `StringList`, `Vector3`, `Vector3List`, `Guid`, `GuidList`, `ConfigId`, `PrefabId`, `ConfigIdList`, `PrefabIdList` |
| `Enum.CursorEventType` | `CursorDown`, `CursorUp`, `CursorEnter`, `CursorExit`, `CursorDrag`, `CursorBeginDrag`, `CursorEndDrag`, `CursorClick` |
| `Enum.ScrollDirection` | `Horizontal`, `Vertical` |
| `Enum.ScrollLayoutConstraint` | `AutoWrap`, `Fixed` |
| `Enum.ScrollAlignType` | `Bottom`, `Center`, `Top` |
| `Enum.ControllerNavigationDir` | `Up`, `Down`, `Left`, `Right` |
| `Enum.ControllerNavigationEventType` | `Confirm`, `Cancel`, `Focus`, `LostFocus`, `RightStickUp/Down/Right/Left`, `LeftStickUp/Down/Right/Left` |
| `Enum.ControllerNavigationMode` | `None`, `NearestControl`, `Specified` |
| `Enum.TextHorizontalAlignment` | `Left`, `Middle`, `Right` |
| `Enum.TextVerticalAlignment` | `Top`, `Middle`, `Bottom` |
| **`Enum.ImageType`** | `Basic`(基础), `Stretch`(拉伸) |
| **`Enum.ImageSource`** | `StaticReference`(静态引用), `Item`(道具), `Equipment`(装备), `Skill`(技能), `UnitStatus`(单位状态), `Faction`(阵营), `Currency`(货币), `Prefab`(元件) |
| **`Enum.ImageFillType`** | `Unused`, `Horizontal`, `Vertical`, `Radial90`, `Radial180`, `Radial360` |
| **`Enum.ImageFillHorizontalType`** | `Left`, `Right` |
| **`Enum.ImageFillVerticalType`** | `Bottom`, `Top` |
| **`Enum.ImageFillRadial90Type`** | `BottomLeft`, `TopLeft`, `TopRight`, `BottomRight` |
| **`Enum.ImageFillRadialType`** | `Bottom`, `Left`, `Top`, `Right` |
| **`Enum.ImageMaskSoftEdgeMode`** | `Percentage`, `Pixel` |
| `Enum.UIAnimationLayer` | `AboveAllControls`, `BelowAllControls` |

### 9.1 按键枚举（2026-09-23 已补齐，来源：官方在线版）

**`Enum.KeyboardKeyCode`（键鼠按键，共 59 项）**

| # | 枚举值 | 说明 | 默认物理键 |
|---|---|---|---|
| 1~9 | `CraftspersonKey1`…`CraftspersonKey9` | 奇匠按键 1~9 | 1 2 3 4 5 6 7 8 9 |
| 10 | `CraftspersonKey10` | 奇匠按键 10 | 0 |
| 11~22 | `CraftspersonKey11`…`CraftspersonKey22` | 奇匠按键 11~22 | U Z Y G H I O P J K L V |
| 23~28 | `CraftspersonKey23`…`CraftspersonKey28` | 奇匠按键 23~28 | F5 F6 F7 F8 F9 F10 |
| 29~35 | `CraftspersonKey29`…`CraftspersonKey35` | 奇匠按键 29~35 | `` ` `` - = [ , . / |
| 36~39 | `CraftspersonKey36`…`CraftspersonKey39` | 奇匠按键 36~39 | ↑ ↓ ← → |
| 40~43 | `CraftspersonKey40`…`CraftspersonKey43` | 奇匠按键 40~43 | 右Ctrl 右Shift Backspace CapsLock |
| 44 | `MoveForwardKey` | 向前移动 | W |
| 45 | `MoveBackwardKey` | 向后移动 | S |
| 46 | `MoveLeftKey` | 向左移动 | A |
| 47 | `MoveRightKey` | 向右移动 | D |
| 48 | `SwitchToWalkOrRunKey` | 切换行走/奔跑状态 | 左Ctrl |
| 49 | `SprintKey` | 冲刺 | 鼠标右键 |
| 50 | `JumpKey` | 跳跃 | Space |
| 51 | `DropKey` | 落下 | X |
| 52 | `OpenShortcutWheelKey` | 呼出快捷轮盘 | Tab |
| 53 | `InteractKey` | 拾取/交互 | F |
| 54 | `NormalAttackKey` | 普通攻击 | 鼠标左键 |
| 55 | `CharacterSkill1Key` | 角色技能 1 | E |
| 56 | `CharacterSkill2Key` | 角色技能 2 | Q |
| 57 | `CharacterSkill3Key` | 角色技能 3 | R |
| 58 | `CharacterSkill4Key` | 角色技能 4 | T |
| 59 | `None` | 无 | 无 |

> 序号列（1~59）是本人按官方表格**从上到下的顺序**推的 0-based 值 +1，用来对上
> `07-API速查与验证状态.md` 里那组实测数值（`JumpKey=49`、`InteractKey=52`、`NormalAttackKey=53`），
> 两者一致。**官方表格本身不给数字**，用之前请以实测为准。
> 注意 0-based 值 = 上表序号 − 1。

**`Enum.ControllerKeyCode`（手柄按键，共 25 项）**

| # | 枚举值 | 说明 | 默认物理键 |
|---|---|---|---|
| 1~14 | `CraftspersonKey1`…`CraftspersonKey14` | 奇匠按键 1~14 | 十字键左 / 十字键下 / LT / LB+Y / LB+X / LB+A / LB+十字键上 / LB+十字键右 / LB+十字键左 / LB+十字键下 / LB+RB / LB+LT / LB+RT / LB+LS(按下) |
| 15 | `SprintKey` | 冲刺 | RB |
| 16 | `JumpKey` | 跳跃 | A |
| 17 | `InteractKey` | 拾取/交互 | X |
| 18 | `NormalAttackKey` | 普通攻击 | B |
| 19~22 | `CharacterSkill1Key`…`CharacterSkill4Key` | 角色技能 1~4 | RT / Y / 十字键上 / 十字键右 |
| 23 | `MenuConfirmKey` | 菜单确认 | —（由手柄导航配置决定） |
| 24 | `MenuBackKey` | 菜单返回 | —（由手柄导航配置决定） |
| 25 | `None` | 无 | 无 |

**`Enum.KeyEventType`（事件，共 164 项）**

与上面两张表**不是同一张表**。它是「设备 × 方向 × 按键」的笛卡尔积，顺序固定，可据此算编号：

| 区段 | 内容 | 0-based 编号 | 项数 |
|---|---|---|---|
| ① | `Keyboard…Down`：奇匠按键 1~43，再 15 个具名键 | 0~57 | 58 |
| ② | `Keyboard…Up`：同 ① 的顺序 | 58~115 | 58 |
| ③ | `Controller…Down`：奇匠按键 1~14，再 10 个具名键 | 116~139 | 24 |
| ④ | `Controller…Up`：同 ③ 的顺序 | 140~163 | 24 |

具名键在区段内的顺序（键鼠）：
`MoveForwardKey`, `MoveBackwardKey`, `MoveLeftKey`, `MoveRightKey`, `SwitchToWalkOrRunKey`, `SprintKey`, `JumpKey`, `DropKey`, `OpenShortcutWheelKey`, `InteractKey`, `NormalAttackKey`, `CharacterSkill1Key`…`CharacterSkill4Key`

具名键在区段内的顺序（手柄）：
`SprintKey`, `JumpKey`, `InteractKey`, `NormalAttackKey`, `CharacterSkill1Key`…`CharacterSkill4Key`, `MenuConfirmKey`, `MenuBackKey`

例：`KeyboardCraftspersonKey1Down = 0`、`KeyboardCraftspersonKey43Down = 42`、
`KeyboardJumpKeyDown = 49`、`KeyboardInteractKeyDown = 52`、
`KeyboardCraftspersonKey1Up = 58`、`KeyboardCraftspersonKey43Up = 100`、
`ControllerSprintKeyDown = 130`、`ControllerMenuBackKeyUp = 163`。

> 上面这组数字与 `07-API速查与验证状态.md` 里的实测值逐条吻合（该文件只记了其中几个）。
> **164 行的完整清单（含每项的默认物理键）在 `客户端控件API文档_官方在线版.md` 的 26.(3)。**

## 十、`EnumItem`

| 字段 | 类型 | 访问 | 说明 |
|---|---|---|---|
| `Name` | string | 只读 | 枚举值名称 |
| `FullName` | string | 只读 | 枚举值完整名称 |
| `EnumType` | string | 只读 | 枚举类型名称 |

---

## 校订记录（2026-09-23）

以官方在线版 <https://act.mihoyo.com/ys/ugc/tutorial/detail/mhtakr07vej4> 逐项核对，
本文件修正了 **7 处命名错误**与 **1 处遗漏**：

| # | 位置 | 原写法 | 官方实际 |
|---|---|---|---|
| 1 | `Script` 字段 | `id`、`prefabId` | 只有 `scriptMappingId` |
| 2 | `Script` 方法 | `script:EnableTick` | `script:EnableUpdate` |
| 3 | 基类字段 | `prefabId` | `prefabIndex` |
| 4 | `GetScript()` 参数 | `scriptPrefabId` | `scriptMappingId` |
| 5 | `InstantiateClientUIControl()` 参数 | `uiPrefabId` | `controlPrefabIndex` |
| 6 | 网格视窗字段 | `itemPrefabId` | `itemPrefabIndex` |
| 7 | 模板引用字段 | `referencedPrefabId` | `referencedPrefabIndex` |
| 8 | 不可用标准库 | 未列 | **`coroutine.*` 也不可用** |

同时**补齐**：`Enum.KeyboardKeyCode`（59 项）、`Enum.ControllerKeyCode`（25 项）、
`Enum.KeyEventType`（164 项）；基类与图片控件的字段表**说明列**（此前整列落在 PDF 画外）；
`showCursor` 与光标事件的前置关系。

此前标注的「`GetPivot` / `SetImage` / `SetActive` 说明列被补全失真」问题，现已由官方原文替换：
- `GetPivot()` 官方原文确为「获取中心」；
- `SetImage()` 官方原文确为「设置图片来源与图片 ID」（**当初的自我怀疑可以撤销**）；
- `SetActive()` 官方原文为「设置激活状态；关闭后控件不可见且挂载脚本逻辑停止运行。」

---

## 附：来自《千星沙箱客户端脚本使用指南》的关键约束

**控件体系**
- **服务器控件**：受服务器控制，7.1 版本之前的所有界面控件均为服务器控件；从「界面控件组库-服务器控件模板」添加。
- **客户端控件**：可搭配客户端脚本使用；从「界面控件组库-客户端控件模板」添加。**必须挂载在某个服务器的「客户端控件容器」内，无法凭空存在**（界面布局中刚需有一个客户端控件容器）。
- 客户端控件元件可以被实例化多份，每种客户端控件有一个模板即可。
- 运行时主屏不存在客户端容器时，**所有客户端控件和脚本都无法正常生效**。
- 客户端控件依赖的容器必须处于开启状态；**隐藏或关闭都会导致其中控件无法显示**。
- 挂载的服务器控件隐藏或销毁 → 客户端控件销毁。
- 断线重连时重要数据存在服务器，初始化时读数据恢复界面。

**脚本挂载与上传**
- 脚本需挂载在客户端控件上才能生效：控件 → 脚本页签 → 添加脚本。
- 主要脚本可挂载在客户端控件容器上：**客户端控件容器 → 画布设置 → 脚本 → 添加脚本**。
- 关卡设置-基础 中可设置全局脚本；**全局脚本的运行时点早于普通的 UI 控件**。
- 只有建立了映射的 lua 文件才会被打包上传；需先保存脚本文件，再在沙箱侧保存并试玩。

**三种 ID**
| 概念 | 用途 |
|---|---|
| 控件模板索引 ID | 编辑器点击客户端控件可见；官方参数名是 `controlPrefabIndex` / 字段 `prefabIndex` |
| 脚本映射 ID | 客户端脚本资源管理器中可见；官方字段 `scriptMappingId`，`GetScript()` 的参数 |
| 运行时 ID | 运行时生成，供脚本调用；`game.GetClientUIControl(controlId)` |

**实例化限制（原文）**
> 仅存为模板的客户端控件的父节点，支持通过接口 `ClientUIBaseControl` 被实例化（即支持在运行时被脚本动态创建）。
> 挂载在主屏中的客户端控件，以及存为模板的客户端控件的子节点，均不支持通过脚本接口实例化。

**通信**
- 客户端 → 服务器：客户端节点【发送信号】→ 服务器【监听信号】
- 服务器 → 客户端：服务器节点【发送客户端脚本信号】→ 客户端 `ServerSignal` 相关方法
- **联机下服务器发送信号延迟最低 100ms**

**日志**
- 日志窗口选择「客户端脚本」调试；双击条目查看错误详情
- 本地日志路径与客户端脚本储存路径一致，文件名 `ErrorLog.txt`（仅在正常日志无法报告错误时才创建）
- 已见错误示例：`LevelScript:9722: 字号超出限制`

**其他**
- 部分控件的部分属性**没有开放给脚本控制，只能静态控制**；需查阅 annotation 文档
- 手柄导航需脚本配合：`SetControllerFocus` / `GetControllerFocus`
- 本地化：多语言文本管理 → 脚本文本变量；脚本中用 `GetText` + TextmapID
- 音频：`PlayAudio2D`

**官方/推荐的 AI 辅助资源（当前不在手上，建议索取）**
| 资源 | 用途 |
|---|---|
| annotation 文档 | 标注哪些控件属性未开放给脚本 |
| `Image_sample_by_id.json` | 界面控件组图片控件可用图片资产的数据标注，用于快速找到合适素材 |
| `pixel-lua-reconstruction.zip` | **从参考图解析 RGBA 点阵，再用 Lua 图片控件还原** —— 与 GEIMG 数据集方案高度重合，应作为参考实现 |
| `lua-control-frame-animation.zip` | 序列帧动画实现技能 |
| README.MD（快速上手） | 客户端脚本开发前置知识 |
