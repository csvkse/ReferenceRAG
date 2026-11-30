using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;

namespace ReferenceRAG.Infrastructure.Features.Storage.Services;

/// <summary>
/// 文本编码适配器（适配器模式）：
/// 自适应探测并转码常见中文文本文件（UTF-8, UTF-8-BOM, GBK, GB18030, UTF-16），
/// 彻底根除因无 BOM 的 GBK 中文文本默认被按 UTF-8 读取而造成的 \uFFFD 乱码问题。
/// </summary>
public static class TextEncodingAdapter
{
    static TextEncodingAdapter()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // 兼容已注册或平台受限场景
        }
    }

    /// <summary>
    /// 读取文本内容并自动探测与适配编码
    /// </summary>
    public static async Task<string> ReadAllTextWithAutoEncodingAsync(string filePath, CancellationToken ct = default)
    {
        byte[] bytes = await File.ReadAllBytesAsync(filePath, ct);
        return DetectAndDecode(bytes);
    }

    /// <summary>
    /// 读取文本内容并自动探测与适配编码（带文件共享与指数退避重试）
    /// </summary>
    public static async Task<string?> SafeReadFileAsync(string filePath, CancellationToken ct = default)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ms = new MemoryStream();
                await fs.CopyToAsync(ms, ct);
                return DetectAndDecode(ms.ToArray());
            }
            catch (IOException) when (i < 2)
            {
                await Task.Delay(100 * (i + 1), ct);
            }
        }
        return null;
    }

    /// <summary>
    /// 核心解码判定逻辑：
    /// 1. BOM 优先探测
    /// 2. 严格模式 UTF-8 校验（若遇非法序列立即触发 Fallback）
    /// 3. 回退至 GB18030（全面向下兼容 GBK 与 GB2312）
    /// </summary>
    public static string DetectAndDecode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;

        // 1. 显式 BOM 探测优先（UTF-8, UTF-16 LE, UTF-16 BE），避免正常 UTF-16 文本受空字节检测误伤
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes.Slice(3));
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes.Slice(2));
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes.Slice(2));
        }

        // 2. 二进制魔数嗅探门禁（G-INGEST-MAGIC-01）：若为 PDF 或已知二进制流，阻断回退至 GB18030 产生乱码汉字
        if (BinaryMagicGuard.IsKnownBinary(bytes))
        {
            return string.Empty;
        }

        // 3. 尝试严格模式的 UTF-8 解码
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 3. 严格 UTF-8 校验失败，回退至 GB18030 (CP936 / GBK)
            try
            {
                var gbk = Encoding.GetEncoding("GB18030");
                return gbk.GetString(bytes);
            }
            catch
            {
                // 最终保底回退
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    /// <summary>
    /// 流式采样探测文件编码（仅读取前 64KB 样本），供大文件流式按行读取复用，避免整文件读入内存。
    /// </summary>
    public static async Task<Encoding> DetectFileEncodingAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var sampleLen = (int)Math.Min(fs.Length, 65536);
            if (sampleLen == 0) return Encoding.UTF8;

            var buffer = new byte[sampleLen];
            int totalRead = 0;
            while (totalRead < sampleLen)
            {
                int n = await fs.ReadAsync(buffer.AsMemory(totalRead, sampleLen - totalRead), ct);
                if (n == 0) break;
                totalRead += n;
            }

            var span = buffer.AsSpan(0, totalRead);
            if (fs.Length > sampleLen && totalRead > 4)
            {
                int trim = 0;
                while (trim < 3 && (span[totalRead - 1 - trim] & 0xC0) == 0x80)
                {
                    trim++;
                }
                if (trim > 0 && trim < 4 && (span[totalRead - 1 - trim] & 0x80) != 0)
                {
                    span = span.Slice(0, totalRead - 1 - trim);
                }
                else if ((span[totalRead - 1] & 0xE0) == 0xC0 || (span[totalRead - 1] & 0xF0) == 0xE0 || (span[totalRead - 1] & 0xF8) == 0xF0)
                {
                    span = span.Slice(0, totalRead - 1);
                }
            }

            return DetectEncoding(span);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>
    /// 根据字节样本判定 Encoding 实例（BOM -> 严格 UTF-8 -> GB18030）
    /// </summary>
    public static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return Encoding.UTF8;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode;

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            strictUtf8.GetCharCount(bytes);
            return Encoding.UTF8;
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return Encoding.GetEncoding("GB18030");
            }
            catch
            {
                return Encoding.UTF8;
            }
        }
    }
}
