using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace FileSelector.Demo;

public sealed partial class MainWindow : Window
{
    // 窗口尺寸换算用物理像素：XamlRoot.RasterizationScale 在构造函数里为 null，故用 GetDpiForWindow。
    // 这是 shell 层 Win32 互操作，与 FileSelector.Core 的原生绑定无关。
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    public MainWindow()
    {
        Title = "Z-File-Selector";
        InitializeComponent();

        // 隐藏系统默认灰标题栏，用 WinUI TitleBar 控件替代并注册为拖拽区。
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 内容尺寸（DIP）：模式切换 + 表格 + 结果清单的单用途工具。
        const double widthDip = 960;
        const double heightDip = 680;
        IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        double scale = GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(widthDip * scale), (int)(heightDip * scale)));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
        }
    }
}
