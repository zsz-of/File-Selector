using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using FileSelector.Core;
using FileSelector.WinUI;

namespace FileSelector.Demo;

/// <summary>
/// 演示页：宿主侧只需一个输入框（扩展名）+ 一个选择器控件 + 一个「获取清单」按钮。
/// 切换模式会重建选择器会话（模式是会话属性，不能在运行中切换）。
/// </summary>
public sealed partial class MainPage : Page
{
    private static readonly char[] Separators = [',', '，', ';', '；'];

    private FileSelectorControl? _selector;

    public MainPage()
    {
        InitializeComponent();
        ModeSwitch.SelectionChanged += (_, _) => RebuildSelector();
        ThreadBox.ValueChanged += (_, _) =>
        {
            if (ThreadBox.Value is double threads)
            {
                _selector?.SetMaxScanThreads((int)Math.Clamp(threads, 1, 32));
            }
        };
        ExtensionBox.LostFocus += (_, _) => ApplyExtensions();
        ExtensionBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                ApplyExtensions();
                ExtensionBox.Focus(Microsoft.UI.Xaml.FocusState.Pointer);
            }
        };
        RebuildSelector();
    }

    /// <summary>按「, ， ; ；」拆分扩展名。</summary>
    private static List<string> ParseExtensions(string text) =>
        [.. text.Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

    private void RebuildSelector()
    {
        // SelectorBar 用 SelectedItem 判断模式（无 SelectedIndex）；与 RadioButtons 的 0/1 语义等价。
        FileSelectorMode mode = ReferenceEquals(ModeSwitch.SelectedItem, FoldersModeItem)
            ? FileSelectorMode.Folders
            : FileSelectorMode.Files;
        _selector?.Dispose();
        _selector = new FileSelectorControl();
        _selector.Initialize(new FileSelectorOptions
        {
            Mode = mode,
            Extensions = ParseExtensions(ExtensionBox.Text),
            MaxScanThreads = ThreadBox.Value is double threads ? (int)Math.Clamp(threads, 1, 32) : 2,
        });
        SelectorHost.Children.Clear();
        SelectorHost.Children.Add(_selector);
        ResultBox.Text = string.Empty;

        // 选择器只在应用注册了取清单回调后才返回清单（未注册时 GetResult 抛异常）。
        _selector.ResultRequested += OnResultRequested;
        _selector.OpenResultGate();
        _selector.Faulted += ex => App.LogCrash("Selector", ex);
    }

    /// <summary>应用侧回调：收到选择器的取清单请求后，自行决定返回什么。</summary>
    private SelectorResult OnResultRequested(SelectorResultRequest request)
    {
        SelectorResult all = _selector!.BuildResult();
        // 文件夹模式直接交付文件夹路径，扩展名不参与过滤（文件夹没有扩展名）。
        if (request.Extensions.Count == 0 || request.Mode == FileSelectorMode.Folders)
        {
            return all;
        }

        var wanted = new HashSet<string>(request.Extensions.Select(e => "." + e.TrimStart('.').ToLowerInvariant()));
        List<string> filtered = [.. all.Items.Where(p => wanted.Contains(System.IO.Path.GetExtension(p).ToLowerInvariant()))];
        return all with { Items = filtered };
    }

    private void ApplyExtensions()
    {
        _selector?.SetExtensions(ParseExtensions(ExtensionBox.Text));
    }

    private void GetResult_Click(object sender, RoutedEventArgs e)
    {
        SelectorResult result = _selector?.GetResult() ?? throw new InvalidOperationException("选择器未初始化");
        // 显式用 List<string> 重载：IEnumerable<string> 会被解析到 params object[]，输出类型名而不是列表。
        ResultBox.Text = string.Join(Environment.NewLine + "  ", new List<string>(result.Items).Prepend($"共 {result.Items.Count} 项："));
    }
}
