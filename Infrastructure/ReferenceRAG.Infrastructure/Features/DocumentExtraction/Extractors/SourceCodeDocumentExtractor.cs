using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Codebase;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Infrastructure.Features.Storage.Services;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Extractors;

/// <summary>
/// 源代码专用内容抽取器（纯托管、兼容 Alpine musl）。
/// 覆盖主流编程语言后缀，内置压缩文件/超大生成代码门禁与零拷贝流式读取。
/// </summary>
public sealed class SourceCodeDocumentExtractor : IDocumentContentExtractor
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".csproj", ".sln", ".props", ".targets",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".go", ".rs", ".java", ".kt", ".kts",
        ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd",
        ".css", ".scss", ".less", ".vue", ".svelte",
        ".rb", ".php", ".swift", ".lua", ".toml", ".ini", ".dockerfile"
    };

    private readonly ICodeIgnoreStrategy _ignoreStrategy;

    public SourceCodeDocumentExtractor(ICodeIgnoreStrategy? ignoreStrategy = null)
    {
        _ignoreStrategy = ignoreStrategy ?? CompositeCodeIgnoreStrategy.CreateDefault();
    }

    public bool CanHandle(string extension, ReadOnlySpan<byte> magicHeader)
    {
        if (BinaryMagicGuard.IsKnownBinary(magicHeader)) return false;
        if (string.IsNullOrEmpty(extension)) return false;
        return SupportedExtensions.Contains(extension);
    }

    public async Task<DocumentExtractResult> ExtractAsync(
        Stream stream,
        string sourceKey,
        DocumentExtractionOptions? options = null,
        CancellationToken ct = default)
    {
        using var ms = stream.CanSeek && stream.Length > 0 && stream.Length <= int.MaxValue
            ? new MemoryStream((int)stream.Length)
            : new MemoryStream();
        await stream.CopyToAsync(ms, ct);

        if (ms.Length == 0)
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.EmptyDocument,
                ExtractedText: string.Empty,
                DiagnosticMessage: "源码文件为空"
            );
        }

        ReadOnlySpan<byte> bytes = ms.TryGetBuffer(out var seg)
            ? seg.AsSpan(0, (int)ms.Length)
            : ms.ToArray().AsSpan();

        if (BinaryMagicGuard.IsKnownBinary(bytes.Slice(0, Math.Min(bytes.Length, 512))))
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.UnsupportedBinary,
                ExtractedText: string.Empty,
                DiagnosticMessage: "检测到二进制内容流，源码抽取器已拒绝读取"
            );
        }

        var ignoreDecision = _ignoreStrategy.ShouldIgnoreFile(sourceKey, bytes.Length, bytes);
        if (ignoreDecision.ShouldIgnore)
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.QualityRejected,
                ExtractedText: string.Empty,
                DiagnosticMessage: $"代码质量门禁已拦截: {ignoreDecision.Reason}"
            );
        }

        var decoded = TextEncodingAdapter.DetectAndDecodeWithDiagnostics(bytes);
        if (string.IsNullOrWhiteSpace(decoded.Text))
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.EmptyDocument,
                ExtractedText: string.Empty,
                DiagnosticMessage: "源码文件为空"
            );
        }

        return new DocumentExtractResult(
            Status: DocumentParseStatus.Success,
            ExtractedText: decoded.Text,
            ExtractedCharCount: decoded.Text.Length,
            Title: Path.GetFileName(sourceKey),
            DiagnosticMessage: decoded.Detection.IsMojibakeRepaired ? decoded.Detection.DiagnosticReason : null
        );
    }
}
