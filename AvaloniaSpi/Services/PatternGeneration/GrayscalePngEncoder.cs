using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace AvaloniaSpi.Services.PatternGeneration;

/// <summary>
/// 轻量、线程安全、无 GUI 依赖的 8-bit 灰度无损 PNG 编码器与快速解码器。
/// </summary>
public static class GrayscalePngEncoder
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] IhdrType = "IHDR"u8.ToArray();
    private static readonly byte[] IdatType = "IDAT"u8.ToArray();
    private static readonly byte[] IendType = "IEND"u8.ToArray();
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static byte[] Encode(int width, int height, ReadOnlySpan<byte> grayscalePixels)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (grayscalePixels.Length < width * height)
        {
            throw new ArgumentException($"像素长度不足：期望至少 {width * height}，实际 {grayscalePixels.Length}。", nameof(grayscalePixels));
        }

        // 每行前置 1 字节滤波器类型 0x00 (None)
        int stride = width + 1;
        byte[] raw = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            raw[y * stride] = 0;
            grayscalePixels.Slice(y * width, width).CopyTo(raw.AsSpan(y * stride + 1, width));
        }

        byte[] compressed;
        using (var zlibBuffer = new MemoryStream(Math.Max(64, raw.Length / 4)))
        {
            using (var zlib = new ZLibStream(zlibBuffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            compressed = zlibBuffer.ToArray();
        }

        using var output = new MemoryStream(PngSignature.Length + 13 + 12 + compressed.Length + 12 + 12);
        output.Write(PngSignature, 0, PngSignature.Length);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8;  // bit depth: 8
        ihdr[9] = 0;  // color type: 0 (grayscale)
        ihdr[10] = 0; // compression: deflate
        ihdr[11] = 0; // filter: adaptive
        ihdr[12] = 0; // interlace: none

        WriteChunk(output, IhdrType, ihdr);
        WriteChunk(output, IdatType, compressed);
        WriteChunk(output, IendType, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    public static byte[] EncodeBinaryPattern(int n, ReadOnlySpan<byte> pixels0Or255, int pixelScale = 1)
    {
        if (n <= 0) throw new ArgumentOutOfRangeException(nameof(n));
        if (pixelScale <= 0) throw new ArgumentOutOfRangeException(nameof(pixelScale));
        if (pixels0Or255.Length < n * n)
        {
            throw new ArgumentException($"像素长度不足：期望至少 {n * n}，实际 {pixels0Or255.Length}。", nameof(pixels0Or255));
        }

        if (pixelScale == 1)
        {
            return Encode(n, n, pixels0Or255[..(n * n)]);
        }

        int outSize = n * pixelScale;
        byte[] scaled = new byte[outSize * outSize];
        for (int y = 0; y < n; y++)
        {
            int srcRow = y * n;
            int dstRowBase = y * pixelScale * outSize;
            for (int x = 0; x < n; x++)
            {
                byte value = pixels0Or255[srcRow + x];
                int dstX = x * pixelScale;
                scaled.AsSpan(dstRowBase + dstX, pixelScale).Fill(value);
            }

            // 复制其余 pixelScale - 1 行
            var firstRow = scaled.AsSpan(dstRowBase, outSize);
            for (int sy = 1; sy < pixelScale; sy++)
            {
                firstRow.CopyTo(scaled.AsSpan(dstRowBase + sy * outSize, outSize));
            }
        }

        return Encode(outSize, outSize, scaled);
    }

    public static void WriteBinaryPattern(string filePath, int n, ReadOnlySpan<byte> pixels0Or255, int pixelScale = 1)
    {
        byte[] png = EncodeBinaryPattern(n, pixels0Or255, pixelScale);
        File.WriteAllBytes(filePath, png);
    }

    /// <summary>
    /// 快速解码标准 8-bit 灰度非隔行 PNG（支持 Filter 0~4）；其他格式返回 false 以交由上层回退处理。
    /// </summary>
    public static bool TryDecodeGrayscalePng(string filePath, out int width, out int height, out byte[] pixels)
    {
        byte[] data = File.ReadAllBytes(filePath);
        return TryDecodeGrayscalePng(data, out width, out height, out pixels);
    }

    public static bool TryDecodeGrayscalePng(ReadOnlySpan<byte> data, out int width, out int height, out byte[] pixels)
    {
        width = 0;
        height = 0;
        pixels = [];

        if (data.Length < 33 || !data[..8].SequenceEqual(PngSignature))
        {
            return false;
        }

        int pos = 8;
        bool hasIhdr = false;
        var idatChunks = new List<byte[]>();

        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            if (len > int.MaxValue || pos + 12L + len > data.Length)
            {
                return false;
            }

            int intLen = (int)len;
            var typeSpan = data.Slice(pos + 4, 4);
            var payload = data.Slice(pos + 8, intLen);
            pos += 12 + intLen;

            if (typeSpan.SequenceEqual(IhdrType))
            {
                if (intLen != 13) return false;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[0..4]);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[4..8]);
                byte bitDepth = payload[8];
                byte colorType = payload[9];
                byte compression = payload[10];
                byte filter = payload[11];
                byte interlace = payload[12];
                if (width <= 0 || height <= 0 || bitDepth != 8 || colorType != 0 ||
                    compression != 0 || filter != 0 || interlace != 0)
                {
                    return false;
                }
                hasIhdr = true;
            }
            else if (typeSpan.SequenceEqual(IdatType))
            {
                idatChunks.Add(payload.ToArray());
            }
            else if (typeSpan.SequenceEqual(IendType))
            {
                break;
            }
        }

        if (!hasIhdr || idatChunks.Count == 0)
        {
            return false;
        }

        byte[] compressed;
        if (idatChunks.Count == 1)
        {
            compressed = idatChunks[0];
        }
        else
        {
            int totalLen = 0;
            foreach (var c in idatChunks) totalLen += c.Length;
            compressed = new byte[totalLen];
            int offset = 0;
            foreach (var c in idatChunks)
            {
                Buffer.BlockCopy(c, 0, compressed, offset, c.Length);
                offset += c.Length;
            }
        }

        int stride = width + 1;
        long expectedRawLen = (long)stride * height;
        if (expectedRawLen > 256L * 1024 * 1024)
        {
            return false;
        }

        byte[] raw = new byte[expectedRawLen];
        try
        {
            using var ms = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            int readTotal = 0;
            while (readTotal < raw.Length)
            {
                int r = zlib.Read(raw, readTotal, raw.Length - readTotal);
                if (r <= 0) return false;
                readTotal += r;
            }
        }
        catch
        {
            return false;
        }

        byte[] outPixels = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            byte filterType = raw[y * stride];
            int srcOffset = y * stride + 1;
            int dstOffset = y * width;
            int prevOffset = (y - 1) * width;

            switch (filterType)
            {
                case 0: // None
                    Buffer.BlockCopy(raw, srcOffset, outPixels, dstOffset, width);
                    break;
                case 1: // Sub
                    for (int x = 0; x < width; x++)
                    {
                        byte left = x > 0 ? outPixels[dstOffset + x - 1] : (byte)0;
                        outPixels[dstOffset + x] = (byte)(raw[srcOffset + x] + left);
                    }
                    break;
                case 2: // Up
                    for (int x = 0; x < width; x++)
                    {
                        byte up = y > 0 ? outPixels[prevOffset + x] : (byte)0;
                        outPixels[dstOffset + x] = (byte)(raw[srcOffset + x] + up);
                    }
                    break;
                case 3: // Average
                    for (int x = 0; x < width; x++)
                    {
                        int left = x > 0 ? outPixels[dstOffset + x - 1] : 0;
                        int up = y > 0 ? outPixels[prevOffset + x] : 0;
                        outPixels[dstOffset + x] = (byte)(raw[srcOffset + x] + ((left + up) >> 1));
                    }
                    break;
                case 4: // Paeth
                    for (int x = 0; x < width; x++)
                    {
                        byte left = x > 0 ? outPixels[dstOffset + x - 1] : (byte)0;
                        byte up = y > 0 ? outPixels[prevOffset + x] : (byte)0;
                        byte upLeft = (x > 0 && y > 0) ? outPixels[prevOffset + x - 1] : (byte)0;
                        outPixels[dstOffset + x] = (byte)(raw[srcOffset + x] + PaethPredictor(left, up, upLeft));
                    }
                    break;
                default:
                    return false;
            }
        }

        pixels = outPixels;
        return true;
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> payload)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)payload.Length);
        output.Write(lenBytes);
        output.Write(chunkType);
        if (!payload.IsEmpty)
        {
            output.Write(payload);
        }

        uint crc = ComputeCrc32(chunkType, payload);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < part1.Length; i++)
        {
            crc = Crc32Table[(crc ^ part1[i]) & 0xFF] ^ (crc >> 8);
        }
        for (int i = 0; i < part2.Length; i++)
        {
            crc = Crc32Table[(crc ^ part2[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            }
            table[n] = c;
        }
        return table;
    }
}
