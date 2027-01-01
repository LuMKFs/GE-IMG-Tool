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
        string path = input == null ? c.Store.SourceFileOf(c.Session.Name) : Path.GetFullPath(input);
        if (!File.Exists(path))
            throw input == null ? CliFailureException.NotAvailable("会话里没有源图，无法分析",
                "先 image add <路径>，或直接用 --input <路径> 分析任意图片")
                : CliFailureException.Usage($"找不到文件: {path}");
        Bitmap bmp;
        try { bmp = new Bitmap(path); }
        catch (Exception ex)
        {
            throw new CliFailureException(ExitCode.Failed, $"无法解码图片: {ex.Message}");
        }
        using (bmp) return Build(bmp);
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

    private static object Build(Bitmap bmp)
    {
        // Keep faint outlines in the content statistics and detect partial alpha separately.
        var stats = ImageStats.Analyze(bmp, 1);
        var (transparentMode, alphaRatio) = AlphaProbe.Analyze(bmp, 255);
        bool classic = Services.Lpgs.LpgsFitBridge.UsesLegacyLpgs;
        string kernel = classic ? "hard" : "aa";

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

        var mode = new Dictionary<string, object?>
        {
            ["value"] = transparentMode ? "transparent" : "standard",
            ["reason"] = transparentMode
                ? $"原图中有 {alphaRatio:P2} 的像素带透明度。保留透明度以检查轮廓、投影与外发光。"
                : "未检测到透明像素，建议标准拟合。",
        };
        if (transparentMode && stats.VisibleRatio < .35)
        {
            mode["warning"] = $"可见像素仅占 {stats.VisibleRatio:P1}。请放大主体，在黑白底分别检查细线与透明边缘。";
            mode["warning_kind"] = "sparse_content_check_visible_regions";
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
        int fitLongEdge = Math.Max(fitSize.ScaledWidth, fitSize.ScaledHeight);
        double resFactor = Math.Clamp(fitLongEdge / 600.0, 0.6, 2.5);
        int recommendedShapes = (int)Math.Round(baseShapes * resFactor / 50.0) * 50;
        var shapes = new Dictionary<string, object?>
        {
            ["value"] = recommendedShapes,
            ["reason"] = $"类别基线 {baseShapes}（{classLabel}）× 分辨率系数 {resFactor:F2}（拟合长边 {fitLongEdge}px）。",
            ["note"] = "先看结构和主要轮廓，再看眼睛、饰品或文字。细节不足时提高预算或指定区域。",
        };
        bool edgeAware = transparentMode;
        var edgeAwareEntry = new Dictionary<string, object?>
        {
            ["value"] = edgeAware ? "on" : "off",
            ["reason"] = !edgeAware ? "不透明矩形通常不需要额外边距。"
                : classic ? "经典模式下限制跨透明边缘的候选。"
                : "四周各留 3% 透明边距，增强对越界图元的惩罚。导出前换底检查轮廓。",
            ["cost"] = edgeAware ? "拟合画布稍大。优先保留剪影可能减少内部纹理的预算。" : null,
        };
        bool alternateBg = transparentMode;
        var alternateEntry = new Dictionary<string, object?>
        {
            ["value"] = alternateBg ? "on" : "off",
            ["reason"] = classic ? "经典搜索可以交替使用黑白底来保留深浅线条。"
                : "透明模式自动在黑白底联合计算颜色与透明度，无需轮流重绘。",
            ["cost"] = alternateBg && classic ? "经典模式切换背景时会重放图元序列。" : null,
        };
        var regionPlan = new Dictionary<string, object?>
        {
            ["howto"] = "跑完全图，检查预览和误差图。用 region add 登记源图坐标，再 region fit <名> --shapes <更高目标>。",
            ["why"] = "局部精修将新增中心限制在选框，允许图元边缘越过选框。",
            ["caution"] = "选择范围尽量贴合目标。增加局部预算时也检查相邻区域是否受影响。",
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
            $"advanced set edge-aware {(edgeAware ? "on" : "off")}",
            $"advanced set alternate-bg {(alternateBg ? "on" : "off")}",
            $"advanced set kernel {kernel}",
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
        if (!classic)
        {
            commands.Insert(1, "advanced set strategy detail");
            commands.Insert(2, "advanced set matte continuous");
            commands.Insert(3, "advanced set refine normal");
        }

        return new Dictionary<string, object?>
        {
            ["image"] = new Dictionary<string, object?>
            {
                ["width"] = stats.Width,
                ["height"] = stats.Height,
                ["long_edge"] = stats.LongEdge,
                ["has_alpha"] = transparentMode,
                ["transparent_ratio"] = Math.Round(alphaRatio, 6),
                ["fully_transparent_ratio"] = Math.Round(stats.TransparentRatio, 6),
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
                ["transparent_mode"] = "任意像素 Alpha < 255",
                ["stats_scope"] = "颜色等统计仅使用 Alpha ≥ 1 的像素，transparent_ratio 计入半透明像素。",
            },
            ["recommend"] = new Dictionary<string, object?>
            {
                ["mode"] = mode,
                ["kernel"] = new { value = kernel, reason = classic ? "已加载旧版 LPGS。" : "拟合实心椭圆的像素覆盖率。" },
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
                    ["value"] = transparentMode ? "transparent" : "black",
                    ["reason"] = "由 fit mode 同步设置。",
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
                "起始预算按图像统计估计。细小文字和人脸需要单独放大确认。",
                "命令示例用于新拟合。切换拟合分辨率会清空当前图元。",
                "检查透明图时应在黑底、白底和预期使用的背景上分别查看。",
            },
        };
    }
}
