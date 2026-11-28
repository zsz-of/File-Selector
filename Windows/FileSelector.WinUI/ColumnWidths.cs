using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace FileSelector.WinUI;

/// <summary>
/// 列宽的唯一来源：表头与每一行都绑定同一实例。类型列与状态列为像素宽，名称列吃剩余宽度。
/// 拖动分隔条时按各列最小宽度钳制，保证表头文字与状态胶囊永不被遮挡。
/// </summary>
public sealed class ColumnWidths : INotifyPropertyChanged
{
    private double _typeWidth = 150;

    private double _statusWidth = 120;

    private double _nameMin = 120;

    private double _typeMin = 90;

    private double _statusMin = 110;

    /// <summary>名称列之前的固定宽度（行内边距 + 复选框 + 展开按钮 + 图标）。</summary>
    public const double LeadingWidth = 12 + 32 + 28 + 24;

    public event PropertyChangedEventHandler? PropertyChanged;

    public GridLength NameColumn { get; } = new GridLength(1, GridUnitType.Star);

    public GridLength TypeColumn => new GridLength(_typeWidth);

    public GridLength StatusColumn => new GridLength(_statusWidth);

    public double TypeWidth => _typeWidth;

    public double StatusWidth => _statusWidth;

    /// <summary>由控件在完成文字测量后调用。</summary>
    public void SetMinimums(double nameMin, double typeMin, double statusMin)
    {
        _nameMin = nameMin;
        _typeMin = typeMin;
        _statusMin = statusMin;
        _typeWidth = Math.Max(_typeWidth, _typeMin);
        _statusWidth = Math.Max(_statusWidth, _statusMin);
        Raise(nameof(TypeColumn));
        Raise(nameof(StatusColumn));
    }

    /// <summary>分隔条边界被拖动 <paramref name="delta"/> 像素。</summary>
    /// <param name="boundary">0 = 名称|类型，1 = 类型|状态，2 = 状态右缘。</param>
    /// <param name="listWidth">列表可用总宽度。</param>
    public void Drag(int boundary, double delta, double listWidth)
    {
        double flexible = Math.Max(0, listWidth - LeadingWidth);
        double type = _typeWidth;
        double status = _statusWidth;
        double Clamp(double value, double min, double max) => Math.Clamp(value, min, Math.Max(min, max));
        switch (boundary)
        {
            case 0:
                type = Clamp(type + delta, _typeMin, flexible - _statusMin - _nameMin);
                break;
            case 1:
                // 状态列宽度不变，名称列吃掉差值
                type = Clamp(type + delta, _typeMin, flexible - status - _nameMin);
                break;
            default:
                status = Clamp(status + delta, _statusMin, flexible - type - _nameMin);
                break;
        }

        if (type == _typeWidth && status == _statusWidth)
        {
            return;
        }

        _typeWidth = type;
        _statusWidth = status;
        Raise(nameof(TypeColumn));
        Raise(nameof(StatusColumn));
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
