using System;
using System.IO;
using System.Linq;
using System.Text;

namespace AvaloniaSpi.Services;

/// <summary>
/// 对照下位机 mini-starter/test/protocol/main.cpp 与 PROTOCOL.md 的自动化自检套件。
/// 通过命令行 `--self-test` 触发运行。
/// </summary>
public static class ProtocolSelfTest
{
    public static int RunAll()
    {
        Console.WriteLine("=== [1/3] 校验 CRC-16/MODBUS 标准测试串 ===");
        ushort asciiCrc = AdcProtocolCodec.ComputeCrc16Modbus("123456789"u8);
        Assert(asciiCrc == 0x4B37, $"CRC('123456789') 期望 0x4B37，实际 0x{asciiCrc:X4}");

        Console.WriteLine("=== [2/3] 校验 PROTOCOL.md 与 main.cpp 全部 16 字节帧向量及错位恢复 ===");
        byte[] expectedSample =
        [
            0xA5, 0x5A, 0x01, 0x00, 0x00, 0x00, 0x2A,
            0x00, 0x0F, 0x42, 0x40, 0x30, 0x39, 0x1C, 0x65, 0x0D
        ];
        byte[] actualSample = AdcProtocolCodec.EncodeFrame(AdcFrameType.Sample, 42u, 1_000_000u, 12345);
        Assert(actualSample.SequenceEqual(expectedSample), "0x01 采样样例帧编码不匹配");
        Assert(AdcProtocolCodec.TryDecodeFrame(actualSample, out var sampleDecoded), "0x01 采样样例帧解码失败");
        Assert(sampleDecoded.Sequence == 42u && sampleDecoded.TimestampUs == 1_000_000u && sampleDecoded.AdcRawInt16 == 12345, "0x01 字段不匹配");
        Assert(Math.Abs(sampleDecoded.Voltage - 1.543125) < 1e-9, "电压换算不匹配");

        ushort[] rates = [128, 250, 475, 860];
        ushort[] expectedCrcs = [0xB847, 0x5BC6, 0xD307, 0xD146];
        var parser = new AdcStreamParser();

        for (int i = 0; i < rates.Length; i++)
        {
            byte[] req = AdcProtocolCodec.EncodeSetRateRequest(1u, rates[i]);
            ushort wireCrc = (ushort)(req[13] | (req[14] << 8));
            Assert(wireCrc == expectedCrcs[i], $"{rates[i]} SPS 请求帧 CRC 不匹配: 0x{wireCrc:X4}");

            AdcDecodedFrame parsed = default;
            for (int j = 0; j < 16; j++)
            {
                bool hit = parser.PushByte(req[j], out var candidate);
                Assert(hit == (j == 15), $"流式推进第 {j} 字节命中状态异常");
                if (hit) parsed = candidate;
            }

            Assert(parsed.RawType == (byte)AdcFrameType.SetRate && parsed.IdOrSequence == 1u && parsed.RawValueBitPattern == rates[i],
                $"{rates[i]} SPS 流式解码内容不匹配");
        }

        byte[] reply = AdcProtocolCodec.EncodeFrame(AdcFrameType.RateReply, 1u, (uint)AdcReplyStatus.Ok, 250);
        Assert(reply[13] == 0x6F && reply[14] == 0x99, "250 SPS 0x91 应答帧 CRC 不匹配");

        for (int i = 0; i < 16; i++)
        {
            reply[i] ^= 0x01;
            Assert(!AdcProtocolCodec.TryDecodeFrame(reply, out _), $"偏移 {i} 比特翻转未被拒收");
            reply[i] ^= 0x01;
        }

        // 载荷包含伪帧头 0xA55A、伪帧尾 0x0D 以及负数补码 -2 (0xFFFE) 的任意截断错位自愈测试
        byte[] tricky = AdcProtocolCodec.EncodeFrame(AdcFrameType.Sample, 0xA55A0D00u, 0xFFFFFFFFu, 0xFFFE);
        for (int n = 1; n < 16; n++)
        {
            Assert(!parser.PushByte(0xA5, out _), "孤立 A5 不应触发成帧");
            for (int j = 0; j < n; j++)
            {
                Assert(!parser.PushByte(tricky[j], out _), $"截断残帧 n={n}, j={j} 不应误触发");
            }

            AdcDecodedFrame recovered = default;
            for (int j = 0; j < 16; j++)
            {
                bool hit = parser.PushByte(tricky[j], out var candidate);
                Assert(hit == (j == 15), $"错位恢复 n={n}, j={j} 失败");
                if (hit) recovered = candidate;
            }

            Assert(recovered.Sequence == 0xA55A0D00u &&
                   recovered.TimestampUs == 0xFFFFFFFFu &&
                   recovered.AdcRawInt16 == -2,
                $"错位恢复后载荷值错误 (n={n})");
        }

        Console.WriteLine("=== [3/3] 校验 ExperimentCsvWriter 多列对齐、缺省点容错与 0 点保护 ===");
        string tempDir = Path.Combine(Path.GetTempPath(), "avalonia_spi_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string csvPath;
            using (var writer = new ExperimentCsvWriter(tempDir, "verify", expectedSamplesPerFrame: 3))
            {
                csvPath = writer.FilePath;
                writer.WriteFrameRow("0001.png+", [12340, 12345, 12342]);
                writer.WriteFrameRow("0001.png-", [1100, 1105]); // 3 点缺少 1 点，允许写入并留空末列

                bool zeroRejected = false;
                try
                {
                    writer.WriteFrameRow("0002.png+", []);
                }
                catch (InvalidOperationException)
                {
                    zeroRejected = true;
                }
                Assert(zeroRejected, "0 有效采样点应当被拒绝写入");
            }

            string[] lines = File.ReadAllLines(csvPath, Encoding.UTF8);
            Assert(lines.Length == 3, $"CSV 行数期望 3 行，实际 {lines.Length} 行");
            Assert(lines[0] == "Pattern,ADC_1,ADC_2,ADC_3", $"表头不匹配: {lines[0]}");
            Assert(lines[1] == "0001.png+,12340,12345,12342", $"满采样行不匹配: {lines[1]}");
            Assert(lines[2] == "0001.png-,1100,1105,", $"缺省点补齐行不匹配: {lines[2]}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        Console.WriteLine("=== [4/4] 校验空闲暂停读取门控与实验活跃作用域自动接管 ===");
        using (var svc = new SerialPortService())
        {
            Assert(!svc.IsCurrentlyReadPaused, "默认不应处于暂停读取态");
            svc.PauseIdleReading = true;
            Assert(svc.IsCurrentlyReadPaused, "勾选暂停读取后空闲态应挂起读取");
            using (svc.AcquireActiveReadingScope())
            {
                Assert(!svc.IsCurrentlyReadPaused, "进入测试/正式实验作用域后应自动恢复活跃读取");
            }
            Assert(svc.IsCurrentlyReadPaused, "退出实验作用域后应自动回到空闲暂停读取态");
            svc.PauseIdleReading = false;
            Assert(!svc.IsCurrentlyReadPaused, "取消勾选后应恢复正常读取");
        }

        Console.WriteLine("PASS: 全部协议向量、流式错位自愈、暂停读取门控与 CSV 多列落盘自检通过！");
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
