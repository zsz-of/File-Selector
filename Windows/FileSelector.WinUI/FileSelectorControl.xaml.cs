using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using FileSelector.Core;

namespace FileSelector.WinUI;

/// <summary>
/// 可复用的文件选择器控件。宿主：<see cref="Initialize"/> → 放入页面 → <see cref="GetResult"/>；
/// 页面关闭时调用 <see cref="Dispose"/>（控件 Unloaded 时也会自动释放）。
/// </summary>
public sealed partial class FileSelectorControl : UserControl
{
    private SelectorModel? _model;
    private ColumnWidths _widths = null!;
    private IReadOnlyList<string> _extensions = [];
    private bool _minWidthsMeasured;
    private readonly List<Grid> _rowGrids = [];

    /// <summary>扫描队列变为繁忙 / 空闲（界面线程）。</summary>
    public event Action<bool>? IsBusyChanged;

    /// <summary>界面模型内部异常（宿主记录日志用）。</summary>
    public event Action<Exception>? Faulted;

    public FileSelectorControl()
    {
        InitializeComponent();
        // XAML 编译器不接受内联的 ItemTransitions，改为代码设置：行增删有进出场，重排有位移动画
        List.ItemContainerTransitions = new TransitionCollection
        {
            new AddDeleteThemeTransition(),
            new RepositionThemeTransition(),
        };
        _widths = (ColumnWidths)Resources["ColumnWidthsKey"];
        // ColumnDefinition 不是 FrameworkElement，XAML 绑定不生效：列宽由代码同步到表头与每一行
        _widths.PropertyChanged += (_, _) => ApplyColumnWidths();
        ApplyColumnWidths();
        _ = new HeaderResizeController(Header, [NameHeader, TypeHeader, StatusHeader], OnThumbDragged);
        SizeChanged += (_, _) => MeasureMinimums();
        Unloaded += (_, _) => Dispose();
    }

    /// <summary>创建选择会话。重复调用会先释放旧会话。</summary>
    public void Initialize(FileSelectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _model?.Dispose();
        _extensions = options.Extensions;
        _model = new SelectorModel(options.ToCore(), DispatcherQueue);
        _model.PropertyChanged += OnModelPropertyChanged;
        _model.DebugFaulted += exception => Faulted?.Invoke(exception);
        PickFilesButton.Visibility = options.Mode == FileSelectorMode.Files ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = _model.Rows;
        RefreshChrome();
    }

    /// <summary>更新应用支持的扩展名（已加入的文件夹按新扩展名重新判定，判定在内核完成）。</summary>
    public void SetExtensions(IEnumerable<string> extensions)
    {
        _extensions = extensions.ToList();
        _model?.SetExtensions(_extensions);
    }

    /// <summary>更新同时扫描的文件夹数（1–32）。</summary>
    public int SetMaxScanThreads(int value)
    {
        EnsureModel();
        return _model!.SetMaxScanThreads(value);
    }

    /// <summary>当前是否还有文件夹在排队或扫描。</summary>
    public bool IsBusy => _model?.IsBusy == true;

    /// <summary>最终清单：模式一为文件路径，模式二为文件夹路径。排除项与不支持的输入源不在其中。</summary>
    public SelectorResult GetResult()
    {
        EnsureModel();
        return _model!.GetResult();
    }

    /// <summary>释放内核会话（取消并等待全部扫描线程）。之后控件不可再用，除非再次 <see cref="Initialize"/>。</summary>
    public void Dispose()
    {
        if (_model is null)
        {
            return;
        }

        _model.PropertyChanged -= OnModelPropertyChanged;
        List.ItemsSource = null;
        _model.Dispose();
        _model = null;
    }

    private void EnsureModel()
    {
        if (_model is null)
        {
            throw new InvalidOperationException("请先调用 FileSelectorControl.Initialize(options)。");
        }
    }

    // ---------------- 属性投影 ----------------

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SelectorModel.HeaderCheckState):
                HeaderCheck.IsChecked = _model!.HeaderCheckState;
                break;
            case nameof(SelectorModel.HasRows):
                RefreshChrome();
                break;
            case nameof(SelectorModel.IsBusy):
                IsBusyChanged?.Invoke(IsBusy);
                break;
            default:
                SortGlyphs();
                break;
        }
    }

    private void RefreshChrome()
    {
        bool hasRows = _model?.HasRows == true;
        EmptyHint.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        HeaderCheck.IsEnabled = hasRows;
        HeaderCheck.IsChecked = _model?.HeaderCheckState ?? false;
        SortGlyphs();
    }

    private void SortGlyphs()
    {
        NameSort.Glyph = _model?.NameSortGlyph ?? string.Empty;
        TypeSort.Glyph = _model?.TypeSortGlyph ?? string.Empty;
        StatusSort.Glyph = _model?.StatusSortGlyph ?? string.Empty;
    }

    // ---------------- 列宽 ----------------

    private void OnThumbDragged(int boundary, double delta) => _widths.Drag(boundary, delta, Header.ActualWidth - Header.Padding.Left);

    // 行模板的 Grid：登记后按当前列宽布局，卸载时移除
    private void RowGrid_Loaded(object sender, RoutedEventArgs e)
    {
        var grid = (Grid)sender;
        if (!_rowGrids.Contains(grid))
        {
            _rowGrids.Add(grid);
        }
        SetWidths(grid);
    }

    private void RowGrid_Unloaded(object sender, RoutedEventArgs e) => _rowGrids.Remove((Grid)sender);

    private void ApplyColumnWidths()
    {
        SetWidths(Header);
        foreach (Grid grid in _rowGrids)
        {
            SetWidths(grid);
        }
    }

    private void SetWidths(Grid grid)
    {
        grid.ColumnDefinitions[4].Width = _widths.TypeColumn;
        grid.ColumnDefinitions[5].Width = _widths.StatusColumn;
    }

    /// <summary>最小宽度 = 表头文字 + 排序箭头 + 留白；只在首次布局后测量一次。</summary>
    private void MeasureMinimums()
    {
        if (_minWidthsMeasured || ActualWidth <= 0)
        {
            return;
        }

        UpdateLayout();
        double typeMin = TypeHeader.DesiredSize.Width + 16;
        double statusMin = Math.Max(StatusHeader.DesiredSize.Width, 76) + 16;
        double nameMin = NameHeader.DesiredSize.Width + 16;
        _widths.SetMinimums(nameMin, typeMin, statusMin);
        _minWidthsMeasured = true;
    }

    // ---------------- 工具栏 ----------------

    private async void PickFolders_Click(object sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }

        IReadOnlyList<string> paths = await PickerHelper.PickFoldersAsync(this);
        if (paths.Count > 0 && _model is not null)
        {
            _model.AddPaths(paths, folders: true);
        }
    }

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }

        IReadOnlyList<string> paths = await PickerHelper.PickFilesAsync(this, _extensions);
        if (paths.Count > 0 && _model is not null)
        {
            _model.AddPaths(paths, folders: false);
        }
    }

    // ---------------- 表头 ----------------

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }

        var key = (SortKey)Enum.Parse(typeof(SortKey), (string)((FrameworkElement)sender).Tag!);
        _model.SetSort(key);
    }

    // ---------------- 行交互 ----------------

    // 表头全选框：点击三态复选框只会得到 true/false/null 之一，统一交给模型重新投影
    private void HeaderCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_model is not null && HeaderCheck.IsChecked is bool state && state != _model.HeaderCheckState)
        {
            _model.HeaderCheckState = state;
        }
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SelectorRow row })
        {
            _model?.ToggleExpand(row);
        }
    }

    private void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        SelectorRow? hit = RowOf(e.OriginalSource as DependencyObject);
        if (_model is null || hit is not SelectorRow row)
        {
            return;
        }

        e.Handled = true;
        OpenContextMenu(row, e.GetPosition(List));
    }

    /// <summary>行的数据对象不是 DependencyObject：沿可视树找到 ListViewItem 后取其 DataContext。</summary>
    private static SelectorRow? RowOf(DependencyObject? source)
    {
        for (DependencyObject? current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListViewItem { DataContext: SelectorRow row })
            {
                return row;
            }
        }

        return null;
    }

    private void OpenContextMenu(SelectorRow row, Point position)
    {
        SelectorModel model = _model!;
        List<SelectorRow> selection = model.PrepareContextMenu(row);
        FontFamily icons = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"];
        var menu = new MenuFlyout();
        if (SelectorModel.CanRescan(selection))
        {
            MenuFlyoutItem rescan = new()
            {
                Text = SelectorText.MenuRescan,
                Icon = new FontIcon { FontFamily = icons, Glyph = SelectorText.IconRescan },
            };
            rescan.Click += (_, _) => model.Rescan(selection);
            menu.Items.Add(rescan);
        }

        MenuFlyoutItem delete = new()
        {
            Text = SelectorText.MenuDelete,
            Icon = new FontIcon { FontFamily = icons, Glyph = SelectorText.IconDelete },
        };
        delete.Foreground = (Brush)Application.Current.Resources["FileSelector.Danger.Foreground"];
        delete.Click += (_, _) => _ = ConfirmDeleteAsync(model, selection);
        menu.Items.Add(delete);
        menu.ShowAt(List, position);
    }

    private async Task ConfirmDeleteAsync(SelectorModel model, IReadOnlyList<SelectorRow> selection)
    {
        if (selection.Count > 1)
        {
            ContentDialog dialog = new()
            {
                Title = SelectorText.ConfirmDeleteTitle,
                Content = SelectorText.ConfirmDeleteContent(selection.Count),
                PrimaryButtonText = SelectorText.ConfirmDeletePrimary,
                CloseButtonText = SelectorText.ConfirmDeleteClose,
                DefaultButton = ContentDialogButton.Close,
            };
            dialog.XamlRoot = XamlRoot;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        model.Delete(selection);
    }
}
