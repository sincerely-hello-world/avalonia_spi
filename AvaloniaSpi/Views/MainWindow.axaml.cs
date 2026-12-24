using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using AvaloniaSpi.ViewModels;

namespace AvaloniaSpi.Views;

public partial class MainWindow : Window
{
    private ProjectionWindow? _projectionWindow;
    private ProjectionViewModel? _projectionViewModel;
    private ProtocolDocWindow? _protocolDocWindow;
    private bool _placedOnPrimary;
    private bool _isDraggingProjectionRegion;
    private Point _dragStartCanvasPoint;
    private int _dragStartOffsetX;
    private int _dragStartOffsetY;

    public MainWindow()
    {
        InitializeComponent();
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    private bool ResolveCurrentIsDarkTheme()
    {
        var variant = ActualThemeVariant;
        if (variant == ThemeVariant.Default && Application.Current is { } app)
        {
            variant = app.ActualThemeVariant;
            if (variant == ThemeVariant.Default)
            {
                var platformVariant = app.PlatformSettings?.GetColorValues().ThemeVariant;
                return platformVariant == PlatformThemeVariant.Dark;
            }
        }
        return variant == ThemeVariant.Dark;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SyncInitialTheme(ResolveCurrentIsDarkTheme());
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (DataContext is MainViewModel vm)
        {
            vm.PickFolderInteraction = PickFolderAsync;
            vm.PickFileInteraction = PickFileAsync;
            vm.PickSaveFileInteraction = PickSaveFileAsync;
            vm.ConfirmDialogInteraction = (title, message, confirmText, isDanger) =>
                ConfirmDialog.ShowAsync(this, title, message, confirmText, isDanger);
            vm.WarningDialogInteraction = (title, message) =>
                ConfirmDialog.ShowWarningAsync(this, title, message);
            vm.OpenProtocolDocInteraction = ShowOrResetProtocolDocWindow;
            vm.EnsureProjectionScreenOpenInteraction = EnsureProjectionWindowOnSecondaryScreen;
            vm.CloseProjectionScreenInteraction = CloseProjectionWindow;
            vm.RefreshScreensInteraction = UpdateScreenDiagnostics;
            vm.SyncProjectionLayoutInteraction = SyncProjectionLayout;
            vm.SyncInitialTheme(ResolveCurrentIsDarkTheme());
            vm.ApplyThemeInteraction = isDark =>
            {
                if (Application.Current is { } app)
                {
                    app.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
                }
            };
            UpdateScreenDiagnostics();
        }
    }

    private void OnTimingControlLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            _ = vm.CommitAndCheckControlSettingsAsync(forcePopup: false);
        }
    }

    private void OnProjectionRegionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainViewModel vm ||
            !vm.EnablePreviewDragAdjust ||
            !vm.CanEditParametersAndIdle)
        {
            return;
        }

        if (!e.GetCurrentPoint(ProjectionPreviewCanvas).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragStartCanvasPoint = e.GetPosition(ProjectionPreviewCanvas);
        _dragStartOffsetX = vm.ProjectionRegionOffsetX;
        _dragStartOffsetY = vm.ProjectionRegionOffsetY;
        _isDraggingProjectionRegion = true;
        e.Pointer.Capture(ProjectionRegionDragTarget);
        e.Handled = true;
    }

    private void OnProjectionRegionPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingProjectionRegion)
        {
            return;
        }

        if (DataContext is not MainViewModel vm ||
            !vm.EnablePreviewDragAdjust ||
            !vm.CanEditParametersAndIdle)
        {
            _isDraggingProjectionRegion = false;
            return;
        }

        var pos = e.GetPosition(ProjectionPreviewCanvas);
        int nextX = _dragStartOffsetX + (int)Math.Round(pos.X - _dragStartCanvasPoint.X);
        int nextY = _dragStartOffsetY + (int)Math.Round(pos.Y - _dragStartCanvasPoint.Y);
        vm.SetProjectionRegionOffsetFromDrag(nextX, nextY);
        e.Handled = true;
    }

    private void OnProjectionRegionPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingProjectionRegion)
        {
            return;
        }

        _isDraggingProjectionRegion = false;
        if (e.Pointer.Captured == ProjectionRegionDragTarget)
        {
            e.Pointer.Capture(null);
        }
        e.Handled = true;
    }

    private void OnProjectionRegionPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isDraggingProjectionRegion = false;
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

        if (DataContext is MainViewModel vm)
        {
            vm.SyncInitialTheme(ResolveCurrentIsDarkTheme());
        }

        UpdateScreenDiagnostics();
    }

    protected override void OnClosed(EventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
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
        var targetScreen = secondary ?? primary;

        vm.UpdateTargetScreenSize(targetScreen.Bounds.Width, targetScreen.Bounds.Height);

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

    private async Task<string?> PickFileAsync(string title, string[] extensions)
    {
        if (!StorageProvider.CanOpen)
        {
            return null;
        }

        var patterns = extensions.Select(ext => ext.StartsWith("*.", StringComparison.Ordinal) ? ext : $"*.{ext.TrimStart('.')}").ToArray();
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(title) { Patterns = patterns },
                FilePickerFileTypes.All
            ]
        });

        var selected = files.FirstOrDefault();
        return selected?.TryGetLocalPath();
    }

    private async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string[] extensions)
    {
        if (!StorageProvider.CanSave)
        {
            return null;
        }

        var patterns = extensions.Select(ext => ext.StartsWith("*.", StringComparison.Ordinal) ? ext : $"*.{ext.TrimStart('.')}").ToArray();
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "yaml",
            FileTypeChoices =
            [
                new FilePickerFileType(title) { Patterns = patterns },
                FilePickerFileTypes.All
            ]
        });

        return file?.TryGetLocalPath();
    }

    private void SyncProjectionLayout(
        double screenWidth,
        double screenHeight,
        double regionWidth,
        double regionHeight,
        double offsetX,
        double offsetY,
        Color backgroundColor)
    {
        _projectionViewModel?.ApplyProjectionLayout(
            screenWidth,
            screenHeight,
            regionWidth,
            regionHeight,
            offsetX,
            offsetY,
            backgroundColor);
    }

    private ProjectionViewModel? EnsureProjectionWindowOnSecondaryScreen()
    {
        if (_projectionWindow is not null && _projectionViewModel is not null)
        {
            if (DataContext is MainViewModel existingVm)
            {
                existingVm.ApplyProjectionLayoutTo(_projectionViewModel);
                existingVm.IsProjectionScreenOpen = true;
            }
            return _projectionViewModel;
        }

        UpdateScreenDiagnostics();

        var targetScreen = FindSecondaryScreen() ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (targetScreen is null)
        {
            return null;
        }

        _projectionViewModel = new ProjectionViewModel();
        if (DataContext is MainViewModel vm)
        {
            vm.ApplyProjectionLayoutTo(_projectionViewModel);
        }
        _projectionViewModel.StopRequested += OnProjectionEscapeRequested;

        _projectionWindow = new ProjectionWindow
        {
            DataContext = _projectionViewModel
        };
        _projectionWindow.Closed += OnProjectionWindowClosed;
        _projectionWindow.ShowFullScreenOn(targetScreen);

        if (DataContext is MainViewModel openedVm)
        {
            openedVm.IsProjectionScreenOpen = true;
        }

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
            vm.IsProjectionScreenOpen = false;
            if (vm.IsExperimentRunning)
            {
                vm.PauseExperiment();
            }
            else if (vm.IsSingleProjectionActive)
            {
                vm.IsSingleProjectionActive = false;
            }
            else if (vm.IsProjectionSetupTestActive)
            {
                vm.IsProjectionSetupTestActive = false;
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

        if (DataContext is MainViewModel vm)
        {
            vm.IsProjectionScreenOpen = false;
        }
    }
}
