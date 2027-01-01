using System.Windows;
using GE_IMG_Tool.Lpgs;
using GE_IMG_Tool.ViewModels;
using Rectangle = System.Drawing.Rectangle;

namespace GE_IMG_Tool.Views;

public partial class QualityReviewWindow
{
    private FittingEngine? _engine;
    private CancellationTokenSource? _transferRun;
    private double _oldRegionScore, _newRegionScore;
    internal RegionProposal? Proposal { get; private set; }

    internal void EnableReassignment(FittingEngine engine)
    {
        _engine = engine;
        TransferTools.Visibility = Visibility.Visible;
        Closed += (_, _) => _transferRun?.Cancel();
        RefreshTransferControls();
    }

    private void RefreshTransferControls()
    {
        bool hasPlan = Proposal != null;
        bool busy = _transferRun != null;
        bool local = Selection != _full && !Selection.IsEmpty;
        Apply.IsEnabled = !busy && (local || hasPlan);
        Apply.Content = hasPlan ? "采用精修" : "设为精修区域";
        if (_engine == null) return;
        TransferShare.Visibility = hasPlan ? Visibility.Collapsed : Visibility.Visible;
        UseTarget.Visibility = hasPlan ? Visibility.Visible : Visibility.Collapsed;
        TransferShare.IsEnabled = !busy && GeometryChoice.SelectedIndex == 0;
        Transfer.IsEnabled = busy || hasPlan || (local && GeometryChoice.IsEnabled && GeometryChoice.SelectedIndex == 0);
        Transfer.Content = busy ? "取消计算" : hasPlan ? "放弃方案" : "定额精修预览";
        Transfer.ToolTip = busy ? "停止计算，保留当前图元。" : hasPlan ? "丢弃当前预览，返回选区。"
            : GeometryChoice.SelectedIndex != 0 ? "请切回「原始图元」后再进行定额精修。"
            : local ? "从选区外调配低贡献图元，采用前可预览整体与局部变化。"
            : "先按住 Shift 框选细节。";
        Locate.Content = hasPlan ? "精修选区" : "定位最大误差";
        Locate.IsEnabled = hasPlan || _review.Report.WorstPatch != null;
        ProposalDelta.Visibility = hasPlan ? Visibility.Visible : Visibility.Collapsed;
        if (hasPlan)
            ProposalDelta.Text = $"精修选区  {_oldRegionScore:F1} → {_newRegionScore:F1}\n" +
                                 $"全图评分  {_original.Report.Score:F1} → {_review.Report.Score:F1}";
    }

    private void OnTransfer(object sender, RoutedEventArgs e)
    {
        if (_transferRun is { } running)
        {
            running.Cancel();
            Transfer.IsEnabled = false;
            Info.Text = Describe("正在取消…");
            return;
        }
        if (Proposal is { } proposal)
        {
            Proposal = null;
            _review = _original;
            GeometryChoice.IsEnabled = true;
            UseTarget.IsChecked = false;
            Info.Text = Describe("抗锯齿椭圆预览");
            Selection = Rectangle.Empty;
            ShowArea(proposal.Region);
            return;
        }
        _ = PreviewTransferAsync();
    }

    private async Task PreviewTransferAsync()
    {
        if (_engine == null || Proposal != null || _transferRun != null || !GeometryChoice.IsEnabled ||
            GeometryChoice.SelectedIndex != 0 || Selection.IsEmpty || Selection == _full) return;
        var region = Selection;
        double share = TransferShare.SelectedIndex switch { 1 => .10, 2 => .15, _ => .05 };
        using var run = new CancellationTokenSource();
        _transferRun = run;
        GeometryChoice.IsEnabled = false;
        RefreshTransferControls();
        Info.Text = Describe($"正在尝试调配 {share:P0}，保持总数…");
        try
        {
            var proposal = await _engine.ProposeRegionAsync(region, share, run.Token);
            run.Token.ThrowIfCancellationRequested();
            if (proposal == null)
            {
                Info.Text = Describe("可调配的图元不足，试试更大选区或更低比例");
                return;
            }
            var values = await Task.Run(() =>
            {
                using var reference = ReadCrop(_original.Source, _full);
                using var before = ReadCrop(_original.Preview, region);
                using var crop = ReadCrop(_original.Source, region);
                double previous = PerceptualQuality.Compare(crop, before).Score;
                run.Token.ThrowIfCancellationRequested();
                using var proposed = FittingEngine.RenderExportPreview(_full.Size, proposal.CopyShapes());
                double local = PerceptualQuality.Compare(reference, proposed, region).Score;
                using var heat = new System.Drawing.Bitmap(_full.Width, _full.Height);
                var report = PerceptualQuality.Compare(reference, proposed, heatmap: heat);
                run.Token.ThrowIfCancellationRequested();
                return (previous, local, report, preview: Step3ViewModel.Freeze(proposed), heat: Step3ViewModel.Freeze(heat));
            }, run.Token);
            run.Token.ThrowIfCancellationRequested();
            _oldRegionScore = values.previous;
            _newRegionScore = values.local;
            Proposal = proposal;
            // Geometry selection stays disabled while using a candidate. The exported layer
            // list belongs to the original, and is regenerated after a successful commit.
            _review = _original with { Report = values.report, Preview = values.preview, Heat = values.heat };
            Info.Text = Describe($"预览调配 {proposal.Reassigned} 个，总数不变");
            HeatToggle.IsChecked = false;
            Selection = Rectangle.Empty;
            _fraction = .5;
            ShowArea(region);
        }
        catch (OperationCanceledException) { Info.Text = Describe("已取消，保留原有图元"); }
        catch (Exception ex)
        {
            Proposal = null;
            _review = _original;
            App.LogCrash("Review.Transfer", ex);
            Info.Text = Describe("无法生成方案，保留原有图元");
        }
        finally
        {
            _transferRun = null;
            GeometryChoice.IsEnabled = Proposal == null;
            RefreshTransferControls();
        }
    }
}
