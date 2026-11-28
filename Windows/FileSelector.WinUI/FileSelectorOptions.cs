using System.Text.Json;

namespace FileSelector.WinUI;

/// <summary>选择器模式。</summary>
public enum FileSelectorMode
{
    /// <summary>输出文件清单：可混合选择文件夹与文件。</summary>
    Files,

    /// <summary>输出文件夹清单：只允许选择文件夹。</summary>
    Folders,
}

/// <summary><see cref="FileSelectorControl"/> 的初始化选项。</summary>
public sealed class FileSelectorOptions
{
    public FileSelectorMode Mode { get; init; } = FileSelectorMode.Files;

    /// <summary>应用支持的扩展名（带不带点、大小写均可）。空 = 不限制；文件夹模式下为空则不扫描。</summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary>同时扫描的文件夹数（1–32）。0 = 默认 2。</summary>
    public int MaxScanThreads { get; init; }

    internal FileSelector.Core.CoreOptions ToCore() => new()
    {
        Mode = Mode == FileSelectorMode.Files ? FileSelector.Core.SelectorMode.Files : FileSelector.Core.SelectorMode.Folders,
        Extensions = Extensions,
        MaxScanThreads = MaxScanThreads,
    };
}
