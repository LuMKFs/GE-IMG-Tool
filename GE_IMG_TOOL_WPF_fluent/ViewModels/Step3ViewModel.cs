using System.Drawing;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.ViewModels;

public partial class Step3ViewModel : ObservableObject
{
    private readonly SharedState _state;
    private int _fitCount = 0;
    private int _optimizeCount = 0;

    [ObservableProperty]
    private bool _isTransparentMode = true;

    /// <summary>
    /// 切到「透明底」时，黑色拟合（黑白交替底色）与边缘感知默认跟着打开 ——
    /// 透明底图的边缘像素最需要这两项，以前版本就是这个默认值，属于回归，这里补回来。
    /// 用户仍可手动关掉，只是每次切回透明底会重新打开。
    /// </summary>
    partial void OnIsTransparentModeChanged(bool value)
    {
        if (!value) return;
        UseAlternateBg = true;
        var s = _state?.Engine?.Settings;
        if (s != null) s.EdgeAwareMode = true;
    }

    [ObservableProperty]
    private int _bgColorIndex = 2;

    /// <summary>是否启用黑白交替底色（拟合过程中周期性切换黑底/白底）</summary>
    [ObservableProperty]
    private bool _useAlternateBg = false;

    /// <summary>黑白交替的切换间隔（每添加 N 个 shape 切换一次）</summary>
    [ObservableProperty]
    private int _alternateInterval = 30;

    public string BgColorText => _bgColorIndex switch
    {
        0 => "黑色",
        1 => "白色",
        2 => "透明",
        _ => "黑色"
    };

    [ObservableProperty]
    private int _maxShapes = 500;

    /// <summary>目标数超过稳妥量级时的常驻提示；空串表示不显示。</summary>
    [ObservableProperty]
    private string _shapeCountWarning = string.Empty;

    public bool HasShapeCountWarning => ShapeCountWarning.Length > 0;

    partial void OnShapeCountWarningChanged(string value)
        => OnPropertyChanged(nameof(HasShapeCountWarning));

    private bool _suppressCapWarning;

    partial void OnMaxShapesChanged(int value)
    {
        bool over = value > FittingEngine.ShapeCountCaution;
        ShapeCountWarning = over
            ? $"⚠ {value} 个图元已超过稳妥量级（{FittingEngine.ShapeCountCaution}）。"
              + "每个图元在 UGC 沙箱里都是一个客户端控件，数量过大会让编辑器卡死甚至崩溃；"
              + "导出时请用分区加载，并先在低配机器上验证。"
            : string.Empty;

        if (!over || _suppressCapWarning) return;

        // 每次会话只弹一次，别让用户拖滑块时被反复打断
        _suppressCapWarning = true;
        System.Windows.MessageBox.Show(
            $"目标形状数 {value} 超过建议上限 {FittingEngine.ShapeCountCaution}。\n\n"
            + "每个图元在 UGC 沙箱里都是一个真实的客户端控件。数量过多时：\n"
            + "  · 编辑器可能长时间卡死；\n"
            + "  · 沙箱可能直接崩溃，且不一定会给出明确报错。\n\n"
            + "导出时会自动切换成「分区加载」（分块、块间空帧）。\n"
            + "如果目标机器配置一般，建议把目标数降到 5000 以内，或导出时把每块/每帧调得更小。",
            "图元数量过多可能崩溃",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Warning);
    }

    [ObservableProperty]
    private int _precisionAddCount = 100;

    [ObservableProperty]
    private int _shapeCount;

    [ObservableProperty]
    private double _matchPercent;

    [ObservableProperty]
    private double _rmse;

    [ObservableProperty]
    private int _progress;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private string _iterText = "拟合:0 优化:0";

    [ObservableProperty]
    private string _usageText = "拖入图片后点击「开始」即可自动拟合。\n可使用「高级参数」调整形状数量、候选数等。\n框选区域后可对该区域做高精度拟合。";

    [ObservableProperty]
    private BitmapSource? _previewSource;

    /// <summary>GDI 原始位图（供 PreviewCanvas 直接渲染）</summary>
    [ObservableProperty]
    private Bitmap? _resultBitmap;

    /// <summary>开始/继续按钮文本</summary>
    public string StartButtonText => IsPaused ? "▶ 继续" : "▶ 开始";

    public bool CanStart => !IsRunning;
    public bool CanPause => IsRunning;
    public bool CanClear => !IsRunning && ShapeCount > 0;
    public bool CanUndo => !IsRunning && _state.Engine.CanUndo;
    public bool CanRedo => !IsRunning && _state.Engine.CanRedo;

    public Step3ViewModel(SharedState state)
    {
        _state = state;
        var engine = _state.Engine;
        engine.OnProgress += OnEngineProgress;
        engine.OnCompleted += OnEngineCompleted;
        engine.OnOptimizeCompleted += OnEngineOptimizeCompleted;

        // 从本地 profile 恢复拟合参数
        var p = LocalProfile.Current;
        // 恢复旧配置时不要因为历史值弹窗：只保留常驻提示
        _suppressCapWarning = true;
        MaxShapes = p.MaxShapes;
        _suppressCapWarning = false;
        PrecisionAddCount = p.PrecisionAddCount;
        BgColorIndex = p.BgColorIndex;
        IsTransparentMode = p.IsTransparentMode;
        // 透明底模式下这两项默认开（历史行为）
        UseAlternateBg = p.IsTransparentMode || p.UseAlternateBg;
        AlternateInterval = p.AlternateInterval;
    }

    public void OnEnterStep()
    {
        bool justLoaded = false;
        if (!_state.Engine.HasImage && _state.SourceImage != null)
        {
            ApplyEngineSettings();
            var tmpPath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"geimg_src_{Guid.NewGuid():N}.png");
            try
            {
                _state.SourceImage.Save(tmpPath, System.Drawing.Imaging.ImageFormat.Png);
                _state.Engine.LoadImage(tmpPath);
                justLoaded = true;
            }
            catch
            {
                // 忽略加载失败
            }
        }
        RefreshStats();
        if (justLoaded) NotifyResizeToast();
    }

    private void ApplyEngineSettings()
    {
        var s = _state.Engine.Settings;
        var p = LocalProfile.Current;
        s.MaxShapes = MaxShapes;
        s.PreserveTransparency = IsTransparentMode;
        s.Candidates = p.Candidates;
        s.Speed = p.Speed;
        s.ReserveRatio = p.ReserveRatio;
        s.AlphaThreshold = p.AlphaThreshold;
        s.EdgeAwareMode = p.EdgeAwareMode || IsTransparentMode;
        s.BgColorIndex = BgColorIndex;
        s.UseAlternateBg = UseAlternateBg;
        s.AlternateInterval = AlternateInterval;
        s.MaxDim = p.MaxDim;
        s.UseCustomMaxDim = p.UseCustomMaxDim;
        s.MaxDimPercent = p.MaxDimPercent;
    }

    private void LoadAdvancedSettingsFromProfile()
    {
        var p = LocalProfile.Current;
        var s = _state.Engine.Settings;
        s.MaxShapes = p.MaxShapes;
        s.Candidates = p.Candidates;
        s.Speed = p.Speed;
        s.ReserveRatio = p.ReserveRatio;
        s.PreserveTransparency = p.IsTransparentMode;
        s.BgColorIndex = p.BgColorIndex;
        s.AlphaThreshold = p.AlphaThreshold;
        s.EdgeAwareMode = p.EdgeAwareMode || p.IsTransparentMode;
        s.UseAlternateBg = p.UseAlternateBg || p.IsTransparentMode;
        s.AlternateInterval = p.AlternateInterval;
        s.MaxDim = p.MaxDim;
        s.UseCustomMaxDim = p.UseCustomMaxDim;
        s.MaxDimPercent = p.MaxDimPercent;
    }

    private void SaveAdvancedSettingsToProfile()
    {
        var s = _state.Engine.Settings;
        var p = LocalProfile.Current;
        p.MaxShapes = s.MaxShapes;
        p.Candidates = s.Candidates;
        p.Speed = s.Speed;
        p.ReserveRatio = s.ReserveRatio;
        p.IsTransparentMode = s.PreserveTransparency;
        p.BgColorIndex = s.BgColorIndex;
        p.AlphaThreshold = s.AlphaThreshold;
        p.EdgeAwareMode = s.EdgeAwareMode;
        p.UseAlternateBg = s.UseAlternateBg;
        p.AlternateInterval = s.AlternateInterval;
        p.MaxDim = s.MaxDim;
        p.UseCustomMaxDim = s.UseCustomMaxDim;
        p.MaxDimPercent = s.MaxDimPercent;
        LocalProfile.Save();

        // 高级参数直接编辑 Engine.Settings；同步回页面字段，避免下次开始时旧值覆盖新设置。
        MaxShapes = s.MaxShapes;
        BgColorIndex = s.BgColorIndex;
        IsTransparentMode = s.PreserveTransparency;
        UseAlternateBg = s.UseAlternateBg;
        AlternateInterval = s.AlternateInterval;
        OnPropertyChanged(nameof(BgColorText));
    }

    [RelayCommand]
    private void CycleBgColor()
    {
        BgColorIndex = (BgColorIndex + 1) % 3; // 0=黑, 1=白, 2=透明
        IsTransparentMode = BgColorIndex == 2;
        OnPropertyChanged(nameof(BgColorText));
        ApplyEngineSettings();
        LocalProfile.UpdateFromFittingSettings(MaxShapes, PrecisionAddCount, BgColorIndex, IsTransparentMode,
            UseAlternateBg, AlternateInterval);
    }

    /// <summary>
    /// 挑一个当前进程真能写的目录（本机 %TEMP% 与 %LOCALAPPDATA% 都可能被拒）。
    /// 探法是实际写一个探针文件，不靠猜权限。
    /// </summary>
    private static string? PickWritableDir()
    {
        var candidates = new[]
        {
            AppContext.BaseDirectory,
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool"),
            System.IO.Path.GetTempPath(),
        };
        foreach (var dir in candidates)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                var probe = System.IO.Path.Combine(dir, $".geimg_probe_{Guid.NewGuid():N}");
                System.IO.File.WriteAllBytes(probe, new byte[] { 0 });
                System.IO.File.Delete(probe);
                return dir;
            }
            catch { /* 换下一个 */ }
        }
        return null;
    }

    [RelayCommand]
    private void Start()
    {
        // 目标形状数小于当前形状数时报错（软件只增不减）
        if (!ValidateTargetCount()) return;
        ApplyEngineSettings();
        if (IsPaused)
        {
            IsPaused = false;
            _state.Engine.Resume();
        }
        else
        {
            // 高分辨率警示：实际拟合尺寸长边 > 500 时弹出提醒
            if (!CheckHighResWarning()) return;

            _fitCount++;
            UpdateIter();
            // 进入步骤 3 时图片已加载；如果还没加载则加载
            if (!_state.Engine.HasImage && _state.SourceImage != null)
            {
                // 注意：本机 %TEMP%（= %LOCALAPPDATA%\Temp）对程序不可写，往那儿存会抛
                // 「A generic error occurred in GDI+」（Image.Save 对不可写路径就报这个含糊错）。
                // 所以按「exe 目录 → LocalAppData → 系统临时目录」的顺序挑第一个能写的。
                var tmpPath = System.IO.Path.Combine(
                    PickWritableDir() ?? System.IO.Path.GetTempPath(), $"geimg_src_{Guid.NewGuid():N}.png");
                try
                {
                    // 不能直接 `_state.SourceImage.Save(...)`：这张图是从流里读进来的，
                    // 源流关闭后 Save 必抛 GDI+「A generic error occurred」（实测 0x80004005）。
                    // 先物化一份副本，彻底摆脱对源流的依赖，再写到临时文件。
                    using (var copy = new Bitmap(_state.SourceImage))
                    using (var ms = new System.IO.MemoryStream())
                    {
                        copy.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        System.IO.File.WriteAllBytes(tmpPath, ms.ToArray());
                    }
                    _state.Engine.LoadImage(tmpPath);
                }
                catch (Exception ex)
                {
                    // 以前这里是 catch { }：载入失败被吞掉，Engine.Start() 因 _targetData==null
                    // 直接 return，界面就永远停在「拟合中…、0 个图元」。必须让它出声。
                    App.LogCrash("Start.LoadImage", ex);
                    Controls.Toast.Show("图片载入失败，已中止本次拟合（详情见 crash.log）",
                        Controls.Toast.ToastType.Error);
                    IsRunning = false;
                    RefreshCommandStates();
                    return;
                }
            }
            if (!_state.Engine.HasImage)
            {
                // 同一个坑的另一半：没有图就 Start()，引擎会静默 return
                App.LogCrash("Start.NoImage", null);
                Controls.Toast.Show("还没有可拟合的图片：请回到上一步重新选择图片",
                    Controls.Toast.ToastType.Error);
                IsRunning = false;
                RefreshCommandStates();
                return;
            }
            _state.Engine.Start();
        }
        IsRunning = true;
        RefreshCommandStates();
    }

    /// <summary>
    /// 高分辨率警示：实际拟合长边 &gt; <see cref="FittingEngine.HighResLongEdgeThreshold"/> 时弹窗。
    /// 返回 true 表示可以继续（用户点"我已知晓"，或选择"重设为500"后已重新装载）。
    /// </summary>
    /// <remarks>
    /// 阈值与判据和命令台的 <c>--ack-high-res</c> 共用（<see cref="FittingEngine.GateLongEdge"/>），
    /// 别在这里另写一个数：两边不一致会出现"界面放行、命令行拦下"。
    /// </remarks>
    private bool CheckHighResWarning()
    {
        var e = _state.Engine;
        if (!e.HasImage) return true;
        // OriginalWidth/Height 就是拟合分辨率（不含边缘补齐），与 GateLongEdge 算的是同一个数
        int longEdge = Math.Max(e.OriginalWidth, e.OriginalHeight);
        if (longEdge <= FittingEngine.HighResLongEdgeThreshold) return true;

        var dlg = new Views.HighResWarningDialog(longEdge)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        bool known = dlg.ShowDialog() == true;
        if (!known)
        {
            // 重设为 500 像素：改设置、保存、重新装载图片，随后继续拟合
            var s = e.Settings;
            int limit = FittingEngine.HighResLongEdgeThreshold;
            s.MaxDim = limit; s.UseCustomMaxDim = false; s.MaxDimPercent = 100;
            var p = LocalProfile.Current;
            p.MaxDim = limit; p.UseCustomMaxDim = false; p.MaxDimPercent = 100;
            LocalProfile.Save();
            ReloadSourceImage();
            Controls.Toast.Show($"已重设为 {limit} 像素并重新装载图片", Controls.Toast.ToastType.Success);
        }
        return true;
    }

    /// <summary>目标形状数校验：小于当前形状数时右上角报错并返回 false</summary>
    private bool ValidateTargetCount()
    {
        if (MaxShapes < ShapeCount)
        {
            Controls.Toast.Show($"目标形状数（{MaxShapes}）不能小于当前形状数（{ShapeCount}）",
                Controls.Toast.ToastType.Error);
            return false;
        }
        return true;
    }

    [RelayCommand]
    private void Pause()
    {
        _state.Engine.Pause();
        IsRunning = false;
        IsPaused = true;
        RefreshCommandStates();
    }

    [RelayCommand]
    private void Clear()
    {
        _state.Engine.Clear();
        _fitCount = 0;
        _optimizeCount = 0;
        IsRunning = false;
        IsPaused = false;
        ShapeCount = 0;
        MatchPercent = 0;
        Rmse = 0;
        Progress = 0;
        UpdateIter();
        RefreshCommandStates();
    }

    [RelayCommand]
    private void Undo()
    {
        if (!_state.Engine.Undo()) return;
        RefreshAfterHistoryChange("已撤销上一次拟合操作");
    }

    [RelayCommand]
    private void Redo()
    {
        if (!_state.Engine.Redo()) return;
        RefreshAfterHistoryChange("已重做下一次拟合操作");
    }

    private void RefreshAfterHistoryChange(string message)
    {
        RefreshStats();
        PublishEnginePreview();
        IsRunning = false;
        IsPaused = false;
        RefreshCommandStates();
        Controls.Toast.Show(message, Controls.Toast.ToastType.Success);
    }

    private void PublishEnginePreview()
    {
        var image = _state.Engine.CurrentImage;
        if (image == null) return;

        // 引擎没有任何锁：CurrentImage 返回的是拟合线程正在往上面画的位图。
        // 直接 new Bitmap(image) 会和绘制撞车，GDI+ 抛「参数无效」，
        // 而这里跑在 UI 线程的 BeginInvoke 里 —— 未捕获就会静默结束进程
        //（症状：点开始后界面像卡死，然后窗口消失）。
        // 对策：重试几次，实在拿不到就跳过这一帧。预览掉一帧无所谓，进程不能死。
        Bitmap? clone = null;
        for (int attempt = 0; attempt < 3 && clone is null; attempt++)
        {
            try { clone = new Bitmap(image); }
            catch { System.Threading.Thread.Sleep(8); }
        }
        if (clone is null) return;

        _state.ResultImage?.Dispose();
        _state.ResultImage = clone;
        ResultBitmap = clone;
    }

    [RelayCommand]
    private void Optimize()
    {
        // 全局数量优化：移除20%形状，只删不补
        _optimizeCount++;
        UpdateIter();
        _state.Engine.OptimizeExisting(0.2, false);
        IsRunning = false;
        IsPaused = false;
        RefreshCommandStates();
    }

    [RelayCommand]
    private void AutoPrecision()
    {
        // 直接拟合到目标形状数；目标值小于当前形状数时报错
        if (!ValidateTargetCount()) return;
        _fitCount++;
        UpdateIter();
        // 同步目标值到引擎，addCount=0 表示直接拟合到该目标，不再叠加新增数
        _state.Engine.Settings.MaxShapes = MaxShapes;
        _state.Engine.StartPrecisionFit(0);
        IsRunning = true;
        IsPaused = false;
        RefreshCommandStates();
    }

    [RelayCommand]
    private void SelectRoi()
    {
        // 通知 MainWindow 进入 ROI 选择模式
        RequestRoiSelection?.Invoke();
    }

    [RelayCommand]
    private void RoiOptimize()
    {
        // 框选范围优化：仅优化ROI内的形状，只删不补
        _optimizeCount++;
        UpdateIter();
        _state.Engine.OptimizeExisting(0.3, true);
        IsRunning = false;
        IsPaused = false;
        RefreshCommandStates();
    }

    [RelayCommand]
    private void RoiPrecision()
    {
        // 直接拟合到目标形状数；目标值小于当前形状数时报错
        if (!ValidateTargetCount()) return;
        _fitCount++;
        UpdateIter();
        // 同步目标值到引擎，addCount=0 表示直接拟合到该目标，不再叠加新增数
        _state.Engine.Settings.MaxShapes = MaxShapes;
        _state.Engine.StartPrecisionFit(0);
        IsRunning = true;
        IsPaused = false;
        RefreshCommandStates();
    }

    [RelayCommand]
    private void OpenAdvanced()
    {
        LoadAdvancedSettingsFromProfile();
        var s = _state.Engine.Settings;
        int oldMaxDim = s.MaxDim; bool oldCustom = s.UseCustomMaxDim; int oldPct = s.MaxDimPercent;
        if (RequestOpenAdvanced?.Invoke(s) == true)
        {
            bool resChanged = s.MaxDim != oldMaxDim || s.UseCustomMaxDim != oldCustom || s.MaxDimPercent != oldPct;
            SaveAdvancedSettingsToProfile();
            if (resChanged)
            {
                // 分辨率设置变化：自动重新装载图片使新分辨率生效
                ReloadSourceImage();
                Controls.Toast.Show("分辨率设置已更新，图片已重新装载", Controls.Toast.ToastType.Success);
            }
        }
    }

    /// <summary>重新装载源图（使新的分辨率设置生效）。已有拟合结果会被清空。</summary>
    private void ReloadSourceImage()
    {
        if (_state.SourceImage == null) return;
        var tmpPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"geimg_src_{Guid.NewGuid():N}.png");
        try
        {
            _state.SourceImage.Save(tmpPath, System.Drawing.Imaging.ImageFormat.Png);
            _state.Engine.LoadImage(tmpPath);
            RefreshStats();
            OnPropertyChanged(nameof(StartButtonText));
            NotifyResizeToast();
        }
        catch { }
    }

    /// <summary>右上角提示图片缩放情况</summary>
    private void NotifyResizeToast()
    {
        var e = _state.Engine;
        int ow = e.SourceOriginalWidth, oh = e.SourceOriginalHeight;
        if (ow <= 0 || oh <= 0) return;
        int fw = e.OriginalWidth, fh = e.OriginalHeight;
        if (fw >= ow && fh >= oh)
        {
            Controls.Toast.Show($"图片未缩放：{ow}×{oh}", Controls.Toast.ToastType.Info);
        }
        else
        {
            double pct = Math.Min((double)fw / ow, (double)fh / oh) * 100;
            Controls.Toast.Show($"图片已缩放：{ow}×{oh} → {fw}×{fh}（{pct:F0}%）", Controls.Toast.ToastType.Info);
        }
    }

    public event Action? RequestRoiSelection;
    public event Func<FittingSettings, bool>? RequestOpenAdvanced;

    private int _uiBusy;
    private long _lastUiTicks;
    private static readonly long _uiFreq = System.Diagnostics.Stopwatch.Frequency;

    private void OnEngineProgress(Bitmap? img, int shapes, double pct, double rmse, int progress)
    {
        // 数值更新限频 80ms：引擎每帧（10ms）都回调，若全部排队会压垮 UI 线程
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((now - _lastUiTicks) * 1000 < 80 * _uiFreq) return;
        _lastUiTicks = now;

        // 非阻塞：UI 繁忙时跳帧，不阻塞拟合线程
        if (System.Threading.Interlocked.CompareExchange(ref _uiBusy, 1, 0) != 0) return;

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                ShapeCount = shapes;
                MatchPercent = pct;
                Rmse = rmse;
                Progress = progress;
                if (img != null)
                {
                    // 只克隆一次：_resultBitmap 与 _state.ResultImage 共享同一引用
                    // （PreviewCanvas 绑定 State.ResultImage，引用变化即触发重绘缓存更新）
                    PublishEnginePreview();
                }
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _uiBusy, 0);
            }
        }));
    }

    private void OnEngineCompleted()
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            IsRunning = false;
            IsPaused = false;
            RefreshCommandStates();
        });
    }

    private void OnEngineOptimizeCompleted()
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            // 优化（只删不补）完成：刷新统计与预览，不弹"拟合完成"
            RefreshStats();
            PublishEnginePreview();
            IsRunning = false;
            IsPaused = false;
            RefreshCommandStates();
        });
    }

    private void RefreshStats()
    {
        ShapeCount = _state.Engine.ShapeCount;
        if (_state.Engine.InitialError > 0)
        {
            MatchPercent = (1 - _state.Engine.TotalError / _state.Engine.InitialError) * 100;
        }
        Progress = (int)Math.Clamp(MatchPercent, 0, 100);
    }

    private void UpdateIter() => IterText = $"拟合:{_fitCount} 优化:{_optimizeCount}";

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(StartButtonText));
    }

    partial void OnIsPausedChanged(bool value) => RefreshCommandStates();
    partial void OnIsRunningChanged(bool value) => RefreshCommandStates();
    partial void OnShapeCountChanged(int value) => RefreshCommandStates();
}
