using System.Drawing;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Services;

namespace GE_IMG_Tool.ViewModels;

public partial class Step2ViewModel : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private string _infoText = "尚未加载图片";

    [ObservableProperty]
    private string _dropZoneText = "拖放图片到这里\n或点击选择文件";

    [ObservableProperty]
    private bool _hasImage;

    [ObservableProperty]
    private BitmapSource? _previewSource;

    public Step2ViewModel(SharedState state)
    {
        _state = state;
    }

    public void RefreshFromState()
    {
        if (_state.SourceImage != null)
        {
            HasImage = true;
            var img = _state.SourceImage;
            InfoText = $"当前图片: {img.Width}×{img.Height} 像素";
            DropZoneText = "✓ 已加载图片\n点击更换";
            PreviewSource = Converters.BitmapToSourceConverter.ToBitmapSource(img);
        }
        else
        {
            HasImage = false;
            InfoText = "尚未加载图片";
            DropZoneText = "拖放图片到这里\n或点击选择文件";
            PreviewSource = null;
        }
    }

    [RelayCommand]
    private void SelectFile()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*",
            Title = "选择图片",
        };
        if (ofd.ShowDialog() == true)
        {
            LoadFromFile(ofd.FileName);
        }
    }

    [RelayCommand]
    private void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var src = Clipboard.GetImage();
                if (src != null)
                {
                    // WPF Image → GDI Bitmap
                    using var ms = new System.IO.MemoryStream();
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(src));
                    enc.Save(ms);
                    var bmp = new Bitmap(ms);
                    SetImage(bmp);
                }
            }
            else
            {
                FluentDialog.Show("剪贴板中没有图片", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            FluentDialog.Show($"粘贴失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void LoadFromFile(string path)
    {
        try
        {
            var bmp = new Bitmap(path);
            SetImage(bmp);
        }
        catch (Exception ex)
        {
            FluentDialog.Show($"无法加载图片: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void SetImage(Bitmap? img)
    {
        _state.SourceImage?.Dispose();
        _state.SourceImage = img;
        RefreshFromState();
    }
}
