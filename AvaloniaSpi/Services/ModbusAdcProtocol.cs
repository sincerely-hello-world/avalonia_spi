using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using NModbus;
using NModbus.Data;

namespace AvaloniaSpi.Services;

/// <summary>
/// ADS1115 硬件采样速率档位（对应配置寄存器 DR[2:0] 编码 0..7）。
/// </summary>
public sealed record Ads1115SpsOption(ushort Code, ushort Sps, string DisplayName)
{
    public double SinglePointMs => 1000.0 / Math.Max((ushort)1, Sps);
}

/// <summary>
/// ADS1115 8 档采样速率映射与动态超时计算工具。
/// </summary>
public static class Ads1115SpsCatalog
{
    public const ushort DefaultRateCode = 5;
    public const ushort DefaultSps = 250;

    public static IReadOnlyList<Ads1115SpsOption> Options { get; } =
    [
        new(0, 8, "8 SPS (代码 0 · 125.0 ms/点)"),
        new(1, 16, "16 SPS (代码 1 · 62.5 ms/点)"),
        new(2, 32, "32 SPS (代码 2 · 31.3 ms/点)"),
        new(3, 64, "64 SPS (代码 3 · 15.6 ms/点)"),
        new(4, 128, "128 SPS (代码 4 · 7.81 ms/点)"),
        new(5, 250, "250 SPS (代码 5 · 4.00 ms/点 · 默认)"),
        new(6, 475, "475 SPS (代码 6 · 2.11 ms/点)"),
        new(7, 860, "860 SPS (代码 7 · 1.16 ms/点)")
    ];

    public static Ads1115SpsOption DefaultOption => Options[DefaultRateCode];

    public static bool TryGetCode(ushort sps, out ushort code)
    {
        for (int i = 0; i < Options.Count; i++)
        {
            if (Options[i].Sps == sps)
            {
                code = Options[i].Code;
                return true;
            }
        }

        code = 0;
        return false;
    }

    public static bool TryGetSps(ushort code, out ushort sps)
    {
        if (code < Options.Count)
        {
            sps = Options[code].Sps;
            return true;
        }

        sps = 0;
        return false;
    }

    public static Ads1115SpsOption GetOptionBySps(ushort sps)
    {
        for (int i = 0; i < Options.Count; i++)
        {
            if (Options[i].Sps == sps)
            {
                return Options[i];
            }
        }

        return DefaultOption;
    }

    public static double GetSinglePointMs(ushort sps) =>
        1000.0 / Math.Max((ushort)1, sps);

    /// <summary>
    /// 估算下位机完成 N 次 ADS1115 采样的物理窗口时长 (ms)。
    /// </summary>
    public static double CalculateAcquireWindowMs(int sampleCount, ushort sps) =>
        Math.Max(1, sampleCount) * GetSinglePointMs(sps);

    /// <summary>
    /// 计算指令② (0x41) 的动态响应超时窗口 (ms)，确保覆盖 N 次物理采集及通信余量。
    /// 公式: max(500, ceil(T_acq * 1.35) + extraMarginMs)
    /// </summary>
    public static int CalculateRecommendedTimeoutMs(int sampleCount, ushort sps, int extraMarginMs = 500)
    {
        double acqMs = CalculateAcquireWindowMs(sampleCount, sps);
        int margin = Math.Clamp(extraMarginMs, 100, 30_000);
        double raw = Math.Ceiling(acqMs * 1.35) + margin;
        return (int)Math.Clamp(raw, 500.0, 600_000.0);
    }

    /// <summary>
    /// 估算单帧完整耗时 (ms)：投影稳定等待 + 物理采样窗口 + 串口往返开销（含 6B 请求 + 9B 响应 + 少量 MCU 处理余量）。
    /// </summary>
    public static double EstimateFrameTotalMs(double settleDelayMs, int sampleCount, ushort sps, int baudRate)
    {
        double acqMs = CalculateAcquireWindowMs(sampleCount, sps);
        // 8N1 每字节 10 bit；单次 0x41 往返约 15 字节，外加帧间隔与 MCU 均值计算开销约 8 ms
        double uartWireMs = (15.0 * 10.0 * 1000.0) / Math.Max(1200, baudRate);
        return Math.Max(0.0, settleDelayMs) + acqMs + uartWireMs + 8.0;
    }
}

/// <summary>
/// ESP32-C3 / ADS1115 Modbus RTU 单次触发（One-Shot）协议常量与辅助函数。
/// </summary>
public static class ModbusAdcProtocol
{
    public const byte DefaultSlaveId = 1;
    public const byte MinSlaveId = 1;
    public const byte MaxSlaveId = 247;

    /// <summary>
    /// 指令① (0x06) 目标保持寄存器地址：写入 ADS1115 速率代码 (0..7)。
    /// </summary>
    public const ushort SpsHoldingRegisterAddress = 0x0000;

    /// <summary>
    /// 指令② (自定义功能码 0x41)：单次触发采集 N 次并返回 32-bit float 均值。
    /// </summary>
    public const byte SampleMeanFunctionCode = 0x41;

    /// <summary>
    /// 指令② 响应载荷固定字节数：4 字节 IEEE-754 float32（大端序）。
    /// </summary>
    public const byte SampleMeanByteCount = 4;

    /// <summary>
    /// ADS1115 ±4.096 V 量程单 LSB 对应电压。
    /// </summary>
    public const double VoltsPerLsb = 0.000125;

    /// <summary>
    /// Modbus 标准异常码：Slave Device Busy (0x06)。
    /// </summary>
    public const byte SlaveBusyExceptionCode = 6;

    /// <summary>
    /// 计算标准 CRC-16/MODBUS（初值 0xFFFF，反射多项式 0xA001）。
    /// </summary>
    public static ushort ComputeCrc16Modbus(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0));
            }
        }
        return crc;
    }

    public static string FormatHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        return BitConverter.ToString(bytes.ToArray()).Replace('-', ' ');
    }
}

/// <summary>
/// 自定义功能码 0x41 请求报文：[SlaveId:1B][0x41:1B][N:UInt16 BE:2B]（CRC16 由 NModbus RTU 传输层自动附加）。
/// </summary>
public sealed class SampleMeanRequestMessage : IModbusMessage
{
    public SampleMeanRequestMessage()
    {
    }

    public SampleMeanRequestMessage(byte slaveAddress, ushort sampleCount)
    {
        if (sampleCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), "单次采集次数 N 必须 >= 1。");
        }

        SlaveAddress = slaveAddress;
        FunctionCode = ModbusAdcProtocol.SampleMeanFunctionCode;
        SampleCount = sampleCount;
    }

    public byte FunctionCode { get; set; } = ModbusAdcProtocol.SampleMeanFunctionCode;

    public byte SlaveAddress { get; set; }

    public ushort TransactionId { get; set; }

    public ushort SampleCount { get; set; }

    public byte[] ProtocolDataUnit
    {
        get
        {
            var pdu = new byte[3];
            pdu[0] = FunctionCode;
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), SampleCount);
            return pdu;
        }
    }

    public byte[] MessageFrame
    {
        get
        {
            var frame = new byte[4];
            frame[0] = SlaveAddress;
            frame[1] = FunctionCode;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), SampleCount);
            return frame;
        }
    }

    public void Initialize(byte[] frame)
    {
        if (frame is null || frame.Length < 4)
        {
            throw new FormatException($"0x41 请求帧长度无效：{frame?.Length ?? 0}（期望 4 字节不含 CRC）。");
        }

        if (frame[1] != ModbusAdcProtocol.SampleMeanFunctionCode)
        {
            throw new FormatException($"0x41 请求帧功能码不匹配：0x{frame[1]:X2}。");
        }

        SlaveAddress = frame[0];
        FunctionCode = frame[1];
        SampleCount = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2, 2));
    }
}

/// <summary>
/// 自定义功能码 0x41 响应报文：[SlaveId:1B][0x41:1B][ByteCount=0x04:1B][Mean:float32 BE:4B]（CRC16 由 NModbus RTU 传输层校验并剥离）。
/// </summary>
public sealed class SampleMeanResponseMessage : IModbusMessage
{
    public byte FunctionCode { get; set; } = ModbusAdcProtocol.SampleMeanFunctionCode;

    public byte SlaveAddress { get; set; }

    public ushort TransactionId { get; set; }

    public byte ByteCount { get; set; } = ModbusAdcProtocol.SampleMeanByteCount;

    public float MeanAdcRaw { get; set; }

    public double Voltage => MeanAdcRaw * ModbusAdcProtocol.VoltsPerLsb;

    public byte[] ProtocolDataUnit
    {
        get
        {
            var pdu = new byte[6];
            pdu[0] = FunctionCode;
            pdu[1] = ByteCount;
            BinaryPrimitives.WriteSingleBigEndian(pdu.AsSpan(2, 4), MeanAdcRaw);
            return pdu;
        }
    }

    public byte[] MessageFrame
    {
        get
        {
            var frame = new byte[7];
            frame[0] = SlaveAddress;
            frame[1] = FunctionCode;
            frame[2] = ByteCount;
            BinaryPrimitives.WriteSingleBigEndian(frame.AsSpan(3, 4), MeanAdcRaw);
            return frame;
        }
    }

    public void Initialize(byte[] frame)
    {
        if (frame is null || frame.Length < 7)
        {
            throw new FormatException($"0x41 响应帧长度无效：{frame?.Length ?? 0}（期望 7 字节不含 CRC）。");
        }

        if (frame[1] != ModbusAdcProtocol.SampleMeanFunctionCode)
        {
            throw new FormatException($"0x41 响应帧功能码不匹配：0x{frame[1]:X2}。");
        }

        if (frame[2] != ModbusAdcProtocol.SampleMeanByteCount)
        {
            throw new FormatException($"0x41 响应字节数错误：{frame[2]}（期望 {ModbusAdcProtocol.SampleMeanByteCount}）。");
        }

        SlaveAddress = frame[0];
        FunctionCode = frame[1];
        ByteCount = frame[2];
        MeanAdcRaw = BinaryPrimitives.ReadSingleBigEndian(frame.AsSpan(3, 4));

        if (!float.IsFinite(MeanAdcRaw))
        {
            throw new FormatException($"0x41 响应均值无效（非有限浮点数）：{MeanAdcRaw}。");
        }
    }
}

/// <summary>
/// 注册到 NModbus ModbusFactory 的自定义功能码 0x41 服务，负责 RTU 响应帧剩余长度计算。
/// </summary>
public sealed class SampleMeanFunctionService : IModbusFunctionService
{
    public byte FunctionCode => ModbusAdcProtocol.SampleMeanFunctionCode;

    public IModbusMessage CreateRequest(byte[] frame)
    {
        var req = new SampleMeanRequestMessage();
        req.Initialize(frame);
        return req;
    }

    public IModbusMessage HandleSlaveRequest(IModbusMessage request, ISlaveDataStore dataStore)
    {
        throw new NotSupportedException("上位机仅作为 Modbus 主站使用，不处理从站请求。");
    }

    public int GetRtuRequestBytesToRead(byte[] frameStart)
    {
        // 请求总长: SlaveId(1) + FC(1) + N(2) + CRC(2) = 6 字节
        return Math.Max(0, 6 - (frameStart?.Length ?? 0));
    }

    public int GetRtuResponseBytesToRead(byte[] frameStart)
    {
        if (frameStart is null || frameStart.Length < 3)
        {
            throw new FormatException("0x41 响应帧头不足 3 字节。");
        }

        byte byteCount = frameStart[2];
        if (byteCount != ModbusAdcProtocol.SampleMeanByteCount)
        {
            throw new FormatException($"0x41 响应 ByteCount 异常：{byteCount}（期望 {ModbusAdcProtocol.SampleMeanByteCount}）。");
        }

        // 响应总长: SlaveId(1) + FC(1) + ByteCount(1) + Data(byteCount) + CRC(2)
        int totalFrameBytes = 3 + byteCount + 2;
        return Math.Max(0, totalFrameBytes - frameStart.Length);
    }
}
