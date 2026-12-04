using Microsoft.UI.Dispatching;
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
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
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

    /// <summary>应用通过本委托决定返回什么：选择器不主动给出清单。</summary>
    public delegate SelectorResult ResultRequestedHandler(SelectorResultRequest request);

    /// <summary>应用注册后才可通过 <see cref="GetResult"/> 取清单；未注册时调用会被拒绝。</summary>
    public event ResultRequestedHandler? ResultRequested;

    private bool _resultGateClosed = true;

    /// <summary>
    /// 关闭取清单闸门：之后 <see cref="GetResult"/> 一律拒绝，直到应用再次注册 <see cref="ResultRequested"/>。
    /// </summary>
    public void CloseResultGate() => _resultGateClosed = true;

    /// <summary>
    /// 打开取清单闸门（等价于应用登记了取清单意图）。
    /// </summary>
    public void OpenResultGate() => _resultGateClosed = false;

    /// <summary>
    /// 最终清单：模式一为文件路径，模式二为文件夹路径。排除项与不支持的输入源不在其中。
    /// 仅当应用已注册 <see cref="ResultRequested"/> 且未调用 <see cref="CloseResultGate"/> 时才返回。
    /// </summary>
    public SelectorResult GetResult()
    {
        EnsureModel();
        if (_resultGateClosed || ResultRequested is null)
        {
            throw new InvalidOperationException(
                "请先注册 FileSelectorControl.ResultRequested 并调用 OpenResultGate()，选择器才会返回清单。");
        }

        // 先算好清单，再交给应用决定是否采用；应用可在此过滤、改写。
        return ResultRequested(new SelectorResultRequest(_model!.Mode, _extensions)) is SelectorResult result
            ? result
            : _model!.GetResult();
    }

    /// <summary>
    /// 原始清单（排除项与不支持的输入源已剔除）。只在 <see cref="ResultRequested"/> 回调内调用；
    /// 这是选择器向应用回传数据的唯一出口。
    /// </summary>
    public SelectorResult BuildResult() => _model?.GetResult() ?? throw new InvalidOperationException("请先调用 FileSelectorControl.Initialize(options)。");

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

    public FileSelectorControl()
    {
        InitializeComponent();
        // XAML 编译器不接受内联的 ItemTransitions，改为代码设置：行增删有进出场，重排有位移动画
        List.ItemContainerTransitions = new TransitionCollection
        {
            new AddDeleteThemeTransition(),
            new RepositionThemeTransition(),
        };
        List.ContainerContentChanging += OnContainerContentChanging;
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

    // ---------------- 拖放 ----------------

    private void SelectorRoot_DragOver(object sender, DragEventArgs e)
    {
        if (_model is not null && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        }
    }

    private async void SelectorRoot_Drop(object sender, DragEventArgs e)
    {
        if (_model is null || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.Handled = true;
        SelectorModel model = _model;
        try
        {
            object? data = await e.DataView.GetDataAsync(StandardDataFormats.StorageItems);
            if (!ReferenceEquals(_model, model) || data is not IEnumerable<IStorageItem> storageItems)
            {
                return;
            }

            List<string> folders = [];
            List<string> files = [];
            foreach (IStorageItem item in storageItems)
            {
                if (item.IsOfType(StorageItemTypes.Folder))
                {
                    folders.Add(item.Path);
                }
                else
                {
                    // 文件模式按扩展名判定；文件夹模式下内核会把它保留为不支持项。
                    files.Add(item.Path);
                }
            }

            if (folders.Count > 0)
            {
                _model.AddPaths(folders, folders: true);
            }

            if (files.Count > 0)
            {
                _model.AddPaths(files, folders: false);
            }
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
        }
        finally
        {
            e.DataView.ReportOperationCompleted(DataPackageOperation.Copy);
        }
    }

    // ---------------- 工具栏 ----------------

    private async void PickFolders_Click(object sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }

        IReadOnlyList<string> paths;
        try
        {
            paths = await PickerHelper.PickFoldersAsync(this);
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
            return;
        }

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

        IReadOnlyList<string> paths;
        try
        {
            paths = await PickerHelper.PickFilesAsync(this, _extensions);
        }
        catch (Exception ex)
        {
            // async void 里的异常会直接杀进程；对话框失败不应拖垮宿主。
            Faulted?.Invoke(ex);
            return;
        }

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
        if (_model is null || _model.IsProjectingSelections)
        {
            // 投影期间表头 IsChecked 被程序改写，不是用户点击，忽略。
            return;
        }

        // 三态复选框点击时 WinUI 先把 IsChecked 置 true 再派发 Checked，
        // 若沿用旧值判断会把「半选 → 点击」误判成全选。
        // 这里以「点击前模型的状态」为准：全选 → 取消全选；其余 → 全选。
        _model.SetAllSelected(_model.HeaderCheckState is not true);
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SelectorRow row })
        {
            _model?.ToggleExpand(row);
        }
    }

    // ---------------- 行交互 ----------------

    private bool _rightButtonDown;

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem container)
        {
            return;
        }

        // 在原生项目上接收原始指针事件，绕开模板控件和手势路由的差异。
        container.AddHandler(PointerPressedEvent, new PointerEventHandler(Row_PointerPressed), true);
        container.AddHandler(PointerReleasedEvent, new PointerEventHandler(Row_PointerReleased), true);
        container.AddHandler(PointerCanceledEvent, new PointerEventHandler(Row_PointerCanceled), true);
    }

    private void Row_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Microsoft.UI.Input.PointerPoint point = e.GetCurrentPoint(List);
        if (point.Properties.IsRightButtonPressed)
        {
            _rightButtonDown = true;
            e.Handled = true;
        }
    }

    private void Row_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SelectorRow row } || _model is null)
        {
            return;
        }

        Microsoft.UI.Input.PointerPoint point = e.GetCurrentPoint(List);
        if (_rightButtonDown)
        {
            _rightButtonDown = false;
            e.Handled = true;
            // 不能在指针事件处理期间 ShowAt：菜单会在指针捕获释放时被关闭并导致崩溃。
            // 先确定勾选范围，再把弹出延后到输入处理结束之后。
            List<SelectorRow> selection = _model.PrepareContextMenu(row);
            _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                () => OpenContextMenu(selection, point.Position));
            return;
        }

        // 单击行始终是单选；复选框与展开按钮保留自己的行为。
        if (e.OriginalSource is DependencyObject source && (IsWithin<CheckBox>(source) || IsWithin<Button>(source)))
        {
            return;
        }

        _model.SelectSingle(row);
        e.Handled = true;
    }

    private void Row_PointerCanceled(object sender, PointerRoutedEventArgs e) => _rightButtonDown = false;

    private static bool IsWithin<T>(DependencyObject? source) where T : DependencyObject
    {
        for (DependencyObject? current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T)
            {
                return true;
            }
        }

        return false;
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

    private void OpenContextMenu(IReadOnlyList<SelectorRow> selection, Point position)
    {
        SelectorModel model = _model!;
        // 主题资源定义在 UserControl.Resources，必须从本控件查找；
        // 用 Application.Current.Resources 取会抛 KeyNotFoundException 导致崩溃。
        FontFamily icons = (FontFamily)Resources["SymbolThemeFontFamily"];
        Brush danger = (Brush)Resources["FileSelector.Danger.Foreground"];
        (List<SelectorRow> excluded, List<SelectorRow> active) = model.SplitSelection(selection);
        var menu = new MenuFlyout();

        // 混合勾选时，排除项与非排除项分别给出「还原」与「排除」。
        if (excluded.Count > 0)
        {
            MenuFlyoutItem restore = new()
            {
                Text = SelectorText.MenuRestore,
                Icon = new FontIcon { FontFamily = icons, Glyph = SelectorText.IconRestore },
            };
            restore.Click += (_, _) => model.Restore(excluded);
            menu.Items.Add(restore);
        }

        if (SelectorModel.CanRescan(active))
        {
            MenuFlyoutItem rescan = new()
            {
                Text = SelectorText.MenuRescan,
                Icon = new FontIcon { FontFamily = icons, Glyph = SelectorText.IconRescan },
            };
            rescan.Click += (_, _) => model.Rescan(active);
            menu.Items.Add(rescan);
        }

        if (active.Count > 0)
        {
            MenuFlyoutItem delete = new()
            {
                Text = SelectorText.MenuDelete,
                Icon = new FontIcon { FontFamily = icons, Glyph = SelectorText.IconDelete },
                Foreground = danger,
            };
            delete.Click += (_, _) => _ = ConfirmDeleteAsync(model, active);
            menu.Items.Add(delete);
        }

        if (menu.Items.Count > 0)
        {
            menu.ShowAt(List, position);
        }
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
