using System.Globalization;
using System.Windows.Data;

namespace GE_IMG_Tool.Converters;

/// <summary>
/// 枚举值匹配转可见性。参数为匹配字符串（逗号分隔多个）。
/// </summary>
public class EnumToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value == null || parameter == null) return System.Windows.Visibility.Collapsed;
        string v = value.ToString() ?? "";
        foreach (var p in parameter.ToString()!.Split(','))
        {
            if (string.Equals(p.Trim(), v, StringComparison.OrdinalIgnoreCase))
                return System.Windows.Visibility.Visible;
        }
        return System.Windows.Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// 枚举值匹配转布尔。用于 RadioButton IsChecked 绑定。
/// </summary>
public class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value == null || parameter == null) return false;
        return string.Equals(value.ToString(), parameter.ToString(),
            StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b && b && parameter != null)
            return Enum.Parse(targetType, parameter.ToString()!, ignoreCase: true);
        return Binding.DoNothing;
    }
}
