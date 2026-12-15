using System.Diagnostics;
using System.Windows;
using System.Windows.Input;

namespace GE_IMG_Tool.Views;

public partial class ExportCompleteWindow : Window
{
    private string? _filePath;

    public ExportCompleteWindow(
        string filePath, int giaSize, int shapeCount,
        double scale, double offX, double offY,
        uint objectIdStart, int quotaRemaining, int quotaTotal,
        string? idInfo)
    {
        InitializeComponent();

        _filePath = filePath;

        FilePathText.Text = filePath;
        FileSizeText.Text = FormatFileSize(giaSize);
        ShapeCountText.Text = $"{shapeCount} 个";
        ScaleText.Text = $"{scale:F3}x";
        OffsetText.Text = $"({offX:F1}, {offY:F1})";
        ObjectIdText.Text = objectIdStart > 0 ? $"0x{objectIdStart:X8}" : "—";
        QuotaText.Text = $"{quotaRemaining} / {quotaTotal}";
    }

    private static string FormatFileSize(int bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024):F2} MB";
    }

    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(_filePath) && System.IO.File.Exists(_filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_filePath}\"",
                    UseShellExecute = true,
                });
            }
        }
        catch { }
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
