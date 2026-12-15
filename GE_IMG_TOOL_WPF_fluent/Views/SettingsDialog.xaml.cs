using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using GE_IMG_Tool.Services;
using GE_IMG_Tool.ViewModels;

namespace GE_IMG_Tool.Views
{
    public partial class SettingsDialog : UserControl
    {
        public SettingsDialog()
        {
            InitializeComponent();
        }

        /// <summary>
        /// 从别处跳进设置时用（例如首页"需要载入联网补丁 → 去设置"）。
        /// 只设 SelectedTab 只会换内容，左侧导航的 RadioButton 不会跟着点亮，所以两边都要动。
        /// </summary>
        public void SelectTab(int index)
        {
            if (DataContext is SettingsViewModel vm) vm.SelectedTab = index;

            foreach (var rb in FindVisualChildren<RadioButton>(this))
            {
                if (rb.Tag is string tag && int.TryParse(tag, out int idx) && idx == index)
                {
                    rb.IsChecked = true;
                    break;
                }
            }

            if (DataContext is SettingsViewModel vm2)
            {
                switch (index)
                {
                    case 1: vm2.AccountTab.RefreshIfNeeded(); break;
                    case 3: vm2.PersonalTab.LoadIfNeeded(); vm2.PersonalTab.ResetExpansion(); break;
                    case 4: vm2.AnnouncementsTab.LoadIfNeeded(); break;
                }
            }
        }

        /// <summary>
        /// 导航项被"选中"时也要切页：键盘方向键、UIA 的 Select() 都只改 IsChecked，
        /// 不触发 Click —— 只挂 Click 的话，这两种入口看起来就是"点了没反应"。
        /// </summary>
        /// <summary>
        /// 打开 GPSS 文档站。URL 放在 GpssBrand.DocsUrl（单一来源），
        /// 换域名只改 Services/GpssBrand.cs 一处。
        /// </summary>
        private void OnOpenGpssDocs(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GpssBrand.DocsUrl)
                {
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                FluentDialog.Show($"打不开浏览器：{ex.Message}\n\n请手动访问：{GpssBrand.DocsUrl}",
                    "打开文档站失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OnTabChecked(object sender, RoutedEventArgs e) => OnTabClick(sender, e);

        private void OnTabClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string tag && int.TryParse(tag, out int idx))
            {
                if (DataContext is SettingsViewModel vm)
                {
                    vm.SelectedTab = idx;
                    // Auto-load data when tab is first shown
                    switch (idx)
                    {
                        case 1: vm.AccountTab.RefreshIfNeeded(); break;
                        case 3: vm.PersonalTab.LoadIfNeeded(); vm.PersonalTab.ResetExpansion(); break;
                        case 4: vm.AnnouncementsTab.LoadIfNeeded(); break;
                    }
                }
            }
        }

        private void OnAccentSelected(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string tag && int.TryParse(tag, out int idx))
            {
                if (DataContext is SettingsViewModel vm)
                    vm.AppearanceTab.SelectedAccentIndex = idx;
            }
        }

        private void OnAccentCircleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string tag && int.TryParse(tag, out int idx))
            {
                if (DataContext is SettingsViewModel vm)
                    vm.AppearanceTab.SelectedAccentIndex = idx;
            }
        }

        /// <summary>背景同步开关点击事件</summary>
        private void OnBackgroundSyncToggle(object sender, RoutedEventArgs e)
        {
            if (DataContext is SettingsViewModel vm)
            {
                vm.PersonalTab.OnBackgroundSyncToggled();
            }
        }

        /// <summary>分组展开/折叠</summary>
        private void OnGroupToggle(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                FrameworkElement? fe = btn;
                while (fe != null && fe.DataContext is not SettingGroup)
                    fe = fe.Parent as FrameworkElement;
                if (fe?.DataContext is SettingGroup group)
                {
                    group.IsExpanded = !group.IsExpanded;
                }
            }
        }

        /// <summary>同步开关点击事件，背景分组特殊处理</summary>
        private void OnSyncToggle(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Primitives.ToggleButton tb && tb.IsChecked == true)
            {
                FrameworkElement? fe = tb;
                while (fe != null && fe.DataContext is not SettingGroup)
                    fe = fe.Parent as FrameworkElement;
                if (fe?.DataContext is SettingGroup group && group.Category == ViewModels.SettingCategory.Background)
                {
                    if (DataContext is SettingsViewModel vm)
                    {
                        // 延迟调用，让 IsChecked 先更新
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!vm.PersonalTab.OnBackgroundSyncToggled())
                            {
                                group.SyncEnabled = false;
                            }
                        }));
                    }
                }
            }
        }

        /// <summary>强调色圆形色块点击事件</summary>
        private void OnAccentPickerClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is Border border && border.DataContext is App.AccentItem accent)
            {
                // 找到父级 SettingItem
                FrameworkElement? fe = border;
                while (fe != null && fe.DataContext is not SettingItem)
                    fe = fe.Parent as FrameworkElement;
                if (fe?.DataContext is SettingItem item)
                {
                    // 找到色块在 Accents 数组中的索引
                    int idx = Array.IndexOf(App.Accents, accent);
                    if (idx >= 0)
                    {
                        item.Value = idx.ToString();
                        // 立即应用强调色
                        App.ApplyAccent(idx);
                        // 更新选中边框
                        UpdateAccentPickerSelection(border);
                    }
                }
            }
        }

        /// <summary>更新所有色块的选中边框</summary>
        private void UpdateAccentPickerSelection(Border selectedBorder)
        {
            // 找到 AccentPickerList 并遍历
            var list = FindParent<ItemsControl>(selectedBorder);
            if (list == null) return;
            int? selectedIndex = null;
            if (selectedBorder.DataContext is App.AccentItem ai)
                selectedIndex = Array.IndexOf(App.Accents, ai);

            foreach (var child in FindVisualChildren<Border>(list))
            {
                if (child.DataContext is App.AccentItem)
                {
                    int idx = Array.IndexOf(App.Accents, (App.AccentItem)child.DataContext);
                    child.BorderBrush = idx == selectedIndex
                        ? (System.Windows.Media.Brush)FindResource("AccentLightBrush")
                        : System.Windows.Media.Brushes.Transparent;
                }
            }
        }

        private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            var parent = VisualTreeHelper.GetParent(child);
            while (parent != null && parent is not T)
                parent = VisualTreeHelper.GetParent(parent);
            return parent as T;
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject depObj) where T : DependencyObject
        {
            if (depObj == null) yield break;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(depObj); i++)
            {
                var child = VisualTreeHelper.GetChild(depObj, i);
                if (child is T t) yield return t;
                foreach (var grandChild in FindVisualChildren<T>(child))
                    yield return grandChild;
            }
        }
    }
}

namespace GE_IMG_Tool.ViewModels
{
    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => value is Visibility.Visible;
    }

    public class NotNullToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => !string.IsNullOrEmpty(value as string) ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class IntEqualConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is int idx && parameter is string s && int.TryParse(s, out int target))
                return idx == target;
            return false;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class BoolToLightDarkTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? "浅色" : "深色";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class HexToColorConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string hex)
            {
                try
                {
                    var color = (Color)ColorConverter.ConvertFromString(hex);
                    var brush = new SolidColorBrush(color);
                    brush.Freeze();
                    return brush;
                }
                catch { }
            }
            return new SolidColorBrush(Colors.Transparent);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
