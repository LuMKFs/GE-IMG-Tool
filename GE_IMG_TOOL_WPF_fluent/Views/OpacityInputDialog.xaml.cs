using System.Windows;
using System.Windows.Controls;

namespace GE_IMG_Tool.Views;

public partial class OpacityInputDialog : Window
{
    public double OpacityValue => OpacitySlider.Value;

    public OpacityInputDialog()
    {
        InitializeComponent();
        OpacitySlider.ValueChanged += (_, _) =>
        {
            OpacityLabel.Text = $"{OpacitySlider.Value:P0}";
        };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
