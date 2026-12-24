using System;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

public enum ExperimentRunState
{
    Idle,
    Running,
    Paused
}

public enum DashboardPage
{
    PatternGeneration = 0,
    SerialMcu = 1,
    ProjectionAndPatternSetup = 2,
    TimingControl = 3,
    SamplingTest = 4,
    ConfigCheck = 5,
    FormalExperiment = 6,
    SimulationComparison = 7
}

/// <summary>
/// 界面 A（主显示器操控仪表盘）完整视图模型（按侧栏功能模块拆分为多个 partial 文件）。
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly ModbusSerialService _modbusService = new();
    private readonly DispatcherTimer _serialMcuRefreshTimer;
    private readonly DispatcherTimer _samplingTestUiTimer;
    private readonly DispatcherTimer _formalExperimentUiTimer;

    // =========================================================================
    // 主题切换状态
    // =========================================================================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(ThemeToggleToolTip))]
    public partial bool IsDarkTheme { get; set; }

    public string ThemeToggleButtonText => IsDarkTheme ? "亮色" : "暗色";

    public string ThemeToggleToolTip => IsDarkTheme
        ? "当前：暗色主题 · 点击切换至亮色主题"
        : "当前：亮色主题 · 点击切换至暗色主题";

    public void SyncInitialTheme(bool isDark)
    {
        IsDarkTheme = isDark;
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        ApplyThemeInteraction?.Invoke(IsDarkTheme);
    }

    // =========================================================================
    // 导航与 SplitView 侧栏状态
    // =========================================================================
    [ObservableProperty]
    public partial bool IsNavPaneOpen { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPage1Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage2Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage3Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage4Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage5Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage6Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage7Selected))]
    [NotifyPropertyChangedFor(nameof(IsPage8Selected))]
    [NotifyPropertyChangedFor(nameof(CurrentPageTitle))]
    [NotifyPropertyChangedFor(nameof(CurrentPageSubtitle))]
    public partial DashboardPage SelectedPage { get; set; } = DashboardPage.PatternGeneration;

    public bool IsPage1Selected => SelectedPage == DashboardPage.PatternGeneration;
    public bool IsPage2Selected => SelectedPage == DashboardPage.SerialMcu;
    public bool IsPage3Selected => SelectedPage == DashboardPage.ProjectionAndPatternSetup;
    public bool IsPage4Selected => SelectedPage == DashboardPage.TimingControl;
    public bool IsPage5Selected => SelectedPage == DashboardPage.SamplingTest;
    public bool IsPage6Selected => SelectedPage == DashboardPage.ConfigCheck;
    public bool IsPage7Selected => SelectedPage == DashboardPage.FormalExperiment;
    public bool IsPage8Selected => SelectedPage == DashboardPage.SimulationComparison;

    public string CurrentPageTitle => SelectedPage switch
    {
        DashboardPage.PatternGeneration => "1. 投影图案生成",
        DashboardPage.SerialMcu => "2. ADC串口数据设置",
        DashboardPage.ProjectionAndPatternSetup => "3. 投影加载与区域设置",
        DashboardPage.TimingControl => "4. 投影切换控制设置",
        DashboardPage.SamplingTest => "5. 投影与采样测试",
        DashboardPage.ConfigCheck => "6. 实验前配置检查 (全局 YAML)",
        DashboardPage.FormalExperiment => "7. 正式实验采样控制",
        DashboardPage.SimulationComparison => "8. 模拟采样与重建对比",
        _ => "SPI 采样操控仪表盘"
    };

    public string CurrentPageSubtitle => SelectedPage switch
    {
        DashboardPage.PatternGeneration => "基于 Hadamard-Walsh（固定 100% 全量、1× 像素块）批量生成投影图案，支持低优先级分页预览",
        DashboardPage.SerialMcu => "Modbus RTU 主站联调：配置串口与从站地址，支持 0x06 写 ADS1115 速率、0x41 单次触发采 N 次返回 32-bit 均值及 HEX 抓包",
        DashboardPage.ProjectionAndPatternSetup => "选择/加载图案文件夹并点击缩略图实时预览，同时调整等比缩放尺寸、位置偏移与界面 B 背景颜色（可投射至副屏校准）",
        DashboardPage.TimingControl => "配置每帧采样次数 N、投影稳定等待时间、动态超时余量、重试、CSV 批量落盘阈值与全黑背景扣除",
        DashboardPage.SamplingTest => "分页 6 图点击单次投影（稳定等待后发 0x41 采集一次均值）与 M 次后台批量 CSV 测试",
        DashboardPage.ConfigCheck => "汇总面板 3、4、7 设置为全局 YAML 配置，启动正式实验前集中核查各项参数并支持导入/导出/保存",
        DashboardPage.FormalExperiment => "配置数据保存目录，启停正式采样实验，并在低优先级后台实时预览逆 Walsh 渐进 / 均值叠加重建图像",
        DashboardPage.SimulationComparison => "以理想虚拟目标执行渐进式逆 Walsh / 均值叠加模拟采样与重建演示，支持噪声与直流偏置调节及算法核对",
        _ => string.Empty
    };

    public string NavStep2Summary => IsSerialOpen
        ? $"{SelectedPort} · {SelectedBaudRate} · #{ModbusSlaveId}"
        : "未连接";

    public string NavStep3Summary => IsProjectionSetupTestActive
        ? "副屏校准投射中"
        : (DetectedPatternCount > 0
            ? $"{DetectedPatternCount}张 · {ProjectionRegionWidth}×{ProjectionRegionHeight}"
            : $"样板 · {ProjectionRegionWidth}×{ProjectionRegionHeight}");

    public string NavStep4Summary => IsControlSettingsSafe
        ? $"N={SamplesPerFrame} · 稳定 {SettleDelayMs:0.##}ms"
        : "参数越界已锁定";

    public string NavStep5Summary => IsMTestRunning
        ? "M 次测试运行中"
        : (IsSingleProjectionActive ? "单次投影开启中" : (IsSafetyLocked ? "受安全锁限制" : "测试待机"));

    partial void OnSelectedPageChanged(DashboardPage value)
    {
        UpdatePageScopedTimers();
    }

    [RelayCommand]
    private void ToggleNavPane() => IsNavPaneOpen = !IsNavPaneOpen;

    [RelayCommand]
    private void SelectPage1() => SelectedPage = DashboardPage.PatternGeneration;

    [RelayCommand]
    private void SelectPage2() => SelectedPage = DashboardPage.SerialMcu;

    [RelayCommand]
    private void SelectPage3() => SelectedPage = DashboardPage.ProjectionAndPatternSetup;

    [RelayCommand]
    private void SelectPage4() => SelectedPage = DashboardPage.TimingControl;

    [RelayCommand]
    private void SelectPage5() => SelectedPage = DashboardPage.SamplingTest;

    [RelayCommand]
    private void SelectPage6() => SelectedPage = DashboardPage.ConfigCheck;

    [RelayCommand]
    private void SelectPage7() => SelectedPage = DashboardPage.FormalExperiment;

    [RelayCommand]
    private void SelectPage8() => SelectedPage = DashboardPage.SimulationComparison;

    // =========================================================================
    // 底部常驻引导栏与显示器状态
    // =========================================================================
    [ObservableProperty]
    public partial string SetupChecklistText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SetupGuideMessage { get; set; } =
        "初始化引导：请按步骤完成 ① 生成投影图案 -> ② ADC串口数据设置 (115200, 250 SPS) -> ③ 投影加载与区域设置 -> ④ 投影切换控制 (N=3/75ms) -> ⑤ 测试 -> ⑥ 配置检查 (YAML) -> ⑦ 正式实验。";

    [ObservableProperty]
    public partial string DisplayStatusText { get; set; } = "正在检测显示器...";

    // =========================================================================
    // 视图交互钩子（由 MainWindow 注入）
    // =========================================================================
    public Func<string, Task<string?>>? PickFolderInteraction { get; set; }
    public Func<string, string[], Task<string?>>? PickFileInteraction { get; set; }
    public Func<string, string, string[], Task<string?>>? PickSaveFileInteraction { get; set; }
    public Func<string, string, string, bool, Task<bool>>? ConfirmDialogInteraction { get; set; }
    public Func<string, string, Task>? WarningDialogInteraction { get; set; }
    public Action? OpenProtocolDocInteraction { get; set; }
    public Func<ProjectionViewModel?>? EnsureProjectionScreenOpenInteraction { get; set; }
    public Action? CloseProjectionScreenInteraction { get; set; }
    public Action? RefreshScreensInteraction { get; set; }
    public Action<double, double, double, double, double, double, Color>? SyncProjectionLayoutInteraction { get; set; }
    public Action<bool>? ApplyThemeInteraction { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseSingleProjectionCommand))]
    public partial bool IsProjectionScreenOpen { get; set; }

    public SimulationComparisonViewModel SimulationComparison { get; } = new();

    public MainViewModel()
    {
        _modbusService.ErrorOccurred += OnModbusErrorOccurred;

        // 所有 UI 定时刷新均采用页面作用域 + 低优先级 (Background)，切离页面立即停止
        _serialMcuRefreshTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(SerialUiRefreshIntervalMs),
            DispatcherPriority.Background,
            OnSerialMcuRefreshTick);
        _samplingTestUiTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(200),
            DispatcherPriority.Background,
            OnSamplingTestUiTick);
        _formalExperimentUiTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(250),
            DispatcherPriority.Background,
            OnFormalExperimentUiTick);

        RefreshSerialPorts();
        InitializePatternGeneration();
        InitializePatternSetup();
        InitializeOnlineReconstructor();
        InitializeSimulationComparison();
        RefreshProjectionPreviewBitmap();
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSerialStreamModeInfo();
        UpdateSetupChecklist();
        InitializeGlobalConfig();
        AppendExperimentStatus("正式实验控制器已就绪。");
        UpdatePageScopedTimers();
    }

    internal void UpdatePageScopedTimers()
    {
        // 第 1 页：按需懒加载分页预览
        if (SelectedPage == DashboardPage.PatternGeneration)
        {
            EnsureGenPreviewLoadedIfDirty();
        }

        // 第 2 页（ADC串口数据设置）：仅在打开本页时启动低优先级日志快照定时器
        SetSerialMcuPageActive(SelectedPage == DashboardPage.SerialMcu);

        // 第 3 页（投影加载与区域设置）：进入时刷新预设集合下拉列表并按需加载缩略图
        if (SelectedPage == DashboardPage.ProjectionAndPatternSetup)
        {
            RefreshPatternFolderPresets();
            EnsurePatternPreviewLoadedIfDirty();
        }

        // 第 5 页（投影与采样测试）：按需加载 6 张预览图；仅在 M 次测试运行中时启用 200ms 低优先级进度刷新定时器
        if (SelectedPage == DashboardPage.SamplingTest)
        {
            EnsureSingleTestPreviewLoadedIfDirty();
        }
        if (SelectedPage == DashboardPage.SamplingTest && IsMTestRunning)
        {
            if (!_samplingTestUiTimer.IsEnabled)
            {
                _samplingTestUiTimer.Start();
            }
            RefreshSamplingTestPageUi(force: true);
        }
        else
        {
            _samplingTestUiTimer.Stop();
            if (SelectedPage == DashboardPage.SamplingTest)
            {
                RefreshSamplingTestPageUi(force: true);
            }
        }

        // 第 6 页：实验前全局 YAML 配置检查
        if (SelectedPage == DashboardPage.ConfigCheck)
        {
            RefreshConfigCheck();
        }

        // 第 7 页：仅在打开「正式实验采样」且实验运行中时启动
        if (SelectedPage == DashboardPage.FormalExperiment && ExperimentState == ExperimentRunState.Running)
        {
            if (!_formalExperimentUiTimer.IsEnabled)
            {
                _formalExperimentUiTimer.Start();
            }
            RefreshFormalExperimentProgressUi();
        }
        else
        {
            _formalExperimentUiTimer.Stop();
            if (SelectedPage == DashboardPage.FormalExperiment)
            {
                RefreshFormalExperimentProgressUi();
            }
        }
    }

    private void UpdateSetupChecklist()
    {
        string step1 = HasGeneratedPatterns ? $"① 生成({_lastGeneratedFileCount}张)" : "① 生成(待执行)";
        string step2 = IsSerialOpen ? $"② Modbus已连({SelectedBaudRate}, #{ModbusSlaveId})" : "② 串口未开";
        string step3 = DetectedPatternCount > 0 ? $"③ 图案({DetectedPatternCount}张)·{ProjectionRegionWidth}×{ProjectionRegionHeight}" : $"③ 样板·{ProjectionRegionWidth}×{ProjectionRegionHeight}";
        string step4 = IsControlSettingsSafe ? $"④ 参数通过(N={SamplesPerFrame}@{SelectedAdcSps}SPS)" : "④ ✗ 参数越界(已锁)";

        SetupChecklistText = $"{step1}  |  {step2}  |  {step3}  |  {step4}";
    }

    internal void HandleSerialUnexpectedDisconnect(string error)
    {
        if (ExperimentState == ExperimentRunState.Running)
        {
            PauseExperimentInternal($"串口连接异常中断 ({error})，实验已自动暂停保护进度。");
        }
    }

    public void HandleProjectionScreenEscape()
    {
        if (ExperimentState == ExperimentRunState.Running)
        {
            PauseExperimentInternal("检测到在副屏按下 Esc，正式实验已自动暂停保护进度。");
            CloseProjectionScreenInteraction?.Invoke();
            return;
        }

        if (IsMTestRunning)
        {
            StopMTestInternal();
            CloseProjectionScreenInteraction?.Invoke();
            SetupGuideMessage = "已通过副屏 Esc 停止 M 次采样测试。";
            return;
        }

        if (IsSingleProjectionActive)
        {
            CancelSingleShotCapture();
            IsSingleProjectionActive = false;
            CloseProjectionScreenInteraction?.Invoke();
            SingleTestActivePatternHint = "已通过副屏 Esc 关闭投影；点击下方任意预览图可再次投射并单次采集";
            SetupGuideMessage = "已通过副屏 Esc 关闭单次投影测试。";
            return;
        }

        if (IsProjectionSetupTestActive)
        {
            IsProjectionSetupTestActive = false;
            CloseProjectionScreenInteraction?.Invoke();
            SetupGuideMessage = "已通过副屏 Esc 关闭投影区域校准测试。";
            return;
        }

        if (IsProjectionScreenOpen)
        {
            CloseProjectionScreenInteraction?.Invoke();
            SetupGuideMessage = "已通过副屏 Esc 关闭投影窗口。";
        }
    }

    [RelayCommand]
    private void RefreshScreens()
    {
        RefreshScreensInteraction?.Invoke();
    }

    private void InitializeSimulationComparison()
    {
        SimulationComparison.PickFileInteraction = (title, patterns) =>
            PickFileInteraction is null ? Task.FromResult<string?>(null) : PickFileInteraction.Invoke(title, patterns);
        SimulationComparison.GetSaveDirectory = () => CsvOutputDirectory;
        SimulationComparison.GetSyncStep1Params = () => (SelectedOrderN, SelectedPolarityModeOption.Mode);
        SimulationComparison.StatusMessageCallback = msg => SetupGuideMessage = msg;
        SimulationComparison.Initialize();
    }

    private void DisposeSimulationComparison()
    {
        SimulationComparison.Dispose();
    }

    public void Dispose()
    {
        _serialMcuRefreshTimer.Stop();
        _samplingTestUiTimer.Stop();
        _formalExperimentUiTimer.Stop();
        _previewLoadCts?.Cancel();
        _previewLoadCts?.Dispose();
        _safetyPopupDebounceCts?.Cancel();
        _safetyPopupDebounceCts?.Dispose();
        _mTestCts?.Cancel();
        _mTestCts?.Dispose();
        _experimentCts?.Cancel();
        _experimentCts?.Dispose();

        DisposeActiveExperimentCsv();
        DisposeOnlineReconstructor();
        DisposeSimulationComparison();
        DisposeSamplingTestResources();
        DisposeSerialMcuResources();
        DisposePatternGenerationResources();
        DisposePatternSetupResources();
        DisposeProjectionPreviewBitmap();

        _modbusService.ErrorOccurred -= OnModbusErrorOccurred;
        _modbusService.Dispose();
    }
}
