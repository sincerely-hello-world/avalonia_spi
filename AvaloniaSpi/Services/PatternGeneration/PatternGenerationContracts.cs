using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaSpi.Services.PatternGeneration;

public enum PatternGenerationMethod
{
    HadamardWalsh = 0,
    FourierFsi = 1
}

public enum PatternSubsetStrategy
{
    LowFrequencyZigZag = 0,
    LowFrequencyRadial = 1,
    CakeCuttingReserved = 2,
    RussianDollsReserved = 3,
    RandomReserved = 4
}

public enum PatternOutputPolarityMode
{
    ComplementaryPairs = 0,
    PositiveOnly = 1
}

public sealed record PatternMethodOption(
    PatternGenerationMethod Method,
    string DisplayName,
    string Description,
    bool IsImplemented);

public sealed record PatternSubsetStrategyOption(
    PatternSubsetStrategy Strategy,
    string DisplayName,
    string Description,
    bool IsImplemented);

public sealed record PatternPolarityModeOption(
    PatternOutputPolarityMode Mode,
    string DisplayName,
    string Description);

public sealed record PatternGenerationOptions
{
    public PatternGenerationMethod Method { get; init; } = PatternGenerationMethod.HadamardWalsh;
    public int OrderN { get; init; } = 64;
    public decimal SamplingRatePercent { get; init; } = 100.0m;
    public PatternSubsetStrategy SubsetStrategy { get; init; } = PatternSubsetStrategy.LowFrequencyZigZag;
    public PatternOutputPolarityMode PolarityMode { get; init; } = PatternOutputPolarityMode.ComplementaryPairs;
    public int PixelScale { get; init; } = 1;
    public string OutputRootDirectory { get; init; } = string.Empty;
    public bool CreateTimestampSubfolder { get; init; } = true;
}

public readonly record struct BasisIndex2D(int BasisOrder, int SequencyU, int SequencyV);

public sealed record PatternGenerationPlan(
    PatternGenerationMethod Method,
    int OrderN,
    int OrderK,
    int TotalBases,
    int SelectedBases,
    decimal RequestedSamplingRatePercent,
    double ActualSamplingRatePercent,
    int TotalOutputFiles,
    int OutputPixelWidth,
    int OutputPixelHeight,
    PatternOutputPolarityMode PolarityMode,
    PatternSubsetStrategy SubsetStrategy,
    IReadOnlyList<BasisIndex2D> SelectedCoordinates);

public readonly record struct PatternGenerationProgress(
    int CompletedFiles,
    int TotalFiles,
    string CurrentFileName);

public sealed record PatternGenerationResult(
    string OutputDirectory,
    string ManifestFilePath,
    int TotalBases,
    int SelectedBases,
    int WrittenImageFiles,
    TimeSpan Elapsed);

public interface IPatternGenerator
{
    PatternGenerationMethod Method { get; }
    string DisplayName { get; }
    string Description { get; }
    bool IsImplemented { get; }

    PatternGenerationPlan BuildPlan(PatternGenerationOptions options);

    Task<PatternGenerationResult> GenerateAsync(
        PatternGenerationOptions options,
        IProgress<PatternGenerationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public static class PatternGeneratorRegistry
{
    private static readonly IPatternGenerator HadamardWalshInstance = new HadamardWalshPatternGenerator();
    private static readonly IPatternGenerator FourierFsiInstance = new FourierFsiPatternGenerator();

    public static IReadOnlyList<PatternMethodOption> MethodOptions { get; } =
    [
        new(
            PatternGenerationMethod.HadamardWalsh,
            "Hadamard-Walsh（默认）",
            "递归构造 Sylvester Hadamard，按序率重排得到 Walsh 序，Kronecker 生成二维基底并导出互补二值图案。",
            true),
        new(
            PatternGenerationMethod.FourierFsi,
            "FSI 傅里叶方法（预留，暂未实现）",
            "预留傅里叶单像素成像（Fourier Single-Pixel Imaging）正弦相移条纹生成接口。",
            false)
    ];

    public static IReadOnlyList<PatternSubsetStrategyOption> SubsetStrategyOptions { get; } =
    [
        new(
            PatternSubsetStrategy.LowFrequencyZigZag,
            "优先低频区域 · Zig-Zag 对角线序（默认）",
            "按二维序率曼哈顿距离 u+v 升序 Zig-Zag 扫描，DC 分量 (0,0) 恒为首项。",
            true),
        new(
            PatternSubsetStrategy.LowFrequencyRadial,
            "优先低频区域 · 径向圆域序",
            "按欧氏序率半径 u²+v² 升序选取，各向同性优先保留低频能量。",
            true),
        new(
            PatternSubsetStrategy.CakeCuttingReserved,
            "蛋糕切割序 CC（预留）",
            "按连通块数排序的高效子集策略（预留，暂未实现）。",
            false),
        new(
            PatternSubsetStrategy.RussianDollsReserved,
            "俄罗斯套娃序 RD（预留）",
            "按分辨率嵌套层级排序的子集策略（预留，暂未实现）。",
            false),
        new(
            PatternSubsetStrategy.RandomReserved,
            "随机子集（预留）",
            "随机欠采样策略（预留，暂未实现）。",
            false)
    ];

    public static IReadOnlyList<PatternPolarityModeOption> PolarityModeOptions { get; } =
    [
        new(
            PatternOutputPolarityMode.ComplementaryPairs,
            "输出互补成对图案 P+ / P-（默认，共 2M 张）",
            "每个选中基底依次导出纯白/纯黑正片 P+ 与互补负片 P-，步骤 4「差分采样」请保持关闭以免二次反色。"),
        new(
            PatternOutputPolarityMode.PositiveOnly,
            "仅输出正片 P+（共 M 张）",
            "每个选中基底仅导出 1 张正片 P+，适合在步骤 4 勾选「差分采样」由投影端动态反色生成 P-。")
    ];

    public static IPatternGenerator GetGenerator(PatternGenerationMethod method) => method switch
    {
        PatternGenerationMethod.HadamardWalsh => HadamardWalshInstance,
        PatternGenerationMethod.FourierFsi => FourierFsiInstance,
        _ => throw new NotSupportedException($"未知的投影图案生成方法: {method}")
    };
}
