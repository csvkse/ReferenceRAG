using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 快速书架应用服务契约（Facade）：
/// 基于现有知识库模式管理内部不可编辑的托管文件夹源、只增删文件流与单书全链路操作。
/// </summary>
public interface IBookshelfService
{
    bool IsEnabled { get; }
    long MaxUploadBytes { get; }
    IReadOnlyList<string> AllowedExtensions { get; }
    IReadOnlyList<BookshelfTemplateDto> Templates { get; }

    Task<IReadOnlyList<BookshelfSummaryDto>> ListBookshelvesAsync(CancellationToken ct = default);
    Task<BookshelfSummaryDto> CreateBookshelfAsync(CreateBookshelfRequest request, CancellationToken ct = default);
    Task<BookshelfSummaryDto> UpdateBookshelfAsync(string shelfId, UpdateBookshelfRequest request, CancellationToken ct = default);
    Task<bool> DeleteBookshelfAsync(string shelfId, CancellationToken ct = default);

    Task<BookshelfBookListResponse> ListBooksAsync(
        string shelfId,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        CancellationToken ct = default);

    Task<BookshelfBookDto?> GetBookAsync(string shelfId, string bookId, CancellationToken ct = default);

    Task<BookshelfUploadResult> UploadBookAsync(
        string shelfId,
        Stream content,
        string rawFileName,
        long contentLength,
        string conflictPolicy = "prompt",
        string autoProcess = "none",
        CancellationToken ct = default);

    Task<bool> DeleteBookAsync(string shelfId, string bookId, CancellationToken ct = default);

    Task<BookshelfBookDto> UpdateBookConfigAsync(
        string shelfId,
        string bookId,
        UpdateBookConfigRequest request,
        CancellationToken ct = default);

    Task<BookChunkResult> ChunkBookAsync(
        string shelfId,
        string bookId,
        BookChunkOptions? options = null,
        CancellationToken ct = default);

    Task<BookEmbedResult> EmbedBookAsync(
        string shelfId,
        string bookId,
        CancellationToken ct = default);

    Task<BookGraphResult> BuildBookGraphAsync(
        string shelfId,
        string bookId,
        string? strategy = null,
        string? tier = null,
        CancellationToken ct = default);

    Task<BookVerifyResult> VerifyBookAsync(
        string shelfId,
        string bookId,
        CancellationToken ct = default);

    Task<BookCompareResult> CompareBookRetrievalAsync(
        string shelfId,
        string bookId,
        BookCompareRequest request,
        CancellationToken ct = default);
}

public sealed class BookshelfDisabledException : InvalidOperationException
{
    public BookshelfDisabledException(string message) : base(message) { }
}

public sealed record BookshelfTemplateDto(
    string Id,
    string Name,
    string Description,
    string? EmbeddingSpecId,
    string ChunkingSpecId,
    string RecommendedFor);

public sealed record CreateBookshelfRequest(
    string Name,
    string? Description = null,
    string? EmbeddingSpecId = null,
    string? ChunkingSpecId = null,
    string? TemplateId = null);

public sealed record UpdateBookshelfRequest(
    string? Name = null,
    string? Description = null,
    bool? Enabled = null,
    string? EmbeddingSpecId = null,
    string? ChunkingSpecId = null);

public sealed record BookshelfSummaryDto(
    string Id,
    string Name,
    string? Description,
    bool Enabled,
    string Kind,
    bool IsManaged,
    string Mode,
    string EmbeddingSpecId,
    string ChunkingSpecId,
    string? LockedConnectorId,
    string LockedRootPath,
    int BookCount,
    int ChunkCount,
    int VectorizedChunkCount,
    int GraphedBookCount,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record BookshelfBookDto(
    string Id,
    string ShelfId,
    string ConnectorId,
    string FileName,
    string SourceKey,
    string? Title,
    long FileSizeBytes,
    string ContentHash,
    long DocumentVersion,
    string ParseStatus,
    string? DiagnosticMessage,
    int ChunkCount,
    int VectorCount,
    string EmbeddingStatus,
    int GraphNodeCount,
    string GraphStatus,
    bool HasConfigOverride,
    BookProcessingConfig EffectiveConfig,
    BookProcessingConfig? OverrideConfig,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record BookshelfBookListResponse(
    IReadOnlyList<BookshelfBookDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record UpdateBookConfigRequest(
    string? ChunkingSpecId = null,
    int? InlineMaxTokens = null,
    int? InlineMinTokens = null,
    int? InlineOverlapTokens = null,
    string? InlineStrategyType = null,
    bool? EnableOcr = null,
    int? StartPage = null,
    int? MaxPages = null,
    string? GraphStrategy = null,
    string? GraphTier = null,
    bool ResetToShelfDefault = false,
    string? EmbeddingSpecId = null);

public sealed record BookChunkOptions(
    bool? EnableOcr = null,
    int? StartPage = null,
    int? MaxPages = null,
    bool EmbedAfterChunk = false);

public sealed record BookshelfUploadResult(
    BookshelfBookDto Book,
    string ActionTaken,
    BookChunkResult? ChunkResult = null,
    BookEmbedResult? EmbedResult = null,
    BookGraphResult? GraphResult = null);

public sealed record BookChunkResult(
    string BookId,
    string FileName,
    int ChunkCount,
    long DocumentVersion,
    string ParseStatus,
    string EmbeddingStatus,
    string EffectiveChunkingSpecId,
    long DurationMs,
    string? Message = null);

public sealed record BookEmbedResult(
    string BookId,
    string FileName,
    int TotalChunks,
    int EmbeddedChunks,
    string EmbeddingSpecId,
    string Status,
    long DurationMs,
    string? Warning = null);

public sealed record BookGraphResult(
    string BookId,
    string FileName,
    int NodeCount,
    int EdgeCount,
    string Strategy,
    string Tier,
    string Status,
    long DurationMs,
    string? Message = null);

public sealed record BookVerifyChunkSample(
    string Id,
    int Ordinal,
    int TokenCount,
    string? HeadingPath,
    int StartLine,
    int EndLine,
    bool HasVector,
    string Preview);

public sealed record BookVerifyResult(
    BookshelfBookDto Book,
    int TotalChunks,
    int VectorizedChunks,
    double VectorCoverageRatio,
    int TotalTokens,
    int AvgTokensPerChunk,
    int GraphNodeCount,
    bool IsSearchReady,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<BookVerifyChunkSample> SampleChunks);

public sealed record BookCompareRequest(
    string Query,
    int TopK = 5,
    string Mode = "auto");

public sealed record BookCompareHitDto(
    string ChunkId,
    string DocumentId,
    string Title,
    int StartLine,
    int EndLine,
    double Score,
    IReadOnlyList<string> Channels,
    string Preview);

public sealed record BookCompareResult(
    string BookId,
    string FileName,
    string Query,
    string RequestedMode,
    int TopK,
    int BookHitCount,
    int ShelfHitCount,
    int OverlapChunkCount,
    int? TargetBookRankInShelf,
    long BookElapsedMs,
    long ShelfElapsedMs,
    IReadOnlyList<BookCompareHitDto> BookHits,
    IReadOnlyList<BookCompareHitDto> ShelfHits);
