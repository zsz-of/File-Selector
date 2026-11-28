using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace FileSelector.Demo;

/// <summary>演示应用：两种模式 + 自定义扩展名 + 扫描线程数。宿主接入方式与这里完全一致。</summary>
public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            string? log = Environment.GetEnvironmentVariable("FILESELECTOR_CRASH_LOG");
            if (!string.IsNullOrEmpty(log))
            {
                File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {e.Exception}{Environment.NewLine}{e.Message}{Environment.NewLine}");
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
