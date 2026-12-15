using System.Windows;
using System.Windows.Media;

namespace GE_IMG_Tool.Views;

public partial class WhatNewWindow : Window
{
    /// <summary>功能条目。Icon 取值：ok / warn / info / hot / spark / tag / flag / star</summary>
    public record FeatureItem(string Title, string Desc, string Icon = "ok")
    {
        public string IconText => Icon switch
        {
            "warn"  => "!",
            "info"  => "ℹ",
            "hot"   => "★",
            "spark" => "⚡",
            "tag"   => "●",
            "flag"  => "▲",
            "star"  => "✦",
            _       => "✓",
        };

        public Brush IconBrush => Icon switch
        {
            "warn"  => Brushes.Goldenrod,
            "info"  => Brushes.SkyBlue,
            "hot"   => Brushes.Tomato,
            "spark" => Brushes.MediumPurple,
            "tag"   => Brushes.Cyan,
            "flag"  => Brushes.SpringGreen,
            "star"  => Brushes.Orange,
            _       => Brushes.MediumSeaGreen,
        };
    }

    /// <summary>对比旧版 (1.0.3) 的新增功能清单（由 WhatsNew.html 编辑工具同步而来）</summary>
    public FeatureItem[] Features { get; } =
    [
        new("全新的现代化界面", "从 WinForms 全面重构为 WPF 扁平化卡片式界面，布局更清晰、动效更流畅。", "star"),
        new("云端设置同步", "拟合参数、外观等设置可按分类上传 / 下载到云端，跨设备同步。", "star"),
        new("深浅主题一键切换", "深色 / 浅色主题自由切换，贴合不同使用环境。", "star"),
        new("8 种强调色自由更换", "运行时即时生效，无需重启应用。", "star"),
        new("公告中心", "查看官方公告，一目了然。", "star"),
        new("黑色内容可以被拟合", "拟合过程中周期性切换黑底 / 白底，深色区和浅色区都能被覆盖。", "star"),
        new("新增撤销/重做功能", "用户可以在拟合的不同阶段进行撤销/重做的操作。", "star"),
        new("重做图形数量逻辑", "用户可以更加直观的设定最终的目标图形数量。", "star"),
        new("自定义输入图像分辨率", "通过百分比滑块控制拟合分辨率：100% 为原始尺寸（细节更多但更慢），低百分比更快。", "star"),
        new("连接更稳", "网络波动时自动重试，减少因网络问题导致的无法使用。", "info"),
        new("旧版本客户端兼容", "底层升级后，依然保证旧版本客户端可以正常使用。", "info"),
        new("初次拟合可能变慢", "由于更新了支持黑色内容的新拟合算法，可能导致初次拟合时的卡顿。", "warn"),
        new("拟合时间可能延长", "虽然想办法进行了很多优化，但仍然可能出现消耗时间增加的情况。", "warn"),
    ];

    public WhatNewWindow()
    {
        InitializeComponent();
        DataContext = this;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
