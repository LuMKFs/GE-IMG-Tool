# LPGS.Quality 1.4

在本机拟合图片、比较两张同尺寸图、制作离线 A/B 盲测页，或从自己的选择中估计个人权重。Windows x64 版已带运行库。源码构建需要 Windows 和 .NET 10 SDK。所有命令直接读取本机文件，输出目录中同名结果会被覆盖。

## 快速上手

解压后在带有 `LPGS.Quality.exe` 的目录打开 PowerShell，准备一张 `art.png`。源码使用者可在仓库根目录把 `.\LPGS.Quality.exe` 替换为 `dotnet run --project LPGS.Quality -c Release --`，并把 `examples/` 改为 `LPGS.Quality/examples/`。

```powershell
.\LPGS.Quality.exe fit art.png output --shapes 1600 --max-dim 480 --kernel aa
.\LPGS.Quality.exe score output/target.png output/preview.png --out check
```

`fit` 保存以下文件。

| 文件 | 内容 |
|---|---|
| `target.png` | 实际拟合目标，包括透明边距 |
| `native.png` | 按搜索所用的核重绘 |
| `preview.png` | 独立的实心抗锯齿椭圆重绘，适合比较相同输出方式 |
| `perceptual_diff.png` | 目标与椭圆预览之间的感知误差热图 |
| `shapes.json` | 有序图元，中心与半轴使用含边距的拟合画布像素，角度为弧度，Alpha 在 0 至 1 |
| `metrics.json` | 核心版本、参数、尺寸、边距、拟合统计和 `native`、`export` 两套视觉报告 |

`shapes.json` 与 GE 导出数据集的同名文件单位不同。GE 会换算为源图像素。这里的 `preview.png` 用连续椭圆，未模拟 Lua 的坐标量化和游戏端贴图。需要核对 Lua 时，使用 GE-IMG Tool 1.3.3导出完整数据集，比较 `preview.png` 和 `lua_preview.png`。

## 拟合参数

| 参数 | 默认值 | 含义 |
|---|---|---|
| `--kernel` | `aa` | 面积抗锯齿。另有 `hard` 硬边和 `cone` 柔和渐变。后者需要支持相同衰减的渲染器 |
| `--strategy` | `detail` | 细节搜索。`classic` 使用经典搜索，限 `hard` 或 `cone` |
| `--refine` | `normal` | 标准图层精修，可改为 `high` 或 `off`，只影响细节搜索 |
| `--shapes`、`--candidates` | `1500`、`64` | 图元总预算和每步搜索预算。收敛或取消会提前结束 |
| `--max-dim` | `960` | 最长边上限。0 保留源图尺寸，仍受 4096 像素上限约束 |
| `--seed`、`--reserve` | `20261020`、`20` | 固定随机种子和第二阶段预留百分数。分区计划使用自己的份额 |
| `--alpha` | `auto` | 检测实际透明像素，也支持 `on` 或 `off` |
| `--edge-aware` | `auto` | 跟随透明模式。打开后四周各留长边的 3% 边距，抑制透明区的溢色 |
| `--matte` | `continuous` | 保留渐变。`cutout` 将阈值以下的像素视为全透明，`--alpha-threshold` 默认 128 |
| `--regions`、`--repair` | 无分区 | 传入分区文件后，默认留 0.25 给全局修补，允许 0 至 0.6 |

## 复现局部检查

以下坐标适合源码包 `docs/illustration.png` 缩放后的 960 × 540 版本。换图时请重新设置选区。`--roi` 使用左上角 x、y、宽、高四个像素数，并以 `target.png` 为准。引号可避免 PowerShell 把逗号拆开。

```powershell
.\LPGS.Quality.exe fit art.png focused --max-dim 960 --shapes 16000 --regions examples/regions.json --repair 0.25
.\LPGS.Quality.exe score focused/target.png focused/preview.png --roi "366,114,75,39" --out eyes
```

分区文件的 x、y、w、h 均为含边距画布上的归一化坐标。`share` 分配图元预算，`weight` 决定该阶段在区域中选点的概率，`sizeScale` 调整候选尺度。示例给眼睛、发丝、羽翼留出 12%、12%、11%。局部提升会消耗其他区域的预算。

## 可选的神经评估

标准分和个人分都以 100 为上限。LPIPS Alex 是无固定上限的距离，越小越接近参考图。它比较神经网络的中间特征，和标准分分开显示，不参与拟合。请用同一张参考图、同一选区、相同尺寸比较。它无法保证人物身份和文字正确。

GE 对比窗口可点「加载神经评估…」选择 `lpips-alex-v01.lpgsw`。如果文件已在 `GE_IMG_Tool.exe` 同目录的 `models` 子目录，对比窗口会自动载入。悬停查看黑白底数值，点「暂停」可停用。定额精修或 GPSS 预览时，箭头左边是调整前、右边是调整后，相同原图作参考。模型缺失时其他功能仍然可用。

```powershell
.\LPGS.Quality.exe score output/target.png output/preview.png --lpips lpips-alex-v01.lpgsw
.\LPGS.Quality.exe fit art.png new-output --max-dim 960 --shapes 1600 --lpips lpips-alex-v01.lpgsw
```

`neural.distance` 是在黑白两底合成后分别计算的均值，`black` 和 `white` 分别保存两次结果。`fit` 使用实心抗锯齿预览。`score` 传入 `--roi` 时先裁切。长边超过 960 时按面积缩小预乘色与 Alpha，短边低于 32 时向两侧延拓。`width` 和 `height` 是实际网络输入尺寸，`downsampled` 和 `edgeExtended` 标明是否缩小和补边。GE 会在遇到这些处理时显示星号。

### 权重转换

本机推理仅用 .NET 和 CPU。公开包不带第三方权重。详见 [LPIPS 原论文](https://arxiv.org/abs/1801.03924)、[官方实现](https://github.com/richzhang/PerceptualSimilarity) 和 [torchvision AlexNet](https://docs.pytorch.org/vision/stable/models/generated/torchvision.models.alexnet.html)。请按各自的使用条件取得并管理原始参数。

`export_alex.py` 是可选的一次性转换工具，需 Python 3.11 或更高版本、PyTorch 和 NumPy。可直接提供本地权重。目标文件需为新路径。

```powershell
python export_alex.py lpips-alex-v01.lpgsw --backbone alexnet-owt-7be5be79.pth --linear alex.pth
```

`--backbone` 默认使用 torch.hub 缓存中的 AlexNet ImageNet v1 权重。`--linear` 默认使用已安装的 `lpips==0.1.4` 包内的 `weights/v0.1/alex.pth`。如果希望从上游首次准备这两个参数文件，可以在单独的 Python 环境里运行以下步骤。前两行需要联网，转换和之后的评估均可离线完成。

```powershell
python -m pip install torch torchvision numpy lpips==0.1.4
python -c "from torchvision.models import alexnet, AlexNet_Weights; alexnet(weights=AlexNet_Weights.IMAGENET1K_V1)"
python export_alex.py lpips-alex-v01.lpgsw
```

转换器仅接收已知校验值的两个文件，并以 `weights_only` 方式读取。只输出五层卷积与各层距离权重，未含分类头。文件大小为 9,883,410 字节，SHA-256 为 `2ac4ef20226ddefc641f58ecd751d03217667dfab3ebee7fe0694e9020d3d161`。加载时再次校验，程序不会下载网络或执行模型文件中的代码。设置 `LPGS_TEST_ALEX` 指向此文件后，`LPGS.Tests` 会额外检查参考数值、透明度、裁切、缩放和取消。

## 算法评分与个人校准

`lpgs-visual-1` 综合三个尺度下的局部结构、轮廓梯度、Oklab 色差与较弱区域，再根据透明度重合修正，分数范围为 0 到 100。黑白底 RMSE 分开列出。`worstPatch` 按原尺度给出建议检查的区域。评分无法判断角色身份、文字含义或创作意图。它尚未使用真人群体评分标定。

以下命令以同一幅 16∶9 画作为例。也可以直接编辑 `examples/pairs.json` 指向任意两张同尺寸渲染图。清单中的路径相对于清单文件，同一作品的不同预算和裁切应使用同一 `group`。

```powershell
.\LPGS.Quality.exe fit art.png examples/hard --kernel hard --shapes 1600
.\LPGS.Quality.exe fit art.png examples/aa --kernel aa --shapes 1600
.\LPGS.Quality.exe review examples/pairs.json review.html
```

打开 `review.html`。每次打开时随机交换左右。按住空格看参考图，A 和 B 选图，T 表示接近。揭晓后将选择保存为 `lpgs-votes.json`。盲测网页内嵌图片，分享前请检查素材许可。导出的投票文件只含评估数据、分组与选择。

```powershell
.\LPGS.Quality.exe calibrate lpgs-votes.json personal
.\LPGS.Quality.exe score examples/aa/target.png examples/aa/preview.png --weights personal/weights.json
```

校准使用带正则化的成对逻辑回归，学习四个非负且总和为 1 的系数。平票不训练，至少需要一次明确选择。`personal/validation.json` 中的留一验证按作品分组，只有一组、超过 100 组或超过 5,000 次有效选择时此项为空。示例的两题同源，只能演示流程。请用多幅不同作品比较校准前后的一致率。

新版 GE 的「导入盲测偏好」可直接读取投票文件或 `weights.json`。个人分是独立的参考值，标准分和拟合过程保持不变。
