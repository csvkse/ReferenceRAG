using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Ner;

namespace ReferenceRAG.Service.Controllers;

[ApiController]
[Route("api/ner-curation")]
public sealed class NerCurationController : ControllerBase
{
    private readonly ICurationStore _store;
    private readonly CompiledRuleCache _ruleCache;
    private readonly INerProviderRegistry _providerRegistry;
    private readonly IKnowledgeBaseStorageManager? _kbStorageManager;
    private readonly ConfigManager? _configManager;
    private readonly INerChatClientAccessor? _chatAccessor;
    private readonly IHttpClientFactory? _httpClientFactory;

    public NerCurationController(
        ICurationStore store,
        CompiledRuleCache ruleCache,
        INerProviderRegistry providerRegistry,
        IKnowledgeBaseStorageManager? kbStorageManager = null,
        ConfigManager? configManager = null,
        INerChatClientAccessor? chatAccessor = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ruleCache = ruleCache ?? throw new ArgumentNullException(nameof(ruleCache));
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _kbStorageManager = kbStorageManager;
        _configManager = configManager;
        _chatAccessor = chatAccessor;
        _httpClientFactory = httpClientFactory;
    }

    // ── 规则组管理 ──────────────────────────────────────────────────────────

    [RequireScope("index:read")]
    [HttpGet("groups")]
    public async Task<IActionResult> GetGroups(CancellationToken ct = default)
    {
        var groups = await _store.GetGroupsAsync(ct);
        var bindings = await _store.GetBindingsAsync(null, ct);
        var rules = await _store.GetRulesAsync(null, ct);
        return Ok(groups.Select(g => new
        {
            g.Id,
            g.Name,
            g.Description,
            g.Priority,
            g.IsEnabled,
            channels = g.Channels,
            g.CreatedAt,
            g.UpdatedAt,
            ruleCount = rules.Count(r => r.GroupId == g.Id),
            bindings = bindings.Where(b => b.GroupId == g.Id).ToList()
        }));
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("groups")]
    public async Task<IActionResult> UpsertGroup([FromBody] UpsertCurationGroupRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.Name))
            return BadRequest(new { error = "规则组名称不能为空" });

        var id = string.IsNullOrWhiteSpace(req.Id) ? $"grp_{Guid.NewGuid():N}"[..16] : req.Id.Trim();
        var now = DateTime.UtcNow.ToString("O");
        var channels = req.Channels is { Count: > 0 }
            ? req.Channels.Select(c => c.Trim().ToLowerInvariant()).Distinct().ToList()
            : new List<string> { CurationChannel.Graph, CurationChannel.Fts, CurationChannel.Reader, CurationChannel.Query };

        var group = new CurationRuleGroup(
            Id: id,
            Name: req.Name.Trim(),
            Description: req.Description?.Trim() ?? string.Empty,
            Priority: req.Priority,
            Channels: channels,
            TargetProviders: req.TargetProviders?.Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList() ?? new List<string>(),
            IsEnabled: req.IsEnabled,
            CreatedAt: now,
            UpdatedAt: now);

        var saved = await _store.UpsertGroupAsync(group, ct);
        _ruleCache.Invalidate();
        return Ok(saved);
    }

    [RequireScope("index:write", "Dangerous")]
    [HttpDelete("groups/{id}")]
    public async Task<IActionResult> DeleteGroup(string id, CancellationToken ct = default)
    {
        var ok = await _store.DeleteGroupAsync(id, ct);
        if (!ok) return NotFound(new { error = $"规则组不存在: {id}" });
        _ruleCache.Invalidate();
        return NoContent();
    }

    // ── 规则条目批量管理 ────────────────────────────────────────────────────

    [RequireScope("index:read")]
    [HttpGet("rules")]
    public async Task<IActionResult> GetRules([FromQuery] string? groupId = null, CancellationToken ct = default)
    {
        var rules = await _store.GetRulesAsync(groupId, ct);
        return Ok(rules);
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("rules/batch")]
    public async Task<IActionResult> UpsertRulesBatch([FromBody] BatchUpsertRulesRequest req, CancellationToken ct = default)
    {
        if (req?.Rules == null || req.Rules.Count == 0)
            return BadRequest(new { error = "rules 不能为空" });

        var now = DateTime.UtcNow.ToString("O");
        var items = new List<CurationRuleItem>(req.Rules.Count);
        foreach (var r in req.Rules)
        {
            if (string.IsNullOrWhiteSpace(r.Pattern) || string.IsNullOrWhiteSpace(r.GroupId))
                continue;
            var id = string.IsNullOrWhiteSpace(r.Id) ? $"rul_{Guid.NewGuid():N}"[..16] : r.Id.Trim();
            items.Add(new CurationRuleItem(
                Id: id,
                GroupId: r.GroupId.Trim(),
                RuleType: string.IsNullOrWhiteSpace(r.RuleType) ? CurationRuleType.Stopword : r.RuleType.Trim().ToLowerInvariant(),
                Pattern: r.Pattern.Trim(),
                CanonicalName: r.Target?.Trim(),
                EntityType: r.EntityType?.Trim(),
                Channels: r.ChannelsOverride?.Select(c => c.Trim().ToLowerInvariant()).Distinct().ToList() ?? new List<string>(),
                TargetProviders: new List<string>(),
                Salience: r.Priority,
                IsEnabled: r.IsEnabled,
                Source: "manual",
                Status: CurationRuleRuntimeStatus.Active,
                UpdatedAt: now));
        }

        int count = await _store.UpsertRulesBatchAsync(items, ct);
        _ruleCache.Invalidate();
        return Ok(new { upserted = count, items });
    }

    [RequireScope("index:write", "Dangerous")]
    [HttpPost("rules/delete-batch")]
    public async Task<IActionResult> DeleteRulesBatch([FromBody] BatchRuleIdsRequest req, CancellationToken ct = default)
    {
        if (req?.RuleIds == null || req.RuleIds.Count == 0)
            return BadRequest(new { error = "ruleIds 不能为空" });
        int count = await _store.DeleteRulesBatchAsync(req.RuleIds, ct);
        _ruleCache.Invalidate();
        return Ok(new { deleted = count });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("rules/move-group")]
    public async Task<IActionResult> MoveRulesGroup([FromBody] MoveRulesGroupRequest req, CancellationToken ct = default)
    {
        if (req?.RuleIds == null || req.RuleIds.Count == 0 || string.IsNullOrWhiteSpace(req.TargetGroupId))
            return BadRequest(new { error = "ruleIds 与 targetGroupId 不能为空" });
        int count = await _store.MoveRulesToGroupAsync(req.RuleIds, req.TargetGroupId.Trim(), ct);
        _ruleCache.Invalidate();
        return Ok(new { moved = count });
    }

    // ── 多维作用域绑定（Global / 多 KB / 多文档）────────────────────────────

    [RequireScope("index:read")]
    [HttpGet("bindings")]
    public async Task<IActionResult> GetBindings([FromQuery] string? groupId = null, CancellationToken ct = default)
    {
        var list = await _store.GetBindingsAsync(groupId, ct);
        return Ok(list);
    }

    [RequireScope("index:write", "Execute")]
    [HttpPut("groups/{id}/bindings")]
    public async Task<IActionResult> ReplaceBindings(string id, [FromBody] ReplaceGroupBindingsRequest req, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow.ToString("O");
        var list = (req?.Bindings ?? new List<BindingEntryDto>())
            .Select(b => new CurationGroupBinding(
                Id: string.IsNullOrWhiteSpace(b.Id) ? $"bnd_{Guid.NewGuid():N}"[..16] : b.Id.Trim(),
                GroupId: id,
                ScopeType: string.IsNullOrWhiteSpace(b.ScopeType) ? CurationScopeType.Global : b.ScopeType.Trim().ToLowerInvariant(),
                KbId: string.IsNullOrWhiteSpace(b.KbId) ? null : b.KbId.Trim(),
                DocumentId: string.IsNullOrWhiteSpace(b.DocumentId) ? null : b.DocumentId.Trim(),
                CreatedAt: now))
            .ToList();

        await _store.ReplaceGroupBindingsAsync(id, list, ct);
        _ruleCache.Invalidate();
        return Ok(new { groupId = id, count = list.Count, bindings = list });
    }

    // ── 渠道-后端路由绑定 ───────────────────────────────────────────────────

    [RequireScope("index:read")]
    [HttpGet("providers")]
    public async Task<IActionResult> GetProviders(CancellationToken ct = default)
    {
        var providers = _providerRegistry.GetAllProviders().Select(p => new
        {
            p.ProviderId,
            p.DisplayName,
            state = p.State.ToString(),
            p.LastError,
            p.Capabilities
        });
        var bindings = await _store.GetChannelProvidersAsync(ct);
        return Ok(new { providers, bindings });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("providers")]
    public async Task<IActionResult> UpsertChannelProvider([FromBody] UpsertChannelProviderRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.Channel) || string.IsNullOrWhiteSpace(req?.ProviderId))
            return BadRequest(new { error = "channel 与 providerId 不能为空" });

        var normChannel = req.Channel.Trim().ToLowerInvariant();
        var normKbId = string.IsNullOrWhiteSpace(req.KbId) ? null : req.KbId.Trim();
        var existing = await _store.GetChannelProvidersAsync(ct);
        var conflict = existing.FirstOrDefault(b =>
            string.Equals(b.Channel, normChannel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.KbId ?? string.Empty, normKbId ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(req.Id))
        {
            if (conflict != null)
                return Conflict(new { error = "该渠道与知识库组合的路由已存在，请点击列表中的「编辑」修改" });
        }
        else if (conflict != null && !string.Equals(conflict.Id, req.Id.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { error = "目标渠道与知识库组合已存在其他路由绑定" });
        }

        var id = string.IsNullOrWhiteSpace(req.Id)
            ? $"npb_{normChannel}_{(string.IsNullOrWhiteSpace(normKbId) ? "global" : normKbId)}"
            : req.Id.Trim();

        var saved = await _store.UpsertChannelProviderAsync(new NerChannelProviderBinding(
            Id: id,
            Channel: normChannel,
            KbId: normKbId,
            ProviderId: req.ProviderId.Trim().ToLowerInvariant(),
            FallbackProviderId: string.IsNullOrWhiteSpace(req.FallbackProviderId) ? "jieba" : req.FallbackProviderId.Trim().ToLowerInvariant(),
            ConfigJson: string.IsNullOrWhiteSpace(req.ConfigJson) ? "{}" : req.ConfigJson,
            IsEnabled: req.IsEnabled,
            UpdatedAt: DateTime.UtcNow.ToString("O")), ct);

        _ruleCache.Invalidate(normKbId);
        return Ok(saved);
    }

    [RequireScope("index:write", "Execute")]
    [HttpDelete("providers/{id}")]
    public async Task<IActionResult> DeleteChannelProvider(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { error = "路由绑定 id 不能为空" });

        var existing = await _store.GetChannelProvidersAsync(ct);
        var target = existing.FirstOrDefault(b => string.Equals(b.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target == null)
            return NotFound(new { error = $"未找到路由绑定: {id}" });

        if (string.IsNullOrWhiteSpace(target.KbId))
            return BadRequest(new { error = "全局默认路由不可删除，请直接点击「编辑」修改" });

        await _store.DeleteChannelProviderAsync(target.Id, ct);
        _ruleCache.Invalidate(target.KbId);
        return Ok(new { success = true, id = target.Id });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("providers/{providerId}/warmup")]
    public async Task<IActionResult> WarmupProvider(string providerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return BadRequest(new { error = "providerId 不能为空" });

        var provider = _providerRegistry.Resolve(providerId.Trim().ToLowerInvariant());
        var ready = await provider.WarmUpAsync(ct);
        return Ok(new
        {
            success = ready,
            providerId = provider.ProviderId,
            state = provider.State.ToString(),
            lastError = provider.LastError
        });
    }

    [RequireScope("index:read")]
    [HttpGet("providers/config")]
    public IActionResult GetProviderConfig()
    {
        var cfg = _configManager?.Load();
        var ner = cfg?.Ner ?? new NerConfig();
        var modelsRoot = cfg?.ModelsRootPath ?? "models";
        var discoveredOnnx = new List<object>();
        var nerModelsDir = Path.Combine(modelsRoot, "ner");
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(nerModelsDir))
        {
            foreach (var file in Directory.EnumerateFiles(nerModelsDir, "*.onnx", SearchOption.AllDirectories).Take(40))
            {
                var full = Path.GetFullPath(file);
                if (!seenPaths.Add(full)) continue;
                var dir = Path.GetDirectoryName(file) ?? string.Empty;
                var vocab = Path.Combine(dir, "vocab.txt");
                discoveredOnnx.Add(new
                {
                    name = Path.GetFileName(dir) + "/" + Path.GetFileName(file),
                    modelPath = file,
                    vocabPath = System.IO.File.Exists(vocab) ? vocab : null
                });
            }
        }

        return Ok(new
        {
            onnxModelName = ner.OnnxModelName,
            onnxModelPath = ner.OnnxModelPath,
            onnxVocabPath = ner.OnnxVocabPath,
            httpEndpointUrl = ner.HttpEndpointUrl,
            hasHttpApiKey = !string.IsNullOrWhiteSpace(ner.HttpApiKey),
            chatClientReady = _chatAccessor?.GetCurrentChatClient() != null,
            modelsRootPath = modelsRoot,
            discoveredOnnx
        });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("providers/config")]
    public IActionResult UpdateProviderConfig([FromBody] UpdateNerProviderConfigRequest req)
    {
        if (_configManager == null)
            return StatusCode(500, new { error = "ConfigManager 未就绪" });

        var cfg = _configManager.Load();
        cfg.Ner ??= new NerConfig();
        if (req.OnnxModelName != null) cfg.Ner.OnnxModelName = string.IsNullOrWhiteSpace(req.OnnxModelName) ? null : req.OnnxModelName.Trim();
        if (req.OnnxModelPath != null) cfg.Ner.OnnxModelPath = string.IsNullOrWhiteSpace(req.OnnxModelPath) ? null : req.OnnxModelPath.Trim();
        if (req.OnnxVocabPath != null) cfg.Ner.OnnxVocabPath = string.IsNullOrWhiteSpace(req.OnnxVocabPath) ? null : req.OnnxVocabPath.Trim();
        if (req.HttpEndpointUrl != null) cfg.Ner.HttpEndpointUrl = string.IsNullOrWhiteSpace(req.HttpEndpointUrl) ? null : req.HttpEndpointUrl.Trim();
        if (req.HttpApiKey != null) cfg.Ner.HttpApiKey = string.IsNullOrWhiteSpace(req.HttpApiKey) ? null : req.HttpApiKey.Trim();

        _configManager.Save(cfg);
        return Ok(new { saved = true, ner = cfg.Ner });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("providers/onnx/download")]
    public async Task<IActionResult> DownloadOnnxNerModel([FromBody] DownloadOnnxNerRequest? req, CancellationToken ct = default)
    {
        if (_configManager == null)
            return StatusCode(500, new { error = "ConfigManager 未就绪" });

        var cfg = _configManager.Load();
        var repoId = string.IsNullOrWhiteSpace(req?.RepoId) ? "ckiplab/bert-base-chinese-ner" : req.RepoId.Trim();
        var modelSubPath = string.IsNullOrWhiteSpace(req?.ModelFile) ? "onnx/model.onnx" : req.ModelFile.Trim();
        var vocabSubPath = string.IsNullOrWhiteSpace(req?.VocabFile) ? "vocab.txt" : req.VocabFile.Trim();

        var safeName = repoId.Replace('/', '_').Replace('\\', '_');
        var targetDir = Path.Combine(cfg.ModelsRootPath ?? "models", "ner", safeName);
        Directory.CreateDirectory(targetDir);

        var baseUrl = string.IsNullOrWhiteSpace(cfg.ModelHub?.HfEndpoint)
            ? "https://hf-mirror.com"
            : cfg.ModelHub.HfEndpoint.TrimEnd('/');

        var http = _httpClientFactory?.CreateClient() ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        if (!string.IsNullOrWhiteSpace(cfg.ModelHub?.HfToken))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", cfg.ModelHub.HfToken);

        async Task<string> DownloadFileAsync(string subPath, string localName)
        {
            var dest = Path.Combine(targetDir, localName);
            if (System.IO.File.Exists(dest) && new FileInfo(dest).Length > 0) return dest;
            var url = $"{baseUrl}/{repoId}/resolve/main/{subPath.TrimStart('/')}";
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            await resp.Content.CopyToAsync(fs, ct);
            return dest;
        }

        try
        {
            var localVocab = await DownloadFileAsync(vocabSubPath, "vocab.txt");
            var localOnnx = await DownloadFileAsync(modelSubPath, "model.onnx");

            cfg.Ner ??= new NerConfig();
            cfg.Ner.OnnxModelName = repoId;
            cfg.Ner.OnnxModelPath = localOnnx;
            cfg.Ner.OnnxVocabPath = localVocab;
            _configManager.Save(cfg);

            return Ok(new
            {
                downloaded = true,
                repoId,
                onnxModelPath = localOnnx,
                onnxVocabPath = localVocab
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = $"下载 ONNX NER 模型失败 ({repoId}): {ex.Message}" });
        }
    }

    // ── 冲突预览、实时生效、Playground 与 Benchmark ─────────────────────────

    [RequireScope("index:read")]
    [HttpPost("compile-preview")]
    public async Task<IActionResult> CompilePreview([FromBody] CompilePreviewRequest req, CancellationToken ct = default)
    {
        var compiled = await _ruleCache.GetCompiledAsync(
            req?.Channel ?? CurationChannel.Graph,
            req?.KbId,
            req?.DocumentId,
            req?.ProviderId ?? "jieba",
            ct);

        return Ok(new
        {
            compiled.Channel,
            compiled.KbId,
            compiled.DocumentId,
            compiled.ProviderId,
            compiled.Digest,
            counts = new
            {
                stopwords = compiled.Stopwords.Count,
                whitelist = compiled.Whitelist.Count,
                aliases = compiled.Aliases.Count,
                typeOverrides = compiled.TypeOverrides.Count,
                noSplits = compiled.NoSplitTerms.Count,
                noMerges = compiled.NoMergePairs.Count,
                forceSplits = compiled.ForceSplits.Count,
                affixTrims = compiled.AffixTrims.Count
            },
            diagnostics = compiled.Diagnostics
        });
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("apply/{kbId}")]
    public async Task<IActionResult> ApplyInPlace(string kbId, CancellationToken ct = default)
    {
        if (_kbStorageManager == null || !await _kbStorageManager.ExistsAsync(kbId, ct))
            return NotFound(new { error = $"知识库不存在: {kbId}" });

        _ruleCache.Invalidate(kbId);
        var rules = await _ruleCache.GetCompiledAsync(CurationChannel.Graph, kbId, null, "jieba", ct);
        await using var lease = await _kbStorageManager.AcquireLeaseAsync(kbId, StorageAccess.ReadWrite, ct);
        int affected = await lease.Store.GraphStore.ApplyCurationRulesInPlaceAsync(rules, ct);
        return Ok(new { kbId, affected, digest = rules.Digest });
    }

    [RequireScope("index:read")]
    [HttpGet("presets")]
    public IActionResult GetPresets()
    {
        return Ok(NerCorpusPresets.All);
    }

    [RequireScope("index:read")]
    [HttpPost("corpus/from-kb")]
    public async Task<IActionResult> LoadCorpusFromKb([FromBody] LoadKbCorpusRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.KbId))
            return BadRequest(new { error = "kbId 不能为空" });
        if (_kbStorageManager == null || !await _kbStorageManager.ExistsAsync(req.KbId.Trim(), ct))
            return NotFound(new { error = $"知识库不存在: {req?.KbId}" });

        await using var lease = await _kbStorageManager.AcquireLeaseAsync(req.KbId.Trim(), StorageAccess.ReadOnly, ct);
        var (docs, _) = await lease.Store.GetDocumentsAsync(page: 1, pageSize: 50, ct: ct);
        if (req.ListOnly)
        {
            return Ok(new
            {
                kbId = req.KbId.Trim(),
                documents = docs.Select(d => new { id = d.Id, title = d.Title, sourceKey = d.SourceKey }).ToList()
            });
        }

        var doc = !string.IsNullOrWhiteSpace(req.DocumentId)
            ? docs.FirstOrDefault(d => string.Equals(d.Id, req.DocumentId.Trim(), StringComparison.OrdinalIgnoreCase))
            : docs.FirstOrDefault();

        if (doc == null)
            return NotFound(new { error = "该知识库中暂无已索引文档（请先构建知识库索引）" });

        int maxChars = Math.Clamp(req.MaxChars <= 0 ? 20000 : req.MaxChars, 500, 200000);
        var sb = new System.Text.StringBuilder(Math.Min(maxChars, 16384));
        int page = 1;
        while (sb.Length < maxChars)
        {
            var (chunks, total) = await lease.Store.GetChunksAsync(documentId: doc.Id, page: page++, pageSize: 100, ct: ct);
            if (chunks.Count == 0) break;
            foreach (var ch in chunks)
            {
                if (sb.Length >= maxChars) break;
                if (sb.Length > 0) sb.Append('\n');
                int take = Math.Min(ch.Text.Length, maxChars - sb.Length);
                sb.Append(ch.Text, 0, take);
            }
            if ((page - 1) * 100 >= total) break;
        }

        var text = sb.ToString();
        return Ok(new
        {
            kbId = req.KbId.Trim(),
            documentId = doc.Id,
            title = doc.Title,
            sourceKey = doc.SourceKey,
            charCount = text.Length,
            text
        });
    }

    [RequireScope("index:read")]
    [HttpPost("playground")]
    public async Task<IActionResult> RunPlayground([FromBody] NerPlaygroundRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.Text))
            return BadRequest(new { error = "text 不能为空" });
        if (req.Text.Length > 30000)
            return BadRequest(new { error = "Playground 单次文本限制 30,000 字符" });

        var channel = string.IsNullOrWhiteSpace(req.Channel) ? CurationChannel.Graph : req.Channel.Trim().ToLowerInvariant();
        var providerIds = req.ProviderIds is { Count: > 0 }
            ? req.ProviderIds.Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList()
            : new List<string> { "jieba" };

        var results = new List<object>(providerIds.Count);
        foreach (var pid in providerIds)
        {
            var provider = _providerRegistry.Resolve(pid);
            var rules = await _ruleCache.GetCompiledAsync(channel, req.KbId, req.DocumentId, pid, ct);
            int step = Math.Max(1, provider.Capabilities.MaxCharsPerChunk - provider.Capabilities.OverlapChars);
            int windowCount = Math.Max(1, (int)Math.Ceiling((double)req.Text.Length / step));
            var sw = Stopwatch.StartNew();
            IReadOnlyList<NerSpanResult> spans;
            string? error = null;
            try
            {
                spans = await provider.ExtractAsync(new NerExtractRequest(req.Text, channel, req.KbId, req.DocumentId, rules), ct);
            }
            catch (Exception ex)
            {
                spans = Array.Empty<NerSpanResult>();
                error = ex.Message;
            }
            sw.Stop();

            var aggregated = spans
                .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    name = g.First().Name,
                    type = g.GroupBy(x => x.Type).OrderByDescending(t => t.Count()).First().Key,
                    count = g.Count(),
                    confidence = Math.Round(g.Average(x => x.Confidence), 2)
                })
                .OrderByDescending(x => x.count)
                .ThenBy(x => x.name, StringComparer.Ordinal)
                .Take(120)
                .ToList();

            bool degraded = provider.State == NerProviderLifecycleState.Degraded ||
                            (provider.State != NerProviderLifecycleState.Ready && error == null) ||
                            !string.IsNullOrWhiteSpace(provider.LastError);
            results.Add(new
            {
                providerId = pid,
                provider.DisplayName,
                state = degraded && provider.State == NerProviderLifecycleState.Ready ? "Degraded" : provider.State.ToString(),
                degraded,
                degradedReason = degraded ? (provider.LastError ?? "已熔断降级至 Jieba") : null,
                elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                windowCount,
                entityCount = spans.Count,
                uniqueCount = spans.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                error,
                aggregatedEntities = aggregated,
                spans = spans.Take(200).ToList(),
                activeDiagnosticsCount = rules.Diagnostics.Count(d => d.EffectiveStatus == CurationRuleRuntimeStatus.Active)
            });
        }

        return Ok(new { channel, charCount = req.Text.Length, results });
    }

    [RequireScope("search:benchmark", "Execute")]
    [HttpPost("benchmark")]
    public async Task<IActionResult> RunBenchmark([FromBody] NerBenchmarkRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.Text))
            return BadRequest(new { error = "text 不能为空" });
        if (req.Text.Length > 200000)
            return BadRequest(new { error = "Benchmark 单次文本限制 200,000 字符" });

        var channel = string.IsNullOrWhiteSpace(req.Channel) ? CurationChannel.Graph : req.Channel.Trim().ToLowerInvariant();
        var providerIds = req.ProviderIds is { Count: > 0 }
            ? req.ProviderIds.Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList()
            : new List<string> { "jieba", "onnx", "cascade" };

        var gtList = (req.GroundTruth ?? new List<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .ToList();

        // Baseline: jieba (当未提供 GroundTruth 时用于估算 Recall vs Baseline；若触发 20K 采样则对齐同长度基线)
        int llmCap = Math.Clamp(req.MaxCharsForLlm <= 0 ? 20000 : req.MaxCharsForLlm, 2000, 50000);
        HashSet<string>? baselineSet = null;
        HashSet<string>? sampledBaselineSet = null;
        if (gtList.Count == 0)
        {
            var baselineProvider = _providerRegistry.Resolve("jieba");
            var baselineRules = await _ruleCache.GetCompiledAsync(channel, req.KbId, req.DocumentId, "jieba", ct);
            var baselineSpans = await baselineProvider.ExtractAsync(
                new NerExtractRequest(req.Text, channel, req.KbId, req.DocumentId, baselineRules), ct);
            baselineSet = baselineSpans.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (req.Text.Length > llmCap && providerIds.Any(p => p is "llm" or "cascade"))
            {
                var sampledSpans = await baselineProvider.ExtractAsync(
                    new NerExtractRequest(req.Text[..llmCap], channel, req.KbId, req.DocumentId, baselineRules), ct);
                sampledBaselineSet = sampledSpans.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        var metrics = new List<object>(providerIds.Count);
        foreach (var pid in providerIds)
        {
            var provider = _providerRegistry.Resolve(pid);
            var rules = await _ruleCache.GetCompiledAsync(channel, req.KbId, req.DocumentId, pid, ct);
            bool isLlmLike = pid is "llm" or "cascade";
            bool sampledForLlm = isLlmLike && req.Text.Length > llmCap;
            string evalText = sampledForLlm ? req.Text[..llmCap] : req.Text;

            int step = Math.Max(1, provider.Capabilities.MaxCharsPerChunk - provider.Capabilities.OverlapChars);
            int windowCount = Math.Max(1, (int)Math.Ceiling((double)evalText.Length / step));

            var sw = Stopwatch.StartNew();
            IReadOnlyList<NerSpanResult> spans;
            string? error = null;
            try
            {
                spans = await provider.ExtractAsync(new NerExtractRequest(evalText, channel, req.KbId, req.DocumentId, rules), ct);
            }
            catch (Exception ex)
            {
                spans = Array.Empty<NerSpanResult>();
                error = ex.Message;
            }
            sw.Stop();

            var predSet = spans.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            double? precision = null, recall = null, f1 = null, recallVsBaseline = null;
            double? strictPrecision = null, strictRecall = null, strictF1 = null, partialOverlapRate = null;
            IReadOnlyList<string> missed = Array.Empty<string>();
            IReadOnlyList<string> spurious = Array.Empty<string>();
            IReadOnlyList<string> typeMismatches = Array.Empty<string>();

            if (gtList.Count > 0)
            {
                var report = SpanFourModeEvaluationStrategy.Instance.Evaluate(spans, gtList);
                precision = report.Precision;
                recall = report.Recall;
                f1 = report.F1;
                strictPrecision = report.StrictPrecision;
                strictRecall = report.StrictRecall;
                strictF1 = report.StrictF1;
                partialOverlapRate = report.PartialOverlapRate;
                missed = report.Missed;
                spurious = report.Spurious;
                typeMismatches = report.TypeMismatches;
            }
            else
            {
                var activeBaseline = sampledForLlm && sampledBaselineSet is { Count: > 0 } ? sampledBaselineSet : baselineSet;
                if (activeBaseline is { Count: > 0 })
                {
                    int overlap = predSet.Count(p => activeBaseline.Contains(p));
                    recallVsBaseline = (double)overlap / activeBaseline.Count;
                }
            }

            bool degraded = provider.State == NerProviderLifecycleState.Degraded ||
                            (provider.State != NerProviderLifecycleState.Ready && error == null) ||
                            !string.IsNullOrWhiteSpace(provider.LastError);
            double sec = Math.Max(0.0001, sw.Elapsed.TotalSeconds);
            metrics.Add(new
            {
                providerId = pid,
                provider.DisplayName,
                state = degraded && provider.State == NerProviderLifecycleState.Ready ? "Degraded" : provider.State.ToString(),
                degraded,
                degradedReason = degraded ? (provider.LastError ?? "已熔断降级至 Jieba") : null,
                elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                charsPerSec = Math.Round(evalText.Length / sec, 0),
                evaluatedChars = evalText.Length,
                sampledForLlm,
                windowCount,
                uniqueEntities = predSet.Count,
                totalSpans = spans.Count,
                precision,
                recall,
                f1,
                strictPrecision,
                strictRecall,
                strictF1,
                partialOverlapRate,
                recallVsBaseline,
                missed,
                spurious,
                typeMismatches,
                error
            });
        }

        return Ok(new
        {
            channel,
            charCount = req.Text.Length,
            hasGroundTruth = gtList.Count > 0,
            metrics
        });
    }
}

public sealed record UpsertCurationGroupRequest(
    string? Id,
    string Name,
    string? Description,
    int Priority = 100,
    bool IsEnabled = true,
    List<string>? Channels = null,
    List<string>? TargetProviders = null);

public sealed record RuleEntryDto(
    string? Id,
    string GroupId,
    string RuleType,
    string Pattern,
    string? Target = null,
    string? EntityType = null,
    int Priority = 100,
    bool IsEnabled = true,
    List<string>? ChannelsOverride = null,
    string? Note = null);

public sealed record BatchUpsertRulesRequest(List<RuleEntryDto> Rules);
public sealed record BatchRuleIdsRequest(List<string> RuleIds);
public sealed record MoveRulesGroupRequest(List<string> RuleIds, string TargetGroupId);
public sealed record BindingEntryDto(string? Id, string ScopeType, string? KbId = null, string? DocumentId = null);
public sealed record ReplaceGroupBindingsRequest(List<BindingEntryDto> Bindings);

public sealed record UpsertChannelProviderRequest(
    string? Id,
    string Channel,
    string? KbId,
    string ProviderId,
    string? FallbackProviderId = "jieba",
    string? ConfigJson = "{}",
    bool IsEnabled = true);

public sealed record CompilePreviewRequest(
    string? Channel = CurationChannel.Graph,
    string? KbId = null,
    string? DocumentId = null,
    string? ProviderId = "jieba");

public sealed record NerPlaygroundRequest(
    string Text,
    string? Channel = CurationChannel.Graph,
    string? KbId = null,
    string? DocumentId = null,
    List<string>? ProviderIds = null);

public sealed record NerBenchmarkRequest(
    string Text,
    string? Channel = CurationChannel.Graph,
    string? KbId = null,
    string? DocumentId = null,
    List<string>? ProviderIds = null,
    List<string>? GroundTruth = null,
    int MaxCharsForLlm = 20000);

public sealed record LoadKbCorpusRequest(
    string KbId,
    string? DocumentId = null,
    int MaxChars = 20000,
    bool ListOnly = false);

public sealed record UpdateNerProviderConfigRequest(
    string? OnnxModelName = null,
    string? OnnxModelPath = null,
    string? OnnxVocabPath = null,
    string? HttpEndpointUrl = null,
    string? HttpApiKey = null);

public sealed record DownloadOnnxNerRequest(
    string? RepoId = null,
    string? ModelFile = null,
    string? VocabFile = null);
