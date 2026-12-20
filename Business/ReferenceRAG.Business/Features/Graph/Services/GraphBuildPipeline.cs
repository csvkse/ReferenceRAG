using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Services;

namespace ReferenceRAG.Core.Services.Graph;

public enum GraphBuildState
{
    Idle,
    Scanning,
    Building,
    Completed,
    Failed,
    Cancelled
}

public sealed record GraphBuildTelemetrySnapshot(
    string State,
    string? KnowledgeBaseId,
    int ProcessedFiles,
    int TotalFiles,
    int SkippedFiles,
    int FailedFiles,
    int Percent,
    long TotalChars,
    int TotalNodes,
    int TotalEdges,
    double DocsPerSecond,
    double CharsPerSecond,
    double ElapsedSeconds,
    double EtaSeconds,
    long ExtractMs,
    long NerMs,
    long DbWriteMs,
    string? CurrentFile,
    string? ErrorMessage);

/// <summary>
/// 知识图谱构建状态机 (State Machine Pattern)：
/// 管理 Idle -> Scanning -> Building -> Completed/Failed/Cancelled 流转，
/// 并实时统计真实百分比、文档/字符吞吐率、ETA 与分阶段耗时分布。
/// </summary>
public sealed class GraphBuildStateMachine
{
    private readonly object _gate = new();
    private readonly Stopwatch _sw = new();
    private GraphBuildState _state = GraphBuildState.Idle;
    private string? _kbId;
    private int _processed;
    private int _total;
    private int _skipped;
    private int _failed;
    private long _totalChars;
    private int _totalNodes;
    private int _totalEdges;
    private long _extractMs;
    private long _nerMs;
    private long _dbWriteMs;
    private string? _currentFile;
    private string? _errorMessage;

    public void BeginScan(string? kbId)
    {
        lock (_gate)
        {
            _state = GraphBuildState.Scanning;
            _kbId = kbId;
            _processed = 0;
            _total = 0;
            _skipped = 0;
            _failed = 0;
            _totalChars = 0;
            _totalNodes = 0;
            _totalEdges = 0;
            _extractMs = 0;
            _nerMs = 0;
            _dbWriteMs = 0;
            _currentFile = null;
            _errorMessage = null;
            _sw.Restart();
        }
    }

    public void BeginBuild(int totalFiles)
    {
        lock (_gate)
        {
            _state = GraphBuildState.Building;
            _total = Math.Max(0, totalFiles);
        }
    }

    public void RecordFileSuccess(string fileName, int charCount, int nodeCount, int edgeCount, long extractMs, long nerMs, long dbMs)
    {
        lock (_gate)
        {
            _processed++;
            _totalChars += charCount;
            _totalNodes += nodeCount;
            _totalEdges += edgeCount;
            _extractMs += extractMs;
            _nerMs += nerMs;
            _dbWriteMs += dbMs;
            _currentFile = fileName;
        }
    }

    public void RecordFileSkipped(string fileName)
    {
        lock (_gate)
        {
            _processed++;
            _skipped++;
            _currentFile = fileName;
        }
    }

    public void RecordFileFailure(string fileName)
    {
        lock (_gate)
        {
            _processed++;
            _failed++;
            _currentFile = fileName;
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _sw.Stop();
            _state = GraphBuildState.Completed;
        }
    }

    public void Fail(string error)
    {
        lock (_gate)
        {
            _sw.Stop();
            _state = GraphBuildState.Failed;
            _errorMessage = error;
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _sw.Stop();
            _state = GraphBuildState.Cancelled;
        }
    }

    public GraphBuildTelemetrySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            double elapsedSec = Math.Max(0.001, _sw.Elapsed.TotalSeconds);
            int percent = _state switch
            {
                GraphBuildState.Completed => 100,
                GraphBuildState.Scanning => 0,
                _ when _total > 0 => Math.Clamp((int)Math.Round(_processed * 100.0 / _total), 0, 99),
                _ => 0
            };
            double docsPerSec = _processed / elapsedSec;
            double charsPerSec = _totalChars / elapsedSec;
            double etaSec = (_state == GraphBuildState.Building && docsPerSec > 0.01 && _total > _processed)
                ? (_total - _processed) / docsPerSec
                : 0;

            return new GraphBuildTelemetrySnapshot(
                State: _state.ToString(),
                KnowledgeBaseId: _kbId,
                ProcessedFiles: _processed,
                TotalFiles: _total,
                SkippedFiles: _skipped,
                FailedFiles: _failed,
                Percent: percent,
                TotalChars: _totalChars,
                TotalNodes: _totalNodes,
                TotalEdges: _totalEdges,
                DocsPerSecond: Math.Round(docsPerSec, 2),
                CharsPerSecond: Math.Round(charsPerSec, 0),
                ElapsedSeconds: Math.Round(elapsedSec, 2),
                EtaSeconds: Math.Round(etaSec, 1),
                ExtractMs: _extractMs,
                NerMs: _nerMs,
                DbWriteMs: _dbWriteMs,
                CurrentFile: _currentFile,
                ErrorMessage: _errorMessage);
        }
    }
}

/// <summary>
/// 统一数据源适配器项 (Adapter Pattern)：
/// 将 LocalFolderConnector / SingleFileConnector / FileRecord 统一适配为标准构建单元。
/// </summary>
public sealed record GraphBuildSourceItem(
    string SourceKey,
    Func<CancellationToken, Task<Stream>> OpenStreamAsync,
    Func<CancellationToken, Task<string?>>? ReadExtractedTextAsync = null);

public interface IGraphSourceAdapter
{
    Task<List<GraphBuildSourceItem>> EnumerateAsync(CancellationToken ct = default);
}

/// <summary>
/// 知识库已切块文本适配器（Adapter Pattern）：
/// 直接复用 kb.db 中 Sync 阶段已解析好的 chunks 文本进行图谱/实体抽取，
/// 彻底避免二次枚举磁盘与二次 DocumentExtractorRouter 解析。
/// </summary>
public sealed class SqliteChunkGraphSourceAdapter : IGraphSourceAdapter
{
    private readonly IKnowledgeBaseStore _store;

    public SqliteChunkGraphSourceAdapter(IKnowledgeBaseStore store)
    {
        _store = store;
    }

    public async Task<List<GraphBuildSourceItem>> EnumerateAsync(CancellationToken ct = default)
    {
        var docs = await _store.GetDocumentTextsForGraphAsync(ct);
        var items = new List<GraphBuildSourceItem>(docs.Count);
        foreach (var (sourceKey, textContent) in docs)
        {
            var capturedText = textContent;
            items.Add(new GraphBuildSourceItem(
                sourceKey,
                _ => Task.FromResult<Stream>(Stream.Null),
                _ => Task.FromResult<string?>(capturedText)));
        }
        return items;
    }
}

public sealed class ConnectorGraphSourceAdapter : IGraphSourceAdapter
{
    private readonly IDataConnector _connector;

    public ConnectorGraphSourceAdapter(IDataConnector connector)
    {
        _connector = connector;
    }

    public async Task<List<GraphBuildSourceItem>> EnumerateAsync(CancellationToken ct = default)
    {
        var items = new List<GraphBuildSourceItem>();
        await foreach (var change in _connector.ScanAsync(new SyncRequest(FullScan: true), ct))
        {
            if (change.Kind == ChangeKind.Delete) continue;
            var captured = change;
            items.Add(new GraphBuildSourceItem(
                captured.SourceKey,
                token => _connector.OpenReadAsync(captured, token).AsTask()));
        }
        return items;
    }
}

/// <summary>
/// 单文档图谱数据源适配器（Adapter Pattern）：
/// 仅向 GraphBuildPipeline 提供指定单书的已切块文本或物理文件流，
/// 调用方必须传入非 null 的 existingHashes（如空字典）以避免触发全库 ClearAutoGeneratedAsync。
/// </summary>
public sealed class SingleDocumentGraphSourceAdapter : IGraphSourceAdapter
{
    private readonly IKnowledgeBaseStore _store;
    private readonly string _documentId;
    private readonly string _sourceKey;
    private readonly string? _fallbackFilePath;

    public SingleDocumentGraphSourceAdapter(
        IKnowledgeBaseStore store,
        string documentId,
        string sourceKey,
        string? fallbackFilePath = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _documentId = documentId ?? throw new ArgumentNullException(nameof(documentId));
        _sourceKey = sourceKey ?? throw new ArgumentNullException(nameof(sourceKey));
        _fallbackFilePath = fallbackFilePath;
    }

    public async Task<List<GraphBuildSourceItem>> EnumerateAsync(CancellationToken ct = default)
    {
        var text = await _store.GetDocumentTextForGraphAsync(_documentId, ct);
        return new List<GraphBuildSourceItem>
        {
            new(
                _sourceKey,
                token =>
                {
                    if (!string.IsNullOrWhiteSpace(_fallbackFilePath) && File.Exists(_fallbackFilePath))
                    {
                        return Task.FromResult<Stream>(new FileStream(_fallbackFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    }
                    return Task.FromResult<Stream>(Stream.Null);
                },
                _ => Task.FromResult(text))
        };
    }
}

public sealed record GraphExtractedPayload(
    string SourceKey,
    GraphNode FileNode,
    List<GraphNode> ExtraNodes,
    List<GraphEdge> Edges,
    int CharCount,
    long ExtractMs,
    long NerMs);

/// <summary>
/// 并行抽取 + 单写者 Channel 知识图谱构建管道。
/// </summary>
public sealed class GraphBuildPipeline
{
    private readonly DocumentExtractorRouter _docRouter;
    private readonly WikiLinkExtractor _wikiLinkExtractor;
    private readonly IGraphEntityExtractionStrategy _entityStrategy;
    private readonly ILogger? _logger;

    public GraphBuildPipeline(
        DocumentExtractorRouter docRouter,
        WikiLinkExtractor wikiLinkExtractor,
        IGraphEntityExtractionStrategy? entityStrategy = null,
        ILogger? logger = null)
    {
        _docRouter = docRouter;
        _wikiLinkExtractor = wikiLinkExtractor;
        _entityStrategy = entityStrategy ?? new TwoPhaseFastEntityStrategy();
        _logger = logger;
    }

    private static string ComputeContentHash(string content, string strategyName, string tierKey)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return $"{Convert.ToHexString(hash, 0, 8)}:{strategyName}:{tierKey}";
    }

    public async Task ExecuteAsync(
        IReadOnlyList<GraphBuildSourceItem> items,
        IGraphStore targetStore,
        GraphBuildStateMachine stateMachine,
        Func<GraphBuildTelemetrySnapshot, Task>? onProgress = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? existingHashes = null,
        string? tier = "auto",
        Func<string, CompiledCurationRuleSet?>? curationRulesResolver = null,
        int? maxDegreeOfParallelism = null)
    {
        stateMachine.BeginBuild(items.Count);
        if (items.Count == 0)
        {
            stateMachine.Complete();
            if (onProgress != null) await onProgress(stateMachine.GetSnapshot());
            return;
        }

        var mdToc = new MarkdownTocStrategy();
        var novelToc = new NovelChapterTocStrategy();
        var quotaTier = GraphQuotaPolicy.ParseTier(tier);
        var tierKey = GraphQuotaPolicy.ToKey(quotaTier);
        var sharedLexicon = new ConcurrentDictionary<string, (string Type, int Score)>(StringComparer.OrdinalIgnoreCase);
        int cpu = Math.Max(2, Environment.ProcessorCount);
        int defaultWorkers = items.Count >= cpu ? Math.Clamp(cpu, 2, 8) : Math.Clamp(items.Count, 1, cpu);
        int workers = maxDegreeOfParallelism.HasValue
            ? Math.Clamp(maxDegreeOfParallelism.Value, 1, Math.Max(1, items.Count))
            : defaultWorkers;
        int innerWorkers = Math.Max(1, cpu / workers);
        bool skipDelete = existingHashes == null;
        if (skipDelete)
        {
            await targetStore.ClearAutoGeneratedAsync(ct);
        }
        var channel = Channel.CreateBounded<GraphExtractedPayload>(new BoundedChannelOptions(Math.Max(16, workers * 4))
        {
            SingleWriter = false,
            SingleReader = true
        });

        var consumerTask = Task.Run(async () =>
        {
            var dbSw = new Stopwatch();
            var batch = new List<GraphExtractedPayload>(32);
            int batchEdgeCount = 0;

            async Task FlushBatchAsync()
            {
                if (batch.Count == 0) return;
                dbSw.Restart();
                var upsertItems = batch.Select(p => new FileGraphUpsertItem(
                    p.SourceKey, p.FileNode, p.ExtraNodes, p.Edges, SkipDelete: skipDelete)).ToList();
                await targetStore.UpsertBatchFileGraphsAsync(upsertItems, ct);
                dbSw.Stop();

                long perFileDbMs = Math.Max(0, dbSw.ElapsedMilliseconds / Math.Max(1, batch.Count));
                foreach (var p in batch)
                {
                    stateMachine.RecordFileSuccess(
                        Path.GetFileName(p.SourceKey),
                        p.CharCount,
                        1 + p.ExtraNodes.Count,
                        p.Edges.Count,
                        p.ExtractMs,
                        p.NerMs,
                        perFileDbMs);
                }
                batch.Clear();
                batchEdgeCount = 0;

                if (onProgress != null)
                {
                    await onProgress(stateMachine.GetSnapshot());
                }

                // 释放写锁后主动让渡执行权，避免后台大批量落库饿死前景 Sync / 检索请求
                await Task.Yield();
            }

            await foreach (var payload in channel.Reader.ReadAllAsync(ct))
            {
                batch.Add(payload);
                batchEdgeCount += payload.Edges.Count;
                if (batch.Count >= 32 || batchEdgeCount >= 4000 || channel.Reader.Count == 0)
                {
                    await FlushBatchAsync();
                }
            }
            await FlushBatchAsync();
        }, ct);

        try
        {
            await Parallel.ForEachAsync(items, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct
            }, async (item, token) =>
            {
                try
                {
                    var extractSw = Stopwatch.StartNew();
                    string? content = item.ReadExtractedTextAsync != null
                        ? await item.ReadExtractedTextAsync(token)
                        : null;
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        await using var stream = await item.OpenStreamAsync(token);
                        var extractRes = await _docRouter.ExtractAsync(stream, item.SourceKey, null, token);
                        if (extractRes.Status != DocumentParseStatus.Success || string.IsNullOrWhiteSpace(extractRes.ExtractedText))
                        {
                            stateMachine.RecordFileFailure(Path.GetFileName(item.SourceKey));
                            return;
                        }
                        content = extractRes.ExtractedText;
                    }
                    extractSw.Stop();

                    var contentHash = ComputeContentHash(content, _entityStrategy.StrategyName, tierKey);
                    if (existingHashes != null &&
                        existingHashes.TryGetValue(item.SourceKey, out var oldHash) &&
                        string.Equals(oldHash, contentHash, StringComparison.Ordinal))
                    {
                        stateMachine.RecordFileSkipped(Path.GetFileName(item.SourceKey));
                        return;
                    }

                    var nerSw = Stopwatch.StartNew();
                    IReadOnlyList<(string Name, string Type)>? lexiconSnapshot = sharedLexicon.IsEmpty
                        ? null
                        : sharedLexicon
                            .OrderByDescending(kv => kv.Value.Score)
                            .Take(400)
                            .Select(kv => (kv.Key, kv.Value.Type))
                            .ToList();
                    var curationRules = curationRulesResolver?.Invoke(item.SourceKey);
                    var payload = BuildPayload(item.SourceKey, content, contentHash, mdToc, novelToc, extractSw.ElapsedMilliseconds, nerSw, innerWorkers, quotaTier, lexiconSnapshot, curationRules);
                    foreach (var node in payload.ExtraNodes)
                    {
                        if (node.Type is "person" or "organization" or "location" or "concept" &&
                            !string.IsNullOrWhiteSpace(node.Title) &&
                            node.Title.Length >= 2)
                        {
                            sharedLexicon.AddOrUpdate(
                                node.Title,
                                (node.Type, 1),
                                (_, prev) => (prev.Type, prev.Score + 1));
                        }
                    }
                    await channel.Writer.WriteAsync(payload, token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    stateMachine.RecordFileFailure(Path.GetFileName(item.SourceKey));
                    _logger?.LogWarning(ex, "知识库单文档图谱抽取失败: {Key}", item.SourceKey);
                }
            });
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await consumerTask;
    }

    public static int[]? ExtractChapterStarts(string sourceKey, string content)
    {
        var ext = Path.GetExtension(sourceKey).ToLowerInvariant();
        var isMd = ext is ".md" or ".markdown" or ".mdown" or ".mkd";
        var mdToc = new MarkdownTocStrategy();
        var novelToc = new NovelChapterTocStrategy();
        int approxLineCount = 1;
        for (int i = 0; i < content.Length; i++) if (content[i] == '\n') approxLineCount++;
        int maxHeadings = EntityNerExtractor.ResolveAdaptiveMaxHeadings(approxLineCount);
        if (!isMd) maxHeadings = Math.Min(maxHeadings, 40); // 小说长文档章节折叠：图谱保留前 40 个关键章节，完整章节路径保留在 chunks.heading_path
        var starts = new List<int>();
        bool inCode = false;
        int lineStart = 0;
        int lineNum = 0;
        while (lineStart < content.Length && starts.Count < maxHeadings)
        {
            lineNum++;
            int nl = content.IndexOf('\n', lineStart);
            int lineEnd = nl >= 0 ? nl : content.Length;
            int s = lineStart;
            int e = lineEnd - 1;
            while (s <= e && char.IsWhiteSpace(content[s])) s++;
            while (e >= s && char.IsWhiteSpace(content[e])) e--;
            if (e >= s)
            {
                var trimmed = content.Substring(s, e - s + 1);
                if (isMd && (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")))
                {
                    inCode = !inCode;
                }
                else if (!inCode)
                {
                    var h = isMd
                        ? (mdToc.TryExtractHeading(trimmed, lineNum) ?? novelToc.TryExtractHeading(trimmed, lineNum))
                        : (novelToc.TryExtractHeading(trimmed, lineNum) ?? mdToc.TryExtractHeading(trimmed, lineNum));
                    if (h != null) starts.Add(lineStart);
                }
            }
            if (nl < 0) break;
            lineStart = nl + 1;
        }
        return starts.Count > 0 ? starts.ToArray() : null;
    }

    private GraphExtractedPayload BuildPayload(
        string sourceKey,
        string content,
        string contentHash,
        MarkdownTocStrategy mdToc,
        NovelChapterTocStrategy novelToc,
        long extractMs,
        Stopwatch nerSw,
        int innerWorkers,
        GraphQuotaTier quotaTier,
        IReadOnlyList<(string Name, string Type)>? sharedLexicon,
        CompiledCurationRuleSet? curationRules = null)
    {
        var fileNode = new GraphNode
        {
            Id = sourceKey,
            Title = Path.GetFileNameWithoutExtension(sourceKey),
            Type = "document",
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["contentHash"] = contentHash,
                ["nerVersion"] = "v2"
            }
        };
        var extraNodes = new List<GraphNode>();
        var seenNodeIds = new HashSet<string>(StringComparer.Ordinal);
        var edges = new List<GraphEdge>();

        // 1. 零分配行扫描 + 自适应配额提取标题 / 小说章节目录（消除 300 章硬截断与 Split 大数组分配）
        var ext = Path.GetExtension(sourceKey).ToLowerInvariant();
        var isMd = ext is ".md" or ".markdown" or ".mdown" or ".mkd";
        int approxLineCount = 1;
        for (int i = 0; i < content.Length; i++) if (content[i] == '\n') approxLineCount++;
        int maxHeadings = EntityNerExtractor.ResolveAdaptiveMaxHeadings(approxLineCount);
        if (!isMd) maxHeadings = Math.Min(maxHeadings, 40); // 小说长文档章节折叠：图谱保留前 40 个关键章节，完整章节路径保留在 chunks.heading_path
        int headingCount = 0;
        bool inCode = false;
        int lineStart = 0;
        int lineNum = 0;
        var headingStack = new List<(int Level, string Id)>();
        var chapterSpans = new List<(string HeadingId, int StartOffset)>();
        while (lineStart < content.Length && headingCount < maxHeadings)
        {
            lineNum++;
            int nl = content.IndexOf('\n', lineStart);
            int lineEnd = nl >= 0 ? nl : content.Length;
            int s = lineStart;
            int e = lineEnd - 1;
            while (s <= e && char.IsWhiteSpace(content[s])) s++;
            while (e >= s && char.IsWhiteSpace(content[e])) e--;
            if (e >= s)
            {
                var trimmed = content.Substring(s, e - s + 1);
                if (isMd && (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")))
                {
                    inCode = !inCode;
                }
                else if (!inCode)
                {
                    var h = isMd
                        ? (mdToc.TryExtractHeading(trimmed, lineNum) ?? novelToc.TryExtractHeading(trimmed, lineNum))
                        : (novelToc.TryExtractHeading(trimmed, lineNum) ?? mdToc.TryExtractHeading(trimmed, lineNum));
                    if (h != null)
                    {
                        var hId = $"{sourceKey}#{h.Title}";
                        if (seenNodeIds.Add(hId))
                        {
                            while (headingStack.Count > 0 && headingStack[^1].Level >= h.Level)
                                headingStack.RemoveAt(headingStack.Count - 1);

                            string parentId = headingStack.Count > 0 ? headingStack[^1].Id : sourceKey;
                            headingStack.Add((h.Level, hId));
                            chapterSpans.Add((hId, lineStart));

                            extraNodes.Add(new GraphNode { Id = hId, Title = h.Title, Type = "heading" });
                            edges.Add(new GraphEdge { FromId = parentId, ToId = hId, Type = "has_heading", LineNumber = h.LineNumber });
                            headingCount++;
                        }
                    }
                }
            }
            if (nl < 0) break;
            lineStart = nl + 1;
        }

        // 2. 提取 Markdown Wiki-link 与 Tag
        foreach (var (target, heading, type, line) in _wikiLinkExtractor.Extract(content))
        {
            var targetId = target;
            if (!string.IsNullOrEmpty(heading))
            {
                targetId = $"{target}#{heading}";
                if (seenNodeIds.Add(targetId))
                    extraNodes.Add(new GraphNode { Id = targetId, Title = heading, Type = "heading" });
            }
            else if (type == "tag")
            {
                targetId = $"#{target}";
                if (seenNodeIds.Add(targetId))
                    extraNodes.Add(new GraphNode { Id = targetId, Title = target, Type = "tag" });
            }
            edges.Add(new GraphEdge
            {
                FromId = sourceKey,
                ToId = targetId,
                Type = type,
                LineNumber = line
            });
        }

        // 3. 策略化 NER 实体抽取（单遍同步产出实体、共现边与章节归属，无二次扫描）
        int[]? chapterStarts = null;
        if (chapterSpans.Count > 0)
        {
            chapterStarts = new int[chapterSpans.Count];
            for (int i = 0; i < chapterSpans.Count; i++)
                chapterStarts[i] = chapterSpans[i].StartOffset;
        }

        var rawNerOutput = _entityStrategy.ExtractWithOptions(
            content,
            new GraphExtractionOptions(
                SourceKey: sourceKey,
                Tier: quotaTier,
                SharedLexicon: sharedLexicon),
            minFrequency: 2,
            maxInnerWorkers: innerWorkers,
            chapterStarts: chapterStarts);
        var nerOutput = EntityNerExtractor.ApplyCurationRules(rawNerOutput, curationRules);

        foreach (var ent in nerOutput.Entities)
        {
            var entityNodeId = $"entity:{ent.Type}:{ent.Name}";
            if (seenNodeIds.Add(entityNodeId))
            {
                extraNodes.Add(new GraphNode
                {
                    Id = entityNodeId,
                    Title = ent.Name,
                    Type = ent.Type
                });
            }
            edges.Add(new GraphEdge
            {
                FromId = sourceKey,
                ToId = entityNodeId,
                Type = "mentions",
                LineNumber = ent.Frequency
            });
        }

        // 显著性裁剪与度数封顶：按权重降序保留，单实体共现边封顶 25 条，防止百万级边爆炸
        var coDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var co in nerOutput.Cooccurrences.OrderByDescending(c => c.Weight))
        {
            var srcId = $"entity:{co.SourceType}:{co.SourceName}";
            var dstId = $"entity:{co.TargetType}:{co.TargetName}";
            coDegree.TryGetValue(srcId, out int sd);
            coDegree.TryGetValue(dstId, out int dd);
            if (sd >= 25 || dd >= 25) continue;
            coDegree[srcId] = sd + 1;
            coDegree[dstId] = dd + 1;
            edges.Add(new GraphEdge
            {
                FromId = srcId,
                ToId = dstId,
                Type = "co_occurs",
                LineNumber = co.Weight
            });
        }

        foreach (var chKv in nerOutput.ChapterEntities)
        {
            if (chKv.Key < 0 || chKv.Key >= chapterSpans.Count) continue;
            string headingId = chapterSpans[chKv.Key].HeadingId;
            foreach (var (name, type, weight) in chKv.Value)
            {
                edges.Add(new GraphEdge
                {
                    FromId = headingId,
                    ToId = $"entity:{type}:{name}",
                    Type = "mentions",
                    LineNumber = weight
                });
            }
        }

        nerSw.Stop();
        return new GraphExtractedPayload(
            sourceKey,
            fileNode,
            extraNodes,
            edges,
            content.Length,
            extractMs,
            nerSw.ElapsedMilliseconds);
    }
}
