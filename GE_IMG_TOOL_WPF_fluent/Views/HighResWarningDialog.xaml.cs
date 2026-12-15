using System.Windows;
using System.Windows.Threading;

namespace GE_IMG_Tool.Views;

/// <summary>
/// 高分辨率拟合警示弹窗。
/// 返回 true = 用户选择"我已知晓"（继续高分辨率拟合）；
/// 返回 false = 用户选择"重设为 500 像素"。
/// </summary>
public partial class HighResWarningDialog : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _countdown = 5;

    public HighResWarningDialog(int longEdge)
    {
        InitializeComponent();
        SizeText.Text = $"当前图片边长约 {longEdge}px";
        ConfirmBtn.IsEnabled = false;
        ConfirmBtn.Content = $"我已知晓（{_countdown}s）";
        _timer.Tick += (_, _) =>
        {
            _countdown--;
            if (_countdown <= 0)
            {
                _timer.Stop();
                ConfirmBtn.IsEnabled = true;
                ConfirmBtn.Content = "我已知晓";
            }
            else
            {
                ConfirmBtn.Content = $"我已知晓（{_countdown}s）";
            }
        };
        _timer.Start();
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = false;
    }

    private void OnContinue(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = true;
    }
}
