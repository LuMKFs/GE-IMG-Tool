using System.Windows;
using System.Windows.Controls;

namespace GE_IMG_Tool.Views;

public partial class Step1View : UserControl
{
    public Step1View()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 离线提示里的「去设置」：跳到「设置 → 云端」，用户在那儿导入/下载补丁。
    /// 走 Window 上的方法而不是命令，是因为还要把设置页的左侧导航一起点亮。
    /// </summary>
    private void OnGoCloudSettings(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.ShowCloudSettings();
    }
}
