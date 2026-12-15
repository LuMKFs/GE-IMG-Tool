using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.ViewModels;

// ── 主 ViewModel ──

public partial class SettingsViewModel : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private int _selectedTab;

    public AppearanceTabVM AppearanceTab { get; }
    public AccountTabVM AccountTab { get; }
    public CloudTabVM CloudTab { get; }
    public PersonalTabVM PersonalTab { get; }
    public AnnouncementsTabVM AnnouncementsTab { get; }
    public AboutTabVM AboutTab { get; }

    public object CurrentTabVM => SelectedTab switch
    {
        0 => AppearanceTab,
        1 => AccountTab,
        2 => CloudTab,
        3 => PersonalTab,
        4 => AnnouncementsTab,
        5 => AboutTab,
        _ => AppearanceTab
    };

    public SettingsViewModel(SharedState state)
    {
        _state = state;
        AppearanceTab = new AppearanceTabVM();
        AccountTab = new AccountTabVM(state);
        CloudTab = new CloudTabVM(state);
        PersonalTab = new PersonalTabVM(state);
        AnnouncementsTab = new AnnouncementsTabVM(state);
        AboutTab = new AboutTabVM(state);

        // 在「设置 → 云端」里热装补丁之后，别的页签要跟着解除"离线"状态。
        // 那几个 IsCloudAvailable / CanCloudSync 是计算属性，没人通知就会一直显示旧状态。
        CloudPluginHost.PluginLoaded += () =>
        {
            AccountTab.RefreshCloudState();
            CloudTab.RefreshCloudState();
            PersonalTab.RefreshCloudState();
            AnnouncementsTab.RefreshCloudState();
            AboutTab.RefreshCloudState();
        };
    }

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentTabVM));
    }

    /// <summary>跳到「云端」页（账号页的离线提示、首页提示都指向这里）。</summary>
    [RelayCommand]
    private void OpenCloudTab() => SelectedTab = 2;
}

// ── 外观 Tab ──

public partial class AppearanceTabVM : ObservableObject
{
    /// <summary>主题模式：0 跟随系统 / 1 浅色 / 2 深色。切换即时生效，不需要重启。</summary>
    [ObservableProperty]
    private int _themeModeIndex = (int)App.ThemeMode;

    [ObservableProperty]
    private int _selectedAccentIndex;

    /// <summary>
    /// 透明材质（Mica）开关。
    ///
    /// **只做读写代理**，真值在 <see cref="App.MaterialEnabled"/>（= FluentMaterials.IsTranslucent）。
    /// 不缓存一份的原因：材质会被“环境自动降级”（远程桌面 / 关掉透明效果）改掉，
    /// 缓存一份就会出现“界面明明透明、开关却显示关闭”这种对不上号的状态。
    /// </summary>
    public bool MaterialEnabled
    {
        get => App.MaterialEnabled;
        set
        {
            if (value == App.MaterialEnabled) return;
            App.SetMaterialEnabled(value);

            // 注意：不能在这里直接 OnPropertyChanged。
            // 此刻正处在“控件 → 源”的绑定更新过程中，WPF 会把这次通知吞掉，
            // 结果就是“材质已经关了、开关还显示开”。丢到下一个消息循环再通知。
            NotifyMaterialDeferred();
        }
    }

    private void NotifyMaterialDeferred()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            OnPropertyChanged(nameof(MaterialEnabled));
            OnPropertyChanged(nameof(MaterialHint));
            OnPropertyChanged(nameof(MaterialToggleEnabled));
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            OnPropertyChanged(nameof(MaterialEnabled));
            OnPropertyChanged(nameof(MaterialHint));
            OnPropertyChanged(nameof(MaterialToggleEnabled));
        }));
    }

    public bool MaterialSupported => App.MaterialSupported;
    public string MaterialHint => App.MaterialDescription;

    /// <summary>
    /// 开关能不能点。环境不支持时禁用（避免用户点了也还是黑底），
    /// 但如果它当前是开着的（比如被强制 on 过），必须留一条“关回去”的路，不能锁死。
    /// </summary>
    public bool MaterialToggleEnabled => MaterialSupported || MaterialEnabled;

    // 强调色列表与 App.Accents 同步（最后一项「系统」跟随 Windows 主题色）
    public App.AccentItem[] Accents => App.Accents;

    public string AccentName => Accents[SelectedAccentIndex].Name;
    public string AccentColor => Accents[SelectedAccentIndex].Hex;

    /// <summary>当前主题的文字描述；跟随系统时会把系统当前是浅色还是深色说清楚。</summary>
    public string ThemeSummary => App.ThemeMode switch
    {
        AppThemeMode.Light => "浅色",
        AppThemeMode.Dark => "深色",
        _ => App.IsLightTheme ? "跟随系统（当前浅色）" : "跟随系统（当前深色）",
    };

    public AppearanceTabVM()
    {
        // 系统切深色/浅色或改主题色时，描述文字要跟着更新
        App.AppearanceChanged += () =>
        {
            OnPropertyChanged(nameof(ThemeSummary));
            OnPropertyChanged(nameof(MaterialHint));
            OnPropertyChanged(nameof(MaterialSupported));
            OnPropertyChanged(nameof(MaterialToggleEnabled));
            OnPropertyChanged(nameof(MaterialEnabled));
        };
        // 读取已保存的 accent
        try
        {
            string path = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GE_IMG_Tool", "accent.cfg");
            if (System.IO.File.Exists(path))
            {
                var idx = int.TryParse(System.IO.File.ReadAllText(path).Trim(), out var v) ? v : 0;
                SelectedAccentIndex = v >= 0 && v < Accents.Length ? v : 0;
            }
        }
        catch { }
    }

    partial void OnThemeModeIndexChanged(int value)
    {
        // 即时生效：换令牌字典 + 重算强调色阶梯 + 刷新窗口 DWM 属性，全在内存里完成
        App.SetThemeMode((AppThemeMode)value);
        OnPropertyChanged(nameof(ThemeSummary));
    }

    partial void OnSelectedAccentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(AccentName));
        OnPropertyChanged(nameof(AccentColor));
        // 运行时应用强调色（无需重启）
        App.ApplyAccent(value);
        Controls.Toast.Show($"已切换强调色：{AccentName}", Controls.Toast.ToastType.Success);
        // 保存 accent 选择
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GE_IMG_Tool");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "accent.cfg"), value.ToString());
        }
        catch { }
    }
}

// ── 账号 Tab ──

public partial class AccountTabVM : ObservableObject
{
    private readonly SharedState _state;
    private bool _hasRefreshed;

    [ObservableProperty]
    private string _uid = string.Empty;

    [ObservableProperty]
    private bool _isRegistered;

    [ObservableProperty]
    private int _quotaRemaining;

    [ObservableProperty]
    private int _quotaTotal;

    [ObservableProperty]
    private string _quotaResetText = string.Empty;

    public AccountTabVM(SharedState state)
    {
        _state = state;
    }

    public void RefreshIfNeeded()
    {
        if (_hasRefreshed) return;
        _hasRefreshed = true;
        RefreshFromApi();
    }

    public void RefreshFromApi()
    {
        var api = _state.Api;

        // 离线版没有身份可谈：显示成"离线版"而不是"未注册"。
        // 后者会让人以为要去注册，而离线版根本没有注册这条路。
        if (!api.IsAvailable)
        {
            Uid = "—";
            IsRegistered = false;
            QuotaRemaining = 0;
            QuotaTotal = 0;
            QuotaResetText = "离线版：未连接云端（装上云端补丁后可用）";
            return;
        }

        Uid = api.Uid ?? string.Empty;
        IsRegistered = api.IsRegistered;
        QuotaRemaining = api.QuotaRemaining;
        QuotaTotal = api.QuotaTotal;
        QuotaResetText = api.NextResetTime ?? $"{api.QuotaResetInHours:F1} 小时后重置";
    }

    /// <summary>有没有云端能力。没有时整页账号信息（UID / 配额 / 注册）都没有意义。</summary>
    public bool IsCloudAvailable => _state.Api.IsAvailable;

    /// <summary>补丁热装之后调用：解除离线态，并重新拉一次设备信息。</summary>
    public void RefreshCloudState()
    {
        OnPropertyChanged(nameof(IsCloudAvailable));
        if (IsCloudAvailable)
        {
            IsRegistered = _state.Api.IsRegistered;
            RefreshFromApi();
        }
    }

    [RelayCommand]
    private async Task CheckDeviceAsync()
    {
        await _state.Api.CheckDeviceAsync();
        RefreshFromApi();
    }

    [RelayCommand]
    private void Register()
    {
        if (!_state.Api.IsAvailable)
        {
            FluentDialog.Show(OfflineCloudGateway.Explanation, "离线版",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        var dlg = new Views.RegisterDialog { DataContext = new RegisterViewModel(_state) };
        dlg.ShowDialog();
        RefreshFromApi();
    }
}

// ── 云端 Tab ──

public partial class CloudTabVM : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private string _clientType = "GEIMG";

    [ObservableProperty]
    private string _clientVersion = App.Version;

    /// <summary>云端补丁的状态说明（是否已启用 / 装在哪 / 为什么没启用）。</summary>
    [ObservableProperty]
    private string _patchStatus = string.Empty;

    /// <summary>有没有配置官方下载源。没配置时"下载补丁"按钮禁用。</summary>
    public bool CanDownloadPatch => CloudPatchSource.IsConfigured;

    public CloudTabVM(SharedState state)
    {
        _state = state;
        PatchStatus = DescribePatch();
    }

    /// <summary>补丁热装之后刷新补丁状态文案与按钮可用性。</summary>
    public void RefreshCloudState()
    {
        PatchStatus = DescribePatch();
        OnPropertyChanged(nameof(CanDownloadPatch));
    }

    // ── 算法核心卡（原来在「关于」页，现并入拓展功能）──
    [ObservableProperty] private string _coreName = "—";
    [ObservableProperty] private string _coreVersion = "";
    [ObservableProperty] private string _coreSourceText = "";
    [ObservableProperty] private string _corePathText = "";
    [ObservableProperty] private string _coreStatus = "";

    /// <summary>可切换的核心清单（内置 + lpgs\ 下的 DLL）。</summary>
    [ObservableProperty] private ObservableCollection<string> _coreChoices = new();

    [ObservableProperty] private int _selectedCoreIndex = -1;

    static IReadOnlyList<(string Label, string? Path)> _coreList = Array.Empty<(string, string?)>();

    public void RefreshCoreCard()
    {
        try { Services.Lpgs.LpgsCoreHost.EnsureLoaded(); } catch { }
        var core = Services.Lpgs.LpgsCoreHost.Current;
        CoreName = core.Name;
        CoreVersion = core.Version;
        CoreSourceText = Services.Lpgs.LpgsCoreHost.HasPlugin
            ? "来源：外挂插件（lpgs\\ 目录，可随时替换）"
            : "来源：内置实现（把核心 DLL 放进 lpgs\\ 即可替换）";
        CorePathText = Services.Lpgs.LpgsCoreHost.Source;
        CoreStatus = Services.Lpgs.LpgsCoreHost.LoadError is { Length: > 0 } e ? $"加载失败：{e}" : "";
        RefreshCoreChoices();
    }

    /// <summary>刷新「选择核心」下拉，并选中当前生效的那一项。</summary>
    private void RefreshCoreChoices()
    {
        _coreList = Services.Lpgs.LpgsCoreHost.AvailableCores();
        CoreChoices = new ObservableCollection<string>(_coreList.Select(x => x.Label));

        var cur = Services.Lpgs.LpgsCoreHost.Source;
        int idx = 0;
        for (int i = 0; i < _coreList.Count; i++)
        {
            var p = _coreList[i].Path;
            if (p == null)
            {
                if (string.Equals(cur, "built-in", StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            }
            else if (string.Equals(p, cur, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        }
        SelectedCoreIndex = idx;
    }

    /// <summary>切到下拉里选中的那个核心（持久化，下次启动仍然用它）。</summary>
    [RelayCommand]
    private void SwitchCore()
    {
        if (SelectedCoreIndex < 0 || SelectedCoreIndex >= _coreList.Count) return;
        var pick = _coreList[SelectedCoreIndex];
        Services.Lpgs.LpgsCoreHost.SwitchTo(pick.Path);
        RefreshCoreCard();
        if (string.IsNullOrEmpty(CoreStatus)) CoreStatus = $"已切换到：{pick.Label}";
    }

    [RelayCommand]
    private void ReloadCore()
    {
        Services.Lpgs.LpgsCoreHost.Reload();
        RefreshCoreCard();
        if (string.IsNullOrEmpty(CoreStatus)) CoreStatus = "已重新加载";
    }

    [RelayCommand]
    private void ImportCore()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 LPGS 核心 DLL",
            Filter = "算法核心 (*.dll)|*.dll|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "lpgs");
        System.IO.Directory.CreateDirectory(dir);
        var dest = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(dialog.FileName));
        try { System.IO.File.Copy(dialog.FileName, dest, overwrite: true); }
        catch (Exception ex) { CoreStatus = $"复制失败：{ex.Message}"; return; }
        // 导入即切换：否则用户导进来还得再点一次，容易以为没生效
        Services.Lpgs.LpgsCoreHost.SwitchTo(dest);
        RefreshCoreCard();
        if (string.IsNullOrEmpty(CoreStatus)) CoreStatus = $"已导入并切换到：{System.IO.Path.GetFileName(dest)}";
    }

    private static string DescribePatch()
    {
        if (CloudPluginHost.HasPlugin)
        {
            var version = CloudPluginInstaller.InstalledVersion;
            return $"已启用：{CloudPluginHost.PluginName}" +
                   (string.IsNullOrEmpty(version) ? "" : $"（v{version}）");
        }

        var reason = CloudPluginHost.LoadError;
        var where = CloudPluginInstaller.IsInstalled
            ? $"已安装但未启用：{CloudPluginInstaller.InstalledPath}"
            : "未安装：当前是离线版";

        return string.IsNullOrEmpty(reason) ? where : $"{where}\n原因：{reason}";
    }

    [RelayCommand]
    private void ImportPatch()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择云端补丁",
            Filter = "补丁程序集 (*.dll)|*.dll|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;

        var result = CloudPluginInstaller.ImportFromFile(dialog.FileName);
        PatchStatus = result.Message;
        if (result.Success)
        {
            // 热加载成功：云端能力与身份立刻可用
            OnPropertyChanged(nameof(CanDownloadPatch));
        }
    }

    [RelayCommand]
    private async Task DownloadPatchAsync()
    {
        if (!CloudPatchSource.IsConfigured)
        {
            PatchStatus = "这个版本没有配置补丁下载源，请手动下载后用「导入云端补丁」。";
            return;
        }

        PatchStatus = "正在下载并校验…";
        var result = await CloudPluginInstaller.DownloadAndInstallAsync();
        PatchStatus = result.Message;
    }

}

// ── 个人设置 Tab ──

public partial class PersonalTabVM : ObservableObject
{
    private readonly SharedState _state;
    private bool _hasLoaded;

    public ObservableCollection<SettingGroup> Groups { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isNotAvailable;

    [ObservableProperty]
    private bool _isPublicAccount;

    public bool HasSettings => Groups.Any(g => g.Items.Count > 0);
    public bool HasNoSettings => !_hasLoaded || !Groups.Any(g => g.Items.Count > 0);
    public bool CanCloudSync => !IsPublicAccount && _state.Api.IsAvailable;

    /// <summary>不可用提示的文案：离线版与公共账号要说不同的话，别一句文案打天下。</summary>
    public string NotAvailableText => !_state.Api.IsAvailable
        ? "离线版：没有云端可同步，设置只保存在本地。"
        : "公共账号不支持云端同步，设置仅保存在本地。";

    /// <summary>补丁热装之后：解除横幅，并让下次进页时重新从云端加载一次。</summary>
    public void RefreshCloudState()
    {
        OnPropertyChanged(nameof(CanCloudSync));
        OnPropertyChanged(nameof(NotAvailableText));
        if (_state.Api.IsAvailable)
        {
            IsNotAvailable = false;
            _hasLoaded = false;
        }
    }

    public PersonalTabVM(SharedState state)
    {
        _state = state;
    }

    public void LoadIfNeeded()
    {
        if (_hasLoaded) return;
        _hasLoaded = true;
        _ = LoadAsync();
    }

    /// <summary>进入页面时重置所有分组为折叠状态</summary>
    public void ResetExpansion()
    {
        foreach (var group in Groups)
            group.IsExpanded = false;
    }

    /// <summary>从本地 Profile 构建设置分组</summary>
    private void BuildGroupsFromLocal()
    {
        var p = LocalProfile.Current;
        Groups.Clear();

        // 拟合参数
        var fitting = new SettingGroup { Category = SettingCategory.Fitting, Title = "拟合参数", SyncEnabled = true, IsExpanded = false };
        fitting.Items.Add(new SettingItem { Key = "max_shapes", Value = p.MaxShapes.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "candidates", Value = p.Candidates.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "speed", Value = p.Speed.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "reserve_ratio", Value = p.ReserveRatio.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "alpha_threshold", Value = p.AlphaThreshold.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "bg_color_index", Value = p.BgColorIndex.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Enum,
            Options = new() { new() { Label = "黑色", Value = "0" }, new() { Label = "白色", Value = "1" }, new() { Label = "透明", Value = "2" } } });
        fitting.Items.Add(new SettingItem { Key = "is_transparent_mode", Value = p.IsTransparentMode.ToString().ToLowerInvariant(), Category = SettingCategory.Fitting, Type = SettingType.Bool });
        fitting.Items.Add(new SettingItem { Key = "use_alternate_bg", Value = p.UseAlternateBg.ToString().ToLowerInvariant(), Category = SettingCategory.Fitting, Type = SettingType.Bool });
        fitting.Items.Add(new SettingItem { Key = "alternate_interval", Value = p.AlternateInterval.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "edge_aware_mode", Value = p.EdgeAwareMode.ToString().ToLowerInvariant(), Category = SettingCategory.Fitting, Type = SettingType.Bool });
        fitting.Items.Add(new SettingItem { Key = "max_dim", Value = p.MaxDim.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        fitting.Items.Add(new SettingItem { Key = "use_custom_max_dim", Value = p.UseCustomMaxDim.ToString().ToLowerInvariant(), Category = SettingCategory.Fitting, Type = SettingType.Bool });
        fitting.Items.Add(new SettingItem { Key = "max_dim_percent", Value = p.MaxDimPercent.ToString(), Category = SettingCategory.Fitting, Type = SettingType.Text });
        Groups.Add(fitting);

        // 外观设置
        var appearance = new SettingGroup { Category = SettingCategory.Appearance, Title = "外观设置", SyncEnabled = true, IsExpanded = false };
        appearance.Items.Add(new SettingItem { Key = "theme", Value = App.IsLightTheme ? "light" : "dark", Category = SettingCategory.Appearance, Type = SettingType.Enum,
            Options = new() { new() { Label = "深色", Value = "dark" }, new() { Label = "浅色", Value = "light" } } });
        appearance.Items.Add(new SettingItem { Key = "accent_index", Value = "0", Category = SettingCategory.Appearance, Type = SettingType.AccentPicker });
        Groups.Add(appearance);

        // 背景图片设置
        var background = new SettingGroup { Category = SettingCategory.Background, Title = "背景图片设置", SyncEnabled = false, IsExpanded = false };
        background.Items.Add(new SettingItem { Key = "bg_image_path", Value = p.BackgroundImagePath ?? "", Category = SettingCategory.Background, Type = SettingType.Text });
        background.Items.Add(new SettingItem { Key = "bg_opacity", Value = p.BackgroundOpacity.ToString("F2"), Category = SettingCategory.Background, Type = SettingType.Text });
        background.Items.Add(new SettingItem { Key = "show_background", Value = p.ShowBackground.ToString().ToLowerInvariant(), Category = SettingCategory.Background, Type = SettingType.Bool });
        Groups.Add(background);
    }

    /// <summary>从云端返回的设置字典合并到已有分组</summary>
    private void MergeCloudSettings(Dictionary<string, object> cloudSettings)
    {
        foreach (var group in Groups)
        {
            foreach (var item in group.Items)
            {
                if (cloudSettings.TryGetValue(item.Key, out var val))
                {
                    item.Value = val?.ToString() ?? "";
                }
            }
        }
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        IsLoading = true;
        StatusText = "正在加载...";
        IsNotAvailable = false;

        IsPublicAccount = LocalProfile.IsPublicAccount(_state.Api.Uid);

        // 先从本地构建分组
        BuildGroupsFromLocal();

        // 离线版：没有云端可读，但本地设置照样能用 —— 明确说清楚，而不是报"加载失败"
        if (!_state.Api.IsAvailable)
        {
            IsNotAvailable = true;
            StatusText = "离线版：设置只保存在本地，装上云端补丁后可跨设备同步。";
            IsLoading = false;
            OnPropertyChanged(nameof(NotAvailableText));
            OnPropertyChanged(nameof(HasSettings));
            OnPropertyChanged(nameof(HasNoSettings));
            OnPropertyChanged(nameof(CanCloudSync));
            return;
        }

        if (IsPublicAccount)
        {
            IsNotAvailable = true;
            StatusText = "公共账号不支持云端同步，设置仅保存在本地";
            IsLoading = false;
            OnPropertyChanged(nameof(HasSettings));
            OnPropertyChanged(nameof(HasNoSettings));
            OnPropertyChanged(nameof(CanCloudSync));
            return;
        }

        try
        {
            var result = await _state.Api.GetSettingsAsync();
            if (result.Error == "SETTINGS_NOT_AVAILABLE")
            {
                IsNotAvailable = true;
                IsPublicAccount = true;
                StatusText = "公共账号不支持设置同步，设置仅保存在本地";
            }
            else if (result.Error != null)
            {
                StatusText = $"加载失败: {ApiErrorMessages.GetMessageWithCode(result.Error, result.Message)}";
            }
            else
            {
                MergeCloudSettings(result.Settings);
                StatusText = result.SyncedAt != null ? $"已从云端加载 ({result.SyncedAt})" : "已加载";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"加载异常: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasSettings));
            OnPropertyChanged(nameof(HasNoSettings));
            OnPropertyChanged(nameof(CanCloudSync));
        }
    }

    /// <summary>背景同步开关变化时弹窗提示</summary>
    public bool OnBackgroundSyncToggled()
    {
        var bgGroup = Groups.FirstOrDefault(g => g.Category == SettingCategory.Background);
        if (bgGroup != null && bgGroup.SyncEnabled)
        {
            var result = FluentDialog.Show(
                "开启背景图片同步需要各设备上的图片路径完全一致，否则不会生效。\n\n确定要开启吗？",
                "背景图片同步提示",
                System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Warning);
            if (result != System.Windows.MessageBoxResult.OK)
            {
                bgGroup.SyncEnabled = false;
                return false;
            }
        }
        return true;
    }

    /// <summary>收集所有启用了同步的设置项</summary>
    private Dictionary<string, object> CollectSyncSettings()
    {
        var dict = new Dictionary<string, object>();
        foreach (var group in Groups)
        {
            if (!group.SyncEnabled) continue;
            foreach (var item in group.Items)
            {
                dict[item.Key] = item.Value;
            }
        }
        return dict;
    }

    /// <summary>从云端加载到本地</summary>
    [RelayCommand(CanExecute = nameof(CanCloudSync))]
    private async Task LoadFromCloudAsync()
    {
        IsLoading = true;
        StatusText = "正在从云端加载...";
        try
        {
            var result = await _state.Api.GetSettingsAsync();
            if (result.Error != null)
            {
                StatusText = $"加载失败: {ApiErrorMessages.GetMessageWithCode(result.Error, result.Message)}";
                Controls.Toast.Show(StatusText, Controls.Toast.ToastType.Error);
            }
            else
            {
                MergeCloudSettings(result.Settings);
                // 保存到本地
                ApplyToProfile();
                LocalProfile.Save();
                StatusText = result.SyncedAt != null ? $"已从云端加载 ({result.SyncedAt})" : "已加载";
                Controls.Toast.Show("已从云端加载设置", Controls.Toast.ToastType.Success);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"加载异常: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasSettings));
            OnPropertyChanged(nameof(HasNoSettings));
        }
    }

    /// <summary>上传本地设置到云端</summary>
    [RelayCommand(CanExecute = nameof(CanCloudSync))]
    private async Task UploadToCloudAsync()
    {
        IsLoading = true;
        StatusText = "正在上传到云端...";
        try
        {
            // 先保存到本地
            ApplyToProfile();
            LocalProfile.Save();

            var dict = CollectSyncSettings();
            var result = await _state.Api.UpdateSettingsAsync(dict);
            if (result.Success)
            {
                var p = LocalProfile.Current;
                p.LastCloudSync = DateTimeOffset.Now.ToString("u");
                LocalProfile.Save();
                StatusText = $"已上传到云端 ({result.SyncedAt ?? DateTime.Now.ToString("O")})";
                Controls.Toast.Show("已上传到云端", Controls.Toast.ToastType.Success);
            }
            else
            {
                StatusText = $"上传失败: {ApiErrorMessages.GetMessageWithCode(result.Error, result.Message)}";
                Controls.Toast.Show(StatusText, Controls.Toast.ToastType.Error);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"上传异常: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>保存到本地</summary>
    [RelayCommand]
    private void SaveLocal()
    {
        ApplyToProfile();
        LocalProfile.Save();
        StatusText = "已保存到本地";
        Controls.Toast.Show("设置已保存到本地", Controls.Toast.ToastType.Success);
    }

    /// <summary>将当前设置项值写回 LocalProfile</summary>
    private void ApplyToProfile()
    {
        var p = LocalProfile.Current;
        foreach (var group in Groups)
        {
            foreach (var item in group.Items)
            {
                try
                {
                    switch (item.Key)
                    {
                        case "max_shapes": p.MaxShapes = int.Parse(item.Value); break;
                        case "bg_color_index": p.BgColorIndex = int.Parse(item.Value); break;
                        case "is_transparent_mode": p.IsTransparentMode = item.BoolValue; break;
                        case "use_alternate_bg": p.UseAlternateBg = item.BoolValue; break;
                        case "alternate_interval": p.AlternateInterval = int.Parse(item.Value); break;
                        case "candidates": p.Candidates = int.Parse(item.Value); break;
                        case "speed": p.Speed = int.Parse(item.Value); break;
                        case "reserve_ratio": p.ReserveRatio = double.Parse(item.Value); break;
                        case "alpha_threshold": p.AlphaThreshold = int.Parse(item.Value); break;
                        case "edge_aware_mode": p.EdgeAwareMode = item.BoolValue; break;
                        case "max_dim": p.MaxDim = int.Parse(item.Value); break;
                        case "use_custom_max_dim": p.UseCustomMaxDim = item.BoolValue; break;
                        case "max_dim_percent": p.MaxDimPercent = int.Parse(item.Value); break;
                        case "bg_image_path": p.BackgroundImagePath = item.Value; break;
                        case "bg_opacity": p.BackgroundOpacity = float.Parse(item.Value); break;
                        case "show_background": p.ShowBackground = item.BoolValue; break;
                    }
                }
                catch { }
            }
        }
    }
}

public enum SettingType { Text, Bool, Enum, AccentPicker }
public enum SettingCategory { Fitting, Appearance, Background }

public class SettingItem : ObservableObject
{
    public string Key { get; set; } = "";

    private string _value = "";
    public string Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value))
            {
                OnPropertyChanged(nameof(BoolValue));
                OnPropertyChanged(nameof(SelectedIndex));
            }
        }
    }

    public SettingType Type { get; set; } = SettingType.Text;
    public SettingCategory Category { get; set; } = SettingCategory.Fitting;

    /// <summary>Key 的中文显示名</summary>
    public string DisplayKey => SettingKeyTranslator.Translate(Key);

    /// <summary>布尔值绑定用</summary>
    public bool BoolValue
    {
        get => Value.Equals("true", StringComparison.OrdinalIgnoreCase) || Value == "1";
        set => Value = value.ToString().ToLowerInvariant();
    }

    /// <summary>枚举选项列表（Type==Enum 时使用）</summary>
    public List<EnumOption>? Options { get; set; }

    /// <summary>当前选中的枚举索引</summary>
    public int SelectedIndex
    {
        get
        {
            if (Options == null) return -1;
            for (int i = 0; i < Options.Count; i++)
                if (Options[i].Value == Value) return i;
            return -1;
        }
        set
        {
            if (Options != null && value >= 0 && value < Options.Count)
                Value = Options[value].Value;
        }
    }
}

public class EnumOption
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>大类分组</summary>
public partial class SettingGroup : ObservableObject
{
    public SettingCategory Category { get; set; }
    public string Title { get; set; } = "";
    public ObservableCollection<SettingItem> Items { get; } = [];

    [ObservableProperty]
    private bool _syncEnabled = true;

    [ObservableProperty]
    private bool _isExpanded = false;
}

/// <summary>设置键名中文翻译</summary>
public static class SettingKeyTranslator
{
    private static readonly Dictionary<string, string> _translations = new()
    {
        ["theme"] = "主题",
        ["accent_index"] = "强调色索引",
        ["language"] = "语言",
        ["default_project_type"] = "默认项目类型",
        ["default_color"] = "默认颜色",
        ["default_scale"] = "默认缩放",
        ["max_shapes"] = "目标形状数",
        ["bg_color_index"] = "背景色索引",
        ["is_transparent_mode"] = "透明模式",
        ["use_alternate_bg"] = "黑白交替背景",
        ["alternate_interval"] = "交替间隔",
        ["candidates"] = "候选数",
        ["speed"] = "速度",
        ["reserve_ratio"] = "保留比例",
        ["alpha_threshold"] = "Alpha阈值",
        ["edge_aware_mode"] = "边缘感知模式",
        ["max_dim"] = "最大边长限制",
        ["use_custom_max_dim"] = "自定义分辨率",
        ["max_dim_percent"] = "分辨率百分比",
        ["bg_image_path"] = "图片路径",
        ["bg_opacity"] = "背景透明度",
        ["show_background"] = "显示背景",
        ["custom_shortcuts"] = "自定义快捷键",
        ["last_sync_at"] = "上次同步时间",
        ["uid"] = "用户ID",
        ["device_name"] = "设备名称",
    };

    public static string Translate(string key)
    {
        if (string.IsNullOrEmpty(key)) return key;
        return _translations.TryGetValue(key, out var translated) ? translated : key;
    }
}

// ── 公告 Tab ──

public partial class AnnouncementsTabVM : ObservableObject
{
    private readonly SharedState _state;
    private bool _hasLoaded;

    public ObservableCollection<AnnouncementItem> Announcements { get; } = [];

    [ObservableProperty]
    private int _unreadCount;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public bool HasAnnouncements => Announcements.Count > 0;

    public AnnouncementsTabVM(SharedState state)
    {
        _state = state;
    }

    /// <summary>补丁热装之后：允许下次进页重新拉一次公告。</summary>
    public void RefreshCloudState()
    {
        _hasLoaded = false;
        StatusText = string.Empty;
    }

    /// <summary>有没有云端能力。离线时"暂无公告"这句是废话，状态行已经解释过了。</summary>
    public bool IsCloudAvailable => _state.Api.IsAvailable;

    public void LoadIfNeeded()
    {
        if (_hasLoaded) return;
        _hasLoaded = true;
        _ = LoadAsync();
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        IsLoading = true;
        StatusText = "正在加载...";

        // 离线版没有公告源：直接说清楚，别发一次注定失败的请求
        if (!_state.Api.IsAvailable)
        {
            StatusText = "离线版没有公告（公告由官方云端发布）";
            IsLoading = false;
            OnPropertyChanged(nameof(HasAnnouncements));
            return;
        }

        try
        {
            var result = await _state.Api.GetAnnouncementsAsync(unreadOnly: false, limit: 20);
            if (result.Error != null)
            {
                StatusText = $"加载失败: {ApiErrorMessages.GetMessageWithCode(result.Error, result.Message)}";
            }
            else
            {
                Announcements.Clear();
                foreach (var item in result.Announcements)
                {
                    Announcements.Add(item);
                }
                UnreadCount = result.UnreadCount;
                StatusText = $"共 {result.Total} 条公告，{result.UnreadCount} 条未读";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"加载异常: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasAnnouncements));
        }
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        // 离线版没有公告源：按钮即使被点到，也给一句人话，别让它看起来像"标记失败"
        if (!_state.Api.IsAvailable)
        {
            StatusText = "离线版没有公告，不需要标记已读。";
            return;
        }

        try
        {
            var result = await _state.Api.MarkAllAnnouncementsReadAsync();
            if (result.Success)
            {
                StatusText = $"已标记 {result.MarkedCount} 条为已读";
                UnreadCount = 0;
                foreach (var item in Announcements)
                    item.IsRead = true;
                OnPropertyChanged(nameof(Announcements));
            }
            else
            {
                StatusText = $"标记失败: {result.Message ?? result.Error}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"标记异常: {ex.Message}";
        }
    }
}

// ── 关于 Tab ──

public partial class AboutTabVM : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private string _currentVersion = $"v{App.Version}";

    [ObservableProperty]
    private string _latestVersion = string.Empty;

    [ObservableProperty]
    private string _updateStatus = string.Empty;

    [ObservableProperty]
    private bool _isCheckingUpdate;

    public string ClientType => "GEIMG";

    public AboutTabVM(SharedState state)
    {
        _state = state;
        LatestVersion = _state.Api.LatestVersion ?? "—";
    }

    /// <summary>补丁热装之后刷新版本信息。</summary>
    public void RefreshCloudState()
    {
        LatestVersion = _state.Api.LatestVersion ?? "—";
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        IsCheckingUpdate = true;
        UpdateStatus = "正在检查更新...";

        // 版本信息是随云端下发的；离线时干脆别发请求，也别报"已是最新"（那是假话）
        if (!_state.Api.IsAvailable)
        {
            UpdateStatus = "离线版不检查更新（版本信息随云端下发）";
            IsCheckingUpdate = false;
            return;
        }

        try
        {
            await _state.Api.CheckDeviceAsync();
            LatestVersion = _state.Api.LatestVersion ?? "—";
            if (_state.Api.LatestVersion != null && _state.Api.LatestVersion != App.Version)
            {
                UpdateStatus = _state.Api.ForceUpdate
                    ? $"发现新版本 v{_state.Api.LatestVersion}（必须更新）"
                    : $"发现新版本 v{_state.Api.LatestVersion}";
            }
            else
            {
                UpdateStatus = "已是最新版本";
            }
        }
        catch (Exception ex)
        {
            UpdateStatus = $"检查失败: {ex.Message}";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }
}
