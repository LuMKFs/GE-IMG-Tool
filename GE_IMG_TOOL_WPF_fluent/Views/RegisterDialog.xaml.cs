using System.Windows;

namespace GE_IMG_Tool.Views;

public partial class RegisterDialog : Window
{
    public RegisterDialog()
    {
        InitializeComponent();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
