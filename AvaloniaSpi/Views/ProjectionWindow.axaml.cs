using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaSpi.ViewModels;

namespace AvaloniaSpi.Views;

public partial class ProjectionWindow : Window
{
    public ProjectionWindow()
    {
        InitializeComponent();
        Cursor = new Cursor(StandardCursorType.None);
    }

    /// <summary>
    /// 将界面 B 固定定位到目标显示器（副屏）并进入全屏模式。
    /// </summary>
    public void ShowFullScreenOn(Screen targetScreen)
    {
        var bounds = targetScreen.Bounds;
        var scaling = targetScreen.Scaling <= 0 ? 1.0 : targetScreen.Scaling;

        WindowState = WindowState.Normal;
        Position = bounds.Position;
        Width = bounds.Width / scaling;
        Height = bounds.Height / scaling;

        Show();

        // 先在目标显示器坐标显示窗口，再切换为原生 FullScreen，避免 Linux/Windows 窗口管理器将其拉回主屏
        Dispatcher.UIThread.Post(() =>
        {
            Position = bounds.Position;
            WindowState = WindowState.FullScreen;
        }, DispatcherPriority.Loaded);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // 按 Esc 键可随时退出全屏采样（尤其方便单屏调试时返回仪表盘）
        if (e.Key == Key.Escape && DataContext is ProjectionViewModel vm)
        {
            e.Handled = true;
            vm.RequestStop();
        }
    }
}
