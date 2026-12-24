using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaSpi.Models;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 6：分页 6 图点击单次投影（按步骤 4 稳定延迟与点数单次采集 ADC 后立即释放资源）
/// 与后台 M 次真实采样批量 CSV 写入测试。
/// </summary>
public partial class MainViewModel
{
    private const int MaxMTestDisplayRows = 2000;
    private const int SingleTestPreviewPageSize = 6;

    private readonly record struct MTestProgressSnapshot(
        bool HasProgress,
        int Completed,
        int Total,
        int SampleCountN,
        int AttemptsUsed,
        double LastMeanMs,
        TimeSpan Elapsed,
        double RemainingSeconds,
        string CurrentFrameDesc,
        string CsvFileName,
        int CsvWritten,
        int CsvFlushed,
        int CsvPending);

    private readonly object _mTestStateLock = new();
    private CancellationTokenSource? _mTestCts;
    private CancellationTokenSource? _singleShotCts;
    private CancellationTokenSource? _singleTestPreviewCts;
    private bool _suppressSingleTestPageReload;
    private bool _singleTestPreviewDirty = true;

    private readonly List<string> _mTestSampleLines = new(256);
    private int _mTestTotalRecordedRows;
    private long _mTestSnapshotVersion;
    private long _mTestRenderedVersion = -1;
    private MTestProgressSnapshot _mTestProgressSnapshot;

    public bool IsAnyTestActive => IsSingleProjectionActive || IsMTestRunning;

    public ObservableCollection<PatternPreviewItem> SingleTestPreviewPatterns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyTestActive))]
    [NotifyPropertyChangedFor(nameof(NavStep5Summary))]
    [NotifyCanExecuteChangedFor(nameof(CloseSingleProjectionCommand))]
    public partial bool IsSingleProjectionActive { get; set; }

    [ObservableProperty]
    public partial bool IsSingleShotCapturing { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SingleTestPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(SingleTestPreviewNextPageCommand))]
    public partial int SingleTestPreviewPageIndex { get; set; } = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SingleTestPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(SingleTestPreviewNextPageCommand))]
    public partial int SingleTestPreviewTotalPages { get; set; } = 1;

    [ObservableProperty]
    public partial string SingleTestPreviewRangeText { get; set; } = "内置样板图 (1 张)";

    [ObservableProperty]
    public partial string SingleTestActivePatternHint { get; set; } =
        "提示：点击上方任意缩略图投射至副屏，并按步骤 4 稳定等待时间与次数 N 触发一次 0x41 均值采集";

    [ObservableProperty]
    public partial string SingleTestAdcResultText { get; set; } =
        "尚未执行单次采集";

    [ObservableProperty]
    public partial string TestCsvOutputDirectory { get; set; } =
        Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "test");

    [ObservableProperty]
    public partial int TestSampleCountM { get; set; } = 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MTestButtonText))]
    [NotifyPropertyChangedFor(nameof(CanEditParametersAndIdle))]
    [NotifyPropertyChangedFor(nameof(IsAnyTestActive))]
    [NotifyPropertyChangedFor(nameof(NavStep5Summary))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProjectionSetupTestCommand))]
    public partial bool IsMTestRunning { get; set; }

    public string MTestButtonText => IsMTestRunning ? "停止多次采样测试" : "开始多次采样测试";

    [ObservableProperty]
    public partial string TestStatusBadge { get; set; } = "测试待机";

    [ObservableProperty]
    public partial double TestProgressPercent { get; set; }

    [ObservableProperty]
    public partial string TestProgressDetailText { get; set; } = "0 / 0 帧 (0.0%)";

    [ObservableProperty]
    public partial string TestRemainingTimeText { get; set; } = "--";

    [ObservableProperty]
    public partial string TestElapsedTimeText { get; set; } = "00分 00.0秒";

    [ObservableProperty]
    public partial string TestCurrentFrameInfo { get; set; } = "等待启动多次采样测试...";

    [ObservableProperty]
    public partial string TestCsvStatusText { get; set; } = "测试 CSV: 尚未运行多次采样测试";

    [ObservableProperty]
    public partial string MTestSampleResultsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MTestSampleCountSummary { get; set; } = "共 0 条记录";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenLastTestCsvCommand))]
    public partial string? LastTestCsvFilePath { get; set; }

    partial void OnIsSingleProjectionActiveChanged(bool value)
    {
        UpdateSerialStreamModeInfo();
    }

    partial void OnSingleTestPreviewPageIndexChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, Math.Max(1, SingleTestPreviewTotalPages));
        if (clamped != value)
        {
            SingleTestPreviewPageIndex = clamped;
            return;
        }

        UpdateSingleTestPreviewRangeLabel();
        if (!_suppressSingleTestPageReload && SelectedPage == DashboardPage.SamplingTest)
        {
            ScheduleSingleTestPreviewPageLoad(debounceMs: 120);
        }
    }

    private bool CanSingleTestPreviewPrevPage() => SingleTestPreviewPageIndex > 1;
    private bool CanSingleTestPreviewNextPage() => SingleTestPreviewPageIndex < SingleTestPreviewTotalPages;

    [RelayCommand(CanExecute = nameof(CanSingleTestPreviewPrevPage))]
    private void SingleTestPreviewPrevPage()
    {
        if (SingleTestPreviewPageIndex > 1)
        {
            SingleTestPreviewPageIndex--;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSingleTestPreviewNextPage))]
    private void SingleTestPreviewNextPage()
    {
        if (SingleTestPreviewPageIndex < SingleTestPreviewTotalPages)
        {
            SingleTestPreviewPageIndex++;
        }
    }

    [RelayCommand]
    private void LoadSingleTestPreviewPage()
    {
        ScheduleSingleTestPreviewPageLoad(debounceMs: 0);
    }

    internal void NotifyPatternFilesChangedForSamplingTest()
    {
        int totalFiles = _patternFiles.Count;
        _suppressSingleTestPageReload = true;
        try
        {
            SingleTestPreviewTotalPages = totalFiles > 0
                ? Math.Max(1, (totalFiles + SingleTestPreviewPageSize - 1) / SingleTestPreviewPageSize)
                : 1;
            SingleTestPreviewPageIndex = 1;
        }
        finally
        {
            _suppressSingleTestPageReload = false;
        }

        UpdateSingleTestPreviewRangeLabel();
        _singleTestPreviewDirty = true;

        if (SelectedPage == DashboardPage.SamplingTest)
        {
            ScheduleSingleTestPreviewPageLoad(debounceMs: 0);
        }
    }

    internal void EnsureSingleTestPreviewLoadedIfDirty()
    {
        if (_singleTestPreviewDirty)
        {
            ScheduleSingleTestPreviewPageLoad(debounceMs: 0);
        }
    }

    private void UpdateSingleTestPreviewRangeLabel()
    {
        int totalFiles = _patternFiles.Count;
        if (totalFiles <= 0)
        {
            SingleTestPreviewRangeText = "内置样板图 (1 张)";
            return;
        }

        int start = (SingleTestPreviewPageIndex - 1) * SingleTestPreviewPageSize + 1;
        int end = Math.Min(totalFiles, start + SingleTestPreviewPageSize - 1);
        SingleTestPreviewRangeText = $"第 {start}~{end} / {totalFiles} 张";
    }

    private void ScheduleSingleTestPreviewPageLoad(int debounceMs)
    {
        _singleTestPreviewCts?.Cancel();
        _singleTestPreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _singleTestPreviewCts = cts;
        var token = cts.Token;

        int pageIndex = SingleTestPreviewPageIndex;
        int startIdx = (pageIndex - 1) * SingleTestPreviewPageSize;
        var pageTargets = _patternFiles.Count > 0
            ? _patternFiles
                .Skip(startIdx)
                .Take(SingleTestPreviewPageSize)
                .Select((path, offset) => (PatternIndex: startIdx + offset, FilePath: path))
                .ToList()
            : null;

        _ = LoadSingleTestPreviewPageAsync(pageTargets, debounceMs, token);
    }

    private async Task LoadSingleTestPreviewPageAsync(
        List<(int PatternIndex, string FilePath)>? targets,
        int debounceMs,
        CancellationToken token)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, token);
            }

            var loaded = await Task.Run(() =>
            {
                var list = new List<PatternPreviewItem>(targets?.Count ?? 1);
                if (targets is null || targets.Count == 0)
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
                    var thumb = Bitmap.DecodeToWidth(stream, 220, BitmapInterpolationMode.MediumQuality);
                    list.Add(new PatternPreviewItem
                    {
                        IndexLabel = "#1 样板",
                        FileName = "内置校准样板图",
                        Thumbnail = thumb,
                        PatternIndex = 0,
                        FilePath = null,
                        IsBuiltInSample = true
                    });
                    return list;
                }

                foreach (var (patternIndex, filePath) in targets)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var fs = File.OpenRead(filePath);
                        var thumb = Bitmap.DecodeToWidth(fs, 220, BitmapInterpolationMode.MediumQuality);
                        list.Add(new PatternPreviewItem
                        {
                            IndexLabel = $"#{patternIndex + 1}",
                            FileName = Path.GetFileName(filePath),
                            Thumbnail = thumb,
                            PatternIndex = patternIndex,
                            FilePath = filePath,
                            IsBuiltInSample = false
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
                foreach (var item in loaded) item.Dispose();
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested)
                {
                    foreach (var item in loaded) item.Dispose();
                    return;
                }

                ClearSingleTestPreviewThumbnails();
                foreach (var item in loaded)
                {
                    SingleTestPreviewPatterns.Add(item);
                }
                _singleTestPreviewDirty = false;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // 忽略过期翻页任务
        }
    }

    private void ClearSingleTestPreviewThumbnails()
    {
        foreach (var item in SingleTestPreviewPatterns)
        {
            item.Dispose();
        }
        SingleTestPreviewPatterns.Clear();
    }

    private void OnSamplingTestUiTick(object? sender, EventArgs e)
    {
        RefreshSamplingTestPageUi(force: false);
    }

    internal void RefreshSamplingTestPageUi(bool force)
    {
        MTestProgressSnapshot snap;
        bool hasNewMTest;
        string? renderedResults = null;
        string? renderedSummary = null;

        lock (_mTestStateLock)
        {
            hasNewMTest = force || _mTestRenderedVersion != _mTestSnapshotVersion;
            snap = _mTestProgressSnapshot;
            if (hasNewMTest)
            {
                _mTestRenderedVersion = _mTestSnapshotVersion;
                (renderedResults, renderedSummary) = BuildMTestSampleResultsLocked();
            }
        }

        if (!hasNewMTest)
        {
            return;
        }

        if (snap.HasProgress && snap.Total > 0)
        {
            double pct = snap.Completed * 100.0 / snap.Total;
            TestProgressPercent = pct;
            TestProgressDetailText = $"{snap.Completed} / {snap.Total} 帧 ({pct:F1}%) · N={snap.SampleCountN} · {snap.LastMeanMs:F0}ms (尝试{snap.AttemptsUsed}次)";
            TestElapsedTimeText = FormatDuration(snap.Elapsed);
            TestCurrentFrameInfo = snap.CurrentFrameDesc;
            if (IsMTestRunning)
            {
                TestRemainingTimeText = FormatDuration(TimeSpan.FromSeconds(snap.RemainingSeconds));
                TestCsvStatusText =
                    $"批量缓存中: {snap.CsvFileName} (已采 {snap.CsvWritten} · 已落盘 {snap.CsvFlushed} · 内存 {snap.CsvPending})";
            }
        }

        if (renderedResults is not null && renderedSummary is not null)
        {
            MTestSampleResultsText = renderedResults;
            MTestSampleCountSummary = renderedSummary;
        }
    }

    [RelayCommand]
    private void ClearMTestSampleResults()
    {
        lock (_mTestStateLock)
        {
            _mTestSampleLines.Clear();
            _mTestTotalRecordedRows = 0;
            _mTestSnapshotVersion++;
        }
        RefreshSamplingTestPageUi(force: true);
    }

    [RelayCommand]
    private async Task BrowseTestCsvOutputDirectoryAsync()
    {
        if (PickFolderInteraction is null)
        {
            return;
        }

        var folder = await PickFolderInteraction.Invoke("选择多次采样测试 CSV 保存目录");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            TestCsvOutputDirectory = folder;
            SetupGuideMessage = $"已更新测试数据目录 (test): {folder}";
        }
    }

    [RelayCommand]
    private void OpenTestCsvOutputDirectory()
    {
        string target = string.IsNullOrWhiteSpace(TestCsvOutputDirectory)
            ? Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "test")
            : TestCsvOutputDirectory.Trim();
        try
        {
            Directory.CreateDirectory(target);
            ExperimentCsvWriter.OpenPathInSystemViewer(target);
        }
        catch (Exception ex)
        {
            SetupGuideMessage = $"无法打开测试数据目录 {target}: {ex.Message}";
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

    private bool CanRunTestControls() =>
        ExperimentState == ExperimentRunState.Idle && IsControlSettingsSafe;

    private bool CanCloseSingleProjection() => IsSingleProjectionActive || IsProjectionScreenOpen;

    [RelayCommand(CanExecute = nameof(CanCloseSingleProjection))]
    private void CloseSingleProjection()
    {
        CancelSingleShotCapture();
        IsSingleProjectionActive = false;
        CloseProjectionScreenInteraction?.Invoke();
        SingleTestActivePatternHint = "副屏投影已关闭；点击下方任意预览图可再次投射并单次采集";
        SetupGuideMessage = "已关闭副屏单次投影测试。";
    }

    internal void CancelSingleShotCapture()
    {
        _singleShotCts?.Cancel();
        _singleShotCts?.Dispose();
        _singleShotCts = null;
        IsSingleShotCapturing = false;
    }

    [RelayCommand(CanExecute = nameof(CanRunTestControls))]
    private async Task ProjectSinglePreviewItemAsync(PatternPreviewItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (!IsControlSettingsSafe)
        {
            await CommitAndCheckControlSettingsAsync(forcePopup: true);
            return;
        }

        if (IsMTestRunning)
        {
            StopMTestInternal();
        }

        IsProjectionSetupTestActive = false;

        CancelSingleShotCapture();
        var cts = new CancellationTokenSource();
        _singleShotCts = cts;
        var token = cts.Token;

        var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
        if (projVm is null)
        {
            SetupGuideMessage = "无法打开副屏投影窗口，请检查显示器连接。";
            return;
        }

        ApplyProjectionLayoutTo(projVm);
        IsSingleProjectionActive = true;

        try
        {
            if (item.IsBuiltInSample || string.IsNullOrEmpty(item.FilePath))
            {
                projVm.LoadSamplePattern(invert: false);
            }
            else
            {
                projVm.SetPatternFromFile(item.FilePath, invert: false);
            }
        }
        catch (Exception ex)
        {
            SingleTestAdcResultText = $"图案加载失败: {ex.Message}";
            SetupGuideMessage = $"加载测试图案失败: {ex.Message}";
            return;
        }

        SingleTestActivePatternHint = $"已投射 {item.IndexLabel} · {item.FileName}";

        if (!IsSerialOpen)
        {
            SingleTestAdcResultText = "图案已投射（串口未打开，未执行单次 ADC 采集）";
            SetupGuideMessage = $"已投射 {item.IndexLabel} ({item.FileName})；如需单次 ADC 读数请先在步骤 2 打开串口。";
            return;
        }

        // 按步骤 4 执行 One-Shot：副屏切图 -> 后台稳定延迟 -> 0x41(N) 请求均值（含 CRC 校验与重试）
        double settleMs = (double)SettleDelayMs;
        ushort targetN = (ushort)Math.Clamp(SamplesPerFrame, 1, ushort.MaxValue);
        byte slaveId = (byte)ModbusSlaveId;
        int timeoutMs = EffectiveSampleTimeoutMs;
        int maxRetries = ModbusMaxRetries;

        IsSingleShotCapturing = true;
        SingleTestAdcResultText = $"单次采集中：稳定延迟 {settleMs:0.##} ms -> 0x41(N={targetN}, 超时 {timeoutMs}ms)...";

        try
        {
            var res = await Task.Run(async () =>
            {
                if (settleMs > 0.2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(settleMs), token).ConfigureAwait(false);
                }

                return await _modbusService.SampleMeanAsync(slaveId, targetN, timeoutMs, maxRetries, token)
                    .ConfigureAwait(false);
            }, token);

            if (token.IsCancellationRequested || !ReferenceEquals(_singleShotCts, cts))
            {
                return;
            }

            if (!res.Success)
            {
                SingleTestAdcResultText = $"单次采集失败 ({res.ErrorKind})：{res.Message}";
                SetupGuideMessage = $"单次投影 {item.IndexLabel} 采集失败：{res.Message}";
            }
            else
            {
                SingleTestAdcResultText =
                    $"均值 {res.MeanAdcRaw:F3} ({res.Voltage:+0.0000;-0.0000;0.0000} V)  [N={targetN} · 稳定 {settleMs:0.##}ms · 耗时 {res.ElapsedMs:F1}ms · 尝试 {res.Attempts}次]";
                SetupGuideMessage =
                    $"已完成 {item.IndexLabel} ({item.FileName}) 单次触发采集: 均值 {res.MeanAdcRaw:F3} ({res.Voltage:+0.0000;-0.0000;0.0000} V)";
            }
        }
        catch (OperationCanceledException)
        {
            // 被新的点击或关闭副屏取消
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_singleShotCts, cts))
            {
                SingleTestAdcResultText = $"单次采集异常: {ex.Message}";
                SetupGuideMessage = $"单次投影采集异常: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_singleShotCts, cts))
            {
                IsSingleShotCapturing = false;
            }
            UpdateSerialStreamModeInfo();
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
            SetupGuideMessage = "无法启动 M 次采样数据测试：请先在「2. ADC串口数据设置」打开串口。";
            TestCsvStatusText = "测试未启动：请先打开 MCU 串口";
            return;
        }

        CancelSingleShotCapture();
        IsProjectionSetupTestActive = false;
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

        ClearMTestSampleResults();
        lock (_mTestStateLock)
        {
            _mTestProgressSnapshot = default;
            _mTestSnapshotVersion++;
        }

        IsMTestRunning = true;
        UpdatePageScopedTimers();
        UpdateSerialStreamModeInfo();
        TestStatusBadge = "多次测试运行中";
        TestProgressPercent = 0;
        TestProgressDetailText = $"0 / {totalSteps} 帧 (0.0%)";
        TestRemainingTimeText = "正在写入速率 (0x06)...";
        TestElapsedTimeText = "00分 00.0秒";
        TestCurrentFrameInfo = "正在下发 0x06 配置采样速率...";
        TestLiveReconstruction.BeginLiveSession("实时采样流 (多次采样测试)");
        SetupGuideMessage = $"M 次测试启动中：正在向从站#{ModbusSlaveId} 下发 0x06 设置 {SelectedAdcSps} SPS...";

        ExperimentCsvWriter? csvWriter = null;
        var testElapsedSw = Stopwatch.StartNew();

        try
        {
            var syncResult = await _modbusService.WriteSpsRateAsync(
                (byte)ModbusSlaveId,
                SelectedAdcSps,
                timeoutMs: 1000,
                maxRetries: ModbusMaxRetries,
                cancellationToken: token);

            if (!syncResult.Success)
            {
                TestStatusBadge = "配置失败";
                TestRemainingTimeText = "0x06 配置失败";
                TestCurrentFrameInfo = "0x06 速率配置未通过";
                TestCsvStatusText = $"速率配置未通过: {syncResult.Message}";
                SetupGuideMessage = $"M 次采样测试终止：{syncResult.Message}";
                return;
            }

            var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
            if (projVm is null)
            {
                TestStatusBadge = "启动失败";
                TestCurrentFrameInfo = "无法打开副屏投影窗口";
                SetupGuideMessage = "无法打开副屏投影窗口，M 次采样测试终止。";
                return;
            }

            ApplyProjectionLayoutTo(projVm);

            int targetNSnapshot = Math.Clamp(SamplesPerFrame, 1, ushort.MaxValue);
            int batchThreshold = Math.Clamp(CsvBatchFlushRows, 10, 10000);
            string testOutDir = string.IsNullOrWhiteSpace(TestCsvOutputDirectory)
                ? Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "test")
                : TestCsvOutputDirectory.Trim();
            csvWriter = new ExperimentCsvWriter(testOutDir, "spi_test", batchThreshold);
            string csvFileName = Path.GetFileName(csvWriter.FilePath);
            LastTestCsvFilePath = csvWriter.FilePath;
            TestCsvStatusText = $"内存缓存中(每 {batchThreshold} 帧批量落盘): {csvFileName}";
            SetupGuideMessage =
                $"0x06 速率配置成功 ({syncResult.ActiveSps} SPS)，后台开始 {totalSteps} 帧 One-Shot 采集 (N={targetNSnapshot}, 每 {batchThreshold} 帧批量写入 {csvFileName})...";

            var outcome = await ExecuteAcquisitionLoopAsync(
                projVm,
                csvWriter,
                startFrameIndex: 0,
                totalFrames: totalSteps,
                onFrameSaved: (completed, total, patternId, res, avgFrameMs) =>
                {
                    double remSec = Math.Max(0.0, (total - completed) * avgFrameMs / 1000.0);
                    RecordMTestSampleLine(
                        completed,
                        total,
                        patternId,
                        res,
                        testElapsedSw.Elapsed,
                        remSec,
                        csvFileName,
                        csvWriter.WrittenRowCount,
                        csvWriter.FlushedRowCount,
                        csvWriter.PendingRowCount);
                },
                token,
                targetReconstructor: TestLiveReconstruction);

            await csvWriter.FlushAsync();

            if (outcome.CommunicationFailed)
            {
                TestLiveReconstruction.RequestFlush("已中断 · 已同步");
                CloseProjectionScreenInteraction?.Invoke();
                TestStatusBadge = "重发耗尽中断";
                TestRemainingTimeText = "重发耗尽中断";
                TestElapsedTimeText = FormatDuration(testElapsedSw.Elapsed);
                TestCurrentFrameInfo = $"第 {outcome.FailedFrameIndex + 1} 帧重发耗尽 ({outcome.FailedPatternId})";
                TestCsvStatusText = $"第 {outcome.FailedFrameIndex + 1} 帧 0x41 失败中断 (已落盘 {csvWriter.FlushedRowCount} 行)";
                SetupGuideMessage = $"M 次测试在第 {outcome.FailedFrameIndex + 1} 帧最大重发次数已耗尽：{outcome.FailureReason}，请检查 MCU 设备！";

                if (WarningDialogInteraction is not null)
                {
                    await WarningDialogInteraction.Invoke(
                        "最大重发次数已耗尽 — 测试已停止",
                        $"M 次采样测试在第 {outcome.FailedFrameIndex + 1} 帧 ({outcome.FailedPatternId}) 连续重发 {ModbusMaxRetries} 次仍失败：\n\n" +
                        $"{outcome.FailureReason}\n\n" +
                        $"已保存的 {csvWriter.FlushedRowCount} 行数据已安全落盘。\n" +
                        "请检查 MCU 设备供电、USB 串口线连接与 ADS1115 I²C 接线后再重新测试。");
                }
            }
            else if (!token.IsCancellationRequested)
            {
                TestLiveReconstruction.RequestFlush("最终解算完成");
                TestStatusBadge = "测试完成";
                TestRemainingTimeText = "00分 00.0秒 (完成)";
                TestElapsedTimeText = FormatDuration(testElapsedSw.Elapsed);
                TestCurrentFrameInfo = $"全部 {totalSteps} 帧测试采集完成（保持末帧）";
                TestCsvStatusText = $"已批量落盘 {csvWriter.FlushedRowCount} 行 ({csvWriter.BatchFlushCount} 批) -> {csvFileName}";
                SetupGuideMessage = $"M 次采样测试完成！共保存 {csvWriter.FlushedRowCount} 行有效 CSV 数据至 {csvWriter.FilePath}（副屏已保持最后一张图像，按 Esc 或点「关闭副屏投影」可关闭）";
            }
            else
            {
                TestLiveReconstruction.RequestFlush("已停止 · 已同步");
                CloseProjectionScreenInteraction?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            TestLiveReconstruction.RequestFlush("已停止 · 已同步");
            TestStatusBadge = "已停止";
            TestElapsedTimeText = FormatDuration(testElapsedSw.Elapsed);
            TestCurrentFrameInfo = "多次采样测试已手动停止";
        }
        catch (Exception ex)
        {
            TestLiveReconstruction.RequestFlush("异常 · 已同步");
            CloseProjectionScreenInteraction?.Invoke();
            TestStatusBadge = "测试异常";
            TestElapsedTimeText = FormatDuration(testElapsedSw.Elapsed);
            TestCurrentFrameInfo = $"测试异常: {ex.Message}";
            TestCsvStatusText = $"测试异常: {ex.Message}";
            SetupGuideMessage = $"M 次采样测试异常: {ex.Message}";
        }
        finally
        {
            if (csvWriter is not null)
            {
                try
                {
                    csvWriter.Flush();
                }
                catch
                {
                    // 忽略收尾刷盘异常
                }
                if (token.IsCancellationRequested)
                {
                    TestCsvStatusText = $"已停止 · 已落盘 {csvWriter.FlushedRowCount} 行 -> {Path.GetFileName(csvWriter.FilePath)}";
                }
                csvWriter.Dispose();
            }

            IsMTestRunning = false;
            RefreshSamplingTestPageUi(force: true);
            UpdatePageScopedTimers();
            UpdateSerialStreamModeInfo();
        }
    }

    private void RecordMTestSampleLine(
        int completed,
        int total,
        string patternId,
        ModbusSampleMeanResult res,
        TimeSpan elapsed,
        double remainingSeconds,
        string csvFileName,
        int csvWritten,
        int csvFlushed,
        int csvPending)
    {
        string line =
            $"#{completed:D4} | {patternId,-34} | 均值: {res.MeanAdcRaw,9:F3} ({res.Voltage:+0.0000;-0.0000;0.0000} V) | N={res.SampleCount} · {res.ElapsedMs:F1}ms · 尝试{res.Attempts}次";
        string currentDesc = $"{patternId} | 均值 {res.MeanAdcRaw:F2} (N={res.SampleCount}, 尝试{res.Attempts}次)";

        lock (_mTestStateLock)
        {
            _mTestTotalRecordedRows++;
            _mTestSampleLines.Add(line);
            if (_mTestSampleLines.Count > MaxMTestDisplayRows)
            {
                _mTestSampleLines.RemoveAt(0);
            }

            _mTestProgressSnapshot = new MTestProgressSnapshot(
                HasProgress: true,
                Completed: completed,
                Total: total,
                SampleCountN: res.SampleCount,
                AttemptsUsed: res.Attempts,
                LastMeanMs: res.ElapsedMs,
                Elapsed: elapsed,
                RemainingSeconds: remainingSeconds,
                CurrentFrameDesc: currentDesc,
                CsvFileName: csvFileName,
                CsvWritten: csvWritten,
                CsvFlushed: csvFlushed,
                CsvPending: csvPending);
            _mTestSnapshotVersion++;
        }
    }

    private (string Text, string Summary) BuildMTestSampleResultsLocked()
    {
        if (_mTestTotalRecordedRows == 0)
        {
            return (string.Empty, "共 0 条记录");
        }

        var sb = new StringBuilder(_mTestSampleLines.Count * 88 + 160);
        if (_mTestTotalRecordedRows > _mTestSampleLines.Count)
        {
            sb.AppendLine($"（仅展示最新 {_mTestSampleLines.Count} / {_mTestTotalRecordedRows} 条，完整数据请打开 CSV）");
        }
        sb.AppendLine("序号  | 采样图案标识                       | 采样数值 (ADC Raw / 电压)");
        sb.AppendLine("------+------------------------------------+----------------------------------------");
        for (int i = 0; i < _mTestSampleLines.Count; i++)
        {
            sb.AppendLine(_mTestSampleLines[i]);
        }

        return (sb.ToString().TrimEnd(), $"共 {_mTestTotalRecordedRows} 条记录");
    }

    private void StopMTestInternal()
    {
        _mTestCts?.Cancel();
        _mTestCts?.Dispose();
        _mTestCts = null;
        TestLiveReconstruction.RequestFlush("已停止 · 已同步");
        IsMTestRunning = false;
        TestStatusBadge = "已停止";
        UpdatePageScopedTimers();
        UpdateSerialStreamModeInfo();
    }

    private void DisposeSamplingTestResources()
    {
        CancelSingleShotCapture();
        _singleTestPreviewCts?.Cancel();
        _singleTestPreviewCts?.Dispose();
        _singleTestPreviewCts = null;
        ClearSingleTestPreviewThumbnails();
    }
}
