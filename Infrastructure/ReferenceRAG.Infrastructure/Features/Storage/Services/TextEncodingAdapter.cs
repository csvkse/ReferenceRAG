using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;

namespace ReferenceRAG.Infrastructure.Features.Storage.Services;

public enum TextHealthStatus
{
    Clean,
    Suspect,
    Repaired,
    Garbled
}

public sealed record TextQualityAssessment(
    TextHealthStatus Status,
    double ReplacementCharRatio,
    double CommonCjkHitRatio,
    double Score,
    string? DiagnosticReason = null);

public sealed record EncodingDetectionResult(
    Encoding Encoding,
    string EncodingName,
    double Confidence,
    TextHealthStatus HealthStatus,
    bool IsMojibakeRepaired = false,
    string? DiagnosticReason = null);

public sealed record TextDecodeResult(
    string Text,
    EncodingDetectionResult Detection);

/// <summary>
/// 统一文本编码边界适配器：
/// 支持 BOM、容错 UTF-8、GB18030、Big5、Shift_JIS 多候选频度评分与受控双重乱码（Mojibake）逆向修复，
/// 并输出文本健康度评估供阅读器提示与切片/图谱门禁消费。
/// </summary>
public static class TextEncodingAdapter
{
    private const int SampleMaxBytes = 65536;
    private const int AssessMaxChars = 16384;

    private static readonly Encoding Utf8Tolerant =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // 现代中文高频字 + 常用全角标点（用于区分正常中文与 GBK/UTF-8 互转产生的生僻字乱码）
    private static readonly FrozenSet<char> FrequentChineseChars = (
        "的一是在不了有和人这中大为上个国我以要他时来用们生到作地于出就分对成会可主发年动同工也能下过子说产种面而方后多定行学法所民得经十三之进着等部度家电力里如水化高自二理起小物现实加量都两体制机当使点从业本去把性好应开它合还因由其些然前外天政四日那社义事平形相全表间样与关各重新线内数正心反你明看原又么利比或但质气第向道命此变条只没结解问意建月公无系军很情者最立代想已通并提直题党程展五果料象员革位入常文总次品式活设及管特件长求老头基资边流路级少图山统接知较将组见计别她手角期根论运农指几九区强放决西被干做必战先回则任取据处理世车几" +
        "她他你我它们看说笑道听走跑站坐吃喝睡笑哭爱恨想念知道觉得认为开始结束出现消失突然慢慢轻轻重重缓缓" +
        "今天明天昨天现在以后以前时候地方世界生活故事章节正文第回卷篇" +
        "的了着过吗呢吧啊呀哦嗯哼唉" +
        "，。！？；：“”‘’（）【】《》、…—·"
    ).ToFrozenSet();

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

    public static async Task<string> ReadAllTextWithAutoEncodingAsync(string filePath, CancellationToken ct = default)
    {
        byte[] bytes = await File.ReadAllBytesAsync(filePath, ct);
        return DetectAndDecode(bytes);
    }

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

    public static string DetectAndDecode(ReadOnlySpan<byte> bytes)
        => DetectAndDecodeWithDiagnostics(bytes).Text;

    public static TextDecodeResult DetectAndDecodeWithDiagnostics(ReadOnlySpan<byte> bytes, string? overrideEncoding = null)
    {
        if (bytes.IsEmpty)
        {
            return new TextDecodeResult(
                string.Empty,
                new EncodingDetectionResult(Utf8Tolerant, "UTF-8", 1.0, TextHealthStatus.Clean));
        }

        // 1. 显式手动编码覆盖（Reader 编码切换或强制修复）
        if (!string.IsNullOrWhiteSpace(overrideEncoding)
            && !string.Equals(overrideEncoding, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return DecodeWithOverride(bytes, overrideEncoding.Trim());
        }

        // 2. 显式 BOM 探测优先（UTF-8, UTF-16 LE, UTF-16 BE）
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var text = Utf8Tolerant.GetString(bytes.Slice(3));
            return BuildDecodeResult(text, Utf8Tolerant, "UTF-8 (BOM)", 1.0, allowMojibakeRepair: true);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var text = Encoding.Unicode.GetString(bytes.Slice(2));
            return BuildDecodeResult(text, Encoding.Unicode, "UTF-16 LE", 1.0, allowMojibakeRepair: false);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var text = Encoding.BigEndianUnicode.GetString(bytes.Slice(2));
            return BuildDecodeResult(text, Encoding.BigEndianUnicode, "UTF-16 BE", 1.0, allowMojibakeRepair: false);
        }

        // 3. 二进制魔数嗅探门禁（G-INGEST-MAGIC-01）
        if (BinaryMagicGuard.IsKnownBinary(bytes))
        {
            return new TextDecodeResult(
                string.Empty,
                new EncodingDetectionResult(Utf8Tolerant, "Binary", 1.0, TextHealthStatus.Garbled, DiagnosticReason: "检测到二进制文件头"));
        }

        // 4. 基于前 64KB 样本进行多编码容错评分（彻底根除“1个坏字节导致整篇误退 GB18030”）
        var sample = TrimTrailingPartialUtf8(bytes[..Math.Min(bytes.Length, SampleMaxBytes)], bytes.Length > SampleMaxBytes);
        var detection = DetectEncodingInternal(sample);

        var decoded = detection.Encoding.GetString(bytes);
        return BuildDecodeResult(decoded, detection.Encoding, detection.EncodingName, detection.Confidence, allowMojibakeRepair: true);
    }

    private static TextDecodeResult DecodeWithOverride(ReadOnlySpan<byte> bytes, string overrideEncoding)
    {
        if (string.Equals(overrideEncoding, "repair-mojibake", StringComparison.OrdinalIgnoreCase))
        {
            var baseRes = DetectAndDecodeWithDiagnostics(bytes, overrideEncoding: null);
            if (baseRes.Detection.IsMojibakeRepaired) return baseRes;
            if (TryRepairMojibake(baseRes.Text, forceAggressive: true, out var repaired, out var reason))
            {
                return new TextDecodeResult(
                    repaired,
                    baseRes.Detection with
                    {
                        HealthStatus = TextHealthStatus.Repaired,
                        IsMojibakeRepaired = true,
                        DiagnosticReason = reason
                    });
            }
            return baseRes;
        }

        var enc = ResolveEncodingByName(overrideEncoding, out var canonicalName);
        var payload = StripMatchingBom(bytes, canonicalName);
        var text = enc.GetString(payload);
        var health = AssessTextHealth(text);
        return new TextDecodeResult(
            text,
            new EncodingDetectionResult(enc, canonicalName, 1.0, health.Status, false, health.DiagnosticReason));
    }

    private static TextDecodeResult BuildDecodeResult(
        string text,
        Encoding encoding,
        string encodingName,
        double confidence,
        bool allowMojibakeRepair)
    {
        var assessment = AssessTextHealth(text);
        if (allowMojibakeRepair
            && (assessment.Status == TextHealthStatus.Suspect || assessment.Status == TextHealthStatus.Garbled)
            && TryRepairMojibake(text, forceAggressive: false, out var repairedText, out var repairReason))
        {
            return new TextDecodeResult(
                repairedText,
                new EncodingDetectionResult(
                    encoding,
                    $"{encodingName} (已修复双重乱码)",
                    Math.Max(confidence, 0.85),
                    TextHealthStatus.Repaired,
                    IsMojibakeRepaired: true,
                    DiagnosticReason: repairReason));
        }

        return new TextDecodeResult(
            text,
            new EncodingDetectionResult(
                encoding,
                encodingName,
                confidence,
                assessment.Status,
                IsMojibakeRepaired: false,
                DiagnosticReason: assessment.DiagnosticReason));
    }

    public static async Task<Encoding> DetectFileEncodingAsync(string filePath, CancellationToken ct = default)
        => (await DetectFileEncodingDetailedAsync(filePath, overrideEncoding: null, ct)).Encoding;

    public static async Task<EncodingDetectionResult> DetectFileEncodingDetailedAsync(
        string filePath,
        string? overrideEncoding = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(overrideEncoding)
            && !string.Equals(overrideEncoding, "auto", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(overrideEncoding, "repair-mojibake", StringComparison.OrdinalIgnoreCase))
        {
            var enc = ResolveEncodingByName(overrideEncoding.Trim(), out var canonicalName);
            return new EncodingDetectionResult(enc, canonicalName, 1.0, TextHealthStatus.Clean);
        }

        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var sampleLen = (int)Math.Min(fs.Length, SampleMaxBytes);
            if (sampleLen == 0)
                return new EncodingDetectionResult(Utf8Tolerant, "UTF-8", 1.0, TextHealthStatus.Clean);

            var buffer = new byte[sampleLen];
            int totalRead = 0;
            while (totalRead < sampleLen)
            {
                int n = await fs.ReadAsync(buffer.AsMemory(totalRead, sampleLen - totalRead), ct);
                if (n == 0) break;
                totalRead += n;
            }

            var span = TrimTrailingPartialUtf8(buffer.AsSpan(0, totalRead), fs.Length > sampleLen);
            return DetectEncodingInternal(span);
        }
        catch
        {
            return new EncodingDetectionResult(Utf8Tolerant, "UTF-8", 0.5, TextHealthStatus.Suspect);
        }
    }

    public static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
        => DetectEncodingInternal(bytes).Encoding;

    public static EncodingDetectionResult DetectEncodingInternal(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return new EncodingDetectionResult(Utf8Tolerant, "UTF-8", 1.0, TextHealthStatus.Clean);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new EncodingDetectionResult(Utf8Tolerant, "UTF-8 (BOM)", 1.0, TextHealthStatus.Clean);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return new EncodingDetectionResult(Encoding.Unicode, "UTF-16 LE", 1.0, TextHealthStatus.Clean);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return new EncodingDetectionResult(Encoding.BigEndianUnicode, "UTF-16 BE", 1.0, TextHealthStatus.Clean);

        if (IsPureAscii(bytes))
            return new EncodingDetectionResult(Utf8Tolerant, "UTF-8", 1.0, TextHealthStatus.Clean);

        // 候选 1：容错 UTF-8（若 0 替换符说明字节流完全符合 UTF-8 结构，直接保留 UTF-8 并透传健康状态供后续 Mojibake 修复）
        var utf8Text = Utf8Tolerant.GetString(bytes);
        var utf8Health = AssessTextHealth(utf8Text);
        if (utf8Health.ReplacementCharRatio == 0)
        {
            return new EncodingDetectionResult(
                Utf8Tolerant,
                "UTF-8",
                utf8Health.Status == TextHealthStatus.Clean ? 0.99 : 0.85,
                utf8Health.Status,
                DiagnosticReason: utf8Health.DiagnosticReason);
        }

        var candidates = new List<(Encoding Enc, string Name, TextQualityAssessment Health)>
        {
            (Utf8Tolerant, "UTF-8", utf8Health)
        };

        foreach (var (codePageName, label) in new[] { ("GB18030", "GB18030"), ("Big5", "Big5"), ("Shift_JIS", "Shift_JIS") })
        {
            try
            {
                var enc = Encoding.GetEncoding(codePageName);
                var decoded = enc.GetString(bytes);
                candidates.Add((enc, label, AssessTextHealth(decoded)));
            }
            catch
            {
                // 平台不支持该代码页时跳过
            }
        }

        // 若 UTF-8 坏字节率 < 1% 且文本质量不差，给予小幅先验加分防止被偶然双字节碰撞误抢
        var best = candidates[0];
        double bestAdjustedScore = best.Health.Score + (best.Health.ReplacementCharRatio < 0.01 ? 8.0 : 0.0);

        for (int i = 1; i < candidates.Count; i++)
        {
            var cur = candidates[i];
            // GB18030 仅在 UTF-8 明确存在较多替换符或常用字分值显著更高时胜出
            double adjusted = cur.Health.Score;
            if (cur.Name == "GB18030") adjusted += 2.0; // 同分时简体中文环境优先 GB18030
            if (adjusted > bestAdjustedScore)
            {
                best = cur;
                bestAdjustedScore = adjusted;
            }
        }

        double confidence = Math.Clamp((best.Health.Score + 20.0) / 120.0, 0.2, 0.98);
        return new EncodingDetectionResult(
            best.Enc,
            best.Name,
            confidence,
            best.Health.Status,
            DiagnosticReason: best.Health.DiagnosticReason);
    }

    /// <summary>
    /// 评估解码后文本的健康度（O(N) 零分配单遍扫描，最多采样前 16K 字符）。
    /// </summary>
    public static TextQualityAssessment AssessTextHealth(string text)
    {
        if (string.IsNullOrEmpty(text))
            return new TextQualityAssessment(TextHealthStatus.Clean, 0, 1.0, 100.0);

        int len = Math.Min(text.Length, AssessMaxChars);
        int nonWhitespace = 0;
        int replacementChars = 0;
        int controlChars = 0;
        int cjkChars = 0;
        int frequentCjkHits = 0;
        int asciiReadable = 0;
        int questionMarks = 0;
        int otherNonAscii = 0;

        for (int i = 0; i < len; i++)
        {
            char ch = text[i];
            if (char.IsWhiteSpace(ch)) continue;
            nonWhitespace++;

            if (ch == '\uFFFD')
            {
                replacementChars++;
            }
            else if (char.IsControl(ch))
            {
                controlChars++;
            }
            else if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                cjkChars++;
                if (FrequentChineseChars.Contains(ch))
                    frequentCjkHits++;
            }
            else if (FrequentChineseChars.Contains(ch))
            {
                cjkChars++;
                frequentCjkHits++;
            }
            else if (ch >= 0x20 && ch <= 0x7E)
            {
                asciiReadable++;
                if (ch == '?') questionMarks++;
            }
            else if ((ch >= 0x3040 && ch <= 0x30FF) || (ch >= 0xFF00 && ch <= 0xFFEF))
            {
                cjkChars++;
            }
            else
            {
                otherNonAscii++;
            }
        }

        if (nonWhitespace == 0)
            return new TextQualityAssessment(TextHealthStatus.Clean, 0, 1.0, 100.0);

        double replacementRatio = (double)replacementChars / nonWhitespace;
        double controlRatio = (double)controlChars / nonWhitespace;
        double questionRatio = (double)questionMarks / nonWhitespace;
        double otherNonAsciiRatio = (double)otherNonAscii / nonWhitespace;
        double commonCjkRatio = cjkChars > 0 ? (double)frequentCjkHits / cjkChars : 1.0;

        double score = 100.0
            - replacementRatio * 450.0
            - controlRatio * 300.0
            - otherNonAsciiRatio * 220.0
            - Math.Max(0, questionRatio - 0.04) * 180.0;

        if (cjkChars >= 20)
        {
            // 正常中文文本高频字占比通常在 28%~60%，乱码生僻字通常 < 12%
            if (commonCjkRatio < 0.14)
                score -= (0.18 - commonCjkRatio) * 320.0;
            else
                score += Math.Min(15.0, commonCjkRatio * 25.0);
        }

        TextHealthStatus status;
        string? reason = null;
        if (replacementRatio > 0.05
            || controlRatio > 0.05
            || otherNonAsciiRatio > 0.15
            || (cjkChars >= 20 && commonCjkRatio < 0.10 && asciiReadable < nonWhitespace * 0.65))
        {
            status = TextHealthStatus.Garbled;
            reason = $"检测到严重乱码特征（替换符 {replacementRatio:P1}，生僻/异常符号 {otherNonAsciiRatio:P1}，常用中文命中 {commonCjkRatio:P1}）";
        }
        else if (replacementRatio > 0.008 || otherNonAsciiRatio > 0.06 || (cjkChars >= 20 && commonCjkRatio < 0.16) || questionRatio > 0.08)
        {
            status = TextHealthStatus.Suspect;
            reason = $"检测到疑似编码异常（替换符 {replacementRatio:P1}，常用中文命中 {commonCjkRatio:P1}）";
        }
        else
        {
            status = TextHealthStatus.Clean;
        }

        return new TextQualityAssessment(status, replacementRatio, commonCjkRatio, score, reason);
    }

    /// <summary>
    /// 尝试逆向修复常见双重编码乱码（如 UTF-8 字节被误作 GB18030 或 Latin1 解码后再次保存为 UTF-8）。
    /// 仅当修复后文本健康评分与常用字命中率明显提升时才接受修复结果。
    /// </summary>
    public static bool TryRepairMojibake(
        string brokenText,
        bool forceAggressive,
        out string repairedText,
        out string? reason)
    {
        repairedText = brokenText;
        reason = null;
        if (string.IsNullOrEmpty(brokenText)) return false;

        var originalHealth = AssessTextHealth(brokenText);
        var sample = brokenText.Length > AssessMaxChars ? brokenText[..AssessMaxChars] : brokenText;

        string? bestCandidate = null;
        TextQualityAssessment? bestHealth = null;
        string? bestPath = null;

        foreach (var (codePage, pathName) in new[] { ("GB18030", "GB18030→UTF-8"), ("ISO-8859-1", "Latin1→UTF-8") })
        {
            try
            {
                var intermediateEnc = Encoding.GetEncoding(codePage);
                var rawBytes = intermediateEnc.GetBytes(sample);
                var candidateSample = Utf8Tolerant.GetString(rawBytes);
                var candidateHealth = AssessTextHealth(candidateSample);

                bool improved = candidateHealth.Score > originalHealth.Score + (forceAggressive ? 5.0 : 15.0)
                    && candidateHealth.ReplacementCharRatio <= 0.12
                    && candidateHealth.CommonCjkHitRatio >= originalHealth.CommonCjkHitRatio + 0.12;

                if (improved && (bestHealth == null || candidateHealth.Score > bestHealth.Score))
                {
                    bestHealth = candidateHealth;
                    bestPath = pathName;
                    var fullBytes = intermediateEnc.GetBytes(brokenText);
                    bestCandidate = Utf8Tolerant.GetString(fullBytes);
                }
            }
            catch
            {
                // 忽略不可逆代码页
            }
        }

        if (bestCandidate != null)
        {
            repairedText = bestCandidate;
            reason = $"已自动逆向修复双重乱码（{bestPath}）";
            return true;
        }
        return false;
    }

    private static ReadOnlySpan<byte> TrimTrailingPartialUtf8(ReadOnlySpan<byte> span, bool wasTruncated)
    {
        if (!wasTruncated || span.Length <= 4) return span;
        int len = span.Length;
        int trim = 0;
        while (trim < 3 && (span[len - 1 - trim] & 0xC0) == 0x80) trim++;
        if (trim > 0 && trim < 4 && (span[len - 1 - trim] & 0x80) != 0)
            return span[..(len - 1 - trim)];
        if ((span[len - 1] & 0xE0) == 0xC0 || (span[len - 1] & 0xF0) == 0xE0 || (span[len - 1] & 0xF8) == 0xF0)
            return span[..(len - 1)];
        return span;
    }

    private static bool IsPureAscii(ReadOnlySpan<byte> bytes)
    {
        int limit = Math.Min(bytes.Length, SampleMaxBytes);
        for (int i = 0; i < limit; i++)
        {
            if (bytes[i] >= 0x80) return false;
        }
        return true;
    }

    private static Encoding ResolveEncodingByName(string name, out string canonicalName)
    {
        switch (name.ToLowerInvariant())
        {
            case "gb18030":
            case "gbk":
            case "gb2312":
                canonicalName = "GB18030";
                return Encoding.GetEncoding("GB18030");
            case "big5":
                canonicalName = "Big5";
                return Encoding.GetEncoding("Big5");
            case "shift_jis":
            case "shift-jis":
            case "sjis":
                canonicalName = "Shift_JIS";
                return Encoding.GetEncoding("Shift_JIS");
            case "utf-16":
            case "utf-16le":
            case "unicode":
                canonicalName = "UTF-16 LE";
                return Encoding.Unicode;
            case "utf-16be":
                canonicalName = "UTF-16 BE";
                return Encoding.BigEndianUnicode;
            default:
                canonicalName = "UTF-8";
                return Utf8Tolerant;
        }
    }

    private static ReadOnlySpan<byte> StripMatchingBom(ReadOnlySpan<byte> bytes, string canonicalName)
    {
        if (canonicalName.StartsWith("UTF-8", StringComparison.Ordinal)
            && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return bytes[3..];
        if (canonicalName == "UTF-16 LE" && bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return bytes[2..];
        if (canonicalName == "UTF-16 BE" && bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return bytes[2..];
        return bytes;
    }
}
