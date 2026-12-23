using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using AvaloniaSpi.ViewModels;

namespace AvaloniaSpi.Views;

public partial class MainWindow : Window
{
    private ProjectionWindow? _projectionWindow;
    private ProjectionViewModel? _projectionViewModel;
    private ProtocolDocWindow? _protocolDocWindow;
    private bool _placedOnPrimary;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (DataContext is MainViewModel vm)
        {
            vm.PickFolderInteraction = PickFolderAsync;
            vm.ConfirmDialogInteraction = (title, message, confirmText, isDanger) =>
                ConfirmDialog.ShowAsync(this, title, message, confirmText, isDanger);
            vm.WarningDialogInteraction = (title, message) =>
                ConfirmDialog.ShowWarningAsync(this, title, message);
            vm.OpenProtocolDocInteraction = ShowOrResetProtocolDocWindow;
            vm.EnsureProjectionScreenOpenInteraction = EnsureProjectionWindowOnSecondaryScreen;
            vm.CloseProjectionScreenInteraction = CloseProjectionWindow;
            vm.RefreshScreensInteraction = UpdateScreenDiagnostics;
            UpdateScreenDiagnostics();
        }
    }

    private void OnStep3ControlLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            _ = vm.CommitAndCheckControlSettingsAsync(forcePopup: false);
        }
    }

    private void ShowOrResetProtocolDocWindow()
    {
        if (_protocolDocWindow is not null)
        {
            // 再次打开/激活时自动恢复默认文档文本
            _protocolDocWindow.ResetToDefault();
            _protocolDocWindow.Activate();
            return;
        }

        var win = new ProtocolDocWindow();
        win.Closed += (_, _) => _protocolDocWindow = null;
        _protocolDocWindow = win;
        win.Show(this);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (!_placedOnPrimary)
        {
            _placedOnPrimary = true;
            PlaceOnPrimaryScreen();
        }

        UpdateScreenDiagnostics();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_protocolDocWindow is not null)
        {
            _protocolDocWindow.Close();
            _protocolDocWindow = null;
        }

        CloseProjectionWindow();

        if (DataContext is MainViewModel vm)
        {
            vm.Dispose();
        }

        base.OnClosed(e);
    }

    private void PlaceOnPrimaryScreen()
    {
        var primary = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (primary is null)
        {
            return;
        }

        var workArea = primary.WorkingArea;
        var scaling = primary.Scaling <= 0 ? 1.0 : primary.Scaling;
        int winPxWidth = (int)((Width > 0 ? Width : 1240) * scaling);
        int winPxHeight = (int)((Height > 0 ? Height : 820) * scaling);

        int x = workArea.X + Math.Max(0, (workArea.Width - winPxWidth) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - winPxHeight) / 2);
        Position = new PixelPoint(x, y);
    }

    private Screen? FindSecondaryScreen()
    {
        return Screens.All.FirstOrDefault(s => !s.IsPrimary);
    }

    private void UpdateScreenDiagnostics()
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var allScreens = Screens.All;
        if (allScreens.Count == 0)
        {
            vm.DisplayStatusText = "显示器状态：等待窗口系统返回屏幕拓扑...";
            return;
        }

        var primary = Screens.Primary ?? allScreens[0];
        var secondary = FindSecondaryScreen();

        if (secondary is not null)
        {
            vm.DisplayStatusText =
                $"已识别 {allScreens.Count} 台显示器 · 主屏: {FormatScreen(primary)} · 副屏(界面B): {FormatScreen(secondary)}";
        }
        else
        {
            vm.DisplayStatusText =
                $"仅识别到 1 台主屏 ({FormatScreen(primary)}) — 单屏调试时界面 B 将全屏覆盖主屏（按 Esc 退出/暂停）";
        }
    }

    private static string FormatScreen(Screen screen)
    {
        var name = string.IsNullOrWhiteSpace(screen.DisplayName) ? "Display" : screen.DisplayName;
        return $"{name} ({screen.Bounds.Width}×{screen.Bounds.Height})";
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        if (!StorageProvider.CanPickFolder)
        {
            return null;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        var selected = folders.FirstOrDefault();
        return selected?.TryGetLocalPath();
    }

    private ProjectionViewModel? EnsureProjectionWindowOnSecondaryScreen()
    {
        if (_projectionWindow is not null && _projectionViewModel is not null)
        {
            return _projectionViewModel;
        }

        UpdateScreenDiagnostics();

        var targetScreen = FindSecondaryScreen() ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (targetScreen is null)
        {
            return null;
        }

        _projectionViewModel = new ProjectionViewModel();
        _projectionViewModel.StopRequested += OnProjectionEscapeRequested;

        _projectionWindow = new ProjectionWindow
        {
            DataContext = _projectionViewModel
        };
        _projectionWindow.Closed += OnProjectionWindowClosed;
        _projectionWindow.ShowFullScreenOn(targetScreen);

        if (!targetScreen.IsPrimary)
        {
            Activate();
        }

        return _projectionViewModel;
    }

    private void OnProjectionEscapeRequested()
    {
        if (DataContext is MainViewModel vm)
        {
            vm.HandleProjectionScreenEscape();
        }
        else
        {
            CloseProjectionWindow();
        }
    }

    private void OnProjectionWindowClosed(object? sender, EventArgs e)
    {
        if (_projectionWindow is not null)
        {
            _projectionWindow.Closed -= OnProjectionWindowClosed;
            _projectionWindow = null;
        }

        if (_projectionViewModel is not null)
        {
            _projectionViewModel.StopRequested -= OnProjectionEscapeRequested;
            _projectionViewModel.Dispose();
            _projectionViewModel = null;
        }

        if (DataContext is MainViewModel vm)
        {
            if (vm.IsExperimentRunning)
            {
                vm.PauseExperiment();
            }
            else if (vm.IsSingleProjectionActive)
            {
                vm.IsSingleProjectionActive = false;
            }
        }
    }

    private void CloseProjectionWindow()
    {
        var win = _projectionWindow;
        _projectionWindow = null;

        if (win is not null)
        {
            win.Closed -= OnProjectionWindowClosed;
            win.Close();
        }

        if (_projectionViewModel is not null)
        {
            _projectionViewModel.StopRequested -= OnProjectionEscapeRequested;
            _projectionViewModel.Dispose();
            _projectionViewModel = null;
        }
    }
}
