using System.IO;
using System.Windows;
using GE_IMG_Tool.Lpgs;
using Rectangle = System.Drawing.Rectangle;

namespace GE_IMG_Tool.Views;

public partial class QualityReviewWindow
{
    private AlexDistance? _model;
    private bool _paused;
    private bool _ended;
    private CancellationTokenSource? _neuralRun;

    private void InitializeNeural()
    {
        Closed += (_, _) =>
        {
            _ended = true;
            _neuralRun?.Cancel();
        };
        string localFile = Path.Combine(AppContext.BaseDirectory, "models", AlexDistance.FileName);
        if (File.Exists(localFile)) _ = LoadModelAsync(localFile, false);
    }

    private async void OnModel(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "加载本地 LPIPS Alex v0.1 权重",
            Filter = "LPGS 神经评估模型 (*.lpgsw)|*.lpgsw"
        };
        if (picker.ShowDialog(this) == true) await LoadModelAsync(picker.FileName, true);
    }

    private async Task LoadModelAsync(string path, bool interactive)
    {
        ModelButton.IsEnabled = false;
        ModelButton.Content = "核对模型…";
        try
        {
            var model = await Task.Run(() => AlexDistance.Load(path));
            if (_ended) return;
            _model = model;
            ModelButton.Visibility = Visibility.Collapsed;
            NeuralPanel.Visibility = Visibility.Visible;
            UpdateNeural(Selection);
        }
        catch (Exception ex)
        {
            if (_ended) return;
            ModelButton.IsEnabled = true;
            ModelButton.Content = "重新加载模型…";
            ModelButton.ToolTip = ex.Message;
            if (interactive && IsVisible)
                MessageBox.Show(this, ex.Message, "未加载神经评估模型", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnPauseModel(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseModel.Content = _paused ? "启用" : "暂停";
        PauseModel.ToolTip = _paused ? "对当前图像和选区进行神经评估。" : "暂时停用神经评估，保留标准分。";
        UpdateNeural(Selection);
    }

    private async void UpdateNeural(Rectangle area)
    {
        _neuralRun?.Cancel();
        var model = _model;
        if (_ended || model == null || area.IsEmpty) return;
        NeuralValue.ToolTip = null;
        if (_paused) { NeuralValue.Text = "已暂停"; return; }

        using var run = new CancellationTokenSource();
        _neuralRun = run;
        var current = _review;
        var original = _original;
        bool compare = current.Preview != original.Preview;
        string baseline = Proposal != null ? "精修前" : "量化前";
        NeuralValue.Text = "本地计算中…";
        try
        {
            // Avoid starting multiple large inferences when the region changes rapidly.
            await Task.Delay(60, run.Token);
            var pair = await Task.Run(() =>
            {
                using var reference = ReadCrop(current.Source, area);
                using var preview = ReadCrop(current.Preview, area);
                var after = model.Compare(reference, preview, cancellationToken: run.Token);
                NeuralReport? before = null;
                if (compare)
                {
                    run.Token.ThrowIfCancellationRequested();
                    using var previous = ReadCrop(original.Preview, area);
                    before = model.Compare(reference, previous, cancellationToken: run.Token);
                }
                return (before, after);
            }, run.Token);
            run.Token.ThrowIfCancellationRequested();
            if (_ended || _neuralRun != run) return;
            var q = pair.after;
            string prefix = pair.before is { } first ? $"{first.Distance:F4} → " : "";
            var dimensions = q.Downsampled ? "缩小" : "";
            if (q.EdgeExtended) dimensions += "补边";
            NeuralValue.Text = prefix + $"{q.Distance:F4}" + (dimensions.Length == 0 ? "" : " *");
            NeuralValue.ToolTip = (compare ? $"{baseline} → 当前预览，均与原图比较。\n" : "") +
                $"距离越小，越接近原图。黑白底的平均值。\n黑底 {q.Black:F5}    白底 {q.White:F5}\n" +
                (dimensions.Length == 0 ? "" : $"* {dimensions}后评估。") + $"网络输入 {q.Width} × {q.Height}。";
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_ended || run.IsCancellationRequested || _neuralRun != run) return;
            NeuralValue.Text = "本次计算失败";
            NeuralValue.ToolTip = ex.Message;
            App.LogCrash("Review.Neural", ex);
        }
        finally
        {
            if (_neuralRun == run) _neuralRun = null;
        }
    }
}
