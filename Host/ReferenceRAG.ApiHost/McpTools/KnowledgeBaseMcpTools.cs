using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.McpTools;

/// <summary>
/// 隔离知识库 MCP 协议工具套件（支持显式多知识库检索与资源发现）
/// </summary>
[McpServerToolType]
public class KnowledgeBaseMcpTools
{
    private readonly IServiceProvider _serviceProvider;

    public KnowledgeBaseMcpTools(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// 列出所有可用的物理隔离知识库
    /// </summary>
    [McpServerTool(Title = "知识库清单", UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeBaseListResult))]
    [Description("列出系统中已注册的知识库（ID、名称、配置代次、嵌入规格）。需要知识库 ID 来限定检索范围时使用。")]
    public async Task<string> KnowledgeBaseList()
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(KnowledgeBaseList), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);
        try
        {
            var key = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
            var allowedSources = ApiKeyPermissionMatrix.GetEffectiveAllowedSources(key);
            var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);

            IReadOnlyList<KnowledgeBaseDefinition> kbs;
            if (allowedSources != null)
            {
                var search = scope.ServiceProvider.GetService<IKnowledgeBaseSearchService>();
                if (search != null)
                {
                    kbs = await search.ListAccessibleKnowledgeBasesAsync(allowedSources);
                }
                else
                {
                    kbs = await scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>().ListKnowledgeBasesAsync();
                }
            }
            else
            {
                kbs = await scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>().ListKnowledgeBasesAsync();
            }

            if (allowedKbs != null)
            {
                var allowedSet = new HashSet<string>(allowedKbs, StringComparer.OrdinalIgnoreCase);
                kbs = kbs.Where(k => allowedSet.Contains(k.Id) || allowedSet.Contains(k.Name)).ToList();
            }
            return McpResult.Ok(new
            {
                success = true,
                count = kbs.Count,
                knowledgeBases = kbs.Select(k => new
                {
                    id = k.Id,
                    name = k.Name,
                    description = k.Description,
                    enabled = k.Enabled,
                    desiredConfigRevision = k.DesiredConfigRevision,
                    effectiveConfigRevision = k.EffectiveConfigRevision,
                    embeddingSpecId = k.EmbeddingSpecId,
                    updatedAt = k.UpdatedAt
                })
            });
        }
        catch (Exception ex)
        {
            return McpResult.FailException(ex);
        }
    }

    /// <summary>
    /// 在指定的多个隔离知识库中执行跨库多路召回与融合检索
    /// </summary>
    [McpServerTool(Title = "跨库融合检索", UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeBaseSearchResult))]
    [Description("在指定知识库中执行跨库多路召回与 RRF 融合检索。已确定库范围时使用；不确定用 semantic_search / hybrid_search。")]
    public async Task<string> KnowledgeBaseSearch(
        [Description("检索查询文本（必填）。使用完整的问题或查询短语")] string query,
        [Description("目标知识库 ID 列表（可选），须为 JSON 数组字符串，形如 [\"kb_1\",\"kb_2\"]；留空则查全部已启用知识库")] string? knowledgeBaseIds = null,
        [Description("返回候选条数，默认 5，上限 50（超出按 50 处理）")] int topK = 5,
        [Description("使用免向量词法检索")] bool useLexicalTokenizer = false,
        [Description("起始日期（含），支持 YYYY-MM-DD 或 ISO-8601 UTC/带偏移时间戳")] string? dateFrom = null,
        [Description("截止日期（含），纯日期 YYYY-MM-DD 自动展开至当日 23:59:59.999Z")] string? dateTo = null,
        [Description("文档 Frontmatter 分类精确匹配（忽略大小写，最大 128 字符）")] string? category = null,
        [Description("文档 Frontmatter source_id 精确匹配（忽略大小写，最大 128 字符）")] string? sourceId = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(KnowledgeBaseSearch), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);
        var kbService = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();
        var searchService = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseSearchService>();

        try
        {
            if (string.IsNullOrWhiteSpace(query))
                return McpResult.Fail("query 不能为空", McpErrorCodes.InvalidArgument);

            // 与另三个检索工具共用同一解析器：JSON 数组 / 逗号分隔 / 空数组=全部，只有一种语义。
            List<string> targetIds;
            try
            {
                targetIds = McpInputAdapters.ParseKnowledgeBaseIds(knowledgeBaseIds);
                McpInputAdapters.ParseMetadataFilter(dateFrom, dateTo, category, sourceId);
            }
            catch (McpInputArgumentException ex)
            {
                return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument);
            }
            var key = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
            var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);
            if (allowedKbs != null)
            {
                var allowedSet = new HashSet<string>(allowedKbs, StringComparer.OrdinalIgnoreCase);
                if (targetIds.Count > 0)
                {
                    targetIds = targetIds.Where(id => allowedSet.Contains(id)).ToList();
                    if (targetIds.Count == 0)
                    {
                        return McpResult.Fail("无权访问指定的知识库或目标库未在授权列表中", McpErrorCodes.Forbidden);
                    }
                }
                else
                {
                    targetIds = allowedKbs.ToList();
                }
            }
            else if (targetIds.Count == 0)
            {
                var allKbs = await kbService.ListKnowledgeBasesAsync();
                targetIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (targetIds.Count == 0)
            {
                return McpResult.Fail("没有可供检索的有效知识库，请先创建或指定知识库 ID", McpErrorCodes.NoKnowledgeBase);
            }

            // 与另三个检索工具一致：topK 硬夹取到 [1,50]，并回显生效值。
            // 此前 topK=900 会返回 900 条 / 2.37MB，单次调用即可打爆模型上下文。
            (_, var effectiveTopK) = McpInputAdapters.ClampInt(nameof(topK), topK, 1, 50);

            var request = new CrossKnowledgeBaseSearchRequest(
                Query: query,
                KnowledgeBaseIds: targetIds,
                TopK: effectiveTopK,
                FailurePolicy: FailurePolicy.AllowPartial,
                UseLexicalTokenizer: useLexicalTokenizer,
                DateFrom: dateFrom,
                DateTo: dateTo,
                Category: category,
                SourceId: sourceId
            ) { AuthorizedSourceNames = GetAllowedSources(scope.ServiceProvider) };

            var response = await searchService.SearchAsync(request);

            return McpResult.OkBounded(new
            {
                success = true,
                query = query,
                requestedTopK = topK,
                effectiveTopK,
                count = response.Items.Count,
                scoreKind = response.ScoreKind.ToString(),
                elapsedMs = response.Elapsed.TotalMilliseconds,
                // 降级三值 + 通道事实 + 无结果信号：此前本工具只回 items，模型无法判断是否真的命中。
                degraded = response.Degraded,
                degradationReason = response.DegradationReason,
                indexDegraded = response.IndexDegraded,
                kbChannels = response.KbChannels,
                noMatch = response.NoMatch,
                noMatchReason = response.NoMatchReason,
                usedRecallFloor = response.UsedRecallFloor,
                successfulKbs = response.SuccessfulKnowledgeBaseIds,
                failedKbs = response.FailedKnowledgeBaseIds,
                items = response.Items.Select(item => new
                {
                    chunkId = item.ChunkId,
                    documentId = item.DocumentId,
                    sourceKey = item.SourceKey,
                    // 切片正文按 500 字截断：完整正文用 knowledge_base_drill_down 展开。
                    text = item.Text.Length <= 500 ? item.Text : item.Text[..500] + "...",
                    score = item.Score,
                    scoreKind = item.ScoreKind.ToString(),
                    channels = ChannelsOf(item.Channels),
                    documentVersion = item.DocumentVersion,
                    connectorId = item.ConnectorId,
                    docDateUtc = item.DocDateUtc,
                    docDateSource = item.DocDateSource,
                    category = item.Category,
                    sourceId = item.SourceId
                })
            });
        }
        catch (Exception ex)
        {
            return McpResult.FailException(ex);
        }
    }

    private static IReadOnlyList<string> ChannelsOf(RecallChannel channels)
    {
        var list = new List<string>();
        if (channels.HasFlag(RecallChannel.Lexical)) list.Add("lexical");
        if (channels.HasFlag(RecallChannel.Vector)) list.Add("vector");
        return list;
    }

    private static IReadOnlyList<string>? GetAllowedSources(IServiceProvider serviceProvider)
    {
        var context = serviceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
        return ApiKeyPermissionMatrix.GetEffectiveAllowedSources(context?.Items["CurrentApiKey"] as ApiKeyEntity);
    }
}
