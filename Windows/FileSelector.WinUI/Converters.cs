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

/// <summary>true → 危险色画刷（主题资源 <c>FileSelector.Danger.Foreground</c>），否则 null（沿用默认前景）。</summary>
public sealed class StruckForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Application.Current.Resources["FileSelector.Danger.Foreground"] : null!;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
