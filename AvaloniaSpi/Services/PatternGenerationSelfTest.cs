using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AvaloniaSpi.Models;
using AvaloniaSpi.Services.PatternGeneration;
using MathNet.Numerics.LinearAlgebra;

namespace AvaloniaSpi.Services;

/// <summary>
/// Hadamard-Walsh 图案生成、低频子集、PNG/manifest 批量落盘及基础均值叠加在线重建自动化自检套件。
/// </summary>
public static class PatternGenerationSelfTest
{
    public static void RunAll()
    {
        Console.WriteLine("=== [5/6] 校验 Hadamard-Walsh 图案生成、PNG/Manifest 落盘与均值叠加在线重建 ===");

        VerifySylvesterHadamardAndWalshSequency();
        Verify2DKroneckerOrthogonalityAndComplementaryBytes();
        VerifySubsetSamplingRatesAndLowFrequencyOrdering();
        VerifyReservedFourierFsiMethod();
        VerifyBatchPngExportManifestAndNaturalSort();
        VerifyOnlineMeanSuperpositionReconstructor();
        VerifyProgressiveInverseWalshSimulationAndCsvAudit();
    }

    private static void VerifySylvesterHadamardAndWalshSequency()
    {
        int[] orders = [2, 4, 8, 16, 32];
        foreach (int n in orders)
        {
            Matrix<double> h = HadamardWalshPatternGenerator.BuildSylvesterHadamard(n);
            Assert(h.RowCount == n && h.ColumnCount == n, $"H_{n} 尺寸错误");

            for (int r = 0; r < n; r++)
            {
                for (int c = 0; c < n; c++)
                {
                    double v = h[r, c];
                    Assert(v == 1.0 || v == -1.0, $"H_{n}[{r},{c}] 元素应为 ±1，实际 {v}");
                }
            }

            Matrix<double> hht = h * h.Transpose();
            AssertOrthogonalScaledIdentity(hht, n, $"H_{n}");

            Matrix<double> w = HadamardWalshPatternGenerator.ReorderToWalshSequency(h);
            for (int r = 0; r < n; r++)
            {
                int seq = HadamardWalshPatternGenerator.CountRowSequency(w, r);
                Assert(seq == r, $"W_{n} 第 {r} 行过零序率期望 {r}，实际 {seq}");
            }

            Matrix<double> wwt = w * w.Transpose();
            AssertOrthogonalScaledIdentity(wwt, n, $"W_{n}");
        }
    }

    private static void Verify2DKroneckerOrthogonalityAndComplementaryBytes()
    {
        const int n = 8;
        Matrix<double> w = HadamardWalshPatternGenerator.GetWalsh1DMatrix(n);
        int totalBases = n * n;
        var flattened = new double[totalBases][];
        var pos = new byte[totalBases];
        var neg = new byte[totalBases];

        for (int u = 0; u < n; u++)
        {
            for (int v = 0; v < n; v++)
            {
                int idx = u * n + v;
                var basis = HadamardWalshPatternGenerator.Build2DWalshBasis(w, u, v);
                Assert(basis.RowCount == n && basis.ColumnCount == n, $"二维基底 ({u},{v}) 尺寸错误");

                HadamardWalshPatternGenerator.ConvertBasisToComplementaryBytes(basis, pos, neg);
                var flat = new double[totalBases];
                for (int y = 0; y < n; y++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        int p = y * n + x;
                        Assert(pos[p] is 0 or 255, $"P+ 像素必须为 0 或 255，实际 {pos[p]}");
                        Assert(neg[p] is 0 or 255, $"P- 像素必须为 0 或 255，实际 {neg[p]}");
                        Assert(pos[p] + neg[p] == 255, "P+ 与 P- 必须严格互补");
                        double reconstructed = (pos[p] - neg[p]) / 255.0;
                        Assert(Math.Abs(reconstructed - basis[y, x]) < 1e-12, "(P+ - P-)/255 必须还原基底");
                        flat[p] = basis[y, x];
                    }
                }
                flattened[idx] = flat;
            }
        }

        for (int i = 0; i < totalBases; i++)
        {
            for (int j = 0; j < totalBases; j++)
            {
                double dot = 0.0;
                for (int p = 0; p < totalBases; p++)
                {
                    dot += flattened[i][p] * flattened[j][p];
                }
                double expected = i == j ? totalBases : 0.0;
                Assert(Math.Abs(dot - expected) < 1e-9, $"二维基底正交性失败: <B_{i}, B_{j}> = {dot}, 期望 {expected}");
            }
        }
    }

    private static void VerifySubsetSamplingRatesAndLowFrequencyOrdering()
    {
        Assert(HadamardWalshPatternGenerator.NormalizeSamplingRate(12.56m) == 12.6m, "采样率未正确保留 1 位小数");
        Assert(HadamardWalshPatternGenerator.NormalizeSamplingRate(0.01m) == 0.1m, "采样率下限裁剪错误");
        Assert(HadamardWalshPatternGenerator.NormalizeSamplingRate(150.4m) == 100.0m, "采样率上限裁剪错误");

        const int n = 16;
        decimal[] rates = [10.0m, 12.5m, 100.0m];
        foreach (var rate in rates)
        {
            int expectedCount = (int)Math.Round(n * n * (double)rate / 100.0, MidpointRounding.AwayFromZero);

            var zig = HadamardWalshPatternGenerator.SelectSubsetCoordinates(n, rate, PatternSubsetStrategy.LowFrequencyZigZag);
            Assert(zig.Count == expectedCount, $"Zig-Zag {rate}% 数量期望 {expectedCount}，实际 {zig.Count}");
            Assert(zig[0].SequencyU == 0 && zig[0].SequencyV == 0, "Zig-Zag 首项必须为 DC (0,0)");
            for (int i = 1; i < zig.Count; i++)
            {
                int prevSum = zig[i - 1].SequencyU + zig[i - 1].SequencyV;
                int currSum = zig[i].SequencyU + zig[i].SequencyV;
                Assert(currSum >= prevSum, "Zig-Zag 序率之和 u+v 必须单调非递减");
            }

            var radial = HadamardWalshPatternGenerator.SelectSubsetCoordinates(n, rate, PatternSubsetStrategy.LowFrequencyRadial);
            Assert(radial.Count == expectedCount, $"Radial {rate}% 数量期望 {expectedCount}，实际 {radial.Count}");
            Assert(radial[0].SequencyU == 0 && radial[0].SequencyV == 0, "Radial 首项必须为 DC (0,0)");
            for (int i = 1; i < radial.Count; i++)
            {
                int prevR2 = zig.Count > 0 ? radial[i - 1].SequencyU * radial[i - 1].SequencyU + radial[i - 1].SequencyV * radial[i - 1].SequencyV : 0;
                int currR2 = radial[i].SequencyU * radial[i].SequencyU + radial[i].SequencyV * radial[i].SequencyV;
                Assert(currR2 >= prevR2, "Radial 序率半径平方 u²+v² 必须单调非递减");
            }
        }
    }

    private static void VerifyReservedFourierFsiMethod()
    {
        var fsi = PatternGeneratorRegistry.GetGenerator(PatternGenerationMethod.FourierFsi);
        Assert(!fsi.IsImplemented, "FSI 预留方法 IsImplemented 必须为 false");

        bool threw = false;
        try
        {
            fsi.BuildPlan(new PatternGenerationOptions { Method = PatternGenerationMethod.FourierFsi });
        }
        catch (NotSupportedException)
        {
            threw = true;
        }
        Assert(threw, "FSI 预留方法调用 BuildPlan 应抛出 NotSupportedException");
    }

    private static void VerifyBatchPngExportManifestAndNaturalSort()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "avalonia_spi_patgen_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var generator = PatternGeneratorRegistry.GetGenerator(PatternGenerationMethod.HadamardWalsh);

            // 1. 互补成对 P+/P- 模式 (N=8, 25% -> 16 bases -> 32 PNG)
            var pairOptions = new PatternGenerationOptions
            {
                OrderN = 8,
                SamplingRatePercent = 25.0m,
                SubsetStrategy = PatternSubsetStrategy.LowFrequencyZigZag,
                PolarityMode = PatternOutputPolarityMode.ComplementaryPairs,
                PixelScale = 2,
                OutputRootDirectory = tempRoot,
                CreateTimestampSubfolder = true
            };
            var pairResult = generator.GenerateAsync(pairOptions).GetAwaiter().GetResult();
            Assert(pairResult.SelectedBases == 16, $"互补模式选中基底期望 16，实际 {pairResult.SelectedBases}");
            Assert(pairResult.WrittenImageFiles == 32, $"互补模式导出图片数期望 32，实际 {pairResult.WrittenImageFiles}");

            var sortedFiles = Directory.EnumerateFiles(pairResult.OutputDirectory, "*.png")
                .Select(f => Path.GetFileName(f)!)
                .OrderBy(f => f, NaturalStringComparer.Instance)
                .ToList();
            Assert(sortedFiles.Count == 32, $"实际 PNG 文件数期望 32，实际 {sortedFiles.Count}");

            for (int i = 0; i < sortedFiles.Count; i += 2)
            {
                string posName = sortedFiles[i]!;
                string negName = sortedFiles[i + 1]!;
                Assert(posName.EndsWith("_pos.png", StringComparison.Ordinal), $"自然排序第 {i} 项应为 pos: {posName}");
                Assert(negName.EndsWith("_neg.png", StringComparison.Ordinal), $"自然排序第 {i + 1} 项应为 neg: {negName}");

                Assert(GrayscalePngEncoder.TryDecodeGrayscalePng(Path.Combine(pairResult.OutputDirectory, posName), out int pw, out int ph, out byte[] posPx), "正片 PNG 解码失败");
                Assert(GrayscalePngEncoder.TryDecodeGrayscalePng(Path.Combine(pairResult.OutputDirectory, negName), out int nw, out int nh, out byte[] negPx), "负片 PNG 解码失败");
                Assert(pw == 16 && ph == 16 && nw == 16 && nh == 16, "PixelScale=2 时 PNG 尺寸应为 16×16");
                for (int p = 0; p < posPx.Length; p++)
                {
                    Assert(posPx[p] + negPx[p] == 255, "导出后的 P+/P- PNG 像素必须严格互补");
                }
            }

            string[] manifestLines = File.ReadAllLines(pairResult.ManifestFilePath, Encoding.UTF8);
            Assert(manifestLines.Length == 33, $"manifest 行数期望 33（含表头），实际 {manifestLines.Length}");
            Assert(manifestLines[0].StartsWith("FrameIndex,FileName,BasisIndex,SequencyU,SequencyV,Polarity", StringComparison.Ordinal), "manifest 表头不匹配");

            // 2. 仅正片模式 (N=8, 25% -> 16 bases -> 16 PNG)
            var posOnlyOptions = pairOptions with
            {
                PolarityMode = PatternOutputPolarityMode.PositiveOnly,
                PixelScale = 1,
                OutputRootDirectory = Path.Combine(tempRoot, "pos_only"),
                CreateTimestampSubfolder = false
            };
            var posOnlyResult = generator.GenerateAsync(posOnlyOptions).GetAwaiter().GetResult();
            Assert(posOnlyResult.WrittenImageFiles == 16, $"仅正片模式导出图片数期望 16，实际 {posOnlyResult.WrittenImageFiles}");

            // 3. 分页按需预览：互补模式第 2 页应返回帧 #7 ~ #12（P+ / P- 成对）
            var pairPlan = generator.BuildPlan(pairOptions);
            var page2 = HadamardWalshPatternGenerator.BuildSamplePreviewPagePngs(pairPlan, pageIndex1Based: 2, pageSize: 6);
            Assert(page2.Count == 6, $"第 2 页预览数量期望 6，实际 {page2.Count}");
            Assert(page2[0].Label.StartsWith("#7 ", StringComparison.Ordinal) && page2[0].Label.EndsWith("P+", StringComparison.Ordinal),
                $"第 2 页首张标签异常: {page2[0].Label}");
            Assert(page2[5].Label.StartsWith("#12 ", StringComparison.Ordinal) && page2[5].Label.EndsWith("P-", StringComparison.Ordinal),
                $"第 2 页末张标签异常: {page2[5].Label}");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void VerifyOnlineMeanSuperpositionReconstructor()
    {
        const int n = 8;
        string tempRoot = Path.Combine(Path.GetTempPath(), "avalonia_spi_recon_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // 构造 8x8 居中亮矩形目标图像
            double[] target = new double[n * n];
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    bool inside = x >= 2 && x <= 5 && y >= 2 && y <= 5;
                    target[y * n + x] = inside ? 1.0 : 0.0;
                }
            }

            var generator = PatternGeneratorRegistry.GetGenerator(PatternGenerationMethod.HadamardWalsh);
            var genResult = generator.GenerateAsync(new PatternGenerationOptions
            {
                OrderN = n,
                SamplingRatePercent = 100.0m,
                SubsetStrategy = PatternSubsetStrategy.LowFrequencyZigZag,
                PolarityMode = PatternOutputPolarityMode.ComplementaryPairs,
                PixelScale = 1,
                OutputRootDirectory = tempRoot,
                CreateTimestampSubfolder = false
            }).GetAwaiter().GetResult();

            var files = Directory.EnumerateFiles(genResult.OutputDirectory, "*.png")
                .OrderBy(f => Path.GetFileName(f)!, NaturalStringComparer.Instance)
                .ToList();
            Assert(files.Count == n * n * 2, "全采样互补图案数量错误");

            var snapshots = new List<ReconstructionSnapshot>();
            using (var reconstructor = new OnlineMeanSuperpositionReconstructor())
            {
                reconstructor.SnapshotReady += s =>
                {
                    lock (snapshots) snapshots.Add(s);
                };

                for (int i = 0; i < files.Count; i++)
                {
                    Assert(GrayscalePngEncoder.TryDecodeGrayscalePng(files[i], out int w, out int h, out byte[] px), "解码采样图失败");
                    Assert(w == n && h == n, "测试图案尺寸异常");
                    double intensity = 0.0;
                    for (int p = 0; p < px.Length; p++)
                    {
                        intensity += target[p] * (px[p] / 255.0);
                    }

                    reconstructor.EnqueueFrame(new ReconstructionFrameInput(
                        PatternFilePath: files[i],
                        IsBuiltInSamplePattern: false,
                        IsInverted: false,
                        MeanAdcValue: intensity,
                        FrameNumber: i + 1));
                }

                Assert(reconstructor.FlushAndWait(TimeSpan.FromSeconds(5)), "在线重建线程未在超时内完成刷新");
            }

            Assert(snapshots.Count > 0, "在线重建器应至少产生 1 次快照");
            var finalFull = snapshots[^1];
            Assert(finalFull.ReconstructedFrames == n * n * 2, $"全采样重建帧数期望 {n * n * 2}，实际 {finalFull.ReconstructedFrames}");
            Assert(GrayscalePngEncoder.TryDecodeGrayscalePng(finalFull.GrayscalePngBytes, out int rw, out int rh, out byte[] reconPx), "重建 PNG 解码失败");
            Assert(rw == n && rh == n, "重建图尺寸错误");

            double fullCorr = ComputePearsonCorrelation(target, reconPx.Select(b => (double)b).ToArray());
            Assert(fullCorr > 0.999, $"全采样均值叠加重建相关系数期望 > 0.999，实际 {fullCorr:F6}");

            // 验证 25% 低频欠采样仍具有强正相关 (> 0.7)
            int partialFrames = 16 * 2;
            snapshots.Clear();
            using (var partialRecon = new OnlineMeanSuperpositionReconstructor())
            {
                partialRecon.SnapshotReady += s =>
                {
                    lock (snapshots) snapshots.Add(s);
                };

                for (int i = 0; i < partialFrames; i++)
                {
                    GrayscalePngEncoder.TryDecodeGrayscalePng(files[i], out _, out _, out byte[] px);
                    double intensity = 0.0;
                    for (int p = 0; p < px.Length; p++)
                    {
                        intensity += target[p] * (px[p] / 255.0);
                    }
                    partialRecon.EnqueueFrame(new ReconstructionFrameInput(files[i], false, false, intensity, i + 1));
                }

                Assert(partialRecon.FlushAndWait(TimeSpan.FromSeconds(5)), "欠采样在线重建线程未完成刷新");
            }

            Assert(snapshots.Count > 0, "欠采样重建器应产生快照");
            GrayscalePngEncoder.TryDecodeGrayscalePng(snapshots[^1].GrayscalePngBytes, out _, out _, out byte[] partialPx);
            double partialCorr = ComputePearsonCorrelation(target, partialPx.Select(b => (double)b).ToArray());
            Assert(partialCorr > 0.7, $"25% 低频欠采样重建相关系数期望 > 0.7，实际 {partialCorr:F4}");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void VerifyProgressiveInverseWalshSimulationAndCsvAudit()
    {
        Console.WriteLine("=== [6/6] 校验渐进式逆 Walsh 变换、均值叠加等价核对、帧延迟与 CSV 诊断 ===");

        // 1. 分离 2D 逆 Walsh 在强环境直流偏置 (DC=500) 下完美还原非对称字母 F（无翻转/转置错误）
        foreach (int n in new[] { 16, 32 })
        {
            var sim = WalshProgressiveReconstructor.SimulateSampling(new SimulationRequest
            {
                OrderN = n,
                SamplingRatePercent = 100.0m,
                PolarityMode = PatternOutputPolarityMode.ComplementaryPairs,
                TargetScene = SyntheticTargetScene.AsymmetricLetterF,
                AmbientDcOffset = 500.0,
                NoisePercent = 0.0,
                FrameLag = 0
            });

            var inv = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                sim,
                sim.BasisOrder.Count,
                WalshReconstructionAlgorithm.InverseWalshTransform,
                new ReconstructionPostProcessOptions(ClipNegativeValues: true));

            Assert(inv.PearsonCorrelation > 0.99999, $"N={n} 逆 Walsh 全采样相关系数期望 > 0.99999，实际 {inv.PearsonCorrelation:F6}");

            // 2. 渐进单调性（10% < 30% < 100%）
            var inv10 = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                sim, Math.Max(1, sim.BasisOrder.Count / 10), WalshReconstructionAlgorithm.InverseWalshTransform, new());
            var inv30 = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                sim, Math.Max(1, sim.BasisOrder.Count * 3 / 10), WalshReconstructionAlgorithm.InverseWalshTransform, new());
            Assert(inv10.PearsonCorrelation > 0.4, $"N={n} 10% 低序重建相关性应 > 0.4，实际 {inv10.PearsonCorrelation:F4}");
            Assert(inv30.PearsonCorrelation > inv10.PearsonCorrelation, $"N={n} 30% 相关性应大于 10%");
            Assert(inv.PearsonCorrelation > inv30.PearsonCorrelation, $"N={n} 100% 相关性应大于 30%");

            // 3. 核对互补成对 P+/P- 下「逆 Walsh」与「基础均值叠加」严格等价
            if (n == 16)
            {
                var meanSup = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                    sim, sim.BasisOrder.Count, WalshReconstructionAlgorithm.MeanSuperpositionZeroMean, new(ClipNegativeValues: true));
                double eqCorr = WalshProgressiveReconstructor.ComputePearsonCorrelation(
                    inv.ReconstructedGrayBytes.Select(b => (double)b).ToArray(),
                    meanSup.ReconstructedGrayBytes.Select(b => (double)b).ToArray());
                Assert(eqCorr > 0.9999, $"互补成对下逆 Walsh 与均值叠加互相关期望 > 0.9999，实际 {eqCorr:F6}");

                var halfInv = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                    sim, sim.BasisOrder.Count / 2, WalshReconstructionAlgorithm.InverseWalshTransform, new(ClipNegativeValues: true));
                var halfMean = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
                    sim, sim.BasisOrder.Count / 2, WalshReconstructionAlgorithm.MeanSuperpositionZeroMean, new(ClipNegativeValues: true));
                double halfEqCorr = WalshProgressiveReconstructor.ComputePearsonCorrelation(
                    halfInv.ReconstructedGrayBytes.Select(b => (double)b).ToArray(),
                    halfMean.ReconstructedGrayBytes.Select(b => (double)b).ToArray());
                Assert(halfEqCorr > 0.9999, $"50% 互补成对下逆 Walsh 与均值叠加互相关期望 > 0.9999，实际 {halfEqCorr:F6}");
            }
        }

        // 4. 单路 pos-only 下逆 Walsh 使用 AC 均值直流校正（即便存在强环境杂散光 D=200，相关性仍 > 0.999）
        var simPosOnly = WalshProgressiveReconstructor.SimulateSampling(new SimulationRequest
        {
            OrderN = 16,
            SamplingRatePercent = 100.0m,
            PolarityMode = PatternOutputPolarityMode.PositiveOnly,
            TargetScene = SyntheticTargetScene.AsymmetricLetterF,
            AmbientDcOffset = 200.0
        });
        var posOnlyInv = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
            simPosOnly, simPosOnly.BasisOrder.Count, WalshReconstructionAlgorithm.InverseWalshTransform, new(ClipNegativeValues: true));
        Assert(posOnlyInv.PearsonCorrelation > 0.999, $"单路正片（含 DC=200 杂散光）逆 Walsh 相关性期望 > 0.999，实际 {posOnlyInv.PearsonCorrelation:F6}");

        // 5. 帧延迟破坏与 Real CSV 解析/延迟补偿/重复差分检测
        var simLag = WalshProgressiveReconstructor.SimulateSampling(new SimulationRequest
        {
            OrderN = 8,
            SamplingRatePercent = 100.0m,
            PolarityMode = PatternOutputPolarityMode.ComplementaryPairs,
            TargetScene = SyntheticTargetScene.SquareRing,
            FrameLag = 3
        });
        var badLagRecon = WalshProgressiveReconstructor.ReconstructSimulatedPrefix(
            simLag, simLag.BasisOrder.Count, WalshReconstructionAlgorithm.InverseWalshTransform, new());
        Assert(badLagRecon.PearsonCorrelation < 0.7, $"帧延迟 lag=3 未补偿时相关性应显著下降，实际 {badLagRecon.PearsonCorrelation:F4}");

        string tempDir = Path.Combine(Path.GetTempPath(), "avalonia_spi_csv_audit_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tempDir);

            // 5a. 带 lag=3 的真实 CSV 通过补偿 lag=3 应恢复图像
            string lagCsv = Path.Combine(tempDir, "lag3.csv");
            var sbLag = new StringBuilder("Pattern,ADC_1\n");
            for (int i = 0; i < simLag.BasisOrder.Count; i++)
            {
                var c = simLag.BasisOrder[i];
                sbLag.AppendLine($"{i * 2 + 1:D6}_b{c.BasisOrder:D5}_u{c.SequencyU:D3}_v{c.SequencyV:D3}_pos.png,{simLag.PositiveReadings[i]:F4}");
                sbLag.AppendLine($"{i * 2 + 2:D6}_b{c.BasisOrder:D5}_u{c.SequencyU:D3}_v{c.SequencyV:D3}_neg.png,{simLag.NegativeReadings![i]:F4}");
            }
            File.WriteAllText(lagCsv, sbLag.ToString(), Encoding.UTF8);

            var parsedLag = WalshProgressiveReconstructor.ParseRealExperimentCsv(lagCsv);
            Assert(parsedLag.InferredOrderN == 8 && parsedLag.HasComplementaryPairs && !parsedLag.DetectedDoubleDifferential, "lag CSV 解析元数据异常");
            var recoveredLag = WalshProgressiveReconstructor.ReconstructRealCsv(
                parsedLag, frameLag: 3, WalshReconstructionAlgorithm.InverseWalshTransform, new(ClipNegativeValues: true));
            double lagRecCorr = WalshProgressiveReconstructor.ComputePearsonCorrelation(
                simLag.GroundTruth01, recoveredLag.Eval.ReconstructedGrayBytes.Select(b => b / 255.0).ToArray());
            Assert(lagRecCorr > 0.98, $"lag=3 补偿后重建相关系数期望 > 0.98，实际 {lagRecCorr:F4}");

            // 5b. 重复差分 (.png+ / .png- 与 _pos / _neg 共存) 告警检测
            string ddCsv = Path.Combine(tempDir, "double_diff.csv");
            File.WriteAllText(ddCsv,
                "Pattern,ADC_1\n" +
                "000001_b00001_u000_v000_pos.png+,100\n" +
                "000001_b00001_u000_v000_pos.png-,50\n" +
                "000002_b00001_u000_v000_neg.png+,50\n" +
                "000002_b00001_u000_v000_neg.png-,100\n", Encoding.UTF8);
            var parsedDd = WalshProgressiveReconstructor.ParseRealExperimentCsv(ddCsv);
            Assert(parsedDd.DetectedDoubleDifferential, "未能检出重复差分异常");

            // 6. 验证升级后的 OnlineMeanSuperpositionReconstructor 在逆 Walsh 渐进模式下精度 > 0.999
            var genResult = PatternGeneratorRegistry.GetGenerator(PatternGenerationMethod.HadamardWalsh).GenerateAsync(
                new PatternGenerationOptions
                {
                    OrderN = 8,
                    SamplingRatePercent = 100.0m,
                    PolarityMode = PatternOutputPolarityMode.ComplementaryPairs,
                    OutputRootDirectory = tempDir,
                    CreateTimestampSubfolder = true
                }).GetAwaiter().GetResult();

            var files = Directory.EnumerateFiles(genResult.OutputDirectory, "*.png")
                .OrderBy(f => Path.GetFileName(f)!, NaturalStringComparer.Instance)
                .ToList();
            double[] gt8 = WalshProgressiveReconstructor.GenerateTargetScene(SyntheticTargetScene.SquareRing, 8);
            var snaps = new List<ReconstructionSnapshot>();
            using (var liveRecon = new OnlineMeanSuperpositionReconstructor { Algorithm = WalshReconstructionAlgorithm.InverseWalshTransform })
            {
                liveRecon.SnapshotReady += s => { lock (snaps) snaps.Add(s); };
                for (int i = 0; i < files.Count; i++)
                {
                    GrayscalePngEncoder.TryDecodeGrayscalePng(files[i], out _, out _, out byte[] px);
                    double intensity = 0.0;
                    for (int p = 0; p < px.Length; p++) intensity += gt8[p] * (px[p] / 255.0);
                    liveRecon.EnqueueFrame(new ReconstructionFrameInput(files[i], false, false, intensity, i + 1));
                }
                Assert(liveRecon.FlushAndWait(TimeSpan.FromSeconds(5)), "在线逆 Walsh 重建线程刷新超时");
            }
            Assert(snaps.Count > 0 && snaps[^1].AlgorithmUsedLabel == "逆 Walsh 渐进", "在线重建器应报告逆 Walsh 渐进模式");
            GrayscalePngEncoder.TryDecodeGrayscalePng(snaps[^1].GrayscalePngBytes, out _, out _, out byte[] livePx);
            double liveCorr = WalshProgressiveReconstructor.ComputePearsonCorrelation(gt8, livePx.Select(b => (double)b).ToArray());
            Assert(liveCorr > 0.999, $"在线逆 Walsh 重建相关系数期望 > 0.999，实际 {liveCorr:F6}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        // 7. 验证全黑背景噪声扣除函数（精确均值、四舍五入、Int16 夹紧及扣背景后重建精度）
        short[] rawWithBg = [610, 620, 600];
        short[] relative = WalshProgressiveReconstructor.SubtractDarkBaseline(rawWithBg, 600.4, out double relMean);
        Assert(relative.SequenceEqual(new short[] { 10, 20, 0 }), "全黑背景扣除结果不匹配");
        Assert(Math.Abs(relMean - 9.6) < 1e-9, $"精确相对光强均值期望 9.6，实际 {relMean}");

        short[] extremeRaw = [short.MinValue, short.MaxValue];
        short[] clampedNeg = WalshProgressiveReconstructor.SubtractDarkBaseline(extremeRaw, 5000.0, out _);
        Assert(clampedNeg[0] == short.MinValue, "下溢出应夹紧至 short.MinValue");
        short[] clampedPos = WalshProgressiveReconstructor.SubtractDarkBaseline(extremeRaw, -5000.0, out _);
        Assert(clampedPos[1] == short.MaxValue, "上溢出应夹紧至 short.MaxValue");
    }

    private static double ComputePearsonCorrelation(double[] a, double[] b)
    {
        double meanA = a.Average();
        double meanB = b.Average();
        double num = 0.0, denA = 0.0, denB = 0.0;
        for (int i = 0; i < a.Length; i++)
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

    private static void AssertOrthogonalScaledIdentity(Matrix<double> mat, int n, string label)
    {
        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++)
            {
                double expected = r == c ? n : 0.0;
                Assert(Math.Abs(mat[r, c] - expected) < 1e-9, $"{label} 正交性失败 [{r},{c}]: 期望 {expected}，实际 {mat[r, c]}");
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("图案生成/重建自检失败: " + message);
        }
    }
}
