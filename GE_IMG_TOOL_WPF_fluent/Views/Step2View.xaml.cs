using System.IO;
using System.Windows;
using System.Windows.Controls;
using GE_IMG_Tool.ViewModels;

namespace GE_IMG_Tool.Views;

public partial class Step2View : UserControl
{
    public Step2View()
    {
        InitializeComponent();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrush");
        if (DataContext is not Step2ViewModel vm) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files.Length > 0)
            {
                vm.LoadFromFile(files[0]);
            }
        }
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropZone.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentLightBrush");
        }
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrush");
    }

    private void OnDropZoneClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is Step2ViewModel vm)
        {
            vm.SelectFileCommand.Execute(null);
        }
    }
}
