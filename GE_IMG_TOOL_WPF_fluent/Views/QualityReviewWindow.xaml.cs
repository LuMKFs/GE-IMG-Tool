using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Text.Json;
using GE_IMG_Tool.Lpgs;
using GE_IMG_Tool.Services;
using GE_IMG_Tool.ViewModels;
using Rectangle = System.Drawing.Rectangle;

namespace GE_IMG_Tool.Views;

public partial class QualityReviewWindow : Window
{
    private readonly ExportReview _original;
    private ExportReview _review;
    private readonly Rectangle _full;
    private double _fraction = .5;
    private Point? _boxStart;
    private int _revision;
    private QualityReport? _active;
    public Rectangle Selection { get; private set; }

    internal QualityReviewWindow(ExportReview review)
    {
        _original = _review = review;
        _full = new Rectangle(0, 0, review.Source.PixelWidth, review.Source.PixelHeight);
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width * .94);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * .92);
        GeometryChoice.SelectedIndex = 0;
        Info.Text = Describe("抗锯齿椭圆预览");
        Locate.IsEnabled = review.Report.WorstPatch != null;
        Backdrop.SelectedIndex = 0;
        ShowArea(_full);
        InitializeNeural();
    }

    private string Describe(string model) => $"{_full.Width} × {_full.Height}    ·    {_review.Shapes:N0} 个图元    ·    {model}";

    private async void OnGeometry(object sender, SelectionChangedEventArgs e)
    {
        if (Selection.IsEmpty || GeometryChoice.SelectedIndex < 0) return;
        int mode = GeometryChoice.SelectedIndex;
        var active = _original;
        string description = "抗锯齿椭圆预览";
        if (mode != 0)
        {
            GeometryChoice.IsEnabled = false;
            RefreshTransferControls();
            Info.Text = Describe("正在重绘量化后图元…");
            try
            {
                var grid = GpssEncoder.GeometryOptions(_original.Layers, mode == 1);
                active = await Task.Run(() =>
                {
                    var layers = _original.Mapping.ToFittingSpace(_original.Layers, grid, 255);
                    using var source = ReadCrop(_original.Source, _full);
                    using var preview = FittingEngine.RenderExportPreview(source.Size, layers);
                    using var heat = new System.Drawing.Bitmap(source.Width, source.Height);
                    var report = PerceptualQuality.Compare(source, preview, heatmap: heat);
                    return _original with { Report = report, Preview = Step3ViewModel.Freeze(preview),
                        Heat = Step3ViewModel.Freeze(heat) };
                });
                description = $"位置步长 {grid.QPos:G} px    ·    尺寸步长 {grid.QSize:G} px";
            }
            catch (Exception ex)
            {
                App.LogCrash("Review.Pack", ex);
                GeometryChoice.SelectedIndex = 0;
                Info.Text = Describe("量化预览失败，已恢复原始图元");
                return;
            }
            finally { GeometryChoice.IsEnabled = true; RefreshTransferControls(); }
        }
        _review = active;
        Locate.IsEnabled = active.Report.WorstPatch != null;
        Info.Text = Describe(description);
        var current = Selection;
        Selection = Rectangle.Empty;
        ShowArea(current);
    }

    private void ShowScores(QualityReport q)
    {
        _active = q;
        ScoreTitle.Text = Selection == _full ? "导出感知分 · 全图" : "导出感知分 · 当前选区";
        Bars.Children.Clear();
        Total.Text = q.Score.ToString("F1");
        AddRow("结构", q.Structure);
        AddRow("轮廓", q.Contours);
        AddRow("色彩", q.Color);
        AddRow("透明度重合", q.AlphaOverlap);
        AddRow("最差 10% 区域", q.WeakestDecile);
        ErrorValues.Text = $"黑底  {q.BlackRmse:F2}     白底  {q.WhiteRmse:F2}";
        ShowPersonal();
    }

    private void ShowPersonal()
    {
        var weights = LocalProfile.Current.VisualWeights;
        Personal.Visibility = Visibility.Collapsed;
        ResetWeights.IsEnabled = weights != null;
        if (_active == null || weights == null) return;
        try
        {
            Personal.Text = $"个人偏好   {weights.Evaluate(_active):F1}";
            Personal.Visibility = Visibility.Visible;
        }
        catch (ArgumentException) { Personal.Visibility = Visibility.Collapsed; }
    }

    private static (QualityWeights Weights, string Detail) ReadWeights(string path)
    {
        if (new FileInfo(path).Length > 32L * 1024 * 1024)
            throw new InvalidDataException("请选择 32 MB 以内的偏好 JSON。");
        using var data = JsonDocument.Parse(File.ReadAllBytes(path));
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var root = data.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("请选择盲测记录或权重 JSON。");
        if (root.EnumerateObject().Any(p => p.Name.Equals("pairs", StringComparison.OrdinalIgnoreCase)))
        {
            var result = QualityPreferences.Train(root.Deserialize<QualityBallot>(options)!);
            string agreement = result.LeaveOneGroupOutAgreement is { } p
                ? $"按原画留一验证时，个人评分与选择的一致率为 {p:P1}。"
                : "本次没有分组验证结果。";
            return (result.Weights, $"{result.Groups} 个图源，{result.Votes} 个有效选择，{result.Ties} 个平票。\n标准分与选择的一致率为 {result.StandardAgreement:P1}。\n{agreement}");
        }
        return (root.Deserialize<QualityWeights>(options)!, "已读取四项权重。");
    }

    private async void OnLoadWeights(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入 lpgs-votes.json 或 weights.json",
            Filter = "盲测记录或权重 (*.json)|*.json"
        };
        if (picker.ShowDialog(this) != true) return;
        string path = picker.FileName;
        Import.IsEnabled = false;
        try
        {
            var (weights, detail) = await Task.Run(() => ReadWeights(path));
            _ = weights.Evaluate(_review.Report);
            if (!IsVisible) return;
            if (MessageBox.Show(this, detail + "\n\n要在本机保留个人偏好分吗？标准分和拟合结果会保留。",
                "导入盲测偏好", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            LocalProfile.Current.VisualWeights = weights;
            LocalProfile.Save();
            ShowPersonal();
        }
        catch (Exception ex)
        {
            if (IsVisible) MessageBox.Show(this, ex.Message, "未能读取个人偏好", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Import.IsEnabled = true; }
    }

    private void OnResetWeights(object sender, RoutedEventArgs e)
    {
        LocalProfile.Current.VisualWeights = null;
        LocalProfile.Save();
        ShowPersonal();
    }

    private void AddRow(string label, double value)
    {
        var line = new Grid { Margin = new Thickness(0, 10, 0, 4) };
        line.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        line.Children.Add(new TextBlock { Text = value.ToString("F1"), FontWeight = FontWeights.SemiBold,
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right });
        Bars.Children.Add(line);
        Bars.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = value, Height = 5 });
    }

    private void ShowArea(Rectangle box)
    {
        bool changed = Selection != box;
        Selection = box;
        var rect = new Int32Rect(box.X, box.Y, box.Width, box.Height);
        bool compareOld = Proposal != null && UseTarget.IsChecked != true;
        BeforeLabel.Text = compareOld ? "精修前" : "原图";
        Before.Source = new CroppedBitmap(compareOld ? _original.Preview : _review.Source, rect);
        bool heat = HeatToggle.IsChecked == true;
        After.Source = new CroppedBitmap(heat ? _review.Heat : _review.Preview, rect);
        ModeLabel.Text = heat ? "相对原图的误差图" : Proposal != null ? "定额精修预览"
            : _review == _original ? "导出预览" : "GPSS 量化预览";
        CompareArea.Width = box.Width;
        CompareArea.Height = box.Height;
        CanvasHint.Text = (box == _full ? "全图" : $"局部  ({box.X}, {box.Y})  {box.Width} × {box.Height}") +
                          "    ·    拖动分隔线对照，双击放大，右键复原";
        RefreshTransferControls();
        Split(_fraction);
        if (changed)
        {
            UpdateScores(box, ++_revision);
            UpdateNeural(box);
        }
    }

    private async void UpdateScores(Rectangle box, int revision)
    {
        if (box == _full) { ShowScores(_review.Report); return; }
        _active = null;
        Bars.Children.Clear();
        Personal.Visibility = Visibility.Collapsed;
        ScoreTitle.Text = "导出感知分 · 当前选区";
        Total.Text = "…";
        ErrorValues.Text = "计算中";
        try
        {
            // Both frozen sources contain straight BGRA. Score the exact crop,
            // so a visible defect is not diluted by the surroundings.
            var review = _review;
            var result = await Task.Run(() =>
            {
                using var a = ReadCrop(review.Source, box);
                using var b = ReadCrop(review.Preview, box);
                return PerceptualQuality.Compare(a, b);
            });
            if (revision == _revision) ShowScores(result);
        }
        catch (Exception ex)
        {
            if (revision != _revision) return;
            Total.Text = "—";
            ErrorValues.Text = "无法评估选区";
            App.LogCrash("Review.Crop", ex);
        }
    }

    private static System.Drawing.Bitmap ReadCrop(BitmapSource frame, Rectangle box)
    {
        const System.Drawing.Imaging.PixelFormat format = System.Drawing.Imaging.PixelFormat.Format32bppArgb;
        var image = new System.Drawing.Bitmap(box.Width, box.Height, format);
        try
        {
            var data = image.LockBits(new Rectangle(0, 0, box.Width, box.Height),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, format);
            try
            {
                frame.CopyPixels(new Int32Rect(box.X, box.Y, box.Width, box.Height),
                    data.Scan0, data.Stride * box.Height, data.Stride);
            }
            finally { image.UnlockBits(data); }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private void Split(double fraction)
    {
        _fraction = Math.Clamp(fraction, 0, 1);
        double w = Selection.Width, h = Selection.Height, x = w * _fraction;
        Before.Clip = new RectangleGeometry(new Rect(0, 0, x, h));
        After.Clip = new RectangleGeometry(new Rect(x, 0, w - x, h));
        Divider.Width = Math.Max(w / 360, h / 250);
        Divider.BorderThickness = new Thickness(Divider.Width * .17, 0, Divider.Width * .17, 0);
        Divider.Margin = new Thickness(x - Divider.Width / 2, 0, 0, 0);
    }

    private void Zoom(double x, double y, int width, int height)
    {
        int w = Math.Clamp(width, Math.Min(12, _full.Width), _full.Width);
        int h = Math.Clamp(height, Math.Min(12, _full.Height), _full.Height);
        int left = Math.Clamp((int)(x - .5 * w), 0, _full.Width - w);
        int top = Math.Clamp((int)(y - .5 * h), 0, _full.Height - h);
        _fraction = .5;
        ShowArea(new Rectangle(left, top, w, h));
    }

    private void OnLocate(object sender, RoutedEventArgs e)
    {
        if (Proposal is { } p1) { ShowArea(p1.Region); return; }
        if (_review.Report.WorstPatch is not { } p) return;
        Zoom(p.X + .5 * p.Width, p.Y + .5 * p.Height, 5 * p.Width, 4 * p.Height);
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(CompareArea);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _boxStart = point;
            CompareArea.CaptureMouse();
        }
        else if (e.ClickCount == 2)
            Zoom(Selection.X + point.X, Selection.Y + point.Y, Selection.Width / 3, Selection.Height / 3);
        else
        {
            CompareArea.CaptureMouse();
            Split(point.X / Selection.Width);
        }
    }

    private void OnDrag(object sender, MouseEventArgs e)
    {
        if (!CompareArea.IsMouseCaptured) return;
        if (_boxStart is not { } start) { Split(e.GetPosition(CompareArea).X / Selection.Width); return; }
        var rect = DragRect(start, e.GetPosition(CompareArea));
        RegionOutline.Visibility = Visibility.Visible;
        RegionOutline.Margin = new Thickness(rect.X, rect.Y, 0, 0);
        RegionOutline.Width = rect.Width;
        RegionOutline.Height = rect.Height;
        RegionOutline.BorderThickness = new Thickness(Math.Max(Selection.Width, Selection.Height) / 420d);
    }

    private Rect DragRect(Point start, Point end) => new(start, new Point(
        Math.Clamp(end.X, 0, Selection.Width), Math.Clamp(end.Y, 0, Selection.Height)));

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (_boxStart is { } start)
        {
            var rect = DragRect(start, e.GetPosition(CompareArea));
            if (rect.Width >= 3 && rect.Height >= 3)
            {
                _fraction = .5;
                ShowArea(new Rectangle(Selection.X + (int)rect.X, Selection.Y + (int)rect.Y,
                    (int)Math.Ceiling(rect.Right) - (int)rect.X, (int)Math.Ceiling(rect.Bottom) - (int)rect.Y));
            }
        }
        CompareArea.ReleaseMouseCapture();
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        _boxStart = null;
        RegionOutline.Visibility = Visibility.Collapsed;
    }
    private void OnFull(object sender, RoutedEventArgs e) { _fraction = .5; ShowArea(_full); }
    private void OnApply(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnHeat(object sender, RoutedEventArgs e)
    {
        if (!Selection.IsEmpty) ShowArea(Selection);
    }

    private void OnBackdrop(object sender, SelectionChangedEventArgs e)
    {
        if (CompareArea == null) return;
        CompareArea.Background = Backdrop.SelectedIndex switch
        {
            1 => Brushes.White,
            2 => Brushes.Black,
            _ => (Brush)FindResource("Checker")
        };
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Backdrop.IsKeyboardFocusWithin || GeometryChoice.IsKeyboardFocusWithin || TransferShare.IsKeyboardFocusWithin) return;
        if (e.Key is Key.Left or Key.Right)
        {
            Split(_fraction + (e.Key == Key.Left ? -.025 : .025));
            e.Handled = true;
        }
    }
}
