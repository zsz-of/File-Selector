using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSelector.Core;

/// <summary>选择器模式：输出文件清单或输出文件夹清单。</summary>
public enum SelectorMode
{
    Files,
    Folders,
}

public enum SourceKind
{
    Folder,
    File,
}

/// <summary>输入源状态。数值顺序即「状态」列排序权重。</summary>
public enum SourceStatus
{
    Queued,
    Scanning,
    Added,
    Unsupported,
}

/// <summary>「不支持」的原因。</summary>
public enum UnsupportedDetail
{
    NoMatch,
    Unreadable,
    Failed,
}

/// <summary>文件类别。数值顺序即「文件类型」列排序权重。</summary>
public enum FileCategory
{
    Folder,
    Image,
    Video,
    Audio,
    Document,
    Text,
    Archive,
    Code,
    Font,
    Executable,
    Other,
}

public enum SortKey
{
    Name,
    Type,
    Status,
}

public readonly record struct SortState(SortKey Key, bool Descending);

/// <summary>顶层项（文件夹，或直接选中的文件）。</summary>
public sealed record SourceItem(
    ulong Id,
    SourceKind Kind,
    string Name,
    string Path,
    string? Ext,
    FileCategory Category,
    SourceStatus Status,
    UnsupportedDetail? Detail);

/// <summary>文件夹下扫描到的文件。</summary>
public sealed record FileItem(
    ulong Id,
    string Name,
    string Path,
    string? Ext,
    FileCategory Category,
    bool Excluded,
    bool Added = true);

/// <summary>顺序变化：在当前列表的 <see cref="Index"/> 处移除 <see cref="Remove"/> 项，再插入 <see cref="Insert"/> 项。</summary>
public readonly record struct SpliceOp(int Index, int Remove, int Insert);

/// <summary>内核增量事件。必须按产生顺序应用。</summary>
public abstract record CoreEvent;

public sealed record SourcesSpliced(IReadOnlyList<SpliceOp> Ops, IReadOnlyList<SourceItem> Items) : CoreEvent;

public sealed record SourcesChanged(int Index, SourceItem Item) : CoreEvent;

public sealed record ChildrenSpliced(ulong Source, IReadOnlyList<SpliceOp> Ops, IReadOnlyList<FileItem> Items) : CoreEvent;

public sealed record SnapshotSource(SourceItem Source, IReadOnlyList<FileItem> Children);

public sealed record SelectorSnapshot(SortState Sort, IReadOnlyList<SnapshotSource> Sources);

public sealed record SelectorResult(SelectorMode Mode, IReadOnlyList<string> Items);

public sealed record AddPathsResult(int Added, int Duplicates, int Rejected);

/// <summary>内核选项。</summary>
public sealed record CoreOptions
{
    public SelectorMode Mode { get; init; } = SelectorMode.Files;

    /// <summary>支持的扩展名（带不带点、大小写均可）；空 = 不限制。</summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary>同时扫描的文件夹数，1–32；0 表示默认值 2。</summary>
    public int MaxScanThreads { get; init; } = 2;

    internal string ToJson() => JsonSerializer.Serialize(
        new { mode = Mode, extensions = Extensions, max_scan_threads = MaxScanThreads },
        Protocol.Json);
}

/// <summary>内核 JSON 契约（版本 1）的序列化与解析。</summary>
internal static class Protocol
{
    /// <summary>契约要求的 ABI 版本。</summary>
    public const uint AbiVersion = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string AddPaths(IEnumerable<string> paths, SourceKind kind) =>
        JsonSerializer.Serialize(new { cmd = "add_paths", paths, kind }, Json);

    public static string Remove(IEnumerable<ulong> ids) => JsonSerializer.Serialize(new { cmd = "remove", ids }, Json);

    public static string Exclude(ulong source, IEnumerable<ulong> ids) =>
        JsonSerializer.Serialize(new { cmd = "exclude", source, ids }, Json);

    public static string Include(ulong source, IEnumerable<ulong> ids) =>
        JsonSerializer.Serialize(new { cmd = "include", source, ids }, Json);

    public static string Rescan(IEnumerable<ulong> ids) => JsonSerializer.Serialize(new { cmd = "rescan", ids }, Json);

    public static string SetSort(SortKey key, bool descending) =>
        JsonSerializer.Serialize(new { cmd = "set_sort", key, descending }, Json);

    public static string SetExtensions(IEnumerable<string> extensions) =>
        JsonSerializer.Serialize(new { cmd = "set_extensions", extensions }, Json);

    public static string SetMaxScanThreads(int value) =>
        JsonSerializer.Serialize(new { cmd = "set_max_scan_threads", value }, Json);

    public const string GetResult = "{\"cmd\":\"get_result\"}";

    public const string Snapshot = "{\"cmd\":\"snapshot\"}";

    /// <summary>解析命令响应：成功返回 data 节点，失败抛出 <see cref="CoreException"/>。</summary>
    public static JsonElement Unwrap(string response)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement root = document.RootElement;
        if (root.GetProperty("ok").GetBoolean())
        {
            return root.GetProperty("data").Clone();
        }

        JsonElement error = root.GetProperty("error");
        throw new CoreException(error.GetProperty("code").GetString() ?? "unknown", error.GetProperty("message").GetString() ?? string.Empty);
    }

    public static IReadOnlyList<CoreEvent> ParseEvents(string response)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement events = document.RootElement.GetProperty("events");
        var result = new List<CoreEvent>(events.GetArrayLength());
        foreach (JsonElement element in events.EnumerateArray())
        {
            result.Add(ParseEvent(element));
        }

        return result;
    }

    private static CoreEvent ParseEvent(JsonElement element)
    {
        switch (element.GetProperty("type").GetString())
        {
            case "sources_spliced":
                return new SourcesSpliced(ParseOps(element.GetProperty("ops")), element.GetProperty("items").EnumerateArray().Select(ParseSource).ToList());
            case "sources_changed":
                return new SourcesChanged(element.GetProperty("index").GetInt32(), ParseSource(element.GetProperty("item")));
            case "children_spliced":
                return new ChildrenSpliced(
                    element.GetProperty("source").GetUInt64(),
                    ParseOps(element.GetProperty("ops")),
                    element.GetProperty("items").EnumerateArray().Select(ParseFile).ToList());
            default:
                throw new CoreException("unknown_event", $"未知事件类型：{element.GetRawText()}");
        }
    }

    private static List<SpliceOp> ParseOps(JsonElement ops) =>
        ops.EnumerateArray().Select(op => new SpliceOp(op.GetProperty("index").GetInt32(), op.GetProperty("remove").GetInt32(), op.GetProperty("insert").GetInt32())).ToList();

    internal static SourceItem ParseSource(JsonElement element) => new(
        element.GetProperty("id").GetUInt64(),
        element.GetProperty("kind").ToEnum<SourceKind>(),
        element.GetProperty("name").GetString() ?? string.Empty,
        element.GetProperty("path").GetString() ?? string.Empty,
        element.TryGetProperty("ext", out JsonElement ext) && ext.ValueKind == JsonValueKind.String ? ext.GetString() : null,
        element.GetProperty("category").ToEnum<FileCategory>(),
        element.GetProperty("status").ToEnum<SourceStatus>(),
        element.TryGetProperty("detail", out JsonElement detail) && detail.ValueKind == JsonValueKind.String ? detail.ToEnum<UnsupportedDetail>() : null);

    internal static FileItem ParseFile(JsonElement element) => new(
        element.GetProperty("id").GetUInt64(),
        element.GetProperty("name").GetString() ?? string.Empty,
        element.GetProperty("path").GetString() ?? string.Empty,
        element.TryGetProperty("ext", out JsonElement ext) && ext.ValueKind == JsonValueKind.String ? ext.GetString() : null,
        element.GetProperty("category").ToEnum<FileCategory>(),
        element.GetProperty("excluded").GetBoolean(),
        !element.TryGetProperty("added", out JsonElement added) || added.ValueKind == JsonValueKind.True);

    public static AddPathsResult ParseAddPaths(JsonElement data) => new(
        data.GetProperty("added").GetInt32(), data.GetProperty("duplicates").GetInt32(), data.GetProperty("rejected").GetInt32());

    public static SelectorResult ParseResult(JsonElement data) => new(
        data.GetProperty("mode").ToEnum<SelectorMode>(),
        data.GetProperty("items").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList());

    public static SelectorSnapshot ParseSnapshot(JsonElement data)
    {
        JsonElement sort = data.GetProperty("sort");
        var state = new SortState(sort.GetProperty("key").ToEnum<SortKey>(), sort.GetProperty("descending").GetBoolean());
        var sources = data.GetProperty("sources").EnumerateArray().Select(source => new SnapshotSource(
            ParseSource(source),
            source.TryGetProperty("children", out JsonElement children) ? children.EnumerateArray().Select(ParseFile).ToList() : [])).ToList();
        return new SelectorSnapshot(state, sources);
    }

    private static T ToEnum<T>(this JsonElement element) where T : struct, Enum
    {
        // 内核用 serde rename_all="snake_case" 序列化（如 NoMatch → "no_match"），
        // 而 Enum.Parse(ignoreCase) 只忽略大小写、不忽略下划线，直接解析会抛
        // ArgumentException 并在轮询线程杀死进程。这里归一化后再解析。
        string value = (element.GetString() ?? string.Empty).Replace("_", string.Empty);
        return Enum.Parse<T>(value, ignoreCase: true);
    }
}

/// <summary>内核返回的错误。</summary>
public sealed class CoreException(string code, string message) : InvalidOperationException($"[{code}] {message}")
{
    public string Code { get; } = code;
}
