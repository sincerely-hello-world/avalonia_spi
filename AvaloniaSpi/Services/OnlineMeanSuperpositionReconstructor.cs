using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaSpi.Services.PatternGeneration;
using MathNet.Numerics.LinearAlgebra;

namespace AvaloniaSpi.Services;

public sealed record CsvProgressiveFeedResult(
    int TotalRowsParsed,
    int MatchedPatternFiles,
    int EnqueuedFrames,
    string CsvFileName);

public readonly record struct ReconstructionFrameInput(
    string? PatternFilePath,
    bool IsBuiltInSamplePattern,
    bool IsInverted,
    double MeanAdcValue,
    int FrameNumber);

public sealed record ReconstructionSnapshot(
    int ReconstructedFrames,
    int Width,
    int Height,
    double MinValue,
    double MaxValue,
    double LastComputeMs,
    byte[] GrayscalePngBytes,
    bool IsFinal,
    string AlgorithmUsedLabel = "基础均值叠加");

/// <summary>
/// 正式实验低优先级在线重建器：同时支持「逆 Walsh 渐进变换」与「基础均值叠加（叠加求平均）」。
/// 运行于 ThreadPriority.BelowNormal 后台线程，每 100 帧或每 2.5 秒触发一次重建预览，
/// 入队完全无锁非阻塞，绝不影响正式实验采集线程。
/// </summary>
public sealed class OnlineMeanSuperpositionReconstructor : IDisposable
{
    public const int MaxWorkingDimension = 256;
    public const int BatchFrameThreshold = 100;
    public static readonly TimeSpan MinUpdateInterval = TimeSpan.FromMilliseconds(2500);

    private readonly Func<string?, bool, (int Width, int Height, byte[] GrayscalePixels)?>? _fallbackImageLoader;
    private readonly ConcurrentQueue<ReconstructionFrameInput> _queue = new();
    private readonly AutoResetEvent _wakeSignal = new(initialState: false);
    private readonly Thread _workerThread;
    private readonly object _flushWaitLock = new();

    private volatile bool _disposed;
    private volatile int _resetVersion;
    private int _appliedResetVersion;
    private volatile bool _flushRequested;
    private int _pendingEnqueuedCount;

    // 可动态调整的重建算法与后处理参数
    private volatile int _algorithmInt = (int)WalshReconstructionAlgorithm.InverseWalshTransform;
    private volatile int _maxSequencyCutoff;
    private volatile bool _clipNegativeValues = true;
    private volatile bool _applyMildGaussianBlur;

    // 以下累加器状态仅由后台工作线程访问
    private int _width;
    private int _height;
    private double[]? _sumWeightedPattern;
    private double[]? _sumPattern;
    private double _sumIntensity;
    private int _frameCount;
    private int _lastRenderedFrameCount;
    private int _framesSinceLastRender;
    private readonly Stopwatch _sinceLastRenderSw = Stopwatch.StartNew();

    // Walsh 渐进系数累加器（当文件名包含 uXXX_vYYY_pos/neg 时自动启用）
    private int _walshOrderN;
    private double[,]? _walshPosSum;
    private int[,]? _walshPosCnt;
    private double[,]? _walshNegSum;
    private int[,]? _walshNegCnt;

    // 缓存上一张解码后的图案（差分采样正/负成对帧共享同文件，免重复解码磁盘）
    private string? _cachedKey;
    private bool _cachedIsBuiltIn;
    private int _cachedWidth;
    private int _cachedHeight;
    private float[]? _cachedNormalized;

    private int _completedFlushEpoch;
    private int _requestedFlushEpoch;

    public WalshReconstructionAlgorithm Algorithm
    {
        get => (WalshReconstructionAlgorithm)_algorithmInt;
        set => _algorithmInt = (int)value;
    }

    public int MaxSequencyCutoff
    {
        get => _maxSequencyCutoff;
        set => _maxSequencyCutoff = Math.Max(0, value);
    }

    public bool ClipNegativeValues
    {
        get => _clipNegativeValues;
        set => _clipNegativeValues = value;
    }

    public bool ApplyMildGaussianBlur
    {
        get => _applyMildGaussianBlur;
        set => _applyMildGaussianBlur = value;
    }

    public event Action<ReconstructionSnapshot>? SnapshotReady;

    public OnlineMeanSuperpositionReconstructor(
        Func<string?, bool, (int Width, int Height, byte[] GrayscalePixels)?>? fallbackImageLoader = null)
    {
        _fallbackImageLoader = fallbackImageLoader;
        _workerThread = new Thread(WorkerLoop)
        {
            Name = "SPI-OnlineReconstruction-LowPrio",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _workerThread.Start();
    }

    public void Reset()
    {
        while (_queue.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _pendingEnqueuedCount, 0);
        _flushRequested = false;
        Interlocked.Increment(ref _resetVersion);
        _wakeSignal.Set();
    }

    /// <summary>
    /// 采集循环调用的非阻塞入队方法（无锁、无磁盘 I/O）。
    /// </summary>
    public void EnqueueFrame(ReconstructionFrameInput frame)
    {
        if (_disposed) return;

        _queue.Enqueue(frame);
        int pending = Interlocked.Increment(ref _pendingEnqueuedCount);
        if (pending >= BatchFrameThreshold || pending == 1)
        {
            _wakeSignal.Set();
        }
    }

    /// <summary>
    /// 请求后台线程在消费完当前队列后立即输出一次最新预览（用于暂停/完成/终止实验或切换算法时）。
    /// </summary>
    public void RequestFlush()
    {
        if (_disposed) return;

        lock (_flushWaitLock)
        {
            _requestedFlushEpoch++;
        }
        _flushRequested = true;
        _wakeSignal.Set();
    }

    /// <summary>
    /// 即使没有新帧入队，也立即用当前累加器按最新算法/后处理重新渲染一帧。
    /// </summary>
    public void RequestRerender()
    {
        if (_disposed) return;
        _lastRenderedFrameCount = -1;
        RequestFlush();
    }

    /// <summary>
    /// 同步等待直到当前已入队帧全部被低优先级线程消费并完成刷新（供自动化自检使用）。
    /// </summary>
    public bool FlushAndWait(TimeSpan timeout)
    {
        if (_disposed) return false;

        int targetEpoch;
        lock (_flushWaitLock)
        {
            _requestedFlushEpoch++;
            targetEpoch = _requestedFlushEpoch;
            _flushRequested = true;
            _wakeSignal.Set();

            var sw = Stopwatch.StartNew();
            while (_completedFlushEpoch < targetEpoch && !_disposed)
            {
                int remaining = (int)(timeout - sw.Elapsed).TotalMilliseconds;
                if (remaining <= 0)
                {
                    return false;
                }
                Monitor.Wait(_flushWaitLock, remaining);
            }
            return _completedFlushEpoch >= targetEpoch;
        }
    }

    /// <summary>
    /// 从已采样的 CSV 文件与投影图案集合异步逐步喂入后台重建线程（保留每 100 帧 / 2.5s 渐进更新机制）。
    /// </summary>
    public Task<CsvProgressiveFeedResult> FeedFromCsvAsync(
        string csvFilePath,
        IReadOnlyList<string>? patternFiles,
        string? patternFolderPath = null,
        bool resetBeforeFeed = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(csvFilePath))
        {
            throw new ArgumentException("CSV 文件路径不能为空。", nameof(csvFilePath));
        }

        if (!File.Exists(csvFilePath))
        {
            throw new FileNotFoundException("未找到指定的 CSV 采样文件。", csvFilePath);
        }

        if (resetBeforeFeed)
        {
            Reset();
        }

        var filesSnapshot = patternFiles is { Count: > 0 }
            ? new List<string>(patternFiles)
            : null;
        string? folderSnapshot = string.IsNullOrWhiteSpace(patternFolderPath)
            ? null
            : patternFolderPath.Trim();

        return Task.Run(() =>
        {
            var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (filesSnapshot is not null)
            {
                foreach (var path in filesSnapshot)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    string name = Path.GetFileName(path);
                    if (!string.IsNullOrEmpty(name))
                    {
                        lookup.TryAdd(name, path);
                    }
                }
            }
            else if (folderSnapshot is not null && Directory.Exists(folderSnapshot))
            {
                var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff"
                };
                try
                {
                    foreach (var path in Directory.EnumerateFiles(folderSnapshot))
                    {
                        if (!supported.Contains(Path.GetExtension(path))) continue;
                        string name = Path.GetFileName(path);
                        if (!string.IsNullOrEmpty(name))
                        {
                            lookup.TryAdd(name, path);
                        }
                    }
                }
                catch
                {
                    // 忽略目录枚举异常，后续仍尝试直接拼接或 Walsh 文件名回退
                }
            }

            int totalRowsParsed = 0;
            int matchedPatternFiles = 0;
            int enqueuedFrames = 0;
            bool isFirstNonEmptyLine = true;

            using var reader = new StreamReader(csvFilePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (isFirstNonEmptyLine)
                {
                    isFirstNonEmptyLine = false;
                    string trimmedHeader = line.Trim();
                    if (trimmedHeader.StartsWith("Pattern,", StringComparison.OrdinalIgnoreCase) ||
                        trimmedHeader.StartsWith("Pattern;", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                string[] parts = line.Split(',');
                if (parts.Length < 2)
                {
                    continue;
                }

                string patternId = parts[0].Trim().Trim('"');
                if (string.IsNullOrEmpty(patternId))
                {
                    continue;
                }

                double meanVal;
                if (parts.Length == 2)
                {
                    if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out meanVal) ||
                        double.IsNaN(meanVal) || double.IsInfinity(meanVal))
                    {
                        continue;
                    }
                }
                else
                {
                    double sum = 0.0;
                    int validCount = 0;
                    for (int i = 1; i < parts.Length; i++)
                    {
                        if (double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                            !double.IsNaN(v) && !double.IsInfinity(v))
                        {
                            sum += v;
                            validCount++;
                        }
                    }
                    if (validCount == 0)
                    {
                        continue;
                    }
                    meanVal = sum / validCount;
                }

                totalRowsParsed++;

                bool isInverted = false;
                string baseName = patternId;
                if (patternId.EndsWith("-", StringComparison.Ordinal))
                {
                    isInverted = true;
                    baseName = patternId[..^1];
                }
                else if (patternId.EndsWith("+", StringComparison.Ordinal))
                {
                    isInverted = false;
                    baseName = patternId[..^1];
                }

                string? resolvedPath = null;
                bool isBuiltInSample = false;

                if (lookup.TryGetValue(baseName, out string? mappedPath) && File.Exists(mappedPath))
                {
                    resolvedPath = mappedPath;
                    matchedPatternFiles++;
                }
                else if (folderSnapshot is not null)
                {
                    string candidate = Path.Combine(folderSnapshot, baseName);
                    if (File.Exists(candidate))
                    {
                        resolvedPath = candidate;
                        matchedPatternFiles++;
                    }
                }

                if (resolvedPath is null)
                {
                    if (baseName.StartsWith("sample_pattern_", StringComparison.OrdinalIgnoreCase))
                    {
                        isBuiltInSample = true;
                    }
                    else if (WalshProgressiveReconstructor.TryParseWalshPatternId(
                                 baseName, isInverted, out _, out _, out _, out _))
                    {
                        resolvedPath = baseName;
                    }
                }

                if (resolvedPath is null && !isBuiltInSample)
                {
                    continue;
                }

                enqueuedFrames++;
                EnqueueFrame(new ReconstructionFrameInput(
                    resolvedPath,
                    isBuiltInSample,
                    isInverted,
                    meanVal,
                    enqueuedFrames));
            }

            RequestFlush();
            return new CsvProgressiveFeedResult(
                TotalRowsParsed: totalRowsParsed,
                MatchedPatternFiles: matchedPatternFiles,
                EnqueuedFrames: enqueuedFrames,
                CsvFileName: Path.GetFileName(csvFilePath));
        }, cancellationToken);
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            try
            {
                CheckAndApplyReset();

                int targetFlushEpoch = Volatile.Read(ref _requestedFlushEpoch);
                bool flushNow = _flushRequested;

                int processedBatch = 0;
                while (_queue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref _pendingEnqueuedCount);
                    if (CheckAndApplyReset())
                    {
                        break;
                    }

                    AccumulateFrame(item);
                    processedBatch++;

                    // 每处理 50 帧主动让出时间片，避免抢占采集或 UI 线程
                    if (processedBatch % 50 == 0)
                    {
                        Thread.Yield();
                    }
                }

                bool reachedFrameThreshold = _framesSinceLastRender >= BatchFrameThreshold;
                bool reachedTimeThreshold = _framesSinceLastRender > 0 && _sinceLastRenderSw.Elapsed >= MinUpdateInterval;
                bool shouldFlush = flushNow && _frameCount > 0 && _frameCount != _lastRenderedFrameCount;

                if (reachedFrameThreshold || reachedTimeThreshold || shouldFlush)
                {
                    var snapshot = RenderSnapshot(isFinal: shouldFlush);
                    if (snapshot is not null)
                    {
                        _lastRenderedFrameCount = _frameCount;
                        _framesSinceLastRender = 0;
                        _sinceLastRenderSw.Restart();
                        SnapshotReady?.Invoke(snapshot);
                    }
                }

                if (flushNow && _queue.IsEmpty)
                {
                    _flushRequested = false;
                    lock (_flushWaitLock)
                    {
                        if (targetFlushEpoch > _completedFlushEpoch)
                        {
                            _completedFlushEpoch = targetFlushEpoch;
                            Monitor.PulseAll(_flushWaitLock);
                        }
                    }
                }

                if (!_queue.IsEmpty || _flushRequested)
                {
                    continue;
                }

                _wakeSignal.WaitOne(500);
            }
            catch
            {
                // 后台预览线程绝不抛异常影响正式实验主流程
                _wakeSignal.WaitOne(500);
            }
        }
    }

    private bool CheckAndApplyReset()
    {
        int current = _resetVersion;
        if (current == _appliedResetVersion)
        {
            return false;
        }

        _appliedResetVersion = current;
        _width = 0;
        _height = 0;
        _sumWeightedPattern = null;
        _sumPattern = null;
        _sumIntensity = 0.0;
        _frameCount = 0;
        _lastRenderedFrameCount = 0;
        _framesSinceLastRender = 0;
        _sinceLastRenderSw.Restart();
        _walshOrderN = 0;
        _walshPosSum = null;
        _walshPosCnt = null;
        _walshNegSum = null;
        _walshNegCnt = null;
        _cachedKey = null;
        _cachedNormalized = null;
        return true;
    }

    private void AccumulateFrame(ReconstructionFrameInput item)
    {
        if (double.IsNaN(item.MeanAdcValue) || double.IsInfinity(item.MeanAdcValue))
        {
            return;
        }

        // 1. 尝试提取 Walsh 序率坐标用于逆 Walsh 渐进重建累加
        bool walshAccumulated = false;
        if (!item.IsBuiltInSamplePattern && !string.IsNullOrEmpty(item.PatternFilePath))
        {
            string fileName = Path.GetFileName(item.PatternFilePath);
            if (WalshProgressiveReconstructor.TryParseWalshPatternId(fileName, item.IsInverted, out int u, out int v, out int effPol, out _))
            {
                EnsureWalshAccumulatorSize(Math.Max(u, v) + 1);
                if (u < _walshOrderN && v < _walshOrderN && _walshPosSum is not null && _walshPosCnt is not null && _walshNegSum is not null && _walshNegCnt is not null)
                {
                    if (effPol >= 0)
                    {
                        _walshPosSum[u, v] += item.MeanAdcValue;
                        _walshPosCnt[u, v]++;
                    }
                    else
                    {
                        _walshNegSum[u, v] += item.MeanAdcValue;
                        _walshNegCnt[u, v]++;
                    }
                    walshAccumulated = true;
                }
            }
        }

        // 2. 同步维护像素域均值叠加累加器（供切换「基础均值叠加」或非 Walsh 图片回退使用）
        var loaded = LoadNormalizedPattern(item.PatternFilePath, item.IsBuiltInSamplePattern);
        if (loaded is null)
        {
            if (walshAccumulated)
            {
                _frameCount++;
                _framesSinceLastRender++;
            }
            return;
        }

        int srcW = loaded.Value.Width;
        int srcH = loaded.Value.Height;
        float[] srcNorm = loaded.Value.Normalized;

        if (_sumWeightedPattern is null || _sumPattern is null)
        {
            ComputeWorkingSize(srcW, srcH, out _width, out _height);
            int len = _width * _height;
            _sumWeightedPattern = new double[len];
            _sumPattern = new double[len];
        }

        int dstW = _width;
        int dstH = _height;
        double intensity = item.MeanAdcValue;
        bool invert = item.IsInverted;

        if (srcW == dstW && srcH == dstH)
        {
            int len = dstW * dstH;
            for (int i = 0; i < len; i++)
            {
                double p = invert ? (1.0 - srcNorm[i]) : srcNorm[i];
                _sumWeightedPattern[i] += intensity * p;
                _sumPattern[i] += p;
            }
        }
        else
        {
            for (int y = 0; y < dstH; y++)
            {
                int sy = Math.Min(srcH - 1, (int)((long)y * srcH / dstH));
                int srcRow = sy * srcW;
                int dstRow = y * dstW;
                for (int x = 0; x < dstW; x++)
                {
                    int sx = Math.Min(srcW - 1, (int)((long)x * srcW / dstW));
                    double raw = srcNorm[srcRow + sx];
                    double p = invert ? (1.0 - raw) : raw;
                    _sumWeightedPattern[dstRow + x] += intensity * p;
                    _sumPattern[dstRow + x] += p;
                }
            }
        }

        _sumIntensity += intensity;
        _frameCount++;
        _framesSinceLastRender++;
    }

    private void EnsureWalshAccumulatorSize(int neededDim)
    {
        int targetN = Math.Max(2, _walshOrderN);
        while (targetN < neededDim)
        {
            targetN <<= 1;
        }
        if (targetN > 256)
        {
            return;
        }

        if (_walshOrderN == targetN && _walshPosSum is not null)
        {
            return;
        }

        var newPosSum = new double[targetN, targetN];
        var newPosCnt = new int[targetN, targetN];
        var newNegSum = new double[targetN, targetN];
        var newNegCnt = new int[targetN, targetN];

        if (_walshOrderN > 0 && _walshPosSum is not null && _walshPosCnt is not null && _walshNegSum is not null && _walshNegCnt is not null)
        {
            for (int u = 0; u < _walshOrderN; u++)
            {
                for (int v = 0; v < _walshOrderN; v++)
                {
                    newPosSum[u, v] = _walshPosSum[u, v];
                    newPosCnt[u, v] = _walshPosCnt[u, v];
                    newNegSum[u, v] = _walshNegSum[u, v];
                    newNegCnt[u, v] = _walshNegCnt[u, v];
                }
            }
        }

        _walshOrderN = targetN;
        _walshPosSum = newPosSum;
        _walshPosCnt = newPosCnt;
        _walshNegSum = newNegSum;
        _walshNegCnt = newNegCnt;
    }

    private (int Width, int Height, float[] Normalized)? LoadNormalizedPattern(string? filePath, bool isBuiltInSample)
    {
        if (isBuiltInSample)
        {
            if (_cachedIsBuiltIn && _cachedNormalized is not null)
            {
                return (_cachedWidth, _cachedHeight, _cachedNormalized);
            }
        }
        else if (!string.IsNullOrEmpty(filePath) &&
                 !_cachedIsBuiltIn &&
                 string.Equals(_cachedKey, filePath, StringComparison.Ordinal) &&
                 _cachedNormalized is not null)
        {
            return (_cachedWidth, _cachedHeight, _cachedNormalized);
        }

        int width = 0;
        int height = 0;
        byte[]? gray = null;

        if (!isBuiltInSample &&
            !string.IsNullOrEmpty(filePath) &&
            filePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
            GrayscalePngEncoder.TryDecodeGrayscalePng(filePath, out int pngW, out int pngH, out byte[] pngPixels))
        {
            width = pngW;
            height = pngH;
            gray = pngPixels;
        }
        else if (_fallbackImageLoader is not null)
        {
            var fallback = _fallbackImageLoader(filePath, isBuiltInSample);
            if (fallback is not null)
            {
                width = fallback.Value.Width;
                height = fallback.Value.Height;
                gray = fallback.Value.GrayscalePixels;
            }
        }

        if (gray is null || width <= 0 || height <= 0 || gray.Length < width * height)
        {
            return null;
        }

        int len = width * height;
        var norm = new float[len];
        const float inv255 = 1.0f / 255.0f;
        for (int i = 0; i < len; i++)
        {
            norm[i] = gray[i] * inv255;
        }

        _cachedIsBuiltIn = isBuiltInSample;
        _cachedKey = isBuiltInSample ? null : filePath;
        _cachedWidth = width;
        _cachedHeight = height;
        _cachedNormalized = norm;
        return (width, height, norm);
    }

    private ReconstructionSnapshot? RenderSnapshot(bool isFinal)
    {
        if (_frameCount <= 0)
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        var algo = Algorithm;
        int maxSeq = _maxSequencyCutoff > 0 ? _maxSequencyCutoff : int.MaxValue;
        var post = new ReconstructionPostProcessOptions(
            MaxSequency: maxSeq,
            ClipNegativeValues: _clipNegativeValues,
            ApplyMildGaussianBlur: _applyMildGaussianBlur);

        if (algo == WalshReconstructionAlgorithm.InverseWalshTransform &&
            _walshOrderN >= 2 &&
            _walshPosSum is not null &&
            _walshPosCnt is not null &&
            _walshNegSum is not null &&
            _walshNegCnt is not null)
        {
            int n = _walshOrderN;
            var coeff = Matrix<double>.Build.Dense(n, n);

            double singleAcSum = 0.0;
            int singleAcCount = 0;
            for (int u = 0; u < n; u++)
            {
                for (int v = 0; v < n; v++)
                {
                    if (_walshPosCnt[u, v] > 0 && _walshNegCnt[u, v] == 0 && !(u == 0 && v == 0))
                    {
                        singleAcSum += _walshPosSum[u, v] / _walshPosCnt[u, v];
                        singleAcCount++;
                    }
                }
            }
            double singleAcMean = singleAcCount > 0 ? singleAcSum / singleAcCount : 0.0;

            for (int u = 0; u < n; u++)
            {
                for (int v = 0; v < n; v++)
                {
                    if (u + v > maxSeq) continue;
                    bool hasPos = _walshPosCnt[u, v] > 0;
                    bool hasNeg = _walshNegCnt[u, v] > 0;
                    if (hasPos && hasNeg)
                    {
                        coeff[u, v] = (_walshPosSum[u, v] / _walshPosCnt[u, v]) - (_walshNegSum[u, v] / _walshNegCnt[u, v]);
                    }
                    else if (hasPos)
                    {
                        double yp = _walshPosSum[u, v] / _walshPosCnt[u, v];
                        coeff[u, v] = (u == 0 && v == 0) ? 2.0 * singleAcMean : 2.0 * (yp - singleAcMean);
                    }
                    else if (hasNeg)
                    {
                        double ym = _walshNegSum[u, v] / _walshNegCnt[u, v];
                        coeff[u, v] = (u == 0 && v == 0) ? 0.0 : -2.0 * (ym - singleAcMean);
                    }
                }
            }

            var mat = WalshProgressiveReconstructor.InverseWalsh2D(coeff, n);
            var raw = new double[n * n];
            int idx = 0;
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++, idx++)
                {
                    raw[idx] = mat[y, x];
                }
            }

            byte[] gray = WalshProgressiveReconstructor.ApplyPostProcessing(n, raw, post, out double minVal, out double maxVal);
            byte[] pngBytes = GrayscalePngEncoder.Encode(n, n, gray);
            sw.Stop();

            return new ReconstructionSnapshot(
                ReconstructedFrames: _frameCount,
                Width: n,
                Height: n,
                MinValue: minVal,
                MaxValue: maxVal,
                LastComputeMs: sw.Elapsed.TotalMilliseconds,
                GrayscalePngBytes: pngBytes,
                IsFinal: isFinal,
                AlgorithmUsedLabel: "逆 Walsh 渐进");
        }

        // 回退 / 均值叠加像素域重建
        if (_sumWeightedPattern is null || _sumPattern is null || _width <= 0 || _height <= 0)
        {
            return null;
        }

        int len = _width * _height;
        double invK = 1.0 / _frameCount;
        double meanI = _sumIntensity * invK;
        bool subtractMean = algo != WalshReconstructionAlgorithm.RawMeanSuperposition && _frameCount >= 2;

        double[] values = new double[len];
        for (int i = 0; i < len; i++)
        {
            values[i] = subtractMean
                ? (_sumWeightedPattern[i] * invK) - meanI * (_sumPattern[i] * invK)
                : _sumWeightedPattern[i] * invK;
        }

        byte[] fallbackGray;
        double fMin, fMax;
        if (_width == _height)
        {
            fallbackGray = WalshProgressiveReconstructor.ApplyPostProcessing(_width, values, post, out fMin, out fMax);
        }
        else
        {
            fMin = double.PositiveInfinity;
            fMax = double.NegativeInfinity;
            for (int i = 0; i < len; i++)
            {
                if (_clipNegativeValues && values[i] < 0.0) values[i] = 0.0;
                if (values[i] < fMin) fMin = values[i];
                if (values[i] > fMax) fMax = values[i];
            }
            fallbackGray = new byte[len];
            double span = fMax - fMin;
            if (span < 1e-12) fallbackGray.AsSpan().Fill(128);
            else
            {
                double scale = 255.0 / span;
                for (int i = 0; i < len; i++)
                {
                    fallbackGray[i] = (byte)Math.Clamp((int)Math.Round((values[i] - fMin) * scale), 0, 255);
                }
            }
        }

        byte[] fallbackPng = GrayscalePngEncoder.Encode(_width, _height, fallbackGray);
        sw.Stop();

        string label = algo == WalshReconstructionAlgorithm.RawMeanSuperposition
            ? "原始未去均值叠加"
            : "基础均值叠加";

        return new ReconstructionSnapshot(
            ReconstructedFrames: _frameCount,
            Width: _width,
            Height: _height,
            MinValue: fMin,
            MaxValue: fMax,
            LastComputeMs: sw.Elapsed.TotalMilliseconds,
            GrayscalePngBytes: fallbackPng,
            IsFinal: isFinal,
            AlgorithmUsedLabel: label);
    }

    private static void ComputeWorkingSize(int srcW, int srcH, out int dstW, out int dstH)
    {
        if (srcW <= MaxWorkingDimension && srcH <= MaxWorkingDimension)
        {
            dstW = Math.Max(1, srcW);
            dstH = Math.Max(1, srcH);
            return;
        }

        double ratio = (double)MaxWorkingDimension / Math.Max(srcW, srcH);
        dstW = Math.Max(1, (int)Math.Round(srcW * ratio));
        dstH = Math.Max(1, (int)Math.Round(srcH * ratio));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wakeSignal.Set();
        if (Thread.CurrentThread != _workerThread)
        {
            _workerThread.Join(TimeSpan.FromSeconds(2));
        }
        _wakeSignal.Dispose();
    }
}
