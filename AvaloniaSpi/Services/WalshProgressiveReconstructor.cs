using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AvaloniaSpi.Services.PatternGeneration;
using MathNet.Numerics.LinearAlgebra;

namespace AvaloniaSpi.Services;

public enum WalshReconstructionAlgorithm
{
    InverseWalshTransform = 0,
    MeanSuperpositionZeroMean = 1,
    RawMeanSuperposition = 2
}

public enum SyntheticTargetScene
{
    AsymmetricLetterF = 0,
    SquareRing = 1,
    CrosshairBars = 2,
    GradientCircle = 3,
    CustomImageFile = 4
}

public sealed record ReconstructionAlgorithmOption(
    WalshReconstructionAlgorithm Algorithm,
    string DisplayName,
    string ShortLabel,
    string Description);

public sealed record SyntheticSceneOption(
    SyntheticTargetScene Scene,
    string DisplayName,
    string Description);

public sealed record ReconstructionPostProcessOptions(
    int MaxSequency = int.MaxValue,
    bool ClipNegativeValues = true,
    bool ApplyMildGaussianBlur = false);

public sealed record SimulationRequest
{
    public int OrderN { get; init; } = 64;
    public decimal SamplingRatePercent { get; init; } = 100.0m;
    public PatternSubsetStrategy SubsetStrategy { get; init; } = PatternSubsetStrategy.LowFrequencyZigZag;
    public PatternOutputPolarityMode PolarityMode { get; init; } = PatternOutputPolarityMode.ComplementaryPairs;
    public SyntheticTargetScene TargetScene { get; init; } = SyntheticTargetScene.AsymmetricLetterF;
    public double[]? CustomTargetGrayscale01 { get; init; }
    public double NoisePercent { get; init; }
    public double AmbientDcOffset { get; init; }
    public int FrameLag { get; init; }
    public int RandomSeed { get; init; } = 2026;
    public WalshReconstructionAlgorithm Algorithm { get; init; } = WalshReconstructionAlgorithm.InverseWalshTransform;
    public ReconstructionPostProcessOptions PostProcess { get; init; } = new();
}

public sealed record SimulatedMeasurementSeries(
    int OrderN,
    double[] GroundTruth01,
    byte[] GroundTruthPngBytes,
    PatternOutputPolarityMode PolarityMode,
    IReadOnlyList<BasisIndex2D> BasisOrder,
    double[] PositiveReadings,
    double[]? NegativeReadings,
    int SimulatedFrameLag,
    double NoisePercent,
    double AmbientDcOffset);

public sealed record ReconstructionEvalResult(
    int OrderN,
    int UsedBases,
    int ActiveCoefficientsAfterCutoff,
    double[] ReconstructedRaw,
    byte[] ReconstructedGrayBytes,
    byte[] ReconstructedPngBytes,
    byte[] SpectrumPngBytes,
    double MinRaw,
    double MaxRaw,
    double LowFreqEnergyRatio,
    double DcCoefficient,
    double? PearsonCorrelation,
    double? PsnrDb,
    double? Mse,
    double ComputeMs);

public readonly record struct RealCsvRawRow(
    int RowIndex,
    string PatternId,
    int SequencyU,
    int SequencyV,
    int EffectivePolarity,
    double MeanAdc);

public sealed record RealCsvParsedData(
    string CsvPath,
    int TotalRows,
    int InferredOrderN,
    bool HasComplementaryPairs,
    bool DetectedDoubleDifferential,
    IReadOnlyList<RealCsvRawRow> RawRows);

public sealed record RealCsvReconstructionResult(
    RealCsvParsedData Parsed,
    int AppliedFrameLag,
    ReconstructionEvalResult Eval,
    string DiagnosticReport);

/// <summary>
/// 渐进式逆 Walsh–Hadamard 重建、像素域均值叠加核对、理想/带噪/带延迟模拟采样及真实 CSV 诊断引擎。
/// </summary>
public static partial class WalshProgressiveReconstructor
{
    public static IReadOnlyList<ReconstructionAlgorithmOption> AlgorithmOptions { get; } =
    [
        new(
            WalshReconstructionAlgorithm.InverseWalshTransform,
            "逆 Walsh 渐进变换 (Wᵀ·C·W / N²)",
            "逆 Walsh 渐进",
            "利用 sequency 序对称正交 Walsh 矩阵做可分离 2D 逆变换，逐项填入系数渐进出图，支持直流校正与序率截断。"),
        new(
            WalshReconstructionAlgorithm.MeanSuperpositionZeroMean,
            "基础均值叠加 (⟨I·P⟩ − ⟨I⟩⟨P⟩)",
            "基础均值叠加",
            "像素域去均值关联叠加；互补成对 P+/P- 下与逆 Walsh 严格等价，单路 P+ 下会在左上角 (0,0) 出现直流零点伪影。"),
        new(
            WalshReconstructionAlgorithm.RawMeanSuperposition,
            "原始未去均值叠加 (⟨I·P⟩)",
            "原始均值叠加",
            "直接叠加 I·P 求平均（不去均值），用于核对原始公式中直流偏置对对比度的严重淹没效应。")
    ];

    public static IReadOnlyList<SyntheticSceneOption> SceneOptions { get; } =
    [
        new(SyntheticTargetScene.AsymmetricLetterF, "非对称字母 F（推荐 · 验翻转/转置）", "含长短横与右下角标点，可立即发现任意转置或镜像错误。"),
        new(SyntheticTargetScene.SquareRing, "亮方块 + 暗心靶", "经典阶跃边界与对比度靶标。"),
        new(SyntheticTargetScene.CrosshairBars, "十字准星与分辨率条纹", "包含水平/垂直多尺度条纹，直观检验高序率截止与模糊效应。"),
        new(SyntheticTargetScene.GradientCircle, "渐变圆盘（验灰度层次）", "平滑径向渐变叠加偏移亮点，检验灰阶还原能力。"),
        new(SyntheticTargetScene.CustomImageFile, "自定义本地图片", "加载本地图片并缩放至 N×N 灰度靶标参与模拟采样。")
    ];

    [GeneratedRegex(@"u(?<u>\d+)_v(?<v>\d+)_(?<pol>pos|neg)(?:[^+\-]*)(?<diff>[+\-])?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WalshPatternIdRegex();

    public static bool TryParseWalshPatternId(string? patternId, bool runtimeInverted, out int u, out int v, out int effectivePolarity, out bool hadDiffSuffix)
    {
        u = 0;
        v = 0;
        effectivePolarity = 1;
        hadDiffSuffix = false;

        if (string.IsNullOrWhiteSpace(patternId))
        {
            return false;
        }

        var match = WalshPatternIdRegex().Match(patternId);
        if (!match.Success)
        {
            return false;
        }

        u = int.Parse(match.Groups["u"].Value, CultureInfo.InvariantCulture);
        v = int.Parse(match.Groups["v"].Value, CultureInfo.InvariantCulture);

        int filePol = string.Equals(match.Groups["pol"].Value, "neg", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
        int diffPol = 1;
        if (match.Groups["diff"].Success)
        {
            hadDiffSuffix = true;
            diffPol = match.Groups["diff"].Value == "-" ? -1 : 1;
        }

        int rtPol = runtimeInverted ? -1 : 1;
        effectivePolarity = filePol * diffPol * rtPol;
        return true;
    }

    /// <summary>
    /// 可分离 2D 逆 Walsh 变换（W 为 sequency 序对称正交矩阵：Wᵀ = W, Wᵀ·W = N·I）。
    /// 正变换: C = W · X · Wᵀ；逆变换: X̂ = (Wᵀ · C · W) / N²。
    /// </summary>
    public static Matrix<double> InverseWalsh2D(Matrix<double> coeffMatrix, int n)
    {
        var w = HadamardWalshPatternGenerator.GetWalsh1DMatrix(n);
        return (w.Transpose() * coeffMatrix * w) / (n * (double)n);
    }

    /// <summary>
    /// 生成内置虚拟靶标图像（归一化到 [0, 1]）。
    /// </summary>
    public static double[] GenerateTargetScene(SyntheticTargetScene scene, int n)
    {
        var img = new double[n * n];
        switch (scene)
        {
            case SyntheticTargetScene.SquareRing:
                for (int y = 0; y < n; y++)
                {
                    double ny = (y + 0.5) / n;
                    for (int x = 0; x < n; x++)
                    {
                        double nx = (x + 0.5) / n;
                        bool outer = nx >= 0.18 && nx <= 0.82 && ny >= 0.18 && ny <= 0.82;
                        bool inner = nx >= 0.36 && nx <= 0.64 && ny >= 0.36 && ny <= 0.64;
                        img[y * n + x] = outer ? (inner ? 0.15 : 1.0) : 0.0;
                    }
                }
                break;

            case SyntheticTargetScene.CrosshairBars:
                for (int y = 0; y < n; y++)
                {
                    double ny = (y + 0.5) / n;
                    for (int x = 0; x < n; x++)
                    {
                        double nx = (x + 0.5) / n;
                        double val = 0.0;
                        if (Math.Abs(nx - 0.5) < 0.06 || Math.Abs(ny - 0.5) < 0.06)
                        {
                            val = 0.95;
                        }
                        if (nx >= 0.1 && nx <= 0.38 && ny >= 0.1 && ny <= 0.38)
                        {
                            val = ((y / Math.Max(1, n / 16)) % 2 == 0) ? 1.0 : 0.05;
                        }
                        if (nx >= 0.62 && nx <= 0.9 && ny >= 0.62 && ny <= 0.9)
                        {
                            val = ((x / Math.Max(1, n / 16)) % 2 == 0) ? 1.0 : 0.05;
                        }
                        img[y * n + x] = val;
                    }
                }
                break;

            case SyntheticTargetScene.GradientCircle:
                for (int y = 0; y < n; y++)
                {
                    double dy = (y + 0.5) / n - 0.5;
                    for (int x = 0; x < n; x++)
                    {
                        double dx = (x + 0.5) / n - 0.5;
                        double r = Math.Sqrt(dx * dx + dy * dy);
                        double v = r <= 0.40 ? (1.0 - r / 0.42) : 0.0;
                        double sd = Math.Sqrt((dx - 0.14) * (dx - 0.14) + (dy + 0.14) * (dy + 0.14));
                        if (sd <= 0.08) v = 1.0;
                        img[y * n + x] = Math.Clamp(v, 0.0, 1.0);
                    }
                }
                break;

            case SyntheticTargetScene.AsymmetricLetterF:
            default:
                for (int y = 0; y < n; y++)
                {
                    double ny = (y + 0.5) / n;
                    for (int x = 0; x < n; x++)
                    {
                        double nx = (x + 0.5) / n;
                        bool stem = nx >= 0.22 && nx <= 0.36 && ny >= 0.14 && ny <= 0.86;
                        bool topBar = nx >= 0.22 && nx <= 0.78 && ny >= 0.14 && ny <= 0.28;
                        bool midBar = nx >= 0.22 && nx <= 0.64 && ny >= 0.44 && ny <= 0.56;
                        bool cornerDot = nx >= 0.70 && nx <= 0.82 && ny >= 0.74 && ny <= 0.86;
                        img[y * n + x] = (stem || topBar || midBar) ? 1.0 : (cornerDot ? 0.65 : 0.0);
                    }
                }
                break;
        }
        return img;
    }

    /// <summary>
    /// 运行一次完整的模拟采样（支持互补差分 / 单路 0/1、高斯噪声、环境直流偏置及帧延迟）。
    /// </summary>
    public static SimulatedMeasurementSeries SimulateSampling(SimulationRequest req)
    {
        int n = req.OrderN;
        if (!HadamardWalshPatternGenerator.IsPowerOfTwo(n))
        {
            throw new ArgumentException($"阶数 N 必须为 2^k，当前为 {n}。", nameof(req));
        }

        double[] target01 = (req.TargetScene == SyntheticTargetScene.CustomImageFile &&
                             req.CustomTargetGrayscale01 is { Length: > 0 } custom &&
                             custom.Length == n * n)
            ? (double[])custom.Clone()
            : GenerateTargetScene(req.TargetScene, n);

        byte[] gtGray = new byte[n * n];
        for (int i = 0; i < gtGray.Length; i++)
        {
            gtGray[i] = (byte)Math.Clamp((int)Math.Round(target01[i] * 255.0), 0, 255);
        }
        byte[] gtPng = GrayscalePngEncoder.Encode(n, n, gtGray);

        var coords = HadamardWalshPatternGenerator.SelectSubsetCoordinates(
            n,
            req.SamplingRatePercent,
            req.SubsetStrategy);

        var xMat = Matrix<double>.Build.Dense(n, n);
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                xMat[y, x] = target01[y * n + x];
            }
        }

        var w = HadamardWalshPatternGenerator.GetWalsh1DMatrix(n);
        // C_true[u, v] = sum(B_{u,v} * X) = (W * X * W^T)[u, v]
        var cTrue = w * xMat * w.Transpose();
        double dcTrue = cTrue[0, 0];

        int m = coords.Count;
        bool isPair = req.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs;
        int totalFrames = isPair ? m * 2 : m;
        double[] idealStream = new double[totalFrames];

        for (int i = 0; i < m; i++)
        {
            var c = coords[i];
            double coef = cTrue[c.SequencyU, c.SequencyV];
            double yp = 0.5 * (dcTrue + coef) + req.AmbientDcOffset;
            if (isPair)
            {
                double ym = 0.5 * (dcTrue - coef) + req.AmbientDcOffset;
                idealStream[i * 2] = yp;
                idealStream[i * 2 + 1] = ym;
            }
            else
            {
                idealStream[i] = yp;
            }
        }

        // 应用帧延迟（探测器滞后 lag 帧）
        int lag = Math.Clamp(req.FrameLag, 0, Math.Max(0, totalFrames - 1));
        double[] laggedStream = new double[totalFrames];
        double baseline = 0.5 * dcTrue + req.AmbientDcOffset;
        for (int i = 0; i < totalFrames; i++)
        {
            int srcIdx = i - lag;
            laggedStream[i] = srcIdx >= 0 ? idealStream[srcIdx] : baseline;
        }

        // 确定性高斯噪声
        double noiseStd = Math.Max(0.0, req.NoisePercent) / 100.0 * Math.Max(1.0, Math.Abs(dcTrue) * 0.5);
        if (noiseStd > 0.0)
        {
            var rng = new Random(req.RandomSeed);
            for (int i = 0; i < totalFrames; i++)
            {
                laggedStream[i] += NextGaussian(rng) * noiseStd;
            }
        }

        double[] posReadings = new double[m];
        double[]? negReadings = isPair ? new double[m] : null;
        for (int i = 0; i < m; i++)
        {
            if (isPair)
            {
                posReadings[i] = laggedStream[i * 2];
                negReadings![i] = laggedStream[i * 2 + 1];
            }
            else
            {
                posReadings[i] = laggedStream[i];
            }
        }

        return new SimulatedMeasurementSeries(
            OrderN: n,
            GroundTruth01: target01,
            GroundTruthPngBytes: gtPng,
            PolarityMode: req.PolarityMode,
            BasisOrder: coords,
            PositiveReadings: posReadings,
            NegativeReadings: negReadings,
            SimulatedFrameLag: lag,
            NoisePercent: req.NoisePercent,
            AmbientDcOffset: req.AmbientDcOffset);
    }

    /// <summary>
    /// 对模拟序列的前 usedBasisCount 个低 sequency 基底执行重建（零延迟支持渐进滑块拖动）。
    /// </summary>
    public static ReconstructionEvalResult ReconstructSimulatedPrefix(
        SimulatedMeasurementSeries sim,
        int usedBasisCount,
        WalshReconstructionAlgorithm algorithm,
        ReconstructionPostProcessOptions postProcess)
    {
        var sw = Stopwatch.StartNew();
        int n = sim.OrderN;
        int m = Math.Clamp(usedBasisCount, 1, sim.BasisOrder.Count);
        bool isPair = sim.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs && sim.NegativeReadings is not null;

        var coeff = Matrix<double>.Build.Dense(n, n);
        int activeCount = 0;

        // 单路 P+ 模式的 AC 均值直流估算（跳过 (0,0)）
        double acSum = 0.0;
        int acCount = 0;
        if (!isPair)
        {
            for (int i = 0; i < m; i++)
            {
                var c = sim.BasisOrder[i];
                if (c.SequencyU == 0 && c.SequencyV == 0) continue;
                if (c.SequencyU + c.SequencyV > postProcess.MaxSequency) continue;
                acSum += sim.PositiveReadings[i];
                acCount++;
            }
        }
        double acMean = acCount > 0 ? acSum / acCount : sim.PositiveReadings[0];

        var pixelObs = new List<(int U, int V, int Pol, double Reading)>(isPair ? m * 2 : m);
        for (int i = 0; i < m; i++)
        {
            var c = sim.BasisOrder[i];
            if (c.SequencyU + c.SequencyV > postProcess.MaxSequency)
            {
                continue;
            }

            if (isPair)
            {
                double yp = sim.PositiveReadings[i];
                double ym = sim.NegativeReadings![i];
                coeff[c.SequencyU, c.SequencyV] = yp - ym;
                if (algorithm != WalshReconstructionAlgorithm.InverseWalshTransform)
                {
                    pixelObs.Add((c.SequencyU, c.SequencyV, 1, yp));
                    pixelObs.Add((c.SequencyU, c.SequencyV, -1, ym));
                }
            }
            else
            {
                double yp = sim.PositiveReadings[i];
                coeff[c.SequencyU, c.SequencyV] = (c.SequencyU == 0 && c.SequencyV == 0)
                    ? (m == 1 ? yp : 2.0 * acMean)
                    : 2.0 * (yp - acMean);
                if (algorithm != WalshReconstructionAlgorithm.InverseWalshTransform)
                {
                    pixelObs.Add((c.SequencyU, c.SequencyV, 1, yp));
                }
            }
            activeCount++;
        }

        double[] raw = algorithm == WalshReconstructionAlgorithm.InverseWalshTransform
            ? FlattenRowMajor(InverseWalsh2D(coeff, n))
            : ComputePixelDomainMeanSuperposition(n, pixelObs, subtractMean: algorithm == WalshReconstructionAlgorithm.MeanSuperpositionZeroMean);

        var result = FinalizeEvaluation(
            n,
            m,
            activeCount,
            coeff,
            raw,
            postProcess,
            sim.GroundTruth01,
            sw);

        return result;
    }

    /// <summary>
    /// 解析真实物理实验 CSV 文件（自动检测互补成对、单路正片与重复差分异常）。
    /// </summary>
    public static RealCsvParsedData ParseRealExperimentCsv(string csvPath)
    {
        if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
        {
            throw new FileNotFoundException("找不到指定的实验 CSV 文件。", csvPath);
        }

        var rows = new List<RealCsvRawRow>(1024);
        int maxCoord = 1;
        bool sawFilePos = false;
        bool sawFileNeg = false;
        bool sawDiffSuffix = false;

        using (var reader = new StreamReader(csvPath, Encoding.UTF8))
        {
            _ = reader.ReadLine(); // 跳过表头
            int idx = 0;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split(',');
                if (parts.Length < 2) continue;

                string patternId = parts[0].Trim().Trim('"');
                if (!TryParseWalshPatternId(patternId, runtimeInverted: false, out int u, out int v, out int effPol, out bool hadDiff))
                {
                    continue;
                }

                double sum = 0.0;
                int cnt = 0;
                for (int c = 1; c < parts.Length; c++)
                {
                    if (double.TryParse(parts[c], NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        sum += val;
                        cnt++;
                    }
                }
                if (cnt == 0) continue;

                if (patternId.Contains("_neg", StringComparison.OrdinalIgnoreCase)) sawFileNeg = true;
                if (patternId.Contains("_pos", StringComparison.OrdinalIgnoreCase)) sawFilePos = true;
                if (hadDiff) sawDiffSuffix = true;

                if (u > maxCoord) maxCoord = u;
                if (v > maxCoord) maxCoord = v;

                rows.Add(new RealCsvRawRow(idx++, patternId, u, v, effPol, sum / cnt));
            }
        }

        if (rows.Count == 0)
        {
            throw new InvalidOperationException("CSV 中未识别到包含 uXXX_vYYY_pos/neg 命名规则的有效 Walsh 采样行。");
        }

        int orderN = 2;
        while (orderN <= maxCoord) orderN <<= 1;

        bool hasPairs = sawFileNeg || sawDiffSuffix;
        bool doubleDiff = sawFileNeg && sawDiffSuffix;
        if (!hasPairs && sawFilePos)
        {
            hasPairs = false;
        }

        return new RealCsvParsedData(
            CsvPath: csvPath,
            TotalRows: rows.Count,
            InferredOrderN: orderN,
            HasComplementaryPairs: hasPairs,
            DetectedDoubleDifferential: doubleDiff,
            RawRows: rows);
    }

    /// <summary>
    /// 对真实物理采样 CSV 执行重建（支持帧延迟补偿 0..K）并生成诊断报告。
    /// </summary>
    public static RealCsvReconstructionResult ReconstructRealCsv(
        RealCsvParsedData parsed,
        int frameLag,
        WalshReconstructionAlgorithm algorithm,
        ReconstructionPostProcessOptions postProcess)
    {
        var sw = Stopwatch.StartNew();
        int n = parsed.InferredOrderN;
        int lag = Math.Clamp(frameLag, 0, Math.Max(0, parsed.RawRows.Count - 1));
        int usableCount = parsed.RawRows.Count - lag;

        var posSum = new double[n, n];
        var posCnt = new int[n, n];
        var negSum = new double[n, n];
        var negCnt = new int[n, n];
        var pixelObs = new List<(int U, int V, int Pol, double Reading)>(usableCount);

        for (int i = 0; i < usableCount; i++)
        {
            var patternRow = parsed.RawRows[i];
            double adc = parsed.RawRows[i + lag].MeanAdc;
            int u = patternRow.SequencyU;
            int v = patternRow.SequencyV;
            if (u >= n || v >= n) continue;
            if (u + v > postProcess.MaxSequency) continue;

            if (patternRow.EffectivePolarity >= 0)
            {
                posSum[u, v] += adc;
                posCnt[u, v]++;
            }
            else
            {
                negSum[u, v] += adc;
                negCnt[u, v]++;
            }

            if (algorithm != WalshReconstructionAlgorithm.InverseWalshTransform)
            {
                pixelObs.Add((u, v, patternRow.EffectivePolarity >= 0 ? 1 : -1, adc));
            }
        }

        var coeff = Matrix<double>.Build.Dense(n, n);
        int pairedBases = 0;
        int singlePosBases = 0;
        int totalUsedBases = 0;

        double singleAcSum = 0.0;
        int singleAcCount = 0;
        for (int u = 0; u < n; u++)
        {
            for (int v = 0; v < n; v++)
            {
                if (posCnt[u, v] > 0 && negCnt[u, v] == 0 && !(u == 0 && v == 0))
                {
                    singleAcSum += posSum[u, v] / posCnt[u, v];
                    singleAcCount++;
                }
            }
        }
        double singleAcMean = singleAcCount > 0 ? singleAcSum / singleAcCount : 0.0;

        for (int u = 0; u < n; u++)
        {
            for (int v = 0; v < n; v++)
            {
                bool hasPos = posCnt[u, v] > 0;
                bool hasNeg = negCnt[u, v] > 0;
                if (hasPos && hasNeg)
                {
                    coeff[u, v] = (posSum[u, v] / posCnt[u, v]) - (negSum[u, v] / negCnt[u, v]);
                    pairedBases++;
                    totalUsedBases++;
                }
                else if (hasPos)
                {
                    double yp = posSum[u, v] / posCnt[u, v];
                    coeff[u, v] = (u == 0 && v == 0)
                        ? 2.0 * singleAcMean
                        : 2.0 * (yp - singleAcMean);
                    singlePosBases++;
                    totalUsedBases++;
                }
                else if (hasNeg)
                {
                    double ym = negSum[u, v] / negCnt[u, v];
                    coeff[u, v] = (u == 0 && v == 0)
                        ? 0.0
                        : -2.0 * (ym - singleAcMean);
                    totalUsedBases++;
                }
            }
        }

        double[] raw = algorithm == WalshReconstructionAlgorithm.InverseWalshTransform
            ? FlattenRowMajor(InverseWalsh2D(coeff, n))
            : ComputePixelDomainMeanSuperposition(n, pixelObs, subtractMean: algorithm == WalshReconstructionAlgorithm.MeanSuperpositionZeroMean);

        var eval = FinalizeEvaluation(
            n,
            totalUsedBases,
            totalUsedBases,
            coeff,
            raw,
            postProcess,
            groundTruth01: null,
            sw);

        var sb = new StringBuilder();
        sb.AppendLine($"真实 CSV: {Path.GetFileName(parsed.CsvPath)} | 推算阶数 N={n} ({n}×{n}) | 有效行={parsed.TotalRows} | 延迟补偿 lag={lag} 帧");
        sb.AppendLine($"有效基底: {totalUsedBases} / {n * n} (成对差分={pairedBases}, 单路正片={singlePosBases}) | DC C[0,0]={eval.DcCoefficient:F1} | 低频能量占比={eval.LowFreqEnergyRatio * 100.0:F1}%");

        if (parsed.DetectedDoubleDifferential)
        {
            sb.AppendLine("⚠ 告警：检测到同时开启了「_pos/_neg 互补文件」与「步骤 4 差分采样」(出现 .png+ / .png- 后缀)，造成双倍重复反色！已按有效极性合并，建议正式实验关闭其一。");
        }
        if (singlePosBases > 0 && pairedBases == 0 && algorithm == WalshReconstructionAlgorithm.MeanSuperpositionZeroMean)
        {
            sb.AppendLine("⚠ 提示：当前为单路正片 (pos-only) 且选用「均值叠加」，Walsh 图案左上角 (0,0) 恒为 1 导致方差为 0，会出现角点伪影！建议切换「逆 Walsh 渐进变换」或改为成对差分采样。");
        }
        if (eval.LowFreqEnergyRatio < 0.35)
        {
            sb.AppendLine("⚠ 诊断：低频能量占比偏低 (<35%)，若图像呈噪点状，请优先尝试调节「真实帧延迟补偿 (0~6 帧)」、增大步骤 4 稳定等待时间 n (ms) 或核对投影/ADC 同步。");
        }
        if (pairedBases > 0 && Math.Abs(eval.DcCoefficient) < 20.0)
        {
            sb.AppendLine("⚠ 诊断：成对差分 DC 系数 |C[0,0]| 极小，极可能是显示器刷帧与 ADC 采集存在 1~4 帧错位（或光线未落在探测器上）。");
        }

        return new RealCsvReconstructionResult(parsed, lag, eval, sb.ToString().TrimEnd());
    }

    /// <summary>
    /// 直接按教科书像素域公式累加 ⟨I·P⟩ 与 ⟨I·P⟩−⟨I⟩⟨P⟩，用于严格核对最原始平均重建算法。
    /// </summary>
    public static double[] ComputePixelDomainMeanSuperposition(
        int n,
        IReadOnlyList<(int U, int V, int Pol, double Reading)> observations,
        bool subtractMean)
    {
        int len = n * n;
        var sumWeighted = new double[len];
        var sumPattern = new double[len];
        double sumIntensity = 0.0;
        int k = observations.Count;
        if (k == 0)
        {
            return sumWeighted;
        }

        var w = HadamardWalshPatternGenerator.GetWalsh1DMatrix(n);
        for (int i = 0; i < k; i++)
        {
            var (u, v, pol, intensity) = observations[i];
            sumIntensity += intensity;
            double sign = pol >= 0 ? 1.0 : -1.0;

            int idx = 0;
            for (int y = 0; y < n; y++)
            {
                double wy = w[u, y] * sign;
                for (int x = 0; x < n; x++, idx++)
                {
                    double p = wy * w[v, x] >= 0.0 ? 1.0 : 0.0;
                    sumWeighted[idx] += intensity * p;
                    sumPattern[idx] += p;
                }
            }
        }

        double invK = 1.0 / k;
        double meanI = sumIntensity * invK;
        var output = new double[len];
        for (int i = 0; i < len; i++)
        {
            output[i] = subtractMean
                ? (sumWeighted[i] * invK) - meanI * (sumPattern[i] * invK)
                : sumWeighted[i] * invK;
        }
        return output;
    }

    /// <summary>
    /// 统一后处理：可选负值裁剪 -> 可选轻微 3×3 高斯平滑 -> 线性拉伸至 [0, 255]。
    /// </summary>
    public static byte[] ApplyPostProcessing(
        int n,
        double[] rawValues,
        ReconstructionPostProcessOptions postProcess,
        out double minAfter,
        out double maxAfter)
    {
        int len = n * n;
        var working = new double[len];
        for (int i = 0; i < len; i++)
        {
            double v = rawValues[i];
            if (postProcess.ClipNegativeValues && v < 0.0)
            {
                v = 0.0;
            }
            working[i] = v;
        }

        if (postProcess.ApplyMildGaussianBlur && n >= 3)
        {
            var blurred = new double[len];
            for (int y = 0; y < n; y++)
            {
                int ym = Math.Max(0, y - 1);
                int yp = Math.Min(n - 1, y + 1);
                for (int x = 0; x < n; x++)
                {
                    int xm = Math.Max(0, x - 1);
                    int xp = Math.Min(n - 1, x + 1);
                    double acc =
                        working[ym * n + xm] + 2.0 * working[ym * n + x] + working[ym * n + xp] +
                        2.0 * working[y * n + xm] + 4.0 * working[y * n + x] + 2.0 * working[y * n + xp] +
                        working[yp * n + xm] + 2.0 * working[yp * n + x] + working[yp * n + xp];
                    blurred[y * n + x] = acc / 16.0;
                }
            }
            working = blurred;
        }

        minAfter = double.PositiveInfinity;
        maxAfter = double.NegativeInfinity;
        for (int i = 0; i < len; i++)
        {
            if (working[i] < minAfter) minAfter = working[i];
            if (working[i] > maxAfter) maxAfter = working[i];
        }

        var gray = new byte[len];
        double span = maxAfter - minAfter;
        if (span < 1e-12)
        {
            gray.AsSpan().Fill(128);
            return gray;
        }

        double scale = 255.0 / span;
        for (int i = 0; i < len; i++)
        {
            gray[i] = (byte)Math.Clamp((int)Math.Round((working[i] - minAfter) * scale), 0, 255);
        }
        return gray;
    }

    public static byte[] RenderSpectrumPng(Matrix<double> coeffMatrix, int n)
    {
        var logVals = new double[n * n];
        double maxLog = 0.0;
        for (int u = 0; u < n; u++)
        {
            for (int v = 0; v < n; v++)
            {
                double lv = Math.Log(1.0 + Math.Abs(coeffMatrix[u, v]));
                logVals[u * n + v] = lv;
                if (lv > maxLog) maxLog = lv;
            }
        }

        var gray = new byte[n * n];
        if (maxLog > 1e-12)
        {
            double scale = 255.0 / maxLog;
            for (int i = 0; i < gray.Length; i++)
            {
                gray[i] = (byte)Math.Clamp((int)Math.Round(logVals[i] * scale), 0, 255);
            }
        }

        int visualScale = Math.Max(1, 128 / Math.Max(1, n));
        return GrayscalePngEncoder.EncodeBinaryPattern(n, gray, visualScale);
    }

    /// <summary>
    /// 扣除全黑背景噪声基准值，返回夹紧至 Int16 范围的相对光强数组及精确双精度均值。
    /// </summary>
    public static short[] SubtractDarkBaseline(
        ReadOnlySpan<short> rawSamples,
        double darkBaselineMean,
        out double relativeMean)
    {
        int len = rawSamples.Length;
        if (len == 0)
        {
            relativeMean = 0.0;
            return [];
        }

        var result = new short[len];
        double sum = 0.0;
        for (int i = 0; i < len; i++)
        {
            double rel = rawSamples[i] - darkBaselineMean;
            sum += rel;
            result[i] = (short)Math.Clamp((int)Math.Round(rel), short.MinValue, short.MaxValue);
        }

        relativeMean = sum / len;
        return result;
    }

    public static double ComputePearsonCorrelation(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        int len = Math.Min(a.Length, b.Length);
        if (len == 0) return 0.0;

        double sumA = 0.0, sumB = 0.0;
        for (int i = 0; i < len; i++)
        {
            sumA += a[i];
            sumB += b[i];
        }
        double meanA = sumA / len;
        double meanB = sumB / len;

        double num = 0.0, denA = 0.0, denB = 0.0;
        for (int i = 0; i < len; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            num += da * db;
            denA += da * da;
            denB += db * db;
        }
        double denom = Math.Sqrt(denA * denB);
        return denom < 1e-12 ? 0.0 : num / denom;
    }

    private static ReconstructionEvalResult FinalizeEvaluation(
        int n,
        int usedBases,
        int activeCount,
        Matrix<double> coeff,
        double[] raw,
        ReconstructionPostProcessOptions postProcess,
        double[]? groundTruth01,
        Stopwatch sw)
    {
        double minRaw = double.PositiveInfinity;
        double maxRaw = double.NegativeInfinity;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] < minRaw) minRaw = raw[i];
            if (raw[i] > maxRaw) maxRaw = raw[i];
        }

        byte[] gray = ApplyPostProcessing(n, raw, postProcess, out _, out _);
        byte[] reconPng = GrayscalePngEncoder.Encode(n, n, gray);
        byte[] spectrumPng = RenderSpectrumPng(coeff, n);

        int lowCut = Math.Max(2, n / 4);
        double lowE = 0.0, totE = 0.0;
        for (int u = 0; u < n; u++)
        {
            for (int v = 0; v < n; v++)
            {
                double e = coeff[u, v] * coeff[u, v];
                totE += e;
                if (u + v <= lowCut) lowE += e;
            }
        }
        double lowRatio = totE > 1e-12 ? lowE / totE : 0.0;

        double? corr = null;
        double? mse = null;
        double? psnr = null;
        if (groundTruth01 is not null && groundTruth01.Length == gray.Length)
        {
            var normRecon = new double[gray.Length];
            for (int i = 0; i < gray.Length; i++) normRecon[i] = gray[i] / 255.0;

            corr = ComputePearsonCorrelation(groundTruth01, normRecon);
            double sumSq = 0.0;
            for (int i = 0; i < gray.Length; i++)
            {
                double d = groundTruth01[i] - normRecon[i];
                sumSq += d * d;
            }
            mse = sumSq / gray.Length;
            psnr = mse.Value < 1e-10 ? 99.9 : 10.0 * Math.Log10(1.0 / mse.Value);
        }

        sw.Stop();
        return new ReconstructionEvalResult(
            OrderN: n,
            UsedBases: usedBases,
            ActiveCoefficientsAfterCutoff: activeCount,
            ReconstructedRaw: raw,
            ReconstructedGrayBytes: gray,
            ReconstructedPngBytes: reconPng,
            SpectrumPngBytes: spectrumPng,
            MinRaw: minRaw,
            MaxRaw: maxRaw,
            LowFreqEnergyRatio: lowRatio,
            DcCoefficient: coeff[0, 0],
            PearsonCorrelation: corr,
            PsnrDb: psnr,
            Mse: mse,
            ComputeMs: sw.Elapsed.TotalMilliseconds);
    }

    private static double[] FlattenRowMajor(Matrix<double> mat)
    {
        int h = mat.RowCount;
        int w = mat.ColumnCount;
        var flat = new double[h * w];
        int idx = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++, idx++)
            {
                flat[idx] = mat[y, x];
            }
        }
        return flat;
    }

    private static double NextGaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }
}
