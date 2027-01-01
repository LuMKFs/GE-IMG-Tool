using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Lpgs;
using GE_IMG_Tool.Services;
using GE_IMG_Tool.Views;

namespace GE_IMG_Tool.ViewModels;

public partial class Step3ViewModel
{
    private ExportReview? _review;
    public bool ReviewReady => _review != null;

    [RelayCommand]
    private void ReviewExport()
    {
        if (_review == null || IsRunning) return;
        var dialog = new QualityReviewWindow(_review) { Owner = System.Windows.Application.Current.MainWindow };
        var engine = _state.Engine;
        if (engine.Settings.Extra.GetValueOrDefault("strategy") != "classic" && engine.ShapeCount > 1)
            dialog.EnableReassignment(engine);
        if (dialog.ShowDialog() != true) return;
        if (dialog.Proposal is { } plan)
        {
            AdoptProposal(plan);
            return;
        }
        var box = dialog.Selection;
        _state.Engine.SetPrecisionRoi(box);
        OnPropertyChanged(nameof(SelectionText));
        SelectionChanged?.Invoke();
        Controls.Toast.Show($"已选中 {box.Width}×{box.Height}。增加目标形状数后点击「框选高精度拟合」。", Controls.Toast.ToastType.Info);
    }

    private void AdoptProposal(RegionProposal plan)
    {
        if (!_state.Engine.TryApplyRegionProposal(plan))
        {
            Controls.Toast.Show("画面已改变，请重新选择精修范围。", Controls.Toast.ToastType.Info);
            return;
        }
        _optimizeCount++;
        UpdateIter();
        RefreshAfterHistoryChange($"已调配 {plan.Reassigned} 个图元，总数保持 {plan.Count}。可撤销。");
        SelectionChanged?.Invoke();
    }

    public event Action? SelectionChanged;
    public string SelectionText => _state.Engine.PrecisionRoi is { Width: > 0, Height: > 0 } box
        ? $"选区 ({box.X}, {box.Y})  ·  {box.Width} × {box.Height}" : "在画布或对比窗口框选细节";

    public void NotifySelection() => OnPropertyChanged(nameof(SelectionText));

    private void InvalidateQuality()
    {
        _qualityRevision++;
        VisualScore = "—";
        VisualDetail = "拟合结束后评估导出预览";
        ErrorMap = null;
        _review = null;
        OnPropertyChanged(nameof(ReviewReady));
    }

    private async Task UpdateQualityAsync()
    {
        InvalidateQuality();
        int revision = _qualityRevision;
        var engine = _state.Engine;
        if (engine.TargetImage is not { } target) return;

        VisualScore = "…";
        try
        {
            using var reference = (Bitmap)target.Clone();
            var shapes = engine.AppliedShapes.Select(s => s with { }).ToArray();
            var map = LuaProjection.FromEngine(engine);
            var exported = GpssEncoder.FromEntries(LuaProjection.CreateEntries(engine));
            var review = await Task.Run(() =>
            {
                using var preview = FittingEngine.RenderExportPreview(reference.Size, shapes);
                using var heat = new Bitmap(reference.Width, reference.Height);
                var result = PerceptualQuality.Compare(reference, preview, heatmap: heat);
                return new ExportReview(result, Freeze(reference), Freeze(preview), Freeze(heat), map, exported);
            });
            if (revision != _qualityRevision || engine.TargetImage != target) return;
            var report = review.Report;
            _review = review;
            OnPropertyChanged(nameof(ReviewReady));
            VisualScore = report.Score.ToString("F1");
            VisualDetail = $"导出预览 · 结构 {report.Structure:F1}   轮廓 {report.Contours:F1}   色彩 {report.Color:F1}\n"
                         + $"透明度重合 {report.AlphaOverlap:F1}   最差 10% 区域 {report.WeakestDecile:F1}\n"
                         + $"黑底 RMSE {report.BlackRmse:F2}   白底 RMSE {report.WhiteRmse:F2}\n"
                         + "暖色表示误差较大。评分为算法估计，满分 100。";
            ErrorMap = review.Heat;
        }
        catch (Exception ex)
        {
            if (revision != _qualityRevision) return;
            VisualScore = "—";
            VisualDetail = "无法评估导出预览";
            App.LogCrash("Step3.Quality", ex);
        }
    }

    internal static BitmapSource Freeze(Bitmap image)
    {
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var frame = BitmapSource.Create(image.Width, image.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
                null, data.Scan0, data.Stride * data.Height, data.Stride);
            frame.Freeze();
            return frame;
        }
        finally { image.UnlockBits(data); }
    }
}

internal sealed record ExportReview(QualityReport Report, BitmapSource Source, BitmapSource Preview, BitmapSource Heat,
    LuaProjection Mapping, IReadOnlyList<GpssShape> Layers)
{
    public int Shapes => Layers.Count;
}
