using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AvaloniaSpi.Services.PatternGeneration;
using NModbus.IO;

namespace AvaloniaSpi.Services;

/// <summary>
/// 端到端 Modbus RTU (NModbus + 自定义 0x41) 主从协议、故障注入重发、单均值列 CSV 与 Walsh 重建兼容性自检套件。
/// 通过命令行 `--self-test` 触发运行（无需连接物理串口硬件）。
/// </summary>
public static class ProtocolSelfTest
{
    private enum FaultMode
    {
        None,
        FlipOneCrcBit,
        TimeoutSilence,
        SlaveBusyException
    }

    /// <summary>
    /// 内存 Mock ESP32-C3 Modbus RTU 从站：按真实字节流校验 CRC-16/MODBUS 并应答 0x06 / 0x41。
    /// </summary>
    private sealed class MockModbusSlaveStreamResource : IStreamResource
    {
        private readonly Queue<byte> _rxQueue = new();
        private readonly List<byte> _txAccumulator = new(16);

        public int InfiniteTimeout => Timeout.Infinite;
        public int ReadTimeout { get; set; } = 500;
        public int WriteTimeout { get; set; } = 500;

        public byte SlaveId { get; set; } = 1;
        public ushort LastRateCode { get; private set; } = 0xFFFF;
        public ushort LastSampleCount { get; private set; }
        public float NextMeanResponse { get; set; } = 12345.625f;
        public FaultMode NextFault { get; set; } = FaultMode.None;
        public byte[]? LastRawRequestFrame { get; private set; }
        public int TotalRequestsReceived { get; private set; }

        public void DiscardInBuffer()
        {
            _rxQueue.Clear();
            _txAccumulator.Clear();
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                _txAccumulator.Add(buffer[offset + i]);
            }

            TryProcessRequest();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (_rxQueue.Count == 0)
            {
                throw new TimeoutException("Mock 从站静默（模拟超时）。");
            }

            int n = Math.Min(count, _rxQueue.Count);
            for (int i = 0; i < n; i++)
            {
                buffer[offset + i] = _rxQueue.Dequeue();
            }
            return n;
        }

        private void TryProcessRequest()
        {
            if (_txAccumulator.Count < 2) return;
            byte fc = _txAccumulator[1];
            int expectedLen = fc switch
            {
                0x06 => 8,
                0x41 => 6,
                _ => -1
            };

            if (expectedLen < 0 || _txAccumulator.Count < expectedLen)
            {
                return;
            }

            byte[] req = _txAccumulator.Take(expectedLen).ToArray();
            _txAccumulator.RemoveRange(0, expectedLen);
            LastRawRequestFrame = req;
            TotalRequestsReceived++;

            // 校验请求帧 CRC-16/MODBUS（不通过则按规范静默丢弃）
            ushort expectedCrc = ModbusAdcProtocol.ComputeCrc16Modbus(req.AsSpan(0, expectedLen - 2));
            ushort actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(req.AsSpan(expectedLen - 2, 2));
            if (expectedCrc != actualCrc)
            {
                return;
            }

            if (req[0] != SlaveId)
            {
                return;
            }

            // 仅消费一次故障注入，便于验证重发自愈
            var fault = NextFault;
            NextFault = FaultMode.None;

            if (fault == FaultMode.TimeoutSilence)
            {
                return;
            }

            if (fault == FaultMode.SlaveBusyException)
            {
                EnqueueWithCrc([SlaveId, (byte)(fc | 0x80), ModbusAdcProtocol.SlaveBusyExceptionCode]);
                return;
            }

            if (fc == 0x06)
            {
                ushort regAddr = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(2, 2));
                ushort regVal = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(4, 2));
                if (regAddr != ModbusAdcProtocol.SpsHoldingRegisterAddress || !Ads1115SpsCatalog.TryGetSps(regVal, out _))
                {
                    EnqueueWithCrc([SlaveId, 0x86, 0x02]); // Illegal Data Address/Value
                    return;
                }

                LastRateCode = regVal;
                EnqueueRaw(req, flipCrcBit: fault == FaultMode.FlipOneCrcBit); // 原样回显
                return;
            }

            if (fc == 0x41)
            {
                ushort sampleCount = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(2, 2));
                if (sampleCount < 1)
                {
                    EnqueueWithCrc([SlaveId, 0xC1, 0x03]); // Illegal Data Value
                    return;
                }

                LastSampleCount = sampleCount;
                byte[] respBody = new byte[7];
                respBody[0] = SlaveId;
                respBody[1] = 0x41;
                respBody[2] = ModbusAdcProtocol.SampleMeanByteCount;
                BinaryPrimitives.WriteSingleBigEndian(respBody.AsSpan(3, 4), NextMeanResponse);
                EnqueueWithCrc(respBody, flipCrcBit: fault == FaultMode.FlipOneCrcBit);
            }
        }

        private void EnqueueWithCrc(byte[] body, bool flipCrcBit = false)
        {
            byte[] full = new byte[body.Length + 2];
            Buffer.BlockCopy(body, 0, full, 0, body.Length);
            ushort crc = ModbusAdcProtocol.ComputeCrc16Modbus(body);
            BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(body.Length, 2), crc);
            EnqueueRaw(full, flipCrcBit);
        }

        private void EnqueueRaw(byte[] full, bool flipCrcBit)
        {
            if (flipCrcBit && full.Length >= 2)
            {
                full[^1] ^= 0x01;
            }

            for (int i = 0; i < full.Length; i++)
            {
                _rxQueue.Enqueue(full[i]);
            }
        }

        public void Dispose()
        {
            _rxQueue.Clear();
            _txAccumulator.Clear();
        }
    }

    public static int RunAll()
    {
        Console.WriteLine("=== [1/6] 校验 ADS1115 0..7 速率映射、CRC-16/MODBUS 与动态超时窗口 ===");
        ushort asciiCrc = ModbusAdcProtocol.ComputeCrc16Modbus("123456789"u8);
        Assert(asciiCrc == 0x4B37, $"CRC('123456789') 期望 0x4B37，实际 0x{asciiCrc:X4}");

        Assert(Ads1115SpsCatalog.Options.Count == 8, "ADS1115 应包含完整 8 档速率 (0..7)");
        Assert(Ads1115SpsCatalog.DefaultSps == 250 && Ads1115SpsCatalog.DefaultRateCode == 5,
            $"默认采样率应为 250 SPS (代码 5)，实际 {Ads1115SpsCatalog.DefaultSps} (代码 {Ads1115SpsCatalog.DefaultRateCode})");
        Assert(Ads1115SpsCatalog.TryGetCode(860, out ushort code860) && code860 == 7, "860 SPS 应映射至代码 7");
        Assert(Ads1115SpsCatalog.TryGetCode(8, out ushort code8) && code8 == 0, "8 SPS 应映射至代码 0");
        Assert(!Ads1115SpsCatalog.TryGetCode(500, out _), "非法 SPS 500 应被拒绝");

        int fastTimeout = Ads1115SpsCatalog.CalculateRecommendedTimeoutMs(400, 860, 500);
        double fastAcq = Ads1115SpsCatalog.CalculateAcquireWindowMs(400, 860);
        Assert(fastTimeout > fastAcq + 450, $"动态超时 ({fastTimeout}ms) 必须严格覆盖采集窗口 ({fastAcq:F1}ms) + 余量");

        int slowTimeout = Ads1115SpsCatalog.CalculateRecommendedTimeoutMs(100, 128, 500);
        double slowAcq = Ads1115SpsCatalog.CalculateAcquireWindowMs(100, 128);
        Assert(slowTimeout > slowAcq + 450, $"低速动态超时 ({slowTimeout}ms) 必须严格覆盖采集窗口 ({slowAcq:F1}ms) + 余量");

        Console.WriteLine("=== [2/6] 校验真实 NModbus 0x06 写速率指令 (860 SPS -> 01 06 00 00 00 07 C8 08) ===");
        var mock = new MockModbusSlaveStreamResource();
        using (var svc = new ModbusSerialService())
        {
            svc.OpenWithCustomResourceForTest(mock);
            var writeRes = svc.WriteSpsRateAsync(slaveId: 1, targetSps: 860, timeoutMs: 500, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(writeRes.Success && writeRes.ActiveSps == 860 && writeRes.RateCode == 7 && writeRes.Attempts == 1,
                $"0x06 写入失败: {writeRes.Message}");
            Assert(mock.LastRateCode == 7, $"从站应收到速率代码 7，实际 {mock.LastRateCode}");

            byte[] expected06 = [0x01, 0x06, 0x00, 0x00, 0x00, 0x07, 0xC8, 0x08];
            Assert(mock.LastRawRequestFrame is not null && mock.LastRawRequestFrame.SequenceEqual(expected06),
                $"0x06 原始帧不匹配: 实际 {ModbusAdcProtocol.FormatHex(mock.LastRawRequestFrame ?? [])}");

            Console.WriteLine("=== [3/6] 校验真实 NModbus 自定义 0x41 单次触发均值 (正/负 IEEE-754 float32 BE) ===");
            mock.NextMeanResponse = 12345.625f;
            var posRes = svc.SampleMeanAsync(slaveId: 1, sampleCount: 400, timeoutMs: 1000, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(posRes.Success && posRes.Attempts == 1, $"0x41 正数均值请求失败: {posRes.Message}");
            Assert(Math.Abs(posRes.MeanAdcRaw - 12345.625f) < 1e-4, $"均值解析错误: {posRes.MeanAdcRaw}");
            Assert(Math.Abs(posRes.Voltage - 12345.625 * 0.000125) < 1e-6, $"电压换算错误: {posRes.Voltage}");
            Assert(mock.LastRawRequestFrame is { Length: 6 } &&
                   mock.LastRawRequestFrame[0] == 0x01 &&
                   mock.LastRawRequestFrame[1] == 0x41 &&
                   mock.LastRawRequestFrame[2] == 0x01 &&
                   mock.LastRawRequestFrame[3] == 0x90,
                $"0x41 请求帧格式不匹配: {ModbusAdcProtocol.FormatHex(mock.LastRawRequestFrame ?? [])}");

            mock.NextMeanResponse = -12.375f;
            var negRes = svc.SampleMeanAsync(slaveId: 1, sampleCount: 50, timeoutMs: 1000, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(negRes.Success && Math.Abs(negRes.MeanAdcRaw - (-12.375f)) < 1e-4,
                $"0x41 负数均值解析错误: {negRes.Message}");

            Console.WriteLine("=== [4/6] 校验故障注入自动重发自愈 (CRC 翻转 / 超时静默 / 从站忙 0x06) ===");
            mock.NextMeanResponse = 4321.5f;
            mock.NextFault = FaultMode.FlipOneCrcBit;
            var crcRetryRes = svc.SampleMeanAsync(slaveId: 1, sampleCount: 100, timeoutMs: 500, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(crcRetryRes.Success && crcRetryRes.Attempts == 2 && Math.Abs(crcRetryRes.MeanAdcRaw - 4321.5f) < 1e-4,
                $"CRC 错后未正确重发恢复: {crcRetryRes.Message} (Attempts={crcRetryRes.Attempts})");

            mock.NextMeanResponse = 888.25f;
            mock.NextFault = FaultMode.TimeoutSilence;
            var timeoutRetryRes = svc.SampleMeanAsync(slaveId: 1, sampleCount: 100, timeoutMs: 500, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(timeoutRetryRes.Success && timeoutRetryRes.Attempts == 2 && Math.Abs(timeoutRetryRes.MeanAdcRaw - 888.25f) < 1e-4,
                $"超时后未正确重发恢复: {timeoutRetryRes.Message} (Attempts={timeoutRetryRes.Attempts})");

            mock.NextMeanResponse = 999.75f;
            mock.NextFault = FaultMode.SlaveBusyException;
            var busyRetryRes = svc.SampleMeanAsync(slaveId: 1, sampleCount: 100, timeoutMs: 500, maxRetries: 2)
                .GetAwaiter().GetResult();
            Assert(busyRetryRes.Success && busyRetryRes.Attempts == 2 && Math.Abs(busyRetryRes.MeanAdcRaw - 999.75f) < 1e-4,
                $"从站忙 (0x06) 后未正确退避重发恢复: {busyRetryRes.Message} (Attempts={busyRetryRes.Attempts})");

            Assert(svc.TotalRetryCount == 3, $"累计重试次数期望 3，实际 {svc.TotalRetryCount}");

            Console.WriteLine("=== [5/6] 校验环形监控缓冲快照 (TXT / HEX 切换) ===");
            long ver = -1;
            var mode = SerialDisplayMode.ParsedText;
            Assert(svc.TryGetMonitorSnapshot(ref ver, ref mode, SerialDisplayMode.ParsedText, 100, out var txtLines) && txtLines.Count > 0,
                "TXT 监控快照应非空");
            Assert(txtLines.Any(l => l.Contains("0x41")) && txtLines.Any(l => l.Contains("ERR")),
                "TXT 快照应同时记录 0x41 与故障重试记录");
            Assert(!svc.TryGetMonitorSnapshot(ref ver, ref mode, SerialDisplayMode.ParsedText, 100, out _),
                "版本与模式未变时不应重复格式化");
            Assert(svc.TryGetMonitorSnapshot(ref ver, ref mode, SerialDisplayMode.Hex, 100, out var hexLines) &&
                   hexLines.Any(l => l.Contains("01 41 00 64")),
                "HEX 快照应包含真实 0x41 线缆十六进制报文");
            svc.ClearPendingDisplayMessages();
            Assert(svc.TryGetMonitorSnapshot(ref ver, ref mode, SerialDisplayMode.Hex, 100, out var cleared) && cleared.Count == 0,
                "清空显示后快照应为空");
        }

        Console.WriteLine("=== [6/6] 校验 ExperimentCsvWriter 单均值列 (Pattern,ADC_Mean) 与第 8 页重建兼容 ===");
        string tempDir = Path.Combine(Path.GetTempPath(), "avalonia_spi_modbus_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string csvPath;
            using (var writer = new ExperimentCsvWriter(tempDir, "verify_mean", batchFlushRowThreshold: 3))
            {
                csvPath = writer.FilePath;
                writer.WriteFrameMeanRow("000001_b00001_u000_v000_pos.png", 12345.625);
                writer.WriteFrameMeanRow("000002_b00001_u000_v000_neg.png", 1100.125);

                Assert(writer.WrittenRowCount == 2 && writer.PendingRowCount == 2 && writer.FlushedRowCount == 0,
                    "未达阈值前应暂存内存缓冲");

                bool nanRejected = false;
                try
                {
                    writer.WriteFrameMeanRow("bad.png", double.NaN);
                }
                catch (ArgumentException)
                {
                    nanRejected = true;
                }
                Assert(nanRejected, "NaN 均值应被拒绝写入");

                writer.WriteFrameMeanRow("000003_b00002_u001_v000_pos.png", 5432.5);
                var sw = Stopwatch.StartNew();
                while (writer.BatchFlushCount < 1 && sw.ElapsedMilliseconds < 2000)
                {
                    Thread.Sleep(10);
                }
                Assert(writer.BatchFlushCount == 1 && writer.FlushedRowCount == 3 && writer.PendingRowCount == 0,
                    $"达阈值后应自动完成第 1 批写入 (Batches={writer.BatchFlushCount}, Flushed={writer.FlushedRowCount})");

                writer.WriteFrameMeanRow("000004_b00002_u001_v000_neg.png", -12.375);
                writer.RequestFlush();
                writer.Flush();
                Assert(writer.FlushedRowCount == 4 && writer.PendingRowCount == 0, "Flush 后应全部落盘");
            }

            string[] lines = File.ReadAllLines(csvPath, Encoding.UTF8);
            Assert(lines.Length == 5, $"CSV 行数期望 5，实际 {lines.Length}");
            Assert(lines[0] == "Pattern,ADC_Mean", $"CSV 表头不匹配: {lines[0]}");
            Assert(lines[1] == "000001_b00001_u000_v000_pos.png,12345.6250", $"首行不匹配: {lines[1]}");
            Assert(lines[4] == "000004_b00002_u001_v000_neg.png,-12.3750", $"末行不匹配: {lines[4]}");

            // 验证第 9 页真实 CSV 重建解析器可直接读取新格式单均值列
            var parsed = WalshProgressiveReconstructor.ParseRealExperimentCsv(csvPath);
            Assert(parsed.TotalRows == 4 && parsed.HasComplementaryPairs,
                $"第 9 页解析器应识别 4 行互补采样 (实际 Rows={parsed.TotalRows}, Pairs={parsed.HasComplementaryPairs})");
            Assert(Math.Abs(parsed.RawRows[0].MeanAdc - 12345.625) < 1e-4,
                $"第 9 页解析器均值读取不匹配: {parsed.RawRows[0].MeanAdc}");

            // 验证全局 YAML 配置（面板 2/4/5/8）序列化与反序列化往返一致（含迁入面板 4 的落盘阈值与背景扣除）
            var defaultCfg = new GlobalSpiConfig();
            Assert(defaultCfg.TimingControl.SamplesPerFrame == 3 &&
                   defaultCfg.TimingControl.SettleDelayMs == 75.0m,
                $"YAML 默认采集参数应为 N=3、稳定 75ms，实际 N={defaultCfg.TimingControl.SamplesPerFrame}、{defaultCfg.TimingControl.SettleDelayMs}ms");

            var cfg = new GlobalSpiConfig
            {
                PatternSetup = new PatternSetupConfig { PatternFolderPath = "/tmp/walsh_test" },
                TimingControl = new TimingControlConfig
                {
                    SamplesPerFrame = 3,
                    SettleDelayMs = 75.0m,
                    ModbusTimeoutMarginMs = 600,
                    ModbusMaxRetries = 4,
                    CsvBatchFlushRows = 150,
                    EnableDifferentialSampling = true,
                    EnableDarkBackgroundSubtraction = true,
                    DarkBackgroundSampleCount = 50
                },
                ProjectionSetup = new ProjectionSetupConfig
                {
                    RegionWidth = 800,
                    RegionHeight = 800,
                    RegionOffsetX = 120,
                    RegionOffsetY = 60,
                    BackgroundHex = "#101010",
                    ShowPreviewRegionGuide = false,
                    EnablePreviewDragAdjust = true
                },
                FormalExperiment = new FormalExperimentConfig
                {
                    CsvOutputDirectory = tempDir,
                    LiveReconstructionAlgorithm = nameof(WalshReconstructionAlgorithm.MeanSuperpositionZeroMean),
                    LiveReconClipNegative = false
                }
            };
            string yaml = GlobalConfigService.SerializeToYaml(cfg);
            string yamlPath = Path.Combine(tempDir, "spi_config.yaml");
            File.WriteAllText(yamlPath, yaml, Encoding.UTF8);
            var reloaded = GlobalConfigService.LoadFromFile(yamlPath);
            Assert(reloaded.PatternSetup.PatternFolderPath == "/tmp/walsh_test" &&
                   reloaded.TimingControl.SamplesPerFrame == 3 &&
                   reloaded.TimingControl.SettleDelayMs == 75.0m &&
                   reloaded.TimingControl.ModbusMaxRetries == 4 &&
                   reloaded.TimingControl.CsvBatchFlushRows == 150 &&
                   reloaded.TimingControl.EnableDarkBackgroundSubtraction &&
                   reloaded.TimingControl.DarkBackgroundSampleCount == 50 &&
                   reloaded.ProjectionSetup.RegionWidth == 800 &&
                   reloaded.ProjectionSetup.BackgroundHex == "#101010" &&
                   reloaded.FormalExperiment.LiveReconstructionAlgorithm == nameof(WalshReconstructionAlgorithm.MeanSuperpositionZeroMean),
                "全局 YAML 配置往返序列化字段不匹配");

            // 验证旧版 YAML 含已移除字段 live_recon_apply_mild_gaussian 时仍可兼容反序列化
            var legacyParsed = GlobalConfigService.DeserializeFromYaml(
                "formal_experiment:\n  live_recon_clip_negative: false\n  live_recon_apply_mild_gaussian: true\n");
            Assert(!legacyParsed.FormalExperiment.LiveReconClipNegative,
                "旧版含已移除字段的 YAML 应兼容忽略未知属性");

            // 验证默认时间戳导出文件名生成与旧时间戳去重
            var fixedTime = new DateTime(2026, 12, 24, 23, 5, 37);
            Assert(GlobalConfigService.BuildTimestampedConfigFileName(null, fixedTime) == "spi_config_20261224_230537.yaml",
                "默认导出 YAML 文件名应追加 yyyyMMdd_HHmmss 时间戳");
            Assert(GlobalConfigService.BuildTimestampedConfigFileName("/tmp/exp_a.yaml", fixedTime) == "exp_a_20261224_230537.yaml",
                "自定义导出 YAML 文件名应保留主名并追加时间戳");
            Assert(GlobalConfigService.BuildTimestampedConfigFileName("/tmp/spi_config_20260101_010203.yaml", fixedTime) == "spi_config_20261224_230537.yaml",
                "已含旧时间戳的 YAML 文件名不应重复拼接时间戳");

            Console.WriteLine("=== [7/7] 校验解耦在线重建器 FeedFromCsvAsync (CSV + 投影图案集合逐步重建) ===");
            string patternDir = Path.Combine(tempDir, "walsh_patterns");
            Directory.CreateDirectory(patternDir);
            var walshFiles = new List<string>();
            var csvSb = new StringBuilder();
            csvSb.AppendLine("Pattern,ADC_Mean");
            int orderN = 4;
            int seqIdx = 1;
            for (int u = 0; u < orderN; u++)
            {
                for (int v = 0; v < orderN; v++)
                {
                    string posName = $"{seqIdx:D6}_b{seqIdx:D5}_u{u:D3}_v{v:D3}_pos.png";
                    string posPath = Path.Combine(patternDir, posName);
                    var pixels = new byte[orderN * orderN];
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        pixels[i] = (byte)(((i + u + v) % 2 == 0) ? 255 : 0);
                    }
                    File.WriteAllBytes(posPath, GrayscalePngEncoder.Encode(orderN, orderN, pixels));
                    walshFiles.Add(posPath);
                    csvSb.AppendLine($"{posName}+,{(1000.0 + u * 200.0 + v * 50.0):F4}");
                    csvSb.AppendLine($"{posName}-,{(500.0 - u * 40.0):F4}");
                    seqIdx++;
                }
            }
            string feedCsvPath = Path.Combine(tempDir, "feed_test.csv");
            File.WriteAllText(feedCsvPath, csvSb.ToString(), Encoding.UTF8);

            int expectedFrames = orderN * orderN * 2;
            using var recon = new OnlineMeanSuperpositionReconstructor();
            Assert(!recon.ApplyMildGaussianBlur, "在线重建器默认应关闭轻微高斯平滑");
            ReconstructionSnapshot? lastSnap = null;
            recon.SnapshotReady += s => lastSnap = s;
            var feedRes = recon.FeedFromCsvAsync(feedCsvPath, walshFiles, patternDir).GetAwaiter().GetResult();
            Assert(feedRes.TotalRowsParsed == expectedFrames && feedRes.EnqueuedFrames == expectedFrames && feedRes.MatchedPatternFiles == expectedFrames,
                $"CSV 喂入计数异常: Parsed={feedRes.TotalRowsParsed}, Enqueued={feedRes.EnqueuedFrames}, Matched={feedRes.MatchedPatternFiles}");
            Assert(recon.FlushAndWait(TimeSpan.FromSeconds(5)), "后台重建线程 FlushAndWait 超时");
            Assert(lastSnap is not null && lastSnap.IsFinal && lastSnap.ReconstructedFrames == expectedFrames &&
                   lastSnap.Width == orderN && lastSnap.Height == orderN && lastSnap.GrayscalePngBytes.Length > 0,
                $"CSV + 图案集合逐步重建未产出有效最终 PNG 快照 (IsNull={lastSnap is null}, IsFinal={lastSnap?.IsFinal}, Frames={lastSnap?.ReconstructedFrames}, Size={lastSnap?.Width}x{lastSnap?.Height}, Bytes={lastSnap?.GrayscalePngBytes.Length})");

            // 验证独立的 SimulationComparisonViewModel 可脱离 MainViewModel 运行基础重建演示
            using var simVm = new AvaloniaSpi.ViewModels.SimulationComparisonViewModel();
            simVm.Initialize();
            Assert(simVm.HasSimulationResult &&
                   simVm.LastSimulatedReconstructedPngBytes is { Length: > 0 } &&
                   simVm.SimMetricsBadge.Contains("r=") &&
                   simVm.SimMetricsBadge.Contains("PSNR="),
                $"独立 SimulationComparisonViewModel 基础重建演示失败 (HasResult={simVm.HasSimulationResult}, Badge={simVm.SimMetricsBadge})");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        PatternGenerationSelfTest.RunAll();

        Console.WriteLine("PASS: 全部 Modbus RTU (0x06 + 0x41) 端到端协议、故障重发、单均值列 CSV 与 Walsh 重建兼容自检通过！");
        return 0;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("自检断言失败: " + message);
        }
    }
}
