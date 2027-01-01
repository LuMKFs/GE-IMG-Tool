# LPGS Core

## LPGS 1.4.0 接入

在 Windows 上用 .NET 10 SDK 编译 `dotnet build LPGS_Core/LPGS.Core.csproj -c Release`。独立插件只交付 `LPGS.Core.dll`，宿主需支持契约 v2 并提供自己的 `LPGS.Abstractions`。外部 DLL 与内置核心可做相同的首次拟合。已有图层的续画、撤销和选区补画由 GE-IMG Tool 1.3.3的内置引擎管理。

`IFittingCore.Fit` 在调用线程上运行。输入为自上而下的 BGRA8888，Alpha 为直通值，每像素 4 字节，行跨度以字节计。传固定 `Seed` 可以复核图元顺序与参数。耗时与进度通知受运行环境影响。提前取消时可取已完成的图元，`StopReason` 为 `cancelled`。

| 入口 | 说明 |
|---|---|
| `FitSettingsDto.KernelId` | 契约默认 `hard`。GE 预览与独立工具推荐 `aa`。`cone` 需要支持 1−q 衰减的绘制方式 |
| `Extra["strategy"]` | `detail` 沿局部轮廓搜索。`classic` 切回经典搜索，使用 hard 或 cone |
| `Extra["refine"]` | `normal` 做两轮图层精修，`high` 做四轮并尝试迁移低贡献图元，`off` 关闭 |
| `Extra["matte"]` | 透明图默认 `continuous` 保留渐变，`cutout` 使用 AlphaThreshold |
| `Regions`、`RepairShare` | 按含边距画布上的归一化矩形分配预算，并留出全局修补份额 |

启用 `PreserveTransparency`，并为透明图设 `BgColorIndex = 2`。可选 `EdgeAwareMode = true`，四周各增加拟合长边 3% 的透明边距并提高外溢代价。图元中心和半轴以拟合画布像素为单位，角度为弧度。传给 GE 插件的是原始像素，避免预先补边。

源码中 `Lpgs/FitDriver.cs` 负责分阶段与停止条件，`Lpgs/Detail` 包含残差抽样、方向估计、覆盖积分、联合颜色与透明度求解、按遮挡关系的图层优化和精简。`RenderExportPreview` 统一将图层重绘为实心椭圆。`PerceptualQuality.Compare` 另行评价可见结果并支持选区和热图，详见[独立评估工具](../LPGS.Quality/README.md)。

可运行 `dotnet run --project LPGS.Tests -c Release` 检查拟合一致性、透明度、撤销重做、区域约束、取消、感知评分及偏好模型。随核心保留的预算标定 v1 是历史 cone 基准，不能据此承诺新搜索的耗时或画质。

### 保持图元总数，重新精修一个区域

导入或完成拟合后，调用 `FittingEngine.ProposeRegionAsync`。选区使用带边距的拟合画布像素。`share` 指占全部图元的比例，默认 0.05，范围大于 0 且不超过 0.25。算法保护中心已在选区内的图元，从其他位置回收低贡献图层，然后补足相同数量的新图元。新图元的中心被约束在选区内，椭圆边缘可以跨界。

```csharp
var area = new System.Drawing.Rectangle(159, 26, 99, 66);
var plan = await engine.ProposeRegionAsync(area, 0.10, cancellationToken);
if (plan is not null)
{
    using var proposed = FittingEngine.RenderExportPreview(engine.TargetImage!.Size, plan.CopyShapes());
    var local = PerceptualQuality.Compare(engine.TargetImage, proposed, area);
    var full = PerceptualQuality.Compare(engine.TargetImage, proposed);
    // 先展示局部与整体效果。用户选择采用时再调用 engine.TryApplyRegionProposal(plan)。
}
```

预览不修改现有图元或历史。全图、无可见内容或无法补足原数量的选区会返回 `null`。采用时会检查源图和图层是否仍然匹配，成功后可以一次撤销。用户可以在新 GE 的「原图对比与误差图」中按住 Shift 框选，点「定额精修预览」完成这项操作。它使用内置引擎管理现有图层，不改变插件契约。

### 对局部做一次神经评估

可借助 `GE_IMG_Tool.Lpgs.AlexDistance` 加载一次本地权重，重复评估等尺寸的两张图。它在 CPU 上运行，按黑底和白底的特征距离求平均。数值越小越接近原图。在 UI 中建议用后台任务计算，切换选区时取消前一次任务。

```csharp
var model = AlexDistance.Load("lpips-alex-v01.lpgsw");
var area = new System.Drawing.Rectangle(366, 114, 75, 39);
var report = model.Compare(targetBitmap, exportedBitmap, area, cancellationToken);
Console.WriteLine(report.Distance);
```

`area` 使用原始传入位图的像素位置。模型只检查选区，返回实际输入网络的尺寸和缩放、补边标记。该接口独立于 `IFittingCore.Fit`。转换权重和数值解释见[独立工具说明](../LPGS.Quality/README.md)。

## 早期版本的工程记录

下面保留开发期设计、实验工具名和旧版测量值。配置、插件选择和验收以本页前半部分及当前源码为准。

**LPGS** = 本项目的图像拟合算法（文档：https://docs.lumkfs.cn/LPGS/ ）。
这个工程是它的独立实现，目标是「换算法 = 换一个 DLL」。

> ⚠️ **GPSS 不在这里。** GPSS 是图元数据压缩格式，与 LPGS 无关，
> 它住在应用侧 `GE_IMG_TOOL_WPF_fluent/Services/GpssEncoder.cs`。
> 两者都是独立的赛博资产，不要混在一个工程里。

## 工程结构

```
LPGS.Abstractions/          契约（net10.0，零图形依赖）
├── IFittingCore.cs         接口 + 线程契约
├── Models.cs               FitRequest / FitResult / FitProgress / ShapeSpec / FitSettingsDto
└── LpgsContract.cs         契约版本 + 插件入口类型名

LPGS_Core/                  LPGS 实现（可作为插件，也可编进宿主）
└── Lpgs/
    ├── FittingEngine.cs    算法本体
    ├── ImageStats.cs       源图统计
    └── LpgsCore.cs         IFittingCore 适配器 + LpgsPlugin 入口

LPGS.Experimental/          6 KB 测试插件（证明可替换，不是生产算法）
```

## 插件怎么被装载

宿主 `Services/Lpgs/LpgsCoreHost.cs`：

1. 搜索顺序是 `GEIMG_LPGS_PLUGIN` 环境变量 → 已保存的选择 → `exe\lpgs\*.dll` →
   `%LOCALAPPDATA%\GE_IMG_Tool\lpgs\*.dll` → 编译进来的内置实现。
2. 用 **`AssemblyLoadContext`（可卸载、隔离）** 加载，换版本调 `Reload()` 不必重启。
3. **契约程序集强制走默认上下文**：插件不得自带 `LPGS.Abstractions.dll`，
   否则 `IFittingCore` 会变成两个不同程序集里的不同类型，`as` 永远失败。
4. 校验 `ContractVersion`，不匹配直接拒绝并给出原因。

插件 DLL 里必须有一个 **名为 `LpgsPlugin`、带无参构造函数、实现 `Create() : IFittingCore`** 的类型。

## 验证（实测）

| 场景 | 结果 |
|---|---|
| 无插件 | `built-in` LPGS 1.3.0 |
| `lpgs\LPGS.Core.dll` | `plugin` LPGS 1.3.0 —— 与内置**输出完全一致**（240 图元 / rmse 1.751 / 前三个形状相同） |
| `lpgs\LPGS.Experimental.dll` | `plugin` LPGS-Experimental 0.1.0 —— 300 个矩形，6 ms |
| 删掉插件 | 回退 `built-in` |

命令：`GE_IMG_Tool.exe lpgs.selftest`（跑一次合成图拟合，验证契约链路）。
导出 manifest 会记录 `fit.core = { name, version, source }`。

## 边界：什么属于这里

| 属于 LPGS | 不属于（留在应用侧） |
|---|---|
| 候选形状生成（圆/椭圆/线） | 会话持久化（`sessions/`、`shapes.json`） |
| 颜色与 alpha 的闭式最优解 | CLI 命令、参数解析、错误文案 |
| 误差评估、ROI 精修、收敛判定 | 导出格式（`shapes.json` / Lua / GPSS） |
| **分区调度（`RegionSpec` + 阶段计划）** | **区域检测（人脸关键点/显著度）—— 核心只吃矩形** |
| — | UI 预览、进度条、撤销重做 |

## 分区拟合计划（RegionSpec）

`FittingSettings.Regions` 非空时，引擎**自己**按阶段跑完，不再需要外部接力
（`LpgsCore.Fit` 里那套 `OnLoopExited` 等待因此只对无分区路径有意义）。

```csharp
Settings.Regions = new List<RegionSpec> {
    new() { Name = "eye-l", X = 0.3675, Y = 0.2444, W = 0.0950, H = 0.0444,
            Weight = 0.7, Share = 0.5, SizeScale = 0.5 },
};
Settings.RepairShare = 0.25;   // 留给收尾修复
```

| 字段 | 含义 |
|---|---|
| `X/Y/W/H` | **归一化** 0..1。手量的像素框换 `MaxDim` 就作废，所以必须存比例 |
| `Weight` | 候选落进本区的概率；不足 1 的部分回落误差网格 |
| `Share` | 本区独占的预算比例。全部为 0 → 不开独立阶段，直接对首阶段做加权倾斜 |
| `SizeScale` | 本阶段的图元尺寸倍率（<1 = 更小的图元，用于细节） |

阶段序列由 `BuildPlan()` 生成：`global → region:* → repair`，末段一定收在 `MaxShapes`。
`OnPhaseChanged(name)` 在每个阶段（含首个）广播一次。

### 三条实测结论

1. **倾斜采样 ≠ 倾斜预算。** 被塞进低误差区的候选大多不改善全局 SSD，会被接受判据否掉。
   所以区域要选在**真有余量的地方**（眼睛有细节，背景渐变没有）。强行倾斜只会浪费候选。
2. **必须有 repair 阶段。** 预算是零和的，倾斜必然挤占别处；`RepairShare` 是兜底，不是可选项。
3. **阶段切换要重置 `_consecutiveFailedTries`，且阶段上限必须实时算。**
   帧首缓存的上限会让"切阶段"立刻命中旧上限而直接收工——两个都是实测踩出来的。

### 回归验证

`LPGS.Verify`（同级工程）：
- 默认模式：与 `lpgs.selftest` 同构，改动前后**指纹逐字一致**（证明无分区路径零影响）
- `--region`：驱动分区计划，验证阶段推进 / 不触发二次接力 / 独占份额分支

## 契约里的线程约定

- 实例之间完全独立，可并发 `Fit`；同一实例不可重入。
- **结果只由 (像素, 设置, Seed) 决定**，与线程数无关（`FittingSettings.Seed` 已支持）。
- 不回调 UI/SynchronizationContext，进度只走 `IProgress<T>`。
- `FitRequest.Pixels` 在调用期间只读。

候选评估内核的并行扩展性实测（800×502、2000 候选、20 核）：

| 线程 | 耗时 | 加速 |
|---|---|---|
| 1 | 546 ms | 1.00× |
| 2 | 249 ms | 2.19× |
| 4 | 118 ms | 4.62× |
| 8 | 82 ms | 6.69× |

## 已知耦合债

| 问题 | 计划 |
|---|---|
| 依赖 `System.Drawing.Bitmap` | 契约已改成像素缓冲，但引擎内部仍在用；下一步把内部也换掉，插件就能跨平台 |
| `RunLoop` 是 `async void`，跑在调用线程 | 移到 `Task.Run` |
| 进度事件回传 `Bitmap` | 传脏区+版本号，由宿主渲染 |
| undo/redo 在引擎里 | 移到应用侧 |
| 主流程仍直接 `new FittingEngine()` | 切到 `LpgsCoreHost.Current.Fit(...)`（CLI 先切，再切 UI） |

## 预算模型（校准 v1）

`Lpgs/BudgetPolicy.cs` + `Calibration/lpgs-calibration-v1.json`（内嵌资源）。
把"这张图该给多少分辨率、多少图元"从拍脑袋变成一条可替换系数的策略。

```csharp
var plan = BudgetPolicy.Recommend(stats, targetPsnr: 28, outputWidth: 2560);
// plan.FitMaxDim / plan.MaxShapes / plan.PredictedPsnr / plan.Verdict / plan.Reason
```

### 模型是什么

单变量线性回归：`psnr(输出分辨率) = 32.30 − 26.96 × edgeDensity`

| 指标 | 值 |
|---|---|
| 样本 | 13 张（3 个游戏、10 种题材） |
| R² | **0.859** |
| Spearman(edgeDensity, psnr) | **−0.874** |
| 残差 | 典型 ±1.5 dB，最差 ±2.8 dB（base2 +2.8 / wall −2.2） |

只用了 `edgeDensity` 一个特征：`flatRatio` 与它高度共线（Spearman +0.78），
而 `distinctColors`(−0.20)、`topColorShare`(+0.16)、`darkRatio`(**−0.01**)、`meanLuma`(**+0.01**)
与难度基本无关，全部弃用。注意 **`darkRatio` 和 `meanLuma` 的相关系数是 0.01** ——
"暗的图难拟"是错觉，难的是"边缘多"，不是"暗"。

### 它给出什么

- `FitMaxDim`：只在**实测过的两档** 800 / 1600 之间选，不插中间值。
  规则：图元 ≥ 24,000 且输出宽 ≥ 2560 → 1600；否则 800。
  （依据：24k 图元时 1600 比 800 高 0.9~4.4 dB；6k 图元时 1600 反而更差。）
- `MaxShapes`：以参考配置（800px / 24,000 图元）为基线，按 **1.1 dB/倍频程**外推。
- `Verdict`：`ok` / `below_target` / `beyond_cap`。
  `beyond_cap` 表示按外推需要超过 20 万图元——这类图（超密集群像、图标网格）应降目标或换表示。

### 已知局限（重要）

1. **残差 ±1.5 dB ⇒ 预算建议有约 2.5 倍不确定度**（1.5 dB / 1.1 dB per doubling = 2.6×）。
   它只是**起点**，不是质量保证。真实出图必须用输出分辨率的 psnr/ssim 复核。
2. 13 个样本不足以拟合多变量模型；加数据后应重跑拟合并替换 json 里的系数（不用改代码）。
3. 模型建立在 **cone 核 + 输出分辨率指标**两个前提上；换核或换指标都要重新校准。

### 自检

`LPGS.Verify --calib` 会打印 13 张样本的「预测 vs 实测 vs 建议预算」对照表。
`LPGS.Verify`（默认模式）的指纹回归仍然 **IDENTICAL** —— 加这个模型没有影响原有路径。
