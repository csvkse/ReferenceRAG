using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JiebaNet.Segmenter.PosSeg;
using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Services;

namespace ReferenceRAG.Infrastructure.Features.Graph.Ner;

public sealed class JiebaLocalProvider : SlidingWindowNerProviderBase
{
    public override string ProviderId => "jieba";
    public override string DisplayName => "Jieba 本地词性分词 (0~2ms)";
    public override NerProviderCapabilities Capabilities { get; } = new(4000, 64, false, false);

    public JiebaLocalProvider()
    {
        State = NerProviderLifecycleState.Ready;
    }

    protected override Task<IReadOnlyList<NerSpanResult>> ExtractChunkAsync(string chunk, CancellationToken ct)
    {
        var seg = new PosSegmenter();
        var tokens = seg.Cut(chunk);
        var spans = new List<NerSpanResult>();
        int offset = 0;

        foreach (var pair in tokens)
        {
            ct.ThrowIfCancellationRequested();
            var w = pair.Word ?? string.Empty;
            int idx = chunk.IndexOf(w, offset, StringComparison.Ordinal);
            if (idx >= 0) offset = idx + w.Length;

            if (w.Length < 2) continue;
            var flag = pair.Flag ?? string.Empty;
            string? entityType = flag switch
            {
                "nr" or "nh" => "person",
                "ns" => "location",
                "nt" or "ni" => "org",
                "nz" or "nw" => "term",
                _ => null
            };
            if (entityType == null) continue;

            spans.Add(new NerSpanResult(w, entityType, idx >= 0 ? idx : 0, (idx >= 0 ? idx : 0) + w.Length, 0.80));
        }

        return Task.FromResult<IReadOnlyList<NerSpanResult>>(spans);
    }
}

/// <summary>
/// 本地 ONNX 深度学习 NER 提供者（基于 Microsoft.ML.OnnxRuntime）：
/// 若未配置或未下载 ONNX NER 模型文件，状态保持 Unavailable 并由 CircuitBreaker 平滑降级至 Jieba。
/// </summary>
public sealed class OnnxNerProvider : SlidingWindowNerProviderBase, IDisposable
{
    private readonly string? _explicitModelPath;
    private readonly string? _explicitVocabPath;
    private readonly Func<NerConfig?>? _configAccessor;
    private readonly object _initLock = new();
    private InferenceSession? _session;
    private string? _loadedModelPath;
    private Dictionary<string, int>? _vocab;
    private Microsoft.ML.Tokenizers.BertTokenizer? _wpTokenizer;
    private string[]? _id2Label;

    public override string ProviderId => "onnx";
    public override string DisplayName => "ONNX 中文 BERT/GLiNER 模型";
    public override NerProviderCapabilities Capabilities { get; } = new(420, 48, false, true);

    public override NerProviderLifecycleState State
    {
        get
        {
            var path = ResolveModelPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return NerProviderLifecycleState.Unavailable;
            return _session != null && string.Equals(_loadedModelPath, path, StringComparison.OrdinalIgnoreCase)
                ? NerProviderLifecycleState.Ready
                : NerProviderLifecycleState.Uninitialized;
        }
    }

    public override string? LastError
    {
        get
        {
            var path = ResolveModelPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return "未配置或未找到 ONNX NER 模型文件（可在模型/NER配置中指定或下载，或设置 REFERENCERAG_NER_ONNX_MODEL）";
            return base.LastError;
        }
    }

    public OnnxNerProvider(string? modelPath = null, string? vocabPath = null, Func<NerConfig?>? configAccessor = null)
    {
        _explicitModelPath = modelPath;
        _explicitVocabPath = vocabPath;
        _configAccessor = configAccessor;
    }

    private string? ResolveModelPath()
        => !string.IsNullOrWhiteSpace(_explicitModelPath)
            ? _explicitModelPath
            : (_configAccessor?.Invoke()?.OnnxModelPath is { Length: > 0 } cfgPath
                ? cfgPath
                : Environment.GetEnvironmentVariable("REFERENCERAG_NER_ONNX_MODEL"));

    private string? ResolveVocabPath(string? modelPath)
    {
        if (!string.IsNullOrWhiteSpace(_explicitVocabPath)) return _explicitVocabPath;
        var cfgVocab = _configAccessor?.Invoke()?.OnnxVocabPath;
        if (!string.IsNullOrWhiteSpace(cfgVocab)) return cfgVocab;
        var envVocab = Environment.GetEnvironmentVariable("REFERENCERAG_NER_ONNX_VOCAB");
        if (!string.IsNullOrWhiteSpace(envVocab)) return envVocab;
        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            var dir = Path.GetDirectoryName(modelPath);
            if (!string.IsNullOrEmpty(dir))
            {
                var candidate = Path.Combine(dir, "vocab.txt");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private void EnsureSession()
    {
        var modelPath = ResolveModelPath();
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new InvalidOperationException(LastError ?? "ONNX NER 模型不可用");

        if (_session != null && string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
            return;

        lock (_initLock)
        {
            if (_session != null && string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
                return;
            _session?.Dispose();
            _session = null;
            var opts = new SessionOptions();
            _session = new InferenceSession(modelPath, opts);
            _loadedModelPath = modelPath;
            var vocabPath = ResolveVocabPath(modelPath);
            _vocab = LoadVocab(vocabPath);
            _wpTokenizer = (!string.IsNullOrWhiteSpace(vocabPath) && File.Exists(vocabPath))
                ? Microsoft.ML.Tokenizers.BertTokenizer.Create(vocabPath, new Microsoft.ML.Tokenizers.BertOptions { LowerCaseBeforeTokenization = true })
                : null;
            _id2Label = LoadId2Label(Path.Combine(Path.GetDirectoryName(modelPath) ?? string.Empty, "config.json"));
            base.LastError = null;
        }
    }

    protected override Task<IReadOnlyList<NerSpanResult>> ExtractChunkAsync(string chunk, CancellationToken ct)
    {
        EnsureSession();
        if (_session == null || _vocab == null || _vocab.Count == 0)
            return Task.FromResult<IReadOnlyList<NerSpanResult>>(Array.Empty<NerSpanResult>());

        // 优先使用 Microsoft.ML.Tokenizers.BertTokenizer（精确 WordPiece + 偏移还原），无 vocab 时退回字符映射
        var ids = new List<long>(chunk.Length + 2);
        var charRanges = new List<(int Start, int End)>(chunk.Length + 2);
        if (_wpTokenizer != null)
        {
            ids.Add(_wpTokenizer.ClassificationTokenId);
            charRanges.Add((-1, -1));
            foreach (var tok in _wpTokenizer.EncodeToTokens(chunk, out _, considerPreTokenization: true, considerNormalization: true))
            {
                ids.Add(tok.Id);
                int ts = Math.Clamp(tok.Offset.Start.Value, 0, chunk.Length);
                int te = Math.Clamp(tok.Offset.End.Value, ts, chunk.Length);
                charRanges.Add((ts, te));
            }
            ids.Add(_wpTokenizer.SeparatorTokenId);
            charRanges.Add((-1, -1));
        }
        else
        {
            int unkId = _vocab.GetValueOrDefault("[UNK]", 100);
            int clsId = _vocab.GetValueOrDefault("[CLS]", 101);
            int sepId = _vocab.GetValueOrDefault("[SEP]", 102);

            ids.Add(clsId);
            charRanges.Add((-1, -1));
            for (int c = 0; c < chunk.Length; c++)
            {
                ids.Add(_vocab.GetValueOrDefault(chunk[c].ToString(), unkId));
                charRanges.Add((c, c + 1));
            }
            ids.Add(sepId);
            charRanges.Add((-1, -1));
        }

        int seqLen = ids.Count;
        var inputIds = new DenseTensor<long>(ids.ToArray(), new[] { 1, seqLen });
        var attnMask = new DenseTensor<long>(Enumerable.Repeat(1L, seqLen).ToArray(), new[] { 1, seqLen });

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attnMask)
        };
        if (_session.InputMetadata.ContainsKey("token_type_ids"))
        {
            var tokenTypes = new DenseTensor<long>(new long[seqLen], new[] { 1, seqLen });
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypes));
        }

        using var results = _session.Run(inputs);
        var logits = results.First().AsTensor<float>();
        var dims = logits.Dimensions;
        if (dims.Length != 3 || dims[1] < seqLen)
            return Task.FromResult<IReadOnlyList<NerSpanResult>>(Array.Empty<NerSpanResult>());

        int numLabels = dims[2];
        var labelMap = _id2Label ?? new[] { "O", "B-PER", "I-PER", "B-LOC", "I-LOC", "B-ORG", "I-ORG", "B-TERM", "I-TERM" };
        var spans = new List<NerSpanResult>();

        string? curType = null;
        int curStart = -1;
        int curEnd = -1;
        for (int i = 1; i < seqLen - 1; i++)
        {
            int bestIdx = 0;
            float bestScore = float.MinValue;
            for (int l = 0; l < numLabels; l++)
            {
                float v = logits[0, i, l];
                if (v > bestScore) { bestScore = v; bestIdx = l; }
            }
            var tag = bestIdx < labelMap.Length ? labelMap[bestIdx] : "O";
            var (tokStart, tokEnd) = charRanges[i];
            if (tokStart < 0 || tokEnd <= tokStart || tokEnd > chunk.Length) continue;
            if (tag.StartsWith("B-", StringComparison.Ordinal))
            {
                if (curType != null && curStart >= 0 && curEnd <= chunk.Length && curEnd - curStart >= 2)
                    spans.Add(new NerSpanResult(chunk[curStart..curEnd], curType, curStart, curEnd, 0.92));
                curType = DefaultNerLabelAdapter.Instance.NormalizeType(tag);
                curStart = tokStart;
                curEnd = tokEnd;
            }
            else if (tag.StartsWith("I-", StringComparison.Ordinal) && curType != null)
            {
                if (tokEnd >= curStart) curEnd = Math.Max(curEnd, tokEnd);
            }
            else
            {
                if (curType != null && curStart >= 0 && curEnd <= chunk.Length && curEnd - curStart >= 2)
                    spans.Add(new NerSpanResult(chunk[curStart..curEnd], curType, curStart, curEnd, 0.92));
                curType = null;
                curStart = -1;
                curEnd = -1;
            }
        }
        if (curType != null && curStart >= 0 && curEnd <= chunk.Length && curEnd - curStart >= 2)
            spans.Add(new NerSpanResult(chunk[curStart..curEnd], curType, curStart, curEnd, 0.92));

        return Task.FromResult<IReadOnlyList<NerSpanResult>>(spans);
    }

    private static Dictionary<string, int> LoadVocab(string? vocabPath)
    {
        var dict = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(vocabPath) || !File.Exists(vocabPath)) return dict;
        int idx = 0;
        foreach (var line in File.ReadLines(vocabPath))
            dict[line.TrimEnd('\r', '\n')] = idx++;
        return dict;
    }

    private static string[]? LoadId2Label(string configPath)
    {
        if (!File.Exists(configPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (!doc.RootElement.TryGetProperty("id2label", out var map) || map.ValueKind != JsonValueKind.Object)
                return null;
            var entries = new List<(int Id, string Label)>();
            foreach (var prop in map.EnumerateObject())
            {
                if (int.TryParse(prop.Name, out int id))
                    entries.Add((id, prop.Value.GetString() ?? "O"));
            }
            if (entries.Count == 0) return null;
            int maxId = entries.Max(e => e.Id);
            var arr = new string[maxId + 1];
            Array.Fill(arr, "O");
            foreach (var (id, lbl) in entries)
                if (id >= 0) arr[id] = lbl;
            return arr;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => _session?.Dispose();
}

/// <summary>
/// 外部 HTTP NLP 微服务提供者（适配 SpaCy + Presidio / HanLP / PaddleNLP UIE）。
/// </summary>
public sealed class HttpRemoteNerProvider : SlidingWindowNerProviderBase
{
    private readonly HttpClient _http;
    private readonly string? _explicitEndpointUrl;
    private readonly Func<NerConfig?>? _configAccessor;

    public override string ProviderId => "http";
    public override string DisplayName => "外部 HTTP NLP 服务 (SpaCy/HanLP/UIE)";
    public override NerProviderCapabilities Capabilities { get; } = new(3000, 64, false, true);

    public override NerProviderLifecycleState State
        => string.IsNullOrWhiteSpace(ResolveEndpointUrl())
            ? NerProviderLifecycleState.Unavailable
            : NerProviderLifecycleState.Ready;

    public override string? LastError
        => string.IsNullOrWhiteSpace(ResolveEndpointUrl())
            ? "未配置外部 NER HTTP 端点（可在下方配置或设置 REFERENCERAG_NER_HTTP_URL）"
            : null;

    public HttpRemoteNerProvider(HttpClient? httpClient = null, string? endpointUrl = null, Func<NerConfig?>? configAccessor = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _explicitEndpointUrl = endpointUrl;
        _configAccessor = configAccessor;
    }

    private string? ResolveEndpointUrl()
        => !string.IsNullOrWhiteSpace(_explicitEndpointUrl)
            ? _explicitEndpointUrl
            : (_configAccessor?.Invoke()?.HttpEndpointUrl is { Length: > 0 } cfgUrl
                ? cfgUrl
                : Environment.GetEnvironmentVariable("REFERENCERAG_NER_HTTP_URL"));

    protected override async Task<IReadOnlyList<NerSpanResult>> ExtractChunkAsync(string chunk, CancellationToken ct)
    {
        var endpointUrl = ResolveEndpointUrl();
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new InvalidOperationException(LastError ?? "外部 HTTP NER 端点未配置");

        var payload = JsonSerializer.Serialize(new { text = chunk });
        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        var apiKey = _configAccessor?.Invoke()?.HttpApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(body);
        var spans = new List<NerSpanResult>();
        if (doc.RootElement.TryGetProperty("entities", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("text", out var t) ? t.GetString() :
                           (item.TryGetProperty("name", out var n) ? n.GetString() : null);
                var rawType = item.TryGetProperty("type", out var tp) ? tp.GetString() :
                              (item.TryGetProperty("label", out var lb) ? lb.GetString() : "term");
                if (string.IsNullOrWhiteSpace(name)) continue;

                int start = item.TryGetProperty("start", out var st) && st.TryGetInt32(out var sv) ? sv : chunk.IndexOf(name, StringComparison.Ordinal);
                int end = item.TryGetProperty("end", out var ed) && ed.TryGetInt32(out var ev) ? ev : (start >= 0 ? start + name.Length : 0);
                double conf = item.TryGetProperty("score", out var sc) && sc.TryGetDouble(out var scv) ? scv : 0.90;
                spans.Add(new NerSpanResult(name, DefaultNerLabelAdapter.Instance.NormalizeType(rawType ?? "term"), Math.Max(0, start), Math.Max(0, end), conf));
            }
        }
        return spans;
    }
}

/// <summary>
/// 大模型语义 NER 提供者（复用 Microsoft.Extensions.AI IChatClient）。
/// </summary>
public sealed class LlmNerProvider : SlidingWindowNerProviderBase
{
    private readonly Func<IChatClient?> _chatClientAccessor;

    public override string ProviderId => "llm";
    public override string DisplayName => "大模型语义 NER (IChatClient)";
    public override NerProviderCapabilities Capabilities { get; } = new(2400, 80, false, true);

    public override NerProviderLifecycleState State
        => _chatClientAccessor() == null ? NerProviderLifecycleState.Unavailable : NerProviderLifecycleState.Ready;

    public override string? LastError
        => _chatClientAccessor() == null ? "当前未加载可用的对话模型（请在模型管理或系统设置中启用 Chat 模型）" : null;

    public LlmNerProvider(IChatClient? chatClient = null, Func<IChatClient?>? chatClientAccessor = null)
    {
        _chatClientAccessor = chatClientAccessor ?? (() => chatClient);
    }

    protected override async Task<IReadOnlyList<NerSpanResult>> ExtractChunkAsync(string chunk, CancellationToken ct)
    {
        var chatClient = _chatClientAccessor();
        if (chatClient == null)
            throw new InvalidOperationException(LastError ?? "IChatClient 不可用");

        var prompt = """
            请从下面文本中抽取命名实体，严格输出 JSON 数组，每项格式为 {"name":"实体名","type":"person|location|org|term"}，不要输出其他解释文字：
            """ + "\n" + chunk;

        var response = await chatClient.GetResponseAsync(prompt, cancellationToken: ct);
        var raw = response.Text ?? "[]";
        if (raw.Contains("测试模拟模式", StringComparison.Ordinal) || raw.Contains("未检测到真实 GGUF", StringComparison.Ordinal))
            throw new InvalidOperationException("当前默认对话模型处于模拟模式（未加载真实权重或未切换至在线 Chat 模型）");

        int l = raw.IndexOf('[');
        int r = raw.LastIndexOf(']');
        if (l < 0 || r <= l) return Array.Empty<NerSpanResult>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw[l..(r + 1)]);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"LLM 返回非有效实体 JSON 数组: {ex.Message}", ex);
        }
        using (doc)
        {
            var spans = new List<NerSpanResult>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                var type = item.TryGetProperty("type", out var tp) ? tp.GetString() : "term";
                if (string.IsNullOrWhiteSpace(name) || name.Length < 2) continue;
                int idx = chunk.IndexOf(name, StringComparison.Ordinal);
                if (idx < 0) continue;
                spans.Add(new NerSpanResult(name, DefaultNerLabelAdapter.Instance.NormalizeType(type ?? "term"), idx, idx + name.Length, 0.95));
            }
            return spans;
        }
    }
}

/// <summary>
/// 级联混合编排器：高速主模型（ONNX/Jieba）初筛，仅在低置信度或零命中片段时触发 LLM 精修。
/// </summary>
public sealed class CascadeHybridProvider : INerProvider
{
    private readonly INerProvider _primary;
    private readonly INerProvider _refiner;

    public string ProviderId => "cascade";
    public string DisplayName => "级联混合 (高速初筛 + LLM 精修)";
    public NerProviderCapabilities Capabilities => _primary.Capabilities;
    public NerProviderLifecycleState State => _primary.State == NerProviderLifecycleState.Ready ? NerProviderLifecycleState.Ready : _primary.State;
    public string? LastError => _primary.LastError;

    public CascadeHybridProvider(INerProvider primary, INerProvider refiner)
    {
        _primary = primary;
        _refiner = refiner;
    }

    public async Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct = default)
    {
        var primarySpans = await _primary.ExtractAsync(request, ct);
        if (_refiner.State != NerProviderLifecycleState.Ready || string.IsNullOrWhiteSpace(request.Text))
            return primarySpans;

        // 仅当文本较长却几乎无命中，或存在低置信度片段时触发 LLM 补充
        if (primarySpans.Count >= 2 && primarySpans.All(s => s.Confidence >= 0.85))
            return primarySpans;

        try
        {
            var refined = await _refiner.ExtractAsync(request, ct);
            var merged = new Dictionary<string, NerSpanResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in primarySpans) merged[s.Name] = s;
            foreach (var s in refined) merged.TryAdd(s.Name, s);
            return merged.Values.ToList();
        }
        catch
        {
            return primarySpans;
        }
    }
}

/// <summary>
/// 熔断与自动降级装饰器（Decorator + StateMachine）：连续失败自动熔断并回退至 JiebaLocalProvider。
/// </summary>
public sealed class CircuitBreakerNerDecorator : INerProvider
{
    private readonly INerProvider _inner;
    private readonly INerProvider _fallback;
    private int _consecutiveFailures;
    private DateTime _degradedUntilUtc = DateTime.MinValue;
    private volatile bool _lastCallDegraded;

    public string ProviderId => _inner.ProviderId;
    public string DisplayName => _inner.DisplayName;
    public NerProviderCapabilities Capabilities => _inner.Capabilities;
    public NerProviderLifecycleState State =>
        (DateTime.UtcNow < _degradedUntilUtc || _lastCallDegraded) ? NerProviderLifecycleState.Degraded : _inner.State;
    public string? LastError { get; private set; }

    public CircuitBreakerNerDecorator(INerProvider inner, INerProvider fallback)
    {
        _inner = inner;
        _fallback = fallback;
        LastError = inner.LastError;
    }

    public async Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct = default)
    {
        if (_inner.State == NerProviderLifecycleState.Unavailable || DateTime.UtcNow < _degradedUntilUtc)
        {
            _lastCallDegraded = true;
            LastError = _inner.LastError ?? "已熔断降级至 Jieba";
            return await _fallback.ExtractAsync(request, ct);
        }

        try
        {
            var res = await _inner.ExtractAsync(request, ct);
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            _lastCallDegraded = false;
            LastError = null;
            return res;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastCallDegraded = true;
            LastError = ex.Message;
            if (Interlocked.Increment(ref _consecutiveFailures) >= 2)
                _degradedUntilUtc = DateTime.UtcNow.AddSeconds(30);
            return await _fallback.ExtractAsync(request, ct);
        }
    }
}

/// <summary>
/// 规则固化后处理责任链装饰器（Decorator）：
/// 按 ForceSplit -> NoSplit锁定(含ASCII词边界) -> AffixTrim -> Stopword -> CannotLink -> Alias -> TypeFix -> Whitelist 顺序执行。
/// </summary>
public sealed class CurationRuleNerDecorator : INerProvider
{
    private readonly INerProvider _inner;
    private readonly CompiledRuleCache _ruleCache;

    public string ProviderId => _inner.ProviderId;
    public string DisplayName => _inner.DisplayName;
    public NerProviderCapabilities Capabilities => _inner.Capabilities;
    public NerProviderLifecycleState State => _inner.State;
    public string? LastError => _inner.LastError;

    public CurationRuleNerDecorator(INerProvider inner, CompiledRuleCache ruleCache)
    {
        _inner = inner;
        _ruleCache = ruleCache;
    }

    public async Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct = default)
    {
        var rules = request.Rules ?? await _ruleCache.GetCompiledAsync(
            request.Channel, request.KbId, request.DocumentId, _inner.ProviderId, ct);
        var raw = await _inner.ExtractAsync(request, ct);
        return ApplyRules(request.Text, raw, rules);
    }

    public static IReadOnlyList<NerSpanResult> ApplyRules(
        string text,
        IReadOnlyList<NerSpanResult> rawSpans,
        CompiledCurationRuleSet rules)
    {
        var results = new List<NerSpanResult>();

        // 1. 先通过 AC 自动机注入 Whitelist 与 NoSplit 原子词（带 ASCII 词边界校验）
        var atomicTerms = rules.Whitelist.Keys.Concat(rules.NoSplitTerms)
            .Where(t => !string.IsNullOrWhiteSpace(t) && t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var protectedRanges = new List<(int Start, int End)>();
        if (atomicTerms.Length > 0 && !string.IsNullOrEmpty(text))
        {
            var matcher = new Services.AhoCorasickMatcher(atomicTerms);
            foreach (var (patIdx, start, end) in matcher.MatchLongestNonOverlapping(text))
            {
                if (!HasValidAsciiBoundary(text, start, end)) continue;
                var term = atomicTerms[patIdx];
                if (rules.Stopwords.Contains(term)) continue;
                var resolvedType = rules.TypeOverrides.GetValueOrDefault(term)
                    ?? rules.Whitelist.GetValueOrDefault(term)
                    ?? "term";
                results.Add(new NerSpanResult(term, resolvedType, start, end, 1.0));
                if (rules.NoSplitTerms.Contains(term))
                    protectedRanges.Add((start, end));
            }
        }

        // 2. 处理后端原始抽取结果：ForceSplit -> NoSplit区间保护 -> AffixTrim -> Stopword -> Alias -> TypeFix
        foreach (var sp in rawSpans)
        {
            if (string.IsNullOrWhiteSpace(sp.Name)) continue;

            // 若被 NoSplit 原子区间完全覆盖且名称更短，则跳过防拆碎
            if (protectedRanges.Any(r => sp.StartOffset >= r.Start && sp.EndOffset <= r.End && sp.EndOffset - sp.StartOffset < r.End - r.Start))
                continue;

            if (rules.ForceSplits.TryGetValue(sp.Name, out var splitParts))
            {
                foreach (var part in splitParts)
                {
                    if (part.Length < 2 || rules.Stopwords.Contains(part)) continue;
                    var finalName = rules.Aliases.GetValueOrDefault(part) ?? part;
                    var finalType = rules.TypeOverrides.GetValueOrDefault(finalName) ?? sp.Type;
                    results.Add(sp with { Name = finalName, Type = finalType });
                }
                continue;
            }

            var candidateName = sp.Name.Trim();

            // 声明式词缀剥离
            foreach (var (eType, affix, isPrefix) in rules.AffixTrims)
            {
                if (!string.Equals(sp.Type, eType, StringComparison.OrdinalIgnoreCase)) continue;
                if (!isPrefix && candidateName.Length > affix.Length + 1 && candidateName.EndsWith(affix, StringComparison.Ordinal))
                {
                    candidateName = candidateName[..^affix.Length];
                    break;
                }
                if (isPrefix && candidateName.Length > affix.Length + 1 && candidateName.StartsWith(affix, StringComparison.Ordinal))
                {
                    candidateName = candidateName[affix.Length..];
                    break;
                }
            }

            if (candidateName.Length < 2 || rules.Stopwords.Contains(candidateName)) continue;

            // Alias 归并（受 Cannot-Link 保护）
            if (rules.Aliases.TryGetValue(candidateName, out var canonical) && !rules.IsNoMergePair(candidateName, canonical))
                candidateName = canonical;

            if (rules.Stopwords.Contains(candidateName)) continue;

            var resolvedType = rules.TypeOverrides.GetValueOrDefault(candidateName) ?? sp.Type;
            results.Add(sp with { Name = candidateName, Type = resolvedType });
        }

        return results;
    }

    public static bool HasValidAsciiBoundary(string text, int start, int end)
    {
        if (start < 0 || end > text.Length || start >= end) return false;
        bool startsAscii = IsAsciiWordChar(text[start]);
        bool endsAscii = IsAsciiWordChar(text[end - 1]);
        if (startsAscii && start > 0 && IsAsciiWordChar(text[start - 1])) return false;
        if (endsAscii && end < text.Length && IsAsciiWordChar(text[end])) return false;
        return true;
    }

    private static bool IsAsciiWordChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
}

public interface INerProviderRegistry
{
    IReadOnlyList<INerProvider> GetAllProviders();
    INerProvider Resolve(string? providerId);
    Task<INerProvider> ResolveForChannelAsync(string channel, string? kbId = null, CancellationToken ct = default);
}

public sealed class NerProviderRegistry : INerProviderRegistry
{
    private readonly ICurationStore _curationStore;
    private readonly CompiledRuleCache _ruleCache;
    private readonly Dictionary<string, INerProvider> _rawProviders;

    public NerProviderRegistry(
        ICurationStore curationStore,
        CompiledRuleCache ruleCache,
        IChatClient? chatClient = null,
        HttpClient? httpClient = null,
        INerChatClientAccessor? chatClientAccessor = null,
        ConfigManager? configManager = null)
    {
        _curationStore = curationStore;
        _ruleCache = ruleCache;

        Func<NerConfig?> cfgAccessor = () => configManager?.Load().Ner;
        Func<IChatClient?> chatAccessor = () => chatClientAccessor?.GetCurrentChatClient() ?? chatClient;

        var jieba = new JiebaLocalProvider();
        var onnx = new OnnxNerProvider(configAccessor: cfgAccessor);
        var http = new HttpRemoteNerProvider(httpClient, configAccessor: cfgAccessor);
        var llm = new LlmNerProvider(chatClient, chatAccessor);
        var cascade = new CascadeHybridProvider(onnx.State == NerProviderLifecycleState.Unavailable ? jieba : onnx, llm);

        _rawProviders = new Dictionary<string, INerProvider>(StringComparer.OrdinalIgnoreCase)
        {
            [jieba.ProviderId] = jieba,
            [onnx.ProviderId] = onnx,
            [http.ProviderId] = http,
            [llm.ProviderId] = llm,
            [cascade.ProviderId] = cascade
        };
    }

    public IReadOnlyList<INerProvider> GetAllProviders() => _rawProviders.Values.ToList();

    public INerProvider Resolve(string? providerId)
    {
        var key = string.IsNullOrWhiteSpace(providerId) ? "jieba" : providerId.Trim().ToLowerInvariant();
        var raw = _rawProviders.GetValueOrDefault(key) ?? _rawProviders["jieba"];
        var guarded = key == "jieba" ? raw : new CircuitBreakerNerDecorator(raw, _rawProviders["jieba"]);
        return new CurationRuleNerDecorator(guarded, _ruleCache);
    }

    public async Task<INerProvider> ResolveForChannelAsync(string channel, string? kbId = null, CancellationToken ct = default)
    {
        var bindings = await _curationStore.GetChannelProvidersAsync(ct);
        var kbMatch = !string.IsNullOrWhiteSpace(kbId)
            ? bindings.FirstOrDefault(b => b.IsEnabled && b.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase) && string.Equals(b.KbId, kbId, StringComparison.OrdinalIgnoreCase))
            : null;
        var globalMatch = bindings.FirstOrDefault(b => b.IsEnabled && b.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(b.KbId));
        var chosen = kbMatch ?? globalMatch;
        return Resolve(chosen?.ProviderId);
    }
}
