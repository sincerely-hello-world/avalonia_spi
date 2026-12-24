using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Threading.Tasks;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 2（ADC串口数据设置）：Modbus RTU 串口连接、从站地址配置、指令① (0x06 写采样速率)、
/// 指令② (0x41 单次触发采 N 次返回 32-bit float 均值) 以及 50~500ms 定时快照诊断。
/// </summary>
public partial class MainViewModel
{
    private const int MaxSerialLogLines = 100;
    private long _lastRenderedMonitorVersion = -1;
    private SerialDisplayMode _lastRenderedMonitorMode = SerialDisplayMode.ParsedText;

    public ObservableCollection<string> AvailablePorts { get; } = [];

    public IReadOnlyList<int> AvailableBaudRates { get; } =
        [9600, 19200, 38400, 57600, 115200, 230400, 460800];

    public IReadOnlyList<int> AvailableDataBits { get; } = [8, 7, 6, 5];

    public IReadOnlyList<StopBits> AvailableStopBits { get; } =
        [StopBits.One, StopBits.OnePointFive, StopBits.Two];

    public IReadOnlyList<Parity> AvailableParities { get; } =
        [Parity.None, Parity.Odd, Parity.Even, Parity.Mark, Parity.Space];

    public IReadOnlyList<Ads1115SpsOption> AvailableAdcSpsOptions { get; } = Ads1115SpsCatalog.Options;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    public partial string SelectedPort { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    public partial int SelectedBaudRate { get; set; } = 115200;

    [ObservableProperty]
    public partial int SelectedDataBits { get; set; } = 8;

    [ObservableProperty]
    public partial StopBits SelectedStopBits { get; set; } = StopBits.One;

    [ObservableProperty]
    public partial Parity SelectedParity { get; set; } = Parity.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    public partial int ModbusSlaveId { get; set; } = ModbusAdcProtocol.DefaultSlaveId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedAdcSps))]
    public partial Ads1115SpsOption SelectedAdcSpsOption { get; set; } = Ads1115SpsCatalog.DefaultOption;

    public ushort SelectedAdcSps => SelectedAdcSpsOption?.Sps ?? Ads1115SpsCatalog.DefaultSps;

    [ObservableProperty]
    public partial int ManualTestSampleCountN { get; set; } = 400;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyAdcSpsCommand))]
    [NotifyCanExecuteChangedFor(nameof(TriggerOneShotSampleCommand))]
    public partial bool IsManualModbusBusy { get; set; }

    [ObservableProperty]
    public partial string ManualOneShotResultText { get; set; } =
        "尚未执行单次触发（打开串口后可点击「单次触发采样 (0x41)」测试）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SerialToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(CanEditSerialSettings))]
    [NotifyPropertyChangedFor(nameof(NavStep2Summary))]
    [NotifyCanExecuteChangedFor(nameof(ApplyAdcSpsCommand))]
    [NotifyCanExecuteChangedFor(nameof(TriggerOneShotSampleCommand))]
    public partial bool IsSerialOpen { get; set; }

    public string SerialToggleButtonText => IsSerialOpen ? "关闭串口" : "打开串口";
    public bool CanEditSerialSettings => !IsSerialOpen;

    // 二选一：TXT 解析 vs 16进制解析 (HEX)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTxtDisplayMode))]
    public partial bool IsHexDisplayMode { get; set; }

    public bool IsTxtDisplayMode
    {
        get => !IsHexDisplayMode;
        set => IsHexDisplayMode = !value;
    }

    // 暂停定时刷新（仅冻结 UI 定时快照刷新，不影响后台 Modbus 通信）
    [ObservableProperty]
    public partial bool IsUiRefreshPaused { get; set; }

    // 定时刷新周期（固定 50 ~ 500 ms，默认 200 ms，仅打开本页时生效）
    [ObservableProperty]
    public partial int SerialUiRefreshIntervalMs { get; set; } = 200;

    [ObservableProperty]
    public partial IReadOnlyList<string> SerialLogs { get; set; } = [];

    // 底部专属状态栏
    [ObservableProperty]
    public partial string SerialConnectionInfo { get; set; } = "连接状态: 串口未连接";

    [ObservableProperty]
    public partial string SerialStreamModeInfo { get; set; } = "模式: One-Shot 主从 (待机)";

    [ObservableProperty]
    public partial string LatestAdcDisplay { get; set; } = "最新均值: --";

    [ObservableProperty]
    public partial string TransactionStatsDisplay { get; set; } = "事务: 0 | 成功: 0 | 重试: 0";

    partial void OnSelectedBaudRateChanged(int value)
    {
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    partial void OnModbusSlaveIdChanged(int value)
    {
        int clamped = Math.Clamp(value, ModbusAdcProtocol.MinSlaveId, ModbusAdcProtocol.MaxSlaveId);
        if (clamped != value)
        {
            ModbusSlaveId = clamped;
            return;
        }

        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
    }

    partial void OnSelectedAdcSpsOptionChanged(Ads1115SpsOption value)
    {
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
    }

    partial void OnManualTestSampleCountNChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, ushort.MaxValue);
        if (clamped != value)
        {
            ManualTestSampleCountN = clamped;
        }
    }

    partial void OnIsHexDisplayModeChanged(bool value)
    {
        SetupGuideMessage = value
            ? "串口显示格式已切换为：16进制 (HEX) 原始 Modbus RTU 报文"
            : "串口显示格式已切换为：TXT 事务解析";
        if (SelectedPage == DashboardPage.SerialMcu)
        {
            RefreshSerialMcuPage(forceSnapshot: true);
        }
    }

    partial void OnIsUiRefreshPausedChanged(bool value)
    {
        SetSerialMcuPageActive(SelectedPage == DashboardPage.SerialMcu);
        SetupGuideMessage = value
            ? "已勾选「暂停定时刷新」：本页刷新定时器已停止，后台 Modbus 通信不受影响。"
            : $"已取消「暂停定时刷新」：恢复按 {SerialUiRefreshIntervalMs} ms 周期定时刷新快照。";
    }

    partial void OnSerialUiRefreshIntervalMsChanged(int value)
    {
        int clamped = Math.Clamp(value, 50, 500);
        if (clamped != value)
        {
            SerialUiRefreshIntervalMs = clamped;
            return;
        }

        if (_serialMcuRefreshTimer is not null)
        {
            _serialMcuRefreshTimer.Interval = TimeSpan.FromMilliseconds(clamped);
        }
        UpdateSerialStreamModeInfo();
    }

    internal void SetSerialMcuPageActive(bool isActive)
    {
        if (isActive && !IsUiRefreshPaused)
        {
            _serialMcuRefreshTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(SerialUiRefreshIntervalMs, 50, 500));
            if (!_serialMcuRefreshTimer.IsEnabled)
            {
                _serialMcuRefreshTimer.Start();
            }
            RefreshSerialMcuPage(forceSnapshot: true);
        }
        else
        {
            _serialMcuRefreshTimer.Stop();
            UpdateSerialStreamModeInfo();
        }
    }

    private void OnSerialMcuRefreshTick(object? sender, EventArgs e)
    {
        RefreshSerialMcuPage(forceSnapshot: false);
    }

    internal void RefreshSerialMcuPage(bool forceSnapshot)
    {
        UpdateSerialStreamModeInfo();

        if (IsUiRefreshPaused && !forceSnapshot)
        {
            return;
        }

        long totalTx = _modbusService.TotalTransactionCount;
        long okTx = _modbusService.SuccessTransactionCount;
        long retries = _modbusService.TotalRetryCount;
        TransactionStatsDisplay = $"事务: {totalTx} | 成功: {okTx} | 重试: {retries}";

        if (_modbusService.HasLatestMean)
        {
            float raw = _modbusService.LatestMeanAdcRaw;
            double v = _modbusService.LatestVoltage;
            LatestAdcDisplay = $"最新均值: {raw:F3} ({v:+0.0000;-0.0000;0.0000} V)";
        }

        if (forceSnapshot)
        {
            _lastRenderedMonitorVersion = -1;
        }

        var mode = IsHexDisplayMode ? SerialDisplayMode.Hex : SerialDisplayMode.ParsedText;
        if (_modbusService.TryGetMonitorSnapshot(
                ref _lastRenderedMonitorVersion,
                ref _lastRenderedMonitorMode,
                mode,
                MaxSerialLogLines,
                out var lines))
        {
            SerialLogs = lines;
        }
    }

    private void UpdateSerialStreamModeInfo()
    {
        if (!IsSerialOpen)
        {
            SerialStreamModeInfo = "模式: 未连接";
            return;
        }

        if (ExperimentState == ExperimentRunState.Running)
        {
            SerialStreamModeInfo = $"模式: 正式实验采样中 (超时 {EffectiveSampleTimeoutMs}ms)";
            return;
        }

        if (IsMTestRunning)
        {
            SerialStreamModeInfo = $"模式: M 次测试采样中 (超时 {EffectiveSampleTimeoutMs}ms)";
            return;
        }

        if (IsManualModbusBusy)
        {
            SerialStreamModeInfo = "模式: 手动指令执行中...";
            return;
        }

        SerialStreamModeInfo = IsUiRefreshPaused
            ? $"模式: One-Shot 主站待命 · 从站#{ModbusSlaveId} (UI刷新已暂停)"
            : $"模式: One-Shot 主站待命 · 从站#{ModbusSlaveId} ({SerialUiRefreshIntervalMs}ms刷新)";
    }

    [RelayCommand]
    public void RefreshSerialPorts()
    {
        var previous = SelectedPort;
        var ports = ModbusSerialService.GetAvailablePorts();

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
            _modbusService.Close();
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 串口已关闭";
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = "已断开 Modbus RTU 串口连接。";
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
            _modbusService.Open(
                SelectedPort,
                SelectedBaudRate,
                SelectedDataBits,
                SelectedStopBits,
                SelectedParity);

            IsSerialOpen = true;
            SerialConnectionInfo =
                $"已连接: {SelectedPort} @ {SelectedBaudRate} ({SelectedDataBits},{SelectedParity},{(int)SelectedStopBits}) · 从站#{ModbusSlaveId}";
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            SetupGuideMessage =
                $"Modbus RTU 串口 {SelectedPort} 打开成功（默认 {SelectedBaudRate} bps, One-Shot 主从模式，下位机静止待命）。";
            UpdateSetupChecklist();
        }
        catch (Exception ex)
        {
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 打开失败";
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = $"打开串口 {SelectedPort} 失败: {ex.Message}";
            UpdateSetupChecklist();
        }
    }

    private bool CanRunManualModbusCommand() =>
        IsSerialOpen && !IsManualModbusBusy && ExperimentState == ExperimentRunState.Idle && !IsMTestRunning;

    [RelayCommand(CanExecute = nameof(CanRunManualModbusCommand))]
    private async Task ApplyAdcSpsAsync()
    {
        IsManualModbusBusy = true;
        UpdateSerialStreamModeInfo();
        try
        {
            var option = SelectedAdcSpsOption ?? Ads1115SpsCatalog.DefaultOption;
            SetupGuideMessage = $"正在下发指令① (0x06) 配置从站#{ModbusSlaveId} ADS1115 速率 -> {option.Sps} SPS (代码 {option.Code})...";
            var res = await _modbusService.WriteSpsRateAsync(
                (byte)ModbusSlaveId,
                option.Sps,
                timeoutMs: 1000,
                maxRetries: ModbusMaxRetries);

            SetupGuideMessage = res.Message;
            SerialConnectionInfo = res.Success
                ? $"已连接: {SelectedPort} @ {SelectedBaudRate} · 从站#{ModbusSlaveId} · {res.ActiveSps} SPS (代码 {res.RateCode}) 已确认"
                : $"已连接: {SelectedPort} · 0x06 写入失败 ({res.ErrorKind})";

            if (SelectedPage == DashboardPage.SerialMcu)
            {
                RefreshSerialMcuPage(forceSnapshot: true);
            }
        }
        finally
        {
            IsManualModbusBusy = false;
            UpdateSerialStreamModeInfo();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunManualModbusCommand))]
    private async Task TriggerOneShotSampleAsync()
    {
        IsManualModbusBusy = true;
        UpdateSerialStreamModeInfo();
        try
        {
            ushort n = (ushort)Math.Clamp(ManualTestSampleCountN, 1, ushort.MaxValue);
            int timeoutMs = Ads1115SpsCatalog.CalculateRecommendedTimeoutMs(n, SelectedAdcSps, ModbusTimeoutMarginMs);
            ManualOneShotResultText = $"正在执行 0x41(N={n})，动态超时窗口 {timeoutMs} ms...";
            SetupGuideMessage = $"正在下发指令② (0x41) 请求从站#{ModbusSlaveId} 现场采 {n} 次并返回均值（超时 {timeoutMs} ms）...";

            var res = await _modbusService.SampleMeanAsync(
                (byte)ModbusSlaveId,
                n,
                timeoutMs,
                ModbusMaxRetries);

            ManualOneShotResultText = res.Success ? res.Message : $"失败: {res.Message}";
            SetupGuideMessage = res.Success
                ? $"0x41 单次触发成功：{res.Message}"
                : $"0x41 单次触发失败：{res.Message}";

            if (SelectedPage == DashboardPage.SerialMcu)
            {
                RefreshSerialMcuPage(forceSnapshot: true);
            }
        }
        finally
        {
            IsManualModbusBusy = false;
            UpdateSerialStreamModeInfo();
        }
    }

    [RelayCommand]
    private void OpenProtocolDoc()
    {
        OpenProtocolDocInteraction?.Invoke();
    }

    [RelayCommand]
    private void ClearSerialLogs()
    {
        _modbusService.ClearPendingDisplayMessages();
        _lastRenderedMonitorVersion = -1;
        SerialLogs = [];
        LatestAdcDisplay = "最新均值: --";
        if (SelectedPage == DashboardPage.SerialMcu)
        {
            RefreshSerialMcuPage(forceSnapshot: true);
        }
    }

    private void OnModbusErrorOccurred(string error)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _modbusService.Close();
            IsSerialOpen = false;
            SerialConnectionInfo = "连接状态: 异常中断";
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            SetupGuideMessage = error;
            UpdateSetupChecklist();
            HandleSerialUnexpectedDisconnect(error);
        });
    }

    private void DisposeSerialMcuResources()
    {
        // Modbus RTU 无后台连续读取作用域需要额外释放
    }
}
