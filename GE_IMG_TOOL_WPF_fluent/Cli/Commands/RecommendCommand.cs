using System.IO;
using System.Drawing;
using System.Text.Json;

namespace GE_IMG_Tool.Cli;

/// <summary>
/// <c>fit recommend</c>：看源图的客观特征，给出拟合参数的**起点建议**与理由。
/// </summary>
/// <remarks>
/// <para>
/// 存在的理由：参数组合太多（模式、分辨率、图元数、候选数、几个开关），让 agent 靠试错找起点
/// 代价很高；而"这张图大致属于哪一类、因此该从哪儿起步"是能从图上客观估出来的。
/// </para>
/// <para>
/// <b>它给的是资源规划建议，不是质量结论。</b>所有阈值都写在输出里，agent 可以不同意并自行调整；
/// 最终是否达标仍由视觉判断（方案 原则 E 与 §5.4）。
/// </para>
/// <para>
/// 建议的数值来自 §9.9 的实测（5 张二次元 CG × 三档扫描）与 §9.2 的分辨率原则；
/// 语料扩充后这张表应当跟着更新。
/// </para>
/// </remarks>
internal static class RecommendCommand
{
    public static object? Run(CliContext c)
    {
        c.EnsureNoExtraArgs();

        var input = c.Invocation.Opt("input");
        Bitmap bmp;

        if (true)
        {
            if (input != null)
            {
                var path = Path.GetFullPath(input);
                if (!File.Exists(path))
                    throw CliFailureException.Usage($"找不到文件: {path}");
                try
                {
                    bmp = new Bitmap(path);
                }
                catch (Exception ex)
                {
                    throw new CliFailureException(ExitCode.Failed, $"无法解码图片: {ex.Message}");
                }
            }
            else
            {
                var stored = c.Store.SourceFileOf(c.Session.Name);
                if (!File.Exists(stored))
                    throw CliFailureException.NotAvailable("会话里没有源图，无法分析",
                        "先 image add <路径>，或直接用 --input <路径> 分析任意图片");
                try
                {
                    bmp = new Bitmap(stored);
                }
                catch (Exception ex)
                {
                    throw new CliFailureException(ExitCode.Failed, $"无法解码源图: {ex.Message}");
                }
            }

            using (bmp)
            {
                return Build(c, bmp);
            }
        }
    }

    // ── 候选区域：按"边缘密度热点"挑，给出现成坐标与命令 ──
    //
    // 为什么做这个：agent 拿到 region_plan 之后，下一步是"看图找最不满意的区域"，
    // 但让模型从图里估坐标很容易错（我第一次就把拟合分辨率当成源图像素，区域里一个图元都没有）。
    // 这里用纯客观信号（亮度梯度）把"图里最费图元的地方"标出来，坐标直接是源图像素，
    // 命令可以直接粘贴。**它不认语义**：脸通常落在这里面，但需要 agent 自己看图确认。
    private static List<Dictionary<string, object?>> ComputeHotRegions(Bitmap bmp, int maxRegions = 4)
    {
        var result = new List<Dictionary<string, object?>>();
        if (bmp.Width < 16 || bmp.Height < 16) return result;

        const int SampleLongEdge = 240;
        double k = Math.Min(1.0, SampleLongEdge / (double)Math.Max(bmp.Width, bmp.Height));
        int sw = Math.Max(8, (int)Math.Round(bmp.Width * k));
        int sh = Math.Max(8, (int)Math.Round(bmp.Height * k));

        using var small = new Bitmap(sw, sh);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(bmp, 0, 0, sw, sh);
        }

        var lum = new double[sw * sh];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                var px = small.GetPixel(x, y);
                lum[y * sw + x] = (0.299 * px.R + 0.587 * px.G + 0.114 * px.B) / 255.0;
            }

        // 近似方形的瓦片网格
        const int TileCols = 8;
        int tileW = Math.Max(1, sw / TileCols);
        int tileH = Math.Max(1, (int)Math.Round(tileW * (double)bmp.Height / bmp.Width));
        int cols = Math.Max(1, (sw + tileW - 1) / tileW);
        int rows = Math.Max(1, (sh + tileH - 1) / tileH);

        var score = new double[cols * rows];
        for (int ty = 0; ty < rows; ty++)
            for (int tx = 0; tx < cols; tx++)
            {
                double sum = 0;
                int n = 0;
                for (int y = ty * tileH; y < Math.Min(sh, (ty + 1) * tileH); y++)
                    for (int x = tx * tileW; x < Math.Min(sw, (tx + 1) * tileW); x++)
                    {
                        double gx = (x + 1 < sw ? lum[y * sw + x + 1] : lum[y * sw + x])
                                  - (x > 0 ? lum[y * sw + x - 1] : lum[y * sw + x]);
                        double gy = (y + 1 < sh ? lum[(y + 1) * sw + x] : lum[y * sw + x])
                                  - (y > 0 ? lum[(y - 1) * sw + x] : lum[y * sw + x]);
                        sum += Math.Sqrt(gx * gx + gy * gy);
                        n++;
                    }
                score[ty * cols + tx] = n > 0 ? sum / n : 0;
            }

        double mean = score.Average();
        if (mean <= 1e-6) return result;

        // 阈值取平均的 2 倍：照片类图片处处是边，阈值低会把整张图连成一块
        double threshold = mean * 2.0;

        // 连通域合并：把相邻的热瓦片并成一块，同时记住这块里最热的瓦片
        var visited = new bool[score.Length];
        var blobs = new List<(int X0, int Y0, int X1, int Y1, double Score, int HotIndex)>();
        for (int i = 0; i < score.Length; i++)
        {
            if (visited[i] || score[i] < threshold) continue;
            int bx0 = i % cols, by0 = i / cols, bx1 = bx0, by1 = by0;
            double best = score[i];
            double hotSum = 0;
            int hotCount = 0;
            int hot = i;
            var queue = new Queue<int>();
            queue.Enqueue(i);
            visited[i] = true;
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                int cx = cur % cols, cy = cur / cols;
                if (score[cur] > best) { best = score[cur]; hot = cur; }
                hotSum += score[cur];
                hotCount++;
                bx0 = Math.Min(bx0, cx); by0 = Math.Min(by0, cy);
                bx1 = Math.Max(bx1, cx); by1 = Math.Max(by1, cy);
                foreach (var (nx, ny) in new[] { (cx - 1, cy), (cx + 1, cy), (cx, cy - 1), (cx, cy + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= cols || ny >= rows) continue;
                    int ni = ny * cols + nx;
                    if (visited[ni] || score[ni] < threshold) continue;
                    visited[ni] = true;
                    queue.Enqueue(ni);
                }
            }
            // 用"这块里热瓦片的均值"排序：大而均匀的热区应当排在"暗区里一个亮点"前面
            blobs.Add((bx0, by0, bx1, by1, hotCount > 0 ? hotSum / hotCount : best, hot));
        }

        if (blobs.Count == 0) return result;

        int longEdge = Math.Max(bmp.Width, bmp.Height);
        int maxBoxSide = (int)(longEdge * 0.30);     // 单块不超过长边的 30%

        // 块太大就围绕"最热的那个瓦片"收紧：整个连通域可能是"处处有细节"，
        // 直接把它的包围盒当 ROI 会把图元撒得到处都是（实测一张插画会框到 41% 的画幅）
        List<(int X, int Y, int W, int H, double Score, int Tiles)> boxes = new();
        foreach (var b in blobs.OrderByDescending(x => x.Score))
        {
            int x0 = b.X0, y0 = b.Y0, x1 = b.X1, y1 = b.Y1;
            double w = (x1 - x0 + 1) * (double)tileW / k;
            double h = (y1 - y0 + 1) * (double)tileH / k;
            if (w > maxBoxSide || h > maxBoxSide)
            {
                int hx = b.HotIndex % cols, hy = b.HotIndex / cols;
                double cx = (hx + 0.5) * tileW / k;
                double cy = (hy + 0.5) * tileH / k;
                int side = Math.Min(maxBoxSide, Math.Max(bmp.Width, bmp.Height));
                x0 = (int)(cx - side / 2.0);
                y0 = (int)(cy - side / 2.0);
                w = side;
                h = side;
            }
            int ix = Math.Max(0, x0);
            int iy = Math.Max(0, y0);
            int iw = (int)Math.Min(bmp.Width - ix, w);
            int ih = (int)Math.Min(bmp.Height - iy, h);
            if (iw < 8 || ih < 8) continue;
            boxes.Add((ix, iy, iw, ih, b.Score, 1));
        }

        // 若阈值太狠、只切出一块，再补一块"次热且不与它重叠"的，保证有得选
        if (boxes.Count == 1)
        {
            int hx = 0, hy = 0;
            double bestScore = 0;
            var first = boxes[0];
            for (int ty = 0; ty < rows; ty++)
                for (int tx = 0; tx < cols; tx++)
                {
                    int i2 = ty * cols + tx;
                    if (score[i2] <= bestScore) continue;
                    double cx = (tx + 0.5) * tileW / k, cy = (ty + 0.5) * tileH / k;
                    if (cx >= first.X && cx <= first.X + first.W &&
                        cy >= first.Y && cy <= first.Y + first.H) continue;
                    bestScore = score[i2];
                    hx = tx; hy = ty;
                }
            if (bestScore > 0)
            {
                int side = (int)(longEdge * 0.24);
                int cx = (int)((hx + 0.5) * tileW / k);
                int cy = (int)((hy + 0.5) * tileH / k);
                int ix = Math.Max(0, Math.Min(bmp.Width - side, cx - side / 2));
                int iy = Math.Max(0, Math.Min(bmp.Height - side, cy - side / 2));
                int iw = Math.Min(side, bmp.Width - ix);
                int ih = Math.Min(side, bmp.Height - iy);
                if (iw >= 8 && ih >= 8) boxes.Add((ix, iy, iw, ih, bestScore, 1));
            }
        }

        // 越大越少：只留最热的前 N 块
        foreach (var b in boxes.OrderByDescending(x => x.Score).Take(maxRegions))
        {
            int idx = result.Count + 1;
            string name = $"hot{idx}";
            double ratio = b.Score / mean;
            result.Add(new Dictionary<string, object?>
            {
                ["name"] = name,
                ["roi"] = new[] { b.X, b.Y, b.W, b.H },
                ["edge_score"] = Math.Round(ratio, 2),
                ["why"] = $"这块的亮度梯度是画面平均的 {ratio:F1} 倍——通常是五官、发丝、高光或轮廓所在",
                ["command"] = $"region add {name} {b.X},{b.Y},{b.W},{b.H} --kind detail",
                ["next"] = $"region report {name}  然后  region fit {name} --shapes <更高的总目标>",
            });
        }

        return result;
    }

    private static object? Build(CliContext c, Bitmap bmp)
    {
        var stats = ImageStats.Analyze(bmp, c.Engine.Settings.AlphaThreshold);
        var fit = FittingEngine.ComputeFitSize(stats.Width, stats.Height,
            new FittingSettings { MaxDim = 0 });   // 以"不缩放"为参照看原图尺寸

        // ── 分类（阈值全部写在输出里，便于 agent 判断是否同意）──
        // 分类只用**两个稳健信号**：
        //   · 主色占比 TopColorShare —— 有压倒性主色 = 平涂/色板简单；分摊到很多桶 = 连续色调
        //   · 边缘密度 EdgeDensity   —— 高 = 线稿/文字/细节多
        // 早先只看 flat_ratio，把"平滑渐变"也当成了"平涂"（厚涂插画因此被误判、图元数给少）。
        string classId, classLabel, classWhy;
        bool fewColors = stats.DistinctColors <= 32;
        bool flatArt = stats.TopColorShare >= 0.10 && stats.FlatRatio >= 0.35;
        bool continuous = stats.EdgeDensity >= 0.08 && stats.TopColorShare < 0.10;

        if ((stats.EdgeDensity >= 0.20 && stats.DistinctColors <= 96) || fewColors)
        {
            classId = "graphic";
            classLabel = "图形/文字/UI（边缘锐利、色板极小）";
            classWhy = $"颜色只有 {stats.DistinctColors} 种、边缘密度 {stats.EdgeDensity:P0}"
                     + "——典型是 logo、文字、扁平图标或界面截图。这类对边缘锐度最敏感。";
        }
        else if (flatArt)
        {
            classId = "flat";
            classLabel = "平涂/赛璐璐（大片色块 + 轮廓线）";
            classWhy = $"主色就占了可见像素的 {stats.TopColorShare:P0}、平坦区 {stats.FlatRatio:P0}"
                     + "——有压倒性主色的纯色块配清晰轮廓，是 UGC 素材的典型形态。";
        }
        else if (continuous)
        {
            classId = "photo";
            classLabel = "照片/厚涂（连续色调）";
            classWhy = $"主色占比仅 {stats.TopColorShare:P0}（颜色分摊在大量色阶上）、"
                     + $"边缘密度 {stats.EdgeDensity:P0}"
                     + "——没有纯色块，全是渐变与细节。";
        }
        else
        {
            classId = "mixed";
            classLabel = "混合/插画（有平涂也有渐变）";
            classWhy = $"主色占比 {stats.TopColorShare:P0}、平坦区 {stats.FlatRatio:P0}、"
                     + $"边缘密度 {stats.EdgeDensity:P0}——介于纯平涂与照片之间。";
        }

        // ── 模式 ──
        bool transparentMode = stats.HasAlpha && stats.TransparentRatio >= 0.02;
        // 有透明通道就必须用透明底，理由不是"省图元"，而是**只有它能让黑色内容被画出来**：
        // 标准模式下透明区在目标里是黑色，算法会为了匹配它把画布涂满黑，
        // 于是黑色内容落在黑底上 → 误差为 0 → 永远不会被画成图元（logo 实测：黑字整个消失）。
        // 实测还发现它会把白画布也涂黑，所以"设个白底"救不了。
        var mode = new Dictionary<string, object?>
        {
            ["value"] = transparentMode ? "transparent" : "standard",
            ["reason"] = transparentMode
                ? $"有 {stats.TransparentRatio:P1} 的透明像素。**必须**用透明底——"
                  + "标准模式会把透明区当黑色内容去匹配，结果把画布涂黑，黑色内容因此永远不会被画成图元"
                : (stats.HasAlpha
                    ? "虽然有 alpha 通道，但透明像素不足 2%（基本是不透明图）——用标准拟合"
                    : "没有透明通道——透明底模式是给已抠好的透明 PNG 用的，这里用标准拟合"),
        };

        if (transparentMode && stats.VisibleRatio < 0.35)
        {
            mode["warning"] = $"这张图只有 {stats.VisibleRatio:P0} 的像素是可见内容（其余透明），"
                + "属于稀疏内容。实测这种内容在透明底模式下会明显变慢（同一张图 200 图元，"
                + "标准模式 3~4 秒跑完、透明底 60 秒只到 145 个）。根因已定位："
                + "拟合主循环把「每帧尝试多少步」当成进度，而透明底模式下绝大多数候选"
                + "因误差口径不一致而「无增益」，被否决的步照样吃掉每帧的额度，"
                + "时间被固定帧延迟放大几十倍。**修复方案已量测（1.8 秒跑满、rmse 10.4）"
                + "但尚未合入**，属于引擎核心改动。当前缓解："
                + "① 提高 max-dim（让细内容在拟合分辨率下更粗）；"
                + "② 目标图元数给足、别用超时截断；③ 用 region fit 把预算集中到内容上";
            mode["warning_kind"] = "sparse_content_slow_transparent_mode";
        }

        // ── 拟合分辨率：按 §9.2"最细特征在拟合分辨率下 ≥2-3px"──
        int recommendedMaxDim;
        string maxDimReason;
        if (stats.EdgeDensity >= 0.18) { recommendedMaxDim = 1200; maxDimReason = "边缘极密（细线/文字多），需要更高分辨率才能留住细结构"; }
        else if (stats.EdgeDensity >= 0.10) { recommendedMaxDim = 1000; maxDimReason = "边缘较多（有明显描边/细线），建议比默认 500 高一档"; }
        else if (stats.EdgeDensity >= 0.05) { recommendedMaxDim = 800; maxDimReason = "边缘量中等，800 通常够用"; }
        else { recommendedMaxDim = 600; maxDimReason = "边缘很少（大片柔和过渡），不需要高分辨率"; }

        if (recommendedMaxDim > stats.LongEdge)
        {
            recommendedMaxDim = 0;   // 0 = 不缩放，直接用原图
            maxDimReason += $"；原图长边只有 {stats.LongEdge}px，未超过该值，直接不缩放（max-dim 0）";
        }

        var fitSize = FittingEngine.ComputeFitSize(stats.Width, stats.Height,
            new FittingSettings { MaxDim = recommendedMaxDim });

        // ── 起始图元数：按类别定基线，再按拟合分辨率缩放 ──
        int baseShapes = classId switch
        {
            "graphic" => 300,
            "flat" => 400,
            "mixed" => 600,
            // 连续色调（立绘/厚涂）保持 800。
            // 这不是拍脑袋：立绘实测（边缘感知）300 只够立住剪影、**1150 左右结构+细节都可用**、
            // 再往上收益递减。而下面那个 1.42 的分辨率系数正好把 800 抬到 1150 附近，
            // 所以这里改成"见测量就把基线调大"反而会过头（会推到 1700）。见 §9.10。
            _ => 800,
        };
        double resFactor = Math.Clamp(fitSize.ScaledWidth / 600.0, 0.6, 2.5);
        int recommendedShapes = (int)Math.Round(baseShapes * resFactor / 50.0) * 50;

        var shapes = new Dictionary<string, object?>
        {
            ["value"] = recommendedShapes,
            ["reason"] = $"类别基线 {baseShapes}（{classLabel}）× 分辨率系数 {resFactor:F2}"
                       + $"（拟合长边 {fitSize.ScaledWidth}px / 600px）",
            ["note"] = "这是**起点**，不是终点。立绘（919×1080、52.7% 透明、边缘感知）实测档位："
                       + "300 = 只立住剪影、800 = 结构可用但脸和发丝还糊、1200 = 内部细节追平"
                       + "「不开边缘感知」的水平。花的是时间（1200 约 100 秒，300 约 22 秒），所以要按用途取："
                       + "只要剪影可用就 800 起；要合成特写就 1200 起，或跑完 800 后用区域再拟合（见 region_plan）",
        };

        // ── 开关 ──
        bool edgeAware = transparentMode && stats.EdgeDensity >= 0.10;
        var edgeAwareEntry = new Dictionary<string, object?>
        {
            ["value"] = edgeAware ? "on" : "off",
            ["reason"] = edgeAware
                ? "透明底 + 边缘较多时，边缘感知能避免图元跨出边界，值得开"
                : (transparentMode ? "边缘不多，开它的收益有限" : "标准拟合模式下它不适用"),
            ["cost"] = edgeAware
                ? "开了之后候选尺寸受边界限制，只能用更小的图元——覆盖同样面积需要更多图元"
                : null,
            ["tradeoff_measured"] = edgeAware
                ? "**同图元数对照**（立绘 919×1080、52.7% 透明、800 图元，唯一变量是它）："
                  + "不开 rmse 30.40、引擎耗时 159 秒、轮廓明显溢出（头顶与右下有大块圆越出剪影）；"
                  + "开了 rmse 33.20、45 秒、紧贴剪影无溢出。"
                  + "即开了之后 rmse 差约 9%，但**快 3.5 倍**（被否决的候选不花评估成本），"
                  + "而且溢出在图元数提高后不会再回来——1200 图元时开了的 rmse 26.93 已经优于"
                  + "不开的 800（30.40）。立绘要合成到别的背景上，溢出就是可见缺陷，所以**必须开**"
                : null,
        };

        // 判据是"图里有没有**深色内容**"，不是"背景是不是深色"——这是早先搞错的地方：
        // 黑白交替要解决的是深色内容在黑画布上不可见（引擎里透明底也是填黑的），
        // 和有没有背景无关，透明 logo 恰恰是黑字最多的情况。
        // 加一道分辨率上限：交替会周期性全量重放历史图元，开销随尺寸放大。
        bool alternateBg = stats.DarkRatio >= 0.25 && fitSize.ScaledWidth <= 900;
        var alternateEntry = new Dictionary<string, object?>
        {
            ["value"] = alternateBg ? "on" : "off",
            ["reason"] = alternateBg
                ? $"可见像素里有 {stats.DarkRatio:P0} 是深色**内容**——黑画布下这些内容误差为 0、"
                  + "永远不会被画成图元（logo 实测：黑字整个消失）。黑白交替让深色区与浅色区都被覆盖"
                : (stats.DarkRatio >= 0.25
                    ? $"暗像素占 {stats.DarkRatio:P0} 确实偏多，但拟合分辨率 {fitSize.ScaledWidth}px 偏大，"
                      + "黑白交替的开销随尺寸放大，建议先不开、量测后再决定"
                    : $"暗像素只占 {stats.DarkRatio:P0}，没有深色盲区问题"),
            ["cost"] = alternateBg ? "它会周期性全量重放历史图元，是已知的慢路径（§1.2）" : null,
            ["gate"] = "可见像素中暗像素 ≥25%（有深色内容）且拟合长边 ≤900",
        };

        // ── 预算怎么加更划算：定向 vs 均匀（实测）──
        // 这是"语义区域驱动预算分配"第一次拿到量化证据：同一块区域，
        // 定向加 300 个图元的收益是均匀加 400 个的近 5 倍。
        var regionPlan = new Dictionary<string, object?>
        {
            ["measured"] = "立绘人脸区实测：均匀从 800 加到 1200 图元（+400），该区 pixel_diff 0.0758→0.0676（−11%）；"
                           + "把人脸登记成区域后只加 300 个图元（region fit face --shapes 1100），"
                           + "该区 0.0812→0.0401（**−51%**）",
            ["howto"] = "全局跑到目标 → 看图找出最不满意的**具体区域** → region add 登记（坐标用 image view --grid 读）"
                        + " → region fit <名> --shapes <更高目标>",
            ["why"] = "区域拟合把候选**完全限制在 ROI 内**并且用更小的图元（尺寸 ×0.4），"
                      + "所以同样数量的图元全落在这块上；均匀增加则会按面积铺开，大头花在平色区",
            ["caution"] = "① 必须在全局跑满之后做（§9.8：全局没立住就做区域会把整体做坏）；"
                          + "② ROI 要贴紧目标——区域内是均匀采样，框大了会把图元撒到无关处",
        };

        int candidates = recommendedShapes >= 800 ? 48 : 64;
        var candidatesEntry = new Dictionary<string, object?>
        {
            ["value"] = candidates,
            ["reason"] = recommendedShapes >= 800
                ? "图元数目标偏大，候选数降到 48 控制总时长"
                : "默认 64；若嫌慢先降到 32（精度略降）",
        };

        // ── 可直接照做的命令序列（顺序按 §9.4：先全局铺满，再谈细节）──
        var hotRegions = ComputeHotRegions(bmp);
        var commands = new List<string>
        {
            $"fit mode {(transparentMode ? "transparent" : "standard")}",
            $"advanced set max-dim {recommendedMaxDim}",
            $"advanced set candidates {candidates}",
            $"fit shapes {recommendedShapes}",
            "fit start --until full --ack-high-res",
            "inspect --out r1 --mode split      # 看图判断，别只看数字",
            "# 看图后若只有某块不满意，别急着整体加图元——定向更划算（见 region_plan）：",
            "#   region add <名> <x,y,w,h> --kind <语义>   →   region fit <名> --shapes <更高目标>",
        };
        if (hotRegions.Count > 0)
        {
            commands.Add($"# 坐标不用自己估：region_candidates 已按边缘密度算好，第一条是 {hotRegions[0]["name"]}");
            commands.Add($"# {(string)hotRegions[0]["command"]!}");
        }
        if (edgeAware) commands.Insert(3, "advanced set edge-aware on");
        if (alternateBg) commands.Insert(3, "advanced set alternate-bg on");

        return new Dictionary<string, object?>
        {
            ["image"] = new Dictionary<string, object?>
            {
                ["width"] = stats.Width,
                ["height"] = stats.Height,
                ["long_edge"] = stats.LongEdge,
                ["has_alpha"] = stats.HasAlpha,
                ["transparent_ratio"] = Math.Round(stats.TransparentRatio, 4),
                ["edge_density"] = Math.Round(stats.EdgeDensity, 4),
                ["flat_ratio"] = Math.Round(stats.FlatRatio, 4),
                ["distinct_colors"] = stats.DistinctColors,
                ["top_color_share"] = Math.Round(stats.TopColorShare, 4),
                ["visible_ratio"] = Math.Round(stats.VisibleRatio, 4),
                ["dark_ratio"] = Math.Round(stats.DarkRatio, 4),
                ["mean_luma"] = Math.Round(stats.MeanLuma, 4),
            },
            ["class"] = new Dictionary<string, object?>
            {
                ["id"] = classId,
                ["label"] = classLabel,
                ["why"] = classWhy,
            },
            ["thresholds_used"] = new Dictionary<string, object?>
            {
                ["graphic"] = "(edge_density ≥ 0.20 且 distinct_colors ≤ 96) 或 distinct_colors ≤ 32",
                ["flat"] = "top_color_share ≥ 0.10 且 flat_ratio ≥ 0.35",
                ["photo"] = "edge_density ≥ 0.08 且 top_color_share < 0.10",
                ["transparent_mode"] = "has_alpha 且 transparent_ratio ≥ 0.02",
                ["stats_scope"] = "所有统计只算可见像素（alpha ≥ AlphaThreshold），透明区不计入——"
                                  + "否则透明区在缓冲里的黑色会把整图带偏成'深色为主'",
            },
            ["recommend"] = new Dictionary<string, object?>
            {
                ["mode"] = mode,
                ["max-dim"] = new Dictionary<string, object?>
                {
                    ["value"] = recommendedMaxDim,
                    ["reason"] = maxDimReason,
                    ["fit_resolution"] = new[] { fitSize.ScaledWidth, fitSize.ScaledHeight },
                },
                ["shapes"] = shapes,
                ["candidates"] = candidatesEntry,
                ["region_plan"] = regionPlan,
                ["edge-aware"] = edgeAwareEntry,
                ["alternate-bg"] = alternateEntry,
                ["bg-color"] = new Dictionary<string, object?>
                {
                    ["value"] = "black（保持默认）",
                    ["reason"] = "透明底模式下透明区不会被涂色，改底色没有意义；"
                               + "标准模式下透明区会被涂黑，改底色也救不了黑色内容",
                },
            },
            ["commands"] = commands,
            // 现成的候选区域（源图像素坐标）。工具不认语义，只认"这里最费图元"。
            ["region_candidates"] = hotRegions,
            ["region_candidates_note"] =
                "按亮度梯度（边缘密度）挑的热点，坐标已是**源图像素**，命令可直接粘贴。"
                + "它不认语义：脸/五官通常落在里面，但要自己看图确认再决定 kind 叫什么",
            ["caveats"] = new List<string>
            {
                "这些是**资源规划**建议，不是质量结论——达标与否只看图（原则 E、§5.4）",
                "起始图元数偏保守：§9.9 实测 400 个对二次元 CG 只是「接近可用」",
                "先 fit start --until full 把全局跑满，再考虑区域操作；"
                + "全局没跑满就做区域操作会把整体做坏（§9.8）",
                "建议数值来自 §9.9 的 5 张 CG 实测 + §9.10 的立绘档位实测，语料扩充后应重新标定",
                "**别去调 reserve-ratio**：立绘 800 图元下实测 20/35/50 三档 rmse 33.20/32.51/33.35，"
                + "差异在噪声范围内（±1.3%）。它是为「大图元铺结构 vs 小图元补细节」设计的，"
                + "但这张图两个阶段都在干活，改分配比例没有净收益。图元总数才是有效旋钮",
            },
        };
    }
}
