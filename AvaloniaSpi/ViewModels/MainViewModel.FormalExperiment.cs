using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 7：正式实验采样控制、CSV 落盘、低优先级均值叠加在线重建预览与通用采集循环。
/// </summary>
public partial class MainViewModel
{
    private const int MaxExperimentEventLines = 30;

    private readonly record struct ExperimentProgressSnapshot(
        bool HasData,
        int CompletedFrames,
        int TotalFrames,
        TimeSpan Elapsed,
        double AvgFrameMs,
        string CurrentDesc,
        int WrittenRows,
        int FlushedRows,
        int PendingRows,
        int BatchFlushes);

    private readonly object _experimentSnapshotLock = new();
    private ExperimentProgressSnapshot _experimentSnapshot;

    private CancellationTokenSource? _experimentCts;
    private ExperimentCsvWriter? _activeExperimentCsvWriter;
    private int _experimentTotalFrames;
    private int _experimentCompletedFrames;
    private TimeSpan _experimentAccumulatedElapsed;
    private bool _hasCapturedDarkBaseline;
    private double _experimentDarkBaselineMean;

    public LiveReconstructionViewModel FormalLiveReconstruction { get; } = new()
    {
        Title = "信息展示 — 正式实验实时重建图像预览 (逆 Walsh 渐进 / 基础均值叠加)"
    };

    public LiveReconstructionViewModel TestLiveReconstruction { get; } = new()
    {
        Title = "信息展示 — 多次采样测试实时重建图像预览 (逆 Walsh 渐进 / 基础均值叠加)"
    };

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
    [NotifyCanExecuteChangedFor(nameof(ProjectSinglePreviewItemCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunMTestSamplingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProjectionSetupTestCommand))]
    public partial ExperimentRunState ExperimentState { get; set; } = ExperimentRunState.Idle;

    public bool IsExperimentActive => ExperimentState != ExperimentRunState.Idle;
    public bool IsExperimentRunning => ExperimentState == ExperimentRunState.Running;
    public bool IsExperimentPaused => ExperimentState == ExperimentRunState.Paused;
    public bool CanEditParametersAndIdle => ExperimentState == ExperimentRunState.Idle && !IsMTestRunning && !IsGeneratingPatterns;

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
    public partial int CsvBatchFlushRows { get; set; } = ExperimentCsvWriter.DefaultBatchFlushRowThreshold;

    [ObservableProperty]
    public partial string ExperimentCsvBufferStatusText { get; set; } = "已采 0 行 (已落盘 0 · 内存缓存 0)";

    [ObservableProperty]
    public partial string ExperimentFixedStatusText { get; set; } =
        "正式实验待机中。\n需左侧步骤 4 参数检查通过且打开 Modbus RTU 串口后方可启动；One-Shot 采集均值先缓存至内存，达阈值后交由后台线程批量写入 CSV (Pattern,ADC_Mean)。";

    // 全黑投影背景噪声标定与扣除（相对光强）
    [ObservableProperty]
    public partial bool EnableDarkBackgroundSubtraction { get; set; } = true;

    [ObservableProperty]
    public partial int DarkBackgroundSampleCount { get; set; } = 20;

    [ObservableProperty]
    public partial string DarkBackgroundBaselineText { get; set; } =
        "背景基准: 待采集（启动正式实验时将先投射全黑）";

    public ObservableCollection<string> ExperimentEventLogs { get; } = [];

    partial void OnCsvBatchFlushRowsChanged(int value)
    {
        int clamped = Math.Clamp(value, 10, 10000);
        if (clamped != value)
        {
            CsvBatchFlushRows = clamped;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    private void OnFormalExperimentUiTick(object? sender, EventArgs e)
    {
        RefreshFormalExperimentProgressUi();
    }

    internal void RefreshFormalExperimentProgressUi()
    {
        ExperimentProgressSnapshot snap;
        lock (_experimentSnapshotLock)
        {
            snap = _experimentSnapshot;
        }

        if (!snap.HasData)
        {
            return;
        }

        var writer = _activeExperimentCsvWriter;
        int written = writer?.WrittenRowCount ?? snap.WrittenRows;
        int flushed = writer?.FlushedRowCount ?? snap.FlushedRows;
        int pending = writer?.PendingRowCount ?? snap.PendingRows;
        int batches = writer?.BatchFlushCount ?? snap.BatchFlushes;

        double pct = snap.TotalFrames > 0 ? (snap.CompletedFrames * 100.0 / snap.TotalFrames) : 0.0;
        ExperimentProgressPercent = pct;
        ExperimentProgressDetailText = $"{snap.CompletedFrames} / {snap.TotalFrames} 帧 ({pct:F1}%)";
        ExperimentElapsedTimeText = FormatDuration(snap.Elapsed);
        ExperimentCurrentFrameInfo = snap.CurrentDesc;
        ExperimentSavedRowsCount = written;
        ExperimentCsvBufferStatusText = batches > 0
            ? $"已采 {written} 行 (已落盘 {flushed} · 缓存 {pending} · {batches} 批)"
            : $"已采 {written} 行 (已落盘 {flushed} · 内存缓存 {pending})";

        if (ExperimentState == ExperimentRunState.Running)
        {
            int remainingFrames = Math.Max(0, snap.TotalFrames - snap.CompletedFrames);
            double msPerFrame = snap.AvgFrameMs > 1.0 ? snap.AvgFrameMs : EstimatedFrameDurationMs;
            double remainingSec = remainingFrames * msPerFrame / 1000.0;
            ExperimentRemainingTimeText = FormatDuration(TimeSpan.FromSeconds(remainingSec));
        }
    }

    partial void OnEnableDarkBackgroundSubtractionChanged(bool value)
    {
        if (ExperimentState == ExperimentRunState.Idle)
        {
            DarkBackgroundBaselineText = value
                ? "背景基准: 待采集（启动正式实验时将先投射全黑）"
                : "背景基准: 已关闭（直接记录原始 ADC 数值）";
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    partial void OnDarkBackgroundSampleCountChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, ushort.MaxValue);
        if (clamped != value)
        {
            DarkBackgroundSampleCount = clamped;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    private void InitializeOnlineReconstructor()
    {
        FormalLiveReconstruction.PickCsvFileInteraction = (title, patterns) =>
            PickFileInteraction is null ? Task.FromResult<string?>(null) : PickFileInteraction.Invoke(title, patterns);
        FormalLiveReconstruction.GetSaveDirectory = () => CsvOutputDirectory;
        FormalLiveReconstruction.GetLoadedPatternFiles = () => _patternFiles.ToArray();
        FormalLiveReconstruction.GetLoadedPatternFolder = () => PatternFolderPath;
        FormalLiveReconstruction.StatusMessageCallback = AppendExperimentStatus;
        FormalLiveReconstruction.SettingsChangedCallback = NotifyConfigDirtyIfInitialized;

        TestLiveReconstruction.PickCsvFileInteraction = (title, patterns) =>
            PickFileInteraction is null ? Task.FromResult<string?>(null) : PickFileInteraction.Invoke(title, patterns);
        TestLiveReconstruction.GetSaveDirectory = () =>
            string.IsNullOrWhiteSpace(TestCsvOutputDirectory)
                ? Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "test")
                : TestCsvOutputDirectory.Trim();
        TestLiveReconstruction.GetLoadedPatternFiles = () => _patternFiles.ToArray();
        TestLiveReconstruction.GetLoadedPatternFolder = () => PatternFolderPath;
        TestLiveReconstruction.StatusMessageCallback = msg => SetupGuideMessage = msg;
    }

    private void DisposeOnlineReconstructor()
    {
        FormalLiveReconstruction.Dispose();
        TestLiveReconstruction.Dispose();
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
            AppendExperimentStatus("启动被阻止：步骤 4 控制设置安全检查未通过。");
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
        double estSeconds = totalFrames * EstimatedFrameDurationMs / 1000.0;

        string sourceInfo = _patternFiles.Count > 0
            ? $"图案目录共 {_patternFiles.Count} 张图案"
            : "当前未选择图案目录（将以内置样板图进行 1 组采样验证）";

        string confirmBody =
            $"{sourceInfo}\n" +
            $"• Modbus 链路: {SelectedPort} @ {SelectedBaudRate} bps | 从站 #{ModbusSlaveId}\n" +
            $"• 采样速率 (0x06): {SelectedAdcSps} SPS | 单帧采集次数 (0x41): N = {SamplesPerFrame}\n" +
            $"• 投影区域: {ProjectionRegionWidth}×{ProjectionRegionHeight} px @ ({ProjectionRegionOffsetX},{ProjectionRegionOffsetY}) · 背景 {ProjectionBackgroundHex}\n" +
            $"• 差分模式: {(EnableDifferentialSampling ? "开启 (正负模式 ×2)" : "关闭")}\n" +
            $"• 背景扣除: {(EnableDarkBackgroundSubtraction ? $"开启（先投射全黑触发 0x41(N={DarkBackgroundSampleCount}) 标定背景均值）" : "关闭（直接记录 32-bit 均值）")}\n" +
            $"• 时序与容错: 稳定等待 {SettleDelayMs:0.##} ms | 动态超时 {EffectiveSampleTimeoutMs} ms | 最多重发 {ModbusMaxRetries} 次\n" +
            $"• 总投影帧数: {totalFrames} 帧 | 预估总耗时: {FormatDuration(TimeSpan.FromSeconds(estSeconds))}\n" +
            $"• CSV 输出: Pattern,ADC_Mean（每 {CsvBatchFlushRows} 帧后台批量写入 {CsvOutputDirectory}）\n\n" +
            "确认后将先下发 0x06 设置速率，并在副屏全屏启动 One-Shot 正式采样。是否立即开始？";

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
        IsProjectionSetupTestActive = false;

        DisposeActiveExperimentCsv();
        int batchThreshold = Math.Clamp(CsvBatchFlushRows, 10, 10000);
        try
        {
            _activeExperimentCsvWriter = new ExperimentCsvWriter(CsvOutputDirectory, "spi_exp", batchThreshold);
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
        _hasCapturedDarkBaseline = false;
        _experimentDarkBaselineMean = 0.0;
        DarkBackgroundBaselineText = EnableDarkBackgroundSubtraction
            ? "背景基准: 即将投射全黑采集..."
            : "背景基准: 已关闭（原始 ADC 均值）";
        ExperimentSavedRowsCount = 0;
        ExperimentCsvBufferStatusText = "已采 0 行 (已落盘 0 · 内存缓存 0)";
        FormalLiveReconstruction.BeginLiveSession("实时采样流 (正式实验)");
        RecordExperimentProgressSnapshot(0, totalFrames, TimeSpan.Zero, EstimatedFrameDurationMs, "正在下发 0x06 配置采样速率...", 0, 0, 0, 0);
        RefreshFormalExperimentProgressUi();
        AppendExperimentStatus($"已创建实验 CSV: {Path.GetFileName(_activeExperimentCsvWriter.FilePath)} (Pattern,ADC_Mean, 每 {batchThreshold} 帧批量落盘)，开始下发 0x06 速率指令...");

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
        FormalLiveReconstruction.RequestFlush("已暂停 · 已同步");
        _activeExperimentCsvWriter?.RequestFlush();

        ExperimentState = ExperimentRunState.Paused;
        UpdatePageScopedTimers();
        UpdateSerialStreamModeInfo();
        ExperimentCurrentFrameInfo = $"已暂停 ({_experimentCompletedFrames} / {_experimentTotalFrames} 帧)";
        RefreshFormalExperimentProgressUi();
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
        FormalLiveReconstruction.RequestFlush("最终解算完成");

        string savedFile = _activeExperimentCsvWriter?.FilePath ?? "--";
        if (_activeExperimentCsvWriter is { } terminatingWriter)
        {
            try
            {
                await terminatingWriter.FlushAsync();
            }
            catch (Exception ex)
            {
                AppendExperimentStatus($"终止时刷盘 CSV 异常: {ex.Message}");
            }
        }
        int savedRows = _activeExperimentCsvWriter?.FlushedRowCount ?? _experimentCompletedFrames;
        DisposeActiveExperimentCsv();

        CloseProjectionScreenInteraction?.Invoke();
        ExperimentState = ExperimentRunState.Idle;
        UpdatePageScopedTimers();
        UpdateSerialStreamModeInfo();
        ExperimentRemainingTimeText = "已终止";
        ExperimentCurrentFrameInfo = $"实验已终止 (共落盘 {savedRows} 帧有效数据)";
        ExperimentCsvBufferStatusText = $"已落盘 {savedRows} 行 (已终止)";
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
        UpdatePageScopedTimers();
        UpdateSerialStreamModeInfo();

        var syncResult = await _modbusService.WriteSpsRateAsync(
            (byte)ModbusSlaveId,
            SelectedAdcSps,
            timeoutMs: 1000,
            maxRetries: ModbusMaxRetries,
            cancellationToken: token);

        if (!syncResult.Success)
        {
            ExperimentState = ExperimentRunState.Paused;
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            ExperimentCurrentFrameInfo = "0x06 速率配置未通过（已暂停）";
            AppendExperimentStatus($"0x06 速率配置失败，实验已暂停: {syncResult.Message}。请检查下位机后点击“继续实验”或“终止实验”。");
            return;
        }

        var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
        if (projVm is null)
        {
            ExperimentState = ExperimentRunState.Paused;
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
            AppendExperimentStatus("无法在副显示器打开投影界面 B，实验已暂停。");
            return;
        }

        ApplyProjectionLayoutTo(projVm);
        AppendExperimentStatus($"0x06 速率配置成功 ({syncResult.ActiveSps} SPS)，独立后台线程正在执行第 {_experimentCompletedFrames + 1} ~ {_experimentTotalFrames} 帧 One-Shot 采样...");

        var segmentStopwatch = Stopwatch.StartNew();
        var baseElapsed = _experimentAccumulatedElapsed;
        int startIdx = _experimentCompletedFrames;
        int totalFramesSnapshot = _experimentTotalFrames;
        int targetNSnapshot = Math.Clamp(SamplesPerFrame, 1, ushort.MaxValue);
        var csvWriter = _activeExperimentCsvWriter;

        try
        {
            if (EnableDarkBackgroundSubtraction && !_hasCapturedDarkBaseline)
            {
                bool darkOk = await CaptureDarkBackgroundBaselineAsync(projVm, token);
                if (!darkOk)
                {
                    ExperimentState = ExperimentRunState.Paused;
                    UpdatePageScopedTimers();
                    ExperimentCurrentFrameInfo = "全黑背景采集失败（已暂停）";
                    AppendExperimentStatus("告警：全黑背景噪声 0x41 采集失败，实验已自动暂停；检查连接后点击“继续实验”将重新标定背景。");
                    return;
                }
            }

            FormalLiveReconstruction.StatusBadge = "低优先级解算中";
            var outcome = await ExecuteAcquisitionLoopAsync(
                projVm,
                csvWriter,
                startFrameIndex: startIdx,
                totalFrames: totalFramesSnapshot,
                onFrameSaved: (completed, total, patternId, res, avgFrameMs) =>
                {
                    Volatile.Write(ref _experimentCompletedFrames, completed);
                    var totalElapsed = baseElapsed + segmentStopwatch.Elapsed;
                    RecordExperimentProgressSnapshot(
                        completed,
                        total,
                        totalElapsed,
                        avgFrameMs,
                        $"{patternId} | 均值 {res.MeanAdcRaw:F2} (N={targetNSnapshot}, 尝试{res.Attempts}次)",
                        csvWriter.WrittenRowCount,
                        csvWriter.FlushedRowCount,
                        csvWriter.PendingRowCount,
                        csvWriter.BatchFlushCount);
                },
                token,
                targetReconstructor: FormalLiveReconstruction,
                subtractDarkBaseline: EnableDarkBackgroundSubtraction && _hasCapturedDarkBaseline,
                darkBaselineMean: _experimentDarkBaselineMean);

            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;
            await csvWriter.FlushAsync();

            if (outcome.CommunicationFailed)
            {
                FormalLiveReconstruction.RequestFlush("已暂停 · 已同步");
                ExperimentState = ExperimentRunState.Paused;
                UpdatePageScopedTimers();
                RefreshFormalExperimentProgressUi();
                ExperimentCurrentFrameInfo = $"第 {outcome.FailedFrameIndex + 1} 帧重发耗尽（已暂停 · 请检查 MCU）";
                AppendExperimentStatus(
                    $"告警：第 {outcome.FailedFrameIndex + 1} 帧 ({outcome.FailedPatternId}) 最大重发次数已耗尽：{outcome.FailureReason}。已将现有 {csvWriter.FlushedRowCount} 行数据刷盘并自动暂停，请检查 MCU 设备后点击“继续实验”。");

                if (WarningDialogInteraction is not null)
                {
                    await WarningDialogInteraction.Invoke(
                        "最大重发次数已耗尽 — 实验已暂停",
                        $"正式实验在第 {outcome.FailedFrameIndex + 1} 帧 ({outcome.FailedPatternId}) 连续重发 {ModbusMaxRetries} 次后仍未收到有效应答：\n\n" +
                        $"{outcome.FailureReason}\n\n" +
                        $"已完成并安全落盘：{csvWriter.FlushedRowCount} / {totalFramesSnapshot} 行。\n" +
                        "请检查 MCU 设备（供电、USB 串口线、ADS1115 I²C 接线与复位状态）！\n" +
                        "恢复正常后，点击“继续实验”将从该失败帧幂等重采并续写 CSV。");
                }
                return;
            }

            if (!token.IsCancellationRequested)
            {
                FormalLiveReconstruction.RequestFlush("最终解算完成");
                string finalCsvPath = csvWriter.FilePath;
                int finalRows = csvWriter.FlushedRowCount;
                int finalBatches = csvWriter.BatchFlushCount;
                DisposeActiveExperimentCsv();

                RecordExperimentProgressSnapshot(
                    totalFramesSnapshot,
                    totalFramesSnapshot,
                    _experimentAccumulatedElapsed,
                    0.0,
                    "全部采样图案投射与 CSV 批量落盘完成（副屏已保持最后一张图像，按 Esc 可关闭）",
                    finalRows,
                    finalRows,
                    0,
                    finalBatches);

                ExperimentState = ExperimentRunState.Idle;
                UpdatePageScopedTimers();
                RefreshFormalExperimentProgressUi();
                ExperimentRemainingTimeText = "00分 00.0秒 (完成 · 保持末帧)";
                AppendExperimentStatus(
                    $"正式实验采样全部完成！共批量落盘 {finalRows} 行 ({finalBatches} 批)，总耗时 {FormatDuration(_experimentAccumulatedElapsed)}，副屏已保持最后一张图像（按 Esc 可关闭）。文件: {finalCsvPath}");
            }
        }
        catch (OperationCanceledException)
        {
            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;
            csvWriter.RequestFlush();
            RefreshFormalExperimentProgressUi();
        }
        catch (Exception ex)
        {
            _experimentAccumulatedElapsed = baseElapsed + segmentStopwatch.Elapsed;
            FormalLiveReconstruction.RequestFlush("已暂停 · 已同步");
            try { await csvWriter.FlushAsync(); } catch { }
            ExperimentState = ExperimentRunState.Paused;
            UpdatePageScopedTimers();
            RefreshFormalExperimentProgressUi();
            ExperimentCurrentFrameInfo = "运行异常已自动暂停";
            AppendExperimentStatus($"实验过程遇到异常已自动暂停（已刷盘 {csvWriter.FlushedRowCount} 行）: {ex.Message}");
        }
        finally
        {
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
        }
    }

    private void DisposeActiveExperimentCsv()
    {
        _activeExperimentCsvWriter?.Dispose();
        _activeExperimentCsvWriter = null;
    }

    private void RecordExperimentProgressSnapshot(
        int completedFrames,
        int totalFrames,
        TimeSpan elapsed,
        double avgFrameMs,
        string currentDesc,
        int writtenRows,
        int flushedRows,
        int pendingRows,
        int batchFlushes)
    {
        lock (_experimentSnapshotLock)
        {
            _experimentSnapshot = new ExperimentProgressSnapshot(
                HasData: true,
                CompletedFrames: completedFrames,
                TotalFrames: totalFrames,
                Elapsed: elapsed,
                AvgFrameMs: avgFrameMs,
                CurrentDesc: currentDesc,
                WrittenRows: writtenRows,
                FlushedRows: flushedRows,
                PendingRows: pendingRows,
                BatchFlushes: batchFlushes);
        }
    }

    private async Task<bool> CaptureDarkBackgroundBaselineAsync(ProjectionViewModel projVm, CancellationToken token)
    {
        ushort targetN = (ushort)Math.Clamp(DarkBackgroundSampleCount, 1, ushort.MaxValue);
        byte slaveId = (byte)ModbusSlaveId;
        double settleWaitMs = Math.Max(300.0, (double)SettleDelayMs);
        int timeoutMs = Ads1115SpsCatalog.CalculateRecommendedTimeoutMs(targetN, SelectedAdcSps, ModbusTimeoutMarginMs);
        int maxRetries = ModbusMaxRetries;

        ExperimentCurrentFrameInfo = $"正在投射全黑画面标定背景噪声 (0x41, N={targetN})...";
        DarkBackgroundBaselineText = $"背景基准: 正在全黑标定 (N={targetN})...";
        AppendExperimentStatus($"开始全黑背景噪声标定：副屏已切换为纯黑，等待 {settleWaitMs:0.##} ms 后发 0x41(N={targetN})，超时 {timeoutMs} ms...");

        var darkRes = await Task.Run(async () =>
        {
            await Dispatcher.UIThread.InvokeAsync(() => projVm.ShowSolidBlack(), DispatcherPriority.Send);
            await Task.Delay(TimeSpan.FromMilliseconds(settleWaitMs), token).ConfigureAwait(false);

            var res = await _modbusService.SampleMeanAsync(slaveId, targetN, timeoutMs, maxRetries, token)
                .ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => ApplyProjectionLayoutTo(projVm), DispatcherPriority.Send);
            return res;
        }, token);

        if (!darkRes.Success)
        {
            DarkBackgroundBaselineText = $"背景基准: 采集失败 ({darkRes.ErrorKind})";
            AppendExperimentStatus($"全黑背景噪声标定失败: {darkRes.Message}");
            return false;
        }

        _experimentDarkBaselineMean = darkRes.MeanAdcRaw;
        _hasCapturedDarkBaseline = true;

        DarkBackgroundBaselineText =
            $"已扣除背景: {darkRes.MeanAdcRaw:F3} raw ({darkRes.Voltage:+0.0000;-0.0000;0.0000} V · N={targetN})";
        AppendExperimentStatus(
            $"全黑背景噪声标定完成：均值 {darkRes.MeanAdcRaw:F3} raw ({darkRes.Voltage:+0.0000;-0.0000;0.0000} V, 耗时 {darkRes.ElapsedMs:F1} ms, 尝试 {darkRes.Attempts} 次)。后续采样 CSV 与在线重建将自动扣除该基准。");
        return true;
    }

    private readonly record struct AcquisitionLoopOutcome(
        bool CommunicationFailed,
        int FailedFrameIndex,
        string FailedPatternId,
        string FailureReason);

    private Task<AcquisitionLoopOutcome> ExecuteAcquisitionLoopAsync(
        ProjectionViewModel projVm,
        ExperimentCsvWriter csvWriter,
        int startFrameIndex,
        int totalFrames,
        Action<int, int, string, ModbusSampleMeanResult, double> onFrameSaved,
        CancellationToken token,
        LiveReconstructionViewModel? targetReconstructor = null,
        bool subtractDarkBaseline = false,
        double darkBaselineMean = 0.0)
    {
        // 在启动独立后台线程前快照全部参数，确保数据处理线程与 UI 线程零共享可变状态
        byte slaveId = (byte)ModbusSlaveId;
        ushort targetN = (ushort)Math.Clamp(SamplesPerFrame, 1, ushort.MaxValue);
        double settleMs = Math.Max(0.0, (double)SettleDelayMs);
        int timeoutMs = EffectiveSampleTimeoutMs;
        int maxRetries = ModbusMaxRetries;
        double initialAvgMs = EstimatedFrameDurationMs;
        bool diff = EnableDifferentialSampling;
        string[] files = _patternFiles.ToArray();

        return Task.Run(async () =>
        {
            var frameClock = Stopwatch.StartNew();
            double emaFrameMs = initialAvgMs;

            for (int step = startFrameIndex; step < totalFrames; step++)
            {
                token.ThrowIfCancellationRequested();
                frameClock.Restart();

                bool isNegativeFrame = diff && (step % 2 == 1);
                int patternIdx = diff ? (step / 2) : step;
                string diffSuffix = diff ? (isNegativeFrame ? "-" : "+") : string.Empty;
                string csvPatternId;
                string? currentFilePath = null;
                bool isBuiltInSample = false;

                Bitmap nextBmp;
                if (files.Length > 0)
                {
                    currentFilePath = files[patternIdx % files.Length];
                    nextBmp = ProjectionViewModel.DecodePatternBitmapFromFile(currentFilePath, invert: isNegativeFrame);
                    csvPatternId = Path.GetFileName(currentFilePath) + diffSuffix;
                }
                else
                {
                    isBuiltInSample = true;
                    nextBmp = ProjectionViewModel.DecodeSamplePatternBitmap(invert: isNegativeFrame);
                    csvPatternId = $"sample_pattern_{patternIdx + 1:D4}{diffSuffix}";
                }

                try
                {
                    await Dispatcher.UIThread.InvokeAsync(
                        () => projVm.SwapCurrentPattern(nextBmp),
                        DispatcherPriority.Send);
                }
                catch
                {
                    nextBmp.Dispose();
                    throw;
                }

                if (settleMs > 0.2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(settleMs), token).ConfigureAwait(false);
                }

                var sampleResult = await _modbusService
                    .SampleMeanAsync(slaveId, targetN, timeoutMs, maxRetries, token)
                    .ConfigureAwait(false);

                if (!sampleResult.Success)
                {
                    return new AcquisitionLoopOutcome(
                        CommunicationFailed: true,
                        FailedFrameIndex: step,
                        FailedPatternId: csvPatternId,
                        FailureReason: sampleResult.Message);
                }

                double meanForOutput = subtractDarkBaseline
                    ? sampleResult.MeanAdcRaw - darkBaselineMean
                    : sampleResult.MeanAdcRaw;

                csvWriter.WriteFrameMeanRow(csvPatternId, meanForOutput);

                targetReconstructor?.EnqueueFrame(new ReconstructionFrameInput(
                    currentFilePath,
                    isBuiltInSample,
                    isNegativeFrame,
                    meanForOutput,
                    step + 1));

                double measuredMs = frameClock.Elapsed.TotalMilliseconds;
                emaFrameMs = step == startFrameIndex
                    ? measuredMs
                    : (emaFrameMs * 0.8 + measuredMs * 0.2);

                onFrameSaved(step + 1, totalFrames, csvPatternId, sampleResult, emaFrameMs);
            }

            return new AcquisitionLoopOutcome(false, -1, string.Empty, string.Empty);
        }, token);
    }
}
