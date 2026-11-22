using System;
using System.Collections.Generic;
using System.Text;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Domain;

/// <summary>
/// 大部头图书分卷状态枚举
/// </summary>
public enum BookBatchState
{
    Idle,
    Processing,
    BatchCompleted,
    Completed,
    Failed
}

/// <summary>
/// 大部头图书分卷流式批处理与持久化检查点状态机 (G-OCR-LARGEBOOK-03)
/// 针对超长扫描版图书（如 > 50 页专著）：
/// 1. 按指定分卷大小（BatchSize，默认 20 页）进行逻辑分卷与流式切片；
/// 2. 状态机驱动状态跃迁：Idle -> Processing -> BatchCompleted -> Completed；
/// 3. 支持检查点断点续做 (StartPage / LastCompletedPage) 与按需切片探测 (MaxPages)；
/// 4. 实时计算分卷进度指标与人类可读的多维遥测消息。
/// </summary>
public sealed class BookBatchStateMachine
{
    public int TotalPages { get; }
    public int BatchSize { get; }
    public int StartPage { get; }
    public int? MaxPages { get; }
    public int EffectiveEndPage { get; }
    public int TotalBatches { get; }

    public BookBatchState State { get; private set; } = BookBatchState.Idle;
    public int CurrentBatchIndex { get; private set; } = 1;
    public int CurrentPage { get; private set; }
    public int LastCompletedPage { get; private set; }
    public int TotalExtractedChars { get; private set; }
    public int ProcessedPagesCount { get; private set; }
    public int DigitalPagesCount { get; private set; }
    public int OcrPagesCount { get; private set; }

    private readonly List<int> _timeoutPages = new();
    private readonly List<int> _failedPages = new();

    public IReadOnlyList<int> TimeoutPages => _timeoutPages;
    public IReadOnlyList<int> FailedPages => _failedPages;

    public BookBatchStateMachine(
        int totalPages,
        int batchSize = 20,
        int startPage = 1,
        int? maxPages = null)
    {
        TotalPages = Math.Max(0, totalPages);
        BatchSize = Math.Max(1, batchSize);
        StartPage = Math.Max(1, Math.Min(startPage, TotalPages > 0 ? TotalPages : 1));
        MaxPages = maxPages > 0 ? maxPages : null;

        int targetEnd = MaxPages.HasValue
            ? Math.Min(TotalPages, StartPage + MaxPages.Value - 1)
            : TotalPages;
        EffectiveEndPage = Math.Max(StartPage, targetEnd);

        int totalPagesToProcess = EffectiveEndPage >= StartPage ? (EffectiveEndPage - StartPage + 1) : 0;
        TotalBatches = totalPagesToProcess > 0
            ? (int)Math.Ceiling((double)totalPagesToProcess / BatchSize)
            : 0;

        CurrentPage = StartPage;
        LastCompletedPage = StartPage > 1 ? StartPage - 1 : 0;
    }

    public void Start()
    {
        if (State != BookBatchState.Idle)
            throw new InvalidOperationException($"无法从状态 {State} 启动状态机");

        State = BookBatchState.Processing;
    }

    public bool ShouldProcessPage(int pageNumber)
    {
        if (State != BookBatchState.Processing && State != BookBatchState.BatchCompleted)
            return false;

        return pageNumber >= StartPage && pageNumber <= EffectiveEndPage;
    }

    public void RecordPageDigital(int pageNumber, int chars)
    {
        OnPageStep(pageNumber);
        DigitalPagesCount++;
        TotalExtractedChars += chars;
        LastCompletedPage = pageNumber;
        CheckBatchTransition(pageNumber);
    }

    public void RecordPageOcrSuccess(int pageNumber, int chars)
    {
        OnPageStep(pageNumber);
        OcrPagesCount++;
        TotalExtractedChars += chars;
        LastCompletedPage = pageNumber;
        CheckBatchTransition(pageNumber);
    }

    public void RecordPageTimeout(int pageNumber)
    {
        OnPageStep(pageNumber);
        _timeoutPages.Add(pageNumber);
        LastCompletedPage = pageNumber;
        CheckBatchTransition(pageNumber);
    }

    public void RecordPageError(int pageNumber, string? message = null)
    {
        OnPageStep(pageNumber);
        _failedPages.Add(pageNumber);
        LastCompletedPage = pageNumber;
        CheckBatchTransition(pageNumber);
    }

    public void RecordPageBlank(int pageNumber)
    {
        OnPageStep(pageNumber);
        LastCompletedPage = pageNumber;
        CheckBatchTransition(pageNumber);
    }

    public void Complete()
    {
        State = BookBatchState.Completed;
    }

    public void Fail(string? reason = null)
    {
        State = BookBatchState.Failed;
    }

    public string FormatProgressMessage(int pageNumber, string statusDetail)
    {
        int batchStart = StartPage + (CurrentBatchIndex - 1) * BatchSize;
        int batchEnd = Math.Min(EffectiveEndPage, batchStart + BatchSize - 1);

        if (TotalBatches > 1)
        {
            return $"[分卷 {CurrentBatchIndex}/{TotalBatches}: 第 {batchStart}~{batchEnd} 页] 第 {pageNumber}/{TotalPages} 页 {statusDetail} (累计 {TotalExtractedChars} 字符)";
        }

        return $"第 {pageNumber}/{TotalPages} 页 {statusDetail} (累计 {TotalExtractedChars} 字符)";
    }

    public string FormatBatchSummary()
    {
        var sb = new StringBuilder();
        if (TotalBatches > 1)
        {
            sb.Append($"分卷流式批处理完成: {TotalBatches} 卷共 {TotalPages} 页");
            if (MaxPages.HasValue)
            {
                sb.Append($" (切片范围: 第 {StartPage}~{EffectiveEndPage} 页)");
            }
        }
        else
        {
            sb.Append($"文档 OCR 处理完成: 共 {TotalPages} 页");
        }

        sb.Append($"，转录 {TotalExtractedChars} 字符 (数字提取 {DigitalPagesCount} 页，OCR 识别 {OcrPagesCount} 页)");

        if (_timeoutPages.Count > 0)
        {
            sb.Append($" [注: {_timeoutPages.Count} 页超时跳过]");
        }

        if (_failedPages.Count > 0)
        {
            sb.Append($" [注: {_failedPages.Count} 页异常跳过]");
        }

        return sb.ToString();
    }

    private void OnPageStep(int pageNumber)
    {
        CurrentPage = pageNumber;
        ProcessedPagesCount++;
    }

    private void CheckBatchTransition(int pageNumber)
    {
        int processedSinceBatchStart = pageNumber - (StartPage + (CurrentBatchIndex - 1) * BatchSize) + 1;
        if (processedSinceBatchStart >= BatchSize && pageNumber < EffectiveEndPage)
        {
            State = BookBatchState.BatchCompleted;
            CurrentBatchIndex++;
            State = BookBatchState.Processing;
        }
    }
}
