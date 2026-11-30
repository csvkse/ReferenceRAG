using System;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Guards;

/// <summary>
/// 二进制文件魔数嗅探门禁（G-INGEST-MAGIC-01）
/// 在 I/O 入口拦截将 PDF 或已知二进制流作为纯文本流读取的错误行为
/// </summary>
public static class BinaryMagicGuard
{
    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] BmpMagic = [0x42, 0x4D];
    private static readonly byte[] GifMagic = [0x47, 0x49, 0x46, 0x38];
    private static readonly byte[] TiffLittleEndianMagic = [0x49, 0x49, 0x2A, 0x00];
    private static readonly byte[] TiffBigEndianMagic = [0x4D, 0x4D, 0x00, 0x2A];
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04]; // docx, xlsx, pptx, zip
    private static readonly byte[] RarMagic = [0x52, 0x61, 0x72, 0x21]; // Rar!
    private static readonly byte[] SevenZMagic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]; // 7z
    private static readonly byte[] ElfMagic = [0x7F, 0x45, 0x4C, 0x46]; // ELF
    private static readonly byte[] ExeMagic = [0x4D, 0x5A]; // MZ / PE

    /// <summary>
    /// 判断文件头是否匹配标准 PDF 魔数 (%PDF-)
    /// </summary>
    public static bool IsPdf(ReadOnlySpan<byte> header) =>
        header.Length >= 5 && header.StartsWith(PdfMagic);

    /// <summary>
    /// 判断文件头是否匹配常见图片格式魔数 (PNG, JPEG, BMP, GIF, WEBP)
    /// </summary>
    public static bool IsImage(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 4 && header.StartsWith(PngMagic)) return true;
        if (header.Length >= 3 && header.StartsWith(JpegMagic)) return true;
        if (header.Length >= 2 && header.StartsWith(BmpMagic)) return true;
        if (header.Length >= 4 && header.StartsWith(GifMagic)) return true;
        if (header.Length >= 4 && (header.StartsWith(TiffLittleEndianMagic) || header.StartsWith(TiffBigEndianMagic))) return true;
        if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return true;
        return false;
    }

    /// <summary>
    /// 根据图片魔数嗅探 MIME 类型
    /// </summary>
    public static string DetectImageMimeType(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 4 && header.StartsWith(PngMagic)) return "image/png";
        if (header.Length >= 3 && header.StartsWith(JpegMagic)) return "image/jpeg";
        if (header.Length >= 2 && header.StartsWith(BmpMagic)) return "image/bmp";
        if (header.Length >= 4 && header.StartsWith(GifMagic)) return "image/gif";
        if (header.Length >= 4 && (header.StartsWith(TiffLittleEndianMagic) || header.StartsWith(TiffBigEndianMagic))) return "image/tiff";
        if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return "image/png";
    }

    /// <summary>
    /// 判断数据头是否包含已知的非纯文本二进制签名或空字节控制符
    /// </summary>
    public static bool IsKnownBinary(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty) return false;
        if (IsPdf(header)) return true;
        if (IsImage(header)) return true;
        if (header.Length >= 4 && header.StartsWith(ZipMagic)) return true;
        if (header.Length >= 4 && header.StartsWith(RarMagic)) return true;
        if (header.Length >= 6 && header.StartsWith(SevenZMagic)) return true;
        if (header.Length >= 4 && header.StartsWith(ElfMagic)) return true;
        if (header.Length >= 2 && header.StartsWith(ExeMagic)) return true;

        // 排除合法纯文本编码 BOM（UTF-16 LE/BE, UTF-8），避免含有空字节的正常 UTF-16 文本被误伤
        if (header.Length >= 2)
        {
            if (header[0] == 0xFF && header[1] == 0xFE) return false; // UTF-16 LE BOM
            if (header[0] == 0xFE && header[1] == 0xFF) return false; // UTF-16 BE BOM
        }
        if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF)
        {
            return false; // UTF-8 BOM
        }

        // 启发式检测：检查前 512 字节是否存在空字节 \0
        int checkLen = Math.Min(header.Length, 512);
        for (int i = 0; i < checkLen; i++)
        {
            if (header[i] == 0x00) return true;
        }

        return false;
    }
}
