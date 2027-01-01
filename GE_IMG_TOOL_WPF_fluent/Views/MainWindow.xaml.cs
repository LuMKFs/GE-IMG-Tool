using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using GE_IMG_Tool.Controls;
using GE_IMG_Tool.Services;
using GE_IMG_Tool.ViewModels;

namespace GE_IMG_Tool.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AiActivityWatcher _aiWatcher = new();
    private BlurEffect? _leftPanelBlur;
    private bool _aiOverlayShown;

    // AI 画面：预览里显示的位图由 Preview 持有并负责释放，这里只留引用用于比对
    private Bitmap? _aiSourceBmp;
    private Bitmap? _aiResultBmp;
    private string? _aiLoadedSourcePath;
    private string? _aiLoadedResultPath;
    private DateTime _aiSourceStamp = DateTime.MinValue;
    private DateTime _aiResultStamp = DateTime.MinValue;
    private int _aiResultPad = -1;

    /// <summary>轮询 AI 的实时结果图。命令台的进度回报只覆盖拟合，优化期间没有回报，所以这里独立轮询。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _aiImageTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(1200),
    };

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        Loaded += OnLoaded;
        _vm.Step3.RequestRoiSelection += () => Preview.IsSelectingRoi = true;
        _vm.Step3.SelectionChanged += () => Preview.InvalidateVisual();
        _vm.Step3.RequestOpenAdvanced += OnOpenAdvanced;
        Controls.Toast.Initialize(ToastContainer);

        // AI 覆盖层的呈现方式：scan（单行流）/ timeline（步骤时间线）。
        // 先用环境变量切换，方便两版并排对比；定稿后把默认值改成选中的那个。
        ApplyAiOverlayStyle();

        // 「AI 操作中」覆盖层：命令台往 ai/ 目录写，这里读同一份约定（方案 §11.8）
        _aiWatcher.Changed += OnAiActivityChanged;
        _aiImageTimer.Tick += (_, _) => ApplyAiImages();
        Closed += (_, _) => { _aiImageTimer.Stop(); _aiWatcher.Dispose(); };
        _vm.State.Engine.OnCompleted += () =>
        {
            // 对齐旧版：初步拟合（预留比例触发）完成后提示继续高精度拟合
            if (_vm.State.Engine.InitialFitCompleted)
                Toast.Show("初步拟合完成：已达到预设的初步拟合值，请继续使用高精度拟合", Toast.ToastType.Info);
            else
                Toast.Show("拟合完成", Toast.ToastType.Success);
        };
        // 优化完成不弹"拟合完成"通知（Step3 VM 已自行刷新统计与预览）

        // 版本水印
        EvtWatermark.Text = $"v{App.Version}";
    }

    private bool OnOpenAdvanced(FittingSettings settings)
    {
        var dlg = new AdvancedParamsDialog(settings) { Owner = this };
        // 「切换 LPGS 模型 / 版本」直接落到设置的拓展功能页
        dlg.OpenModelSettings = ShowCloudSettings;
        return dlg.ShowDialog() == true;
    }

    /// <summary>
    /// 打开设置并直接落在「云端」页。给首页"需要载入联网补丁"那句用。
    /// </summary>
    public void ShowCloudSettings()
    {
        _vm.OpenCloudSettingsCommand.Execute(null);
        // 等覆盖层真正切过去再点导航，否则 RadioButton 还没在可视树里
        Dispatcher.BeginInvoke(new Action(() => SettingsView.SelectTab(2)));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 首次运行：先问"装云端补丁，还是先离线开工"。
        // 向导里成功导入补丁会就地热加载，所以下面重新取一次 Api 就是联网实现了。
        if (WelcomeWindow.ShouldShow())
        {
            var welcome = new WelcomeWindow { Owner = this };
            welcome.ShowDialog();
        }

        var api = _vm.State.Api;

        // 离线版（没有云端补丁）：不联网、不弹注册窗——那扇窗在离线版里注定失败，
        // 弹出来只会让人以为程序坏了。拟合、预览、Lua/数据集导出全都照常可用。
        if (!api.IsAvailable)
        {
            _vm.StatusText = $"拟合与 Lua 导出可用 | {api.AvailabilityNote}";
        }
        else
        {
            // 启动时连接服务器检查注册状态
            await Task.Run(async () => await api.CheckDeviceAsync());
            if (api.IsRegistered)
            {
                _vm.StatusText = api.CheckError == "OFFLINE"
                    ? $"离线模式 | UID: {api.Uid} | 云端不可达"
                    : $"已注册 | UID: {api.Uid} | 配额: {api.QuotaRemaining}/{api.QuotaTotal}";
            }
            else
            {
                _vm.StatusText = "未注册 — 请先完成注册";
                // 自动弹出注册对话框
                var dlg = new RegisterDialog { DataContext = new RegisterViewModel(_vm.State), Owner = this };
                dlg.ShowDialog();
                // 注册完成后刷新状态
                if (api.IsRegistered)
                    _vm.StatusText = $"已注册 | UID: {api.Uid} | 配额: {api.QuotaRemaining}/{api.QuotaTotal}";
            }
        }

        // 恢复背景参考图
        var profile = LocalProfile.Current;
        if (!string.IsNullOrEmpty(profile.BackgroundImagePath) && System.IO.File.Exists(profile.BackgroundImagePath))
        {
            try
            {
                Preview.SetBackgroundImage(profile.BackgroundImagePath);
                if (!profile.ShowBackground) Preview.ToggleBackground();
                Preview.SetBackgroundOpacity(profile.BackgroundOpacity);
                CanvasStatus.Text = $"已恢复背景: {System.IO.Path.GetFileName(profile.BackgroundImagePath)}";
            }
            catch { }
        }

        // 初始适配窗口
        Preview.FitToWindow();

        // 监听 SharedState.SourceImage 变化 → 更新空提示
        _vm.State.PropertyChanged += OnSharedStateChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        UpdateEmptyHint();

        _aiWatcher.Start();

        // 首次运行：弹出新功能引导
        CheckFirstRun();
    }

    private void OnOpenWhatNew(object sender, RoutedEventArgs e) => OpenWhatNew();

    private void OpenWhatNew()
    {
        var dlg = new WhatNewWindow { Owner = this };
        dlg.ShowDialog();
    }

    /// <summary>首次运行（或版本更新）时弹出新功能引导，只弹一次</summary>
    private void CheckFirstRun()
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool");
            string flag = System.IO.Path.Combine(dir, "whatsnew.cfg");
            if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
            if (!System.IO.File.Exists(flag) || System.IO.File.ReadAllText(flag).Trim() != App.Version)
            {
                System.IO.File.WriteAllText(flag, App.Version);
                OpenWhatNew();
            }
        }
        catch { }
    }

    private void OnSharedStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SharedState.SourceImage) ||
            e.PropertyName == nameof(SharedState.ResultImage))
        {
            Dispatcher.Invoke(() =>
            {
                UpdateEmptyHint();
                Preview.InvalidateVisual();
            });
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentStep))
        {
            Dispatcher.Invoke(() =>
            {
                UpdateEmptyHint();
                // 进入步骤 3 时适配窗口
                if (_vm.CurrentStep == 2)
                {
                    Preview.FitToWindow();
                }
                // 进入步骤 4（导出）时：切换到结果视图并适配窗口，
                // 确保显示的是拟合形状（State.ResultImage）而非原图
                else if (_vm.CurrentStep == 3)
                {
                    Preview.SetMode(PreviewCanvas.PreviewMode.Result);
                    UpdateModeButtons();
                    Preview.FitToWindow();
                }
            });
        }
    }

    private void UpdateEmptyHint()
    {
        // AI 正在展示它的画面时，"请先添加图片"的提示是错的——右侧有图可看
        if (Preview.HasAiImage)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            return;
        }

        bool hasImage = _vm.State.SourceImage != null || _vm.Step3.ResultBitmap != null;
        EmptyHint.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
    }

    #region 预览模式切换

    private void OnShowSource(object sender, RoutedEventArgs e)
    {
        Preview.SetMode(PreviewCanvas.PreviewMode.Source);
        UpdateModeButtons();
    }

    private void OnShowResult(object sender, RoutedEventArgs e)
    {
        Preview.SetMode(PreviewCanvas.PreviewMode.Result);
        UpdateModeButtons();
    }

    private void OnShowOverlay(object sender, RoutedEventArgs e)
    {
        Preview.SetMode(PreviewCanvas.PreviewMode.Overlay);
        UpdateModeButtons();
    }

    private void UpdateModeButtons()
    {
        var mode = Preview.Mode;
        var activeStyle = (Style)FindResource("PclTonalButton");
        var inactiveStyle = (Style)FindResource("PclTextButton");
        BtnShowSource.Style = mode == PreviewCanvas.PreviewMode.Source ? activeStyle : inactiveStyle;
        BtnShowResult.Style = mode == PreviewCanvas.PreviewMode.Result ? activeStyle : inactiveStyle;
        BtnShowOverlay.Style = mode == PreviewCanvas.PreviewMode.Overlay ? activeStyle : inactiveStyle;
    }

    #endregion

    #region 缩放控件

    private void OnZoomIn(object sender, RoutedEventArgs e) => Preview.ZoomIn();
    private void OnZoomOut(object sender, RoutedEventArgs e) => Preview.ZoomOut();
    private void OnFitWindow(object sender, RoutedEventArgs e) => Preview.FitToWindow();
    private void OnResetView(object sender, RoutedEventArgs e) => Preview.ResetView();

    #region 背景参考图

    private void OnBackgroundClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var uploadItem = new MenuItem { Header = "上传背景图片..." };
        uploadItem.Click += OnUploadBackground;
        var clearItem = new MenuItem { Header = "清除背景图片", IsEnabled = Preview.HasBackgroundImage };
        clearItem.Click += (_, _) => { Preview.ClearBackgroundImage(); CanvasStatus.Text = "已清除背景图片"; LocalProfile.Current.BackgroundImagePath = null; LocalProfile.Save(); };
        var sep = new Separator();
        var showItem = new MenuItem { Header = "显示/隐藏背景", IsCheckable = true, IsChecked = Preview.IsBackgroundVisible };
        showItem.Click += (_, _) => { Preview.ToggleBackground(); };
        var opacityItem = new MenuItem { Header = "调整透明度..." };
        opacityItem.Click += OnAdjustOpacity;
        menu.Items.Add(uploadItem);
        menu.Items.Add(clearItem);
        menu.Items.Add(sep);
        menu.Items.Add(showItem);
        menu.Items.Add(opacityItem);
        menu.IsOpen = true;
    }

    private void OnUploadBackground(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
            Title = "选择参考背景图片"
        };
        if (dlg.ShowDialog() != true) return;
        Preview.SetBackgroundImage(dlg.FileName);
        CanvasStatus.Text = $"已加载背景: {System.IO.Path.GetFileName(dlg.FileName)}";
        Toast.Show($"已加载背景图片", Toast.ToastType.Success);
        // 持久化背景路径
        LocalProfile.Current.BackgroundImagePath = dlg.FileName;
        LocalProfile.Current.ShowBackground = true;
        LocalProfile.Save();
    }

    private void OnAdjustOpacity(object sender, RoutedEventArgs e)
    {
        var dlg = new Views.OpacityInputDialog { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            Preview.SetBackgroundOpacity((float)dlg.OpacityValue);
            CanvasStatus.Text = $"背景透明度: {dlg.OpacityValue:P0}";
            LocalProfile.Current.BackgroundOpacity = (float)dlg.OpacityValue;
            LocalProfile.Save();
        }
    }

    private void OnToggleBackground(object sender, RoutedEventArgs e)
    {
        Preview.ToggleBackground();
        CanvasStatus.Text = Preview.IsBackgroundVisible ? "显示背景" : "隐藏背景";
        LocalProfile.Current.ShowBackground = Preview.IsBackgroundVisible;
        LocalProfile.Save();
    }

    /// <summary>LPGS Logo 点击事件：打开 LPGS 文档网站</summary>
    private void OnLpgsLogoClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                // 这是**公开的文档站**，不是服务端接口地址，所以留在仓库里没问题。
                // secret-scan: allow 理由同上。
                FileName = "https://docs.lumkfs.cn/LPGS/",
                UseShellExecute = true
            });
        }
        catch { }
    }

    #endregion

    private void OnZoomChanged(float zoom)
    {
        Dispatcher.Invoke(() => ZoomLabel.Text = $"缩放: {zoom:P0}");
    }

    #endregion

    #region ROI 选择

    private void OnRoiSelected(Rectangle roi)
    {
        _vm.Step3.NotifySelection();
        CanvasStatus.Text = $"已框选: ({roi.X}, {roi.Y}) {roi.Width}×{roi.Height}";
        Toast.Show($"已框选区域 {roi.Width}×{roi.Height}", Toast.ToastType.Success);
    }

    #endregion

    #region 「AI 操作中」覆盖层

    /// <summary>活动流有变化：更新覆盖层可见性与命令列表。观察者用 DispatcherTimer 触发，已在 UI 线程。</summary>
    private void OnAiActivityChanged()
    {
        ApplyAiOverlay(_aiWatcher.IsActive);

        // 命令列表整体替换（新的在上）；列表很短，重建比增量同步简单可靠
        AiCommandList.ItemsSource = null;
        AiCommandList.ItemsSource = _aiWatcher.Commands;

        ApplyAiProgress(_aiWatcher.LatestProgress);
        ApplyAiRightPanel(_aiWatcher.LatestProgress, _aiWatcher.LatestRoi, _aiWatcher.IsActive);
        ApplyAiRoi(_aiWatcher.LatestRoi);
        ApplyAiImages();
    }

    /// <summary>
    /// 右侧状态栏的 AI 读数：阶段 + 进度条 + 图元数，以及当前框选摘要。
    /// 与左侧覆盖层同一份数据，但贴着画面，看拟合时不用把视线移到左栏。
    /// </summary>
    private void ApplyAiRightPanel(AiCommandEntry? progress, AiRoiInfo? roi, bool active)
    {
        if (!active)
        {
            AiRightPanel.Visibility = Visibility.Collapsed;
            EvtWatermarkHost.Visibility = Visibility.Visible;
            return;
        }

        AiRightPanel.Visibility = Visibility.Visible;
        // 实时读数占了右下角，水印先收起来，免得两段文字叠在一起
        EvtWatermarkHost.Visibility = Visibility.Collapsed;

        if (roi != null && roi.Width > 0)
        {
            AiRightRoiText.Text = roi.Display + (roi.State == "active" ? "  · 处理中" : "");
            AiRightRoiChip.Visibility = Visibility.Visible;
        }
        else
        {
            AiRightRoiChip.Visibility = Visibility.Collapsed;
        }

        if (progress == null)
        {
            // 正在操作、但还没有进度回报（例如刚载入图像 / 正在导出）：
            // 这里说"空闲"是错的 —— 覆盖层明明已经盖上了。
            AiRightPhaseText.Text = "AI 操作中";
            AiRightBar.Value = 0;
            AiRightCountText.Text = "";
            return;
        }

        int pct = progress.Target > 0
            ? (int)Math.Clamp(progress.Shapes * 100.0 / progress.Target, 0, 100)
            : 0;
        AiRightPhaseText.Text = progress.Phase switch
        {
            "initial" => "AI 初步拟合",
            "precision" => "AI 高精度拟合",
            _ => "AI 拟合中",
        };
        AiRightBar.Value = pct;
        AiRightCountText.Text = $"{progress.Shapes}/{progress.Target}   {progress.ImprovePercent:F1}%";
    }

    /// <summary>把 AI 框选的区域画到右侧画布上（坐标是源图像素，与 region 命令一致）。</summary>
    private void ApplyAiRoi(AiRoiInfo? roi)
    {
        if (roi == null || roi.Width <= 0 || !_aiWatcher.IsActive)
        {
            Preview.ClearAiRoi();
            return;
        }

        // 记录里的源图尺寸与当前显示的图不一致时不画——那说明这条框选是上一张图的遗留
        int w = _aiSourceBmp?.Width ?? roi.ImageWidth;
        int h = _aiSourceBmp?.Height ?? roi.ImageHeight;
        if (!roi.Matches(w, h)) { Preview.ClearAiRoi(); return; }

        Preview.SetAiRoi(
            new System.Drawing.Rectangle(roi.X, roi.Y, roi.Width, roi.Height),
            roi.Label, roi.State == "active", w, h);
    }

    /// <summary>
    /// AI 操作期间把右侧预览切到 <b>AI 会话</b>的图，并按需重载实时结果图。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不这么做的话，框选只能画在本地会话的图上，坐标再对也没有意义；
    /// 而且人也就看不到"AI 拟合到什么程度了"。结果图由命令台定期落盘（<c>result.png</c>），
    /// 这里只按修改时间重载。AI 收工后自动切回本地会话的预览。
    /// </para>
    /// <para>
    /// <b>换图必须连已加载的结果位图一起丢。</b> <c>image add</c> 是覆盖写同一个
    /// <c>source.png</c>，而上一张图的 <c>result.png</c> 还在原地、修改时间也没变——
    /// 只看"路径变了没"就会继续显示上一张图的拟合结果（画面与命令流对不上）。
    /// 判据用时间戳：结果图比源图旧，就说明它属于上一张图，不显示。
    /// </para>
    /// </remarks>
    private void ApplyAiImages()
    {
        if (!_aiWatcher.IsActive)
        {
            if (_aiLoadedSourcePath != null || _aiLoadedResultPath != null)
            {
                Preview.ClearAiImage();
                _aiSourceBmp = null;
                _aiResultBmp = null;
                _aiLoadedSourcePath = null;
                _aiLoadedResultPath = null;
                _aiSourceStamp = DateTime.MinValue;
                _aiResultStamp = DateTime.MinValue;
                UpdateEmptyHint();
            }
            return;
        }

        var srcPath = _aiWatcher.SessionSourcePng;
        var resPath = _aiWatcher.SessionResultPng;

        bool firstImage = !Preview.HasAiImage;

        // 源图：路径或内容（时间戳）任一变化都算换了图
        var srcStamp = StampOf(srcPath);
        bool sourceChanged = srcPath != _aiLoadedSourcePath || srcStamp != _aiSourceStamp;
        if (sourceChanged)
        {
            _aiSourceBmp = TryLoadImage(srcPath);
            _aiLoadedSourcePath = srcPath;
            _aiSourceStamp = srcStamp;

            _aiResultBmp = null;          // 上一张图的结果图不再对应（见方法注释）
            _aiLoadedResultPath = null;
            _aiResultStamp = DateTime.MinValue;
        }

        // 结果图的路径换了（换了会话）：手上这张位图已经不对应，先丢掉
        if (resPath != _aiLoadedResultPath && _aiResultBmp != null)
        {
            _aiResultBmp = null;
            _aiResultStamp = DateTime.MinValue;
        }

        Bitmap? freshResult = null;
        if (resPath != null && File.Exists(resPath))
        {
            var stamp = File.GetLastWriteTimeUtc(resPath);

            // 结果图比源图旧 = 上一张图留下的，不能显示
            bool belongsToThisImage = srcStamp == DateTime.MinValue || stamp >= srcStamp;

            if (belongsToThisImage && (stamp != _aiResultStamp || resPath != _aiLoadedResultPath))
            {
                freshResult = TryLoadImage(resPath);
                if (freshResult != null)
                {
                    _aiResultStamp = stamp;
                    _aiLoadedResultPath = resPath;
                }
            }
        }

        // 没有任何可画的、且这次也没有换图 → 不必重设画面（这个回调每 1.2 秒跑一次）
        if (_aiSourceBmp == null && _aiResultBmp == null && freshResult == null && !sourceChanged) return;

        var result = freshResult ?? _aiResultBmp;

        // pad 变了（换过 edge-aware 开关）也得重设，否则画面会偏一圈
        if (result != null && _aiWatcher.ResultPad != _aiResultPad)
        {
            Preview.SetAiImage(result, _aiSourceBmp, _aiWatcher.ResultPad);
            _aiResultBmp = result;
            _aiResultPad = _aiWatcher.ResultPad;
            UpdateEmptyHint();
            if (firstImage) Preview.FitAiImageToWindow();
            return;
        }

        Preview.SetAiImage(result, _aiSourceBmp, _aiWatcher.ResultPad);
        _aiResultBmp = result;
        if (firstImage) Preview.FitAiImageToWindow();
        UpdateEmptyHint();
    }

    /// <summary>文件的修改时间；文件不在就返回 MinValue（"还没出现"，与"存在但很旧"区分开）。</summary>
    private static DateTime StampOf(string? path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && File.Exists(path)
                ? File.GetLastWriteTimeUtc(path)
                : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>
    /// 读图。<b>必须先把字节读进内存再解码</b>，不能直接 <c>new Bitmap(path)</c>。
    /// </summary>
    /// <remarks>
    /// GDI+ 的 <c>new Bitmap(path)</c> 会一直持有文件句柄，直到这个 Bitmap 被 Dispose——
    /// 而命令台每 1.5 秒要用「写 .tmp 再 Move」的方式覆盖同一张 <c>result.png</c>。
    /// 两边一撞就是共享冲突，命令台那边又把异常静默吞了，表现为**拟合在跑、界面永远停在第一帧**
    /// （自测复现：result.png 停在开场那一帧，而 result.png.tmp 已经 250KB 且在长）。
    /// 读进内存后解码，句柄立刻释放，谁都不挡谁。
    /// </remarks>
    private static Bitmap? TryLoadImage(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            byte[] bytes;
            // FileShare.ReadWrite：写入方正在 Move 时也允许我们先读旧内容
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bytes = new byte[fs.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            if (bytes.Length == 0) return null;

            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;   // 文件可能正被替换，下一次轮询会再试
        }
    }

    /// <summary>
    /// 显示/隐藏拟合进度。"AI 在跑到第几个图元"是操作步骤可视化里最要紧的一格——
    /// 只有命令流的话，一次几十秒的拟合期间界面是静止的，看不出它在推进。
    /// </summary>
    private void ApplyAiProgress(AiCommandEntry? progress)
    {
        if (progress == null)
        {
            AiProgressPanel.Visibility = Visibility.Collapsed;
            return;
        }

        int pct = progress.Target > 0
            ? (int)Math.Clamp(progress.Shapes * 100.0 / progress.Target, 0, 100)
            : 0;
        var phase = progress.Phase switch
        {
            "initial" => "初步拟合",
            "precision" => "高精度拟合",
            _ => "拟合中",
        };
        AiProgressText.Text = $"{phase}  {progress.Shapes}/{progress.Target} 图元"
                            + $"   改善 {progress.ImprovePercent:F1}%"
                            + $"   {progress.At:HH:mm:ss}";
        AiProgressBar.Value = pct;
        AiProgressPanel.Visibility = Visibility.Visible;
    }

    private void ApplyAiOverlay(bool active)
    {
        if (active)
        {
            // 毛玻璃：模糊被覆盖的真实内容 + 半透明色罩。覆盖层自身在容器外，所以不会被一起模糊。
            // 只模糊"内容区 + 导航按钮"（LeftPanelLower），顶部标题与状态保持清晰——与设计稿一致。
            // 半径从 24 收到 12：24 在大面板上会把底下的文字糊成一片灰云，反而抢覆盖层文字的对比度。
            _leftPanelBlur ??= new BlurEffect { Radius = 12, RenderingBias = RenderingBias.Performance };
            LeftPanelLower.Effect = _leftPanelBlur;

            // 色罩要"半透明"才看得到底下的模糊内容，但太透就会和覆盖层的文字打架。
            // 0xE0 ≈ 88%：底子隐约可见（还能看出是哪个界面），文字对比度也够了。
            AiOverlayTint.Background = new SolidColorBrush(App.IsLightTheme
                ? System.Windows.Media.Color.FromArgb(0xDE, 0xF4, 0xF5, 0xF7)
                : System.Windows.Media.Color.FromArgb(0xE0, 0x10, 0x12, 0x16));

            AiOverlayNote.Text = string.IsNullOrWhiteSpace(_aiWatcher.ActiveNote)
                ? "命令台正在驱动本工具，界面操作暂时不可用。"
                : _aiWatcher.ActiveNote;

            // 这两句原来写的是 ai.begin / 心跳兜底 —— 那是命令台的内部术语，
            // 用户看到的应该只是"谁在操作、怎么让 AI 交还控制"。
            AiOverlaySource.Text = _aiWatcher.Source switch
            {
                "explicit" => "AI 已接管，界面操作暂时交给命令台",
                "heartbeat" => $"命令台正在操作（静默 {AiPaths.GraceSeconds} 秒后自动交还）",
                _ => "",
            };

            AiOverlay.Visibility = Visibility.Visible;
            _aiImageTimer.Start();

            if (!_aiOverlayShown) StartAiGlow();
        }
        else
        {
            LeftPanelLower.Effect = null;
            AiOverlay.Visibility = Visibility.Collapsed;
            AiProgressPanel.Visibility = Visibility.Collapsed;
            AiRightPanel.Visibility = Visibility.Collapsed;
            _aiImageTimer.Stop();
            StopAiGlow();
        }

        _aiOverlayShown = active;
    }

    /// <summary>覆盖层挡住了手工操作，所以必须留这个出口。</summary>
    private void OnAiTakeOver(object sender, RoutedEventArgs e)
    {
        if (AiActivityWatcher.RequestStop())
        {
            ApplyAiOverlay(false);
            _aiWatcher.RefreshNow();
            CanvasStatus.Text = "已接管界面；命令台若继续操作，覆盖层会再次出现";
            Controls.Toast.Show("已接管界面控制", Controls.Toast.ToastType.Success);
        }
        else
        {
            Controls.Toast.Show("接管失败：无法写入 AI 状态文件", Controls.Toast.ToastType.Error);
        }
    }

    #endregion


    #region 光流细线

    /// <summary>
    /// 光流长条：机器人/文字与下方终端之间的一条柔和彩色光带。
    /// 机器人本身不加光晕、面板边缘也不发光（按用户要求收敛到这一条上）。
    /// </summary>
    /// <summary>
    /// 选择 AI 命令流的呈现方式。
    /// <para>
    /// scan     —— 单行流：动词 + 行尾耗时。最干净，一眼扫过。
    /// timeline —— 步骤时间线：导线 + 节点 + 两行（动词 / 结果）。信息结构更清楚。
    /// </para>
    /// </summary>
    private void ApplyAiOverlayStyle()
    {
        // 默认 timeline（步骤时间线）。把 GEIMG_AI_OVERLAY 设成 scan 可以切回单行流，
        // 方便需要"更安静"的场合或以后做开关。
        var mode = Environment.GetEnvironmentVariable("GEIMG_AI_OVERLAY");
        var scan = string.Equals(mode, "scan", StringComparison.OrdinalIgnoreCase);
        var timeline = !scan;

        AiCommandList.ItemTemplate = (DataTemplate)FindResource(timeline ? "AiItemTimeline" : "AiItemScan");

        // 时间线自带"进行中"的节点，顶部那条扫描游标就多余了
        AiBarHost.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StartAiGlow()
    {
        StartFlowBar();
    }

    /// <summary>
    /// 光流细线（清雅版）：只用当前强调色的单色细线 + 一层极淡柔光。
    /// <para>
    /// 与彩色版的关键区别在"怎么流动"：不是换色，而是**平移遮罩里的透光段**——
    /// 线本身是纯强调色，遮罩是白色系的周期渐变（首尾同 alpha），
    /// 配合 <c>SpreadMethod=Repeat</c>，平移到下一个周期时画面完全重合，循环无缝。
    /// </para>
    /// <para>两端淡出由外层 OpacityMask 负责，与动画解耦。</para>
    /// </summary>
    private void StartFlowBar()
    {
        // 2px 游标从左扫到右，4 秒一圈、线性。没有模糊、没有渐变：
        // 光靠"实心块在动"，在任何 DPI 下都是干净的硬边。
        var travel = Math.Max(0, AiBarHost.Width - AiBarCursor.Width);
        AiBarCursorShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, travel, TimeSpan.FromSeconds(4))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            });

        // 机器人只做透明度呼吸。"在工作"不需要发光，需要的是节奏。
        Breathe(AiRobotHost, OpacityProperty, 0.5, 1.0, 2400);
    }

    private static void Breathe(DependencyObject target, DependencyProperty property,
        double from, double to, int milliseconds, int beginMs = 0)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = TimeSpan.FromMilliseconds(beginMs),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        ((IAnimatable)target).BeginAnimation(property, animation);
    }

    private void StopAiGlow()
    {
        AiBarCursorShift.BeginAnimation(TranslateTransform.XProperty, null);
        AiBarCursorShift.X = 0;

        AiRobotHost.BeginAnimation(OpacityProperty, null);
        AiRobotHost.Opacity = 1;
    }

    #endregion
}
