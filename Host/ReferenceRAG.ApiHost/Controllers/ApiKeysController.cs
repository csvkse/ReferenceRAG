using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.McpTools;

namespace ReferenceRAG.ApiHost.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequireScope("system:apikeys", "Dangerous")]
public sealed class ApiKeysController : ControllerBase
{
    private readonly IApiKeyStore _apiKeyStore;
    private readonly ConfigManager _configManager;
    private readonly ILogger<ApiKeysController> _logger;
    private readonly ISourceCatalog? _sourceCatalog;
    private readonly IKnowledgeBaseService? _kbService;

    public ApiKeysController(
        IApiKeyStore apiKeyStore,
        ConfigManager configManager,
        ILogger<ApiKeysController> logger,
        ISourceCatalog? sourceCatalog = null,
        IKnowledgeBaseService? kbService = null)
    {
        _apiKeyStore = apiKeyStore;
        _configManager = configManager;
        _logger = logger;
        _sourceCatalog = sourceCatalog;
        _kbService = kbService;
    }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        try
        {
            var keys = await _apiKeyStore.GetAllAsync();
            return Ok(keys.OrderByDescending(k => k.CreatedAt).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取 API Key 列表失败");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"获取列表失败: {ex.Message}" });
        }
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateApiKeyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Name))
        {
            return BadRequest(new { error = "密钥友好名称不能为空" });
        }

        try
        {
            var (entity, rawKey) = await _apiKeyStore.CreateAsync(
                name: request.Name,
                allowApi: request.AllowApi,
                allowMcp: request.AllowMcp,
                allowedScopes: request.AllowedScopes ?? "[\"*\"]",
                allowedMcpTools: request.AllowedMcpTools ?? "[\"*\"]",
                sourceScopeMode: request.SourceScopeMode ?? "all",
                allowedKnowledgeBaseIds: request.AllowedKnowledgeBaseIds ?? "[]",
                allowedSources: request.AllowedSources ?? "[]",
                expiresAt: request.ExpiresAt
            );

            _logger.LogInformation("已创建新 API Key: {Name} ({Prefix}...) [ID: {Id}]", entity.Name, entity.KeyPrefix, entity.Id);
            return Ok(new CreateApiKeyResponse(true, rawKey, entity, "API Key 创建成功，请妥善保存明文密钥，该密钥仅显示一次！"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建 API Key 失败");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"创建密钥失败: {ex.Message}" });
        }
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] UpdateApiKeyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Name))
        {
            return BadRequest(new { error = "密钥友好名称不能为空" });
        }

        try
        {
            var success = await _apiKeyStore.UpdateAsync(
                id: id,
                name: request.Name,
                allowApi: request.AllowApi,
                allowMcp: request.AllowMcp,
                allowedScopes: request.AllowedScopes ?? "[\"*\"]",
                allowedMcpTools: request.AllowedMcpTools ?? "[\"*\"]",
                sourceScopeMode: request.SourceScopeMode ?? "all",
                allowedKnowledgeBaseIds: request.AllowedKnowledgeBaseIds ?? "[]",
                allowedSources: request.AllowedSources ?? "[]",
                expiresAt: request.ExpiresAt
            );

            if (!success)
            {
                return NotFound(new { error = "未找到指定的 API Key" });
            }

            var updated = await _apiKeyStore.GetByIdAsync(id);
            return Ok(new { success = true, entity = updated, message = "权限与配置已更新" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新 API Key 失败: {Id}", id);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"更新失败: {ex.Message}" });
        }
    }

    [HttpPatch("{id}/toggle")]
    public async Task<IActionResult> Toggle(string id, [FromBody] ToggleApiKeyRequest request)
    {
        try
        {
            var success = await _apiKeyStore.ToggleAsync(id, request.IsEnabled);
            if (!success)
            {
                return NotFound(new { error = "未找到指定的 API Key" });
            }

            return Ok(new { success = true, id, isEnabled = request.IsEnabled, message = request.IsEnabled ? "密钥已启用" : "密钥已停用" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换 API Key 状态失败: {Id}", id);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"操作失败: {ex.Message}" });
        }
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        try
        {
            var success = await _apiKeyStore.DeleteAsync(id);
            if (!success)
            {
                return NotFound(new { error = "未找到指定的 API Key" });
            }

            _logger.LogInformation("已彻底吊销删除 API Key [ID: {Id}]", id);
            return Ok(new { success = true, id, message = "API Key 已被彻底删除" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除 API Key 失败: {Id}", id);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"删除失败: {ex.Message}" });
        }
    }

    [HttpGet("meta-catalog")]
    public async Task<IActionResult> GetMetaCatalog(CancellationToken ct = default)
    {
        try
        {
            var config = _configManager.Load();
            var availableSources = _sourceCatalog != null
                ? (await _sourceCatalog.ListAsync(ct))
                    .Select(s => new
                    {
                        name = s.Name,
                        path = s.Path,
                        enabled = s.Enabled,
                        origin = s.Origin,
                        knowledgeBaseId = s.KnowledgeBaseId
                    })
                    .Cast<object>()
                    .ToList()
                : config.Sources
                    .Select(s => new
                    {
                        name = s.Name,
                        path = s.Path,
                        enabled = s.Enabled,
                        origin = "config",
                        knowledgeBaseId = (string?)null
                    })
                    .Cast<object>()
                    .ToList();

            var knowledgeBases = _kbService != null
                ? (await _kbService.ListKnowledgeBasesAsync(ct))
                    .Select(kb => new
                    {
                        id = kb.Id,
                        name = kb.Name,
                        description = kb.Description,
                        enabled = kb.Enabled,
                        effectiveRevision = kb.EffectiveConfigRevision,
                        embeddingSpecId = kb.EmbeddingSpecId,
                        chunkingSpecId = kb.ChunkingSpecId,
                        mode = kb.Mode.ToString()
                    })
                    .Cast<object>()
                    .ToList()
                : new List<object>();

            var categories = McpCatalogRegistry.GetCatalog();

            // 兼容字段 + 丰富 REST 动作级目录摘要
            var modules = categories.Select(c => new
            {
                key = c.ModuleCode,
                label = c.Name,
                description = c.Description,
                supportsApi = c.SupportsApi,
                supportsMcp = c.SupportsMcp,
                toolCount = c.Tools.Count,
                restActions = c.RestActions ?? new List<RestActionCatalogItem>()
            }).ToList();

            var restActions = categories
                .Where(c => c.RestActions != null)
                .SelectMany(c => c.RestActions!.Select(a => new
                {
                    scope = a.Scope,
                    name = a.Name,
                    description = a.Description,
                    riskLevel = a.RiskLevel,
                    routeHint = a.RouteHint,
                    module = c.ModuleCode
                }))
                .ToList();

            var mcpTools = categories.SelectMany(c => c.Tools).Select(t => new
            {
                name = t.Name,
                description = t.Description,
                riskLevel = t.RiskLevel,
                module = t.ModuleCode,
                requiredScope = t.RequiredScope ?? $"{t.ModuleCode}:read"
            }).ToList();

            return Ok(new
            {
                categories,
                modules,
                restActions,
                mcpTools,
                sources = availableSources,
                knowledgeBases,
                catalogDigest = McpCatalogRegistry.ComputeCatalogDigest(),
                serverVersion = typeof(ApiKeysController).Assembly.GetName().Version?.ToString() ?? "1.0.0"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取权限元数据目录失败");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"获取权限元数据失败: {ex.Message}" });
        }
    }
}

public sealed record CreateApiKeyRequest(
    string Name,
    bool AllowApi = true,
    bool AllowMcp = true,
    string? AllowedScopes = "[\"*\"]",
    string? AllowedMcpTools = "[\"*\"]",
    string? SourceScopeMode = "all",
    string? AllowedKnowledgeBaseIds = "[]",
    string? AllowedSources = "[]",
    DateTime? ExpiresAt = null
);

public sealed record CreateApiKeyResponse(
    bool Success,
    string RawKey,
    ApiKeyEntity Entity,
    string Message
);

public sealed record UpdateApiKeyRequest(
    string Name,
    bool AllowApi,
    bool AllowMcp,
    string? AllowedScopes,
    string? AllowedMcpTools,
    string? SourceScopeMode,
    string? AllowedKnowledgeBaseIds,
    string? AllowedSources,
    DateTime? ExpiresAt = null
);

public sealed record ToggleApiKeyRequest(
    bool IsEnabled
);
