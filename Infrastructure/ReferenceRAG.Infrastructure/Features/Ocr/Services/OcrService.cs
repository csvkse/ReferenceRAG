using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.StateMachine;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 通用 OCR 门面服务实现
/// 融合：四级参数合并链 + SkiaSharp 预处理管道 + 指纹缓存代理 + 双通道舱壁限流 + 熔断/执行状态机 + 级联路由。
/// </summary>
public sealed class OcrService : IOcrService
{
    private readonly IReadOnlyList<IOcrEngineAdapter> _adapters;
    private readonly IComponentConfigHub _configHub;
    private readonly OcrParameterResolver _parameterResolver;
    private readonly SkiaOcrImagePreprocessor _preprocessor;
    private readonly OcrResultCache _cache;
    private readonly OcrLaneBulkhead _bulkhead;
    private readonly OcrCircuitBreakerStateMachine _circuitBreaker;
    private readonly OcrLayoutFormatter _formatter;
    private readonly ILogger<OcrService>? _logger;

    /// <summary>
    /// 全功能 DI 构造函数
    /// </summary>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public OcrService(
        IEnumerable<IOcrEngineAdapter> adapters,
        IComponentConfigHub configHub,
        OcrParameterResolver parameterResolver,
        SkiaOcrImagePreprocessor preprocessor,
        OcrResultCache cache,
        OcrLaneBulkhead bulkhead,
        OcrCircuitBreakerStateMachine circuitBreaker,
        OcrLayoutFormatter formatter,
        ILogger<OcrService>? logger = null)
    {
        _adapters = adapters?.ToList() ?? throw new ArgumentNullException(nameof(adapters));
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _parameterResolver = parameterResolver ?? throw new ArgumentNullException(nameof(parameterResolver));
        _preprocessor = preprocessor ?? throw new ArgumentNullException(nameof(preprocessor));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _bulkhead = bulkhead ?? throw new ArgumentNullException(nameof(bulkhead));
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _formatter = formatter ?? throw new ArgumentNullException(nameof(formatter));
        _logger = logger;
    }

    /// <summary>
    /// 向后兼容单引擎测试构造函数（适配器桥接 Mock/单引擎 IOcrInferenceEngine）
    /// </summary>
    public OcrService(
        IOcrInferenceEngine engine,
        IComponentConfigHub configHub,
        ILogger<OcrService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _logger = logger;
        _adapters = [engine is IOcrEngineAdapter adapter ? adapter : new LegacyEngineAdapterBridge(engine)];
        _parameterResolver = new OcrParameterResolver(new OcrProfileStore(configHub));
        _preprocessor = new SkiaOcrImagePreprocessor();
        _cache = new OcrResultCache();
        _bulkhead = new OcrLaneBulkhead();
        _circuitBreaker = new OcrCircuitBreakerStateMachine();
        _formatter = new OcrLayoutFormatter();
    }

    public string EngineName
    {
        get
        {
            var available = _adapters
                .Where(a => a.IsAvailable)
                .OrderBy(GetEngineFallbackRank)
                .FirstOrDefault();
            return available?.DisplayName ?? _adapters.OrderBy(GetEngineFallbackRank).FirstOrDefault()?.DisplayName ?? "None";
        }
    }

    public bool IsAvailable => _adapters.Any(a => a.IsAvailable);

    public Task<OcrResult> RecognizeImageAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrExecutionOptions? options = null,
        CancellationToken ct = default)
    {
        var custom = new OcrCustomParameters
        {
            IsExternalInvocation = false,
            Recognition = options != null
                ? new OcrRecognitionOptions
                {
                    MinConfidence = options.ConfidenceThreshold,
                    MinMeaningfulChars = options.MinMeaningfulCharThreshold
                }
                : null
        };
        return RecognizeAsync(imageBytes, custom, options, ct);
    }

    public async Task<OcrResult> RecognizeAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrCustomParameters? customParameters,
        OcrExecutionOptions? executionOptions = null,
        CancellationToken ct = default)
    {
        var execOpts = executionOptions ?? await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        if (!execOpts.Enabled || string.Equals(execOpts.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogDebug("[OcrService] OCR 全局配置或执行模式为禁用状态");
            return OcrResult.CreateFailed(
                "OCR 基础设施已被全局禁用。",
                EngineName,
                TimeSpan.Zero,
                category: OcrFailureCategory.Disabled);
        }

        if (imageBytes.IsEmpty)
        {
            return new OcrResult(string.Empty, Array.Empty<OcrLine>(), 1f, EngineName, TimeSpan.Zero);
        }

        var fsm = new OcrExecutionStateMachine();
        fsm.TransitionTo(OcrExecutionPhase.ResolvingOptions);
        var effective = await _parameterResolver.ResolveAsync(execOpts, customParameters, ct);

        fsm.TransitionTo(OcrExecutionPhase.Preprocessing);
        OcrImageFrame frame;
        try
        {
            frame = _preprocessor.Preprocess(imageBytes, effective);
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.InvalidDataException)
        {
            fsm.TransitionTo(OcrExecutionPhase.Failed);
            return OcrResult.CreateFailed(ex.Message, EngineName, TimeSpan.Zero, category: OcrFailureCategory.InvalidArgument);
        }

        fsm.TransitionTo(OcrExecutionPhase.CheckingCache);
        string cacheKey = OcrResultCache.BuildKey(frame.ContentSha256, effective);
        if (effective.UseCache && _cache.TryGet(cacheKey, out var cachedResult) && cachedResult != null)
        {
            fsm.TransitionTo(OcrExecutionPhase.Completed);
            return cachedResult with
            {
                CacheHit = true,
                Timings = effective.IncludeTimings ? fsm.BuildTimings() : null,
                EffectiveOptions = effective.IncludeEffectiveOptions ? effective : null
            };
        }

        var routePlan = BuildCandidateRoute(effective);
        if (routePlan.Candidates.Count == 0)
        {
            fsm.TransitionTo(OcrExecutionPhase.Failed);
            return OcrResult.CreateFailed(
                routePlan.UnavailableMessage ?? "当前系统未检测到可用的 OCR 引擎或模型。",
                EngineName,
                TimeSpan.Zero,
                category: OcrFailureCategory.Unavailable);
        }

        bool degraded = false;
        string? degradationReason = null;
        OcrEngineOutput? finalOutput = null;
        IOcrEngineAdapter? usedAdapter = null;
        IOcrEngineAdapter? lastAttemptedAdapter = null;
        bool lastWasTimeout = false;
        string? lastError = null;

        for (int i = 0; i < routePlan.Candidates.Count; i++)
        {
            var candidate = routePlan.Candidates[i];
            if (!_circuitBreaker.AllowRequest(candidate.EngineId))
            {
                degraded = true;
                degradationReason = $"引擎 {candidate.EngineId} 处于熔断冷却期，已自动切换备用引擎。";
                continue;
            }

            if (i > 0 && !degraded)
            {
                degraded = true;
                degradationReason = $"主引擎不可用或执行失败 ({lastError})，已降级至 {candidate.EngineId}。";
            }

            lastAttemptedAdapter = candidate;
            var (output, isTimeout, rateLimited, errorMsg) = await ExecuteSingleAdapterAsync(
                candidate, frame, effective, execOpts, fsm, isCascadeEscalation: false, ct);

            if (rateLimited)
            {
                fsm.TransitionTo(OcrExecutionPhase.RateLimited);
                return OcrResult.CreateFailed(
                    errorMsg ?? "OCR 处理队列繁忙，请稍后重试。",
                    candidate.DisplayName,
                    TimeSpan.FromMilliseconds(fsm.BuildTimings().Total),
                    category: OcrFailureCategory.RateLimited);
            }

            if (output is { IsSuccess: true })
            {
                _circuitBreaker.RecordSuccess(candidate.EngineId);
                finalOutput = output;
                usedAdapter = candidate;

                // 置信度级联升级判定 (Cascade Strategy)
                if (effective.Strategy == "cascade" && i == 0 && ShouldEscalateToVlm(output, effective))
                {
                    var vlmEscalator = routePlan.CascadeEscalator;
                    if (vlmEscalator != null && vlmEscalator.EngineId != candidate.EngineId && _circuitBreaker.AllowRequest(vlmEscalator.EngineId))
                    {
                        _logger?.LogInformation(
                            "[OcrService] 级联策略触发升级：{Primary} 置信度 {Conf:F2} < {Threshold:F2} 或结果为空，升级至 {Vlm}",
                            candidate.EngineId, output.Confidence, effective.CascadeConfidenceThreshold, vlmEscalator.EngineId);

                        var (vlmOutput, _, _, vlmErr) = await ExecuteSingleAdapterAsync(
                            vlmEscalator, frame, effective, execOpts, fsm, isCascadeEscalation: true, ct);

                        if (vlmOutput is { IsSuccess: true } && !string.IsNullOrWhiteSpace(vlmOutput.Text))
                        {
                            _circuitBreaker.RecordSuccess(vlmEscalator.EngineId);
                            finalOutput = vlmOutput;
                            usedAdapter = vlmEscalator;
                        }
                        else if (!string.IsNullOrWhiteSpace(vlmErr))
                        {
                            _circuitBreaker.RecordFailure(vlmEscalator.EngineId, vlmErr);
                        }
                    }
                }

                break;
            }

            lastWasTimeout = isTimeout;
            lastError = errorMsg;
            _circuitBreaker.RecordFailure(candidate.EngineId, errorMsg);
        }

        if (finalOutput == null || usedAdapter == null)
        {
            fsm.TransitionTo(lastWasTimeout ? OcrExecutionPhase.TimedOut : OcrExecutionPhase.Failed);
            var timings = fsm.BuildTimings();
            return OcrResult.CreateFailed(
                lastError ?? "所有可用 OCR 引擎均执行失败。",
                lastAttemptedAdapter?.DisplayName ?? EngineName,
                TimeSpan.FromMilliseconds(timings.Total),
                isTimeout: lastWasTimeout,
                category: lastWasTimeout ? OcrFailureCategory.Timeout : OcrFailureCategory.InferenceError);
        }

        fsm.TransitionTo(OcrExecutionPhase.PostProcessing);
        if (usedAdapter.Capabilities.SupportsPrompt ||
            ReasoningOutputSanitizer.ContainsReasoningMarker(finalOutput.Text) ||
            (finalOutput.Lines != null && finalOutput.Lines.Any(l => ReasoningOutputSanitizer.ContainsReasoningMarker(l.Text))))
        {
            var rawBeforeSanitize = finalOutput.Text;
            finalOutput = ReasoningOutputSanitizer.SanitizeOcrOutput(finalOutput);
            if (!string.IsNullOrWhiteSpace(rawBeforeSanitize) && string.IsNullOrWhiteSpace(finalOutput.Text))
            {
                _logger?.LogWarning("[OcrService] 引擎 {Engine} 原始输出仅含未闭合/纯思维链内容，已安全清洗为空。", usedAdapter.EngineId);
            }
        }

        var filteredLines = FilterLines(finalOutput, effective);
        var (formattedText, orderedLines) = _formatter.Format(filteredLines, finalOutput.Text, effective);
        float avgConf = orderedLines.Count > 0 ? orderedLines.Average(l => l.Confidence) : finalOutput.Confidence;

        if (effective.MinMeaningfulChars > 0 && formattedText.Length < effective.MinMeaningfulChars)
        {
            _logger?.LogDebug("[OcrService] 识别字符数 {Len} 低于最小有效字符门禁 {Min}", formattedText.Length, effective.MinMeaningfulChars);
        }

        fsm.TransitionTo(degraded ? OcrExecutionPhase.Degraded : OcrExecutionPhase.Completed);
        var finalTimings = fsm.BuildTimings();

        var result = new OcrResult(
            FullText: formattedText,
            Lines: orderedLines,
            AverageConfidence: avgConf,
            EngineName: finalOutput.ModelName,
            ElapsedTime: TimeSpan.FromMilliseconds(finalTimings.Total),
            IsSuccess: true,
            Format: effective.OutputFormat,
            Degraded: degraded,
            DegradationReason: degradationReason,
            AppliedProfile: effective.AppliedProfile,
            CacheHit: false,
            Timings: effective.IncludeTimings ? finalTimings : null,
            EffectiveOptions: effective.IncludeEffectiveOptions ? effective : null);

        if (effective.UseCache)
        {
            _cache.Set(cacheKey, result, TimeSpan.FromSeconds(Math.Clamp(execOpts.ResultCacheTtlSeconds, 5, 3600)));
        }

        return result;
    }

    public Task<IReadOnlyList<OcrEngineStatusInfo>> GetEngineStatusesAsync(CancellationToken ct = default)
    {
        var list = _adapters.Select(a =>
        {
            var (state, failures, cooldown) = _circuitBreaker.GetSnapshot(a.EngineId);
            return new OcrEngineStatusInfo(
                EngineId: a.EngineId,
                DisplayName: a.DisplayName,
                Kind: a.Kind.ToString(),
                IsAvailable: a.IsAvailable,
                CircuitState: state.ToString(),
                ConsecutiveFailures: failures,
                CooldownRemainingSeconds: cooldown,
                Capabilities: a.Capabilities);
        }).ToArray();

        return Task.FromResult<IReadOnlyList<OcrEngineStatusInfo>>(list);
    }

    public async Task<OcrBatchResult> RecognizePagesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pageStream,
        OcrExecutionOptions? options = null,
        IProgress<OcrProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        options ??= await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);

        var pageResults = new List<OcrResult>();
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        int pageIndex = 0;

        await foreach (var pageBytes in pageStream.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            pageIndex++;

            var res = await RecognizeImageAsync(pageBytes, options, ct);
            pageResults.Add(res);

            if (!string.IsNullOrWhiteSpace(res.FullText))
            {
                sb.AppendLine($"<!-- Page {pageIndex} (OCR) -->");
                sb.AppendLine(res.FullText.Trim());
                sb.AppendLine();
            }

            progress?.Report(new OcrProgressInfo(
                CurrentPage: pageIndex,
                TotalPages: -1,
                StatusMessage: $"已识别第 {pageIndex} 页，耗时 {res.ElapsedTime.TotalMilliseconds:F0}ms",
                ExtractedChars: sb.Length));
        }

        sw.Stop();
        return new OcrBatchResult(
            PageResults: pageResults,
            FullText: sb.ToString(),
            TotalPages: pageIndex,
            ProcessedPages: pageResults.Count,
            TotalElapsed: sw.Elapsed);
    }

    private async Task<(OcrEngineOutput? Output, bool IsTimeout, bool RateLimited, string? ErrorMessage)> ExecuteSingleAdapterAsync(
        IOcrEngineAdapter adapter,
        OcrImageFrame frame,
        OcrEffectiveOptions effective,
        OcrExecutionOptions execOpts,
        OcrExecutionStateMachine fsm,
        bool isCascadeEscalation,
        CancellationToken ct)
    {
        fsm.TransitionTo(OcrExecutionPhase.AcquiringLane);
        IDisposable laneLease;
        try
        {
            laneLease = await _bulkhead.AcquireAsync(
                adapter.Kind,
                execOpts.MaxLocalConcurrency,
                execOpts.MaxRemoteConcurrency,
                execOpts.MaxQueuedRequests,
                ct);
        }
        catch (OcrRateLimitException ex)
        {
            return (null, false, true, ex.Message);
        }

        using (laneLease)
        {
            fsm.TransitionTo(isCascadeEscalation ? OcrExecutionPhase.EscalatingCascade : OcrExecutionPhase.InferringPrimary);
            int timeoutSeconds = Math.Max(effective.TimeoutSeconds, execOpts.GetEffectiveTimeoutSeconds(adapter.EngineId));
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                var output = await adapter.RecognizeAsync(frame, effective, linkedCts.Token);
                if (!output.IsSuccess)
                {
                    return (output, output.IsTimeout, false, output.ErrorMessage ?? "引擎推理返回失败。");
                }
                return (output, false, false, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning("[OcrService] 图像 OCR 推理超时 ({Timeout}s，引擎: {Engine})", timeoutSeconds, adapter.EngineId);
                return (null, true, false, $"图像 OCR 推理超时 ({timeoutSeconds}s)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError(ex, "[OcrService] 图像 OCR 推理异常（引擎: {Engine}）", adapter.EngineId);
                return (null, false, false, $"图像 OCR 推理异常: {ex.Message}");
            }
        }
    }

    private (List<IOcrEngineAdapter> Candidates, IOcrEngineAdapter? CascadeEscalator, string? UnavailableMessage) BuildCandidateRoute(
        OcrEffectiveOptions effective)
    {
        var available = _adapters.Where(a => a.IsAvailable).ToList();
        var preferredId = OcrParameterResolver.NormalizeEngineId(effective.PreferredEngine);
        var preferred = available.FirstOrDefault(a => string.Equals(a.EngineId, preferredId, StringComparison.OrdinalIgnoreCase));

        if (effective.Strategy == "explicit")
        {
            if (preferred == null)
            {
                return ([], null, $"显式指定的 OCR 引擎 '{effective.PreferredEngine}' 当前不可用或未就绪。");
            }
            return ([preferred], null, null);
        }

        // 若请求带 Prompt 或 JsonSchema 且策略为 auto，优先选具备该能力的 VLM 引擎
        bool requiresSemanticVlm = !string.IsNullOrWhiteSpace(effective.Prompt) || !string.IsNullOrWhiteSpace(effective.JsonSchema);
        var ordered = new List<IOcrEngineAdapter>();

        if (effective.Strategy == "auto" && requiresSemanticVlm)
        {
            if (preferred != null && (preferred.Capabilities.SupportsPrompt || preferred.Capabilities.SupportsJsonSchema))
            {
                ordered.Add(preferred);
            }

            foreach (var vlm in available
                .Where(a => a.Capabilities.SupportsPrompt || a.Capabilities.SupportsJsonSchema)
                .OrderBy(GetEngineFallbackRank))
            {
                if (!ordered.Contains(vlm))
                {
                    ordered.Add(vlm);
                }
            }
        }

        if (preferred != null && !ordered.Contains(preferred))
        {
            ordered.Add(preferred);
        }

        foreach (var candidate in available.OrderBy(GetEngineFallbackRank))
        {
            if (!ordered.Contains(candidate))
            {
                ordered.Add(candidate);
            }
        }

        var vlmEscalator = available.FirstOrDefault(a => string.Equals(a.EngineId, "cloud_vlm", StringComparison.OrdinalIgnoreCase))
                        ?? available.FirstOrDefault(a => string.Equals(a.EngineId, "local_vlm", StringComparison.OrdinalIgnoreCase));

        return (ordered, vlmEscalator, null);
    }

    private static int GetEngineFallbackRank(IOcrEngineAdapter adapter) => adapter.EngineId.ToLowerInvariant() switch
    {
        "rapid_ocr" => 0,
        "cloud_vlm" => 1,
        "local_vlm" => 2,
        _ => adapter.Kind == OcrEngineKind.RemoteIo ? 1 : 3
    };

    private static bool ShouldEscalateToVlm(OcrEngineOutput primaryOutput, OcrEffectiveOptions effective)
    {
        if (string.IsNullOrWhiteSpace(primaryOutput.Text)) return true;
        if (primaryOutput.Confidence < effective.CascadeConfidenceThreshold) return true;
        return false;
    }

    private static IReadOnlyList<OcrLine> FilterLines(OcrEngineOutput raw, OcrEffectiveOptions options)
    {
        if (raw.Lines is { Count: > 0 })
        {
            return raw.Lines
                .Where(line => !string.IsNullOrWhiteSpace(line.Text) && line.Confidence >= options.MinConfidence)
                .ToArray();
        }

        if (string.IsNullOrWhiteSpace(raw.Text)) return Array.Empty<OcrLine>();

        return raw.Text
            .Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l) && raw.Confidence >= options.MinConfidence)
            .Select(l => new OcrLine(l.Trim(), raw.Confidence))
            .ToArray();
    }

    private sealed class LegacyEngineAdapterBridge(IOcrInferenceEngine inner) : IOcrEngineAdapter
    {
        public string EngineId => OcrParameterResolver.NormalizeEngineId(inner.EngineName);
        public string DisplayName => inner.EngineName;
        public OcrEngineKind Kind => inner.EngineName.Contains("Cloud", StringComparison.OrdinalIgnoreCase)
            ? OcrEngineKind.RemoteIo
            : OcrEngineKind.LocalCompute;
        public OcrEngineCapabilities Capabilities { get; } = new(true, false, false, false, false);
        public bool IsAvailable => inner.IsAvailable;

        public async Task<OcrEngineOutput> RecognizeAsync(OcrImageFrame frame, OcrEffectiveOptions options, CancellationToken ct = default)
        {
            var res = await inner.RecognizeImageAsync(frame.EncodedBytes, ct);
            return new OcrEngineOutput(res.Text, res.Confidence, res.ModelName ?? inner.EngineName, res.Lines, IsSuccess: true);
        }
    }
}
