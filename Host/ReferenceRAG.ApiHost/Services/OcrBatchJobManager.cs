using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using UglyToad.PdfPig;

namespace ReferenceRAG.ApiHost.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrBatchJobStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    PartiallySucceeded = 3,
    Failed = 4,
    Cancelled = 5
}

public sealed class OcrBatchJobPageResult
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("pageNumber")]
    public int PageNumber { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("skippedDigital")]
    public bool SkippedDigital { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("averageConfidence")]
    public float AverageConfidence { get; set; }

    [JsonPropertyName("engineName")]
    public string? EngineName { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class OcrBatchJobSnapshot
{
    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public OcrBatchJobStatus Status { get; set; }

    [JsonPropertyName("totalItems")]
    public int TotalItems { get; set; }

    [JsonPropertyName("processedItems")]
    public int ProcessedItems { get; set; }

    [JsonPropertyName("succeededItems")]
    public int SucceededItems { get; set; }

    [JsonPropertyName("failedItems")]
    public int FailedItems { get; set; }

    [JsonPropertyName("progressPercentage")]
    public double ProgressPercentage => TotalItems > 0 ? Math.Round((double)ProcessedItems / TotalItems * 100.0, 1) : 0;

    [JsonPropertyName("statusMessage")]
    public string StatusMessage { get; set; } = string.Empty;

    [JsonPropertyName("fullText")]
    public string? FullText { get; set; }

    [JsonPropertyName("items")]
    public List<OcrBatchJobPageResult>? Items { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("createdAtUtc")]
    public DateTime CreatedAtUtc { get; set; }

    [JsonPropertyName("finishedAtUtc")]
    public DateTime? FinishedAtUtc { get; set; }
}

public sealed record OcrBatchJobPayloadItem(string SourceLabel, byte[] Bytes, bool IsPdf);

/// <summary>
/// 外部图片与多页 PDF 异步批量 OCR 作业调度器（状态机驱动 + 有界历史留存 + 支持取消）
/// </summary>
public sealed class OcrBatchJobManager : IDisposable
{
    private sealed class JobEntry
    {
        public required OcrBatchJobSnapshot Snapshot { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public readonly object Gate = new();
    }

    private readonly IOcrService _ocrService;
    private readonly IComponentConfigHub _configHub;
    private readonly IPdfPageRasterizer? _rasterizer;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<OcrBatchJobManager>? _logger;
    private readonly ConcurrentDictionary<string, JobEntry> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _jobWorkerGate = new(2, 2);

    public OcrBatchJobManager(
        IOcrService ocrService,
        IComponentConfigHub configHub,
        IHostApplicationLifetime lifetime,
        IPdfPageRasterizer? rasterizer = null,
        ILogger<OcrBatchJobManager>? logger = null)
    {
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _rasterizer = rasterizer;
        _logger = logger;
    }

    public OcrBatchJobSnapshot Enqueue(
        IReadOnlyList<OcrBatchJobPayloadItem> payloadItems,
        OcrCustomParameters? parameters,
        int startPage = 1,
        int? maxPages = null,
        string? pageRange = null)
    {
        if (payloadItems == null || payloadItems.Count == 0)
            throw new ArgumentException("请至少提供一张图片或一个 PDF 文档。");

        PruneOldJobs();

        var jobId = "ocrjob_" + Guid.NewGuid().ToString("N")[..12];
        var snapshot = new OcrBatchJobSnapshot
        {
            JobId = jobId,
            Status = OcrBatchJobStatus.Queued,
            TotalItems = payloadItems.Count,
            ProcessedItems = 0,
            StatusMessage = "作业已入队，等待执行...",
            CreatedAtUtc = DateTime.UtcNow
        };

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        var entry = new JobEntry { Snapshot = snapshot, Cts = cts };
        _jobs[jobId] = entry;

        _ = Task.Run(() => ExecuteJobAsync(entry, payloadItems, parameters, startPage, maxPages, pageRange));
        return CloneSnapshot(snapshot, includeItems: false);
    }

    public OcrBatchJobSnapshot? GetStatus(string jobId, bool includeItems = true)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return null;

        lock (entry.Gate)
        {
            return CloneSnapshot(entry.Snapshot, includeItems);
        }
    }

    public bool Cancel(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId.Trim(), out var entry))
            return false;

        lock (entry.Gate)
        {
            if (entry.Snapshot.Status is OcrBatchJobStatus.Succeeded or OcrBatchJobStatus.PartiallySucceeded
                or OcrBatchJobStatus.Failed or OcrBatchJobStatus.Cancelled)
            {
                return false;
            }
            entry.Cts.Cancel();
            entry.Snapshot.StatusMessage = "正在取消作业...";
        }
        return true;
    }

    private async Task ExecuteJobAsync(
        JobEntry entry,
        IReadOnlyList<OcrBatchJobPayloadItem> payloadItems,
        OcrCustomParameters? parameters,
        int startPage,
        int? maxPages,
        string? pageRange)
    {
        var ct = entry.Cts.Token;
        try
        {
            await _jobWorkerGate.WaitAsync(ct);
            try
            {
                var execOpts = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
                var results = new List<OcrBatchJobPageResult>();
                var combinedText = new StringBuilder();
                int totalWorkUnits = 0;

                // 计算展开后总页数/总图片数
                var expandedUnits = new List<(int Index, int PageNumber, string Label, byte[]? ImageBytes, string? DigitalText)>();
                int itemIndex = 0;

                foreach (var item in payloadItems)
                {
                    ct.ThrowIfCancellationRequested();
                    itemIndex++;

                    if (!item.IsPdf)
                    {
                        expandedUnits.Add((itemIndex, 1, item.SourceLabel, item.Bytes, null));
                        continue;
                    }

                    using var doc = PdfDocument.Open(item.Bytes);
                    int docPages = doc.NumberOfPages;
                    var selectedPages = ResolveSelectedPages(docPages, startPage, maxPages, pageRange);
                    var batchSm = new BookBatchStateMachine(docPages, execOpts.BookBatchSize, 1, null);
                    batchSm.Start();

                    int maxDim = Math.Clamp(parameters?.Preprocessing?.MaxSideLen ?? execOpts.MaxImageDimension, 512, 4096);
                    foreach (var pageNum in selectedPages)
                    {
                        ct.ThrowIfCancellationRequested();
                        var page = doc.GetPage(pageNum);
                        var pageText = page.Text;
                        int letterCount = page.Letters?.Count ?? 0;

                        if (!string.IsNullOrWhiteSpace(pageText) && letterCount >= 30)
                        {
                            expandedUnits.Add((itemIndex, pageNum, $"{item.SourceLabel}#p{pageNum}", null, pageText.Trim()));
                            continue;
                        }

                        byte[]? pageImage = ExtractOrRasterizePdfPage(page, item.Bytes, pageNum, maxDim);
                        expandedUnits.Add((itemIndex, pageNum, $"{item.SourceLabel}#p{pageNum}", pageImage, null));
                    }
                }

                totalWorkUnits = expandedUnits.Count;
                lock (entry.Gate)
                {
                    entry.Snapshot.Status = OcrBatchJobStatus.Running;
                    entry.Snapshot.TotalItems = totalWorkUnits;
                    entry.Snapshot.StatusMessage = $"正在处理，共 {totalWorkUnits} 项...";
                }

                int succeeded = 0;
                int failed = 0;
                int processed = 0;

                foreach (var unit in expandedUnits)
                {
                    ct.ThrowIfCancellationRequested();
                    processed++;

                    if (unit.DigitalText != null)
                    {
                        succeeded++;
                        combinedText.AppendLine($"<!-- {unit.Label} (Digital) -->");
                        combinedText.AppendLine(unit.DigitalText);
                        combinedText.AppendLine();
                        results.Add(new OcrBatchJobPageResult
                        {
                            Index = unit.Index,
                            PageNumber = unit.PageNumber,
                            Source = unit.Label,
                            Success = true,
                            SkippedDigital = true,
                            Text = unit.DigitalText,
                            AverageConfidence = 1.0f,
                            EngineName = "PdfDigitalText"
                        });
                    }
                    else if (unit.ImageBytes == null || unit.ImageBytes.Length == 0)
                    {
                        succeeded++;
                        results.Add(new OcrBatchJobPageResult
                        {
                            Index = unit.Index,
                            PageNumber = unit.PageNumber,
                            Source = unit.Label,
                            Success = true,
                            Text = string.Empty,
                            AverageConfidence = 1.0f,
                            EngineName = "BlankPage"
                        });
                    }
                    else
                    {
                        var res = await _ocrService.RecognizeAsync(unit.ImageBytes, parameters, execOpts, ct);
                        if (res.IsSuccess)
                        {
                            succeeded++;
                            if (!string.IsNullOrWhiteSpace(res.FullText))
                            {
                                combinedText.AppendLine($"<!-- {unit.Label} ({res.EngineName}) -->");
                                combinedText.AppendLine(res.FullText.Trim());
                                combinedText.AppendLine();
                            }
                            results.Add(new OcrBatchJobPageResult
                            {
                                Index = unit.Index,
                                PageNumber = unit.PageNumber,
                                Source = unit.Label,
                                Success = true,
                                Text = res.FullText,
                                AverageConfidence = res.AverageConfidence,
                                EngineName = res.EngineName
                            });
                        }
                        else
                        {
                            failed++;
                            results.Add(new OcrBatchJobPageResult
                            {
                                Index = unit.Index,
                                PageNumber = unit.PageNumber,
                                Source = unit.Label,
                                Success = false,
                                Error = res.ErrorMessage,
                                EngineName = res.EngineName
                            });
                        }
                    }

                    lock (entry.Gate)
                    {
                        entry.Snapshot.ProcessedItems = processed;
                        entry.Snapshot.SucceededItems = succeeded;
                        entry.Snapshot.FailedItems = failed;
                        entry.Snapshot.StatusMessage = $"已完成 {processed}/{totalWorkUnits} 项";
                    }
                }

                lock (entry.Gate)
                {
                    entry.Snapshot.Items = results;
                    entry.Snapshot.FullText = combinedText.ToString().TrimEnd();
                    entry.Snapshot.FinishedAtUtc = DateTime.UtcNow;
                    entry.Snapshot.Status = failed == 0
                        ? OcrBatchJobStatus.Succeeded
                        : (succeeded > 0 ? OcrBatchJobStatus.PartiallySucceeded : OcrBatchJobStatus.Failed);
                    entry.Snapshot.StatusMessage = failed == 0
                        ? $"全部 {totalWorkUnits} 项处理完成"
                        : $"处理完成：成功 {succeeded} 项，失败 {failed} 项";
                }
            }
            finally
            {
                _jobWorkerGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            lock (entry.Gate)
            {
                entry.Snapshot.Status = OcrBatchJobStatus.Cancelled;
                entry.Snapshot.FinishedAtUtc = DateTime.UtcNow;
                entry.Snapshot.StatusMessage = "作业已取消";
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[OcrBatchJobManager] 作业 {JobId} 执行失败", entry.Snapshot.JobId);
            lock (entry.Gate)
            {
                entry.Snapshot.Status = OcrBatchJobStatus.Failed;
                entry.Snapshot.ErrorMessage = ex.Message;
                entry.Snapshot.FinishedAtUtc = DateTime.UtcNow;
                entry.Snapshot.StatusMessage = $"作业失败: {ex.Message}";
            }
        }
    }

    private byte[]? ExtractOrRasterizePdfPage(UglyToad.PdfPig.Content.Page page, byte[] pdfBytes, int pageNum, int maxDimension)
    {
        try
        {
            var images = page.GetImages().ToList();
            if (images.Count == 1)
            {
                var img = images[0];
                if (img.TryGetPng(out var png) && png.Length > 0) return png;
                var raw = img.RawBytes.ToArray();
                if (raw.Length >= 3 && BinaryMagicGuard.IsImage(raw)) return raw;
            }
        }
        catch { }

        if (_rasterizer != null && _rasterizer.IsAvailable)
        {
            return _rasterizer.RasterizePageToPng(pdfBytes, pageNum - 1, maxDimension);
        }

        return null;
    }

    internal static IReadOnlyList<int> ResolveSelectedPages(int totalPages, int startPage, int? maxPages, string? pageRange)
    {
        if (totalPages <= 0) return Array.Empty<int>();

        if (!string.IsNullOrWhiteSpace(pageRange))
        {
            var set = new SortedSet<int>();
            foreach (var part in pageRange.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dash = part.IndexOf('-');
                if (dash > 0)
                {
                    if (int.TryParse(part[..dash], out int a) && int.TryParse(part[(dash + 1)..], out int b))
                    {
                        int lo = Math.Clamp(Math.Min(a, b), 1, totalPages);
                        int hi = Math.Clamp(Math.Max(a, b), 1, totalPages);
                        for (int p = lo; p <= hi; p++) set.Add(p);
                    }
                }
                else if (int.TryParse(part, out int single) && single >= 1 && single <= totalPages)
                {
                    set.Add(single);
                }
            }
            if (set.Count > 0) return set.ToList();
        }

        int start = Math.Clamp(startPage, 1, totalPages);
        int end = maxPages is > 0 ? Math.Min(totalPages, start + maxPages.Value - 1) : totalPages;
        var list = new List<int>(Math.Max(0, end - start + 1));
        for (int p = start; p <= end; p++) list.Add(p);
        return list;
    }

    private static OcrBatchJobSnapshot CloneSnapshot(OcrBatchJobSnapshot src, bool includeItems) => new()
    {
        JobId = src.JobId,
        Status = src.Status,
        TotalItems = src.TotalItems,
        ProcessedItems = src.ProcessedItems,
        SucceededItems = src.SucceededItems,
        FailedItems = src.FailedItems,
        StatusMessage = src.StatusMessage,
        FullText = includeItems ? src.FullText : null,
        Items = includeItems ? src.Items : null,
        ErrorMessage = src.ErrorMessage,
        CreatedAtUtc = src.CreatedAtUtc,
        FinishedAtUtc = src.FinishedAtUtc
    };

    private void PruneOldJobs()
    {
        if (_jobs.Count < 80) return;
        var terminalKeys = _jobs
            .Where(kv => kv.Value.Snapshot.FinishedAtUtc.HasValue)
            .OrderBy(kv => kv.Value.Snapshot.FinishedAtUtc)
            .Take(40)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in terminalKeys)
        {
            if (_jobs.TryRemove(key, out var removed))
            {
                removed.Cts.Dispose();
            }
        }
    }

    public void Dispose()
    {
        foreach (var kv in _jobs)
        {
            kv.Value.Cts.Dispose();
        }
        _jobWorkerGate.Dispose();
    }
}
