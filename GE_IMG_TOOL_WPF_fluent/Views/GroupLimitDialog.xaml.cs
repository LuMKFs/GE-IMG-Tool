using System.Windows;

namespace GE_IMG_Tool.Views;

public partial class GroupLimitDialog : Window
{
    public GroupLimitDialog()
    {
        InitializeComponent();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
