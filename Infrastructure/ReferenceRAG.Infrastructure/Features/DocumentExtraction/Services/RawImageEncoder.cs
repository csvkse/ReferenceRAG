using System;
using System.IO;
using System.IO.Compression;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Services;

/// <summary>
/// 纯托管高性能跨平台图片编码与缩放工具（无需任何外部 C/C++ 绘图库或 GDI+ 依赖）
/// </summary>
public static class RawImageEncoder
{
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = InitializeCrcTable();

    /// <summary>
    /// 将 BGRA 原始像素点阵（每像素 4 字节：B, G, R, A）编码为标准的压缩 PNG 图片字节流
    /// </summary>
    public static byte[] EncodeBgraToPng(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须大于 0");
        }

        using var ms = new MemoryStream();
        ms.Write(PngHeader);

        // IHDR Chunk (13 字节)
        byte[] ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8; // 8 bit depth
        ihdr[9] = 2; // RGB color type (每像素 3 字节，节省 25% 体积并兼容所有视觉大模型)
        ihdr[10] = 0; // deflate 压缩
        ihdr[11] = 0; // 标准滤镜
        ihdr[12] = 0; // 非隔行扫描
        WriteChunk(ms, "IHDR"u8, ihdr);

        // IDAT Chunk (压缩的行扫描数据，行头附加 Filter 0)
        using (var idatCompressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatCompressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] scanline = new byte[1 + width * 3];
                for (int y = 0; y < height; y++)
                {
                    scanline[0] = 0; // Filter: None
                    int rowOffset = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        int src = rowOffset + x * 4;
                        int dst = 1 + x * 3;
                        scanline[dst] = bgra[src + 2];     // R
                        scanline[dst + 1] = bgra[src + 1]; // G
                        scanline[dst + 2] = bgra[src];     // B
                    }
                    zlib.Write(scanline);
                }
            }
            WriteChunk(ms, "IDAT"u8, idatCompressed.ToArray());
        }

        // IEND Chunk (文件结束符)
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    /// <summary>
    /// 对 BGRA 像素缓冲执行高性能双线性插值等比降采样
    /// </summary>
    public static byte[] DownsampleBgra(ReadOnlySpan<byte> src, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
        {
            return src.ToArray();
        }

        byte[] dst = new byte[dstW * dstH * 4];
        float xRatio = (float)(srcW - 1) / Math.Max(1, dstW - 1);
        float yRatio = (float)(srcH - 1) / Math.Max(1, dstH - 1);

        for (int y = 0; y < dstH; y++)
        {
            int srcY = (int)(y * yRatio);
            float yDiff = (y * yRatio) - srcY;
            int nextY = Math.Min(srcY + 1, srcH - 1);

            int dstRowOffset = y * dstW * 4;
            int srcRow1Offset = srcY * srcW * 4;
            int srcRow2Offset = nextY * srcW * 4;

            for (int x = 0; x < dstW; x++)
            {
                int srcX = (int)(x * xRatio);
                float xDiff = (x * xRatio) - srcX;
                int nextX = Math.Min(srcX + 1, srcW - 1);

                int idx1 = srcRow1Offset + srcX * 4;
                int idx2 = srcRow1Offset + nextX * 4;
                int idx3 = srcRow2Offset + srcX * 4;
                int idx4 = srcRow2Offset + nextX * 4;

                int dstIdx = dstRowOffset + x * 4;

                for (int c = 0; c < 4; c++)
                {
                    float val = src[idx1 + c] * (1 - xDiff) * (1 - yDiff) +
                                src[idx2 + c] * xDiff * (1 - yDiff) +
                                src[idx3 + c] * (1 - xDiff) * yDiff +
                                src[idx4 + c] * xDiff * yDiff;

                    dst[dstIdx + c] = (byte)Math.Clamp((int)Math.Round(val), 0, 255);
                }
            }
        }

        return dst;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        byte[] lenBytes = new byte[4];
        WriteBigEndianInt32(lenBytes, 0, data.Length);
        stream.Write(lenBytes);
        stream.Write(type);
        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        uint crc = CalculateCrc32(type, data);
        byte[] crcBytes = new byte[4];
        WriteBigEndianUInt32(crcBytes, 0, crc);
        stream.Write(crcBytes);
    }

    private static void WriteBigEndianInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 3] = (byte)(value & 0xFF);
    }

    private static void WriteBigEndianUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint[] InitializeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    private static uint CalculateCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
