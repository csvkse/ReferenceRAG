using ModelContextProtocol.Server;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Services.Graph;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Services;
using ReferenceRAG.Infrastructure.Features.Storage.Services;
using ReferenceRAG.Storage;

namespace ReferenceRAG.Service.McpTools;

/// <summary>
/// 知识图谱检索与分析工具集（归属 search 业务模块）：
/// - 统一接入 McpPermissionGuard 实时权限守卫与 ApiKeyPermissionMatrix 知识库 ABAC 过滤；
/// - 内置子图 Token 预算裁剪策略（Strategy Pattern），防止中心节点遍历撑爆上下文；
/// - 统一经 McpInputAdapters / McpResult 收敛入参与返回契约。
/// </summary>
[McpServerToolType]
public class GraphSearchTools
{
    private readonly IServiceProvider _serviceProvider;

    public GraphSearchTools(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    [McpServerTool(Title = "图谱邻域遍历")]
    [Description("从指定知识图谱节点（文档路径、NER 实体或章节）出发遍历关联网络，返回多类型邻居节点（document/person/location/org/term/tag/heading）及关系边。")]
    public async Task<string> GraphSearch(
        [Description("节点 ID（如文档路径 'Projects/foo.md'、实体 ID 或章节 ID）")] string nodeId,
        [Description("遍历深度范围 1–3，默认 1（超出上限按 3 处理）")] int depth = 1,
        [Description("目标知识库 ID（可选）。留空或传 __all__ 表示遍历全部已授权知识库并合并结果")] string? knowledgeBaseId = null,
        [Description("可选节点类型过滤（逗号分隔，如 'person,location,document'）；留空表示不过滤")] string? types = null,
        [Description("是否包含章节标题节点 (heading)，默认 false")] bool includeHeadings = false,
        [Description("最大返回节点数，默认 40，上限 120")] int maxNodes = 40,
        [Description("最大返回边数，默认 80，上限 300")] int maxEdges = 80)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphSearch), out var permErr))
            return permErr!;

        if (string.IsNullOrWhiteSpace(nodeId))
            return McpResult.Fail("nodeId 不能为空", McpErrorCodes.InvalidArgument);

        int requestedDepth, requestedMaxNodes, requestedMaxEdges;
        try
        {
            (requestedDepth, depth) = McpInputAdapters.ClampInt(nameof(depth), depth, 1, 3);
            (requestedMaxNodes, maxNodes) = McpInputAdapters.ClampInt(nameof(maxNodes), maxNodes, 5, 120);
            (requestedMaxEdges, maxEdges) = McpInputAdapters.ClampInt(nameof(maxEdges), maxEdges, 5, 300);
        }
        catch (McpInputArgumentException ex)
        {
            return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument);
        }

        var (kbScope, scopeErr) = await ResolveAuthorizedScopeAsync(scope.ServiceProvider, knowledgeBaseId);
        if (scopeErr != null) return scopeErr;

        var typeFilter = ParseNodeTypes(types);
        var (merged, traversalErr) = await CollectNeighborsAsync(
            scope.ServiceProvider, kbScope!, new[] { nodeId.Trim() }, depth);
        if (traversalErr != null) return traversalErr;

        var budgeted = ApplySubgraphBudget(
            merged!, new HashSet<string>(StringComparer.Ordinal) { nodeId.Trim() },
            typeFilter, includeHeadings, maxNodes, maxEdges);

        string? targetKbId = kbScope!.IsAll ? null : kbScope.Ids.FirstOrDefault();
        return McpResult.Ok(new
        {
            rootId = nodeId.Trim(),
            requestedDepth,
            effectiveDepth = depth,
            requestedMaxNodes,
            effectiveMaxNodes = maxNodes,
            requestedMaxEdges,
            effectiveMaxEdges = maxEdges,
            knowledgeBaseId = targetKbId,
            kbScope = kbScope.KindText,
            knowledgeBaseIds = kbScope.Ids,
            totalMatchingNodes = budgeted.TotalMatchingNodes,
            totalNodes = budgeted.Nodes.Count,
            totalEdges = budgeted.Edges.Count,
            truncated = budgeted.Truncated,
            nodes = budgeted.Nodes,
            edges = budgeted.Edges
        });
    }

    [McpServerTool(Title = "图谱按标题搜索")]
    [Description("在知识图谱中按名称/标题模糊检索节点（覆盖文档、人名、地名、机构、术语、标签与章节），返回节点 ID、类型与所属知识库。")]
    public async Task<string> GraphSearchByTitle(
        [Description("搜索关键词")] string query,
        [Description("最大返回数量，默认 10，上限 50（超出按 50 处理）")] int limit = 10,
        [Description("目标知识库 ID（可选）。留空或传 __all__ 表示搜全部已授权知识库")] string? knowledgeBaseId = null,
        [Description("可选节点类型过滤（逗号分隔，如 'person,location,document'）；留空表示不过滤")] string? types = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphSearchByTitle), out var permErr))
            return permErr!;

        if (string.IsNullOrWhiteSpace(query))
            return McpResult.Fail("query 不能为空", McpErrorCodes.InvalidArgument);

        int requestedLimit;
        try
        {
            (requestedLimit, limit) = McpInputAdapters.ClampInt(nameof(limit), limit, 1, 50);
        }
        catch (McpInputArgumentException ex)
        {
            return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument);
        }

        var (kbScope, scopeErr) = await ResolveAuthorizedScopeAsync(scope.ServiceProvider, knowledgeBaseId);
        if (scopeErr != null) return scopeErr;

        var typeFilter = ParseNodeTypes(types);
        var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
        var nodes = new List<GraphNode>();
        string? targetKbId = kbScope!.IsAll ? null : kbScope.Ids.FirstOrDefault();

        if (kbStorage != null && kbScope.Ids.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var fetchLimit = typeFilter != null ? Math.Min(100, limit * 3) : limit;
            foreach (var id in kbScope.Ids)
            {
                if (!await kbStorage.ExistsAsync(id)) continue;
                await using var lease = await kbStorage.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                foreach (var n in await lease.Store.GraphStore.SearchNodesAsync(query, fetchLimit))
                {
                    if (typeFilter != null && !typeFilter.Contains(n.Type ?? string.Empty)) continue;
                    if (!seen.Add($"{id}::{n.Id}")) continue;
                    n.Metadata ??= new Dictionary<string, string>();
                    n.Metadata["knowledgeBaseId"] = id;
                    nodes.Add(n);
                    if (nodes.Count >= limit) break;
                }
                if (nodes.Count >= limit) break;
            }
        }
        else
        {
            if (LegacyGraphUnavailable(scope.ServiceProvider))
                return McpResult.Fail("词法索引模式下旧知识图谱可能过期，暂不可用", "legacy_graph_stale");
            var graphStore = scope.ServiceProvider.GetService<IGraphStore>();
            if (graphStore == null)
                return McpResult.Fail("知识图谱功能未启用", "graph_disabled");
            var raw = await graphStore.SearchNodesAsync(query, typeFilter != null ? Math.Min(100, limit * 3) : limit);
            nodes = typeFilter == null
                ? raw.Take(limit).ToList()
                : raw.Where(n => typeFilter.Contains(n.Type ?? string.Empty)).Take(limit).ToList();
        }

        return McpResult.Ok(new
        {
            query,
            requestedLimit,
            effectiveLimit = limit,
            knowledgeBaseId = targetKbId,
            kbScope = kbScope.KindText,
            knowledgeBaseIds = kbScope.Ids,
            count = nodes.Count,
            nodes = nodes.Select(n => new
            {
                id = n.Id,
                title = n.Title,
                type = n.Type,
                knowledgeBaseId = n.Metadata != null && n.Metadata.TryGetValue("knowledgeBaseId", out var kbOfNode)
                    ? kbOfNode
                    : (kbScope.IsAll ? null : targetKbId)
            })
        });
    }

    [McpServerTool(Title = "图谱统计概览")]
    [Description("获取知识图谱规模与节点构成统计（文档数、章节数、标签数、外链数、NER 实体数与边数），用于检索前先验探测。")]
    public async Task<string> GraphStats(
        [Description("目标知识库 ID（可选）。留空或传 __all__ 表示汇总全部已授权知识库")] string? knowledgeBaseId = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphStats), out var permErr))
            return permErr!;

        var (kbScope, scopeErr) = await ResolveAuthorizedScopeAsync(scope.ServiceProvider, knowledgeBaseId);
        if (scopeErr != null) return scopeErr;

        var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
        var perKb = new List<object>();
        int nodeCount = 0, docCount = 0, tagCount = 0, headingCount = 0, externalCount = 0, edgeCount = 0;

        if (kbStorage != null && kbScope!.Ids.Count > 0)
        {
            foreach (var id in kbScope.Ids)
            {
                if (!await kbStorage.ExistsAsync(id)) continue;
                await using var lease = await kbStorage.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                var s = await lease.Store.GraphStore.GetStatsAsync();
                int nerCount = Math.Max(0, s.NodeCount - s.DocCount - s.TagCount - s.HeadingCount - s.ExternalCount);
                perKb.Add(new
                {
                    knowledgeBaseId = id,
                    nodeCount = s.NodeCount,
                    docCount = s.DocCount,
                    tagCount = s.TagCount,
                    headingCount = s.HeadingCount,
                    externalCount = s.ExternalCount,
                    entityCount = nerCount,
                    edgeCount = s.EdgeCount
                });
                nodeCount += s.NodeCount;
                docCount += s.DocCount;
                tagCount += s.TagCount;
                headingCount += s.HeadingCount;
                externalCount += s.ExternalCount;
                edgeCount += s.EdgeCount;
            }
        }
        else
        {
            if (LegacyGraphUnavailable(scope.ServiceProvider))
                return McpResult.Fail("词法索引模式下旧知识图谱可能过期，暂不可用", "legacy_graph_stale");
            var graphStore = scope.ServiceProvider.GetService<IGraphStore>();
            if (graphStore == null)
                return McpResult.Fail("知识图谱功能未启用", "graph_disabled");
            var s = await graphStore.GetStatsAsync();
            nodeCount = s.NodeCount;
            docCount = s.DocCount;
            tagCount = s.TagCount;
            headingCount = s.HeadingCount;
            externalCount = s.ExternalCount;
            edgeCount = s.EdgeCount;
        }

        int totalEntities = Math.Max(0, nodeCount - docCount - tagCount - headingCount - externalCount);
        return McpResult.Ok(new
        {
            kbScope = kbScope!.KindText,
            knowledgeBaseIds = kbScope.Ids,
            nodeCount,
            docCount,
            tagCount,
            headingCount,
            externalCount,
            entityCount = totalEntities,
            edgeCount,
            knowledgeBases = perKb
        });
    }

    [McpServerTool(Title = "文档实体清单")]
    [Description("提取指定文档的命名实体列表（人名/地名/机构/术语），优先读取图谱已索引实体，未入库时对本地文件运行 Jieba NER 实时抽取兜底。")]
    public async Task<string> GraphDocumentEntities(
        [Description("文档路径或图谱文档节点 ID")] string path,
        [Description("目标知识库 ID（可选）")] string? knowledgeBaseId = null,
        [Description("最大返回实体数，默认 40，上限 100")] int limit = 40)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphDocumentEntities), out var permErr))
            return permErr!;

        if (string.IsNullOrWhiteSpace(path))
            return McpResult.Fail("path 不能为空", McpErrorCodes.InvalidArgument);

        int requestedLimit;
        try
        {
            (requestedLimit, limit) = McpInputAdapters.ClampInt(nameof(limit), limit, 1, 100);
        }
        catch (McpInputArgumentException ex)
        {
            return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument);
        }

        var (kbScope, scopeErr) = await ResolveAuthorizedScopeAsync(scope.ServiceProvider, knowledgeBaseId);
        if (scopeErr != null) return scopeErr;

        var normalizedNodeId = path.Replace('\\', '/').TrimStart('/');
        var entities = new List<(string Name, string Type, int Frequency, string Source)>();
        var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (kbStorage != null && kbScope!.Ids.Count > 0)
        {
            foreach (var id in kbScope.Ids)
            {
                if (!await kbStorage.ExistsAsync(id)) continue;
                await using var lease = await kbStorage.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                var traversal = await lease.Store.GraphStore.GetNeighborsAsync(normalizedNodeId, depth: 1);
                foreach (var n in traversal.Nodes.Where(n => n.Type is "person" or "location" or "org" or "term"))
                {
                    if (!seen.Add(n.Title)) continue;
                    entities.Add((n.Title, n.Type.ToUpperInvariant(), n.ChunkIds?.Count ?? 1, $"graph:{id}"));
                }
            }
        }

        if (entities.Count == 0 && File.Exists(path))
        {
            try
            {
                var fileInfo = new FileInfo(path);
                string sampleText;
                if (fileInfo.Length <= 512 * 1024)
                {
                    sampleText = await TextEncodingAdapter.ReadAllTextWithAutoEncodingAsync(path);
                }
                else
                {
                    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var buf = new byte[512 * 1024];
                    int read = await fs.ReadAsync(buf.AsMemory(0, buf.Length));
                    sampleText = TextEncodingAdapter.DetectAndDecode(buf.AsSpan(0, read));
                }

                var extractor = new EntityNerExtractor();
                var (extracted, _) = extractor.Extract(sampleText, maxEntities: limit, minFrequency: 2);
                foreach (var ent in extracted)
                {
                    entities.Add((ent.Name, ent.Type.ToUpperInvariant(), ent.Frequency, "realtime_ner"));
                }
            }
            catch
            {
                // 实时 NER 读取失败时返回空集合而非异常崩溃
            }
        }

        var trimmed = entities.Take(limit).Select(e => new
        {
            name = e.Name,
            type = e.Type,
            frequency = e.Frequency,
            source = e.Source
        }).ToList();

        return McpResult.Ok(new
        {
            path,
            requestedLimit,
            effectiveLimit = limit,
            count = trimmed.Count,
            entities = trimmed
        });
    }

    [McpServerTool(Title = "多节点关联子图")]
    [Description("围绕多个锚点节点抽取合并关联子图，自动按连接度与预算裁剪，用于发现多个实体或文档之间的共同联系。")]
    public async Task<string> GraphSubgraph(
        [Description("锚点节点 ID 列表（JSON 数组字符串或逗号分隔，最多 10 个）")] string nodeIds,
        [Description("遍历深度 1–2，默认 1")] int depth = 1,
        [Description("目标知识库 ID（可选）。留空或传 __all__ 表示查询全部已授权知识库")] string? knowledgeBaseId = null,
        [Description("可选节点类型过滤（逗号分隔，如 'person,location,document'）")] string? types = null,
        [Description("最大返回节点数，默认 60，上限 150")] int maxNodes = 60,
        [Description("最大返回边数，默认 120，上限 300")] int maxEdges = 120)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphSubgraph), out var permErr))
            return permErr!;

        List<string> seeds;
        int requestedDepth, requestedMaxNodes, requestedMaxEdges;
        try
        {
            seeds = McpInputAdapters.ParseStringArray(nodeIds, nameof(nodeIds)).Distinct(StringComparer.Ordinal).Take(10).ToList();
            if (seeds.Count == 0)
                return McpResult.Fail("nodeIds 不能为空", McpErrorCodes.InvalidArgument);
            (requestedDepth, depth) = McpInputAdapters.ClampInt(nameof(depth), depth, 1, 2);
            (requestedMaxNodes, maxNodes) = McpInputAdapters.ClampInt(nameof(maxNodes), maxNodes, 5, 150);
            (requestedMaxEdges, maxEdges) = McpInputAdapters.ClampInt(nameof(maxEdges), maxEdges, 5, 300);
        }
        catch (McpInputArgumentException ex)
        {
            return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument);
        }

        var (kbScope, scopeErr) = await ResolveAuthorizedScopeAsync(scope.ServiceProvider, knowledgeBaseId);
        if (scopeErr != null) return scopeErr;

        var typeFilter = ParseNodeTypes(types);
        var (merged, traversalErr) = await CollectNeighborsAsync(scope.ServiceProvider, kbScope!, seeds, depth);
        if (traversalErr != null) return traversalErr;

        var budgeted = ApplySubgraphBudget(
            merged!, new HashSet<string>(seeds, StringComparer.Ordinal),
            typeFilter, includeHeadings: false, maxNodes, maxEdges);

        string? targetKbId = kbScope!.IsAll ? null : kbScope.Ids.FirstOrDefault();
        return McpResult.Ok(new
        {
            rootIds = seeds,
            requestedDepth,
            effectiveDepth = depth,
            requestedMaxNodes,
            effectiveMaxNodes = maxNodes,
            requestedMaxEdges,
            effectiveMaxEdges = maxEdges,
            knowledgeBaseId = targetKbId,
            kbScope = kbScope.KindText,
            knowledgeBaseIds = kbScope.Ids,
            totalMatchingNodes = budgeted.TotalMatchingNodes,
            totalNodes = budgeted.Nodes.Count,
            totalEdges = budgeted.Edges.Count,
            truncated = budgeted.Truncated,
            nodes = budgeted.Nodes,
            edges = budgeted.Edges
        });
    }

    [McpServerTool(Title = "图谱写入或修正节点")]
    [Description("在指定知识库图谱中新增或修正实体节点（需要 index:write 权限）。")]
    public async Task<string> GraphUpsertNode(
        [Description("目标知识库 ID（必填）")] string knowledgeBaseId,
        [Description("节点标题/名称")] string title,
        [Description("节点类型（person/location/org/term/tag/document）")] string type = "term",
        [Description("可选节点 ID；留空则按类型与标题自动生成")] string? nodeId = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphUpsertNode), out var permErr))
            return permErr!;

        if (string.IsNullOrWhiteSpace(knowledgeBaseId) || string.IsNullOrWhiteSpace(title))
            return McpResult.Fail("knowledgeBaseId 与 title 不能为空", McpErrorCodes.InvalidArgument);

        var httpContext = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        var currentKey = httpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
        if (currentKey != null && !ApiKeyPermissionMatrix.CanAccessKnowledgeBase(currentKey, knowledgeBaseId.Trim()))
            return McpResult.Fail($"此 API Key 未被授权写入知识库 '{knowledgeBaseId}'", "permission_denied");

        var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
        if (kbStorage == null || !await kbStorage.ExistsAsync(knowledgeBaseId.Trim()))
            return McpResult.Fail($"知识库不存在: {knowledgeBaseId}", McpErrorCodes.KnowledgeBaseNotFound);

        var cleanTitle = title.Trim();
        var cleanType = string.IsNullOrWhiteSpace(type) ? "term" : type.Trim().ToLowerInvariant();
        var resolvedId = string.IsNullOrWhiteSpace(nodeId) ? $"{cleanType}:{cleanTitle}" : nodeId.Trim();

        await using var lease = await kbStorage.AcquireLeaseAsync(knowledgeBaseId.Trim(), StorageAccess.ReadWrite);
        await lease.Store.GraphStore.UpsertNodeAsync(new GraphNode
        {
            Id = resolvedId,
            Title = cleanTitle,
            Type = cleanType,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["origin"] = "manual" }
        });

        return McpResult.Ok(new
        {
            knowledgeBaseId = knowledgeBaseId.Trim(),
            nodeId = resolvedId,
            title = cleanTitle,
            type = cleanType
        });
    }

    [McpServerTool(Title = "图谱写入或修正关系边")]
    [Description("在指定知识库图谱中新增或修正两个节点间的关系边（需要 index:write 权限）。")]
    public async Task<string> GraphUpsertEdge(
        [Description("目标知识库 ID（必填）")] string knowledgeBaseId,
        [Description("起始节点 ID")] string fromId,
        [Description("目标节点 ID")] string toId,
        [Description("关系类型（默认 related，支持 mentions、共现或自定义关系名）")] string type = "related",
        [Description("可选权重或行号（默认 1）")] int lineNumber = 1)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphUpsertEdge), out var permErr))
            return permErr!;

        if (string.IsNullOrWhiteSpace(knowledgeBaseId) || string.IsNullOrWhiteSpace(fromId) || string.IsNullOrWhiteSpace(toId))
            return McpResult.Fail("knowledgeBaseId、fromId 与 toId 不能为空", McpErrorCodes.InvalidArgument);

        var httpContext = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        var currentKey = httpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
        if (currentKey != null && !ApiKeyPermissionMatrix.CanAccessKnowledgeBase(currentKey, knowledgeBaseId.Trim()))
            return McpResult.Fail($"此 API Key 未被授权写入知识库 '{knowledgeBaseId}'", "permission_denied");

        var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
        if (kbStorage == null || !await kbStorage.ExistsAsync(knowledgeBaseId.Trim()))
            return McpResult.Fail($"知识库不存在: {knowledgeBaseId}", McpErrorCodes.KnowledgeBaseNotFound);

        var cleanType = string.IsNullOrWhiteSpace(type) ? "related" : type.Trim();
        await using var lease = await kbStorage.AcquireLeaseAsync(knowledgeBaseId.Trim(), StorageAccess.ReadWrite);
        await lease.Store.GraphStore.UpsertEdgesAsync(new[]
        {
            new GraphEdge
            {
                FromId = fromId.Trim(),
                ToId = toId.Trim(),
                Type = cleanType,
                LineNumber = Math.Max(0, lineNumber),
                Origin = "manual"
            }
        });

        return McpResult.Ok(new
        {
            knowledgeBaseId = knowledgeBaseId.Trim(),
            fromId = fromId.Trim(),
            toId = toId.Trim(),
            type = cleanType,
            lineNumber = Math.Max(0, lineNumber)
        });
    }

    [McpServerTool(Title = "批量治理词法与图谱实体规则")]
    [Description("批量写入停用词、别名归并、白名单、不可拆词与不可合并词对等治理规则，并支持立即应用到知识库图谱（需要 index:write 权限）。")]
    public async Task<string> GraphCurateEntities(
        [Description("停用词/噪声词列表（可选）")] string[]? stopwords = null,
        [Description("别名映射列表，每项格式为 别名=>标准名（可选）")] string[]? aliases = null,
        [Description("白名单专名列表（可选）")] string[]? whitelist = null,
        [Description("不可拆复合词列表（可选）")] string[]? noSplits = null,
        [Description("不可合并词对列表，每项格式为 词A|词B（可选）")] string[]? noMerges = null,
        [Description("目标规则组名称（默认 AI 治理规则组）")] string groupName = "AI 治理规则组",
        [Description("绑定的知识库 ID 列表；留空则全局生效")] string[]? knowledgeBaseIds = null,
        [Description("绑定的文档 ID 列表（可选）")] string[]? documentIds = null,
        [Description("生效渠道列表，可选 fts、graph、reader、query（默认全部）")] string[]? channels = null,
        [Description("是否立即就地应用到已绑定知识库图谱（默认 true）")] bool applyImmediately = true)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(GraphCurateEntities), out var permErr))
            return permErr!;

        var store = scope.ServiceProvider.GetService<ICurationStore>();
        var ruleCache = scope.ServiceProvider.GetService<CompiledRuleCache>();
        if (store == null || ruleCache == null)
            return McpResult.Fail("治理存储服务未就绪", McpErrorCodes.InternalError);

        var httpContext = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        var currentKey = httpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
        if (currentKey != null && knowledgeBaseIds is { Length: > 0 })
        {
            foreach (var kb in knowledgeBaseIds)
            {
                if (!string.IsNullOrWhiteSpace(kb) && !ApiKeyPermissionMatrix.CanAccessKnowledgeBase(currentKey, kb.Trim()))
                    return McpResult.Fail($"此 API Key 未被授权写入知识库 '{kb}'", "permission_denied");
            }
        }

        var groups = await store.GetGroupsAsync();
        var cleanGroupName = string.IsNullOrWhiteSpace(groupName) ? "AI 治理规则组" : groupName.Trim();
        var existingGroup = groups.FirstOrDefault(g => string.Equals(g.Name, cleanGroupName, StringComparison.OrdinalIgnoreCase));
        var now = DateTime.UtcNow.ToString("O");
        var activeChannels = channels is { Length: > 0 }
            ? channels.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToLowerInvariant()).Distinct().ToList()
            : new List<string> { CurationChannel.Graph, CurationChannel.Fts, CurationChannel.Reader, CurationChannel.Query };

        var group = existingGroup ?? new CurationRuleGroup(
            Id: $"grp_{Guid.NewGuid():N}"[..16],
            Name: cleanGroupName,
            Description: "通过 GraphCurateEntities 工具创建的治理规则组",
            Priority: 200,
            Channels: activeChannels,
            TargetProviders: Array.Empty<string>(),
            IsEnabled: true,
            CreatedAt: now,
            UpdatedAt: now);
        if (existingGroup == null)
            await store.UpsertGroupAsync(group);

        var toUpsert = new List<CurationRuleItem>();
        void AddRule(string type, string pattern, string? target = null, string? entityType = null)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return;
            toUpsert.Add(new CurationRuleItem(
                Id: $"rul_{Guid.NewGuid():N}"[..16],
                GroupId: group.Id,
                RuleType: type,
                Pattern: pattern.Trim(),
                CanonicalName: target?.Trim(),
                EntityType: entityType?.Trim(),
                Channels: activeChannels,
                TargetProviders: Array.Empty<string>(),
                Salience: 200,
                IsEnabled: true,
                Source: "mcp",
                Status: CurationRuleRuntimeStatus.Active,
                UpdatedAt: now));
        }

        if (stopwords != null) foreach (var s in stopwords) AddRule(CurationRuleType.Stopword, s);
        if (whitelist != null) foreach (var w in whitelist) AddRule(CurationRuleType.Whitelist, w, null, "term");
        if (noSplits != null) foreach (var n in noSplits) AddRule(CurationRuleType.NoSplit, n);
        if (aliases != null)
        {
            foreach (var a in aliases)
            {
                if (string.IsNullOrWhiteSpace(a)) continue;
                var sep = a.IndexOf("=>", StringComparison.Ordinal);
                if (sep > 0)
                    AddRule(CurationRuleType.Alias, a[..sep], a[(sep + 2)..]);
            }
        }
        if (noMerges != null)
        {
            foreach (var nm in noMerges)
            {
                if (string.IsNullOrWhiteSpace(nm)) continue;
                var sep = nm.IndexOf('|');
                if (sep > 0)
                    AddRule(CurationRuleType.NoMerge, nm[..sep], nm[(sep + 1)..]);
            }
        }

        int savedCount = toUpsert.Count > 0 ? await store.UpsertRulesBatchAsync(toUpsert) : 0;

        if (knowledgeBaseIds is { Length: > 0 } || documentIds is { Length: > 0 })
        {
            var bindings = new List<CurationGroupBinding>();
            if (documentIds is { Length: > 0 })
            {
                var kbForDoc = knowledgeBaseIds is { Length: > 0 } ? knowledgeBaseIds[0] : null;
                foreach (var d in documentIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    bindings.Add(new CurationGroupBinding(
                        $"bnd_{Guid.NewGuid():N}"[..16], group.Id, CurationScopeType.Document, kbForDoc?.Trim(), d.Trim(), now));
                }
            }
            else if (knowledgeBaseIds != null)
            {
                foreach (var kb in knowledgeBaseIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    bindings.Add(new CurationGroupBinding(
                        $"bnd_{Guid.NewGuid():N}"[..16], group.Id, CurationScopeType.KnowledgeBase, kb.Trim(), null, now));
                }
            }
            if (bindings.Count > 0)
                await store.ReplaceGroupBindingsAsync(group.Id, bindings);
        }

        ruleCache.Invalidate();

        int appliedNodes = 0;
        if (applyImmediately && knowledgeBaseIds is { Length: > 0 })
        {
            var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
            if (kbStorage != null)
            {
                foreach (var kb in knowledgeBaseIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    var cleanKb = kb.Trim();
                    if (!await kbStorage.ExistsAsync(cleanKb)) continue;
                    var compiled = await ruleCache.GetCompiledAsync(CurationChannel.Graph, cleanKb, null, "jieba");
                    await using var lease = await kbStorage.AcquireLeaseAsync(cleanKb, StorageAccess.ReadWrite);
                    appliedNodes += await lease.Store.GraphStore.ApplyCurationRulesInPlaceAsync(compiled);
                }
            }
        }

        return McpResult.Ok(new
        {
            groupId = group.Id,
            groupName = group.Name,
            savedRules = savedCount,
            appliedNodes
        });
    }

    private async Task<(KnowledgeBaseScope? Scope, string? ErrorJson)> ResolveAuthorizedScopeAsync(
        IServiceProvider sp, string? knowledgeBaseId)
    {
        var catalog = sp.GetService<ICatalogStore>();
        KnowledgeBaseScope kbScope;
        try
        {
            kbScope = await KnowledgeBaseScopeResolver.ResolveReadAsync(catalog, knowledgeBaseId);
        }
        catch (KnowledgeBaseScopeNotFoundException ex)
        {
            return (null, McpResult.Fail(ex.Message, McpErrorCodes.KnowledgeBaseNotFound));
        }

        var httpContext = sp.GetService<IHttpContextAccessor>()?.HttpContext;
        var currentKey = httpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
        var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(currentKey);
        if (allowedKbs == null) return (kbScope, null);

        var allowedSet = new HashSet<string>(allowedKbs, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(knowledgeBaseId) &&
            !string.Equals(knowledgeBaseId.Trim(), "__all__", StringComparison.OrdinalIgnoreCase) &&
            !allowedSet.Contains(knowledgeBaseId.Trim()))
        {
            return (null, McpResult.Fail($"此 API Key 未被授权访问知识库 '{knowledgeBaseId}'", "permission_denied"));
        }

        var filtered = kbScope.Ids.Where(id => allowedSet.Contains(id)).ToList();
        if (kbScope.Ids.Count > 0 && filtered.Count == 0)
        {
            return (null, McpResult.Fail("此 API Key 未被授权访问任何目标知识库", "permission_denied"));
        }

        return (new KnowledgeBaseScope(
            kbScope.IsAll && filtered.Count > 1 ? KnowledgeBaseScopeKind.All : KnowledgeBaseScopeKind.Single,
            filtered,
            knowledgeBaseId), null);
    }

    private static async Task<(GraphTraversalResult? Result, string? ErrorJson)> CollectNeighborsAsync(
        IServiceProvider sp, KnowledgeBaseScope kbScope, IReadOnlyList<string> seeds, int depth)
    {
        var kbStorage = sp.GetService<IKnowledgeBaseStorageManager>();
        if (kbStorage != null && kbScope.Ids.Count > 0)
        {
            var merged = new GraphTraversalResult { RootId = seeds[0], Depth = depth };
            var seenNodes = new HashSet<string>(StringComparer.Ordinal);
            var seenEdges = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in kbScope.Ids)
            {
                if (!await kbStorage.ExistsAsync(id)) continue;
                await using var lease = await kbStorage.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                foreach (var seed in seeds)
                {
                    var sub = await lease.Store.GraphStore.GetNeighborsAsync(seed, depth);
                    foreach (var n in sub.Nodes)
                    {
                        if (!seenNodes.Add($"{id}::{n.Id}")) continue;
                        n.Metadata ??= new Dictionary<string, string>();
                        n.Metadata["knowledgeBaseId"] = id;
                        merged.Nodes.Add(n);
                    }
                    foreach (var e in sub.Edges)
                    {
                        if (seenEdges.Add($"{id}::{e.FromId}>{e.ToId}>{e.Type}")) merged.Edges.Add(e);
                    }
                }
            }
            return (merged, null);
        }

        if (LegacyGraphUnavailable(sp))
            return (null, McpResult.Fail("词法索引模式下旧知识图谱可能过期，暂不可用", "legacy_graph_stale"));
        var graphStore = sp.GetService<IGraphStore>();
        if (graphStore == null)
            return (null, McpResult.Fail("知识图谱功能未启用", "graph_disabled"));

        var legacyMerged = new GraphTraversalResult { RootId = seeds[0], Depth = depth };
        var legacySeenNodes = new HashSet<string>(StringComparer.Ordinal);
        var legacySeenEdges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            var sub = await graphStore.GetNeighborsAsync(seed, depth);
            foreach (var n in sub.Nodes)
                if (legacySeenNodes.Add(n.Id)) legacyMerged.Nodes.Add(n);
            foreach (var e in sub.Edges)
                if (legacySeenEdges.Add($"{e.FromId}>{e.ToId}>{e.Type}")) legacyMerged.Edges.Add(e);
        }
        return (legacyMerged, null);
    }

    private static HashSet<string>? ParseNodeTypes(string? rawTypes)
    {
        if (string.IsNullOrWhiteSpace(rawTypes)) return null;
        var set = rawTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.Count > 0 ? set : null;
    }

    /// <summary>
    /// 子图预算裁剪策略（Strategy）：按锚点优先 + 节点度数降序裁剪，防止中心节点遍历撑爆上下文。
    /// </summary>
    private static (List<object> Nodes, List<object> Edges, int TotalMatchingNodes, bool Truncated) ApplySubgraphBudget(
        GraphTraversalResult raw,
        HashSet<string> seedIds,
        HashSet<string>? typeFilter,
        bool includeHeadings,
        int maxNodes,
        int maxEdges)
    {
        var degreeMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in raw.Edges)
        {
            degreeMap[e.FromId] = degreeMap.GetValueOrDefault(e.FromId) + 1;
            degreeMap[e.ToId] = degreeMap.GetValueOrDefault(e.ToId) + 1;
        }

        var candidates = raw.Nodes
            .Where(n =>
            {
                if (seedIds.Contains(n.Id)) return true;
                if (!includeHeadings && string.Equals(n.Type, "heading", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (typeFilter != null && !typeFilter.Contains(n.Type ?? string.Empty))
                    return false;
                return true;
            })
            .OrderByDescending(n => seedIds.Contains(n.Id) ? int.MaxValue : degreeMap.GetValueOrDefault(n.Id))
            .ThenBy(n => n.Title, StringComparer.Ordinal)
            .ToList();

        int totalMatching = candidates.Count;
        bool truncated = totalMatching > maxNodes;
        var selected = truncated ? candidates.Take(maxNodes).ToList() : candidates;
        var selectedIds = selected.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);

        var filteredEdges = raw.Edges
            .Where(e => selectedIds.Contains(e.FromId) && selectedIds.Contains(e.ToId))
            .Take(maxEdges)
            .Select(e => (object)new { from = e.FromId, to = e.ToId, type = e.Type })
            .ToList();

        if (raw.Edges.Count(e => selectedIds.Contains(e.FromId) && selectedIds.Contains(e.ToId)) > maxEdges)
            truncated = true;

        var nodeDtos = selected.Select(n => (object)new
        {
            id = n.Id,
            title = n.Title,
            type = n.Type,
            degree = degreeMap.GetValueOrDefault(n.Id),
            knowledgeBaseId = n.Metadata != null && n.Metadata.TryGetValue("knowledgeBaseId", out var kbOfNode) ? kbOfNode : null
        }).ToList();

        return (nodeDtos, filteredEdges, totalMatching, truncated);
    }

    private static bool LegacyGraphUnavailable(IServiceProvider services)
    {
        var configManager = services.GetService<ConfigManager>();
        if (configManager == null) return true;
        var config = configManager.Load();
        return !config.Indexing.EmbeddingEnabled || config.Search.EnableLexical ||
            LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db"));
    }
}
