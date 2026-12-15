using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace KernelLab;

public static class Program
{
    static int MaxDim = 500;        // 与生产默认 MaxDim 一致，可被 --maxdim 覆盖
    static double Up = 1.0;         // 矢量重绘倍率（--upscale）
    static bool P2 = false;         // P2 策略：大形状铺底 → 剪枝 → 细节重投
    static int PhaseA = 0;          // P2 第一阶段层数
    static double PruneEps = 0.02;  // 可见贡献低于此值的图元判为无效
    static double CoarseScale = 1.60, CoarseFloor = 1.00;
    static double FineScale = 0.45, FineFloor = 0.45;
    static Rectangle EyeRoi = new(294, 110, 76, 20);
    static double RepairShare = 0.0;
    static int Candidates = 64;     // 与生产默认一致，可被 --cand 覆盖
    static int Mutations = 16;      // 与生产一致，可被 --mut 覆盖
    static string BgMode = "black"; // black | white | mean
    const int Seed = 20261020;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        string outDir = Arg(args, "--out") ?? "out";
        string imgDir = Arg(args, "--images") ?? "images";
        int shapes = int.TryParse(Arg(args, "--shapes"), out var sh) ? sh : 300;
        if (int.TryParse(Arg(args, "--maxdim"), out var md)) MaxDim = md;
        if (double.TryParse(Arg(args, "--upscale"), out var upv)) Up = upv;
        if (Arg(args, "--mode") == "p2") P2 = true;
        if (int.TryParse(Arg(args, "--phasea"), out var pa)) PhaseA = pa;
        if (double.TryParse(Arg(args, "--prune"), out var pe)) PruneEps = pe;
        if (double.TryParse(Arg(args, "--coarse"), out var cs)) CoarseScale = cs;
        if (double.TryParse(Arg(args, "--coarsefloor"), out var cf)) CoarseFloor = cf;
        if (double.TryParse(Arg(args, "--fine"), out var fs)) FineScale = fs;
        if (double.TryParse(Arg(args, "--finefloor"), out var ff)) FineFloor = ff;
        if (P2 && PhaseA <= 0) PhaseA = (int)(shapes * 2 / 3);

        // 眼部 ROI（拟合分辨率坐标）：2560x1440 下的 (950,355)-(1180,435) 换算到 800x450
        var eye = Arg(args, "--eye");
        string eyeArg = eye ?? "294,110,370,130";
        var ep = eyeArg.Split(',');
        if (ep.Length == 4)
        {
            var box = new Rectangle(int.Parse(ep[0]), int.Parse(ep[1]), int.Parse(ep[2]) - int.Parse(ep[0]), int.Parse(ep[3]) - int.Parse(ep[1]));
            if (eye != null) Fitter.EyeBox = box;
            EyeRoi = box;
        }
        if (double.TryParse(Arg(args, "--eyeshare"), out var es)) Fitter.EyeShare = es;
        if (double.TryParse(Arg(args, "--repair"), out var rp)) RepairShare = rp;
        if (int.TryParse(Arg(args, "--cand"), out var cnd)) Candidates = cnd;
        if (int.TryParse(Arg(args, "--mut"), out var mtn)) Mutations = mtn;
        BgMode = Arg(args, "--bg") ?? "black";
        if (double.TryParse(Arg(args, "--target-psnr"), out var tps)) Fitter.TargetPsnr = tps;
        if (Arg(args, "--fine-error") is not null) Fitter.FineSampleByEdge = false;
        if (Arg(args, "--profile") is not null) Fitter.Profile = true;
        Fitter.SizeScale = double.TryParse(Arg(args, "--size"), out var ss) ? ss : 1.0;
        // --mixed 1：线基元固定用硬边，其余用主核
        if (Arg(args, "--mixed") is not null) Fitter.LineKernel = Kernel.Hard;
        // --pair 1：把双子图元叠加（异色）纳入候选
        if (Arg(args, "--pair") is not null) Fitter.EnablePair = true;
        string? only = Arg(args, "--only");     // 只跑某些图（名字逗号分隔）
        Directory.CreateDirectory(outDir);

        var targets = BuildTargets(imgDir);
        if (only != null)
        {
            var keep = only.Split(',', StringSplitOptions.RemoveEmptyEntries);
            targets = targets.Where(t => keep.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        var kernels = new List<Kernel>
        {
            Kernel.Hard,
            Kernel.HardAARadial(),
            Kernel.HardAA(),
            Kernel.Cone(),
            Kernel.Pow(0.5),
            Kernel.Pow(0.6),
            Kernel.Pow(1.5),
            Kernel.Gauss(2.0),
            Kernel.Smooth(0.00),
            Kernel.Smooth(0.10),
            Kernel.Smooth(0.30),
        };

        // 抗锯齿专项：硬边 / 旧径向近似 / 新 sdf / 当前最优软核
        if (Arg(args, "--aa") is not null)
            kernels = new List<Kernel>
            {
                Kernel.Hard,
                Kernel.HardAARadial(),
                Kernel.HardAA(),
                Kernel.Smooth(0.10),
            };

        // 平顶宽度扫描：给"软边贴图该怎么画"一个可执行的规格
        if (Arg(args, "--sweep") != null)
            kernels = new List<Kernel>
            {
                Kernel.Hard,
                Kernel.Smooth(0.10),
                Kernel.Smooth(0.30),
                Kernel.Smooth(0.50),
                Kernel.Smooth(0.70),
                Kernel.Gauss(2.0),
            };

        // 只跑 hard + cone：给 pair 对比留出机器时间
        if (Arg(args, "--quick") != null)
            kernels = new List<Kernel> { Kernel.Hard, Kernel.Cone() };

        // 只保留名字含指定子串的核（--k cone）
        var kfilter = Arg(args, "--k");
        if (kfilter != null)
            kernels = kernels.Where(x => x.Name.Contains(kfilter, StringComparison.OrdinalIgnoreCase)).ToList();

        var rows = new List<Row>();
        Console.WriteLine($"# shapes={shapes} candidates={Candidates} mutations={Mutations} seed={Seed} maxDim={MaxDim}");
        Console.WriteLine($"{"image",-10} {"kernel",-18} {"rmse",8} {"psnr",7} {"ssim",7} {"edgeRmse",9} {"ms",7}");

        foreach (var (name, bmp) in targets)
        {
            using var _ = bmp;
            // 初始画布颜色：免费的先验，越接近图均值越省图元
            (byte b, byte g, byte r)? bgColor = BgMode.ToLowerInvariant() switch
            {
                "white" => ((byte)255, (byte)255, (byte)255),
                "mean" => MeanBg(bmp, MaxDim),
                _ => null,
            };
            // 目标图落盘（供肉眼比对）
            using (var fit0 = new Fitter(bmp, Kernel.Hard, Seed, MaxDim))
                fit0.TargetBitmap().Save(Path.Combine(outDir, $"{name}_target.png"), ImageFormat.Png);

            var tiles = new List<(string, Bitmap)>();

            foreach (var k in kernels)
            {
                var sw = Stopwatch.StartNew();
                using var f = new Fitter(bmp, k, Seed, MaxDim, bgColor);
                if (P2)
                    f.FitPruneRefit(shapes, PhaseA, Candidates, Mutations, PruneEps,
                                    CoarseScale, CoarseFloor, FineScale, FineFloor, RepairShare);
                else
                    f.Fit(shapes, Candidates, Mutations);
                double ms = sw.Elapsed.TotalMilliseconds;

                var bgc = bgColor ?? ((byte)0, (byte)0, (byte)0);
                var outBmp = Up > 1
                    ? Fitter.RenderScaled(f.Shapes, (int)Math.Round(f.Width * Up), (int)Math.Round(f.Height * Up), Up, k, bgc.b, bgc.g, bgc.r)
                    : f.ToBitmap();
                string safe = Safe(k.Name);
                outBmp.Save(Path.Combine(outDir, $"{name}_{safe}.png"), ImageFormat.Png);
                if (Arg(args, "--json") is not null)
                    File.WriteAllText(Path.Combine(outDir, $"{name}_{safe}.json"), Fitter.ShapesToJson(f.Shapes, f.Width, f.Height));

                var r = new Row(name, k.Name, f.Rmse, f.Psnr, f.EdgeRmse(), f.AppliedLayers, ms);                // 增量账 vs 全量重算：验证记账没有漂移（生产代码的 FIXES ② 就是这类漂移）
                double recomputed = f.Rmse * f.Rmse * f.Width * f.Height * 3.0;
                double drift = recomputed > 0 ? f.TotalError / recomputed : 1.0;
                if (Fitter.Profile)
                {
                    f.FlushProfile();
                    double par = ms - f.MsResync - f.MsGrid;
                    Console.WriteLine($"    [profile] 总 {ms:F0}ms | 对账 {f.MsResync:F0}ms | 网格 {f.MsGrid:F0}ms | 其余(含并行评估) {par:F0}ms"
                                    + $"  → 串行占比 {(1 - par / ms) * 100:F1}%");
                }
                rows.Add(r);
                Console.WriteLine($"{name,-10} {k.Name,-18} {r.Rmse,8:F4} {r.Psnr,7:F3} {f.Ssim(),7:F4} {r.EdgeRmse,9:F4} {ms,7:F0}  shapes={f.ShapeCount}  eye={f.RmseIn(EyeRoi.X, EyeRoi.Y, EyeRoi.Right, EyeRoi.Bottom),7:F4}");

                tiles.Add((k.Name, outBmp));
            }

            using (var fit0 = new Fitter(bmp, Kernel.Hard, Seed, MaxDim))
                tiles.Insert(0, ("target", fit0.TargetBitmap()));

            if (Up <= 1)
            {
                using var sheet = Sheet(tiles, 3);
                sheet.Save(Path.Combine(outDir, $"{name}_sheet.png"), ImageFormat.Png);
            }
            Console.WriteLine();
        }

        File.WriteAllText(Path.Combine(outDir, "results.csv"), Csv(rows));
        Console.WriteLine($"已写出 {Path.GetFullPath(outDir)}");
        return 0;
    }

    static (byte b, byte g, byte r) MeanBg(Bitmap bmp, int maxDim)
    {
        using var tmp = new Fitter(bmp, Kernel.Hard, Seed, maxDim);
        return tmp.MeanColor();
    }

    static string? Arg(string[] a, string key)
    {
        for (int i = 0; i < a.Length - 1; i++)
            if (a[i].Equals(key, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
        return null;
    }

    static string Safe(string s) => s.Replace("(", "_").Replace(")", "").Replace("=", "").Replace(".", "").Replace("-", "m");

    static string Csv(List<Row> rows)
    {
        var sb = new StringBuilder("image,kernel,rmse,psnr,edgeRmse,shapes,ms\n");
        foreach (var r in rows)
            sb.AppendLine($"{r.Image},{r.Kernel},{r.Rmse:F4},{r.Psnr:F3},{r.EdgeRmse:F4},{r.Shapes},{r.Ms:F0}");
        return sb.ToString();
    }

    internal sealed record Row(string Image, string Kernel, double Rmse, double Psnr,
                              double EdgeRmse, int Shapes, double Ms);

    // ── 测试目标图 ────────────────────────────────────────────

    static List<(string Name, Bitmap Bmp)> BuildTargets(string imgDir)
    {
        var list = new List<(string, Bitmap)>();

        // 1) 真实厚涂动漫帧：从对比图左侧原图裁出来
        var refPath = Path.Combine(imgDir, "anim_ref.jpg");
        if (File.Exists(refPath))
        {
            using var src = new Bitmap(refPath);
            var rect = new Rectangle(98, 299, 832, 468);
            var crop = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(crop))
                g.DrawImage(src, new Rectangle(0, 0, rect.Width, rect.Height), rect, GraphicsUnit.Pixel);
            list.Add(("anime", crop));
        }

        // 2) 合成赛璐璐：平涂 + 硬边 + 细描边
        list.Add(("cel", CelShade(800, 450)));

        // 3) 合成纯渐变：没有硬边
        list.Add(("grad", Gradient(800, 450)));

        // 4) 合成线稿：白底 + 抗锯齿细曲线
        list.Add(("lineart", LineArt(800, 450)));

        // 5) 真实线稿密集型立绘（用户提供）
        var alxy = Path.Combine(imgDir, "alxy.png");
        if (File.Exists(alxy)) list.Add(("alxy", new Bitmap(alxy)));

        // 6) 迭代出图用的正式底图
        var card = Path.Combine(imgDir, "card.png");
        if (File.Exists(card)) list.Add(("card", new Bitmap(card)));

        // 7) 白底平涂立绘
        var base2 = Path.Combine(imgDir, "base2.png");
        if (File.Exists(base2)) list.Add(("base2", new Bitmap(base2)));

        // 8) 8K 壁纸（暗底强高光）
        var wall = Path.Combine(imgDir, "wall.jpg");
        if (File.Exists(wall)) list.Add(("wall", new Bitmap(wall)));

        // 9) 批量图集：images\mhy\set\ 下每个文件按文件名注册为一张图
        var setDir = Path.Combine(imgDir, "mhy", "set");
        if (Directory.Exists(setDir))
            foreach (var f in Directory.GetFiles(setDir).OrderBy(x => x))
                list.Add((Path.GetFileNameWithoutExtension(f).ToLowerInvariant(), new Bitmap(f)));

        return list;
    }

    static Bitmap CelShade(int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.None;
        g.Clear(Color.FromArgb(240, 226, 210));

        using var b1 = new SolidBrush(Color.FromArgb(196, 168, 214));   // 头发
        using var b2 = new SolidBrush(Color.FromArgb(246, 214, 198));   // 皮肤
        using var b3 = new SolidBrush(Color.FromArgb(58, 48, 62));      // 深色衣服
        using var b4 = new SolidBrush(Color.FromArgb(120, 96, 150));    // 阴影

        g.FillEllipse(b1, 250, 40, 300, 300);          // 头
        g.FillEllipse(b2, 300, 120, 200, 220);         // 脸
        g.FillRectangle(b3, 250, 320, 300, 130);       // 身体
        g.FillEllipse(b4, 280, 60, 90, 120);           // 发丝阴影
        g.FillPolygon(b3, new[] { new Point(250, 320), new Point(550, 320), new Point(400, 450) }); // 三角

        using var pen = new Pen(Color.FromArgb(26, 22, 30), 2f);
        g.DrawEllipse(pen, 250, 40, 300, 300);
        g.DrawEllipse(pen, 300, 120, 200, 220);
        g.DrawLine(pen, 250, 320, 550, 320);
        using var thin = new Pen(Color.FromArgb(26, 22, 30), 1f);
        for (int i = 0; i < 6; i++)
            g.DrawLine(thin, 300 + i * 32, 130, 296 + i * 32, 300);
        return bmp;
    }

    static Bitmap Gradient(int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        using (var lin = new LinearGradientBrush(new Rectangle(0, 0, w, h),
                   Color.FromArgb(40, 60, 110), Color.FromArgb(230, 190, 120), 20f))
            g.FillRectangle(lin, 0, 0, w, h);
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(180, 60, 420, 340);
            using var pg = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(255, 236, 200),
                SurroundColors = new[] { Color.FromArgb(90, 40, 70) },
            };
            g.FillEllipse(pg, 180, 60, 420, 340);
        }
        return bmp;
    }

    static Bitmap LineArt(int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);
        using var fill = new SolidBrush(Color.FromArgb(214, 226, 240));
        g.FillRectangle(fill, 120, 90, 560, 280);

        using var pen = new Pen(Color.FromArgb(20, 20, 24), 2.5f);
        using var path = new GraphicsPath();
        path.AddBezier(140, 360, 260, 120, 420, 420, 660, 160);
        path.AddBezier(140, 160, 300, 420, 460, 120, 660, 360);
        g.DrawPath(pen, path);
        using var thin = new Pen(Color.FromArgb(20, 20, 24), 1.2f);
        for (int i = 0; i < 9; i++)
            g.DrawLine(thin, 150 + i * 60, 120, 190 + i * 60, 340);
        return bmp;
    }

    // ── 拼版 ──────────────────────────────────────────────────

    static Bitmap Sheet(List<(string Label, Bitmap Bmp)> tiles, int cols)
    {
        int tw = tiles[0].Bmp.Width, th = tiles[0].Bmp.Height;
        int rows = (tiles.Count + cols - 1) / cols;
        const int pad = 6, labelH = 18;
        var sheet = new Bitmap(cols * tw + (cols + 1) * pad, rows * (th + labelH) + (rows + 1) * pad,
                               PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(sheet);
        g.Clear(Color.FromArgb(24, 24, 28));
        using var font = new Font("Consolas", 10f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.White);
        for (int i = 0; i < tiles.Count; i++)
        {
            int cx = i % cols, cy = i / cols;
            int x = pad + cx * (tw + pad), y = pad + cy * (th + labelH + pad);
            g.DrawImage(tiles[i].Bmp, x, y + labelH, tw, th);
            g.DrawString(tiles[i].Label, font, brush, x, y);
        }
        return sheet;
    }
}
