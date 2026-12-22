using System;
using System.Buffers.Binary;

namespace AvaloniaSpi.Services;

public enum AdcFrameType : byte
{
    Sample = 0x01,
    SetRate = 0x11,
    RateReply = 0x91
}

public enum AdcReplyStatus : uint
{
    Ok = 0,
    BadRate = 1,
    AdcError = 2,
    BadReserved = 3
}

/// <summary>
/// 解析后的 16 字节定长协议帧结构。
/// </summary>
public readonly record struct AdcDecodedFrame(
    byte RawType,
    uint IdOrSequence,
    uint TimeUsOrStatus,
    ushort RawValueBitPattern,
    byte[] RawBytes)
{
    public const double VoltsPerLsb = 0.000125; // ADS1115 ±4.096 V 量程

    public bool IsSample => RawType == (byte)AdcFrameType.Sample;
    public bool IsRateReply => RawType == (byte)AdcFrameType.RateReply;

    // 0x01 采样帧访问器
    public uint Sequence => IdOrSequence;
    public uint TimestampUs => TimeUsOrStatus;
    public short AdcRawInt16 => unchecked((short)RawValueBitPattern);
    public double Voltage => AdcRawInt16 * VoltsPerLsb;

    // 0x91 应答帧访问器
    public uint RequestId => IdOrSequence;
    public AdcReplyStatus ReplyStatus => (AdcReplyStatus)TimeUsOrStatus;
    public ushort CurrentSps => RawValueBitPattern;

    public string ToHexString() => AdcProtocolCodec.FormatHex(RawBytes);
}

/// <summary>
/// ESP32-C3 / ADS1115 单像素采集串口协议 V1 编解码器（严格对齐下位机 AdcProtocol.h）。
/// </summary>
public static class AdcProtocolCodec
{
    public const int FrameSize = 16;
    public const byte Header0 = 0xA5;
    public const byte Header1 = 0x5A;
    public const byte Tail = 0x0D;

    public static readonly ushort[] SupportedSpsRates = [128, 250, 475, 860];

    public static bool IsSupportedSps(ushort sps) =>
        sps is 128 or 250 or 475 or 860;

    /// <summary>
    /// 计算 CRC-16/MODBUS（初值 0xFFFF，反射多项式 0xA001，最终异或 0x0000）。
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

    /// <summary>
    /// 编码 16 字节帧（多字节字段大端序，CRC16 小端序）。
    /// </summary>
    public static byte[] EncodeFrame(AdcFrameType type, uint id, uint timeOrStatus, ushort value)
    {
        var frame = new byte[FrameSize];
        EncodeFrame(type, id, timeOrStatus, value, frame);
        return frame;
    }

    public static void EncodeFrame(AdcFrameType type, uint id, uint timeOrStatus, ushort value, Span<byte> frame)
    {
        if (frame.Length < FrameSize)
        {
            throw new ArgumentException("目标缓冲区不足 16 字节。", nameof(frame));
        }

        frame[0] = Header0;
        frame[1] = Header1;
        frame[2] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(3, 4), id);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(7, 4), timeOrStatus);
        BinaryPrimitives.WriteUInt16BigEndian(frame.Slice(11, 2), value);

        ushort crc = ComputeCrc16Modbus(frame.Slice(2, 11));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.Slice(13, 2), crc);
        frame[15] = Tail;
    }

    /// <summary>
    /// 编码 0x11 设置采样率请求帧（保留字段固定全 0）。
    /// </summary>
    public static byte[] EncodeSetRateRequest(uint requestId, ushort targetSps) =>
        EncodeFrame(AdcFrameType.SetRate, requestId, 0u, targetSps);

    /// <summary>
    /// 校验并解码候选 16 字节帧。
    /// </summary>
    public static bool TryDecodeFrame(ReadOnlySpan<byte> candidate, out AdcDecodedFrame decoded)
    {
        if (candidate.Length == FrameSize &&
            candidate[0] == Header0 &&
            candidate[1] == Header1 &&
            candidate[15] == Tail)
        {
            ushort expectedCrc = ComputeCrc16Modbus(candidate.Slice(2, 11));
            ushort actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(candidate.Slice(13, 2));
            if (expectedCrc == actualCrc)
            {
                byte type = candidate[2];
                uint id = BinaryPrimitives.ReadUInt32BigEndian(candidate.Slice(3, 4));
                uint timeOrStatus = BinaryPrimitives.ReadUInt32BigEndian(candidate.Slice(7, 4));
                ushort val = BinaryPrimitives.ReadUInt16BigEndian(candidate.Slice(11, 2));
                decoded = new AdcDecodedFrame(type, id, timeOrStatus, val, candidate.ToArray());
                return true;
            }
        }

        decoded = default;
        return false;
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
/// 支持跨包残帧拼接与单字节错位自愈的流式解析器（与 C++ AdcProtocol::Parser 等价）。
/// </summary>
public sealed class AdcStreamParser
{
    private readonly byte[] _buf = new byte[AdcProtocolCodec.FrameSize];
    private int _used;

    public void Reset()
    {
        _used = 0;
    }

    public bool PushByte(byte b, out AdcDecodedFrame frame, Action<byte>? onDiscardedByte = null)
    {
        _buf[_used++] = b;
        if (_used == AdcProtocolCodec.FrameSize && AdcProtocolCodec.TryDecodeFrame(_buf, out frame))
        {
            _used = 0;
            return true;
        }

        // 校验未通过或前缀不匹配时，仅丢弃首字节并保留潜在的下一帧 A5 5A（含末尾单个 A5）前缀
        while (_used > 0 &&
               (_used == AdcProtocolCodec.FrameSize ||
                _buf[0] != AdcProtocolCodec.Header0 ||
                (_used >= 2 && _buf[1] != AdcProtocolCodec.Header1)))
        {
            byte dropped = _buf[0];
            _used--;
            if (_used > 0)
            {
                Buffer.BlockCopy(_buf, 1, _buf, 0, _used);
            }
            onDiscardedByte?.Invoke(dropped);
        }

        frame = default;
        return false;
    }
}
