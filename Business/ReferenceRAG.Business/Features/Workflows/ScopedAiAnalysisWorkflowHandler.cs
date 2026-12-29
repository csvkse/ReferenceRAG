using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.Annotations;
using ReferenceRAG.Core.Features.Rules;
using ReferenceRAG.Core.Features.Workflows;
using ReferenceRAG.Core.Tracing;
using ReferenceRAG.Core.Tracing.Persistence;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed class ScopedAiAnalysisPayload
{
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public List<string>? DocumentIds { get; set; }
    public string? PathPrefix { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public int? FromChapter { get; set; }
    public int? ToChapter { get; set; }
    public int? Volume { get; set; }
    public string? FilterQuery { get; set; }
    public string Goal { get; set; } = "按顺序提取核心事实与脉络";
    public int MaxUnits { get; set; } = 15;
    public bool SaveToAnnotations { get; set; }
    public bool? UseLlm { get; set; }
    public string? LlmEndpoint { get; set; }
    public string? LlmModel { get; set; }
    public string? ReduceModel { get; set; }
    public string? LlmApiKey { get; set; }
}

internal sealed record AiGatewayRuntimeConfig(string Endpoint, string ApiKey, string MapModel, string ReduceModel, bool Enabled);

/// <summary>
/// 通用范围限定 AI 分层分析工作流处理器（Stage 0 BM25 零Token预筛选 → Map 证据提取/LLM精炼 → Reduce 有序汇总）。
/// 支持无缝接入 LWT AI Gateway（OpenAI 兼容 /v1/chat/completions），带 429/5xx 指数退避重试与真实 Token 账单统计。
/// </summary>
public sealed class ScopedAiAnalysisWorkflowHandler : IWorkflowHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    private readonly IServiceProvider _sp;

    public string WorkflowType => "ai_scoped_analysis";

    public ScopedAiAnalysisWorkflowHandler(IServiceProvider sp)
    {
        _sp = sp;
    }

    private static AiGatewayRuntimeConfig ResolveLlmConfig(ScopedAiAnalysisPayload payload)
    {
        if (payload.UseLlm == false)
            return new AiGatewayRuntimeConfig(string.Empty, string.Empty, string.Empty, string.Empty, false);

        string? fileEndpoint = null, fileKey = null, fileModel = null, fileReduceModel = null;
        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "data", "system", "ai_gateway.json");
            if (!File.Exists(cfgPath))
                cfgPath = Path.Combine(Directory.GetCurrentDirectory(), "data", "system", "ai_gateway.json");
            if (File.Exists(cfgPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                var r = doc.RootElement;
                if (r.TryGetProperty("endpoint", out var ep)) fileEndpoint = ep.GetString();
                if (r.TryGetProperty("apiKey", out var ak)) fileKey = ak.GetString();
                if (r.TryGetProperty("model", out var m)) fileModel = m.GetString();
                if (r.TryGetProperty("reduceModel", out var rm)) fileReduceModel = rm.GetString();
            }
        }
        catch { /* fallback to env */ }

        var endpoint = (payload.LlmEndpoint
                        ?? Environment.GetEnvironmentVariable("LWT_AI_GATEWAY_URL")
                        ?? fileEndpoint
                        ?? "http://127.0.0.1:18096").TrimEnd('/');
        var apiKey = payload.LlmApiKey
                     ?? Environment.GetEnvironmentVariable("LWT_AI_GATEWAY_API_KEY")
                     ?? fileKey
                     ?? string.Empty;
        var mapModel = payload.LlmModel
                       ?? Environment.GetEnvironmentVariable("LWT_AI_GATEWAY_MODEL")
                       ?? fileModel
                       ?? "stable-code-latest";
        var reduceModel = payload.ReduceModel
                          ?? fileReduceModel
                          ?? mapModel;

        var enabled = !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(apiKey);
        return new AiGatewayRuntimeConfig(endpoint, apiKey, mapModel, reduceModel, enabled);
    }

    private static async Task<(bool Ok, string Content, long Tokens, string? Error)> CallChatCompletionAsync(
        AiGatewayRuntimeConfig cfg,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        CancellationToken ct)
    {
        var url = cfg.Endpoint.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? cfg.Endpoint
            : $"{cfg.Endpoint}/v1/chat/completions";

        var bodyJson = JsonSerializer.Serialize(new
        {
            model,
            temperature = 0.2,
            max_tokens = maxTokens,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        }, JsonOpts);

        int[] backoffsMs = { 600, 1800, 3600 };
        string? lastErr = null;

        for (int attempt = 0; attempt <= backoffsMs.Length; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);

                using var resp = await SharedHttp.SendAsync(req, ct);
                var respText = await resp.Content.ReadAsStringAsync(ct);

                if ((resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500) && attempt < backoffsMs.Length)
                {
                    lastErr = $"HTTP {(int)resp.StatusCode}";
                    await Task.Delay(backoffsMs[attempt], ct);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                    return (false, string.Empty, 0, $"HTTP {(int)resp.StatusCode}: {(respText.Length > 200 ? respText[..200] : respText)}");

                using var doc = JsonDocument.Parse(respText);
                var root = doc.RootElement;
                var content = string.Empty;
                if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                {
                    var first = choices[0];
                    if (first.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c))
                        content = c.GetString() ?? string.Empty;
                }

                long tokens = 0;
                if (root.TryGetProperty("usage", out var usage))
                {
                    if (usage.TryGetProperty("total_tokens", out var tt) && tt.TryGetInt64(out var tVal))
                        tokens = tVal;
                    else
                    {
                        long pt = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt64(out var pv) ? pv : 0;
                        long ctTok = usage.TryGetProperty("completion_tokens", out var cp) && cp.TryGetInt64(out var cv) ? cv : 0;
                        tokens = pt + ctTok;
                    }
                }
                if (tokens <= 0)
                    tokens = Math.Max(1, (userPrompt.Length + content.Length) / 3);

                return (true, content.Trim(), tokens, null);
            }
            catch (Exception ex) when (attempt < backoffsMs.Length && !ct.IsCancellationRequested)
            {
                lastErr = ex.Message;
                await Task.Delay(backoffsMs[attempt], ct);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, 0, ex.Message);
            }
        }

        return (false, string.Empty, 0, lastErr ?? "unknown_llm_error");
    }

    public async Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ScopedAiAnalysisPayload>(run.PayloadJson, JsonOpts)
                      ?? new ScopedAiAnalysisPayload();
        var llmCfg = ResolveLlmConfig(payload);

        using var scope = _sp.CreateScope();
        var modeTag = llmCfg.Enabled ? $"llm:{llmCfg.MapModel}" : "extractive";

        // 优先路径：当指定了具体文档 + 章节范围或行范围时，直接顺序扫描 kb.db 中已有切片（零重切分、零全局 BM25 TopK 截断）
        if (!string.IsNullOrWhiteSpace(payload.KnowledgeBaseId)
            && payload.DocumentIds is { Count: > 0 }
            && (payload.FromChapter.HasValue || payload.ToChapter.HasValue || payload.StartLine.HasValue || payload.EndLine.HasValue))
        {
            var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();
            return await PlanFromExistingChunksAsync(run, payload, kbSvc, modeTag, ct);
        }

        var search = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseSearchService>();

        var query = string.IsNullOrWhiteSpace(payload.FilterQuery) ? payload.Goal : payload.FilterQuery;
        var req = new KnowledgeBaseSearchRequest(
            Query: query,
            KnowledgeBaseIds: string.IsNullOrWhiteSpace(payload.KnowledgeBaseId) ? null : new[] { payload.KnowledgeBaseId },
            Mode: "lexical",
            TopK: Math.Clamp(payload.MaxUnits, 1, 50),
            PathPrefix: payload.PathPrefix,
            DocumentIds: payload.DocumentIds
        );

        var resp = await search.SearchAsync(req, ct);
        var hits = resp.Hits
            .Where(h => (!payload.StartLine.HasValue || h.EndLine >= payload.StartLine.Value)
                     && (!payload.EndLine.HasValue || h.StartLine <= payload.EndLine.Value))
            .Where(h =>
            {
                if (!payload.FromChapter.HasValue && !payload.ToChapter.HasValue) return true;
                var ch = ChapterRangeScopeAdapter.TryExtractChapterNumber(h.HeadingPath)
                         ?? ChapterRangeScopeAdapter.TryExtractChapterNumber(h.Excerpt);
                if (!ch.HasValue) return false;
                if (payload.FromChapter.HasValue && ch.Value < payload.FromChapter.Value) return false;
                if (payload.ToChapter.HasValue && ch.Value > payload.ToChapter.Value) return false;
                return true;
            })
            .OrderBy(h => h.SourceKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.StartLine)
            .ToList();

        var steps = new List<WorkflowStepRecord>(hits.Count);

        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            var inputObj = new
            {
                h.KnowledgeBaseId,
                h.DocumentId,
                h.SourceKey,
                h.StartLine,
                h.EndLine,
                h.HeadingPath,
                Excerpt = h.Excerpt.Length > 1200 ? h.Excerpt[..1200] : h.Excerpt,
                payload.Goal
            };
            var inputJson = JsonSerializer.Serialize(inputObj, JsonOpts);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{WorkflowType}:{modeTag}:{inputJson}")))[..24].ToLowerInvariant();

            steps.Add(new WorkflowStepRecord
            {
                RunId = run.RunId,
                StepIndex = i,
                Stage = "map",
                UnitLabel = $"{h.SourceKey}:{h.StartLine}-{h.EndLine}",
                ContentHash = hash,
                InputJson = inputJson
            });
        }

        return steps;
    }

    private async Task<IReadOnlyList<WorkflowStepRecord>> PlanFromExistingChunksAsync(
        WorkflowRunRecord run,
        ScopedAiAnalysisPayload payload,
        IKnowledgeBaseService kbSvc,
        string modeTag,
        CancellationToken ct)
    {
        var steps = new List<WorkflowStepRecord>();
        var targetVol = payload.Volume ?? 1;
        var fromCh = payload.FromChapter ?? 1;
        var toCh = payload.ToChapter ?? int.MaxValue;
        var useChapterRange = payload.FromChapter.HasValue || payload.ToChapter.HasValue;
        var filterTerm = payload.FilterQuery?.Trim();

        var chapterBuckets = new Dictionary<int, (string Title, string SourceKey, int StartLine, int EndLine, StringBuilder Text, int FilterHits)>();
        int? nextStartLine = null;
        int? nextChapter = null;

        foreach (var docId in payload.DocumentIds!)
        {
            int page = 1;
            int currentVol = 1;
            int currentCh = 0;
            int maxChInVol = 0;
            string currentTitle = string.Empty;

            while (true)
            {
                var (chunks, total) = await kbSvc.GetChunksAsync(payload.KnowledgeBaseId, docId, page, 200, null, true, ct);
                if (chunks.Count == 0) break;

                bool passedRange = false;
                foreach (var c in chunks)
                {
                    var headingInfo = ChapterRangeScopeAdapter.TryExtractLineStartChapter(c.HeadingPath)
                                      ?? ChapterRangeScopeAdapter.TryExtractLineStartChapter(c.Text);
                    if (headingInfo.HasValue)
                    {
                        var (chNum, titleLine) = headingInfo.Value;
                        if (maxChInVol >= 20 && chNum <= 5)
                        {
                            currentVol++;
                            maxChInVol = 0;
                        }
                        currentCh = chNum;
                        if (currentCh > maxChInVol) maxChInVol = currentCh;
                        currentTitle = titleLine;
                    }

                    if (useChapterRange)
                    {
                        if (currentVol > targetVol || (currentVol == targetVol && currentCh > toCh && maxChInVol > toCh))
                        {
                            passedRange = true;
                            break;
                        }
                        if (currentVol != targetVol || currentCh < fromCh || currentCh > toCh) continue;
                    }
                    else
                    {
                        if (payload.StartLine.HasValue && c.EndLine < payload.StartLine.Value) continue;
                        if (payload.EndLine.HasValue && c.StartLine > payload.EndLine.Value) { passedRange = true; break; }
                    }

                    // 无论按章节还是按行号，只要识别到章节号就按章合并（1章1单元），避免单章多切片截断
                    int bucketKey = currentCh > 0 ? (currentVol * 100_000 + currentCh) : c.Ordinal;
                    int termHits = 0;
                    if (!string.IsNullOrEmpty(filterTerm))
                    {
                        int idx = 0;
                        while ((idx = c.Text.IndexOf(filterTerm, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                        {
                            termHits++;
                            idx += filterTerm.Length;
                        }
                    }

                    if (!chapterBuckets.TryGetValue(bucketKey, out var b))
                    {
                        var sb = new StringBuilder();
                        sb.Append(c.Text.Length > 1600 ? c.Text[..1600] : c.Text);
                        chapterBuckets[bucketKey] = (
                            string.IsNullOrWhiteSpace(currentTitle) ? $"第{currentCh}章" : currentTitle,
                            c.DocumentSourceKey ?? docId,
                            c.StartLine,
                            c.EndLine,
                            sb,
                            termHits);
                    }
                    else
                    {
                        if (b.Text.Length < 1800)
                        {
                            var remain = 1800 - b.Text.Length;
                            b.Text.Append('\n').Append(c.Text.Length > remain ? c.Text[..remain] : c.Text);
                        }
                        chapterBuckets[bucketKey] = (b.Title, b.SourceKey, Math.Min(b.StartLine, c.StartLine), Math.Max(b.EndLine, c.EndLine), b.Text, b.FilterHits + termHits);
                    }
                }

                if (passedRange || page * 200 >= total) break;
                page++;
            }

            var orderedBuckets = chapterBuckets.OrderBy(k => k.Key).ToList();
            var limit = Math.Clamp(payload.MaxUnits, 1, 50);
            if (orderedBuckets.Count > limit)
            {
                var nextItem = orderedBuckets[limit];
                nextStartLine = nextItem.Value.StartLine;
                nextChapter = nextItem.Key % 100_000;
            }

            foreach (var kv in orderedBuckets.Take(limit))
            {
                var b = kv.Value;
                var chNum = kv.Key >= 100_000 ? kv.Key % 100_000 : kv.Key;
                var inputObj = new
                {
                    payload.KnowledgeBaseId,
                    DocumentId = docId,
                    b.SourceKey,
                    b.StartLine,
                    b.EndLine,
                    ChapterNumber = chNum,
                    ChapterTitle = b.Title,
                    FilterQueryHits = b.FilterHits,
                    NextStartLine = nextStartLine,
                    NextChapter = nextChapter,
                    Excerpt = b.Text.ToString(),
                    payload.Goal
                };
                var inputJson = JsonSerializer.Serialize(inputObj, JsonOpts);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{WorkflowType}:{modeTag}:{inputJson}")))[..24].ToLowerInvariant();
                steps.Add(new WorkflowStepRecord
                {
                    RunId = run.RunId,
                    StepIndex = steps.Count,
                    Stage = "map",
                    UnitLabel = $"{b.Title} (L{b.StartLine}-L{b.EndLine}, 命中:{b.FilterHits})",
                    ContentHash = hash,
                    InputJson = inputJson
                });
            }
            chapterBuckets.Clear();
        }

        return steps;
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ScopedAiAnalysisPayload>(run.PayloadJson, JsonOpts)
                      ?? new ScopedAiAnalysisPayload();
        var llmCfg = ResolveLlmConfig(payload);

        using var doc = JsonDocument.Parse(step.InputJson);
        var root = doc.RootElement;
        var sourceKey = root.TryGetProperty("sourceKey", out var sk) ? sk.GetString() : step.UnitLabel;
        var startLine = root.TryGetProperty("startLine", out var sl) ? sl.GetInt32() : 0;
        var endLine = root.TryGetProperty("endLine", out var el) ? el.GetInt32() : 0;
        var excerpt = root.TryGetProperty("excerpt", out var ex) ? ex.GetString() ?? string.Empty : string.Empty;
        var goal = root.TryGetProperty("goal", out var g) ? g.GetString() ?? payload.Goal : payload.Goal;

        var cleaned = excerpt.Replace("\r", " ").Replace("\n", " ").Trim();
        var summary = cleaned.Length > 180 ? cleaned[..180] + "..." : cleaned;
        long usedTokens = Math.Max(1, cleaned.Length / 3);
        bool llmUsed = false;
        string? llmError = null;

        if (llmCfg.Enabled)
        {
            var ruleReg = _sp.GetService<IDynamicRuleRegistry>();
            var dynMapPrompt = ruleReg?.GetSnapshot("prompt.templates", payload.KnowledgeBaseId)
                .FirstOrDefault(r => r.RuleId == "map_system" && r.Enabled)?.Payload;
            var sysPrompt = !string.IsNullOrWhiteSpace(dynMapPrompt)
                ? dynMapPrompt
                : "你是严谨的文档证据分析助手。请严格基于给定片段，围绕分析目标提炼 1~2 句精炼事实摘要（不超过 120 字），严禁编造片段中不存在的信息。";
            var userPrompt = $"分析目标：{goal}\n出处：{sourceKey} (第 {startLine}-{endLine} 行)\n片段内容：\n{excerpt}";
            var res = await CallChatCompletionAsync(llmCfg, llmCfg.MapModel, sysPrompt, userPrompt, 220, ct);
            if (res.Ok && !string.IsNullOrWhiteSpace(res.Content))
            {
                summary = res.Content;
                usedTokens = res.Tokens;
                llmUsed = true;
            }
            else
            {
                llmError = res.Error;
            }
        }

        var filterQueryHits = root.TryGetProperty("filterQueryHits", out var fqh) ? fqh.GetInt32() : 0;
        var chapterTitle = root.TryGetProperty("chapterTitle", out var ctProp) ? ctProp.GetString() : null;
        int? nextStartLine = root.TryGetProperty("nextStartLine", out var nsl) && nsl.ValueKind == JsonValueKind.Number ? nsl.GetInt32() : null;
        int? nextChapter = root.TryGetProperty("nextChapter", out var nch) && nch.ValueKind == JsonValueKind.Number ? nch.GetInt32() : null;

        var outJson = JsonSerializer.Serialize(new
        {
            unitLabel = step.UnitLabel,
            sourceKey,
            chapterTitle,
            startLine,
            endLine,
            filterQueryHits,
            nextStartLine,
            nextChapter,
            summary,
            evidenceLines = new[] { startLine, endLine },
            llmUsed,
            model = llmUsed ? llmCfg.MapModel : "extractive",
            llmError
        }, JsonOpts);

        return new WorkflowStepResult(true, outJson, usedTokens);
    }

    public async Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ScopedAiAnalysisPayload>(run.PayloadJson, JsonOpts)
                      ?? new ScopedAiAnalysisPayload();
        var llmCfg = ResolveLlmConfig(payload);

        var timeline = new List<JsonElement>();
        var bulletLines = new List<string>();
        foreach (var s in steps.Where(x => x.Status == "succeeded" && !string.IsNullOrEmpty(x.OutputJson)))
        {
            using var d = JsonDocument.Parse(s.OutputJson!);
            var el = d.RootElement.Clone();
            timeline.Add(el);
            var lbl = el.TryGetProperty("unitLabel", out var ul) ? ul.GetString() : s.UnitLabel;
            var sum = el.TryGetProperty("summary", out var sm) ? sm.GetString() : string.Empty;
            bulletLines.Add($"- [{lbl}] {sum}");
        }

        string? executiveSummary = null;
        long reduceTokens = 0;
        bool reduceLlmUsed = false;

        var builder = SearchTimeline.BeginRequest(out var traceScope);
        try
        {
            using (var sp = TimingScope.Begin("analysis.reduce", SpanCategory.Cpu, "分层有序汇总"))
            {
                sp.SetInput(steps.Count);
                if (llmCfg.Enabled && bulletLines.Count > 0)
                {
                    var ruleReg = _sp.GetService<IDynamicRuleRegistry>();
                    var dynReducePrompt = ruleReg?.GetSnapshot("prompt.templates", payload.KnowledgeBaseId)
                        .FirstOrDefault(r => r.RuleId == "reduce_system" && r.Enabled)?.Payload;
                    var sysPrompt = !string.IsNullOrWhiteSpace(dynReducePrompt)
                        ? dynReducePrompt
                        : "你是严谨的知识库分析专家。请将按顺序排列的分段证据汇总为一份结构清晰、连贯的中文总结（不超过 400 字），并保留关键行号引用。";
                    var userPrompt = $"分析目标：{payload.Goal}\n按顺序提取的证据列表：\n{string.Join("\n", bulletLines)}";
                    var res = await CallChatCompletionAsync(llmCfg, llmCfg.ReduceModel, sysPrompt, userPrompt, 600, ct);
                    if (res.Ok && !string.IsNullOrWhiteSpace(res.Content))
                    {
                        executiveSummary = res.Content;
                        reduceTokens = res.Tokens;
                        reduceLlmUsed = true;
                    }
                }
                sp.SetOutput(timeline.Count);
                sp.SetDetail($"mapTokens={run.UsedTokens}, reduceTokens={reduceTokens}, llm={reduceLlmUsed}, model={(llmCfg.Enabled ? llmCfg.ReduceModel : "extractive")}");
            }

            TracePersistenceWorker.AmbientRecorder?.TryRecord(new TraceEnvelope
            {
                Chain = builder.Complete(),
                PipelineType = "ai_analysis",
                Endpoint = "/api/workflows",
                KnowledgeBaseId = payload.KnowledgeBaseId,
                DocumentId = payload.DocumentIds is { Count: 1 } ? payload.DocumentIds[0] : null,
                ScopeKind = payload.DocumentIds is { Count: 1 } ? "single_doc" : "kb",
                SearchMode = WorkflowType,
                Status = "ok",
                QueryText = payload.FilterQuery ?? payload.Goal,
                ResultCount = timeline.Count
            });
        }
        finally { traceScope.Dispose(); }

        var matchedUnits = timeline.Count(el => el.TryGetProperty("filterQueryHits", out var h) && h.GetInt32() > 0);
        var totalFilterHits = timeline.Sum(el => el.TryGetProperty("filterQueryHits", out var h) ? h.GetInt32() : 0);
        var lastEl = timeline.LastOrDefault();
        int? cursorNextLine = lastEl.ValueKind == JsonValueKind.Object && lastEl.TryGetProperty("nextStartLine", out var nl) && nl.ValueKind == JsonValueKind.Number ? nl.GetInt32() : null;
        int? cursorNextCh = lastEl.ValueKind == JsonValueKind.Object && lastEl.TryGetProperty("nextChapter", out var nc) && nc.ValueKind == JsonValueKind.Number ? nc.GetInt32() : null;

        var report = new
        {
            runId = run.RunId,
            goal = payload.Goal,
            totalUnits = steps.Count,
            succeededUnits = timeline.Count,
            usedTokens = run.UsedTokens + reduceTokens,
            mapTokens = run.UsedTokens,
            reduceTokens,
            llmEnabled = llmCfg.Enabled,
            llmModel = llmCfg.Enabled ? llmCfg.MapModel : "extractive",
            reduceModel = reduceLlmUsed ? llmCfg.ReduceModel : "none",
            zeroTokenStats = new
            {
                filterQuery = payload.FilterQuery,
                matchedUnits,
                totalUnits = timeline.Count,
                matchRate = timeline.Count > 0 ? Math.Round((double)matchedUnits / timeline.Count, 3) : 0.0,
                totalFilterHits,
                nextStartLine = cursorNextLine,
                nextChapter = cursorNextCh
            },
            executiveSummary,
            orderedTimeline = timeline
        };

        if (payload.SaveToAnnotations && !string.IsNullOrWhiteSpace(payload.KnowledgeBaseId) && payload.DocumentIds is { Count: 1 })
        {
            var ann = _sp.GetService<IAnnotationStorageAdapter>();
            if (ann != null)
            {
                await ann.CreateAsync(new CreateAnnotationRequest
                {
                    KnowledgeBaseId = payload.KnowledgeBaseId,
                    AnchorDomain = "file_text",
                    Granularity = "chapter",
                    TargetId = payload.DocumentIds[0],
                    Rating = 1,
                    Label = "summary",
                    Note = executiveSummary ?? $"[Workflow {run.RunId}] {payload.Goal}（汇总 {timeline.Count} 个有序证据单元）"
                }, ct);
            }
        }

        return JsonSerializer.Serialize(report, JsonOpts);
    }
}

/// <summary>
/// 章节号范围适配器：支持解析阿拉伯数字与中文数字章节标题（如 第12章 / 第十一章 / 第一百零五回）。
/// </summary>
public static class ChapterRangeScopeAdapter
{
    private static readonly Regex ChapterRegex = new(@"第\s*([0-9零〇一二两三四五六七八九十百千万]+)\s*[章节回卷]", RegexOptions.Compiled);
    private static readonly Regex LineStartChapterRegex = new(@"^\s*(第\s*([0-9零〇一二两三四五六七八九十百千万]+)\s*[章节回][^\r\n]{0,40})", RegexOptions.Compiled | RegexOptions.Multiline);

    public static (int ChapterNumber, string Title)? TryExtractLineStartChapter(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = LineStartChapterRegex.Match(text);
        if (!m.Success) return null;
        var rawNum = m.Groups[2].Value;
        var num = int.TryParse(rawNum, out var n) ? n : ParseChineseNumber(rawNum);
        if (!num.HasValue) return null;
        return (num.Value, m.Groups[1].Value.Trim());
    }

    public static int? TryExtractChapterNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = ChapterRegex.Match(text);
        if (!m.Success) return null;
        var raw = m.Groups[1].Value;
        if (int.TryParse(raw, out var num)) return num;
        return ParseChineseNumber(raw);
    }

    private static int? ParseChineseNumber(string s)
    {
        int total = 0, section = 0, num = 0;
        foreach (var ch in s)
        {
            int d = ch switch
            {
                '零' or '〇' => 0,
                '一' => 1, '二' or '两' => 2, '三' => 3, '四' => 4,
                '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9,
                _ => -1
            };
            if (d >= 0) { num = d; continue; }

            int unit = ch switch { '十' => 10, '百' => 100, '千' => 1000, '万' => 10000, _ => -1 };
            if (unit < 0) return null;
            if (unit == 10000)
            {
                section = (section + num) * 10000;
                total += section;
                section = 0;
                num = 0;
            }
            else
            {
                if (num == 0 && unit == 10 && section == 0) num = 1;
                section += num * unit;
                num = 0;
            }
        }
        var res = total + section + num;
        return res > 0 ? res : null;
    }
}
