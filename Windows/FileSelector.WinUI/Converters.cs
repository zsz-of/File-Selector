using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace FileSelector.WinUI;

/// <summary>true → Visible，false / null → Collapsed。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>true → 删除线，否则无装饰。</summary>
public sealed class StruckDecorationsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Windows.UI.Text.TextDecorations.Strikethrough : null!;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>true → 危险色画刷（资源键 <c>FileSelector.Danger.DangerBrush</c>），否则 null（沿用默认前景）。</summary>
public sealed class StruckForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not true)
        {
            return null!;
        }

        if (Application.Current.Resources.TryGetValue("FileSelector.Danger.DangerBrush", out object? brush))
        {
            return brush;
        }

        // 选择器是类库，宿主不一定登记应用级资源；仍须保证不支持/排除项为红色。
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28));
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>
/// 名称单元格宽度 → 主体部分的最大宽度。单元格自身 Margin 为 8/12，
/// 这里留出余量，保证扩展名始终有位置、不会被挤出单元格。
/// </summary>
public sealed class NameColumnWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is double width && width > Reserve ? width - Reserve : 0d;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();

    private const double Reserve = 96;
}
