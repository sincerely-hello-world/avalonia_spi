using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 解耦的可复用实时重建图像预览组件 ViewModel。
/// 不依赖 MainViewModel，可同时接受：
/// 1) 采样过程中的实时流式帧（BeginLiveSession + EnqueueFrame + RequestFlush）；
/// 2) 已采样 CSV 文件 + 当前投影图案集合（LoadFromCsvFileAsync）。
/// </summary>
public partial class LiveReconstructionViewModel : ViewModelBase, IDisposable
{
    private readonly OnlineMeanSuperpositionReconstructor _reconstructor;
    private CancellationTokenSource? _csvFeedCts;
    private byte[]? _lastPngBytes;
    private string? _pendingFinalBadge;
    private bool _suppressSettingsCallback;
    private bool _disposed;
    private int _sessionVersion;

    public IReadOnlyList<ReconstructionAlgorithmOption> AvailableAlgorithms =>
        WalshProgressiveReconstructor.AlgorithmOptions;

    [ObservableProperty]
    public partial string Title { get; set; } = "信息展示 — 实时重建图像预览";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyHint))]
    [NotifyCanExecuteChangedFor(nameof(SavePreviewCommand))]
    public partial Bitmap? PreviewBitmap { get; set; }

    public bool HasPreview => PreviewBitmap is not null;
    public bool ShowEmptyHint => PreviewBitmap is null;

    [ObservableProperty]
    public partial string StatusBadge { get; set; } = "待机";

    [ObservableProperty]
    public partial string SourceSummaryText { get; set; } = "数据源: 等待实时采样或加载 CSV";

    [ObservableProperty]
    public partial string DetailText { get; set; } =
        "已解算: 0 帧 | 分辨率: -- | 耗时: -- | 极差: --";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadFromCsvCommand))]
    public partial bool IsLoadingCsv { get; set; }

    [ObservableProperty]
    public partial ReconstructionAlgorithmOption SelectedAlgorithmOption { get; set; } =
        WalshProgressiveReconstructor.AlgorithmOptions[0];

    [ObservableProperty]
    public partial bool ClipNegativeValues { get; set; } = true;

    // 外部解耦注入委托（均可选）
    public Func<string, string[], Task<string?>>? PickCsvFileInteraction { get; set; }
    public Func<string>? GetSaveDirectory { get; set; }
    public Func<IReadOnlyList<string>>? GetLoadedPatternFiles { get; set; }
    public Func<string?>? GetLoadedPatternFolder { get; set; }
    public Action<string>? StatusMessageCallback { get; set; }
    public Action? SettingsChangedCallback { get; set; }

    public LiveReconstructionViewModel()
    {
        _reconstructor = new OnlineMeanSuperpositionReconstructor(LoadGrayscalePatternFallback)
        {
            Algorithm = SelectedAlgorithmOption.Algorithm,
            ClipNegativeValues = ClipNegativeValues,
            ApplyMildGaussianBlur = false
        };
        _reconstructor.SnapshotReady += OnSnapshotReady;
    }

    partial void OnSelectedAlgorithmOptionChanged(ReconstructionAlgorithmOption value)
    {
        if (_disposed) return;
        _reconstructor.Algorithm = value.Algorithm;
        _reconstructor.RequestRerender();
        if (!_suppressSettingsCallback)
        {
            SettingsChangedCallback?.Invoke();
        }
    }

    partial void OnClipNegativeValuesChanged(bool value)
    {
        if (_disposed) return;
        _reconstructor.ClipNegativeValues = value;
        _reconstructor.RequestRerender();
        if (!_suppressSettingsCallback)
        {
            SettingsChangedCallback?.Invoke();
        }
    }

    public void ApplyAlgorithmSetting(WalshReconstructionAlgorithm algorithm, bool clipNegative)
    {
        _suppressSettingsCallback = true;
        try
        {
            ClipNegativeValues = clipNegative;
            var match = AvailableAlgorithms.FirstOrDefault(o => o.Algorithm == algorithm);
            if (match is not null)
            {
                SelectedAlgorithmOption = match;
            }
        }
        finally
        {
            _suppressSettingsCallback = false;
        }
    }

    public void BeginLiveSession(string sourceLabel, string activeBadge = "低优先级解算中")
    {
        if (_disposed) return;

        CancelCsvFeed();
        Interlocked.Increment(ref _sessionVersion);
        _pendingFinalBadge = null;
        _reconstructor.Reset();
        ClearPreviewBitmapAndState(activeBadge, $"数据源: {sourceLabel}",
            "已解算: 0 帧 | 等待采样帧（每 100 帧或每 2.5 秒低优先级更新）");
    }

    public void EnqueueFrame(ReconstructionFrameInput frame)
    {
        if (_disposed) return;
        _reconstructor.EnqueueFrame(frame);
    }

    public void RequestFlush(string? finalStatusBadge = null)
    {
        if (_disposed) return;
        if (!string.IsNullOrWhiteSpace(finalStatusBadge))
        {
            _pendingFinalBadge = finalStatusBadge;
        }
        _reconstructor.RequestFlush();
    }

    private bool CanLoadFromCsv() => !IsLoadingCsv;

    [RelayCommand(CanExecute = nameof(CanLoadFromCsv))]
    private async Task LoadFromCsvAsync()
    {
        if (PickCsvFileInteraction is null)
        {
            StatusMessageCallback?.Invoke("未配置 CSV 文件选择回调，无法打开文件对话框。");
            return;
        }

        string? csvPath = await PickCsvFileInteraction.Invoke("选择采样 CSV 文件进行重建", ["*.csv"]);
        if (string.IsNullOrWhiteSpace(csvPath))
        {
            return;
        }

        IReadOnlyList<string>? patternFiles = GetLoadedPatternFiles?.Invoke();
        string? patternFolder = GetLoadedPatternFolder?.Invoke();
        await LoadFromCsvFileAsync(csvPath, patternFiles, patternFolder);
    }

    public async Task<CsvProgressiveFeedResult?> LoadFromCsvFileAsync(
        string csvFilePath,
        IReadOnlyList<string>? patternFiles,
        string? patternFolderPath = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(csvFilePath))
        {
            return null;
        }

        CancelCsvFeed();
        var cts = new CancellationTokenSource();
        _csvFeedCts = cts;
        var token = cts.Token;

        int sessionAtStart = Interlocked.Increment(ref _sessionVersion);
        int patternCount = patternFiles?.Count ?? 0;
        string csvName = Path.GetFileName(csvFilePath);

        IsLoadingCsv = true;
        _pendingFinalBadge = "CSV 重建完成";
        ClearPreviewBitmapAndState(
            "CSV 逐步重建中",
            $"数据源: CSV ({csvName}) + 图案集 ({patternCount} 张)",
            "正在后台读取 CSV 并逐步喂入低优先级重建线程...");

        try
        {
            var result = await _reconstructor.FeedFromCsvAsync(
                csvFilePath,
                patternFiles,
                patternFolderPath,
                resetBeforeFeed: true,
                cancellationToken: token);

            if (token.IsCancellationRequested || sessionAtStart != Volatile.Read(ref _sessionVersion))
            {
                return null;
            }

            if (result.EnqueuedFrames == 0)
            {
                _pendingFinalBadge = null;
                StatusBadge = "无匹配帧";
                DetailText = $"已读取 {result.TotalRowsParsed} 行 CSV，但未匹配到可重建的投影图案（请确认已在步骤 3 加载对应图案集合）";
                StatusMessageCallback?.Invoke($"CSV 重建提示: {result.CsvFileName} 未解析到可重建的有效采样行。");
            }
            else
            {
                SourceSummaryText =
                    $"数据源: CSV ({result.CsvFileName}) · 入队 {result.EnqueuedFrames}/{result.TotalRowsParsed} 帧 · 匹配图案文件 {result.MatchedPatternFiles} 张";
                StatusMessageCallback?.Invoke(
                    $"已启动 CSV 逐步重建: {result.CsvFileName}（入队 {result.EnqueuedFrames} 帧，匹配图案 {result.MatchedPatternFiles} 张）");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (sessionAtStart == Volatile.Read(ref _sessionVersion))
            {
                _pendingFinalBadge = null;
                StatusBadge = "加载失败";
                DetailText = $"CSV 加载异常: {ex.Message}";
                StatusMessageCallback?.Invoke($"加载 CSV 重建失败: {ex.Message}");
            }
            return null;
        }
        finally
        {
            if (ReferenceEquals(_csvFeedCts, cts))
            {
                IsLoadingCsv = false;
            }
        }
    }

    private bool CanSavePreview() => _lastPngBytes is { Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanSavePreview))]
    private void SavePreview()
    {
        if (_lastPngBytes is not { Length: > 0 } bytes)
        {
            return;
        }

        try
        {
            string? dir = GetSaveDirectory?.Invoke();
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "data");
            }

            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"spi_recon_preview_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            File.WriteAllBytes(path, bytes);
            StatusMessageCallback?.Invoke($"已保存重建预览图: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            StatusMessageCallback?.Invoke($"保存重建预览图失败: {ex.Message}");
        }
    }

    private void OnSnapshotReady(ReconstructionSnapshot snapshot)
    {
        if (_disposed) return;

        int sessionSnapshot = Volatile.Read(ref _sessionVersion);
        Bitmap? nextBitmap;
        try
        {
            using var ms = new MemoryStream(snapshot.GrayscalePngBytes, writable: false);
            nextBitmap = new Bitmap(ms);
        }
        catch
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || sessionSnapshot != Volatile.Read(ref _sessionVersion))
            {
                nextBitmap.Dispose();
                return;
            }

            _lastPngBytes = snapshot.GrayscalePngBytes;

            var previous = PreviewBitmap;
            PreviewBitmap = nextBitmap;
            previous?.Dispose();

            if (snapshot.IsFinal)
            {
                StatusBadge = string.IsNullOrWhiteSpace(_pendingFinalBadge)
                    ? "最终解算完成"
                    : _pendingFinalBadge;
                _pendingFinalBadge = null;
            }
            else
            {
                StatusBadge = IsLoadingCsv ? "CSV 逐步重建中" : "低优先级解算中";
            }

            double span = snapshot.MaxValue - snapshot.MinValue;
            DetailText =
                $"算法: {snapshot.AlgorithmUsedLabel} | 已解算: {snapshot.ReconstructedFrames} 帧 | 分辨率: {snapshot.Width}×{snapshot.Height} | " +
                $"耗时: {snapshot.LastComputeMs:F1} ms | 极差: {span:F3}";
        });
    }

    private void ClearPreviewBitmapAndState(string statusBadge, string sourceSummary, string detail)
    {
        _lastPngBytes = null;
        var prev = PreviewBitmap;
        PreviewBitmap = null;
        prev?.Dispose();
        StatusBadge = statusBadge;
        SourceSummaryText = sourceSummary;
        DetailText = detail;
    }

    private void CancelCsvFeed()
    {
        _csvFeedCts?.Cancel();
        _csvFeedCts?.Dispose();
        _csvFeedCts = null;
        IsLoadingCsv = false;
    }

    public static (int Width, int Height, byte[] GrayscalePixels)? LoadGrayscalePatternFallback(
        string? filePath,
        bool isBuiltInSample)
    {
        try
        {
            Bitmap bmp;
            if (isBuiltInSample)
            {
                using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
                bmp = new Bitmap(stream);
            }
            else if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                using var fs = File.OpenRead(filePath);
                bmp = new Bitmap(fs);
            }
            else
            {
                return null;
            }

            using (bmp)
            {
                var wb = new WriteableBitmap(bmp.PixelSize, bmp.Dpi, PixelFormat.Bgra8888, AlphaFormat.Unpremul);
                using (wb)
                {
                    using var fb = wb.Lock();
                    bmp.CopyPixels(fb);
                    int w = fb.Size.Width;
                    int h = fb.Size.Height;
                    int totalBytes = fb.RowBytes * h;
                    byte[] raw = new byte[totalBytes];
                    Marshal.Copy(fb.Address, raw, 0, totalBytes);

                    byte[] gray = new byte[w * h];
                    for (int y = 0; y < h; y++)
                    {
                        int srcRow = y * fb.RowBytes;
                        int dstRow = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int idx = srcRow + x * 4;
                            byte b = raw[idx];
                            byte g = raw[idx + 1];
                            byte r = raw[idx + 2];
                            gray[dstRow + x] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                        }
                    }

                    return (w, h, gray);
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCsvFeed();
        _reconstructor.SnapshotReady -= OnSnapshotReady;
        _reconstructor.Dispose();
        _lastPngBytes = null;
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
    }
}
