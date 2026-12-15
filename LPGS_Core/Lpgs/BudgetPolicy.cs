using System.Text.Json;

namespace GE_IMG_Tool;

/// <summary>与 <c>Cli.ImageStats</c> 同口径的内容统计量（阈值一致，可互相替换）。</summary>
public sealed record ContentStats(
    double EdgeDensity,
    double FlatRatio,
    int DistinctColors,
    double TopColorShare,
    double DarkRatio,
    double MeanLuma,
    double TransparentRatio = 0.0);

/// <summary>预算建议。</summary>
/// <param name="FitMaxDim">建议的拟合长边。</param>
/// <param name="MaxShapes">建议的图元上限。</param>
/// <param name="PredictedPsnr">按参考配置预测的输出分辨率 PSNR。</param>
/// <param name="Verdict">ok / below_target / beyond_cap。</param>
/// <param name="Reason">人话解释，可直接显示在 UI 上。</param>
public sealed record BudgetPlan(
    int FitMaxDim,
    int MaxShapes,
    double PredictedPsnr,
    string Verdict,
    string Reason);

/// <summary>
/// 把"这张图该给多少分辨率、多少图元"从拍脑袋变成一个可持久化的策略。
/// <para>
/// 数据来源：<c>Calibration/lpgs-calibration-v1.json</c>（内嵌资源，13 张样本）。
/// 模型是一个单变量线性回归：<c>psnr = a + b·edgeDensity</c>，R²=0.86、Spearman=-0.87，
/// 残差典型 ±1.5 dB、最差 ±2.8 dB。
/// </para>
/// <para>
/// <b>它只负责给一个起点预算</b>，不是质量保证。真实出图请用输出分辨率的 psnr/ssim 复核，
/// 并把结果回填进校准数据、重新拟合系数（见 <c>Recommend</c> 的返回值说明）。
/// </para>
/// </summary>
public static class BudgetPolicy
{
    const string ResourceName = "lpgs-calibration-v1.json";

    sealed record Limits(int MinShapes, int MaxShapes, int CautionShapes);
    sealed record Ref(int FitMaxDim, int Shapes);

    static readonly object Gate = new();
    static bool _loaded;
    static Limits _limits = new(4000, 200000, 5000);
    static Ref _ref = new(800, 24000);
    static double _a = 32.30, _b = -26.96, _dbPerDoubling = 1.1;

    /// <summary>校准文件是否成功加载（false 时用的是代码内置默认值）。</summary>
    public static bool Loaded { get { Ensure(); return _loaded; } }

    static void Ensure()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            try
            {
                var asm = typeof(BudgetPolicy).Assembly;
                using var s = asm.GetManifestResourceStream(ResourceName);
                if (s != null)
                {
                    using var doc = JsonDocument.Parse(s);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("limits", out var lim))
                        _limits = new Limits(
                            lim.GetProperty("minShapes").GetInt32(),
                            lim.GetProperty("maxShapes").GetInt32(),
                            lim.GetProperty("cautionShapes").GetInt32());

                    if (root.TryGetProperty("reference", out var r))
                        _ref = new Ref(r.GetProperty("fitMaxDim").GetInt32(),
                                       r.GetProperty("shapes").GetInt32());

                    if (root.TryGetProperty("difficultyModel", out var dm))
                    {
                        _a = dm.GetProperty("a").GetDouble();
                        _b = dm.GetProperty("b").GetDouble();
                    }

                    if (root.TryGetProperty("budgetScaling", out var bs))
                        _dbPerDoubling = bs.GetProperty("dbPerDoubling").GetDouble();
                }
            }
            catch
            {
                // 校准文件损坏时退回内置默认值——预算建议是"锦上添花"，不该让拟合失败
            }
            _loaded = true;
        }
    }

    /// <summary>
    /// 给一张图一个起点预算。
    /// </summary>
    /// <param name="stats">内容统计量（应用侧用 ImageStats.Analyze 得到）。</param>
    /// <param name="targetPsnr">目标：输出分辨率下的 PSNR（dB）。默认 28。</param>
    /// <param name="outputWidth">最终输出宽度（像素）。默认 2560。</param>
    public static BudgetPlan Recommend(ContentStats stats, double targetPsnr = 28.0, int outputWidth = 2560)
    {
        Ensure();

        double edge = Math.Clamp(stats.EdgeDensity, 0.0, 1.0);
        double predicted = _a + _b * edge;

        // 需要的图元数：以参考配置为基线，按 1.1 dB/倍频程外推
        double need = _ref.Shapes * Math.Pow(2.0, (targetPsnr - predicted) / _dbPerDoubling);
        int shapes = (int)Math.Round(need);
        shapes = Math.Clamp(shapes, _limits.MinShapes, _limits.MaxShapes);

        // 分辨率：只在【实测过的两档】800 / 1600 之间选，不插中间值（中间档没测过，不能推荐）。
        // 依据：24k 图元时 1600 比 800 高 0.9~4.4 dB；6k 图元时 1600 反而更差（覆盖被稀释）。
        int fitDim;
        string resNote;
        if (shapes >= _ref.Shapes && outputWidth >= 2560)
        {
            fitDim = Math.Min(1600, outputWidth);
            resNote = $"图元充足（{shapes}），拟合分辨率用 1600（实测比 800 再高 0.9~4.4 dB）";
        }
        else
        {
            fitDim = 800;
            resNote = $"图元 {shapes} 未达 {_ref.Shapes}，拟合分辨率维持 800 —— 此时提高分辨率会稀释覆盖度，肉眼反而更糊";
        }

        string verdict;
        string reason;
        if (need > _limits.MaxShapes)
        {
            verdict = "beyond_cap";
            reason = $"按内容密度外推需要约 {need / 1000:F0}k 图元才能到 {targetPsnr} dB，超过上限 {_limits.MaxShapes / 1000}k。" +
                     "这类图（超密集群像 / 大量微小元素）建议降低目标或换表示，不要硬堆图元。";
        }
        else if (predicted >= targetPsnr)
        {
            verdict = "ok";
            reason = $"内容较简单，参考配置下预计就有 {predicted:F1} dB（目标 {targetPsnr}）。{resNote}";
        }
        else
        {
            verdict = "below_target";
            reason = $"参考配置下预计 {predicted:F1} dB，距目标差 {targetPsnr - predicted:F1} dB，" +
                     $"按 1.1 dB/倍频程需约 {shapes} 图元。注意模型残差典型 ±1.5 dB，换算成预算是约 2.5 倍的不确定度 —— 这只是起点，请以实际输出指标为准。";
        }

        return new BudgetPlan(fitDim, shapes, Math.Round(predicted, 2), verdict, reason);
    }

    /// <summary>
    /// 用实测结果反推：给定图元数时大致的 PSNR（用于 UI 上显示"再加 2 万图元能好多少"）。
    /// </summary>
    public static double PredictPsnr(ContentStats stats, int shapes)
    {
        Ensure();
        double edge = Math.Clamp(stats.EdgeDensity, 0.0, 1.0);
        double atRef = _a + _b * edge;
        return atRef + _dbPerDoubling * Math.Log2(Math.Max(1, shapes) / (double)_ref.Shapes);
    }
}
