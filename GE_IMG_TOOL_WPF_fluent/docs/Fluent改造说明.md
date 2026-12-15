# Fluent 界面移植说明（1.3.0beta）

本目录是 `GE_IMG_TOOL_WPF` 的 Fluent 移植副本。**只改外观层，不动布局**：
所有 `Grid/RowDefinition/ColumnDefinition/Margin/Padding/Width/Height` 与原版逐字一致，
`Views/*.xaml` 里除了样式引用与十来处硬编码颜色外没有其它改动。

---

## 1. 做了什么

| 层 | 内容 |
|---|---|
| 主题令牌 | `Themes/Fluent/Tokens.Dark.xaml` / `Tokens.Light.xaml` / `Tokens.HighContrast.xaml`：背景层级、控件填充、描边、文字、强调色阶梯、语义色、画布令牌 |
| 基础层 | `Themes/Fluent/Fluent.Base.xaml`：字体、全局 `Control`/`TextBlock` 隐式样式、可复用件（透明 RepeatButton、焦点环） |
| 控件模板 | `Fluent.Buttons` / `Fluent.TextBox` / `Fluent.ComboBox` / `Fluent.ScrollBar` / `Fluent.Selection`（CheckBox、RadioButton、开关、Slider）/ `Fluent.Lists`（ListBox、ContextMenu、MenuItem、ToolTip、Separator）/ `Fluent.ProgressBar` / `Fluent.Cards` |
| 窗口层 | `Services/WindowFx.cs`：深色标题栏、圆角窗口、可选 Mica（全部走 DWM，失败即忽略） |
| 代码侧取色 | `Services/ThemeColors.cs`：给自绘画布这类没有 XAML 可挂的地方按需读令牌 |
| 接线 | `App.xaml`（合并顺序）、`App.xaml.cs`（换主题、强调色阶梯、窗口 Fluent 化、版本号） |
| 旧主题 | 移到 `Themes/Legacy/`，不再参与合并，仅作对照与回退 |

**版本号**：`App.Version` 与 `<InformationalVersion>` 改为 `1.3.0beta`（界面显示 `v1.3.0beta`）。
`<Version>` 保持 `1.3.0`——程序集版本必须是四段数字。

---

## 2. 四个关键决策（都是有意为之）

### 2.1 不用 .NET 的 `Application.ThemeMode`

.NET 9/10 的 WPF 有内置 Fluent 主题（`ThemeMode`，`[Experimental("WPF0001")]`），但用它会有三个问题：

1. 它以**隐式样式**的形式投递 Fluent 主题。项目里任何同名隐式样式（`<Style TargetType="Button">`）
   都会把它**整个顶掉**并静默退回 Aero2 旧外观——不报错、不警告；
2. 运行时切换主题有已知缺陷（部分区域不跟随）；
3. 实验性 API，未来版本可能变更或移除；且需要 .NET 9+ 才存在。

本移植改成**自己实现令牌 + 模板**：换主题 = 换一套令牌字典，控件模板完全不参与，
因此不存在"某些控件还留着旧样子"的问题；也不依赖任何实验性 API 或新版本运行时。

### 2.2 字体不换

Fluent 的拉丁字体是 Segoe UI Variable，但**实测它会改变行高**：
同一段 12px 文字，微软雅黑 UI 的行盒是 17px，Segoe UI Variable 是 15px。
每行少 2px 会让整列内容逐级上移（实测最大偏移 15px），直接违反"控件位置不变"。

另外 Segoe UI Variable 只有 Windows 11 才有。因此字体保持原来的 `Microsoft YaHei UI`。
**Fluent 观感由模板（圆角、描边、焦点环、悬停填充、强调色阶梯）承担，不靠换字体。**

### 2.3 尺寸沿用原值

| 项 | Fluent 标准 | 本项目 | 原因 |
|---|---|---|---|
| 文本字号基准 | 14 | 12 | 放大字号会改变换行 |
| 勾选框/单选圆 | 20 | 18 | 后面紧跟文字，放大会把文字右移 2px |
| 进度条高度 | 4 | 7 | 原值，改了会动布局 |
| 卡片内边距 | 12 / 16 | `6,3,6,7`、`5,3,5,3` | 原值，改了卡片内所有内容位移 |
| 滚动条宽 | overlay 12 | 8 | 原值，`ScrollViewer` 分配的宽度不变 |
| 按钮 / 输入框内边距 | — | 原值 | 同上 |
| 圆角 | 控件 4 / 浮出层 8 | 同 | 这一项按 Fluent 执行（原来是 6/8/10 混用） |

### 2.4 图像画布保持深色（Fluent 的显式例外）

`PreviewCanvas` 的取景器在深浅两种主题下都保持深色：白色虚线网格、半透明叠加层、
精度模式的橙色框都是按深底调的，换成浅底会失去对比度。这是"设备屏幕"式领域例外，
与 Photoshop / Figma 的取景器同理。颜色仍走令牌（`CanvasBackgroundColor` 等），
将来想改只改一处。

---

## 3. Fluent 特征落在哪里

| Fluent 特征 | 实现位置 |
|---|---|
| 控件圆角 4 / 浮出层 8 | 各模板的 `CornerRadius` |
| 悬停/按下用半透明叠加而不是换色 | `HoverOverlayBrush`、`PressedOverlayBrush`、`ControlFillHover/PressedBrush` |
| 键盘焦点环（双层描边） | `FluentFocusRing`，各模板 `IsKeyboardFocused` 时显示 |
| 输入框聚焦时底部 2px 强调色下划线 | `Fluent.TextBox.xaml` 的 `FocusUnderline` |
| 滚动条无箭头、细轨圆头、悬停加粗 | `Fluent.ScrollBar.xaml`（轨道点击翻页靠透明 RepeatButton） |
| 下拉框的 Chevron 与浮出层 | `Fluent.ComboBox.xaml`（`PART_Popup` + 不透明浮出层，避免深色下露白） |
| 开关：透明轨 + 描边 + 12px 圆钮 | `Fluent.Selection.xaml` 的 `ToggleSwitchStyle`（已从 SettingsDialog 上移为全局） |
| Slider：4px 轨 + 20px 圆钮，已填充段用强调色 | `Fluent.Selection.xaml`（填充段由 DecreaseRepeatButton 承担，不依赖 `PART_SelectionRange`） |
| 菜单/提示：卡片底 + 描边 + 圆角 8 + 轻投影 | `Fluent.Lists.xaml` |
| 深色标题栏 / 圆角窗口 | `WindowFx.Apply`（DWM 20 号属性；Win10 回退 19 号） |
| 高对比度回退系统色 | `Tokens.HighContrast.xaml`，检测到 `SystemParameters.HighContrast` 时最后合并 |

**强调色（保留原有 8 色即时切换）**：`App.ApplyAccent` 会一次性算出整条阶梯——
基础色 / 悬停 / 按下 / 反色文字 / 四级半透明派生。
深色主题悬停更亮、浅色主题悬停更暗（Fluent 规则）；反色文字按强调色亮度自动取黑或白
（否则选到"Google Yellow"时白字读不出来）。**注意：被 `{StaticResource}` 引用的画刷不会
随强调色即时变化，这是 WPF 的既有行为，与原版一致。**

---

## 4. 验证结果

### 4.1 构建与运行

- `dotnet build`：**0 error**；警告均为原项目既有（可空引用、未使用字段、MVVMTK0034）。
- 深色 / 浅色两种主题都能启动并正常渲染，无 XamlParseException（含设置页、高级参数对话框等独立窗口）。

### 4.2 控件位置回归（自动化）

`scripts/uia-layout-dump.ps1` 用 UI Automation 导出界面全部元素的类型/名称/位置，
原版与 Fluent 版各导一份逐元素比对（窗口位置不同，已按窗口原点归一化）：

```
元素总数: 原版 115 / Fluent 115
控件类型与数量: 完全一致（Button 14/14、RadioButton 2/2、TextBox、ComboBox、List、ProgressBar …）
```

真实差异 **7 处，全部 ≤ 2px**，且成因明确：

| 差异 | 说明 |
|---|---|
| 版本号文本 | `v1.3.0ALPHA` → `v1.3.0beta`（刻意） |
| 单选按钮标签宽 −6/−5px | 原版给 RadioButton 设了 `FontWeight=Bold`，Fluent 用常规字重（刻意，位置未变） |
| 「← 上一步」「下一步 →」高 −2px，并连带下方 2 个元素位移 2px | 按钮模板内部度量差 2px（Fluent 模板的固有差异） |
| 「停止 AI / 接管」宽高 −2px | 同上 |
| 步骤内容容器高 +2px | 上面那条的连带结果 |

> 结论：**没有任何元素的水平位置发生位移，垂直方向最大位移 2px**（由按钮模板度量引起）。
> 这就是评估阶段说明过的"控件位置不变，控件自身内部度量允许 ±2px"。

### 4.3 截图

`artifacts/` 下：`01-main.png`（浅色主页）、`02-main-dark.png`（深色主页）、`03-settings-dark.png`（深色设置页）。

---

## 5. 已知限制与后续可做

1. **`MessageBox`（21 处调用）无法换肤**——它是 Win32 对话框。深色主题下弹出会是亮色。
   要彻底统一需要替换成自绘弹窗。
2. **Mica 背景默认关闭**（`FluentOptions.EnableMica = false`）。Mica 需要窗口背景半透明
   才看得见，且只有 Windows 11 22H2+ 有效；打开方式见 `WindowFx.cs` 注释。
3. **可编辑 ComboBox（`IsEditable=true`）未适配**——模板里没有 `PART_EditableTextBox`，
   当前项目也没用到。
4. **不确定进度条动画是近似实现**（`RenderTransform.ScaleX` 0→1 循环，1.4s），
   当前项目没有用到不确定状态。
5. **高对比度未实机验证**——回退字典已写好，但没有在真实高对比度模式下走过一遍。
6. `PreviewCanvas` 里白/灰的中性线（网格虚线的白色、`100,100,100`）未令牌化，因为画布恒为深色。
7. 原版 `scripts/geimg-shot.ps1` 有两个既有小毛病，本目录已顺手修掉：缺少 `GetClientRect`
   的 P/Invoke 声明；以及 DPI 感知调用顺序（200% 缩放时可能只截到窗口一角）。

---

## 6. 回退方式

- 旧主题完整保留在 `Themes/Legacy/`（`PclDark.xaml`、`Buttons.xaml`、`Cards.xaml` 等）。
- 把 `App.xaml` 的 `MergedDictionaries` 换回旧列表，并把 `App.xaml.cs` 里
  `ApplyThemeInternal` 的 `Tokens.Dark/Light` 换回 `PclDark/PclLight` 即可完全回到旧外观。
- 模板层与令牌层是分开的：想只换配色不改形状，只动 `Tokens.*.xaml` 就行。

---

## 7. 构建 / 运行

```powershell
cd D:\KXprojs\Gia逆向\Gia逆向\GE_IMG_TOOL_WPF_fluent
dotnet build GE_IMG_Tool.WPF.csproj -c Debug
.\bin\Debug\net10.0-windows\win-x64\GE_IMG_Tool.exe

# 界面截图（自动找到主窗口，遮挡也能截）
./scripts/geimg-shot.ps1 -Out artifacts\shot.png

# 导出界面元素位置（用于改造前后比对）
./scripts/uia-layout-dump.ps1 -Out artifacts\layout.json
```

主题与强调色读取自 `%LOCALAPPDATA%\GE_IMG_Tool\theme.cfg` 与 `accent.cfg`，
与正式版共用同一份配置——**用移植版切换主题会影响正式版**，注意别误改。


---

# 第二轮：对齐参照实现（WinUI 3 的 SuperCalc）

第一轮的目标是"在不动布局的前提下尽可能 Fluent"。第二轮按你的要求改了目标：
**参照物就是那个计算器（WinUI 3 的 SuperCalc），未来用户主要在 Windows 11 上。**
于是材质、自绘标题栏、字阶这些"彻底 Fluent"的部分全部做了，代价是**不再保证像素级位置不变**。

## 1. 排版迁移到参照实现的字阶

| 项 | 第一轮 | 现在 |
|---|---|---|
| 字号 | 沿用原项目的 9/10/11/12/16/26 | **11 / 12 / 13 / 20 / 24**（与参照实现一致：元数据 / 小标签 / 正文 / 对话框标题 / 展示） |
| 字体 | Microsoft YaHei UI | **Segoe UI Variable Text → Segoe UI → Microsoft YaHei UI**（Win11 拿到 Fluent 标准字体，Win10 回退 Segoe UI，中文交给回退） |
| 字重 | 原项目大量 `Bold` | **`SemiBold`**（Fluent 不用 Bold；共 31 处） |

落地方式：脚本按映射表一次性改写 191 处 `FontSize`，不是手工改。当前分布：11px×24、12px×107、13px×34、20px×10、24px×4。

## 2. 自绘 Fluent 标题栏（`Services/FluentWindowChrome.cs`）

WPF 没有 WinUI 的 `ExtendsContentIntoTitleBar`，等价做法是 `WindowChrome` + `WindowStyle=None`：

- 32 DIP 标题栏，左侧应用图标（从 exe 提取）+ 标题，右侧自绘最小化/最大化/关闭（`Segoe Fluent Icons`，Win10 回退 `Segoe MDL2 Assets`；关闭键悬停变 `#C42B1C`）
- `CaptionHeight=32` 的整片区域交给系统当标题栏 → **拖动、双击最大化、贴边吸附全部保留**；按钮用 `IsHitTestVisibleInChrome` 从命中区抠出来
- 拦截 `WM_GETMINMAXINFO`，最大化时按显示器工作区，不盖任务栏
- **客户区高度不变**：窗口 `Height` 自动 +32，所以内容布局尺寸与改造前一致（实测窗口物理从 975 变 1015 = +40px@125%，正好 32 DIP）
- 在 `Window.Loaded` 用类处理器统一处理，**8 个窗口一处代码全覆盖**，XAML 一行没改
- `AllowsTransparency` 的分层窗口（导出完成窗）自动跳过

## 3. 背景材质：Mica 用，Acrylic 默认关（重要）

| 平台 | 材质 | 状态 |
|---|---|---|
| Windows 11 22H2+ | **Mica**（`DWMWA_SYSTEMBACKDROP_TYPE=2`） | 默认开启，**设置后回读确认**才启用半透明令牌层 |
| Windows 11 21H2 | Mica（旧属性号 1029） | 同上，回读确认 |
| Windows 10 1803+ | Acrylic（未文档化 `SetWindowCompositionAttribute`） | **默认关闭** |

**为什么 Acrylic 默认关**：实测踩到了。这台机器（Win10 + 虚拟显示驱动）上那个非官方 API
"调用返回成功但完全没有模糊效果"，而窗口背景此时已经被改成透明 —— 结果界面发灰、标题栏一条黑，
比不做材质更糟。所以现在的策略是：**只启用能被回读验证的材质**（Mica 有回读），
Acrylic 留成 `FluentOptions.UseAcrylicOnWindows10` 一个开关，确认环境支持再打开。
拿不到材质时界面保持不透明，观感完全正常。

材质生效时会做三件事：把 `Mica*` 令牌覆盖到 Background/Surface/Card/Input、把窗口背景设为透明、
（配色仍走 DynamicResource，所以换主题/换强调色照样实时跟随）。

## 4. 控件细节打磨

| 项 | 内容 |
|---|---|
| 覆盖式滚动条 | 新增 `Services/ScrollBarOverlay.cs`：全局挂 `ScrollViewer` 类处理器，滚动/悬停淡入到 1，空闲 1.2s 回到 0.45。保守取值——万一某个 ScrollViewer 没被处理到，滚动条仍可见，不会出现"看不见也滚不动" |
| ComboBox | 选中项左侧 3×16 圆头强调色竖条 + 强调色淡底（Fluent 2 的选中指示） |
| 设置页导航 | 改成 WinUI `NavigationView` 观感：圆角 4、左侧 3×16 强调色竖条、悬停淡底、选中 SemiBold |
| ListBoxItem | 补键盘焦点环（与其他控件一致的 Fluent 双层焦点框） |
| 品牌渐变 | 新增与参照实现同值的 `Promo*` 令牌（蓝—紫—粉，深浅各一套），应用到 **AI 表面的 11 处**：机器人图标、光条、`AI 正在努力中……`、AI 进度条。语义仍是"这里在推销或这里有 AI"，系统控件不使用 |
| 画刷引用 | 视图里 **125 处** `{StaticResource 画刷}` → `{DynamicResource}`，否则运行时的材质/强调色覆盖吃不到 |

## 5. MessageBox → Fluent 弹窗（`Services/FluentDialog.cs`）

- WPF 没有原生 `ContentDialog`，实现方式：**铺满 owner 的透明窗口 + 遮罩 + 居中卡片**（圆角 8、1px 描边、24 内边距、投影），标题 20 SemiBold、正文 13、按钮右对齐且次要按钮在左
- 铺满 owner 用 `GetWindowRect` + DPI 换算，而不是 WPF 的 `Left/Top/Width/Height`（窗口最大化时后者可能是还原态值，遮罩会盖不住）
- 遮罩优先用主题里的 `OverlayScrimBrush`；Esc = 取消/否，回车 = 主按钮
- **21 处调用点全部替换**（Step4ViewModel 15、Step2ViewModel 3、SettingsViewModel 1、MainViewModel 1、App.xaml.cs 1），参数一个字没改，只把 `MessageBox.Show(` 换成 `FluentDialog.Show(`
- 仅剩一处系统 `MessageBox`：CLI 无界面宿主（`Application.Current == null`）里的兜底，带注释说明

## 6. 运行验证

| 项 | 结果 |
|---|---|
| 构建 | `dotnet build -c Debug` **exit 0**，0 error（warning 全是原项目既有的 16 条） |
| 浅色/深色 | 两套主题都能启动，`artifacts/20-light.png`、`artifacts/21-dark.png` |
| 自绘标题栏 | 生效；窗口物理高 975 → 1015（+40px@125% = 32 DIP），客户区尺寸不变 |
| 材质 | 本机（Win10）正确降级为不透明，**没有**出现发灰/黑标题栏 |
| Fluent 弹窗 | 走"从剪贴板粘贴 → 剪贴板没有图片"实测触发，`artifacts/30-fluent-dialog.png`：遮罩变暗 + 居中卡片 + 图标 + 强调色确定按钮 ✓ |

## 7. 第一轮的"位置回归"结论已作废（有意为之）

第一轮用 UI Automation 逐元素比对过，结论是"7 处 ≤2px 差异"。**第二轮换字阶与字体后，
文本度量整体变了，那个结论不再成立**——这是你选"排版升到 Fluent 标准"时确认接受的取舍。
如果以后要回到"零位移"，把 `Fluent.Base.xaml` 的 `ThemeFontFamily` 换回 `Microsoft YaHei UI`、
字号换回 12 即可，模板与令牌层不用动。

## 8. 本轮新增/改动文件

```
新增  Services/FluentWindowChrome.cs     自绘 Fluent 标题栏（WindowChrome + WM_GETMINMAXINFO）
新增  Services/FluentMaterials.cs        材质可用时切换到半透明令牌层
新增  Services/FluentDialog.cs           Fluent 弹窗（替代 MessageBox）
新增  Services/ScrollBarOverlay.cs        覆盖式滚动条行为
改动  Services/WindowFx.cs                Mica 回读验证 + Acrylic 开关 + 窗口 DWM 属性
改动  Themes/Fluent/Tokens.{Dark,Light}   新增 Mica* 与 Promo* 令牌
改动  Themes/Fluent/Fluent.{Base,Buttons,ComboBox,Lists,ScrollBar,Selection,TextBox,Cards}.xaml
改动  App.xaml.cs / App.xaml              类处理器接线、滚动条行为初始化、版本号
改动  Views/**（15 个文件）               字号/字重迁移、画刷改 DynamicResource、AI 表面渐变、导航项样式
改动  ViewModels/**（4 个文件）           MessageBox → FluentDialog
```

## 9. 仍未做

1. **高对比度未实机验证**（回退字典已就绪，未在真实高对比度模式下走过）。
2. `PreviewCanvas` 里白/灰的中性线未令牌化（画布恒为深色，中性线在两种主题下都成立）。
3. Mica 只能在 Win11 上验证——本机是 Win10，Mica 路径走的是"回读验证通过才启用"的逻辑，但没有在真机上看到过效果。
4. 自绘标题栏的系统菜单（右键标题栏 / Alt+Space）在 `WindowStyle=None` 下不可用，这是该方案的固有代价。

---

# 第三轮：主题改为“一键即时切换 + 跟随系统”

原来的行为是：改主题 → 弹确认框 → **重启整个应用**。现在改掉了。

## 1. 三种模式，改完立刻生效

| 模式 | config 值 | 行为 |
|---|---|---|
| **跟随系统**（新默认） | `system` | 读 Windows「设置 → 个性化 → 颜色 → 选择模式」，系统切深/浅色时应用内**即时跟随** |
| 浅色 | `light` | 固定浅色 |
| 深色 | `dark` | 固定深色 |

**为什么能做到不重启**：所有控件颜色本来就是 `DynamicResource` 引用的令牌，
换主题 = 把 `Tokens.Light.xaml` / `Tokens.Dark.xaml` 换进 `Application.Resources.MergedDictionaries`，
WPF 会立刻把所有绑定重求值。加上这一轮把视图里剩下的 125 处 `{StaticResource 画刷}` 全改成了
`{DynamicResource}`，所以没有任何"换主题后某些控件还是旧样子"的死角。

一次 `SetThemeMode` 会做四件事：
1. 换令牌字典（界面立刻变色）
2. `FluentMaterials.Refresh()` —— Mica 那组半透明令牌是按主题各一份的，不重算会把深色的半透明色留在浅色里
3. 重算强调色阶梯 —— 深色主题悬停更亮、浅色主题悬停更暗，这条规则依赖明暗
4. 对所有已开窗口重刷 DWM 属性（深色边框 / 材质），并触发 `App.AppearanceChanged` 让自绘画布重画

## 2. 跟随系统：靠系统广播，不轮询

新增 `Services/SystemTheme.cs`：
- 模式读注册表 `AppsUseLightTheme`
- 监听 `WM_SETTINGCHANGE` 且 lParam 为 `ImmersiveColorSet` —— 这正是系统在切深浅色或改主题色时广播的消息，
  比 `SystemEvents` 或轮询都干净，也不需要额外程序集
- 回调里：如果模式是"跟随系统"就即时切主题；如果用的是系统强调色就重算阶梯

## 3. 主题色也能跟随系统

强调色从 8 色扩成 **9 项：原有 8 色 + 「系统」**（第 9 个色块就是 Windows 当前主题色的实时取色）。
- 取色：`HKCU\SOFTWARE\Microsoft\Windows\DWM\AccentColor`（ABGR），读不到退 `SystemParameters.WindowGlassColor`
- `AccentItem` 改成 `INotifyPropertyChanged`，系统改主题色时色块本身也会跟着刷新
- 选「系统」时写入 `accent.cfg = 8`

## 4. 设置页改动

「外观」页原来的"深色 / 浅色模式"开关换成了**主题模式下拉框**（跟随系统 / 浅色 / 深色），
下面写着"当前：跟随系统（当前浅色）　切换即时生效，不需要重启"。
原有的即时强调色切换（8 色 → 9 色）不变，提示文案补了「系统」的说明。

## 5. 实测（没有重启过的同一个进程）

用 UI Automation 打开设置页、操作下拉框，逐次采样窗口像素：

| 操作 | 左面板像素 | 结论 |
|---|---|---|
| 启动（跟随系统，本机系统为浅色） | `251,251,251` | 跟随系统 ✓ |
| 下拉框选「深色」 | `39,39,39`（= `#272727` 深色 SurfaceColor） | **即时生效** ✓ |
| 下拉框选「浅色」 | `251,251,251` | ✓ |
| 下拉框选「跟随系统」 | `251,251,251` | ✓ |
| 强调色选「系统」 | 全图有 **136 个像素**恰好等于系统主题色 `RGB(0,120,215)` | 系统主题色生效 ✓ |

整个过程 **pid 8448 从未变化**——确认切换是进程内完成的，不再重启。
留证截图：`artifacts/41-settings-dark.png`（深色下的设置页）、`artifacts/40-system-accent.png`。

## 6. 兼容性说明

- `App.IsLightTheme` 仍然保留（= 当前实际生效的明暗），所以 `WindowFx`、画布等既有代码不用改。
- 旧的 `App.ApplyTheme(bool)` 入口保留为"直接切浅/深"的兼容包装，行为同样即时、不重启。
- `theme.cfg` 缺省值由 `light` 改为 `system`；你原来存的 `light` 会被读成"固定浅色"，
  想要跟随系统就在设置里选一次「跟随系统」（我已把当前机器上的 config 设成 `system`）。
- 本机系统模式是浅色，所以默认观感与之前一致。

## 7. 仍未做

1. 高对比度模式仍未实机验证（`Tokens.HighContrast.xaml` 已就绪，且在切主题时会追加合并）。
2. `MainWindow.xaml.cs` 里 AI 蒙层底色是在显示蒙层那一刻按当时的明暗取的一次快照；
   如果蒙层正显示时切主题，蒙层底色要到下次显示才刷新（小瑕疵，不影响可用性）。
3. Mica 只有 Win11 能看到效果，本机 Win10 走的是"回读验证失败即保持不透明"的路径。

---

# 附：窗口按钮从“字体图标”改成“矢量路径”

**问题**：自绘标题栏右上角三个按钮渲染成缺字形方块（tofu）。

**原因**：最初用图标字体渲染（`FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")` + 码点 `E921/E922/E8BB`）。
但 **Windows 10 上没有 `Segoe Fluent Icons`（Win11 才有）**，字体回退在这条路径上没生效，
于是落在默认字体里找不到码点，渲染成方块。

**修法**：不再依赖任何字体，改用矢量路径（`Path` + `Geometry`）：

| 按钮 | 路径 |
|---|---|
| 最小化 | `M 0,5 H 10` |
| 最大化 | `M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z` |
| 还原 | `M 2.5,0.5 H 9.5 V 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z` |
| 关闭 | `M 0.5,0.5 L 9.5,9.5 M 9.5,0.5 L 0.5,9.5` |

好处：不受系统装没装图标字体影响、任意 DPI 下都清晰（1px 描边与 Win11 原生标题栏一致）、
关闭键悬停时图标直接变白（不跟强调色的反色走，因为悬停底是固定的深红）。

留证放大图：`artifacts/51-caption-before.png`（修前·三个方块）、`artifacts/52-caption-after.png`（修后）。

**顺带记一条经验**：这个工程里其它地方仍在用 `Segoe MDL2 Assets`（Win10/Win11 都有，安全），
`Segoe Fluent Icons` 只应作为回退列表的第二项，不要放在第一位就指望它生效。

---

# 附：注册窗口的「以公共账号登录」+ 桌面快捷方式

## 1. 公共账号按钮

注册窗口（设置 → 账号 → 注册设备）里新增了 **「以公共账号登录」**：一键以公共账号
`UID 100000000` 进入，**不需要 GIA 文件**。

实现要点（`GiaApiClient.LoginAsPublicAccountAsync`）：

- 服务端的设备注册接口**强制要求上传 GIA 文件**（实测缺文件时返回 400「缺少 GIA 文件」），
  也没有免文件的公共注册接口。所以按钮做的是「本地切身份 + 请服务端核对」：
  · 本机此前已绑到公共账号 → 核对返回 `registered:true`，uid 与配额刷新，等同正常登录
  · 本机尚未绑定 → 仍以公共账号进入（拟合/导出等本地功能可用），
    评论、云端设置这类需要服务端身份的功能受限，状态行会如实提示
- 公共账号 UID 抽成了 `LocalProfile.PublicUid` 常量，`IsPublicAccount` 与按钮共用一处定义。

## 2. 实测结果（自动化点击验证）

| 步骤 | 结果 |
|---|---|
| 注册窗口按钮列表 | `浏览... │ 以公共账号登录 │ 取消 │ 注册` ✓ |
| 点击后状态行 | **✓ 已以公共账号登录（UID 100000000，服务端已确认）** |
| 账号页 | `已注册 │ UID: 100000000 │ 配额: 999/999` ✓ |
| 登录是否留得下 | `profile.json` 的 `LastUid = 100000000` ✓ |

## 3. 顺带修掉一个原项目就有的静默失败

`SaveUid()` 一直只写 `%LOCALAPPDATA%\GE_IMG_Tool\uid.cfg`。实测**这台机器上这个文件从来没写成功过**
（`File.WriteAllText` 静默失败、异常被 `catch {}` 吞掉，所以之前一直没人发现——反正已注册设备的
UID 每次都会从服务端带回来，看不出来）。新建的公共账号登录依赖这个落盘，所以改成**双保险**：

1. 仍然写 `uid.cfg`（可能失败的机器上继续失败）
2. 同时写 `LocalProfile.Current.LastUid` + `LocalProfile.Save()`（`profile.json`，应用一直在正常读写）
3. `LoadSavedUid()` 读不到 `uid.cfg` 时回退到 `profile.json`

这不是 Fluent 改造的一部分，但它是公共账号登录能"记住"的前提，所以一并修了。

## 4. 桌面快捷方式

- 先出 Release 构建：`bin\Release\net10.0-windows\win-x64\`（自包含，带运行时与资源）
- 桌面快捷方式：**`GE-IMG Tool (Fluent).lnk`**
  目标 = 上面那个 exe，工作目录 = 同目录（必须，否则读不到 `res/`、`WhatsNew.html`），
  图标 = exe 自带的 app.ico
- 已实测用该 exe 启动正常。

---

# 附：三处观感修正（用户反馈）

| 反馈 | 处理 |
|---|---|
| 注册对话框公共账号说明占两行 | 删掉分号前的半句，只留「公共账号不支持云端设置同步。」并设 `TextWrapping="NoWrap"` |
| 弹窗没有投影、分辨性不高 | ① `WindowFx.EnableWindowShadow()`：用 `DwmExtendFrameIntoClientArea` 把框架外扩 1 DIP，DWM 就会按普通窗口画标准投影（WindowStyle=None 的窗口默认没有阴影）；② `FluentWindowChrome` 给整个窗口加 1 DIP 描边，Win10 上没有系统边框时靠它和背后分离 |
| 右上角「← 返回」按钮高度不协调 | 原来它 `VerticalAlignment` 默认 Stretch，正好占满 48 DIP 顶栏（实测 48 DIP）。改为 `Height="32" VerticalAlignment="Center" Padding="16,0"`，即 Fluent 栏内按钮的标准尺寸（实测已变 32 DIP） |

**测量方法**（免得下次再踩）：这台机器屏幕 1920×1200 @125%，`geimg-shot.ps1` 抓到的图是物理像素（2×DIP），
所以看到 96px 高不要以为按钮是 96 DIP——先按 DPI 折算再判断。

**未验证**：投影是 DWM 画在窗口外的，`PrintWindow` 抓不到；而本次会话后段 `CopyFromScreen` 开始报
`handle is invalid`，屏幕截图失效，所以投影效果我没能自己看到，需要你目视确认一下。

---

# 附：Win11 上「界面发黑」的根因与修法（1.3.0beta 修补）

## 1. 现象

在 Win11 机器上跑 Fluent 版，界面变成这样：

- 32 DIP 标题栏是**一条纯黑**（`#000000`），和下面的内容区（`#171717`）完全断开；
- 设备注册对话框整片发黑，只有底部按钮条是深灰；
- 整体比设计值暗一档，像蒙了层黑纱。

## 2. 根因：DWM 的「回读」是假阳性

原来的可用性判断是：

```csharp
DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE=38, 2) == S_OK   // 设成功
&& DwmGetWindowAttribute(hwnd, 38, out v) == S_OK && v == 2            // 回读确认
```

**这两步都跟“DWM 到底画不画”无关**：DWM 只是把你设的值记下来再原样还给你。
于是 <code>WindowFx</code> 认为自己拿到了 Mica，<code>FluentMaterials</code> 就把
`BackgroundBrush/SurfaceBrush/CardBackgroundBrush/InputBackgroundBrush` 换成
`Mica*` 那组 30%–80% 透明度的令牌，并把窗口底色设成 `Transparent`。
一旦 DWM 其实没画材质，这些半透明色就全叠在**黑**上：

| 层 | 令牌 | 叠在黑底上的结果 |
|---|---|---|
| 标题栏 | 透明（原本就靠窗口底色） | `#000000` |
| 内容/面板 | `MicaSurfaceColor #99272727` | `#171717`（正好是观察值） |
| 卡片 | `MicaCardColor #B32B2B2B` | `#1E1E1E` |

## 3. 什么情况下 DWM 不画

实测（本机 Win11 26H1 build 28000 + 远程桌面）：

1. **远程桌面会话**：`GetSystemMetrics(SM_REMOTESESSION) != 0`。系统为了流畅直接不画 backdrop，
   但属性照样设成功、照样回读 2；
2. **「设置 → 个性化 → 颜色 → 透明效果」关闭**：同理；
3. 系统低于 Win11 22H2（build 22621）。

**验证方法**（`mica-probe`，一个 60 行的最小 WPF 程序）：两个窗口都设 `DWMWA_SYSTEMBACKDROP_TYPE=2`，
A 窗只设属性、B 窗再加 `WindowChrome + DwmExtendFrameIntoClientArea`，两窗底色都设成透明。
远程桌面下**两个窗口都是纯黑**（A 窗叠 50% 灰后取到 `#101010`），说明不是自家窗口层把 Mica 弄没的，
而是这个会话里根本没有材质。

## 4. 修法（四层）

| 层 | 改动 |
|---|---|
| 新增 `Services/MaterialCapability.cs` | 真正的可用性判定：`build >= 22621` && `!IsRemoteSession` && `TransparencyEnabled`。另读 `%LOCALAPPDATA%\GE_IMG_Tool\material.cfg`（`auto` / `on` / `off`）作为人工覆盖 |
| `WindowFx.TryEnableBackdrop` | 先过 `MicaAllowed`，再调 DWM；Acrylic 同样在远程会话下跳过。`EnableWindowShadow()`（`DwmExtendFrameIntoClientArea`）**只在没拿到材质时**才做——它和 `DWMWA_SYSTEMBACKDROP_TYPE` 是两套机制，混用容易把 Mica 顶掉 |
| `FluentMaterials` | 加 `SetEnabled(bool)`，**可逆**：关掉时把 App 级覆盖的 8 个键 `Remove` 掉，查找自然落回 Tokens 里那份不透明令牌；并把已开窗口的底色从 `Transparent` 还原成 `BackgroundBrush`。`EnableTranslucency(None)` 也会整体退化，不留半吊子状态 |
| `FluentWindowChrome` | 标题栏那条 `Grid` 的底色从 `Brushes.Transparent` 改成 `{DynamicResource BackgroundBrush}`。**透明 = 让窗口底色透出来**，窗口底色一旦透明就会露黑，这是黑条的直接成因 |
| `App` / 设置页 | `App.MaterialEnabled / MaterialSupported / MaterialDescription` + 「外观」页新增**透明材质（Mica）开关**，写 `material.cfg`，即时生效；环境画不出时开关禁用并说明原因（远程桌面 / 透明效果关闭 / 系统太旧）。`WM_SETTINGCHANGE` 里会重新判定，从远程切回本地不用重启 |

**顺带修掉的两个真 bug**：

1. 关材质时 `IsTranslucent` 没复位 → 令牌层没还原（界面一半透明一半不透明）；
2. 开关在“强制 on 但环境不支持”时会被禁用，用户关不回去 → 改成 `MaterialSupported || MaterialEnabled`，永远留一条关掉的路。

## 5. 回归实测（同一台 Win11，远程桌面会话）

| 场景 | 结果 |
|---|---|
| 修复前启动 | 标题栏 `#000000`、内容 `#171717`、注册窗整片 `#000000` |
| 修复后启动（`auto`，本机判定不可用） | 标题栏 `#202020`、内容 `#272727`、输入框 `#2D2D2D` —— 全不透明，无黑带 |
| `material.cfg = on`（强制） | 复现发黑（标题栏 `#0A0A0A`、内容 `#171717`），证明强制通道也能工作 |
| 强制 on 后在设置页关掉开关 | 立刻变回 `#202020`，`material.cfg` 写回 `off`，开关正确回到 Off |
| 设备注册对话框 | 主体 `#202020`、按钮条 `#272727`，不再是黑洞 |
| 构建 | Debug / Release 均 **0 error**（18 条 warning 全是原有） |

## 6. 还没验证 / 已知取舍

1. **真机本地会话（能画 Mica 的环境）没有实测**——本次全程远程桌面，`auto` 判定为“不可用”，
   Mica 路径只是逻辑上保留。装到本地跑一次就能确认（外观页会显示「可用：窗口背景使用 Mica 云母材质。」）。
2. 强制 `on` 且环境不支持时，界面会回到“透明叠黑”的样子，这是强制通道的固有代价；设置页的说明文字会提示。
3. `DwmExtendFrameIntoClientArea` 只在无材质路径做投影补偿；Win11 拿到材质时改用系统给圆角窗口画的投影。
   投影仍然抓不到（`PrintWindow` 不渲染窗口外区域），需要目视。
