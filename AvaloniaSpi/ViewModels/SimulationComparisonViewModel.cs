using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using AvaloniaSpi.Services.PatternGeneration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 独立解耦的「模拟采样与重建对比」视图模型（基础重建演示版）。
/// 不引用 MainViewModel，仅保留理想目标真值与模拟采样重建双图对比、渐进播放及逆 Walsh / 均值叠加算法核对。
/// </summary>
public partial class SimulationComparisonViewModel : ViewModelBase, IDisposable
{
    private SimulatedMeasurementSeries? _currentSimulation;
    private byte[]? _lastSimReconPngBytes;
    private DispatcherTimer? _simPlayTimer;
    private bool _suppressSimRefresh;

    private Bitmap? _simGroundTruthBacking;
    private Bitmap? _simReconBacking;

    // 外部解耦注入回调（均可选）
    public Func<string, string[], Task<string?>>? PickFileInteraction { get; set; }
    public Func<string>? GetSaveDirectory { get; set; }
    public Func<(int OrderN, PatternOutputPolarityMode PolarityMode)?>? GetSyncStep1Params { get; set; }
    public Action<string>? StatusMessageCallback { get; set; }

    public byte[]? LastSimulatedReconstructedPngBytes => _lastSimReconPngBytes;

    public IReadOnlyList<int> AvailableSimOrderNValues { get; } = [16, 32, 64, 128];

    public IReadOnlyList<SyntheticSceneOption> AvailableSyntheticScenes { get; } =
        WalshProgressiveReconstructor.SceneOptions;

    public IReadOnlyList<ReconstructionAlgorithmOption> AvailableReconstructionAlgorithms { get; } =
        WalshProgressiveReconstructor.AlgorithmOptions;

    public IReadOnlyList<PatternSubsetStrategyOption> AvailableSimSubsetStrategies { get; } =
        PatternGeneratorRegistry.SubsetStrategyOptions.Where(o => o.IsImplemented).ToList();

    public IReadOnlyList<PatternPolarityModeOption> AvailableSimPolarityModes { get; } =
        PatternGeneratorRegistry.PolarityModeOptions;

    // -------------------- 虚拟目标与模拟采样参数 --------------------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomSimSceneSelected))]
    public partial SyntheticSceneOption SelectedSimSceneOption { get; set; } =
        WalshProgressiveReconstructor.SceneOptions[0];

    public bool IsCustomSimSceneSelected =>
        SelectedSimSceneOption.Scene == SyntheticTargetScene.CustomImageFile;

    [ObservableProperty]
    public partial string CustomTargetImagePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SimOrderN { get; set; } = 32;

    [ObservableProperty]
    public partial decimal SimSamplingRatePercent { get; set; } = 100.0m;

    [ObservableProperty]
    public partial PatternSubsetStrategyOption SelectedSimSubsetStrategy { get; set; } =
        PatternGeneratorRegistry.SubsetStrategyOptions[0];

    [ObservableProperty]
    public partial PatternPolarityModeOption SelectedSimPolarityMode { get; set; } =
        PatternGeneratorRegistry.PolarityModeOptions[0];

    [ObservableProperty]
    public partial decimal SimNoisePercent { get; set; }

    [ObservableProperty]
    public partial decimal SimAmbientDcOffset { get; set; } = 200.0m;

    // -------------------- 重建算法与基础后处理（已移除 maxSequency 与轻微高斯平滑） --------------------
    [ObservableProperty]
    public partial ReconstructionAlgorithmOption SelectedSimAlgorithmOption { get; set; } =
        WalshProgressiveReconstructor.AlgorithmOptions[0];

    [ObservableProperty]
    public partial bool SimClipNegativeValues { get; set; } = true;

    // -------------------- 渐进回放控制 --------------------
    [ObservableProperty]
    public partial int SimTotalBases { get; set; } = 1024;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SimProgressiveLabel))]
    public partial int SimCurrentProgressiveBases { get; set; } = 1024;

    public string SimProgressiveLabel =>
        $"{SimCurrentProgressiveBases} / {SimTotalBases} 基底 ({(SimTotalBases > 0 ? SimCurrentProgressiveBases * 100.0 / SimTotalBases : 0):F1}%)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SimPlayButtonText))]
    public partial bool IsSimProgressivePlaying { get; set; }

    public string SimPlayButtonText => IsSimProgressivePlaying ? "暂停渐进" : "播放渐进";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryBadge))]
    public partial bool HasSimulationResult { get; set; }

    // -------------------- 双图预览 Bitmap 与诊断文本 --------------------
    [ObservableProperty]
    public partial Bitmap? SimGroundTruthBitmap { get; set; }

    [ObservableProperty]
    public partial Bitmap? SimReconstructedBitmap { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryBadge))]
    public partial string SimMetricsBadge { get; set; } = "待运行";

    [ObservableProperty]
    public partial string ComparisonAuditSummaryText { get; set; } =
        "正在初始化模拟采样与重建演示模块...";

    public string SummaryBadge => HasSimulationResult
        ? SimMetricsBadge
        : "模拟对比待机";

    public void Initialize()
    {
        if (Application.Current is not null && _simPlayTimer is null)
        {
            _simPlayTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(85),
                DispatcherPriority.Background,
                OnSimPlayTick);
        }

        RunSimulatedSamplingInternal();
    }

    partial void OnSimSamplingRatePercentChanged(decimal value)
    {
        var normalized = HadamardWalshPatternGenerator.NormalizeSamplingRate(value);
        if (normalized != value)
        {
            SimSamplingRatePercent = normalized;
        }
    }

    partial void OnSimCurrentProgressiveBasesChanged(int value)
    {
        if (_suppressSimRefresh || _currentSimulation is null) return;
        RefreshSimulatedPrefixReconstruction();
    }

    partial void OnSelectedSimAlgorithmOptionChanged(ReconstructionAlgorithmOption value)
    {
        if (_suppressSimRefresh || _currentSimulation is null) return;
        RefreshSimulatedPrefixReconstruction();
    }

    partial void OnSimClipNegativeValuesChanged(bool value)
    {
        if (_suppressSimRefresh || _currentSimulation is null) return;
        RefreshSimulatedPrefixReconstruction();
    }

    [RelayCommand]
    private void SyncSimParamsFromStep1()
    {
        var step1 = GetSyncStep1Params?.Invoke();
        if (step1 is null)
        {
            StatusMessageCallback?.Invoke("未配置步骤 1 参数同步回调。");
            return;
        }

        _suppressSimRefresh = true;
        try
        {
            if (AvailableSimOrderNValues.Contains(step1.Value.OrderN))
            {
                SimOrderN = step1.Value.OrderN;
            }
            SimSamplingRatePercent = 100.0m;
            var matchedPolarity = AvailableSimPolarityModes.FirstOrDefault(o => o.Mode == step1.Value.PolarityMode);
            if (matchedPolarity is not null)
            {
                SelectedSimPolarityMode = matchedPolarity;
            }
        }
        finally
        {
            _suppressSimRefresh = false;
        }

        RunSimulatedSamplingInternal();
        StatusMessageCallback?.Invoke($"已同步步骤 1 参数至步骤 8（N={SimOrderN}, {SimSamplingRatePercent:0.#}%）并重新执行模拟采样。");
    }

    [RelayCommand]
    private async Task BrowseCustomTargetImageAsync()
    {
        if (PickFileInteraction is null) return;
        var path = await PickFileInteraction.Invoke("选择模拟目标图片", ["png", "jpg", "jpeg", "bmp", "tif", "tiff"]);
        if (!string.IsNullOrWhiteSpace(path))
        {
            CustomTargetImagePath = path;
            SelectedSimSceneOption = WalshProgressiveReconstructor.SceneOptions
                .First(o => o.Scene == SyntheticTargetScene.CustomImageFile);
            RunSimulatedSamplingInternal();
        }
    }

    [RelayCommand]
    private void RunSimulatedSampling()
    {
        RunSimulatedSamplingInternal();
        StatusMessageCallback?.Invoke($"模拟采样与重建完成：{SimMetricsBadge}");
    }

    private void RunSimulatedSamplingInternal()
    {
        StopSimProgressivePlayback();
        try
        {
            double[]? customPixels = null;
            if (SelectedSimSceneOption.Scene == SyntheticTargetScene.CustomImageFile &&
                !string.IsNullOrWhiteSpace(CustomTargetImagePath) &&
                File.Exists(CustomTargetImagePath))
            {
                customPixels = LoadCustomTargetAsGray01(CustomTargetImagePath, SimOrderN);
            }

            var req = new SimulationRequest
            {
                OrderN = SimOrderN,
                SamplingRatePercent = SimSamplingRatePercent,
                SubsetStrategy = SelectedSimSubsetStrategy.Strategy,
                PolarityMode = SelectedSimPolarityMode.Mode,
                TargetScene = SelectedSimSceneOption.Scene,
                CustomTargetGrayscale01 = customPixels,
                NoisePercent = (double)SimNoisePercent,
                AmbientDcOffset = (double)SimAmbientDcOffset,
                FrameLag = 0,
                Algorithm = SelectedSimAlgorithmOption.Algorithm,
                PostProcess = BuildPostProcessOptions()
            };

            var sim = WalshProgressiveReconstructor.SimulateSampling(req);
            _currentSimulation = sim;

            _suppressSimRefresh = true;
            try
            {
                SimTotalBases = sim.BasisOrder.Count;
                SimCurrentProgressiveBases = sim.BasisOrder.Count;
            }
            finally
            {
                _suppressSimRefresh = false;
            }

            OnPropertyChanged(nameof(SimProgressiveLabel));
            SwapBitmap(ref _simGroundTruthBacking, DecodeBitmapFromPngBytes(sim.GroundTruthPngBytes), nameof(SimGroundTruthBitmap));
            HasSimulationResult = true;

            RefreshSimulatedPrefixReconstruction();
        }
        catch (Exception ex)
        {
            SimMetricsBadge = "模拟失败";
            ComparisonAuditSummaryText = $"模拟采样异常: {ex.Message}";
        }
    }

    private void RefreshSimulatedPrefixReconstruction()
    {
        if (_currentSimulation is null) return;

        var sim = _currentSimulation;
        int used = Math.Clamp(SimCurrentProgressiveBases, 1, sim.BasisOrder.Count);
        var post = BuildPostProcessOptions();
        var algo = SelectedSimAlgorithmOption.Algorithm;

        var eval = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(sim, used, algo, post);
        _lastSimReconPngBytes = eval.ReconstructedPngBytes;

        SwapBitmap(ref _simReconBacking, DecodeBitmapFromPngBytes(eval.ReconstructedPngBytes), nameof(SimReconstructedBitmap));

        SimMetricsBadge = $"r={eval.PearsonCorrelation:F4} · PSNR={eval.PsnrDb:F1} dB";

        string crossCheckLine;
        if (sim.OrderN <= 64)
        {
            var invEval = algo == WalshReconstructionAlgorithm.InverseWalshTransform
                ? eval
                : WalshProgressiveReconstructor.ReconstructSimulatedPrefix(sim, used, WalshReconstructionAlgorithm.InverseWalshTransform, post);
            var meanEval = algo == WalshReconstructionAlgorithm.MeanSuperpositionZeroMean
                ? eval
                : WalshProgressiveReconstructor.ReconstructSimulatedPrefix(sim, used, WalshReconstructionAlgorithm.MeanSuperpositionZeroMean, post);

            double invVsMean = WalshProgressiveReconstructor.ComputePearsonCorrelation(
                invEval.ReconstructedGrayBytes.Select(b => (double)b).ToArray(),
                meanEval.ReconstructedGrayBytes.Select(b => (double)b).ToArray());

            crossCheckLine =
                $"算法核对 (逆 Walsh 与均值叠加): 互相关 r={invVsMean:F4} | 逆 Walsh r={invEval.PearsonCorrelation:F4}, 均值叠加 r={meanEval.PearsonCorrelation:F4}" +
                (sim.PolarityMode == PatternOutputPolarityMode.PositiveOnly
                    ? "（单路 pos-only 下均值叠加在 (0,0) 存在零方差角点伪影）"
                    : "（互补成对 P+/P- 下两者数学等价）");
        }
        else
        {
            crossCheckLine = "算法核对: N=128 为保证滑块流畅，仅展示当前选中算法结果。";
        }

        ComparisonAuditSummaryText =
            $"[模拟采样重建] N={sim.OrderN} | 极性={(sim.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs ? "P+/P- 互补差分" : "仅 P+ 单路")} | " +
            $"基底={used}/{sim.BasisOrder.Count} | 噪声={sim.NoisePercent:0.#}% | DC偏置={sim.AmbientDcOffset:0.#}\n" +
            $"指标: 算法={SelectedSimAlgorithmOption.ShortLabel} | Pearson r={eval.PearsonCorrelation:F5} | PSNR={eval.PsnrDb:F2} dB | 低频能量占比={eval.LowFreqEnergyRatio * 100.0:F1}% | 耗时={eval.ComputeMs:F1} ms\n" +
            crossCheckLine;
    }

    [RelayCommand]
    private void ToggleSimProgressivePlay()
    {
        if (IsSimProgressivePlaying)
        {
            StopSimProgressivePlayback();
            return;
        }

        if (_currentSimulation is null)
        {
            RunSimulatedSamplingInternal();
        }
        if (_currentSimulation is null) return;

        if (SimCurrentProgressiveBases >= SimTotalBases)
        {
            SimCurrentProgressiveBases = Math.Max(1, SimTotalBases / 64);
        }

        IsSimProgressivePlaying = true;
        _simPlayTimer?.Start();
    }

    private void OnSimPlayTick(object? sender, EventArgs e)
    {
        if (_currentSimulation is null)
        {
            StopSimProgressivePlayback();
            return;
        }

        int step = Math.Max(1, SimTotalBases / 45);
        int next = SimCurrentProgressiveBases + step;
        if (next >= SimTotalBases)
        {
            SimCurrentProgressiveBases = SimTotalBases;
            StopSimProgressivePlayback();
            return;
        }
        SimCurrentProgressiveBases = next;
    }

    private void StopSimProgressivePlayback()
    {
        _simPlayTimer?.Stop();
        IsSimProgressivePlaying = false;
    }

    [RelayCommand]
    private void SaveComparisonSnapshots()
    {
        try
        {
            string outDir = GetSaveDirectory?.Invoke() ?? Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "data");
            Directory.CreateDirectory(outDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            if (_lastSimReconPngBytes is { Length: > 0 })
            {
                string simPath = Path.Combine(outDir, $"sim_recon_{stamp}.png");
                File.WriteAllBytes(simPath, _lastSimReconPngBytes);
                StatusMessageCallback?.Invoke($"已保存模拟重建图至 {simPath}");
            }
            else
            {
                StatusMessageCallback?.Invoke("当前没有可保存的模拟重建图。");
            }
        }
        catch (Exception ex)
        {
            StatusMessageCallback?.Invoke($"保存重建图失败: {ex.Message}");
        }
    }

    private ReconstructionPostProcessOptions BuildPostProcessOptions() =>
        new(
            MaxSequency: int.MaxValue,
            ClipNegativeValues: SimClipNegativeValues,
            ApplyMildGaussianBlur: false);

    private static Bitmap? DecodeBitmapFromPngBytes(byte[] pngBytes)
    {
        if (Application.Current is null)
        {
            return null;
        }

        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    private static double[]? LoadCustomTargetAsGray01(string filePath, int targetN)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            using var bmp = new Bitmap(fs);
            using var wb = new WriteableBitmap(bmp.PixelSize, bmp.Dpi, PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using var fb = wb.Lock();
            bmp.CopyPixels(fb);

            int srcW = fb.Size.Width;
            int srcH = fb.Size.Height;
            byte[] raw = new byte[fb.RowBytes * srcH];
            Marshal.Copy(fb.Address, raw, 0, raw.Length);

            var outImg = new double[targetN * targetN];
            for (int y = 0; y < targetN; y++)
            {
                int sy = Math.Min(srcH - 1, (int)((long)y * srcH / targetN));
                int srcRow = sy * fb.RowBytes;
                for (int x = 0; x < targetN; x++)
                {
                    int sx = Math.Min(srcW - 1, (int)((long)x * srcW / targetN));
                    int idx = srcRow + sx * 4;
                    double lum = (raw[idx + 2] * 77 + raw[idx + 1] * 150 + raw[idx] * 29) >> 8;
                    outImg[y * targetN + x] = lum / 255.0;
                }
            }
            return outImg;
        }
        catch
        {
            return null;
        }
    }

    private void SwapBitmap(ref Bitmap? backingField, Bitmap? next, string propertyName)
    {
        var prev = backingField;
        backingField = next;
        switch (propertyName)
        {
            case nameof(SimGroundTruthBitmap): SimGroundTruthBitmap = next; break;
            case nameof(SimReconstructedBitmap): SimReconstructedBitmap = next; break;
        }
        prev?.Dispose();
    }

    public void Dispose()
    {
        _simPlayTimer?.Stop();
        _simPlayTimer = null;
        SwapBitmap(ref _simGroundTruthBacking, null, nameof(SimGroundTruthBitmap));
        SwapBitmap(ref _simReconBacking, null, nameof(SimReconstructedBitmap));
    }
}
