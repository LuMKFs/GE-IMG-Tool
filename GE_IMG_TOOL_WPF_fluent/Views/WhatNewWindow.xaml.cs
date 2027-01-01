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

    public FeatureItem[] Features { get; } =
    [
        new("更细的线条和透明边缘", "在高级参数中选择面积抗锯齿、细节搜索和图层精修。用黑白底检查发丝和半透明阴影。", "star"),
        new("原图对比与误差图", "拖动分隔线对照原图与拟合结果。按住 Shift 框选区域，查看局部得分。", "info"),
        new("保持总数的定额精修", "选中重点区域，调配 5%、10% 或 15% 的图元。可以先看预览，再决定是否采用。", "hot"),
        new("导出前检查 Lua 画面", "对比 GPSS 细线与紧凑模式。完整数据集新增 lua_preview.png，方便核对量化后的画面。"),
        new("旧版设置", "沿用已有的外部核心选择。需要使用内置版本时，在设置中切换算法核心。", "info"),
    ];

    public WhatNewWindow()
    {
        InitializeComponent();
        DataContext = this;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
