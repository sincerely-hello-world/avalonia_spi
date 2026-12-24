using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MathNet.Numerics.LinearAlgebra;

namespace AvaloniaSpi.Services.PatternGeneration;

/// <summary>
/// Hadamard-Walsh 投影图案生成器（基于 MathNet.Numerics 矩阵与 Kronecker 积）。
/// 流程：1) 确认 N=2^k；2) 递归构造 Sylvester Hadamard；3) 按序率重排为 Walsh 序；
/// 4) 按子集策略挑选低频二维坐标；5) Kronecker 生成二维基底；6) 转为互补二值图案 P+/P-；
/// 7) 批量导出无损 PNG 与 pattern_manifest.csv 清单。
/// </summary>
public sealed class HadamardWalshPatternGenerator : IPatternGenerator
{
    private static readonly Matrix<double> H2 = Matrix<double>.Build.DenseOfArray(new double[,]
    {
        { 1.0,  1.0 },
        { 1.0, -1.0 }
    });

    private static readonly ConcurrentDictionary<int, Matrix<double>> Walsh1DCache = new();

    public PatternGenerationMethod Method => PatternGenerationMethod.HadamardWalsh;
    public string DisplayName => "Hadamard-Walsh（默认）";
    public string Description => "Sylvester Hadamard -> Walsh 序率重排 -> 二维 Kronecker 基底 -> 互补二值图案 P+/P-。";
    public bool IsImplemented => true;

    public static bool IsPowerOfTwo(int n) => n >= 2 && (n & (n - 1)) == 0;

    public static decimal NormalizeSamplingRate(decimal ratePercent) =>
        Math.Clamp(Math.Round(ratePercent, 1, MidpointRounding.AwayFromZero), 0.1m, 100.0m);

    /// <summary>
    /// 递归构造 N 阶 Sylvester Hadamard 矩阵。
    /// </summary>
    public static Matrix<double> BuildSylvesterHadamard(int n)
    {
        if (n == 1)
        {
            return Matrix<double>.Build.DenseOfArray(new[,] { { 1.0 } });
        }

        if (!IsPowerOfTwo(n))
        {
            throw new ArgumentException($"阶数 N 必须为 2 的整数次幂 (N = 2^k, N >= 2)，当前为 {n}。", nameof(n));
        }

        return H2.KroneckerProduct(BuildSylvesterHadamard(n / 2));
    }

    /// <summary>
    /// 统计矩阵某一行的符号跳变（过零）次数作为序率。
    /// </summary>
    public static int CountRowSequency(Matrix<double> matrix, int rowIndex)
    {
        int cols = matrix.ColumnCount;
        int changes = 0;
        for (int c = 0; c < cols - 1; c++)
        {
            if (matrix[rowIndex, c] * matrix[rowIndex, c + 1] < 0.0)
            {
                changes++;
            }
        }
        return changes;
    }

    /// <summary>
    /// 按序率升序重排 Hadamard 矩阵行，得到 Walsh 序矩阵 W_N。
    /// </summary>
    public static Matrix<double> ReorderToWalshSequency(Matrix<double> sylvesterHadamard)
    {
        int n = sylvesterHadamard.RowCount;
        if (n != sylvesterHadamard.ColumnCount)
        {
            throw new ArgumentException("输入 Hadamard 矩阵必须为方阵。", nameof(sylvesterHadamard));
        }

        var indexed = new (int RowIndex, int Sequency)[n];
        for (int r = 0; r < n; r++)
        {
            indexed[r] = (r, CountRowSequency(sylvesterHadamard, r));
        }

        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = a.Sequency.CompareTo(b.Sequency);
            return cmp != 0 ? cmp : a.RowIndex.CompareTo(b.RowIndex);
        });

        var walsh = Matrix<double>.Build.Dense(n, n);
        for (int destRow = 0; destRow < n; destRow++)
        {
            int srcRow = indexed[destRow].RowIndex;
            for (int c = 0; c < n; c++)
            {
                walsh[destRow, c] = sylvesterHadamard[srcRow, c];
            }
        }
        return walsh;
    }

    /// <summary>
    /// 获取缓存的 N 阶一维 Walsh 序矩阵。
    /// </summary>
    public static Matrix<double> GetWalsh1DMatrix(int n)
    {
        if (!IsPowerOfTwo(n))
        {
            throw new ArgumentException($"阶数 N 必须为 2 的整数次幂 (N = 2^k, N >= 2)，当前为 {n}。", nameof(n));
        }

        return Walsh1DCache.GetOrAdd(n, static order =>
        {
            var sylvester = BuildSylvesterHadamard(order);
            return ReorderToWalshSequency(sylvester);
        });
    }

    /// <summary>
    /// 使用 MathNet.Numerics Kronecker 积构造二维 Walsh 基底 B_{u,v} = w_u^T ⊗ w_v。
    /// </summary>
    public static Matrix<double> Build2DWalshBasis(Matrix<double> walsh1D, int u, int v)
    {
        int n = walsh1D.RowCount;
        var colU = Matrix<double>.Build.Dense(n, 1);
        var rowV = Matrix<double>.Build.Dense(1, n);
        for (int i = 0; i < n; i++)
        {
            colU[i, 0] = walsh1D[u, i];
            rowV[0, i] = walsh1D[v, i];
        }
        return colU.KroneckerProduct(rowV);
    }

    /// <summary>
    /// 将二维基底 (+1 / -1) 转换为互补二值字节图案 P+ / P-（纯白 255 / 纯黑 0）。
    /// </summary>
    public static void ConvertBasisToComplementaryBytes(
        Matrix<double> basis,
        Span<byte> positiveBytes,
        Span<byte> negativeBytes)
    {
        int rows = basis.RowCount;
        int cols = basis.ColumnCount;
        int total = rows * cols;
        if (positiveBytes.Length < total || negativeBytes.Length < total)
        {
            throw new ArgumentException("目标二值字节缓冲区长度不足。");
        }

        int idx = 0;
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++, idx++)
            {
                bool isBright = basis[y, x] >= 0.0;
                positiveBytes[idx] = isBright ? (byte)255 : (byte)0;
                negativeBytes[idx] = isBright ? (byte)0 : (byte)255;
            }
        }
    }

    /// <summary>
    /// 按采样率与低频优先策略挑选二维序率子集坐标。
    /// </summary>
    public static IReadOnlyList<BasisIndex2D> SelectSubsetCoordinates(
        int n,
        decimal samplingRatePercent,
        PatternSubsetStrategy strategy)
    {
        if (!IsPowerOfTwo(n))
        {
            throw new ArgumentException($"阶数 N 必须为 2 的整数次幂 (N = 2^k, N >= 2)，当前为 {n}。", nameof(n));
        }

        decimal rate = NormalizeSamplingRate(samplingRatePercent);
        int total = n * n;
        int count = Math.Clamp(
            (int)Math.Round(total * (double)rate / 100.0, MidpointRounding.AwayFromZero),
            1,
            total);

        var result = new List<BasisIndex2D>(count);
        switch (strategy)
        {
            case PatternSubsetStrategy.LowFrequencyZigZag:
                int order = 0;
                int maxDiag = 2 * n - 2;
                for (int d = 0; d <= maxDiag && result.Count < count; d++)
                {
                    int uMin = Math.Max(0, d - n + 1);
                    int uMax = Math.Min(d, n - 1);
                    if (d % 2 == 0)
                    {
                        for (int u = uMax; u >= uMin && result.Count < count; u--)
                        {
                            result.Add(new BasisIndex2D(++order, u, d - u));
                        }
                    }
                    else
                    {
                        for (int u = uMin; u <= uMax && result.Count < count; u++)
                        {
                            result.Add(new BasisIndex2D(++order, u, d - u));
                        }
                    }
                }
                break;

            case PatternSubsetStrategy.LowFrequencyRadial:
                var all = new List<(int U, int V, int R2, int Sum)>(total);
                for (int u = 0; u < n; u++)
                {
                    for (int v = 0; v < n; v++)
                    {
                        all.Add((u, v, u * u + v * v, u + v));
                    }
                }
                all.Sort(static (a, b) =>
                {
                    int cmp = a.R2.CompareTo(b.R2);
                    if (cmp != 0) return cmp;
                    cmp = a.Sum.CompareTo(b.Sum);
                    return cmp != 0 ? cmp : a.U.CompareTo(b.U);
                });
                for (int i = 0; i < count; i++)
                {
                    result.Add(new BasisIndex2D(i + 1, all[i].U, all[i].V));
                }
                break;

            case PatternSubsetStrategy.CakeCuttingReserved:
            case PatternSubsetStrategy.RussianDollsReserved:
            case PatternSubsetStrategy.RandomReserved:
                throw new NotSupportedException("所选子集采样策略为预留项，当前版本暂未实现，请选择优先低频策略。");

            default:
                throw new NotSupportedException($"未知的子集采样策略: {strategy}");
        }

        return result;
    }

    public PatternGenerationPlan BuildPlan(PatternGenerationOptions options)
    {
        int n = options.OrderN;
        if (!IsPowerOfTwo(n))
        {
            throw new ArgumentException($"阶数 N 必须为 2 的整数次幂 (N = 2^k, N >= 2)，当前为 {n}。", nameof(options));
        }

        int scale = Math.Max(1, options.PixelScale);
        decimal rate = NormalizeSamplingRate(options.SamplingRatePercent);
        var coords = SelectSubsetCoordinates(n, rate, options.SubsetStrategy);
        int totalBases = n * n;
        int framesPerBasis = options.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs ? 2 : 1;
        int totalFiles = coords.Count * framesPerBasis;

        return new PatternGenerationPlan(
            Method: PatternGenerationMethod.HadamardWalsh,
            OrderN: n,
            OrderK: BitOperations.Log2((uint)n),
            TotalBases: totalBases,
            SelectedBases: coords.Count,
            RequestedSamplingRatePercent: rate,
            ActualSamplingRatePercent: coords.Count * 100.0 / totalBases,
            TotalOutputFiles: totalFiles,
            OutputPixelWidth: n * scale,
            OutputPixelHeight: n * scale,
            PolarityMode: options.PolarityMode,
            SubsetStrategy: options.SubsetStrategy,
            SelectedCoordinates: coords);
    }

    public async Task<PatternGenerationResult> GenerateAsync(
        PatternGenerationOptions options,
        IProgress<PatternGenerationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var plan = BuildPlan(options);

        string rootDir = string.IsNullOrWhiteSpace(options.OutputRootDirectory)
            ? Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "patterns")
            : options.OutputRootDirectory.Trim();

        string strategyTag = options.SubsetStrategy == PatternSubsetStrategy.LowFrequencyRadial ? "radial" : "zigzag";
        string polarityTag = options.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs ? "posneg" : "pos";
        string outputDir = options.CreateTimestampSubfolder
            ? Path.Combine(
                rootDir,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"walsh_N{plan.OrderN}_sr{plan.RequestedSamplingRatePercent:0.0}_{strategyTag}_{polarityTag}_{DateTime.Now:yyyyMMdd_HHmmss}"))
            : rootDir;

        Directory.CreateDirectory(outputDir);

        int n = plan.OrderN;
        int pixelScale = Math.Max(1, options.PixelScale);
        bool includeNegative = plan.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs;
        var walsh1D = GetWalsh1DMatrix(n);
        var coords = plan.SelectedCoordinates;
        int totalFiles = plan.TotalOutputFiles;

        var manifestRows = new string[totalFiles];
        int completedFiles = 0;

        progress?.Report(new PatternGenerationProgress(0, totalFiles, "正在准备 Walsh 基底与输出目录..."));

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
            CancellationToken = cancellationToken
        };

        await Task.Run(() =>
        {
            Parallel.For(0, coords.Count, parallelOptions, () => (Pos: new byte[n * n], Neg: new byte[n * n]), (idx, _, localBuffers) =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var coord = coords[idx];
                var basis = Build2DWalshBasis(walsh1D, coord.SequencyU, coord.SequencyV);
                ConvertBasisToComplementaryBytes(basis, localBuffers.Pos, localBuffers.Neg);

                int baseFrameIndex = includeNegative ? idx * 2 + 1 : idx + 1;
                string posFileName = FormatFrameFileName(baseFrameIndex, coord, isNegative: false);
                string posPath = Path.Combine(outputDir, posFileName);
                GrayscalePngEncoder.WriteBinaryPattern(posPath, n, localBuffers.Pos, pixelScale);

                manifestRows[baseFrameIndex - 1] = FormatManifestRow(
                    baseFrameIndex,
                    posFileName,
                    coord,
                    isNegative: false,
                    plan,
                    pixelScale);

                int doneNow = Interlocked.Increment(ref completedFiles);
                if (doneNow == totalFiles || doneNow % 25 == 0)
                {
                    progress?.Report(new PatternGenerationProgress(doneNow, totalFiles, posFileName));
                }

                if (includeNegative)
                {
                    int negFrameIndex = baseFrameIndex + 1;
                    string negFileName = FormatFrameFileName(negFrameIndex, coord, isNegative: true);
                    string negPath = Path.Combine(outputDir, negFileName);
                    GrayscalePngEncoder.WriteBinaryPattern(negPath, n, localBuffers.Neg, pixelScale);

                    manifestRows[negFrameIndex - 1] = FormatManifestRow(
                        negFrameIndex,
                        negFileName,
                        coord,
                        isNegative: true,
                        plan,
                        pixelScale);

                    doneNow = Interlocked.Increment(ref completedFiles);
                    if (doneNow == totalFiles || doneNow % 25 == 0)
                    {
                        progress?.Report(new PatternGenerationProgress(doneNow, totalFiles, negFileName));
                    }
                }

                return localBuffers;
            }, _ => { });
        }, cancellationToken).ConfigureAwait(false);

        string manifestPath = Path.Combine(outputDir, "pattern_manifest.csv");
        var sb = new StringBuilder(totalFiles * 80 + 128);
        sb.AppendLine("FrameIndex,FileName,BasisIndex,SequencyU,SequencyV,Polarity,Method,OrderN,SamplingRatePercent,SubsetStrategy,PixelScale");
        for (int i = 0; i < manifestRows.Length; i++)
        {
            sb.AppendLine(manifestRows[i]);
        }
        await File.WriteAllTextAsync(manifestPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);

        sw.Stop();
        progress?.Report(new PatternGenerationProgress(totalFiles, totalFiles, "全部图案与 manifest 清单已导出"));

        return new PatternGenerationResult(
            OutputDirectory: outputDir,
            ManifestFilePath: manifestPath,
            TotalBases: plan.TotalBases,
            SelectedBases: plan.SelectedBases,
            WrittenImageFiles: totalFiles,
            Elapsed: sw.Elapsed);
    }

    public static string FormatFrameFileName(int frameIndex, BasisIndex2D coord, bool isNegative)
    {
        string pol = isNegative ? "neg" : "pos";
        return $"{frameIndex:D6}_b{coord.BasisOrder:D5}_u{coord.SequencyU:D3}_v{coord.SequencyV:D3}_{pol}.png";
    }

    private static string FormatManifestRow(
        int frameIndex,
        string fileName,
        BasisIndex2D coord,
        bool isNegative,
        PatternGenerationPlan plan,
        int pixelScale)
    {
        string pol = isNegative ? "neg" : "pos";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{frameIndex},{fileName},{coord.BasisOrder},{coord.SequencyU},{coord.SequencyV},{pol},HadamardWalsh,{plan.OrderN},{plan.RequestedSamplingRatePercent:0.0},{plan.SubsetStrategy},{pixelScale}");
    }

    /// <summary>
    /// 渲染 N×N 序率域低频子集采样掩模预览 PNG（选中为纯白 255，未选中为深灰 32）。
    /// </summary>
    public static byte[] RenderSequencyMaskPng(int n, IReadOnlyList<BasisIndex2D> selected, int minVisualSize = 256)
    {
        byte[] mask = new byte[n * n];
        mask.AsSpan().Fill(32);
        for (int i = 0; i < selected.Count; i++)
        {
            var c = selected[i];
            if (c.SequencyU >= 0 && c.SequencyU < n && c.SequencyV >= 0 && c.SequencyV < n)
            {
                mask[c.SequencyU * n + c.SequencyV] = 255;
            }
        }

        int visualScale = Math.Max(1, minVisualSize / Math.Max(1, n));
        return GrayscalePngEncoder.EncodeBinaryPattern(n, mask, visualScale);
    }

    /// <summary>
    /// 零写盘按页生成输出图案的预览 PNG 字节流（低优先级分页查看）。
    /// </summary>
    public static IReadOnlyList<(string Label, string FileName, byte[] PngBytes)> BuildSamplePreviewPagePngs(
        PatternGenerationPlan plan,
        int pageIndex1Based,
        int pageSize = 6)
    {
        int totalFrames = plan.TotalOutputFiles;
        if (totalFrames <= 0 || plan.SelectedCoordinates.Count == 0)
        {
            return [];
        }

        int n = plan.OrderN;
        bool includeNegative = plan.PolarityMode == PatternOutputPolarityMode.ComplementaryPairs;
        int safePageSize = Math.Max(1, pageSize);
        int totalPages = Math.Max(1, (totalFrames + safePageSize - 1) / safePageSize);
        int safePage = Math.Clamp(pageIndex1Based, 1, totalPages);
        int startFrame0 = (safePage - 1) * safePageSize;
        int endFrame0 = Math.Min(totalFrames, startFrame0 + safePageSize);

        var walsh1D = GetWalsh1DMatrix(n);
        int visualScale = Math.Max(1, 128 / Math.Max(1, n));

        var pos = new byte[n * n];
        var neg = new byte[n * n];
        var previews = new List<(string Label, string FileName, byte[] PngBytes)>(endFrame0 - startFrame0);

        int cachedBasisIdx = -1;
        for (int frame0 = startFrame0; frame0 < endFrame0; frame0++)
        {
            int basisIdx = includeNegative ? (frame0 / 2) : frame0;
            bool isNeg = includeNegative && (frame0 % 2 == 1);
            var coord = plan.SelectedCoordinates[basisIdx];

            if (basisIdx != cachedBasisIdx)
            {
                var basis = Build2DWalshBasis(walsh1D, coord.SequencyU, coord.SequencyV);
                ConvertBasisToComplementaryBytes(basis, pos, neg);
                cachedBasisIdx = basisIdx;
            }

            int frameNumber = frame0 + 1;
            string fileName = FormatFrameFileName(frameNumber, coord, isNegative: isNeg);
            string label = $"#{frameNumber} ({coord.SequencyU},{coord.SequencyV}) {(isNeg ? "P-" : "P+")}";
            byte[] png = GrayscalePngEncoder.EncodeBinaryPattern(n, isNeg ? neg : pos, visualScale);
            previews.Add((label, fileName, png));
        }

        return previews;
    }

    /// <summary>
    /// 零写盘快速生成前 maxCount 张输出图案的预览 PNG 字节流。
    /// </summary>
    public static IReadOnlyList<(string Label, string FileName, byte[] PngBytes)> BuildSamplePreviewPngs(
        PatternGenerationPlan plan,
        int maxCount = 6) =>
        BuildSamplePreviewPagePngs(plan, pageIndex1Based: 1, pageSize: maxCount);
}
