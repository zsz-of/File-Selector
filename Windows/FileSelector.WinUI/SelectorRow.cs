using System.ComponentModel;
using System.Globalization;
using System.Text;
using FileSelector.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FileSelector.WinUI;

/// <summary>行的显示状态（顶层项与子项共用）。</summary>
public enum RowStatus
{
    Queued,
    Scanning,
    Added,
    Unsupported,
    Excluded,
}

/// <summary>用户可见文案与图标字形。改语言只改这里。</summary>
public static class SelectorText
{
    public const string PickFolders = "选择文件夹";
    public const string PickFiles = "选择文件";
    public const string HeaderName = "名称";
    public const string HeaderType = "文件类型";
    public const string HeaderStatus = "状态";
    public const string EmptyHint = "拖入文件或文件夹，或点击上方按钮添加";
    public const string SelectAll = "全选";
    public const string MenuDelete = "删除";
    public const string MenuRescan = "重新扫描";
    public const string MenuRestore = "还原到列表";
    public const string ConfirmDeleteTitle = "确认删除";
    public const string ConfirmDeletePrimary = "删除";
    public const string ConfirmDeleteClose = "取消";
    public const string Expand = "展开";
    public const string Collapse = "折叠";
    public const string StatusAdded = "已添加";
    public const string StatusScanning = "正在扫描";
    public const string StatusQueued = "等待中";
    public const string StatusUnsupported = "不支持";
    public const string StatusExcluded = "排除项";
    public const string CategoryFolder = "文件夹";
    public const string CategoryDrive = "分区";
    public const string CategoryDriveSystem = "系统分区";
    public const string IconDrive = "\uEDA2";
    public const string IconDriveSystem = "\uEDF5";

    /// <summary>用于测量「状态」列最小宽度的最宽状态文案。</summary>
    public static readonly string[] StatusTexts = [StatusAdded, StatusScanning, StatusQueued, StatusUnsupported, StatusExcluded];

    public static string ConfirmDeleteContent(int count) =>
        count == 1
            ? "确定要从列表中移除这 1 项吗？不会删除磁盘上的文件。"
            : $"确定要从列表中移除选中的 {count.ToString(CultureInfo.CurrentUICulture)} 项吗？不会删除磁盘上的文件。";

    public static string StatusOf(RowStatus status) => status switch
    {
        RowStatus.Queued => StatusQueued,
        RowStatus.Scanning => StatusScanning,
        RowStatus.Added => StatusAdded,
        RowStatus.Unsupported => StatusUnsupported,
        _ => StatusExcluded,
    };

    public static string CategoryOf(FileSelector.Core.FileCategory category) => category switch
    {
        FileSelector.Core.FileCategory.Image => "图片",
        FileSelector.Core.FileCategory.Video => "视频",
        FileSelector.Core.FileCategory.Audio => "音频",
        FileSelector.Core.FileCategory.Document => "文档",
        FileSelector.Core.FileCategory.Text => "文本",
        FileSelector.Core.FileCategory.Archive => "压缩包",
        FileSelector.Core.FileCategory.Code => "代码",
        FileSelector.Core.FileCategory.Font => "字体",
        FileSelector.Core.FileCategory.Executable => "程序",
        _ => "文件",
    };

    /// <summary>文件类型列文案：盘符根写「系统分区/分区」，文件夹写「文件夹」，文件写「类别 · 扩展名」。</summary>
    public static string TypeOf(bool isFolder, FileSelector.Core.FileCategory category, string? ext)
    {
        if (isFolder)
        {
            return CategoryFolder;
        }

        string label = CategoryOf(category);
        return string.IsNullOrEmpty(ext) ? label : $"{label} · {ext.ToUpperInvariant()}";
    }

    /// <summary>盘符根路径（形如 <c>C:\</c>）的盘符；否则返回 null。</summary>
    public static char? DriveLetterOf(string path) =>
        path.Length == 3 && path[1] == ':' && path[2] == '\\' && char.IsLetter(path[0])
            ? char.ToUpperInvariant(path[0])
            : null;

    public static bool IsSystemDriveRoot(char letter) =>
        letter == char.ToUpperInvariant(Path.GetPathRoot(Environment.SystemDirectory)?.FirstOrDefault() ?? ' ');

    public static string IconOf(FileSelector.Core.FileCategory category) => category switch
    {
        FileSelector.Core.FileCategory.Folder => "\uE8B7",
        FileSelector.Core.FileCategory.Image => "\uE91B",
        FileSelector.Core.FileCategory.Video => "\uE714",
        FileSelector.Core.FileCategory.Audio => "\uE8D6",
        FileSelector.Core.FileCategory.Document => "\uE8A5",
        FileSelector.Core.FileCategory.Text => "\uE8D5",
        FileSelector.Core.FileCategory.Archive => "\uE8B8",
        FileSelector.Core.FileCategory.Code => "\uE943",
        FileSelector.Core.FileCategory.Font => "\uEA86",
        FileSelector.Core.FileCategory.Executable => "\uE7AC",
        _ => "\uE7C3",
    };

    public const string IconFolderOpen = "\uE838";
    public const string IconDelete = "\uE74D";
    public const string IconRescan = "\uE72C";
    public const string IconRestore = "\uE7B8";
    public const string IconChevronDown = "\uE70D";
    public const string IconChevronRight = "\uE76C";
    public const string IconSortUp = "\uE96E";
    public const string IconSortDown = "\uE96D";

    /// <summary>把文件名拆成主体与「.扩展名」两部分；无法拆分时扩展名为空串。</summary>
    public static (string Stem, string Extension) SplitName(string name, bool hasExtension)
    {
        if (!hasExtension)
        {
            return (name, string.Empty);
        }

        int dot = name.LastIndexOf('.');
        return dot > 0 && dot + 1 < name.Length ? (name[..dot], name[dot..]) : (name, string.Empty);
    }
}

/// <summary>列表中的一行：顶层项或文件夹下的子项。所有可变属性都通过 INotifyPropertyChanged 通知。</summary>
public sealed class SelectorRow : INotifyPropertyChanged
{
    private string _name;
    private string _path;
    private string? _ext;
    private FileSelector.Core.FileCategory _category;
    private RowStatus _status;
    private bool _isExpanded;
    private bool _hasChildren;
    private bool? _selectionState;
    private bool _canSelect;

    private SelectorRow(ulong sourceId, ulong itemId, bool isFolder, bool isChild, double indent, string glyph)
    {
        SourceId = sourceId;
        ItemId = itemId;
        IsFolder = isFolder;
        IsChild = isChild;
        ContentMargin = new Thickness(indent, 0, 0, 0);
        _glyph = glyph;
        _name = string.Empty;
        _path = string.Empty;
    }

    internal SelectorRow(ulong sourceId, SourceItem source)
        : this(sourceId, 0, source.Kind == FileSelector.Core.SourceKind.Folder, false, 0, SelectorText.IconOf(source.Category))
    {
        Apply(source);
        // 盘符根（`C:\`）不是普通文件夹：图标与类型列都要显示成磁盘/分区。
        if (SelectorText.DriveLetterOf(source.Path) is char letter)
        {
            IsDriveRoot = letter;
            _glyph = SelectorText.IsSystemDriveRoot(letter) ? SelectorText.IconDriveSystem : SelectorText.IconDrive;
            Raise(nameof(Glyph));
        }
    }

    internal SelectorRow(ulong sourceId, FileItem child)
        : this(sourceId, child.Id, false, true, ChildIndent, SelectorText.IconOf(child.Category))
    {
        Apply(child);
    }

    private const double ChildIndent = 28;

    private string _glyph;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ulong SourceId { get; }

    /// <summary>子项 id；顶层项为 0。</summary>
    public ulong ItemId { get; }

    public bool IsFolder { get; }

    /// <summary>盘符根（<c>C:\</c>）的盘符；普通行返回 null。</summary>
    public char? IsDriveRoot { get; }

    public bool IsChild { get; }

    public Thickness ContentMargin { get; }

    public string Name => _name;

    public string Path => _path;

    public string Stem { get; private set; } = string.Empty;

    public string Extension { get; private set; } = string.Empty;

    public string Glyph => _glyph;

    public string TypeLabel { get; private set; } = string.Empty;

    public string StatusText => SelectorText.StatusOf(_status);

    public RowStatus Status => _status;

    public bool IsAdded => _status == RowStatus.Added;

    public bool IsScanning => _status == RowStatus.Scanning;

    public bool IsQueued => _status == RowStatus.Queued;

    public bool IsUnsupported => _status == RowStatus.Unsupported;

    public bool IsExcluded => _status == RowStatus.Excluded;

    /// <summary>名称红色 + 删除线。</summary>
    public bool IsStruck => _status is RowStatus.Unsupported or RowStatus.Excluded;

    public bool IsExpanded => _isExpanded;

    /// <summary>有可展开的子项时显示展开按钮。</summary>
    public bool HasChildren => _hasChildren;

    public bool HasChevron => IsFolder && _hasChildren;

    public string ChevronTooltip => _isExpanded ? SelectorText.Collapse : SelectorText.Expand;

    public string ChevronGlyph => _isExpanded ? SelectorText.IconChevronDown : SelectorText.IconChevronRight;

    /// <summary>false = 未选，true = 全选，null = 部分选。</summary>
    public bool? SelectionState
    {
        get => _selectionState;
        set
        {
            RequestSelection?.Invoke(this, value);
        }
    }

    public bool CanSelect
    {
        get => _canSelect;
        private set => SetField(ref _canSelect, value);
    }

    internal Action<SelectorRow, bool?>? RequestSelection { get; set; }

    internal void Apply(SourceItem source)
    {
        _name = source.Name;
        _path = source.Path;
        _ext = source.Ext;
        _category = source.Category;
        _status = source.Status switch
        {
            FileSelector.Core.SourceStatus.Queued => RowStatus.Queued,
            FileSelector.Core.SourceStatus.Scanning => RowStatus.Scanning,
            FileSelector.Core.SourceStatus.Added => RowStatus.Added,
            _ => RowStatus.Unsupported,
        };
        NotifyContentChanged();
    }

    internal void Apply(FileItem child)
    {
        _name = child.Name;
        _path = child.Path;
        _ext = child.Ext;
        _category = child.Category;
        _status = child.Excluded ? RowStatus.Excluded : child.Added ? RowStatus.Added : RowStatus.Unsupported;
        NotifyContentChanged();
    }

    internal void SetExpanded(bool expanded)
    {
        if (!IsFolder || !SetField(ref _isExpanded, expanded))
        {
            return;
        }

        _glyph = expanded ? SelectorText.IconFolderOpen : SelectorText.IconOf(FileSelector.Core.FileCategory.Folder);
        Raise(nameof(Glyph));
        Raise(nameof(ChevronTooltip));
    }

    internal void SetHasChildren(bool hasChildren)
    {
        if (SetField(ref _hasChildren, hasChildren))
        {
            Raise(nameof(HasChevron));
        }
    }

    internal void SetSelectionState(bool? state, bool canSelect)
    {
        // 只在值真正变化时通知：上万行全选时避免给每行都投递冗余 PropertyChanged。
        bool selectionChanged = state != _selectionState;
        bool canSelectChanged = canSelect != _canSelect;
        _selectionState = state;
        if (canSelectChanged)
        {
            CanSelect = canSelect;
        }

        if (selectionChanged)
        {
            Raise(nameof(SelectionState));
        }
    }

    /// <summary>子项行（可复用于折叠后再次展开）。</summary>
    internal static SelectorRow CreateChild(ulong sourceId, FileItem child) => new(sourceId, child);

    private void NotifyContentChanged()
    {
        (Stem, Extension) = SelectorText.SplitName(_name, !IsFolder);
        TypeLabel = IsDriveRoot is char drive
            ? SelectorText.IsSystemDriveRoot(drive) ? SelectorText.CategoryDriveSystem : SelectorText.CategoryDrive
            : SelectorText.TypeOf(IsFolder, _category, _ext);
        if (IsDriveRoot is null && !IsFolder)
        {
            _glyph = SelectorText.IconOf(_category);
        }

        foreach (string property in ContentProperties)
        {
            Raise(property);
        }
    }

    private static readonly string[] ContentProperties =
    [
        nameof(Name), nameof(Path), nameof(Stem), nameof(Extension), nameof(Glyph), nameof(TypeLabel), nameof(StatusText), nameof(Status),
        nameof(IsAdded), nameof(IsScanning), nameof(IsQueued), nameof(IsUnsupported), nameof(IsExcluded), nameof(IsStruck),
    ];

    private bool SetField<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        return true;
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    /// <summary>供调试与测试：行的简要描述。</summary>
    public override string ToString() => new StringBuilder().Append(IsChild ? "  " : string.Empty).Append(_name).Append(" [").Append(StatusText).Append(']').ToString();
}
