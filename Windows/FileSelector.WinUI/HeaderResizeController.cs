using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FileSelector.WinUI;

/// <summary>表头层捕获指针，避免列头按钮先处理边界处的按下事件。</summary>
public sealed class HeaderResizeController
{
    private const double HitHalfWidth = 8;

    private readonly Grid _header;
    private readonly Button[] _columns;
    private readonly Action<int, double> _dragged;
    private int _boundary = -1;
    private double _previousX;

    public HeaderResizeController(Grid header, Button[] columns, Action<int, double> dragged)
    {
        _header = header;
        _columns = columns;
        _dragged = dragged;
        header.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        header.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved), true);
        header.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        header.PointerCaptureLost += (_, _) => EndDrag();
    }

    private int HitBoundary(double x)
    {
        for (int i = 0; i < _columns.Length; i++)
        {
            Button column = _columns[i];
            double right = column.TransformToVisual(_header).TransformPoint(new Windows.Foundation.Point(column.ActualWidth, 0)).X;
            if (Math.Abs(x - right) <= HitHalfWidth)
            {
                return i;
            }
        }

        return -1;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        double x = e.GetCurrentPoint(_header).Position.X;
        _boundary = HitBoundary(x);
        if (_boundary < 0)
        {
            return;
        }

        _previousX = x;
        _header.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_boundary < 0 || !e.GetCurrentPoint(_header).Properties.IsLeftButtonPressed)
        {
            return;
        }

        double x = e.GetCurrentPoint(_header).Position.X;
        _dragged(_boundary, x - _previousX);
        _previousX = x;
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_boundary < 0)
        {
            return;
        }

        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        _boundary = -1;
        _header.ReleasePointerCaptures();
    }
}
