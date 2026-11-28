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
            // 固定写到 %TEMP%\fs-crash.log；标记 Handed=true 只为记录，之后仍让进程退出便于复现。
            string log = Path.Combine(Path.GetTempPath(), "fs-crash.log");
            try
            {
                File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss.fff}] Message={e.Message}{Environment.NewLine}{e.Exception}{Environment.NewLine}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }

            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => LogCrash("Task", e.Exception);
    }

    internal static void LogCrash(string source, Exception? exception)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "fs-crash.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] ({source}) {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
