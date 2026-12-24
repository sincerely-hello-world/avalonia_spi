using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaSpi.Models;
using AvaloniaSpi.Services;
using AvaloniaSpi.Services.PatternGeneration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 1：投影图案生成（默认实现 Hadamard-Walsh 7 步流程，预留 FSI 傅里叶等扩展方法）。
/// </summary>
public partial class MainViewModel
{
    private CancellationTokenSource? _patternGenCts;
    private CancellationTokenSource? _patternPreviewDebounceCts;
    private int _lastGeneratedFileCount;

    public IReadOnlyList<PatternMethodOption> AvailableGenerationMethods { get; } =
        PatternGeneratorRegistry.MethodOptions;

    public IReadOnlyList<int> AvailableOrderNValues { get; } =
        [8, 16, 32, 64, 128, 256];

    public IReadOnlyList<PatternPolarityModeOption> AvailablePolarityModes { get; } =
        PatternGeneratorRegistry.PolarityModeOptions;

    private const int GenPreviewPageSize = 6;
    private bool _suppressGenPreviewPageReload;
    private bool _genPreviewDirty = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectedMethodImplemented))]
    [NotifyPropertyChangedFor(nameof(CanStartPatternGeneration))]
    [NotifyPropertyChangedFor(nameof(MethodReservedNotice))]
    [NotifyPropertyChangedFor(nameof(NavStep1Summary))]
    [NotifyCanExecuteChangedFor(nameof(GeneratePatternsCommand))]
    public partial PatternMethodOption SelectedGenerationMethodOption { get; set; } =
        PatternGeneratorRegistry.MethodOptions[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedOrderK))]
    [NotifyPropertyChangedFor(nameof(NavStep1Summary))]
    public partial int SelectedOrderN { get; set; } = 64;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PolarityDifferentialHint))]
    public partial PatternPolarityModeOption SelectedPolarityModeOption { get; set; } =
        PatternGeneratorRegistry.PolarityModeOptions[0];

    [ObservableProperty]
    public partial int SelectedPixelScale { get; set; } = 1;

    [ObservableProperty]
    public partial string PatternOutputRootDirectory { get; set; } =
        Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "patterns");

    [ObservableProperty]
    public partial bool CreateTimestampSubfolder { get; set; } = true;

    [ObservableProperty]
    public partial bool AutoSyncGeneratedFolderToStep2 { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditPatternGenParams))]
    [NotifyPropertyChangedFor(nameof(CanStartPatternGeneration))]
    [NotifyPropertyChangedFor(nameof(GeneratePatternsButtonText))]
    [NotifyPropertyChangedFor(nameof(CanEditParametersAndIdle))]
    [NotifyPropertyChangedFor(nameof(NavStep1Summary))]
    [NotifyCanExecuteChangedFor(nameof(GeneratePatternsCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelPatternGenerationCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadGeneratedFolderToStep2Command))]
    public partial bool IsGeneratingPatterns { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep1Summary))]
    public partial bool HasGeneratedPatterns { get; set; }

    [ObservableProperty]
    public partial double GenerationProgressPercent { get; set; }

    [ObservableProperty]
    public partial string GenerationProgressText { get; set; } = "待机（0 / 0）";

    [ObservableProperty]
    public partial string GenerationStatusText { get; set; } =
        "就绪：固定生成 100% 全量基底（1× 像素块，压缩感知子集可由 Python 离线筛选），右侧支持低优先级分页预览。";

    [ObservableProperty]
    public partial string GenerationPlanSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadGeneratedFolderToStep2Command))]
    [NotifyCanExecuteChangedFor(nameof(OpenLastGeneratedFolderCommand))]
    public partial string? LastGeneratedOutputDirectory { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenPreviewNextPageCommand))]
    public partial int GenPreviewPageIndex { get; set; } = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenPreviewNextPageCommand))]
    public partial int GenPreviewTotalPages { get; set; } = 1;

    [ObservableProperty]
    public partial string GenPreviewRangeText { get; set; } = "第 0 张";

    public ObservableCollection<PatternPreviewItem> GeneratedSamplePreviews { get; } = [];

    public int SelectedOrderK => (int)Math.Log2(Math.Max(2, SelectedOrderN));

    public bool IsSelectedMethodImplemented => SelectedGenerationMethodOption.IsImplemented;

    public bool CanEditPatternGenParams => !IsGeneratingPatterns;

    public bool CanStartPatternGeneration =>
        !IsGeneratingPatterns && IsSelectedMethodImplemented;

    public string GeneratePatternsButtonText =>
        IsGeneratingPatterns ? "正在生成..." : "开始批量生成图片";

    public string MethodReservedNotice =>
        IsSelectedMethodImplemented
            ? string.Empty
            : "当前所选方法（FSI 傅里叶）已预留扩展接口，暂未实现；请切换回 Hadamard-Walsh 生成。";

    public string PolarityDifferentialHint =>
        SelectedPolarityModeOption.Mode == PatternOutputPolarityMode.ComplementaryPairs
            ? "联动提示：已导出成对 P+/P- 互补图，步骤 4「差分采样」请保持关闭，避免投影端二次反色。"
            : "联动提示：仅导出正片 P+，如需互补差分采样，请在步骤 4 勾选「差分采样」由程序动态反色。";

    public string NavStep1Summary
    {
        get
        {
            if (IsGeneratingPatterns) return "生成导出中...";
            if (HasGeneratedPatterns) return $"已生成 {_lastGeneratedFileCount} 张";
            if (!IsSelectedMethodImplemented) return "FSI (预留未实现)";
            return $"Walsh {SelectedOrderN}×{SelectedOrderN} · 全量";
        }
    }

    private void InitializePatternGeneration()
    {
        UpdatePatternGenerationPlanSummaryAndResetPage(scheduleIfVisible: true, immediate: true);
    }

    internal void EnsureGenPreviewLoadedIfDirty()
    {
        if (_genPreviewDirty)
        {
            SchedulePatternGenerationPreviewRefresh(immediate: false, delayMs: 120);
        }
    }

    partial void OnSelectedGenerationMethodOptionChanged(PatternMethodOption value)
    {
        UpdatePatternGenerationPlanSummaryAndResetPage(scheduleIfVisible: true, immediate: false);
    }

    partial void OnSelectedOrderNChanged(int value)
    {
        UpdatePatternGenerationPlanSummaryAndResetPage(scheduleIfVisible: true, immediate: false);
    }

    partial void OnSelectedPolarityModeOptionChanged(PatternPolarityModeOption value)
    {
        UpdatePatternGenerationPlanSummaryAndResetPage(scheduleIfVisible: true, immediate: false);
    }

    partial void OnSelectedPixelScaleChanged(int value)
    {
        UpdatePatternGenerationPlanSummaryAndResetPage(scheduleIfVisible: true, immediate: false);
    }

    partial void OnPatternOutputRootDirectoryChanged(string value)
    {
        RefreshPatternFolderPresets();
    }

    partial void OnGenPreviewPageIndexChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, Math.Max(1, GenPreviewTotalPages));
        if (clamped != value)
        {
            GenPreviewPageIndex = clamped;
            return;
        }

        UpdateGenPreviewRangeLabel();
        if (!_suppressGenPreviewPageReload && SelectedPage == DashboardPage.PatternGeneration)
        {
            SchedulePatternGenerationPreviewRefresh(immediate: false, delayMs: 120);
        }
    }

    private bool CanGenPreviewPrevPage() => GenPreviewPageIndex > 1;
    private bool CanGenPreviewNextPage() => GenPreviewPageIndex < GenPreviewTotalPages;

    [RelayCommand(CanExecute = nameof(CanGenPreviewPrevPage))]
    private void GenPreviewPrevPage()
    {
        if (GenPreviewPageIndex > 1)
        {
            GenPreviewPageIndex--;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGenPreviewNextPage))]
    private void GenPreviewNextPage()
    {
        if (GenPreviewPageIndex < GenPreviewTotalPages)
        {
            GenPreviewPageIndex++;
        }
    }

    [RelayCommand]
    private void LoadGenPreviewPage()
    {
        SchedulePatternGenerationPreviewRefresh(immediate: true, delayMs: 0);
    }

    [RelayCommand]
    private async Task BrowsePatternOutputRootAsync()
    {
        if (PickFolderInteraction is null)
        {
            return;
        }

        var folder = await PickFolderInteraction.Invoke("选择投影图案输出根目录");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            PatternOutputRootDirectory = folder;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartPatternGeneration))]
    private async Task GeneratePatternsAsync()
    {
        if (!IsSelectedMethodImplemented)
        {
            GenerationStatusText = "当前方法为预留项，暂不支持生成。";
            return;
        }

        var options = BuildCurrentGenerationOptions();
        _patternGenCts?.Cancel();
        _patternGenCts?.Dispose();
        var cts = new CancellationTokenSource();
        _patternGenCts = cts;
        var token = cts.Token;

        IsGeneratingPatterns = true;
        GenerationProgressPercent = 0;
        GenerationProgressText = "准备中...";
        GenerationStatusText = $"正在按 Hadamard-Walsh 全量生成 {options.OrderN}×{options.OrderN} 投影图案（100% 全测量）...";

        var progress = new Progress<PatternGenerationProgress>(p =>
        {
            double pct = p.TotalFiles > 0 ? (p.CompletedFiles * 100.0 / p.TotalFiles) : 0.0;
            GenerationProgressPercent = pct;
            GenerationProgressText = $"{p.CompletedFiles} / {p.TotalFiles} ({pct:F1}%)";
            if (!string.IsNullOrWhiteSpace(p.CurrentFileName))
            {
                GenerationStatusText = $"正在导出: {p.CurrentFileName}";
            }
        });

        try
        {
            var generator = PatternGeneratorRegistry.GetGenerator(options.Method);
            var result = await generator.GenerateAsync(options, progress, token);

            _lastGeneratedFileCount = result.WrittenImageFiles;
            HasGeneratedPatterns = true;
            LastGeneratedOutputDirectory = result.OutputDirectory;
            GenerationProgressPercent = 100;
            GenerationProgressText = $"{result.WrittenImageFiles} / {result.WrittenImageFiles} (100.0%)";
            GenerationStatusText =
                $"导出完成：共 {result.WrittenImageFiles} 张 PNG + manifest 清单（耗时 {result.Elapsed.TotalSeconds:F2} s） -> {result.OutputDirectory}";

            if (AutoSyncGeneratedFolderToStep2 && ExperimentState == ExperimentRunState.Idle && !IsMTestRunning)
            {
                RefreshPatternFolderPresets(preferredSelectPath: result.OutputDirectory);
                SetupGuideMessage =
                    $"步骤 1 图案生成完成（{result.WrittenImageFiles} 张）并已自动同步至步骤 2；" +
                    (options.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs
                        ? "当前为互补成对图，请保持步骤 4「差分采样」关闭。"
                        : "当前仅正片，如需互补差分请在步骤 4 勾选「差分采样」。");
            }
            else
            {
                RefreshPatternFolderPresets();
                SetupGuideMessage = $"步骤 1 图案生成完成：共 {result.WrittenImageFiles} 张，路径: {result.OutputDirectory}";
            }

            UpdateSetupChecklist();
        }
        catch (OperationCanceledException)
        {
            GenerationStatusText = "已取消批量图案生成任务。";
            GenerationProgressText = "已取消";
            SetupGuideMessage = "已取消步骤 1 图案批量生成。";
        }
        catch (Exception ex)
        {
            GenerationStatusText = $"生成失败: {ex.Message}";
            GenerationProgressText = "异常中断";
            SetupGuideMessage = $"步骤 1 生成投影图案失败: {ex.Message}";
        }
        finally
        {
            IsGeneratingPatterns = false;
        }
    }

    private bool CanCancelPatternGeneration() => IsGeneratingPatterns;

    [RelayCommand(CanExecute = nameof(CanCancelPatternGeneration))]
    private void CancelPatternGeneration()
    {
        _patternGenCts?.Cancel();
    }

    private bool CanLoadGeneratedFolderToStep2() =>
        !IsGeneratingPatterns && !string.IsNullOrWhiteSpace(LastGeneratedOutputDirectory) && Directory.Exists(LastGeneratedOutputDirectory);

    [RelayCommand(CanExecute = nameof(CanLoadGeneratedFolderToStep2))]
    private void LoadGeneratedFolderToStep2()
    {
        if (string.IsNullOrWhiteSpace(LastGeneratedOutputDirectory))
        {
            return;
        }
        PatternFolderPath = LastGeneratedOutputDirectory;
        SelectedPage = DashboardPage.ProjectionAndPatternSetup;
        SetupGuideMessage = $"已将步骤 1 生成目录载入步骤 3：{LastGeneratedOutputDirectory}";
    }

    private bool CanOpenLastGeneratedFolder() =>
        (!string.IsNullOrWhiteSpace(LastGeneratedOutputDirectory) && Directory.Exists(LastGeneratedOutputDirectory)) ||
        (!string.IsNullOrWhiteSpace(PatternOutputRootDirectory) && Directory.Exists(PatternOutputRootDirectory));

    [RelayCommand]
    private void OpenLastGeneratedFolder()
    {
        string target = !string.IsNullOrWhiteSpace(LastGeneratedOutputDirectory) && Directory.Exists(LastGeneratedOutputDirectory)
            ? LastGeneratedOutputDirectory
            : PatternOutputRootDirectory;
        try
        {
            Directory.CreateDirectory(target);
            ExperimentCsvWriter.OpenPathInSystemViewer(target);
        }
        catch (Exception ex)
        {
            GenerationStatusText = $"打开输出目录失败: {ex.Message}";
        }
    }

    private PatternGenerationOptions BuildCurrentGenerationOptions() => new()
    {
        Method = SelectedGenerationMethodOption.Method,
        OrderN = SelectedOrderN,
        SamplingRatePercent = 100.0m,
        SubsetStrategy = PatternSubsetStrategy.LowFrequencyZigZag,
        PolarityMode = SelectedPolarityModeOption.Mode,
        PixelScale = 1,
        OutputRootDirectory = PatternOutputRootDirectory,
        CreateTimestampSubfolder = CreateTimestampSubfolder
    };

    private int ComputeEstimatedOutputFileCount()
    {
        if (!IsSelectedMethodImplemented)
        {
            return 0;
        }
        int totalBases = SelectedOrderN * SelectedOrderN;
        int framesPerBasis = SelectedPolarityModeOption.Mode == PatternOutputPolarityMode.ComplementaryPairs ? 2 : 1;
        return totalBases * framesPerBasis;
    }

    private void UpdateGenPreviewRangeLabel()
    {
        int totalFiles = ComputeEstimatedOutputFileCount();
        if (totalFiles <= 0)
        {
            GenPreviewRangeText = "第 0 张";
            return;
        }

        int start = (GenPreviewPageIndex - 1) * GenPreviewPageSize + 1;
        int end = Math.Min(totalFiles, start + GenPreviewPageSize - 1);
        GenPreviewRangeText = $"第 {start}~{end} / {totalFiles} 张";
    }

    private void UpdatePatternGenerationPlanSummaryAndResetPage(bool scheduleIfVisible, bool immediate)
    {
        if (!IsSelectedMethodImplemented)
        {
            _suppressGenPreviewPageReload = true;
            try
            {
                GenPreviewTotalPages = 1;
                GenPreviewPageIndex = 1;
            }
            finally
            {
                _suppressGenPreviewPageReload = false;
            }
            GenPreviewRangeText = "第 0 张";
            ClearGeneratedSamplePreviews();
            GenerationPlanSummaryText =
                "方法：FSI 傅里叶方法（预留，暂未实现）\n" +
                "状态：当前版本仅完成可扩展接口预留，请切换回「Hadamard-Walsh（默认）」生成投影图案。";
            _genPreviewDirty = false;
            return;
        }

        int n = SelectedOrderN;
        int totalBases = n * n;
        int framesPerBasis = SelectedPolarityModeOption.Mode == PatternOutputPolarityMode.ComplementaryPairs ? 2 : 1;
        int totalFiles = totalBases * framesPerBasis;
        int scale = Math.Max(1, SelectedPixelScale);

        _suppressGenPreviewPageReload = true;
        try
        {
            GenPreviewTotalPages = Math.Max(1, (totalFiles + GenPreviewPageSize - 1) / GenPreviewPageSize);
            GenPreviewPageIndex = 1;
        }
        finally
        {
            _suppressGenPreviewPageReload = false;
        }
        UpdateGenPreviewRangeLabel();

        string polarityDesc = SelectedPolarityModeOption.Mode == PatternOutputPolarityMode.ComplementaryPairs
            ? "互补成对 P+ / P-（每基底 2 张，步骤 4 差分请关闭）"
            : "仅输出正片 P+（每基底 1 张，可配合步骤 4 差分开启）";

        GenerationPlanSummaryText =
            $"方法: Hadamard-Walsh | N = {n} (2^{SelectedOrderK}) | 全量基底: {totalBases} (N²，固定 100% 全测量生成，压缩感知子集可由 Python 离线筛选)\n" +
            $"输出模式: {polarityDesc}\n" +
            $"预计导出: {totalFiles} 张 8-bit 纯黑白 PNG ({n * scale}×{n * scale} px，默认 1× 原始尺寸) + pattern_manifest.csv";

        _genPreviewDirty = true;
        if (scheduleIfVisible && SelectedPage == DashboardPage.PatternGeneration)
        {
            SchedulePatternGenerationPreviewRefresh(immediate, delayMs: immediate ? 0 : 350);
        }
    }

    private void SchedulePatternGenerationPreviewRefresh(bool immediate, int delayMs = 350)
    {
        _patternPreviewDebounceCts?.Cancel();
        _patternPreviewDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _patternPreviewDebounceCts = cts;
        var token = cts.Token;

        _ = RefreshPatternGenerationPreviewAsync(immediate, delayMs, token);
    }

    private async Task RefreshPatternGenerationPreviewAsync(bool immediate, int delayMs, CancellationToken token)
    {
        try
        {
            if (!immediate && delayMs > 0)
            {
                await Task.Delay(delayMs, token);
            }

            if (!IsSelectedMethodImplemented)
            {
                ClearGeneratedSamplePreviews();
                _genPreviewDirty = false;
                return;
            }

            var options = BuildCurrentGenerationOptions();
            int requestedPage = GenPreviewPageIndex;

            var payload = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var generator = PatternGeneratorRegistry.GetGenerator(options.Method);
                var plan = generator.BuildPlan(options);
                var samples = HadamardWalshPatternGenerator.BuildSamplePreviewPagePngs(plan, requestedPage, GenPreviewPageSize);
                return (plan, samples);
            }, token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            var (plan, samples) = payload;
            var previewItems = new List<PatternPreviewItem>(samples.Count);
            for (int i = 0; i < samples.Count; i++)
            {
                previewItems.Add(new PatternPreviewItem
                {
                    IndexLabel = samples[i].Label,
                    FileName = samples[i].FileName,
                    Thumbnail = DecodeBitmapFromPngBytes(samples[i].PngBytes)
                });
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested)
                {
                    foreach (var p in previewItems) p.Dispose();
                    return;
                }

                ClearGeneratedSamplePreviews();
                foreach (var item in previewItems)
                {
                    GeneratedSamplePreviews.Add(item);
                }
                _genPreviewDirty = false;

                string polarityDesc = plan.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs
                    ? "互补成对 P+ / P-（每基底 2 张，步骤 4 差分请关闭）"
                    : "仅输出正片 P+（每基底 1 张，可配合步骤 4 差分开启）";

                GenerationPlanSummaryText =
                    $"方法: Hadamard-Walsh | N = {plan.OrderN} (2^{plan.OrderK}) | 全量基底: {plan.TotalBases} (N²，固定 100% 全测量生成，压缩感知子集可由 Python 离线筛选)\n" +
                    $"输出模式: {polarityDesc}\n" +
                    $"预计导出: {plan.TotalOutputFiles} 张 8-bit 纯黑白 PNG ({plan.OutputPixelWidth}×{plan.OutputPixelHeight} px，默认 1× 原始尺寸) + pattern_manifest.csv";
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // 忽略过期预览任务取消
        }
        catch (Exception ex)
        {
            GenerationPlanSummaryText = $"预览计算异常: {ex.Message}";
        }
    }

    private static Bitmap DecodeBitmapFromPngBytes(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    private void ClearGeneratedSamplePreviews()
    {
        foreach (var item in GeneratedSamplePreviews)
        {
            item.Dispose();
        }
        GeneratedSamplePreviews.Clear();
    }

    private void DisposePatternGenerationResources()
    {
        _patternGenCts?.Cancel();
        _patternGenCts?.Dispose();
        _patternGenCts = null;
        _patternPreviewDebounceCts?.Cancel();
        _patternPreviewDebounceCts?.Dispose();
        _patternPreviewDebounceCts = null;
        ClearGeneratedSamplePreviews();
    }
}
