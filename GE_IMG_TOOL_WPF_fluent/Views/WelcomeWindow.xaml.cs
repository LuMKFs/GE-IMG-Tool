using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace GE_IMG_Tool.Views;

/// <summary>
/// 首次使用向导（两级）：
///   一级 —— 两张可选的大卡片：云端补丁 / 离线模式，整块可点。
///   二级 —— 选了云端才进：导入本地补丁、下载官方补丁、进度与重试。
/// </summary>
/// <remarks>
/// 只在"没装补丁且没看过"时弹一次。选择会被记到
/// <c>%LOCALAPPDATA%\GE_IMG_Tool\firstrun.cfg</c>（<c>offline</c> / <c>cloud</c>），
/// 以后不再打扰；想再装补丁走「设置 → 云端」。
/// </remarks>
public partial class WelcomeWindow : Window
{
    /// <summary>本次向导里是否已经装好并启用了补丁（调用方据此决定要不要接着走注册）。</summary>
    public bool PluginInstalled { get; private set; }

    private bool _choiceRecorded;

    private static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GE_IMG_Tool");

    private static string FlagPath => Path.Combine(ConfigDir, "firstrun.cfg");

    /// <summary>要不要显示向导：没装补丁、而且从没做过选择。</summary>
    public static bool ShouldShow()
    {
        try
        {
            if (CloudPluginHost.HasPlugin) return false;
            return !File.Exists(FlagPath);
        }
        catch
        {
            return false;
        }
    }

    public WelcomeWindow()
    {
        InitializeComponent();

        if (!CloudPatchSource.IsConfigured)
        {
            // 没配下载源：卡片标灰，并把"开始下载"换成实话，别让人点了才失望
            DownloadCard.IsEnabled = false;
            DownloadCard.ToolTip = "这个版本没有配置下载源。请手动下载补丁，再用左边的「导入本地补丁」。";
            DownloadCardHint.Text = "未配置下载源";
        }
    }

    // ==================== 两级切换 ====================

    private void ShowStep(bool cloud)
    {
        StepChoose.Visibility = cloud ? Visibility.Collapsed : Visibility.Visible;
        StepCloud.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChooseCloud(object sender, RoutedEventArgs e)
    {
        ShowStep(true);
        Dispatcher.BeginInvoke(new Action(() => ImportCard.Focus()));
    }

    private void OnBackToChoose(object sender, RoutedEventArgs e) => ShowStep(false);

    private void OnChooseOffline(object sender, RoutedEventArgs e)
    {
        Record("offline");
        Close();
    }

    // ==================== 导入 ====================

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择云端补丁",
            Filter = "补丁程序集 (*.dll)|*.dll|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true) return;

        // 上一次下载可能刚失败，导入成功就把它的"重试"收回去
        RetryButton.Visibility = Visibility.Collapsed;
        HideProgress();
        SetBusy(true);
        try
        {
            ApplyResult(CloudPluginInstaller.ImportFromFile(dialog.FileName));
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ==================== 下载 ====================

    private async void OnDownloadClick(object sender, RoutedEventArgs e) => await RunDownloadAsync();

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await RunDownloadAsync();

    /// <summary>下载 + 校验 + 安装。失败时留一个「重试」按钮，不用重新点一遍。</summary>
    private async Task RunDownloadAsync()
    {
        if (!CloudPatchSource.IsConfigured)
        {
            ShowStatus(
                "这个版本没有配置补丁下载源。\n" +
                "请到项目的发布页手动下载 GE_IMG_Tool.Cloud.dll，然后用「导入本地补丁」。",
                StatusKind.Warning);
            return;
        }

        RetryButton.Visibility = Visibility.Collapsed;
        SetBusy(true);
        ShowProgress();

        // 下载阶段是确定进度；校验/安装阶段切成不确定动画（那两步没有可用的百分比）
        var fraction = new Progress<double>(p =>
        {
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = Math.Clamp(p * 100, 0, 100);
            ProgressText.Text = $"正在下载… {p:P0}";
        });

        void OnStage(string stage)
        {
            // 回调来自后台线程，UI 操作要回到 Dispatcher
            Dispatcher.BeginInvoke(new Action(() =>
            {
                DownloadProgress.IsIndeterminate = true;
                ProgressText.Text = stage;
            }));
        }

        try
        {
            var result = await CloudPluginInstaller.DownloadAndInstallAsync(fraction, OnStage);
            HideProgress();
            ApplyResult(result);

            if (!result.Success) RetryButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            HideProgress();
            ShowStatus($"下载出错：{ex.Message}", StatusKind.Error);
            RetryButton.Visibility = Visibility.Visible;
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ==================== 结束向导 ====================

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        Record("cloud");
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        // 直接点右上角关闭也算"先用离线"，不然下次又会弹
        Record(PluginInstalled ? "cloud" : "offline");
        base.OnClosed(e);
    }

    // ==================== 内部 ====================

    private void ApplyResult(PluginInstallResult result)
    {
        if (result.Success)
        {
            PluginInstalled = true;
            RetryButton.Visibility = Visibility.Collapsed;
            ShowStatus(
                result.Message + "\n\n现在可以开始使用；下一步会引导你完成设备注册。",
                StatusKind.Success);
            StartButton.Visibility = Visibility.Visible;
            return;
        }

        ShowStatus(result.Message, StatusKind.Error);
    }

    private void ShowProgress()
    {
        IdleHint.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = false;
        DownloadProgress.Value = 0;
        ProgressText.Text = "正在连接…";
        StatusBox.Visibility = Visibility.Visible;
    }

    private void HideProgress() => ProgressPanel.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy)
    {
        ImportCard.IsEnabled = !busy;
        DownloadCard.IsEnabled = !busy && CloudPatchSource.IsConfigured;
        OfflineButton.IsEnabled = !busy;
        StartButton.IsEnabled = !busy;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    private enum StatusKind { Info, Success, Warning, Error }

    private void ShowStatus(string message, StatusKind kind)
    {
        IdleHint.Visibility = Visibility.Collapsed;
        StatusText.Text = message;
        StatusText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            kind switch
            {
                StatusKind.Success => "SuccessBrush",
                StatusKind.Warning => "WarningBrush",
                StatusKind.Error => "ErrorBrush",
                _ => "TextPrimaryBrush",
            });
        StatusBox.Visibility = Visibility.Visible;
    }

    private void Record(string mode)
    {
        if (_choiceRecorded) return;
        _choiceRecorded = true;
        try
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(FlagPath, mode);
        }
        catch
        {
            // 记不住就下次再问一次，不影响使用
        }
    }
}
