using System.Drawing;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.ViewModels;

/// <summary>
/// 全局共享状态：项目类型、项目名、源图、当前步骤。
/// 各 Step ViewModel 通过此类访问共享数据。
/// </summary>
public partial class SharedState : ObservableObject
{
    [ObservableProperty]
    private GiaProjectType _projectType = GiaProjectType.UiControl;

    [ObservableProperty]
    private string _projectName = "我的项目";

    [ObservableProperty]
    private Bitmap? _sourceImage;

    [ObservableProperty]
    private Bitmap? _resultImage;

    /// <summary>
    /// 当前是否处于拟合模式（影响预览和导航行为）。
    /// </summary>
    [ObservableProperty]
    private bool _isFittingMode;

    public FittingEngine Engine => AppServices.Instance.Engine;
    public ICloudGateway Api => AppServices.Instance.Api;
}

public partial class MainViewModel : ObservableObject
{
    private readonly SharedState _state;

    public SharedState State => _state;
    public Step1ViewModel Step1 { get; }
    public Step2ViewModel Step2 { get; }
    public Step3ViewModel Step3 { get; }
    public Step4ViewModel Step4 { get; }

    private readonly string[] _stepNames = { "对象模式设置", "添加图片", "拟合", "导出" };

    [ObservableProperty]
    private int _currentStep;

    [ObservableProperty]
    private string _subtitle = "选择对象模式和拟合参数";

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private int _quotaProgress;

    [ObservableProperty]
    private string _quotaTooltip = string.Empty;

    [ObservableProperty]
    private bool _isSettingsPage;

    private SettingsViewModel? _settingsVM;
    public SettingsViewModel SettingsVM => _settingsVM ??= new SettingsViewModel(_state);

    public string Title => "GE-IMG Tool";
    public string VersionText => $"v{App.Version} · 内置 LPGS 1.4.0";

    public MainViewModel()
    {
        _state = new SharedState();
        Step1 = new Step1ViewModel(_state);
        Step2 = new Step2ViewModel(_state);
        Step3 = new Step3ViewModel(_state);
        Step4 = new Step4ViewModel(_state);
        CurrentStep = 0;
        UpdateStepState();

        // 补丁在「首次使用向导」里被热加载后，首页的对象类型要从置灰状态恢复
        CloudPluginHost.PluginLoaded += () => OnPropertyChanged(nameof(IsOfflineMode));

        // 监听 SourceImage 变化以更新 CanGoNext
        _state.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(SharedState.SourceImage))
            {
                UpdateStepState();
            }
        };

        // 监听形状添加事件
        _state.Engine.OnShapeAdded += () =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() => UpdateStepState());
        };

        // 监听 Step3 的 IsRunning/ShapeCount 变化以更新 CanGoNext
        Step3.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(Step3ViewModel.IsRunning) ||
                e.PropertyName == nameof(Step3ViewModel.ShapeCount))
            {
                System.Windows.Application.Current?.Dispatcher.Invoke(() => UpdateStepState());
            }
        };

        // 监听 Step4 的 IsExported 变化以更新"回到首页"按钮
        Step4.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(Step4ViewModel.IsExported))
            {
                System.Windows.Application.Current?.Dispatcher.Invoke(() => UpdateStepState());
            }
        };
    }

    public string CurrentStepName => CurrentStep >= 0 && CurrentStep < _stepNames.Length
        ? _stepNames[CurrentStep] : string.Empty;

    /// <summary>
    /// 左侧步骤面板占的宽度权重。导出页（步骤 4）要放两栏
    ///（左：导出参数/尺寸/坐标；右：Lua 参数 + 压缩 + 导入教学），
    /// 所以给它多一点；其余步骤维持原来的 35:65。
    /// </summary>
    public GridLength StepPanelWidth => CurrentStep == 3
        ? new GridLength(52, GridUnitType.Star)
        : new GridLength(35, GridUnitType.Star);

    public GridLength PreviewPanelWidth => CurrentStep == 3
        ? new GridLength(48, GridUnitType.Star)
        : new GridLength(65, GridUnitType.Star);

    /// <summary>当前步骤的 ViewModel（供 ContentControl 绑定）</summary>
    public object CurrentStepVM => CurrentStep switch
    {
        0 => Step1,
        1 => Step2,
        2 => Step3,
        3 => Step4,
        _ => Step1
    };

    public bool CanGoBack => CurrentStep > 0;

    public bool CanGoNext => CurrentStep switch
    {
        0 => true,
        1 => _state.SourceImage != null,
        2 => !Step3.IsRunning && Step3.ShapeCount > 0,
        3 => Step4.IsExported,
        _ => false
    };

    public string NextButtonText => CurrentStep switch
    {
        2 => _state.Engine.AppliedShapes.Count > 0 ? "下一步 →" : "拟合中...",
        3 => Step4.IsExported ? "回到首页" : "导出后完成",
        _ => "下一步 →"
    };

    public bool IsLastStep => CurrentStep == 3;

    [RelayCommand]
    private void GoBack()
    {
        if (CurrentStep == 2 && _state.Engine.IsRunning)
        {
            _state.Engine.Pause();
        }
        if (CurrentStep == 2)
        {
            Step3.LeaveDocument();
            _state.Engine.Reset();
        }
        if (CurrentStep <= 0) return;
        CommitStep(CurrentStep);
        CurrentStep--;
        ApplyStep();
    }

    [RelayCommand]
    private void GoNext()
    {
        if (CurrentStep == 1 && _state.SourceImage == null)
        {
            FluentDialog.Show("请先添加一张图片", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (CurrentStep == 3)
        {
            // 完成 → 回到步骤 0
            ResetToHome();
            return;
        }
        if (CurrentStep < 3)
        {
            CommitStep(CurrentStep);
            CurrentStep++;
            ApplyStep();
        }
    }

    /// <summary>
    /// 当前是不是纯离线版（没装云端补丁）。
    /// 首页的"对象类型"只在导出 GIA 时才有意义，所以离线时会把它置灰并给一个跳转入口。
    /// </summary>
    public bool IsOfflineMode => !AppServices.Instance.Api.IsAvailable;

    /// <summary>
    /// 打开设置并直接落到「云端」页（给首页那句"需载入联网补丁"用）。
    /// </summary>
    [RelayCommand]
    private void OpenCloudSettings()
    {
        EnterSettings();
        IsSettingsPage = true;
        SettingsVM.SelectedTab = 2;
        SettingsVM.AccountTab?.RefreshIfNeeded();
        // 从「高级参数 → 切换 LPGS 模型」跳过来时，必须刷新算法核心卡，
        // 否则「当前核心」是空的（这个命令原先漏了这一步）。
        SettingsVM.CloudTab?.RefreshCloudState();
        SettingsVM.CloudTab?.RefreshCoreCard();
    }

    // 设置页要完全不透明：材质（Mica/亚克力）开着时，页面会透出背后的画布，
    // 读起来极其难受。进设置时临时关掉，退出时按原状态恢复。
    private bool _materialWasTranslucent;

    private void EnterSettings()
    {
        _materialWasTranslucent = Services.FluentMaterials.IsTranslucent;
        if (_materialWasTranslucent)
        {
            Services.FluentMaterials.SetEnabled(false);
            Services.FluentMaterials.Refresh();
        }
    }

    private void LeaveSettings()
    {
        if (!_materialWasTranslucent) return;
        Services.FluentMaterials.SetEnabled(true);
        Services.FluentMaterials.Refresh();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        EnterSettings();
        IsSettingsPage = true;
        // 刷新设置数据
        SettingsVM.AccountTab?.RefreshIfNeeded();
        SettingsVM.PersonalTab?.LoadIfNeeded();
        SettingsVM.AnnouncementsTab?.LoadIfNeeded();
        SettingsVM.CloudTab?.RefreshCloudState();   // 拓展功能页：补丁状态
        SettingsVM.CloudTab?.RefreshCoreCard();     // 拓展功能页：算法核心卡
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsPage = false;
        LeaveSettings();
    }

    private void CommitStep(int step)
    {
        if (step == 0)
        {
            _state.ProjectType = Step1.ProjectType;
            _state.ProjectName = Step1.ProjectName;
        }
    }

    private void ApplyStep()
    {
        switch (CurrentStep)
        {
            case 0:
                Step1.RefreshFromState();
                Subtitle = "选择对象模式和拟合参数";
                _state.IsFittingMode = false;
                break;
            case 1:
                Step2.RefreshFromState();
                Subtitle = "添加要拟合的图片";
                _state.IsFittingMode = false;
                break;
            case 2:
                Step3.OnEnterStep();
                Subtitle = "拟合模式 — 调整参数并开始拟合";
                _state.IsFittingMode = true;
                break;
            case 3:
                Step4.OnEnterStep();
                Subtitle = "导出拟合结果";
                _state.IsFittingMode = false;
                break;
        }
        UpdateStepState();
    }

    private void UpdateStepState()
    {
        OnPropertyChanged(nameof(CurrentStepName));
        OnPropertyChanged(nameof(CurrentStepVM));
        OnPropertyChanged(nameof(StepPanelWidth));
        OnPropertyChanged(nameof(PreviewPanelWidth));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(NextButtonText));
        OnPropertyChanged(nameof(IsLastStep));
    }

    private void ResetToHome()
    {
        Step3.LeaveDocument();
        _state.Engine.Reset();
        _state.SourceImage?.Dispose();
        _state.SourceImage = null;
        _state.ResultImage?.Dispose();
        _state.ResultImage = null;
        Step4.IsExported = false;
        CurrentStep = 0;
        ApplyStep();
    }

    partial void OnCurrentStepChanged(int value) => UpdateStepState();
}
