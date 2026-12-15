using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace GE_IMG_Tool.ViewModels;

public partial class RegisterViewModel : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private string _uid = string.Empty;

    [ObservableProperty]
    private string _giaFilePath = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isRegistering;

    public RegisterViewModel(SharedState state)
    {
        _state = state;
        Uid = _state.Api.Uid ?? string.Empty;
        // 旧版一致：已注册时显示已注册状态
        if (_state.Api.IsRegistered)
        {
            StatusText = "✓ 已注册";
        }
    }

    [RelayCommand]
    private void BrowseGiaFile()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "GIA文件|*.gia|所有文件|*.*",
            Title = "选择GIA文件",
        };
        if (ofd.ShowDialog() == true)
        {
            GiaFilePath = ofd.FileName;
        }
    }

    [RelayCommand]
    private async Task RegisterAsync()
    {
        // 防御性检查：正常路径下离线版根本打不开这个窗（首页与设置页都拦了），
        // 但万一将来有别的入口忘了拦，这里也要给一句人话而不是"注册失败"。
        if (!_state.Api.IsAvailable)
        {
            StatusText = "离线版不能注册设备：请先安装云端补丁。";
            return;
        }

        if (string.IsNullOrWhiteSpace(Uid))
        {
            StatusText = "请输入 UID";
            return;
        }
        if (string.IsNullOrWhiteSpace(GiaFilePath) || !File.Exists(GiaFilePath))
        {
            StatusText = "请选择 GIA 文件";
            return;
        }

        IsRegistering = true;
        StatusText = "正在注册...";
        try
        {
            var (success, error, message) = await _state.Api.RegisterDeviceAsync(Uid, GiaFilePath);
            if (success)
            {
                StatusText = "✓ 注册成功！";
                Application.Current?.Windows.OfType<Views.RegisterDialog>().FirstOrDefault()?.Close();
            }
            else
            {
                // 优先用**服务端给的原话**：它比本地映射具体得多。例如 UID 不符时服务端会说
                // "GIA 文件中的 UID (100000000) 与输入的 UID (344066354) 不匹配"——两个值都在，
                // 用户照着就能改。本地映射只作为 message 缺失时的兜底（旧版只显示本地那句，
                // 加上注册路径以前把 400 折成网络错误，用户实际看到的更少）。
                string displayMsg = !string.IsNullOrWhiteSpace(message)
                    ? message!
                    : error switch
                    {
                        "UID_MISMATCH" => "UID 不符，请检查输入的 UID 是否正确",
                        "INVALID_GIA_FILE" => "GIA 文件无效，请重新选择",
                        "USER_BANNED" => "账号已被禁用，请联系管理员",
                        "USER_NOT_FOUND" => "用户不存在，请联系管理员先创建账号",
                        _ => error ?? "注册失败"
                    };
                StatusText = $"注册失败: {displayMsg}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"注册异常: {ex.Message}";
        }
        finally
        {
            IsRegistering = false;
        }
    }

    /// <summary>
    /// 以公共账号（UID 100000000）直接登录：不需要 GIA 文件，一键进入。
    /// 服务端若确认本机已绑定该账号，就等同正常登录；否则仍以公共账号进入，
    /// 但会把"联网功能受限"如实写在状态行里。
    /// </summary>
    [RelayCommand]
    private async Task LoginPublicAsync()
    {
        if (IsRegistering) return;

        if (!_state.Api.IsAvailable)
        {
            StatusText = "离线版不能登录云端账号：请先安装云端补丁。";
            return;
        }

        IsRegistering = true;
        StatusText = "正在以公共账号登录…";
        try
        {
            var (_, serverConfirmed, message) = await _state.Api.LoginAsPublicAccountAsync();
            StatusText = (serverConfirmed ? "✓ " : "⚠ ") + message;
            if (serverConfirmed)
            {
                // 与正常注册成功后的行为一致：关掉注册窗口，主界面自己会刷新注册状态
                Application.Current?.Windows.OfType<Views.RegisterDialog>().FirstOrDefault()?.Close();
            }
        }
        catch (Exception ex)
        {
            StatusText = $"公共账号登录异常: {ex.Message}";
        }
        finally
        {
            IsRegistering = false;
        }
    }
}
