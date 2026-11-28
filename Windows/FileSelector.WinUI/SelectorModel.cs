using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using FileSelector.Core;

namespace FileSelector.WinUI;

/// <summary>文件夹下的一个子项；行对象在文件夹展开时才创建。</summary>
internal sealed class ChildSlot
{
    public ChildSlot(FileItem item) => Item = item;

    public FileItem Item { get; set; }

    public SelectorRow? Row { get; set; }
}

/// <summary>顶层项及其展开状态。</summary>
internal sealed class SourceNode
{
    public SourceNode(SourceItem item, SelectorModel owner)
    {
        Item = item;
        Row = new SelectorRow(item.Id, item) { RequestSelection = owner.RowSelectionChanged };
    }

    public SourceItem Item { get; set; }

    public SelectorRow Row { get; }

    public bool IsExpanded { get; set; }

    public List<ChildSlot> Children { get; } = [];

    /// <summary>当前在扁平列表中占用的行数（自身 + 已展开的子项）。</summary>
    public int VisibleCount => 1 + (IsExpanded ? Children.Count : 0);
}

/// <summary>
/// 选择器的界面模型：把内核增量事件回放到行集合，并维护勾选状态。
/// 只在 UI 线程使用；排序、扫描、排除等逻辑全部在内核。
/// </summary>
public sealed class SelectorModel : INotifyPropertyChanged, IDisposable
{
    private readonly CoreSession _session;
    private readonly DispatcherQueue _dispatcher;
    private readonly Dictionary<ulong, SourceNode> _byId = [];
    private readonly List<SourceNode> _sources = [];
    private readonly HashSet<ulong> _selectedSources = [];
    private readonly HashSet<(ulong Source, ulong Item)> _selectedChildren = [];
    private ObservableCollection<SelectorRow> _rows = [];
    private bool? _headerCheckState;
    private int _busyCount;
    private bool _disposed;
    private SortKey _sortKey;
    private bool _descending;

    public SelectorModel(CoreOptions options, DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _session = new CoreSession(options);
        _session.Events += OnCoreEvents;
        _session.SubscriberFaulted += exception => DebugFaulted?.Invoke(exception);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>界面模型内部出现异常（宿主用于记录日志）。</summary>
    public event Action<Exception>? DebugFaulted;

    public ObservableCollection<SelectorRow> Rows => _rows;

    /// <summary>表头全选框：false = 未选，true = 全选，null = 部分选。</summary>
    public bool? HeaderCheckState
    {
        get => _headerCheckState;
        set
        {
            if (value == null)
            {
                return;
            }

            SetAllSelected(value.Value);
        }
    }

    public bool IsBusy => _busyCount > 0;

    public bool HasRows => _rows.Count > 0;

    public string NameSortGlyph => SortGlyph(SortKey.Name);

    public string TypeSortGlyph => SortGlyph(SortKey.Type);

    public string StatusSortGlyph => SortGlyph(SortKey.Status);

    private string SortGlyph(SortKey key) => key == _sortKey ? (_descending ? SelectorText.IconSortDown : SelectorText.IconSortUp) : string.Empty;

    // ---------------- 命令 ----------------

    public AddPathsResult AddPaths(IReadOnlyList<string> paths, bool folders) => _session.AddPaths(paths, folders ? SourceKind.Folder : SourceKind.File);

    public void SetSort(SortKey key)
    {
        // 点击其它列：按该列正序；再次点击同一列：正序 ↔ 倒序
        bool descending = key == _sortKey && !_descending;
        _sortKey = key;
        _descending = descending;
        RaiseSortGlyphs();
        _session.SetSort(key, descending);
    }

    public void ToggleExpand(SelectorRow row)
    {
        if (!_byId.TryGetValue(row.SourceId, out SourceNode? node) || node.Children.Count == 0)
        {
            return;
        }

        int baseIndex = FlatIndexOfSource(IndexOf(node));
        if (node.IsExpanded)
        {
            RemoveRows(baseIndex + 1, node.Children.Count);
            foreach (ChildSlot slot in node.Children)
            {
                slot.Row = null;
            }
        }
        else
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                node.Children[i].Row = SelectorRow.CreateChild(node.Item.Id, node.Children[i].Item);
                node.Children[i].Row!.RequestSelection = RowSelectionChanged;
                _rows.Insert(baseIndex + 1 + i, node.Children[i].Row!);
            }
        }

        node.IsExpanded = !node.IsExpanded;
        node.Row.SetExpanded(node.IsExpanded);
        UpdateSelections();
    }

    /// <summary>某一行当前是否被视为「已勾选」（右键菜单的判定依据）。</summary>
    public bool IsRowSelected(SelectorRow row)
    {
        if (row.IsChild)
        {
            return _selectedChildren.Contains((row.SourceId, row.ItemId));
        }

        return _selectedSources.Contains(row.SourceId) || (row.IsFolder && row.SelectionState == true);
    }

    /// <summary>
    /// 右键某行：若该行未勾选，则清空勾选并只勾选它。返回当前勾选涉及的行（含折叠文件夹的子项）。
    /// </summary>
    public List<SelectorRow> PrepareContextMenu(SelectorRow row)
    {
        if (!IsRowSelected(row))
        {
            SetAllSelected(false);
            SetRowSelected(row, true);
        }

        var selected = new List<SelectorRow>();
        foreach (SourceNode node in _sources)
        {
            if (node.Children.Count == 0)
            {
                if (_selectedSources.Contains(node.Item.Id))
                {
                    selected.Add(node.Row);
                }

                continue;
            }

            bool any = false;
            foreach (ChildSlot slot in node.Children)
            {
                if (_selectedChildren.Contains((node.Item.Id, slot.Item.Id)))
                {
                    any = true;
                    selected.Add(slot.Row ?? SelectorRow.CreateChild(node.Item.Id, slot.Item));
                }
            }

            if (!any && _selectedSources.Contains(node.Item.Id))
            {
                selected.Add(node.Row);
            }
        }

        return selected;
    }

    /// <summary>勾选项全部是顶层文件夹时才提供「重新扫描」。</summary>
    public static bool CanRescan(IReadOnlyList<SelectorRow> selection) =>
        selection.Count > 0 && selection.All(row => row.IsFolder);

    /// <summary>删除勾选项；返回删除的行数。</summary>
    public int Delete(IReadOnlyList<SelectorRow> selection)
    {
        List<ulong> sources = [];
        var excluded = new Dictionary<ulong, List<ulong>>();
        foreach (SelectorRow row in selection)
        {
            if (row.IsChild)
            {
                if (!excluded.TryGetValue(row.SourceId, out List<ulong>? items))
                {
                    items = [];
                    excluded[row.SourceId] = items;
                }

                items.Add(row.ItemId);
            }
            else
            {
                sources.Add(row.SourceId);
            }
        }

        int removed = sources.Count > 0 ? _session.Remove(sources) : 0;
        int count = removed;
        foreach (KeyValuePair<ulong, List<ulong>> pair in excluded)
        {
            count += _session.Exclude(pair.Key, pair.Value);
        }

        return count;
    }

    public void Rescan(IReadOnlyList<SelectorRow> selection) => _session.Rescan(selection.Select(row => row.SourceId).Distinct());

    public void SetExtensions(IEnumerable<string> extensions) => _session.SetExtensions(extensions);

    public int SetMaxScanThreads(int value) => _session.SetMaxScanThreads(value);

    /// <summary>最终清单：只含会传递给应用的条目（不含排除项与不支持的输入源）。</summary>
    public SelectorResult GetResult() => _session.GetResult();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Events -= OnCoreEvents;
        _session.Dispose();
    }

    // ---------------- 勾选 ----------------

    internal void RowSelectionChanged(SelectorRow row, bool? value)
    {
        if (value is null)
        {
            return;
        }

        SetRowSelected(row, value.Value);
        UpdateSelections();
    }

    private void SetRowSelected(SelectorRow row, bool selected)
    {
        if (row.IsChild)
        {
            if (selected)
            {
                _selectedChildren.Add((row.SourceId, row.ItemId));
            }
            else
            {
                _selectedChildren.Remove((row.SourceId, row.ItemId));
            }

            return;
        }

        if (!_byId.TryGetValue(row.SourceId, out SourceNode? node))
        {
            return;
        }

        if (node.Children.Count == 0)
        {
            if (selected)
            {
                _selectedSources.Add(row.SourceId);
            }
            else
            {
                _selectedSources.Remove(row.SourceId);
            }

            return;
        }

        foreach (ChildSlot slot in node.Children)
        {
            if (slot.Item.Excluded)
            {
                continue;
            }

            if (selected)
            {
                _selectedChildren.Add((row.SourceId, slot.Item.Id));
            }
            else
            {
                _selectedChildren.Remove((row.SourceId, slot.Item.Id));
            }
        }
    }

    private void SetAllSelected(bool selected)
    {
        _selectedSources.Clear();
        _selectedChildren.Clear();
        if (selected)
        {
            foreach (SourceNode node in _sources)
            {
                if (node.Children.Count == 0)
                {
                    _selectedSources.Add(node.Item.Id);
                    continue;
                }

                foreach (ChildSlot slot in node.Children.Where(slot => !slot.Item.Excluded))
                {
                    _selectedChildren.Add((node.Item.Id, slot.Item.Id));
                }
            }
        }

        UpdateSelections();
    }

    /// <summary>把勾选集合投影到每一行与表头。</summary>
    private void UpdateSelections()
    {
        bool any = false;
        bool all = true;
        foreach (SourceNode node in _sources)
        {
            if (node.Children.Count == 0)
            {
                bool checkedFile = _selectedSources.Contains(node.Item.Id);
                node.Row.SetSelectionState(checkedFile, true);
                any = true;
                all &= checkedFile;
                continue;
            }

            int live = 0;
            int picked = 0;
            foreach (ChildSlot slot in node.Children)
            {
                bool pickedChild = _selectedChildren.Contains((node.Item.Id, slot.Item.Id));
                if (slot.Item.Excluded)
                {
                    pickedChild = false;
                    _selectedChildren.Remove((node.Item.Id, slot.Item.Id));
                }
                else
                {
                    live++;
                    picked += pickedChild ? 1 : 0;
                }

                slot.Row?.SetSelectionState(pickedChild, !slot.Item.Excluded);
            }

            bool? state = live == 0 ? false : picked == 0 ? false : picked == live ? true : null;
            node.Row.SetSelectionState(state, live > 0);
            if (live > 0)
            {
                any = true;
                all &= picked == live;
            }
        }

        bool? header = !any ? false : all ? true : null;
        if (header != _headerCheckState)
        {
            _headerCheckState = header;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(HeaderCheckState)));
        }
    }

    // ---------------- 事件回放 ----------------

    private void OnCoreEvents(IReadOnlyList<CoreEvent> events)
    {
        if (_dispatcher.TryEnqueue(() => Apply(events)))
        {
            return;
        }

        DebugFaulted?.Invoke(new InvalidOperationException("无法把内核事件投递到界面线程"));
    }

    private void Apply(IReadOnlyList<CoreEvent> events)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            foreach (CoreEvent coreEvent in events)
            {
                switch (coreEvent)
                {
                    case SourcesSpliced spliced:
                        ApplySources(spliced);
                        break;
                    case SourcesChanged changed:
                        ApplyChanged(changed);
                        break;
                    case ChildrenSpliced children:
                        ApplyChildren(children);
                        break;
                }
            }

            UpdateSelections();
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(HasRows)));
        }
        catch (Exception exception)
        {
            DebugFaulted?.Invoke(exception);
        }
    }

    private void ApplySources(SourcesSpliced spliced)
    {
        int take = 0;
        foreach (SpliceOp op in spliced.Ops)
        {
            int flat = FlatIndexOfSource(op.Index);
            for (int i = op.Remove - 1; i >= 0; i--)
            {
                SourceNode node = _sources[op.Index + i];
                RemoveRows(flat, node.VisibleCount);
                _sources.RemoveAt(op.Index + i);
                Forget(node);
            }

            for (int i = 0; i < op.Insert; i++)
            {
                var node = new SourceNode(spliced.Items[take++], this);
                _sources.Insert(op.Index + i, node);
                _byId[node.Item.Id] = node;
                if (IsBusyStatus(node.Item.Status))
                {
                    _busyCount++;
                }

                _rows.Insert(flat + i, node.Row);
            }
        }

        BusyChanged();
    }

    private void ApplyChanged(SourcesChanged changed)
    {
        if (changed.Index >= _sources.Count)
        {
            return;
        }

        SourceNode node = _sources[changed.Index];
        bool before = IsBusyStatus(node.Item.Status);
        node.Item = changed.Item;
        bool after = IsBusyStatus(changed.Item.Status);
        _busyCount += (after ? 1 : 0) - (before ? 1 : 0);
        node.Row.Apply(changed.Item);
        BusyChanged();
    }

    private void ApplyChildren(ChildrenSpliced children)
    {
        if (!_byId.TryGetValue(children.Source, out SourceNode? node))
        {
            return;
        }

        int rowBase = FlatIndexOfSource(IndexOf(node)) + 1;
        int take = 0;
        foreach (SpliceOp op in children.Ops)
        {
            if (node.IsExpanded)
            {
                RemoveRows(rowBase + op.Index, op.Remove);
            }

            for (int i = op.Remove - 1; i >= 0; i--)
            {
                ChildSlot slot = node.Children[op.Index + i];
                _selectedChildren.Remove((children.Source, slot.Item.Id));
                node.Children.RemoveAt(op.Index + i);
            }

            for (int i = 0; i < op.Insert; i++)
            {
                var slot = new ChildSlot(children.Items[take++]);
                node.Children.Insert(op.Index + i, slot);
                if (node.IsExpanded)
                {
                    slot.Row = SelectorRow.CreateChild(children.Source, slot.Item);
                    slot.Row.RequestSelection = RowSelectionChanged;
                    _rows.Insert(rowBase + op.Index + i, slot.Row);
                }
            }
        }

        node.Row.SetHasChildren(node.Children.Count > 0);
        // 重新扫描会清空子项：保持展开状态，新的结果继续显示在下方
    }

    private void Forget(SourceNode node)
    {
        _byId.Remove(node.Item.Id);
        _selectedSources.Remove(node.Item.Id);
        if (IsBusyStatus(node.Item.Status))
        {
            _busyCount--;
        }

        foreach (ChildSlot slot in node.Children)
        {
            _selectedChildren.Remove((node.Item.Id, slot.Item.Id));
        }
    }

    private static bool IsBusyStatus(SourceStatus status) => status is SourceStatus.Queued or SourceStatus.Scanning;

    private int IndexOf(SourceNode node) => _sources.IndexOf(node);

    /// <summary>第 <paramref name="sourceIndex"/> 个顶层项在扁平列表中的行号（等于数量时返回总行数）。</summary>
    private int FlatIndexOfSource(int sourceIndex)
    {
        int flat = 0;
        for (int i = 0; i < sourceIndex; i++)
        {
            flat += _sources[i].VisibleCount;
        }

        return flat;
    }

    private void RemoveRows(int index, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            _rows.RemoveAt(index + i);
        }
    }

    private void BusyChanged()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(IsBusy)));
    }

    private void RaiseSortGlyphs()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(NameSortGlyph)));
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(TypeSortGlyph)));
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(StatusSortGlyph)));
    }

    private void OnPropertyChanged(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
}
