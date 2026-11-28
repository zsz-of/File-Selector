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
        FileSelectorMode mode = ModeSwitch.SelectedIndex == 1 ? FileSelectorMode.Folders : FileSelectorMode.Files;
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
    }

    private void ApplyExtensions()
    {
        _selector?.SetExtensions(ParseExtensions(ExtensionBox.Text));
    }

    private void GetResult_Click(object sender, RoutedEventArgs e)
    {
        SelectorResult result = _selector?.GetResult() ?? throw new InvalidOperationException("选择器未初始化");
        ResultBox.Text = string.Join(Environment.NewLine + "  ", $"共 {result.Items.Count} 项：", result.Items);
    }
}
