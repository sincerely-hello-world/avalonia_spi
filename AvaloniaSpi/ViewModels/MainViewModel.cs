using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaSpi.Models;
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
    PatternSetup = 0,
    SerialMcu = 1,
    TimingControl = 2,
    SamplingTest = 3,
    FormalExperiment = 4
}

/// <summary>
/// 界面 A（主显示器操控仪表盘）完整视图模型。
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private const int MaxSerialLogLines = 100;
    private const int MaxExperimentEventLines = 30;

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff"
    };

    private readonly SerialPortService _serialService = new();
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly List<string> _drainBuffer = new(128);

    private List<string> _patternFiles = [];
    private CancellationTokenSource? _previewLoadCts;
    private CancellationTokenSource? _safetyPopupDebounceCts;
    private CancellationTokenSource? _mTestCts;
    private CancellationTokenSource? _experimentCts;

    // 防止同一次违规状态连续重复弹窗
    private string _lastAlertedViolationSignature = string.Empty;
    private bool _isShowingSafetyWarning;

    // 正式实验的进度游标与持久 CSV 写入器
    private ExperimentCsvWriter? _activeExperimentCsvWriter;
    private int _experimentTotalFrames;
    private int _experimentCompletedFrames;
    private TimeSpan _experimentAccumulatedElapsed;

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
    [NotifyPropertyChangedFor(nameof(CurrentPageTitle))]
    [NotifyPropertyChangedFor(nameof(CurrentPageSubtitle))]
    public partial DashboardPage SelectedPage { get; set; } = DashboardPage.PatternSetup;

    public bool IsPage1Selected => SelectedPage == DashboardPage.PatternSetup;
    public bool IsPage2Selected => SelectedPage == DashboardPage.SerialMcu;
    public bool IsPage3Selected => SelectedPage == DashboardPage.TimingControl;
    public bool IsPage4Selected => SelectedPage == DashboardPage.SamplingTest;
    public bool IsPage5Selected => SelectedPage == DashboardPage.FormalExperiment;

    public string CurrentPageTitle => SelectedPage switch
    {
        DashboardPage.PatternSetup => "1. 采样图案文件夹加载与预览",
        DashboardPage.SerialMcu => "2. 串口 MCU 数据验证",
        DashboardPage.TimingControl => "3. 投影图案切换控制设置",
        DashboardPage.SamplingTest => "4. 投影与采样测试",
        DashboardPage.FormalExperiment => "5. 正式实验采样控制",
        _ => "SPI 采样操控仪表盘"
    };

    public string CurrentPageSubtitle => SelectedPage switch
    {
        DashboardPage.PatternSetup => "选择并扫描 SPI 采样图案目录，确认图案数量并预览前 3 张缩略图",
        DashboardPage.SerialMcu => "配置物理串口连接、同步 ADS1115 SPS 档位并查看实时数据流",
        DashboardPage.TimingControl => "设定切换频率、采样点数与稳定等待时间，实时校验硬件时序安全锁",
        DashboardPage.SamplingTest => "执行副屏单次光学翻页测试与 M 次真实采样 CSV 写入测试",
        DashboardPage.FormalExperiment => "配置数据保存目录，启动、暂停、继续或终止正式采样实验并监控实时进度",
        _ => string.Empty
    };

    public bool HasLoadedPatterns => DetectedPatternCount > 0;
    public bool ShowEmptyPreviewHint => !HasPreviewPatterns;
    public bool IsAnyTestActive => IsSingleProjectionActive || IsMTestRunning;

    public string NavStep1Summary => DetectedPatternCount > 0
        ? $"已加载 {DetectedPatternCount} 张"
        : "内置样板图";

    public string NavStep2Summary => IsSerialOpen
        ? $"{SelectedPort} · {SelectedBaudRate}"
        : "未连接";

    public string NavStep3Summary => IsControlSettingsSafe
        ? $"安全通过 · {SwitchFrequencyHz:0.##} Hz"
        : "安全校验已锁定";

    public string NavStep4Summary => IsMTestRunning
        ? "M 次测试运行中"
        : (IsSingleProjectionActive ? "单次投影开启中" : (IsSafetyLocked ? "受安全锁限制" : "测试待机"));

    [RelayCommand]
    private void ToggleNavPane() => IsNavPaneOpen = !IsNavPaneOpen;

    [RelayCommand]
    private void SelectPage1() => SelectedPage = DashboardPage.PatternSetup;

    [RelayCommand]
    private void SelectPage2() => SelectedPage = DashboardPage.SerialMcu;

    [RelayCommand]
    private void SelectPage3() => SelectedPage = DashboardPage.TimingControl;

    [RelayCommand]
    private void SelectPage4() => SelectedPage = DashboardPage.SamplingTest;

    [RelayCommand]
    private void SelectPage5() => SelectedPage = DashboardPage.FormalExperiment;

    // =========================================================================
    // 步骤 1：采样图案文件夹路径选择、加载/预处理与 3 张预览图
    // =========================================================================
    [ObservableProperty]
    public partial string PatternFolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadedPatterns))]
    [NotifyPropertyChangedFor(nameof(NavStep1Summary))]
    public partial int DetectedPatternCount { get; set; }

    [ObservableProperty]
    public partial string PatternFolderSummary { get; set; } = "请输入或浏览选择采样图案文件夹（未选择时以内置样板图演示）";

    public ObservableCollection<PatternPreviewItem> PreviewPatterns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyPreviewHint))]
    public partial bool HasPreviewPatterns { get; set; }

    // =========================================================================
    // 步骤 2：串口 MCU 数据验证（平铺展开、独立自定义指令行、暂停刷新/暂停读取、底部最新信息行）
    // =========================================================================
    public ObservableCollection<string> AvailablePorts { get; } = [];

    public IReadOnlyList<int> AvailableBaudRates { get; } =
        [9600, 57600, 115200, 230400, 460800, 921600, 1000000];

    public IReadOnlyList<int> AvailableDataBits { get; } = [8, 7, 6, 5];

    public IReadOnlyList<StopBits> AvailableStopBits { get; } =
        [StopBits.One, StopBits.OnePointFive, StopBits.Two];

    public IReadOnlyList<Parity> AvailableParities { get; } =
        [Parity.None, Parity.Odd, Parity.Even, Parity.Mark, Parity.Space];

    public IReadOnlyList<ushort> AvailableAdcSpsRates { get; } = AdcProtocolCodec.SupportedSpsRates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    public partial string SelectedPort { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    public partial int SelectedBaudRate { get; set; } = 460800;

    [ObservableProperty]
    public partial int SelectedDataBits { get; set; } = 8;

    [ObservableProperty]
    public partial StopBits SelectedStopBits { get; set; } = StopBits.One;

    [ObservableProperty]
    public partial Parity SelectedParity { get; set; } = Parity.None;

    [ObservableProperty]
    public partial ushort SelectedAdcSps { get; set; } = 250;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SerialToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(CanEditSerialSettings))]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    [NotifyCanExecuteChangedFor(nameof(ApplyAdcSpsCommand))]
    public partial bool IsSerialOpen { get; set; }

    public string SerialToggleButtonText => IsSerialOpen ? "关闭串口" : "打开串口";
    public bool CanEditSerialSettings => !IsSerialOpen;

    // 上下并列二选一：TXT 解析 vs 16进制解析
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTxtDisplayMode))]
    public partial bool IsHexDisplayMode { get; set; }

    public bool IsTxtDisplayMode
    {
        get => !IsHexDisplayMode;
        set => IsHexDisplayMode = !value;
    }

    // 勾选项 1：暂停刷新实时数据（仅冻结 UI 列表刷新，不影响后台数据流）
    [ObservableProperty]
    public partial bool IsUiRefreshPaused { get; set; }

    // 勾选项 2：暂停读取（空闲时停止高频串口解析读取，保持占用串口，不影响测试实验和正式实验的数据读取）
    [ObservableProperty]
    public partial bool IsIdleReadPaused { get; set; }

    [ObservableProperty]
    public partial bool EnableSerialFileLog { get; set; }

    public ObservableCollection<string> SerialLogs { get; } = [];

    // 串口栏目下方专属最新信息展示行（不与标题栏挤在一块）
    [ObservableProperty]
    public partial string SerialConnectionInfo { get; set; } = "连接状态: 串口未连接";

    [ObservableProperty]
    public partial string SerialStreamModeInfo { get; set; } = "流状态: 待机";

    [ObservableProperty]
    public partial string LatestAdcDisplay { get; set; } = "最新 ADC: --";

    [ObservableProperty]
    public partial long ReceivedFrameCount { get; set; }

    // =========================================================================
    // 步骤 3：投影图案切换的控制设置 + 默认安全检查与全局安全信号
    // =========================================================================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial decimal SwitchFrequencyHz { get; set; } = 20.0m;

    [ObservableProperty]
    public partial int SamplesPerFrame { get; set; } = 1;

    [ObservableProperty]
    public partial decimal SettleDelayMs { get; set; } = 1.0m;

    [ObservableProperty]
    public partial bool EnableDifferentialSampling { get; set; }

    [ObservableProperty]
    public partial string SamplesPerFrameHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SettleDelayHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SettingsSummaryText { get; set; } = string.Empty;

    /// <summary>
    /// 全局安全信号：当步骤 3 控制设置校验不通过时置为 false，锁定禁止后续所有测试与正式实验。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSafetyLocked))]
    [NotifyPropertyChangedFor(nameof(SafetySignalStatusText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    [NotifyCanExecuteChangedFor(nameof(SingleProjectionTestCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousTestPatternCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextTestPatternCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunMTestSamplingCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartFormalExperimentCommand))]
    public partial bool IsControlSettingsSafe { get; set; } = true;

    public bool IsSafetyLocked => !IsControlSettingsSafe;

    public string SafetySignalStatusText => IsControlSettingsSafe
        ? "全局安全信号: [通过] 允许执行测试与正式实验"
        : "全局安全信号: [未通过 · 已锁定] 测试与正式实验已禁止，请修正上方超限参数";

    [ObservableProperty]
    public partial string CurrentSafetyViolationDetail { get; set; } = string.Empty;

    // =========================================================================
    // 步骤 4：测试栏（受全局安全信号管控，与正常采样一致的进度条和 CSV 落盘）
    // =========================================================================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SingleTestButtonText))]
    [NotifyPropertyChangedFor(nameof(IsAnyTestActive))]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    public partial bool IsSingleProjectionActive { get; set; }

    public string SingleTestButtonText => IsSingleProjectionActive ? "关闭单次投影" : "单次投影测试";

    [ObservableProperty]
    public partial int CurrentTestPatternIndex { get; set; }

    [ObservableProperty]
    public partial string CurrentTestFrameLabel { get; set; } = "待投射帧: 内置样板图";

    [ObservableProperty]
    public partial int TestSampleCountM { get; set; } = 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MTestButtonText))]
    [NotifyPropertyChangedFor(nameof(CanEditParametersAndIdle))]
    [NotifyPropertyChangedFor(nameof(IsAnyTestActive))]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    [NotifyCanExecuteChangedFor(nameof(ApplyAdcSpsCommand))]
    public partial bool IsMTestRunning { get; set; }

    public string MTestButtonText => IsMTestRunning ? "停止 M 次测试" : "进行 M 次采样测试";

    [ObservableProperty]
    public partial double TestProgressPercent { get; set; }

    [ObservableProperty]
    public partial string TestProgressDetailText { get; set; } = "0 / 0 帧 (0.0%)";

    [ObservableProperty]
    public partial string TestRemainingTimeText { get; set; } = "剩余: --";

    [ObservableProperty]
    public partial string TestCsvStatusText { get; set; } = "测试 CSV: 尚未运行 M 次采样测试";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenLastTestCsvCommand))]
    public partial string? LastTestCsvFilePath { get; set; }

    // =========================================================================
    // 左下角固定控件：左侧初始化设置引导框
    // =========================================================================
    [ObservableProperty]
    public partial string SetupChecklistText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SetupGuideMessage { get; set; } =
        "初始化引导：请按步骤完成 ① 图案目录 -> ② 打开 460800 串口验证数据 -> ③ 设置切换参数并通过安全检查 -> ④ 测试或正式采样。";

    // =========================================================================
    // 右侧：正式实验控制与右侧固定实验状态信息控件
    // =========================================================================
    [ObservableProperty]
    public partial string CsvOutputDirectory { get; set; } =
        Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "data");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenLastExperimentCsvCommand))]
    public partial string? LastExperimentCsvFilePath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExperimentActive))]
    [NotifyPropertyChangedFor(nameof(IsExperimentRunning))]
    [NotifyPropertyChangedFor(nameof(IsExperimentPaused))]
    [NotifyPropertyChangedFor(nameof(CanEditParametersAndIdle))]
    [NotifyPropertyChangedFor(nameof(StartExperimentButtonText))]
    [NotifyPropertyChangedFor(nameof(ExperimentStatusBadge))]
    [NotifyCanExecuteChangedFor(nameof(StartFormalExperimentCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseExperimentCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeExperimentCommand))]
    [NotifyCanExecuteChangedFor(nameof(TerminateExperimentCommand))]
    [NotifyCanExecuteChangedFor(nameof(SingleProjectionTestCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousTestPatternCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextTestPatternCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunMTestSamplingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyAdcSpsCommand))]
    public partial ExperimentRunState ExperimentState { get; set; } = ExperimentRunState.Idle;

    public bool IsExperimentActive => ExperimentState != ExperimentRunState.Idle;
    public bool IsExperimentRunning => ExperimentState == ExperimentRunState.Running;
    public bool IsExperimentPaused => ExperimentState == ExperimentRunState.Paused;
    public bool CanEditParametersAndIdle => ExperimentState == ExperimentRunState.Idle && !IsMTestRunning;

    public string StartExperimentButtonText =>
        ExperimentState == ExperimentRunState.Idle ? "开始正式实验采样" : "采样进行中";

    public string ExperimentStatusBadge => ExperimentState switch
    {
        ExperimentRunState.Running => "正式采样进行中",
        ExperimentRunState.Paused => "实验已暂停",
        _ => "待机就绪"
    };

    [ObservableProperty]
    public partial double ExperimentProgressPercent { get; set; }

    [ObservableProperty]
    public partial string ExperimentProgressDetailText { get; set; } = "0 / 0 帧 (0.0%)";

    [ObservableProperty]
    public partial string ExperimentRemainingTimeText { get; set; } = "--";

    [ObservableProperty]
    public partial string ExperimentElapsedTimeText { get; set; } = "00分 00.0秒";

    [ObservableProperty]
    public partial string ExperimentCurrentFrameInfo { get; set; } = "等待启动正式实验...";

    [ObservableProperty]
    public partial int ExperimentSavedRowsCount { get; set; }

    [ObservableProperty]
    public partial string ExperimentFixedStatusText { get; set; } =
        "正式实验待机中。\n需左侧步骤 3 时序安全检查通过且打开 MCU 串口后方可启动；确认后将自动同步 SPS 档位并实时写入 CSV。";

    public ObservableCollection<string> ExperimentEventLogs { get; } = [];

    // =========================================================================
    // 顶部显示器状态与视图交互钩子
    // =========================================================================
    [ObservableProperty]
    public partial string DisplayStatusText { get; set; } = "正在检测显示器...";

    public Func<string, Task<string?>>? PickFolderInteraction { get; set; }
    public Func<string, string, string, bool, Task<bool>>? ConfirmDialogInteraction { get; set; }
    public Func<string, string, Task>? WarningDialogInteraction { get; set; }
    public Action? OpenProtocolDocInteraction { get; set; }
    public Func<ProjectionViewModel?>? EnsureProjectionScreenOpenInteraction { get; set; }
    public Action? CloseProjectionScreenInteraction { get; set; }
    public Action? RefreshScreensInteraction { get; set; }

    public MainViewModel()
    {
        _serialService.ErrorOccurred += OnSerialErrorOccurred;

        _uiRefreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Background, OnUiRefreshTick);
        _uiRefreshTimer.Start();

        RefreshSerialPorts();
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSerialStreamModeInfo();
        UpdateSetupChecklist();
        AppendExperimentStatus("正式实验控制器已就绪。");
    }

    // =========================================================================
    // 属性变更钩子
    // =========================================================================
    partial void OnPatternFolderPathChanged(string value)
    {
        _ = LoadPatternFolderAsync(value);
    }

    partial void OnIsHexDisplayModeChanged(bool value)
    {
        _serialService.DisplayMode = value ? SerialDisplayMode.Hex : SerialDisplayMode.ParsedText;
        SetupGuideMessage = value
            ? "串口显示格式已切换为：16进制 (HEX) 解析"
            : "串口显示格式已切换为：TXT 文本解析";
    }

    partial void OnIsUiRefreshPausedChanged(bool value)
    {
        UpdateSerialStreamModeInfo();
        SetupGuideMessage = value
            ? "已勾选「暂停刷新实时数据」：串口列表画面已冻结便于查看，后台数据流与日志记录不受影响。"
            : "已取消「暂停刷新实时数据」：恢复实时滚动显示最新串口帧。";
    }

    partial void OnIsIdleReadPausedChanged(bool value)
    {
        _serialService.PauseIdleReading = value;
        UpdateSerialStreamModeInfo();
        SetupGuideMessage = value
            ? "已勾选「暂停读取」：空闲时已停止高频串口解析读取（保持打开并占用串口）；测试实验与正式实验启动时会自动接管读取。"
            : "已取消「暂停读取」：恢复连续串口字节流解析读取。";
    }

    partial void OnEnableSerialFileLogChanged(bool value)
    {
        _serialService.EnableFileLogging = value;
        if (value)
        {
            _serialService.EnsureLogFileExists();
            SetupGuideMessage = $"已开启实时写入 txt 日志: {_serialService.LogFilePath}";
        }
        else
        {
            SetupGuideMessage = "已关闭实时写入 txt 日志。";
        }
    }

    partial void OnSelectedAdcSpsChanged(ushort value)
    {
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnSwitchFrequencyHzChanged(decimal value)
    {
        var rounded = Math.Clamp(Math.Round(value, 2), 0.01m, 1000m);
        if (rounded != value)
        {
            SwitchFrequencyHz = rounded;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnSamplesPerFrameChanged(int value)
    {
        if (value < 1)
        {
            SamplesPerFrame = 1;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnSettleDelayMsChanged(decimal value)
    {
        var rounded = Math.Max(0m, Math.Round(value, 2));
        if (rounded != value)
        {
            SettleDelayMs = rounded;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnEnableDifferentialSamplingChanged(bool value)
    {
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
    }

    private void OnUiRefreshTick(object? sender, EventArgs e)
    {
        UpdateSerialStreamModeInfo();

        // 若用户勾选了“暂停刷新实时数据”，仅冻结 UI 展示更新，不影响底层数据流
        if (IsUiRefreshPaused)
        {
            return;
        }

        if (IsSerialOpen)
        {
            long total = _serialService.TotalSampleCount;
            ReceivedFrameCount = total;
            if (total > 0)
            {
                short raw = _serialService.LatestAdcRaw;
                LatestAdcDisplay = $"最新 ADC: {raw} ({raw * AdcDecodedFrame.VoltsPerLsb:+0.0000;-0.0000;0.0000} V)";
            }
        }

        _drainBuffer.Clear();
        int drained = _serialService.DrainDisplayMessages(_drainBuffer, MaxSerialLogLines);
        if (drained <= 0)
        {
            return;
        }

        for (int i = 0; i < _drainBuffer.Count; i++)
        {
            SerialLogs.Insert(0, _drainBuffer[i]);
        }

        while (SerialLogs.Count > MaxSerialLogLines)
        {
            SerialLogs.RemoveAt(SerialLogs.Count - 1);
        }
    }

    private void UpdateSerialStreamModeInfo()
    {
        if (!IsSerialOpen)
        {
            SerialStreamModeInfo = "流状态: 未打开";
            return;
        }

        bool experimentOrTestActive = IsMTestRunning || ExperimentState == ExperimentRunState.Running;
        string readPart;
        if (experimentOrTestActive && IsIdleReadPaused)
        {
            readPart = "实验接管读取中";
        }
        else if (_serialService.IsCurrentlyReadPaused)
        {
            readPart = "空闲已暂停读取(占用端口)";
        }
        else
        {
            readPart = "高频读取中";
        }

        string uiPart = IsUiRefreshPaused ? "UI刷新已暂停" : "UI实时刷新";
        SerialStreamModeInfo = $"流状态: {readPart} · {uiPart}";
    }

    private void UpdateSetupChecklist()
    {
        string step1 = DetectedPatternCount > 0 ? $"① 图案({DetectedPatternCount}张)" : "① 图案(内置样板)";
        string step2 = IsSerialOpen ? $"② 串口已连({SelectedBaudRate})" : "② 串口未开";
        string step3 = IsControlSettingsSafe ? $"③ 安全校验通过({SelectedAdcSps}SPS)" : "③ ✗ 安全校验未通过(全局已锁)";

        SetupChecklistText = $"{step1}  |  {step2}  |  {step3}";
    }

    private void AppendExperimentStatus(string message)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {message}";
        ExperimentFixedStatusText = message;
        ExperimentEventLogs.Insert(0, stamped);
        while (ExperimentEventLogs.Count > MaxExperimentEventLines)
        {
            ExperimentEventLogs.RemoveAt(ExperimentEventLogs.Count - 1);
        }
    }

    // =========================================================================
    // 步骤 1：图案文件夹扫描与 3 张预览缩略图加载
    // =========================================================================
    [RelayCommand]
    private async Task BrowsePatternFolderAsync()
    {
        if (PickFolderInteraction is null)
        {
            return;
        }

        var folder = await PickFolderInteraction.Invoke("选择 SPI 采样图案文件夹");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            PatternFolderPath = folder;
        }
    }

    [RelayCommand]
    private Task ReloadPatternFolderAsync() => LoadPatternFolderAsync(PatternFolderPath);

    private async Task LoadPatternFolderAsync(string rawPath)
    {
        _previewLoadCts?.Cancel();
        _previewLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewLoadCts = cts;
        var token = cts.Token;

        ClearPreviewThumbnails();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            CurrentTestPatternIndex = 0;
            PatternFolderSummary = "未输入图案目录（测试或演示默认使用内置样板图）";
            UpdateTestFrameLabel();
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
            return;
        }

        var path = rawPath.Trim();
        if (!Directory.Exists(path))
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            CurrentTestPatternIndex = 0;
            PatternFolderSummary = "目录不存在，请核对路径";
            SetupGuideMessage = $"图案目录不存在: {path}";
            UpdateTestFrameLabel();
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
            return;
        }

        try
        {
            var files = await Task.Run(() =>
                Directory.EnumerateFiles(path)
                    .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f)))
                    .OrderBy(f => Path.GetFileName(f), NaturalStringComparer.Instance)
                    .ToList(), token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            _patternFiles = files;
            DetectedPatternCount = files.Count;
            CurrentTestPatternIndex = 0;

            PatternFolderSummary = files.Count > 0
                ? $"已识别 {files.Count} 张采样图案（下方横向展示前 {Math.Min(3, files.Count)} 张预览）"
                : "目录有效，但未找到常见图片文件（.png/.bmp/.jpg/.tif）";
            SetupGuideMessage = files.Count > 0
                ? $"图案加载完成：共 {files.Count} 张图案，首张为 {Path.GetFileName(files[0])}。"
                : "所选目录下未找到图片文件，请更换采样图案文件夹。";

            UpdateTestFrameLabel();
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();

            var previewTargets = files.Take(3).ToList();
            var loadedPreviews = await Task.Run(() =>
            {
                var list = new List<PatternPreviewItem>(previewTargets.Count);
                for (int i = 0; i < previewTargets.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var file = previewTargets[i];
                    try
                    {
                        using var fs = File.OpenRead(file);
                        var thumb = Bitmap.DecodeToWidth(fs, 320, BitmapInterpolationMode.MediumQuality);
                        list.Add(new PatternPreviewItem
                        {
                            IndexLabel = $"#{i + 1}",
                            FileName = Path.GetFileName(file),
                            Thumbnail = thumb
                        });
                    }
                    catch
                    {
                        // 忽略损坏文件
                    }
                }
                return list;
            }, token);

            if (token.IsCancellationRequested)
            {
                foreach (var item in loadedPreviews) item.Dispose();
                return;
            }

            foreach (var item in loadedPreviews)
            {
                PreviewPatterns.Add(item);
            }
            HasPreviewPatterns = PreviewPatterns.Count > 0;
        }
        catch (OperationCanceledException)
        {
            // 忽略旧任务取消
        }
        catch (Exception ex)
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            PatternFolderSummary = $"读取目录出错: {ex.Message}";
            SetupGuideMessage = $"读取图案目录异常: {ex.Message}";
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
        }
    }

    private void ClearPreviewThumbnails()
    {
        foreach (var item in PreviewPatterns)
        {
            item.Dispose();
        }
        PreviewPatterns.Clear();
        HasPreviewPatterns = false;
    }

    // =========================================================================
    // 步骤 2：串口连接、自定义 SPS 同步指令、协议说明子窗口与日志控制
    // =========================================================================
    [RelayCommand]
    public void RefreshSerialPorts()
    {
        var previous = SelectedPort;
        var ports = SerialPortService.GetAvailablePorts();

        AvailablePorts.Clear();
        foreach (var port in ports)
        {
            AvailablePorts.Add(port);
        }

        if (!string.IsNullOrWhiteSpace(previous))
        {
            SelectedPort = previous;
        }
        else if (AvailablePorts.Count > 0)
        {
            SelectedPort = AvailablePorts[0];
        }
        else
        {
            SelectedPort = OperatingSystem.IsLinux() ? "/dev/ttyACM0" : "COM3";
        }
    }

    [RelayCommand]
    private void ToggleSerialPort()
    {
        if (IsSerialOpen)
        {
            _serialService.Close();
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 串口已关闭";
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = "已断开 MCU 串口连接。";
            UpdateSetupChecklist();
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedPort))
        {
            SerialConnectionInfo = "连接状态: 未指定串口";
            SetupGuideMessage = "串口路径为空：请选择如 /dev/ttyACM0 或 COMx 后再打开。";
            return;
        }

        try
        {
            _serialService.DisplayMode = IsHexDisplayMode ? SerialDisplayMode.Hex : SerialDisplayMode.ParsedText;
            _serialService.EnableFileLogging = EnableSerialFileLog;
            _serialService.PauseIdleReading = IsIdleReadPaused;
            _serialService.Open(
                SelectedPort,
                SelectedBaudRate,
                SelectedDataBits,
                SelectedStopBits,
                SelectedParity);

            IsSerialOpen = true;
            SerialConnectionInfo = $"已连接: {SelectedPort} @ {SelectedBaudRate} ({SelectedDataBits},{SelectedParity},{(int)SelectedStopBits})";
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = $"串口 {SelectedPort} 打开成功（{(IsIdleReadPaused ? "当前处于空闲暂停读取模式" : "正在实时解析协议流")}）。";
            UpdateSetupChecklist();
        }
        catch (Exception ex)
        {
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 打开失败";
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = $"打开串口 {SelectedPort} 失败: {ex.Message}";
            UpdateSetupChecklist();
        }
    }

    private bool CanApplyAdcSps() => IsSerialOpen && ExperimentState == ExperimentRunState.Idle && !IsMTestRunning;

    [RelayCommand(CanExecute = nameof(CanApplyAdcSps))]
    private async Task ApplyAdcSpsAsync()
    {
        SetupGuideMessage = $"正在下发自定义指令 0x11 同步采样率 ({SelectedAdcSps} SPS)...";
        var res = await _serialService.ConfigureSpsAsync(SelectedAdcSps, maxRetries: 3);
        SetupGuideMessage = res.Message;
        SerialConnectionInfo = res.Success
            ? $"已连接: {SelectedPort} @ {SelectedBaudRate} · 档位 {res.ActiveSps} SPS 已确认"
            : $"已连接: {SelectedPort} · SPS 同步未通过 ({res.Status})";
    }

    [RelayCommand]
    private void OpenProtocolDoc()
    {
        OpenProtocolDocInteraction?.Invoke();
    }

    [RelayCommand]
    private void ClearSerialLogs()
    {
        _serialService.ClearPendingDisplayMessages();
        SerialLogs.Clear();
        ReceivedFrameCount = 0;
        LatestAdcDisplay = "最新 ADC: --";
    }

    [RelayCommand]
    private void OpenSerialLogFile()
    {
        try
        {
            _serialService.OpenLogFileInSystemViewer();
            SetupGuideMessage = $"已打开串口日志文件: {_serialService.LogFilePath}";
        }
        catch (Exception ex)
        {
            SetupGuideMessage = $"日志文件位于 {_serialService.LogFilePath} (自动打开失败: {ex.Message})";
        }
    }

    private void OnSerialErrorOccurred(string error)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _serialService.Close();
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 异常中断";
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = error;
            UpdateSetupChecklist();

            if (ExperimentState == ExperimentRunState.Running)
            {
                PauseExperimentInternal($"串口连接异常中断 ({error})，实验已自动暂停保护进度。");
            }
        });
    }

    // =========================================================================
    // 步骤 3：控制设置区间评估 + 默认安全检查 + 不通过弹警告框与全局安全信号锁定
    // =========================================================================
    private decimal GetAdcPeriodMs() =>
        Math.Round(1000.0m / Math.Max((ushort)1, SelectedAdcSps), 2);

    private void RecalculateTimingAndEvaluateSafety(bool scheduleWarningPopup)
    {
        decimal freq = SwitchFrequencyHz <= 0 ? 20.0m : SwitchFrequencyHz;
        decimal framePeriodMs = Math.Round(1000.0m / freq, 2);
        decimal adcPointMs = GetAdcPeriodMs();

        int rawMaxSamples = (int)Math.Floor(framePeriodMs / adcPointMs);
        int displayMaxSamples = Math.Max(1, rawMaxSamples);

        var violations = new List<string>(2);

        // 检查 1：单帧周期是否足以完成至少 SamplesPerFrame 个点的 ADC 硬件转换
        if (rawMaxSamples < 1)
        {
            SamplesPerFrameHint = $"✗ 当前频率过快：单帧 {framePeriodMs:0.##} ms 小于 {SelectedAdcSps} SPS 单点周期 ({adcPointMs:0.##} ms)";
            violations.Add(
                $"• 切换频率 ({freq:0.##} Hz, 单帧 {framePeriodMs:0.##} ms) 快于当前 ADC 档位 ({SelectedAdcSps} SPS, 单点需 {adcPointMs:0.##} ms)，无法在单帧内采到哪怕 1 个有效点。");
        }
        else if (SamplesPerFrame > rawMaxSamples)
        {
            SamplesPerFrameHint = $"可用区间: 1 ~ {displayMaxSamples} 点 (✗ 当前 {SamplesPerFrame} 点已超上限)";
            violations.Add(
                $"• 每帧采样点数 ({SamplesPerFrame} 点 × {adcPointMs:0.##} ms = {SamplesPerFrame * adcPointMs:0.##} ms) 超出单帧周期 ({framePeriodMs:0.##} ms)，当前频率下最多支持 {rawMaxSamples} 点。");
        }
        else
        {
            SamplesPerFrameHint = $"可用区间: 1 ~ {displayMaxSamples} 点 ({SelectedAdcSps} SPS ≈ {adcPointMs:0.##} ms/点)";
        }

        // 检查 2：稳定等待时间 n + 采样所需时间是否超出单帧总窗口
        decimal sampleWindowNeedMs = SamplesPerFrame * adcPointMs;
        decimal maxSettleMs = Math.Max(0m, Math.Round(framePeriodMs - sampleWindowNeedMs, 2));
        if (SettleDelayMs + sampleWindowNeedMs > framePeriodMs + 0.001m)
        {
            SettleDelayHint = $"可用区间: 0 ~ {maxSettleMs:0.##} ms (✗ 当前 {SettleDelayMs:0.##} ms 超出剩余窗口)";
            violations.Add(
                $"• 稳定等待时间 ({SettleDelayMs:0.##} ms) + 采集 {SamplesPerFrame} 点所需时间 ({sampleWindowNeedMs:0.##} ms) = {SettleDelayMs + sampleWindowNeedMs:0.##} ms，已超出单帧总时长 ({framePeriodMs:0.##} ms)，稳定等待上限为 {maxSettleMs:0.##} ms。");
        }
        else
        {
            SettleDelayHint = $"可用区间: 0 ~ {maxSettleMs:0.##} ms (单帧 {framePeriodMs:0.##} ms)";
        }

        // 更新全局安全信号
        if (violations.Count == 0)
        {
            IsControlSettingsSafe = true;
            CurrentSafetyViolationDetail = string.Empty;
            _lastAlertedViolationSignature = string.Empty;
            _safetyPopupDebounceCts?.Cancel();
        }
        else
        {
            IsControlSettingsSafe = false;
            CurrentSafetyViolationDetail = string.Join("\n", violations);
            SetupGuideMessage = "安全告警：步骤 3 控制设置超出硬件时序预算，全局安全锁已生效，测试与正式实验已禁止执行！";

            if (scheduleWarningPopup)
            {
                ScheduleDebouncedSafetyWarningPopup();
            }
        }

        // 更新底部设置摘要 txt
        int basePatternCount = DetectedPatternCount;
        int diffMultiplier = EnableDifferentialSampling ? 2 : 1;
        int totalFrames = basePatternCount * diffMultiplier;
        long totalTargetPoints = (long)totalFrames * SamplesPerFrame;
        double totalSeconds = totalFrames > 0 ? (double)(totalFrames / freq) : 0.0;

        var sb = new StringBuilder();
        sb.AppendLine(
            $"图案数: {basePatternCount} 张 | 差分采样: {(EnableDifferentialSampling ? "开启 (正负双帧 ×2)" : "关闭 (单帧 ×1)")} | 总投影帧: {totalFrames} 帧");
        sb.AppendLine(
            $"切换频率: {freq:0.##} Hz (单帧 {framePeriodMs:0.##} ms) | 稳定等待: {SettleDelayMs:0.##} ms | 每帧采样: {SamplesPerFrame} 点 @ {SelectedAdcSps} SPS (总计最多 {totalTargetPoints} 点)");
        sb.AppendLine(
            basePatternCount > 0
                ? $"预估整体采样时间: {FormatDuration(TimeSpan.FromSeconds(totalSeconds))} ({totalSeconds:F2} s)"
                : "预估整体采样时间: 选择图案文件夹后自动计算");
        sb.Append(SafetySignalStatusText);

        SettingsSummaryText = sb.ToString();
    }

    private void ScheduleDebouncedSafetyWarningPopup()
    {
        _safetyPopupDebounceCts?.Cancel();
        _safetyPopupDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _safetyPopupDebounceCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => _ = TriggerSafetyWarningIfInvalidAsync(forceEvenIfSame: false));
            }
            catch (OperationCanceledException)
            {
                // 用户仍在连续输入中，等待输入停顿后再检查弹窗
            }
        }, token);
    }

    /// <summary>
    /// 当步骤 3 控件完成编辑失焦或点击手动检查时调用，立即执行默认检查并在不通过时弹出警告框。
    /// </summary>
    public Task CommitAndCheckControlSettingsAsync(bool forcePopup = false)
    {
        _safetyPopupDebounceCts?.Cancel();
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
        return TriggerSafetyWarningIfInvalidAsync(forceEvenIfSame: forcePopup);
    }

    [RelayCommand]
    private async Task ManualValidateSettingsAsync()
    {
        await CommitAndCheckControlSettingsAsync(forcePopup: true);
        if (IsControlSettingsSafe)
        {
            SetupGuideMessage = "安全检查通过：当前投影切换频率、采样点数与稳定等待时间匹配 ADS1115 档位预算，可正常开展测试与正式实验。";
        }
    }

    private async Task TriggerSafetyWarningIfInvalidAsync(bool forceEvenIfSame)
    {
        if (IsControlSettingsSafe || _isShowingSafetyWarning || WarningDialogInteraction is null)
        {
            return;
        }

        string signature = $"{SwitchFrequencyHz}|{SamplesPerFrame}|{SettleDelayMs}|{SelectedAdcSps}";
        if (!forceEvenIfSame && signature == _lastAlertedViolationSignature)
        {
            return;
        }

        _lastAlertedViolationSignature = signature;
        _isShowingSafetyWarning = true;
        try
        {
            string warningBody =
                "检测到「3. 投影图案切换的控制设置」时序参数不满足硬件约束：\n\n" +
                CurrentSafetyViolationDetail +
                "\n\n全局安全信号已置为【未通过】，后续测试栏与正式实验采样已锁定禁止执行。\n" +
                "建议：调低切换频率、减少每帧采样点数、缩短稳定等待时间，或在串口区切换更高的 ADC SPS 档位（最高 860 SPS）。";

            await WarningDialogInteraction.Invoke("控制设置安全检查未通过", warningBody);
        }
        finally
        {
            _isShowingSafetyWarning = false;
        }
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours:D2}时 {ts.Minutes:D2}分 {ts.Seconds:D2}.{ts.Milliseconds / 100}秒";
        }
        return $"{ts.Minutes:D2}分 {ts.Seconds:D2}.{ts.Milliseconds / 100}秒";
    }

    // =========================================================================
    // CSV 目录浏览与快捷打开
    // =========================================================================
    [RelayCommand]
    private async Task BrowseCsvOutputDirectoryAsync()
    {
        if (PickFolderInteraction is null)
        {
            return;
        }

        var folder = await PickFolderInteraction.Invoke("选择 CSV 采样数据保存目录");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            CsvOutputDirectory = folder;
            SetupGuideMessage = $"已更新 CSV 保存目录: {folder}";
        }
    }

    [RelayCommand]
    private void OpenCsvOutputDirectory()
    {
        try
        {
            Directory.CreateDirectory(CsvOutputDirectory);
            ExperimentCsvWriter.OpenPathInSystemViewer(CsvOutputDirectory);
        }
        catch (Exception ex)
        {
            SetupGuideMessage = $"无法打开目录 {CsvOutputDirectory}: {ex.Message}";
        }
    }

    private bool CanOpenLastTestCsv() => !string.IsNullOrWhiteSpace(LastTestCsvFilePath) && File.Exists(LastTestCsvFilePath);

    [RelayCommand(CanExecute = nameof(CanOpenLastTestCsv))]
    private void OpenLastTestCsv()
    {
        if (LastTestCsvFilePath is null) return;
        try
        {
            ExperimentCsvWriter.OpenPathInSystemViewer(LastTestCsvFilePath);
        }
        catch (Exception ex)
        {
            SetupGuideMessage = $"打开测试 CSV 失败 ({LastTestCsvFilePath}): {ex.Message}";
        }
    }

    private bool CanOpenLastExperimentCsv() => !string.IsNullOrWhiteSpace(LastExperimentCsvFilePath) && File.Exists(LastExperimentCsvFilePath);

    [RelayCommand(CanExecute = nameof(CanOpenLastExperimentCsv))]
    private void OpenLastExperimentCsv()
    {
        if (LastExperimentCsvFilePath is null) return;
        try
        {
            ExperimentCsvWriter.OpenPathInSystemViewer(LastExperimentCsvFilePath);
        }
        catch (Exception ex)
        {
            AppendExperimentStatus($"打开实验 CSV 失败 ({LastExperimentCsvFilePath}): {ex.Message}");
        }
    }

    // =========================================================================
    // 步骤 4：测试栏（严格受全局安全信号 IsControlSettingsSafe 控制）
    // =========================================================================
    private bool CanRunTestControls() =>
        ExperimentState == ExperimentRunState.Idle && IsControlSettingsSafe;

    [RelayCommand(CanExecute = nameof(CanRunTestControls))]
    private void SingleProjectionTest()
    {
        if (!IsControlSettingsSafe)
        {
            _ = CommitAndCheckControlSettingsAsync(forcePopup: true);
            return;
        }

        if (IsMTestRunning)
        {
            StopMTestInternal();
        }

        if (IsSingleProjectionActive)
        {
            IsSingleProjectionActive = false;
            CloseProjectionScreenInteraction?.Invoke();
            UpdateTestFrameLabel();
            SetupGuideMessage = "已关闭副屏单次投影测试。";
            return;
        }

        ProjectSingleTestFrameAtIndex(CurrentTestPatternIndex);
    }

    [RelayCommand(CanExecute = nameof(CanRunTestControls))]
    private void PreviousTestPattern()
    {
        if (!IsControlSettingsSafe) return;

        if (IsMTestRunning)
        {
            StopMTestInternal();
        }

        if (_patternFiles.Count > 0)
        {
            CurrentTestPatternIndex = (CurrentTestPatternIndex - 1 + _patternFiles.Count) % _patternFiles.Count;
        }

        ProjectSingleTestFrameAtIndex(CurrentTestPatternIndex);
    }

    [RelayCommand(CanExecute = nameof(CanRunTestControls))]
    private void NextTestPattern()
    {
        if (!IsControlSettingsSafe) return;

        if (IsMTestRunning)
        {
            StopMTestInternal();
        }

        if (_patternFiles.Count > 0)
        {
            CurrentTestPatternIndex = (CurrentTestPatternIndex + 1) % _patternFiles.Count;
        }

        ProjectSingleTestFrameAtIndex(CurrentTestPatternIndex);
    }

    private void ProjectSingleTestFrameAtIndex(int index)
    {
        var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
        if (projVm is null)
        {
            SetupGuideMessage = "无法打开副屏投影窗口，请检查显示器连接。";
            return;
        }

        IsSingleProjectionActive = true;
        if (_patternFiles.Count > 0)
        {
            int safeIdx = Math.Clamp(index, 0, _patternFiles.Count - 1);
            CurrentTestPatternIndex = safeIdx;
            var file = _patternFiles[safeIdx];
            projVm.SetPatternFromFile(file, invert: false);
            CurrentTestFrameLabel = $"当前测试帧: {safeIdx + 1} / {_patternFiles.Count} ({Path.GetFileName(file)})";
            SetupGuideMessage = $"副屏正在单次投射第 {safeIdx + 1} 张图案: {Path.GetFileName(file)}";
        }
        else
        {
            projVm.LoadSamplePattern(invert: false);
            CurrentTestFrameLabel = "当前测试帧: 内置校准样板图";
            SetupGuideMessage = "未选择图案目录，副屏正在单次投射内置校准样板图。";
        }
    }

    private void UpdateTestFrameLabel()
    {
        if (!IsSingleProjectionActive)
        {
            CurrentTestFrameLabel = _patternFiles.Count > 0
                ? $"待投射帧: {CurrentTestPatternIndex + 1} / {_patternFiles.Count}"
                : "待投射帧: 内置样板图";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTestControls))]
    private async Task RunMTestSamplingAsync()
    {
        if (IsMTestRunning)
        {
            StopMTestInternal();
            CloseProjectionScreenInteraction?.Invoke();
            TestRemainingTimeText = "已手动停止";
            SetupGuideMessage = "已手动停止 M 次采样测试。";
            return;
        }

        if (!IsControlSettingsSafe)
        {
            await CommitAndCheckControlSettingsAsync(forcePopup: true);
            return;
        }

        if (!IsSerialOpen)
        {
            SetupGuideMessage = "无法启动 M 次采样数据测试：请先在「2. 串口 MCU 数据验证」打开串口。";
            TestCsvStatusText = "测试未启动：请先打开 MCU 串口";
            return;
        }

        if (IsSingleProjectionActive)
        {
            IsSingleProjectionActive = false;
        }

        int totalSteps = Math.Max(1, TestSampleCountM);
        _mTestCts?.Cancel();
        _mTestCts?.Dispose();
        var cts = new CancellationTokenSource();
        _mTestCts = cts;
        var token = cts.Token;

        IsMTestRunning = true;
        UpdateSerialStreamModeInfo();
        TestProgressPercent = 0;
        TestProgressDetailText = $"0 / {totalSteps} 帧 (0.0%)";
        TestRemainingTimeText = "正在握手...";
        SetupGuideMessage = $"M 次测试启动中：正在激活读取并向 MCU 下发 0x11 同步 {SelectedAdcSps} SPS...";

        // 即使勾选了“暂停读取”，测试实验期间也自动强制开启活跃读取作用域
        using var activeReadScope = _serialService.AcquireActiveReadingScope();

        try
        {
            var syncResult = await _serialService.ConfigureSpsAsync(SelectedAdcSps, maxRetries: 3, token);
            if (!syncResult.Success)
            {
                TestRemainingTimeText = "握手失败";
                TestCsvStatusText = $"握手未通过: {syncResult.Message}";
                SetupGuideMessage = $"M 次采样测试终止：{syncResult.Message}";
                return;
            }

            var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
            if (projVm is null)
            {
                SetupGuideMessage = "无法打开副屏投影窗口，M 次采样测试终止。";
                return;
            }

            using var csvWriter = new ExperimentCsvWriter(CsvOutputDirectory, "spi_test", SamplesPerFrame);
            LastTestCsvFilePath = csvWriter.FilePath;
            TestCsvStatusText = $"正在写入: {Path.GetFileName(csvWriter.FilePath)}";
            SetupGuideMessage = $"握手成功 ({syncResult.ActiveSps} SPS)，开始 {totalSteps} 帧测试采集并写入 {Path.GetFileName(csvWriter.FilePath)}...";

            var outcome = await ExecuteAcquisitionLoopAsync(
                projVm,
                csvWriter,
                startFrameIndex: 0,
                totalFrames: totalSteps,
                onFrameSaved: (completed, total, patternId, gotPoints) =>
                {
                    double pct = completed * 100.0 / total;
                    TestProgressPercent = pct;
                    TestProgressDetailText = $"{completed} / {total} 帧 ({pct:F1}%) · 本帧 {gotPoints}/{SamplesPerFrame} 点";
                    double remSec = (double)((total - completed) / Math.Max(0.01m, SwitchFrequencyHz));
                    TestRemainingTimeText = $"剩余 {FormatDuration(TimeSpan.FromSeconds(remSec))}";
                },
                token);

            CloseProjectionScreenInteraction?.Invoke();

            if (outcome.ZeroSampleAborted)
            {
                TestRemainingTimeText = "0点告警中断";
                TestCsvStatusText = $"第 {outcome.FailedFrameIndex + 1} 帧 0 有效点中断 (已存 {csvWriter.WrittenRowCount} 行)";
                SetupGuideMessage = $"M 次测试在第 {outcome.FailedFrameIndex + 1} 帧收到 0 个有效 ADC 点（至少需 1 列有效数据），测试已停止。";
            }
            else if (!token.IsCancellationRequested)
            {
                TestRemainingTimeText = "测试完成";
                TestCsvStatusText = $"已保存 {csvWriter.WrittenRowCount} 行 -> {Path.GetFileName(csvWriter.FilePath)}";
                SetupGuideMessage = $"M 次采样测试完成！共保存 {csvWriter.WrittenRowCount} 行有效 CSV 数据至 {csvWriter.FilePath}";
            }
        }
        catch (OperationCanceledException)
        {
            // 手动停止
        }
        catch (Exception ex)
        {
            CloseProjectionScreenInteraction?.Invoke();
            TestCsvStatusText = $"测试异常: {ex.Message}";
            SetupGuideMessage = $"M 次采样测试异常: {ex.Message}";
        }
        finally
        {
            _serialService.ClearFrameCapture();
            IsMTestRunning = false;
            UpdateSerialStreamModeInfo();
            UpdateTestFrameLabel();
        }
    }

    private void StopMTestInternal()
    {
        _mTestCts?.Cancel();
        _mTestCts?.Dispose();
        _mTestCts = null;
        _serialService.ClearFrameCapture();
        IsMTestRunning = false;
        UpdateSerialStreamModeInfo();
    }

    // =========================================================================
    // 右侧：正式实验采样（严格受全局安全信号 IsControlSettingsSafe 管控）
    // =========================================================================
    private bool CanStartFormalExperiment() =>
        ExperimentState == ExperimentRunState.Idle && IsControlSettingsSafe;

    private bool CanPauseExperiment() => ExperimentState == ExperimentRunState.Running;
    private bool CanResumeExperiment() => ExperimentState == ExperimentRunState.Paused;
    private bool CanTerminateExperiment() => ExperimentState != ExperimentRunState.Idle;

    [RelayCommand(CanExecute = nameof(CanStartFormalExperiment))]
    private async Task StartFormalExperimentAsync()
    {
        if (!IsControlSettingsSafe)
        {
            await CommitAndCheckControlSettingsAsync(forcePopup: true);
            AppendExperimentStatus("启动被阻止：步骤 3 控制设置安全检查未通过。");
            return;
        }

        if (!IsSerialOpen)
        {
            AppendExperimentStatus("无法启动正式实验：MCU 串口尚未打开，请先在左侧步骤 2 打开串口。");
            return;
        }

        int diffMultiplier = EnableDifferentialSampling ? 2 : 1;
        int baseCount = _patternFiles.Count > 0 ? _patternFiles.Count : 1;
        int totalFrames = baseCount * diffMultiplier;
        double estSeconds = (double)(totalFrames / SwitchFrequencyHz);

        string sourceInfo = _patternFiles.Count > 0
            ? $"图案目录共 {_patternFiles.Count} 张图案"
            : "当前未选择图案目录（将以内置样板图进行 1 组采样验证）";

        string confirmBody =
            $"{sourceInfo}\n" +
            $"• 串口与档位: {SelectedPort} @ {SelectedBaudRate} bps | 目标 {SelectedAdcSps} SPS\n" +
            $"• 差分模式: {(EnableDifferentialSampling ? "开启 (正负模式 ×2)" : "关闭")}\n" +
            $"• 总投影帧数: {totalFrames} 帧（每帧最多采 {SamplesPerFrame} 点，稳定等待 {SettleDelayMs:0.##} ms）\n" +
            $"• 切换频率: {SwitchFrequencyHz:0.##} Hz | 预估耗时: {FormatDuration(TimeSpan.FromSeconds(estSeconds))}\n" +
            $"• CSV 输出目录: {CsvOutputDirectory}\n\n" +
            "确认后将同步 MCU 采样率并在副屏全屏启动正式采样。是否立即开始？";

        if (ConfirmDialogInteraction is not null)
        {
            bool confirmed = await ConfirmDialogInteraction.Invoke(
                "确认开始正式实验采样",
                confirmBody,
                "确认开始",
                false);

            if (!confirmed)
            {
                return;
            }
        }

        StopMTestInternal();
        IsSingleProjectionActive = false;

        DisposeActiveExperimentCsv();
        try
        {
            _activeExperimentCsvWriter = new ExperimentCsvWriter(CsvOutputDirectory, "spi_exp", SamplesPerFrame);
            LastExperimentCsvFilePath = _activeExperimentCsvWriter.FilePath;
        }
        catch (Exception ex)
        {
            AppendExperimentStatus($"创建实验 CSV 文件失败: {ex.Message}");
            return;
        }

        _experimentTotalFrames = totalFrames;
        _experimentCompletedFrames = 0;
        _experimentAccumulatedElapsed = TimeSpan.Zero;
        ExperimentSavedRowsCount = 0;
        UpdateExperimentProgressUi(0, totalFrames, TimeSpan.Zero, "正在与 MCU 同步采样率...");
        AppendExperimentStatus($"已创建实验 CSV: {Path.GetFileName(_activeExperimentCsvWriter.FilePath)}，开始 MCU 握手...");

        await LaunchOrResumeExperimentLoopAsync();
    }

    [RelayCommand(CanExecute = nameof(CanPauseExperiment))]
    public void PauseExperiment()
    {
        PauseExperimentInternal($"已在第 {_experimentCompletedFrames} / {_experimentTotalFrames} 帧手动暂停实验（CSV 已安全保存 {_experimentCompletedFrames} 行，点击“继续实验”可无缝续采）。");
    }

    private void PauseExperimentInternal(string statusReason)
    {
        if (ExperimentState != ExperimentRunState.Running)
        {
            return;
        }

        _experimentCts?.Cancel();
        _serialService.ClearFrameCapture();
        ExperimentState = ExperimentRunState.Paused;
        UpdateSerialStreamModeInfo();
        ExperimentCurrentFrameInfo = $"已暂停 ({_experimentCompletedFrames} / {_experimentTotalFrames} 帧)";
        AppendExperimentStatus(statusReason);
    }

    [RelayCommand(CanExecute = nameof(CanResumeExperiment))]
    private async Task ResumeExperimentAsync()
    {
        if (ExperimentState != ExperimentRunState.Paused)
        {
            return;
        }

        if (!IsSerialOpen)
        {
            AppendExperimentStatus("无法继续实验：MCU 串口仍处于关闭状态，请先在左侧重新打开串口后再点击“继续实验”。");
            return;
        }

        AppendExperimentStatus($"正在从第 {_experimentCompletedFrames + 1} / {_experimentTotalFrames} 帧恢复采样并续写 CSV...");
        await LaunchOrResumeExperimentLoopAsync();
    }

    [RelayCommand(CanExecute = nameof(CanTerminateExperiment))]
    private async Task TerminateExperimentAsync()
    {
        if (ExperimentState == ExperimentRunState.Idle)
        {
            return;
        }

        if (ConfirmDialogInteraction is not null)
        {
            bool confirmed = await ConfirmDialogInteraction.Invoke(
                "确认终止正式实验",
                $"当前已完成并写入 CSV 共 {_experimentCompletedFrames} / {_experimentTotalFrames} 帧。\n确定要终止本次正式实验并关闭副屏投影吗？",
                "确认终止",
                true);

            if (!confirmed)
            {
                return;
            }
        }

        _experimentCts?.Cancel();
        _experimentCts?.Dispose();
        _experimentCts = null;
        _serialService.ClearFrameCapture();

        string savedFile = _activeExperimentCsvWriter?.FilePath ?? "--";
        int savedRows = _activeExperimentCsvWriter?.WrittenRowCount ?? _experimentCompletedFrames;
        DisposeActiveExperimentCsv();

        CloseProjectionScreenInteraction?.Invoke();
        ExperimentState = ExperimentRunState.Idle;
        UpdateSerialStreamModeInfo();
        ExperimentRemainingTimeText = "已终止";
        ExperimentCurrentFrameInfo = $"实验已终止 (共保存 {savedRows} 帧有效数据)";
        AppendExperimentStatus($"正式实验已确认终止。已采集的 {savedRows} 行有效数据已保存在: {Path.GetFileName(savedFile)}");
    }

    private async Task LaunchOrResumeExperimentLoopAsync()
    {
        if (_activeExperimentCsvWriter is null)
        {
            ExperimentState = ExperimentRunState.Idle;
            AppendExperimentStatus("实验 CSV 写入器未初始化，已退回待机状态。");
            return;
        }

        _experimentCts?.Cancel();
        _experimentCts?.Dispose();
        var cts = new CancellationTokenSource();
        _experimentCts = cts;
        var token = cts.Token;

        ExperimentState = ExperimentRunState.Running;
        UpdateSerialStreamModeInfo();

        // 即使勾选了“暂停读取”，正式实验运行期间也自动强制激活串口高速读取解析
        using var activeReadScope = _serialService.AcquireActiveReadingScope();

        var syncResult = await _serialService.ConfigureSpsAsync(SelectedAdcSps, maxRetries: 3, token);
        if (!syncResult.Success)
        {
            ExperimentState = ExperimentRunState.Paused;
            UpdateSerialStreamModeInfo();
            ExperimentCurrentFrameInfo = "MCU SPS 档位握手未通过（已暂停）";
            AppendExperimentStatus($"MCU 握手失败，实验已暂停: {syncResult.Message}。请检查下位机后点击“继续实验”或“终止实验”。");
            return;
        }

        var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
        if (projVm is null)
        {
            ExperimentState = ExperimentRunState.Paused;
            UpdateSerialStreamModeInfo();
            AppendExperimentStatus("无法在副显示器打开投影界面 B，实验已暂停。");
            return;
        }

        AppendExperimentStatus($"MCU 同步成功 ({syncResult.ActiveSps} SPS)，正在执行第 {_experimentCompletedFrames + 1} ~ {_experimentTotalFrames} 帧采样...");

        var segmentStopwatch = Stopwatch.StartNew();
        var baseElapsed = _experimentAccumulatedElapsed;
        int startIdx = _experimentCompletedFrames;

        try
        {
            var outcome = await ExecuteAcquisitionLoopAsync(
                projVm,
                _activeExperimentCsvWriter,
                startFrameIndex: startIdx,
                totalFrames: _experimentTotalFrames,
                onFrameSaved: (completed, total, patternId, gotPoints) =>
                {
                    _experimentCompletedFrames = completed;
                    ExperimentSavedRowsCount = _activeExperimentCsvWriter?.WrittenRowCount ?? completed;
                    var totalElapsed = baseElapsed + segmentStopwatch.Elapsed;
                    UpdateExperimentProgressUi(completed, total, totalElapsed, $"{patternId} (实收 {gotPoints}/{SamplesPerFrame} 点)");
                },
                token);

            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;

            if (outcome.ZeroSampleAborted)
            {
                ExperimentState = ExperimentRunState.Paused;
                ExperimentCurrentFrameInfo = $"第 {outcome.FailedFrameIndex + 1} 帧 0 采样点告警（已自动暂停）";
                AppendExperimentStatus(
                    $"告警：第 {outcome.FailedFrameIndex + 1} 帧 ({outcome.FailedPatternId}) 收到 0 个 ADC 采样点（要求至少 1 列有效数据）。实验已自动暂停且未写入空行；检查后点击“继续实验”将重采该帧。");
                return;
            }

            if (!token.IsCancellationRequested)
            {
                string finalCsvPath = _activeExperimentCsvWriter.FilePath;
                int finalRows = _activeExperimentCsvWriter.WrittenRowCount;
                DisposeActiveExperimentCsv();

                UpdateExperimentProgressUi(
                    _experimentTotalFrames,
                    _experimentTotalFrames,
                    _experimentAccumulatedElapsed,
                    "全部采样图案投射与 CSV 落盘完成");

                CloseProjectionScreenInteraction?.Invoke();
                ExperimentState = ExperimentRunState.Idle;
                ExperimentRemainingTimeText = "00分 00.0秒 (完成)";
                AppendExperimentStatus(
                    $"正式实验采样全部完成！共保存 {finalRows} 行有效数据，总耗时 {FormatDuration(_experimentAccumulatedElapsed)}，文件: {finalCsvPath}");
            }
        }
        catch (OperationCanceledException)
        {
            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;
        }
        catch (Exception ex)
        {
            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;
            ExperimentState = ExperimentRunState.Paused;
            ExperimentCurrentFrameInfo = "运行异常已自动暂停";
            AppendExperimentStatus($"实验过程遇到异常已自动暂停: {ex.Message}");
        }
        finally
        {
            _serialService.ClearFrameCapture();
            UpdateSerialStreamModeInfo();
        }
    }

    private void DisposeActiveExperimentCsv()
    {
        _activeExperimentCsvWriter?.Dispose();
        _activeExperimentCsvWriter = null;
    }

    private void UpdateExperimentProgressUi(int completedFrames, int totalFrames, TimeSpan elapsed, string currentDesc)
    {
        double pct = totalFrames > 0 ? (completedFrames * 100.0 / totalFrames) : 0.0;
        ExperimentProgressPercent = pct;
        ExperimentProgressDetailText = $"{completedFrames} / {totalFrames} 帧 ({pct:F1}%)";
        ExperimentElapsedTimeText = FormatDuration(elapsed);
        ExperimentCurrentFrameInfo = currentDesc;

        int remainingFrames = Math.Max(0, totalFrames - completedFrames);
        double remainingSec = (double)(remainingFrames / Math.Max(0.01m, SwitchFrequencyHz));
        ExperimentRemainingTimeText = FormatDuration(TimeSpan.FromSeconds(remainingSec));
    }

    private readonly record struct AcquisitionLoopOutcome(
        bool ZeroSampleAborted,
        int FailedFrameIndex,
        string FailedPatternId);

    private async Task<AcquisitionLoopOutcome> ExecuteAcquisitionLoopAsync(
        ProjectionViewModel projVm,
        ExperimentCsvWriter csvWriter,
        int startFrameIndex,
        int totalFrames,
        Action<int, int, string, int> onFrameSaved,
        CancellationToken token)
    {
        decimal freq = Math.Max(0.01m, SwitchFrequencyHz);
        double framePeriodMs = (double)(1000.0m / freq);
        double settleMs = Math.Min((double)SettleDelayMs, Math.Max(0.0, framePeriodMs - 0.5));
        double adcPointMs = (double)GetAdcPeriodMs();
        TimeSpan zeroPointGraceTimeout = TimeSpan.FromMilliseconds(Math.Max(25.0, adcPointMs * 1.5));

        int targetPoints = Math.Max(1, SamplesPerFrame);
        bool diff = EnableDifferentialSampling;
        var files = _patternFiles;
        var frameClock = Stopwatch.StartNew();

        for (int step = startFrameIndex; step < totalFrames; step++)
        {
            token.ThrowIfCancellationRequested();
            frameClock.Restart();

            _serialService.ClearFrameCapture();

            bool isNegativeFrame = diff && (step % 2 == 1);
            int patternIdx = diff ? (step / 2) : step;
            string diffSuffix = diff ? (isNegativeFrame ? "-" : "+") : string.Empty;
            string csvPatternId;

            if (files.Count > 0)
            {
                var filePath = files[patternIdx % files.Count];
                projVm.SetPatternFromFile(filePath, invert: isNegativeFrame);
                csvPatternId = Path.GetFileName(filePath) + diffSuffix;
            }
            else
            {
                projVm.LoadSamplePattern(invert: isNegativeFrame);
                csvPatternId = $"sample_pattern_{patternIdx + 1:D4}{diffSuffix}";
            }

            if (settleMs > 0.2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(settleMs), token);
            }

            _serialService.BeginFrameSampleCapture(targetPoints);

            double remainingFrameMs = framePeriodMs - frameClock.Elapsed.TotalMilliseconds;
            if (remainingFrameMs > 0.5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(remainingFrameMs), token);
            }

            if (_serialService.GetCapturedSampleCount() == 0)
            {
                await _serialService.WaitForAtLeastOneSampleAsync(zeroPointGraceTimeout, token);
            }

            short[] samples = _serialService.EndFrameSampleCapture();

            if (samples.Length == 0)
            {
                return new AcquisitionLoopOutcome(
                    ZeroSampleAborted: true,
                    FailedFrameIndex: step,
                    FailedPatternId: csvPatternId);
            }

            csvWriter.WriteFrameRow(csvPatternId, samples);
            onFrameSaved(step + 1, totalFrames, csvPatternId, samples.Length);
        }

        return new AcquisitionLoopOutcome(false, -1, string.Empty);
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
            IsSingleProjectionActive = false;
            CloseProjectionScreenInteraction?.Invoke();
            UpdateTestFrameLabel();
            SetupGuideMessage = "已通过副屏 Esc 关闭单次投影测试。";
        }
    }

    [RelayCommand]
    private void RefreshScreens()
    {
        RefreshScreensInteraction?.Invoke();
    }

    public void Dispose()
    {
        _uiRefreshTimer.Stop();
        _previewLoadCts?.Cancel();
        _previewLoadCts?.Dispose();
        _safetyPopupDebounceCts?.Cancel();
        _safetyPopupDebounceCts?.Dispose();
        _mTestCts?.Cancel();
        _mTestCts?.Dispose();
        _experimentCts?.Cancel();
        _experimentCts?.Dispose();

        DisposeActiveExperimentCsv();
        ClearPreviewThumbnails();

        _serialService.ErrorOccurred -= OnSerialErrorOccurred;
        _serialService.Dispose();
    }
}
