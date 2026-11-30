using System.ClientModel;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using ReferenceRAG.Business.Features.Chat.Services;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Storage;

namespace ReferenceRAG.Service.Services;

public record SseEvent(string Type, string? Delta = null, string? Message = null);

public class MafChatService : IDisposable, IChatModelCapabilityProvider
{
    private static readonly AsyncLocal<IReadOnlyList<string>?> _currentRequestKnowledgeBaseIds = new();
    private volatile IChatClient? _client;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ConfigManager? _configManager;
    private readonly IModelManager? _modelManager;
    private volatile bool _isLocalGguf;
    private volatile string _activeBackend = "OpenAiApi";
    private volatile string _systemPrompt;
    private volatile string _model = "gpt-4o-mini";
    private volatile bool _enableIntentRouting = true;
    private ReferenceRAG.Infrastructure.Features.Cognitive.IJevDecisionEngine? _jevDecisionEngine;
    private CompositeIntentRouter _intentRouter;
    private readonly AITool[] _tools;
    private readonly ConcurrentDictionary<string, ChatSession> _sessions = new();
    private readonly ILogger<MafChatService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxSessions;
    private readonly int _maxMessagesPerSession;
    private readonly TimeSpan _sessionIdleTimeout;
    private readonly HttpMessageHandler? _httpMessageHandler;
    private readonly IMultimodalMessageAdapter _multimodalAdapter;
    private readonly CompositeVisionCapabilityMatcher _compositeVisionMatcher = new();
    private DateTime _lastChatActivityUtc = DateTime.UtcNow;
    private int _chatModelIdleTimeoutSeconds = 300;
    private readonly System.Threading.Timer? _chatIdleEvictionTimer;
    private readonly AsyncLocal<List<string>?> _currentRequestExecutedTools = new();
    private volatile int _activeContextSize = 8192;
    private readonly IContextUsageStrategy _contextUsageStrategy = new FastTokenEstimationContextUsageStrategy();

    public int ActiveContextSize => _activeContextSize;

    public ContextUsageInfo GetSessionContextUsage(string sessionId)
    {
        List<ChatMessage>? msgs = null;
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.Messages)
            {
                msgs = [.. session.Messages];
            }
        }

        return _contextUsageStrategy.Calculate(
            msgs,
            _systemPrompt,
            _tools,
            _activeContextSize);
    }

    public (string SessionId, ContextUsageInfo Usage) CreateSessionWithUsage()
    {
        var id = CreateSession();
        return (id, GetSessionContextUsage(id));
    }

    private void RecordExecutedTool(string toolName)
    {
        var list = _currentRequestExecutedTools.Value;
        if (list != null && !list.Contains(toolName))
        {
            list.Add(toolName);
        }
    }

    /// <summary>
    /// 结构化事实类工具：返回的是权威文本（目录树、索引统计），必须原样回显。
    /// 交给模型复述会把真实数据改写成看似合理但完全虚构的内容（真机已复现）。
    /// </summary>
    private static bool IsVerbatimToolResult(string? toolName) =>
        toolName is not null
        && (toolName.Equals("GetFileStructure", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("GetIndexStatus", StringComparison.OrdinalIgnoreCase));

    public IChatClient? Client => _client;
    public bool IsConfigured => _client != null;
    public bool IsLocalGguf => _isLocalGguf && _activeBackend == "LocalGguf";
    public bool IsLocalChat => _isLocalGguf || _activeBackend == "LocalOnnxGenAi" || _activeBackend == "LocalOnnx";
    public string ActiveBackend => _activeBackend;
    public string CurrentModel => _model;
    public string SystemPrompt => _systemPrompt;
    public bool EnableIntentRouting => _enableIntentRouting;
    public float Temperature => _temperature;
    public float TopP => _topP;
    public float RepeatPenalty => _repeatPenalty;
    public float FrequencyPenalty => _frequencyPenalty;
    public float PresencePenalty => _presencePenalty;
    public int PenaltyCount => _penaltyCount;
    public bool EnableRepetitionCircuitBreaker => _enableRepetitionCircuitBreaker;
    public AITool[] Tools => _tools;

    private float _temperature = 0.7f;
    private float _topP = 0.9f;
    private float _repeatPenalty = 1.1f;
    private float _frequencyPenalty = 0.2f;
    private float _presencePenalty = 0.1f;
    private int _penaltyCount = 128;
    private bool _enableRepetitionCircuitBreaker = true;

    /// <summary>
    /// 获取当前对话后端的模型能力元数据（视觉多模态、工具调用、上下文容量声明）
    /// </summary>
    public ChatModelCapabilities GetCapabilities()
    {
        var client = _client;
        if (client != null)
        {
            var llama = client.GetService<LocalLlamaChatClient>();
            if (llama != null) return llama.GetCapabilities();

            var onnx = client.GetService<LocalOnnxChatClient>();
            if (onnx != null) return onnx.GetCapabilities();

            if (client is IChatModelCapabilityProvider provider)
            {
                return provider.GetCapabilities();
            }
        }

        var match = _compositeVisionMatcher.Match(_activeBackend, _model, null);

        return new ChatModelCapabilities(
            SupportsVision: match.SupportsVision,
            SupportsToolCalling: true,
            ModelName: _model,
            BackendType: _activeBackend,
            MaxContextTokens: _activeContextSize,
            Description: _activeBackend switch
            {
                "LocalGguf" => "本地 llama.cpp GGUF 引擎",
                "LocalOnnxGenAi" or "LocalOnnx" => "本地 ONNX Runtime GenAI 引擎",
                _ => "外部 API 大模型服务"
            },
            VisionUnsupportedReason: match.SupportsVision ? null : match.GuidanceMessage,
            VisionStatus: match.Status.ToString(),
            MatchedProjectorPath: match.MatchedProjectorPath,
            GuidanceMessage: match.GuidanceMessage);
    }

    /// <summary>当前本地聊天模型实际采用的空闲释放时间。</summary>
    public int ModelIdleTimeoutSeconds => _chatModelIdleTimeoutSeconds;

    /// <summary>
    /// 指示本地对话模型是否已实际加载至显存/内存（程序启动时默认不加载，首次对话时按需延迟加载）
    /// </summary>
    public bool IsModelLoaded
    {
        get
        {
            if (_client == null) return false;
            if (!_isLocalGguf) return true; // 在线 API 模式不占用本地显存，视作就绪

            var llama = _client.GetService<LocalLlamaChatClient>();
            if (llama != null) return llama.IsModelLoaded;

            var onnx = _client.GetService<LocalOnnxChatClient>();
            if (onnx != null) return onnx.IsModelLoaded;

            return false;
        }
    }

    /// <summary>
    /// 显式卸载本地对话模型并释放显存/内存（与嵌入模型和重排模型一致）
    /// </summary>
    public void UnloadModel()
    {
        if (_client == null || !_isLocalGguf) return;
        var llama = _client.GetService<LocalLlamaChatClient>();
        llama?.Unload();
        var onnx = _client.GetService<LocalOnnxChatClient>();
        onnx?.Unload();
    }

    public MafChatService(
        IConfiguration config,
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpClientFactory,
        ILogger<MafChatService> logger,
        TimeProvider? timeProvider = null,
        HttpMessageHandler? httpMessageHandler = null,
        ConfigManager? configManager = null,
        IModelManager? modelManager = null,
        IMultimodalMessageAdapter? multimodalAdapter = null,
        ReferenceRAG.Infrastructure.Features.Cognitive.IJevDecisionEngine? jevDecisionEngine = null)
    {
        _scopeFactory = scopeFactory;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpMessageHandler = httpMessageHandler;
        _configManager = configManager;
        _modelManager = modelManager;
        _multimodalAdapter = multimodalAdapter ?? new MultimodalMessageAdapter(logger);

        if (jevDecisionEngine != null)
        {
            _jevDecisionEngine = jevDecisionEngine;
            _intentRouter = CompositeIntentRouter.CreateDefault(_jevDecisionEngine);
        }
        else
        {
            ReloadSystemOne();
        }

        var section = config.GetSection("Chat");
        var endpoint = section["Endpoint"] ?? "https://api.openai.com/v1";
        var apiKey = section["ApiKey"];
        var model = section["Model"] ?? "gpt-4o-mini";
        _model = model;
        _systemPrompt = section["SystemPrompt"] ?? "你是 ReferenceRAG 智能助手。";
        _enableIntentRouting = section.GetValue("EnableIntentRouting", true);
        _maxSessions = Math.Max(1, section.GetValue("MaxSessions", 100));
        _maxMessagesPerSession = Math.Max(3, section.GetValue("MaxMessagesPerSession", 50));
        _sessionIdleTimeout = TimeSpan.FromMinutes(Math.Max(1, section.GetValue("SessionIdleMinutes", 60)));

        _tools =
        [
            AIFunctionFactory.Create(SearchKnowledgeAsync, "SearchKnowledge", "检索本地知识库，返回与提问最相关的笔记切片、相似度与文件路径。"),
            AIFunctionFactory.Create(DrillDownChunkAsync, "DrillDownChunk", "展开某个特定分块的完整上下文，可向前向后查看邻近段落。"),
            AIFunctionFactory.Create(BM25SearchAsync, "BM25Search", "精确关键词检索本地知识库文档。"),
            AIFunctionFactory.Create(SearchNoteByTitleAsync, "SearchNoteByTitle", "按笔记标题检索本地笔记。"),
            AIFunctionFactory.Create(GetFileStructureAsync, "GetFileStructure", "获取知识库文件目录结构树。"),
            AIFunctionFactory.Create(ReadFileContentAsync, "ReadFileContent", "读取指定文件的全部或部分内容。"),
            AIFunctionFactory.Create(GetIndexStatusAsync, "GetIndexStatus", "获取知识库当前索引状态：向量分块总数、BM25 文档总数。"),
            AIFunctionFactory.Create(GetAvailableToolsAsync, "GetAvailableTools", "获取当前智能助手内置已挂载的所有工具清单与功能描述。")
        ];

        if (_configManager != null)
        {
            ReloadConfiguration();
        }
        else
        {
            var activeBackend = section["ActiveBackend"] ?? "OpenAiApi";
            if (string.Equals(activeBackend, "LocalGguf", StringComparison.OrdinalIgnoreCase))
            {
                _activeBackend = "LocalGguf";
                _isLocalGguf = true;
                var modelPath = section["ModelPath"] ?? string.Empty;
                var planner = new ReferenceRAG.Core.Features.HardwareAcceleration.ChatPerformancePlanner();
                var plan = planner.PlanProfile(new ReferenceRAG.Core.Features.HardwareAcceleration.ChatPerformancePlanningRequest
                {
                    ModelPath = modelPath,
                    ModelName = _model,
                    PerformanceMode = section["PerformanceMode"] ?? "Adaptive",
                    AdaptiveStrategy = section["AdaptiveStrategy"] ?? "Balanced",
                    UserContextSize = section.GetValue<int?>("ContextSize"),
                    UserGpuLayers = section.GetValue<int?>("GpuLayers"),
                    UserBatchSize = section.GetValue<int?>("BatchSize"),
                    UserUBatchSize = section.GetValue<int?>("UBatchSize")
                });

                var visionMatch = _compositeVisionMatcher.Match("LocalGguf", _model, modelPath);
                var rawClient = new LocalLlamaChatClient(
                    modelPath: modelPath,
                    modelName: _model,
                    gpuLayers: plan.GpuLayers,
                    contextSize: plan.ContextSize,
                    batchSize: plan.BatchSize,
                    uBatchSize: plan.UBatchSize,
                    mmprojPath: visionMatch.MatchedProjectorPath,
                    logger: _logger,
                    temperature: _temperature,
                    topP: _topP,
                    repeatPenalty: _repeatPenalty,
                    frequencyPenalty: _frequencyPenalty,
                    presencePenalty: _presencePenalty,
                    penaltyCount: _penaltyCount,
                    enableCircuitBreaker: _enableRepetitionCircuitBreaker);
                _client = rawClient.AsBuilder().UseFunctionInvocation().Build();
            }
            else if (string.Equals(activeBackend, "LocalOnnxGenAi", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(activeBackend, "LocalOnnx", StringComparison.OrdinalIgnoreCase))
            {
                _activeBackend = "LocalOnnxGenAi";
                _isLocalGguf = true;
                var modelPath = section["ModelPath"] ?? string.Empty;
                var ogaDir = OnnxGenAiPathResolver.ResolveModelDirectory(modelPath);
                if (!string.IsNullOrEmpty(ogaDir))
                {
                    modelPath = ogaDir;
                }
                var rawClient = new LocalOnnxChatClient(
                    modelPath: modelPath,
                    modelName: _model,
                    logger: _logger);
                _client = rawClient.AsBuilder().UseFunctionInvocation().Build();
            }
            else
            {
                _activeBackend = "OpenAiApi";
                _isLocalGguf = false;
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    _logger.LogWarning("聊天 API Key 未配置；聊天接口将在调用时返回配置错误");
                }
                else
                {
                    _client = BuildChatClient(endpoint, apiKey, model);
                }
            }
        }

        if (_modelManager != null)
        {
            _modelManager.ChatModelSwitched += OnChatModelSwitched;
        }

        _chatIdleEvictionTimer = new System.Threading.Timer(CheckChatModelIdleEviction, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private void OnChatModelSwitched(object? sender, ModelSwitchedEventArgs e)
    {
        _logger.LogInformation("检测到本地对话模型切换事件: {ModelName} -> {ModelPath}", e.ModelName, e.ModelPath);
        ReloadConfiguration();
    }

    private IChatClient? BuildChatClient(string endpoint, string? apiKey, string model)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var sanitizingHandler = _httpMessageHandler != null
            ? new OpenAiToolCallSanitizingHandler(_httpMessageHandler)
            : new OpenAiToolCallSanitizingHandler();
        var httpClient = new HttpClient(sanitizingHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(httpClient)
        };

        var rawClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions)
            .GetChatClient(model)
            .AsIChatClient();

        return rawClient
            .AsBuilder()
            .UseFunctionInvocation()
            .Build();
    }

    /// <summary>
    /// 根据系统配置动态重载 AI 聊天客户端（支持 LocalGguf 本地模型与 OpenAiApi 远程端点双向切换）
    /// </summary>
    public void ReloadConfiguration()
    {
        if (_configManager == null) return;

        var config = _configManager.Load();
        var chatConfig = config.Chat ?? new ChatModelConfig();
        var activeBackend = chatConfig.ActiveBackend ?? "OpenAiApi";

        if (!string.IsNullOrEmpty(chatConfig.ActiveModelUrn))
        {
            var urn = ReferenceRAG.Core.Features.ModelManagement.Helpers.ModelUrn.Parse(chatConfig.ActiveModelUrn);
            if (urn.IsProvider)
            {
                activeBackend = "OpenAiApi";
                var prov = config.ModelProviders?.FirstOrDefault(p => string.Equals(p.Id, urn.ProviderId, StringComparison.OrdinalIgnoreCase));
                if (prov != null)
                {
                    chatConfig.OpenAiApi ??= new OpenAiApiChatProfile();
                    chatConfig.OpenAiApi.Endpoint = prov.BaseUrl;
                    chatConfig.OpenAiApi.ApiKey = prov.ApiKey ?? string.Empty;
                    chatConfig.OpenAiApi.Model = urn.ModelId;
                }
            }
            else if (urn.IsLocal)
            {
                activeBackend = "LocalGguf";
                chatConfig.LocalGguf ??= new LocalGgufChatProfile();
                if (string.IsNullOrWhiteSpace(chatConfig.LocalGguf.ModelName) || chatConfig.ActiveModelUrn != "local:qwen2.5-7b-instruct-q4_k_m")
                {
                    chatConfig.LocalGguf.ModelName = urn.ModelName;
                }
            }
        }

        _chatModelIdleTimeoutSeconds = chatConfig.IdleTimeoutSeconds > 0 ? chatConfig.IdleTimeoutSeconds : 300;

        _systemPrompt = string.IsNullOrWhiteSpace(chatConfig.SystemPrompt)
            ? "你是 ReferenceRAG 智能助手。"
            : chatConfig.SystemPrompt.Trim();
        _enableIntentRouting = chatConfig.EnableIntentRouting;
        _temperature = chatConfig.Temperature;
        _topP = chatConfig.TopP;
        _repeatPenalty = chatConfig.RepeatPenalty;
        _frequencyPenalty = chatConfig.FrequencyPenalty;
        _presencePenalty = chatConfig.PresencePenalty;
        _penaltyCount = chatConfig.PenaltyCount;
        _enableRepetitionCircuitBreaker = chatConfig.EnableRepetitionCircuitBreaker;

        if (string.Equals(activeBackend, "LocalGguf", StringComparison.OrdinalIgnoreCase))
        {
            _activeBackend = "LocalGguf";
            _isLocalGguf = true;
            var localGguf = chatConfig.LocalGguf ?? new LocalGgufChatProfile();
            var modelName = string.IsNullOrWhiteSpace(localGguf.ModelName) ? "Qwen2.5-7B-Instruct-GGUF" : localGguf.ModelName;
            _model = modelName;

            var modelPath = localGguf.ModelPath;
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            {
                if (_modelManager != null)
                {
                    var registered = _modelManager.GetChatModels().FirstOrDefault(m => string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase));
                    if (registered != null)
                    {
                        var resolved = ModelManager.ResolveModelFilePath(registered.LocalPath, localGguf.Variant);
                        if (!string.IsNullOrWhiteSpace(resolved))
                        {
                            modelPath = resolved;
                        }
                    }
                }
            }

            var planner = new ReferenceRAG.Core.Features.HardwareAcceleration.ChatPerformancePlanner();
            var plan = planner.PlanProfile(new ReferenceRAG.Core.Features.HardwareAcceleration.ChatPerformancePlanningRequest
            {
                ModelPath = modelPath,
                ModelName = modelName,
                UseGpu = localGguf.Acceleration?.Backend != AccelerationBackend.Cpu,
                PerformanceMode = localGguf.PerformanceMode,
                AdaptiveStrategy = localGguf.AdaptiveStrategy,
                UserContextSize = localGguf.ContextSize > 0 ? localGguf.ContextSize : null,
                UserGpuLayers = localGguf.GpuLayers >= 0 ? localGguf.GpuLayers : null,
                UserBatchSize = localGguf.BatchSize > 0 ? localGguf.BatchSize : null,
                UserUBatchSize = localGguf.UBatchSize > 0 ? localGguf.UBatchSize : null
            });

            int gpuLayers = plan.GpuLayers;
            int contextSize = plan.ContextSize;
            int batchSize = plan.BatchSize;
            int uBatchSize = plan.UBatchSize;

            float effectiveRepeatPenalty = localGguf.RepeatPenalty ?? chatConfig.RepeatPenalty;
            float effectiveFreqPenalty = localGguf.FrequencyPenalty ?? chatConfig.FrequencyPenalty;
            float effectivePresPenalty = localGguf.PresencePenalty ?? chatConfig.PresencePenalty;
            int effectivePenaltyCount = localGguf.PenaltyCount ?? chatConfig.PenaltyCount;

            _logger.LogInformation(
                "正在初始化本地 GGUF 聊天客户端: ModelName={ModelName}, Path={Path}, GpuLayers={Layers}, ContextSize={Ctx}, BatchSize={Batch}, UBatchSize={UBatch}, RepeatPenalty={RP}, FreqPenalty={FP}, PresPenalty={PP} ({Rationale})",
                modelName, modelPath, gpuLayers, contextSize, batchSize, uBatchSize, effectiveRepeatPenalty, effectiveFreqPenalty, effectivePresPenalty, plan.Rationale);
            _activeContextSize = contextSize;

            try
            {
                var visionMatch = _compositeVisionMatcher.Match("LocalGguf", modelName, modelPath);
                var rawClient = new LocalLlamaChatClient(
                    modelPath: modelPath ?? string.Empty,
                    modelName: modelName,
                    gpuLayers: gpuLayers,
                    contextSize: contextSize,
                    batchSize: batchSize,
                    uBatchSize: uBatchSize,
                    mmprojPath: visionMatch.MatchedProjectorPath,
                    logger: _logger,
                    temperature: _temperature,
                    topP: _topP,
                    repeatPenalty: effectiveRepeatPenalty,
                    frequencyPenalty: effectiveFreqPenalty,
                    presencePenalty: effectivePresPenalty,
                    penaltyCount: effectivePenaltyCount,
                    enableCircuitBreaker: _enableRepetitionCircuitBreaker);

                var newClient = rawClient
                    .AsBuilder()
                    .UseFunctionInvocation()
                    .Build();

                var oldClient = Interlocked.Exchange(ref _client, newClient);
                (oldClient as IDisposable)?.Dispose();

                _logger.LogInformation("本地 GGUF 聊天客户端装配完成并已激活: {ModelName}", modelName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "初始化本地 GGUF 聊天客户端失败: {ModelName}", modelName);
                var oldClient = Interlocked.Exchange(ref _client, null);
                (oldClient as IDisposable)?.Dispose();
            }
        }
        else if (string.Equals(activeBackend, "LocalOnnxGenAi", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(activeBackend, "LocalOnnx", StringComparison.OrdinalIgnoreCase))
        {
            _activeBackend = "LocalOnnxGenAi";
            _isLocalGguf = true;
            var localOnnx = chatConfig.LocalOnnxGenAi ?? new LocalOnnxGenAiChatProfile();
            var modelName = string.IsNullOrWhiteSpace(localOnnx.ModelName) ? "Phi-3.5-mini-instruct-onnx" : localOnnx.ModelName;
            _model = modelName;

            var modelPath = localOnnx.ModelPath;
            if (string.IsNullOrWhiteSpace(modelPath) || (!File.Exists(modelPath) && !Directory.Exists(modelPath)))
            {
                if (_modelManager != null)
                {
                    var registered = _modelManager.GetChatModels().FirstOrDefault(m => string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase));
                    if (registered != null && !string.IsNullOrWhiteSpace(registered.LocalPath))
                    {
                        var resolved = ModelManager.ResolveModelFilePath(registered.LocalPath, registered.ActiveVariantFileName);
                        modelPath = !string.IsNullOrWhiteSpace(resolved) ? resolved : registered.LocalPath;
                    }
                }
            }

            var ogaDir = OnnxGenAiPathResolver.ResolveModelDirectory(modelPath);
            if (!string.IsNullOrEmpty(ogaDir))
            {
                modelPath = ogaDir;
            }

            _logger.LogInformation(
                "正在初始化本地 ONNX 聊天客户端: ModelName={ModelName}, Path={Path}, Backend={Backend}",
                modelName, modelPath, localOnnx.Acceleration?.Backend);
            _activeContextSize = 4096;

            try
            {
                var rawClient = new LocalOnnxChatClient(
                    modelPath: modelPath ?? string.Empty,
                    modelName: modelName,
                    acceleration: localOnnx.Acceleration,
                    logger: _logger);

                var newClient = rawClient
                    .AsBuilder()
                    .UseFunctionInvocation()
                    .Build();

                var oldClient = Interlocked.Exchange(ref _client, newClient);
                (oldClient as IDisposable)?.Dispose();

                _logger.LogInformation("本地 ONNX 聊天客户端装配完成并已激活: {ModelName}", modelName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "初始化本地 ONNX 聊天客户端失败: {ModelName}", modelName);
                var oldClient = Interlocked.Exchange(ref _client, null);
                (oldClient as IDisposable)?.Dispose();
            }
        }
        else
        {
            _activeBackend = "OpenAiApi";
            _isLocalGguf = false;
            var openAiProfile = chatConfig.OpenAiApi ?? new OpenAiApiChatProfile();
            var ep = string.IsNullOrWhiteSpace(openAiProfile.Endpoint) ? "https://api.openai.com/v1" : openAiProfile.Endpoint.Trim();
            var mdl = string.IsNullOrWhiteSpace(openAiProfile.Model) ? "gpt-4o-mini" : openAiProfile.Model.Trim();
            var key = openAiProfile.ApiKey?.Trim();
            _model = mdl;
        _activeContextSize = mdl.Contains("128k", StringComparison.OrdinalIgnoreCase) || mdl.Contains("mini", StringComparison.OrdinalIgnoreCase) || mdl.Contains("gpt-4", StringComparison.OrdinalIgnoreCase) ? 128000 : 8192;
            _activeContextSize = mdl.Contains("128k", StringComparison.OrdinalIgnoreCase) || mdl.Contains("mini", StringComparison.OrdinalIgnoreCase) || mdl.Contains("gpt-4", StringComparison.OrdinalIgnoreCase) ? 128000 : 8192;

            if (string.IsNullOrWhiteSpace(key))
            {
                var oldClient = Interlocked.Exchange(ref _client, null);
                (oldClient as IDisposable)?.Dispose();
                _logger.LogWarning("AI 聊天 API Key 未配置，聊天接口将提示配置");
            }
            else
            {
                try
                {
                    var newClient = BuildChatClient(ep, key, mdl);
                    var oldClient = Interlocked.Exchange(ref _client, newClient);
                    (oldClient as IDisposable)?.Dispose();
                    _logger.LogInformation("OpenAI 兼容聊天客户端热更新成功，立即生效");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "热更新 OpenAI 聊天客户端失败");
                    var oldClient = Interlocked.Exchange(ref _client, null);
                    (oldClient as IDisposable)?.Dispose();
                }
            }
        }

        // 热重载 System One (Jev) 极速决策引擎
        ReloadSystemOne(config.SystemOne);
    }

    /// <summary>
    /// 热重载 TypeSafe AI System One (Jev) 极速认知决策引擎
    /// </summary>
    public void ReloadSystemOne(SystemOneConfig? systemOneConfig = null)
    {
        try
        {
            var fullConfig = _configManager?.Load();
            var cfg = systemOneConfig ?? fullConfig?.SystemOne;
            if (cfg != null && cfg.Enabled &&
                !string.IsNullOrWhiteSpace(cfg.ApiKey) &&
                !cfg.ApiKey.StartsWith("<", StringComparison.Ordinal))
            {
                var proxy = ReferenceRAG.Infrastructure.Features.Network.DynamicWebProxyAdapter.ResolveProxy(
                    fullConfig, cfg.ProxyPolicy, cfg.CustomProxyUrl);
                var client = new ReferenceRAG.Infrastructure.Features.Cognitive.JevSystemOneClient(
                    cfg.ApiKey,
                    cfg.BaseUrl,
                    cfg.Model,
                    _httpMessageHandler,
                    timeoutSeconds: Math.Max(3, cfg.TimeoutMs / 1000),
                    proxy: proxy);
                _jevDecisionEngine = new ReferenceRAG.Infrastructure.Features.Cognitive.JevDecisionEngine(
                    client, enabled: true, retrievalThreshold: cfg.RetrievalConfidenceThreshold);
                _logger.LogInformation("[MafChatService] Jev 决策引擎热激活成功: Endpoint={Endpoint}, Model={Model}, ProxyPolicy={ProxyPolicy}", cfg.BaseUrl, cfg.Model, cfg.ProxyPolicy);
            }
            else
            {
                _jevDecisionEngine = null;
                _logger.LogInformation("[MafChatService] Jev 决策引擎已停用或未配置 Key，降级使用基础规则路由");
            }
            _intentRouter = CompositeIntentRouter.CreateDefault(_jevDecisionEngine);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MafChatService] 热重载 Jev 决策引擎失败: {Message}", ex.Message);
            _jevDecisionEngine = null;
            _intentRouter = CompositeIntentRouter.CreateDefault(null);
        }
    }

    /// <summary>
    /// 热更新 AI 聊天配置（无需重启即时生效）
    /// </summary>
    public void UpdateConfiguration(string? endpoint, string? apiKey, string? model, string? systemPrompt)
    {
        _isLocalGguf = false;
        var ep = string.IsNullOrWhiteSpace(endpoint) ? "https://api.openai.com/v1" : endpoint.Trim();
        var mdl = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        var key = apiKey?.Trim();

        _logger.LogInformation("正在热更新 AI 聊天配置: Endpoint={Endpoint}, Model={Model}, HasKey={HasKey}",
            ep, mdl, !string.IsNullOrWhiteSpace(key));

        _model = mdl;
        _activeContextSize = mdl.Contains("128k", StringComparison.OrdinalIgnoreCase) || mdl.Contains("mini", StringComparison.OrdinalIgnoreCase) || mdl.Contains("gpt-4", StringComparison.OrdinalIgnoreCase) ? 128000 : 8192;
        _systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? "你是 ReferenceRAG 智能助手。" : systemPrompt.Trim();

        if (string.IsNullOrWhiteSpace(key))
        {
            var old = Interlocked.Exchange(ref _client, null);
            (old as IDisposable)?.Dispose();
            _logger.LogWarning("AI 聊天 API Key 已清空，聊天接口将提示配置");
            return;
        }

        try
        {
            var newClient = BuildChatClient(ep, key, mdl);
            var old = Interlocked.Exchange(ref _client, newClient);
            (old as IDisposable)?.Dispose();
            _logger.LogInformation("AI 聊天客户端热更新成功，立即生效");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "热更新 AI 聊天客户端失败");
            throw;
        }
    }

    /// <summary>刷新本地对话模型的活跃时间戳，避免 OCR 等共用底层 IChatClient 的调用被误判空闲而驱逐。</summary>
    public void TouchActivity() => _lastChatActivityUtc = DateTime.UtcNow;

    private void CheckChatModelIdleEviction(object? state)
    {
        if (!_isLocalGguf || _client == null) return;
        if (_chatModelIdleTimeoutSeconds <= 0) return;

        var lastActivityUtc = _lastChatActivityUtc;
        var llamaLast = _client.GetService<LocalLlamaChatClient>()?.LastActivityUtc;
        if (llamaLast.HasValue && llamaLast.Value > lastActivityUtc)
        {
            lastActivityUtc = llamaLast.Value;
        }
        var onnxLast = _client.GetService<LocalOnnxChatClient>()?.LastActivityUtc;
        if (onnxLast.HasValue && onnxLast.Value > lastActivityUtc)
        {
            lastActivityUtc = onnxLast.Value;
        }

        if (IsModelLoaded && (DateTime.UtcNow - lastActivityUtc).TotalSeconds >= _chatModelIdleTimeoutSeconds)
        {
            _logger.LogInformation(
                "[MafChatService] 本地对话模型已空闲超过 {Timeout} 秒，触发自动显存卸载释放...",
                _chatModelIdleTimeoutSeconds);
            UnloadModel();
        }
    }

    public void Dispose()
    {
        _chatIdleEvictionTimer?.Dispose();
        if (_modelManager != null)
        {
            _modelManager.ChatModelSwitched -= OnChatModelSwitched;
        }
        var old = Interlocked.Exchange(ref _client, null);
        (old as IDisposable)?.Dispose();
    }

    // ── 工具定义 ──────────────────────────────────────────────────────

    [Description("语义搜索知识库，返回相关笔记片段及来源元数据（文件路径、行号、refId）。适用于通用知识查询，建议扩展查询词以提高召回率。")]
    private async Task<string> SearchKnowledgeAsync(
        [Description("查询词，建议补充同义词、中英双语、相关术语以提高召回率")] string? query = null,
        [Description("返回数量，默认 10")] int topK = 10,
        [Description("检索查询词（别名）")] string? keyword = null)
    {
        var effectiveQuery = !string.IsNullOrWhiteSpace(query) ? query : keyword ?? string.Empty;
        RecordExecutedTool("SearchKnowledge");
        try
        {
            using var scope = _scopeFactory.CreateScope();

            // 优先检测是否挂载了物理知识库
            var boundKbs = _currentRequestKnowledgeBaseIds.Value;
            var kbSearch = scope.ServiceProvider.GetService<IKnowledgeBaseSearchService>();
            var catalog = scope.ServiceProvider.GetService<ICatalogStore>();

            List<string>? targetKbIds = boundKbs?.ToList();
            if ((targetKbIds == null || targetKbIds.Count == 0) && catalog != null)
            {
                var allKbs = await catalog.ListKnowledgeBasesAsync();
                targetKbIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (kbSearch != null && targetKbIds != null && targetKbIds.Count > 0)
            {
                var kbReq = new CrossKnowledgeBaseSearchRequest(
                    Query: effectiveQuery,
                    KnowledgeBaseIds: targetKbIds,
                    TopK: topK
                );
                var kbResp = await kbSearch.SearchAsync(kbReq);
                if (kbResp.Items.Count > 0)
                {
                    const int maxCharsPerChunk = 800;
                    const int maxCharsTotal = 5000;
                    var sbKb = new StringBuilder();
                    sbKb.AppendLine($"## 知识库检索结果（共 {kbResp.Items.Count} 条，耗时 {kbResp.Elapsed.TotalMilliseconds:F0}ms）\n");
                    for (int i = 0; i < kbResp.Items.Count; i++)
                    {
                        var item = kbResp.Items[i];
                        var title = Path.GetFileNameWithoutExtension(item.SourceKey);
                        var chunkHeader = $"[{i + 1}] 《{title}》\n    文件: {item.SourceKey}（分块: {item.ChunkId}，得分: {item.Score:F3}）\n    ---";
                        var content = item.Text ?? string.Empty;
                        if (content.Length > maxCharsPerChunk)
                        {
                            content = content[..maxCharsPerChunk] + "\n    ... [片段内容较长已截断]";
                        }
                        var chunkBlock = $"{chunkHeader}\n{content}\n\n";
                        if (sbKb.Length + chunkBlock.Length > maxCharsTotal)
                        {
                            sbKb.AppendLine($"... [为适配模型上下文限制，已省略剩余 {kbResp.Items.Count - i} 条较低相关度检索结果]");
                            break;
                        }
                        sbKb.Append(chunkBlock);
                    }
                    return sbKb.ToString();
                }
            }

            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            if (allowedSources is { Count: 0 }) return "当前授权范围内没有可检索的数据源。";
            var searchService = scope.ServiceProvider.GetRequiredService<ISearchService>();
            var request = new AIQueryRequest
            {
                Query = effectiveQuery,
                TopK = topK,
                Mode = scope.ServiceProvider.GetService<ConfigManager>()?.Load().Search.ChatQueryMode ?? QueryMode.HybridRerank,
                ContextWindow = 1,
                Sources = allowedSources?.ToList()
            };
            var response = await searchService.SearchAsync(request);

            if (response.Chunks.Count == 0)
                return $"知识库中未检索到与“{effectiveQuery}”相关的文档或片段。建议尝试更精确或不同的业务关键词。";

            const int maxChunkChars = 800;
            const int maxTotalChars = 5000;

            var sb = new StringBuilder();
            sb.AppendLine($"## 语义检索结果（共 {response.Chunks.Count} 条，耗时 {response.Stats.DurationMs}ms）\n");

            for (int i = 0; i < response.Chunks.Count; i++)
            {
                var c = response.Chunks[i];
                var title = c.Title ?? Path.GetFileNameWithoutExtension(c.FilePath);
                var heading = string.IsNullOrEmpty(c.HeadingPath) ? "" : $" > {c.HeadingPath}";
                var chunkHeader = $"[{i + 1}] 《{title}》{heading}\n    文件: {c.FilePath}（行 {c.StartLine}-{c.EndLine}，refId: {c.RefId}，score: {c.Score:F3}）\n    ---";

                var content = c.Content ?? string.Empty;
                if (content.Length > maxChunkChars)
                {
                    content = content[..maxChunkChars] + $"\n    ... [片段内容较长已截断，如需完整正文可调用 DrillDownChunk(refId: \"{c.RefId}\")]";
                }

                var chunkBlock = $"{chunkHeader}\n{content}\n\n";
                if (sb.Length + chunkBlock.Length > maxTotalChars)
                {
                    sb.AppendLine($"... [为适配模型上下文限制，已省略剩余 {response.Chunks.Count - i} 条较低相关度检索结果]");
                    break;
                }

                sb.Append(chunkBlock);
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SearchKnowledge 失败: {Query}", effectiveQuery);
            return $"搜索失败：{ex.Message}";
        }
    }

    [Description("按 refId 展开某个检索结果的完整上下文，适用于 SearchKnowledge 返回内容被截断时。")]
    private async Task<string> DrillDownChunkAsync(
        [Description("来自 SearchKnowledge 旧库结果的 refId（可选）。KB 结果请改用 chunkId + knowledgeBaseId")] string? refId = null,
        [Description("原始查询词（可选，旧库展开时使用）")] string? query = null,
        [Description("上下文扩展窗口大小，默认 2")] int expandContext = 2,
        [Description("知识库切片 ID（可选）。若 SearchKnowledge 结果来自知识库，请传 chunkId 与其所属 knowledgeBaseId")] string? chunkId = null,
        [Description("知识库 ID（可选）。与 chunkId 同时提供时优先走物理知识库展开")] string? knowledgeBaseId = null)
    {
        RecordExecutedTool("DrillDownChunk");
        try
        {
            using var scope = _scopeFactory.CreateScope();

            // 状态机：显式尝试物理知识库 → 旧库 → 明确失败，杜绝「静默返回空」。
            var resolution = ResolveKbTarget(scope.ServiceProvider, knowledgeBaseId, chunkId, refId);
            if (resolution.KbId != null && resolution.ChunkId != null)
            {
                var kbService = scope.ServiceProvider.GetService<IKnowledgeBaseService>();
                if (kbService != null)
                {
                    var chunk = await kbService.GetChunkByIdAsync(resolution.KbId, resolution.ChunkId);
                    if (chunk != null)
                    {
                        return $"## 展开内容（知识库 {resolution.KbId}，切片 {chunk.Id}，文档 {chunk.DocumentSourceKey}）\n\n{chunk.Text}";
                    }
                    return $"知识库 {resolution.KbId} 中不存在切片 {resolution.ChunkId}。若该 refId 来自旧库检索结果，请改用 refId 参数重试。";
                }
            }

            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            if (allowedSources is { Count: 0 }) return "当前授权范围内没有可检索的数据源。";

            if (string.IsNullOrWhiteSpace(refId))
                return resolution.Hint ?? "未提供 refId/chunkId，无法展开。请用 SearchKnowledge 检索后按其返回的 chunkId 与 knowledgeBaseId 调用。";

            var searchService = scope.ServiceProvider.GetRequiredService<ISearchService>();
            var response = await searchService.DrillDownAsync(new DrillDownRequest
            {
                Query = query ?? string.Empty,
                RefIds = [refId],
                ExpandContext = expandContext,
                Mode = scope.ServiceProvider.GetService<ConfigManager>()?.Load().Search.ChatQueryMode,
                Sources = allowedSources?.ToList()
            });

            if (!string.IsNullOrWhiteSpace(response.FullContext))
                return $"## 展开内容（refId: {refId}）\n\n{response.FullContext}";

            return resolution.Hint ?? "未能展开该片段内容（该 refId 可能来自已停止写入的旧索引，建议先用 SearchKnowledge 重新检索）。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DrillDown 失败: {RefId}", refId);
            return $"展开失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 解析切片所属知识库（状态机：KbExplicit → KbPrefixProbe → LegacyExpected → Unknown）。
    /// KB 分块 ID 采用 GUID 格式，此处仅做格式判别与显式参数优先，不做跨库全量扫描以免拖慢对话。
    /// </summary>
    private static (string? KbId, string? ChunkId, string? Hint) ResolveKbTarget(
        IServiceProvider services, string? knowledgeBaseId, string? chunkId, string? refId)
    {
        if (!string.IsNullOrWhiteSpace(knowledgeBaseId) && !string.IsNullOrWhiteSpace(chunkId))
            return (knowledgeBaseId, chunkId, null);

        if (!string.IsNullOrWhiteSpace(knowledgeBaseId))
            return (knowledgeBaseId, string.IsNullOrWhiteSpace(chunkId) ? refId : chunkId, null);

        if (!string.IsNullOrWhiteSpace(chunkId) && !string.IsNullOrWhiteSpace(refId) && chunkId != refId)
            return (null, null, "chunkId 与 refId 不一致且未提供 knowledgeBaseId，无法判定所属知识库。");
        return (null, null, null);
    }

    [Description("BM25 关键词精确搜索，适用于错误码、API 名称、变量名、精确术语等场景。")]
    private async Task<string> BM25SearchAsync(
        [Description("精确关键词")] string? keyword = null,
        [Description("返回数量，默认 10")] int topK = 10,
        [Description("检索关键词（别名）")] string? query = null)
    {
        var effectiveKeyword = !string.IsNullOrWhiteSpace(keyword) ? keyword : query ?? string.Empty;
        RecordExecutedTool("BM25Search");
        try
        {
            if (string.IsNullOrWhiteSpace(effectiveKeyword)) return "搜索关键词不能为空。";
            using var scope = _scopeFactory.CreateScope();

            // 优先检索挂载的物理知识库
            var boundKbs = _currentRequestKnowledgeBaseIds.Value;
            var kbSearch = scope.ServiceProvider.GetService<IKnowledgeBaseSearchService>();
            var catalog = scope.ServiceProvider.GetService<ICatalogStore>();

            List<string>? targetKbIds = boundKbs?.ToList();
            if ((targetKbIds == null || targetKbIds.Count == 0) && catalog != null)
            {
                var allKbs = await catalog.ListKnowledgeBasesAsync();
                targetKbIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (kbSearch != null && targetKbIds != null && targetKbIds.Count > 0)
            {
                var kbReq = new CrossKnowledgeBaseSearchRequest(
                    Query: effectiveKeyword,
                    KnowledgeBaseIds: targetKbIds,
                    TopK: topK,
                    UseLexicalTokenizer: true
                );
                var kbResp = await kbSearch.SearchAsync(kbReq);
                if (kbResp.Items.Count > 0)
                {
                    var entries = kbResp.Items.Select((c, i) => $"[{i + 1}] 《{Path.GetFileNameWithoutExtension(c.SourceKey)}》\n    文件: {c.SourceKey}（分块: {c.ChunkId}，得分: {c.Score:F3}）\n{(c.Text.Length > 800 ? c.Text[..800] : c.Text)}");
                    var output = string.Join("\n\n", entries);
                    return output.Length > 5000 ? output[..5000] : output;
                }
            }

            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            if (allowedSources is { Count: 0 }) return "当前授权范围内没有可检索的数据源。";
            var configManager = scope.ServiceProvider.GetRequiredService<ConfigManager>();
            var config = configManager.Load();
            if (config.Search.ChatQueryMode == QueryMode.Lexical)
            {
                var search = scope.ServiceProvider.GetRequiredService<ISearchService>();
                var response = await search.SearchAsync(new AIQueryRequest
                {
                    Query = effectiveKeyword, TopK = topK, Mode = QueryMode.Lexical, EnableRerank = false,
                    Sources = allowedSources?.ToList()
                });
                if (response.Chunks.Count == 0) return $"未找到关键词「{effectiveKeyword}」的匹配内容。";
                var entries = response.Chunks.Select((c, i) => $"[{i + 1}] {c.Title ?? c.FilePath}（行 {c.StartLine}-{c.EndLine}）\n{(c.Content.Length > 800 ? c.Content[..800] : c.Content)}");
                var output = string.Join("\n\n", entries);
                return output.Length > 5000 ? output[..5000] : output;
            }

            var bm25Store = scope.ServiceProvider.GetRequiredService<IBM25Store>();
            var vectorStore = scope.ServiceProvider.GetRequiredService<IVectorStore>();
            var enabledSources = config.Sources
                .Where(s => s.Enabled)
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allowedSources != null) enabledSources.IntersectWith(allowedSources);

            if ((config.Sources.Count > 0 || allowedSources != null) && enabledSources.Count == 0)
                return $"未找到关键词「{effectiveKeyword}」的匹配内容（所有数据源均已停用）。";

            var results = await bm25Store.SearchAsync(effectiveKeyword, topK * 2);

            var filteredResults = new List<BM25SearchResult>();
            if (config.Sources.Count > 0 || allowedSources != null)
            {
                foreach (var item in results)
                {
                    var chunk = await vectorStore.GetChunkAsync(item.ChunkId);
                    if (chunk != null)
                    {
                        var file = await vectorStore.GetFileAsync(chunk.FileId);
                        if (file != null && !string.IsNullOrEmpty(file.Source) && enabledSources.Contains(file.Source))
                        {
                            filteredResults.Add(item);
                            if (filteredResults.Count >= topK) break;
                        }
                    }
                }
            }
            else
            {
                filteredResults = results.Take(topK).ToList();
            }

            if (filteredResults.Count == 0)
                return $"未找到关键词「{keyword}」的匹配内容。";

            const int maxChunkChars = 800;
            const int maxTotalChars = 5000;
            var sb = new StringBuilder();
            sb.AppendLine($"## BM25 精确检索（词：{keyword}）\n");
            int idx = 1;
            for (int i = 0; i < filteredResults.Count; i++)
            {
                var item = filteredResults[i];
                var header = $"[{idx++}] score: {item.Score:F2}\n";
                var content = item.Content ?? string.Empty;
                if (content.Length > maxChunkChars)
                {
                    content = content[..maxChunkChars] + "\n... [内容过长已截断]";
                }
                var itemBlock = $"{header}{content}\n\n";
                if (sb.Length + itemBlock.Length > maxTotalChars)
                {
                    sb.AppendLine($"... [已省略剩余 {filteredResults.Count - i} 条检索结果以适配上下文限制]");
                    break;
                }
                sb.Append(itemBlock);
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "BM25Search 失败: {Keyword}", effectiveKeyword);
            return $"BM25 搜索失败：{ex.Message}";
        }
    }

    [Description("按笔记标题关键词查找知识图谱节点，返回节点 ID 和标题，可用于后续 GetFileStructure 或 ReadFileContent。")]
    private async Task<string> SearchNoteByTitleAsync(
        [Description("笔记标题关键词")] string titleQuery,
        [Description("返回数量，默认 10")] int limit = 10)
    {
        RecordExecutedTool("SearchNoteByTitle");
        try
        {
            if (string.IsNullOrWhiteSpace(titleQuery)) return "笔记标题关键词不能为空。";
            using var scope = _scopeFactory.CreateScope();

            // 优先在挂载的物理知识库图谱中按标题检索
            var boundKbs = _currentRequestKnowledgeBaseIds.Value;
            var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
            var catalog = scope.ServiceProvider.GetService<ICatalogStore>();

            List<string>? targetKbIds = boundKbs?.ToList();
            if ((targetKbIds == null || targetKbIds.Count == 0) && catalog != null)
            {
                var allKbs = await catalog.ListKnowledgeBasesAsync();
                targetKbIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (kbStorage != null && targetKbIds != null && targetKbIds.Count > 0)
            {
                var matchedNodes = new List<GraphNode>();
                foreach (var kbId in targetKbIds)
                {
                    if (!await kbStorage.ExistsAsync(kbId)) continue;
                    await using var lease = await kbStorage.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly);
                    var kbNodes = await lease.Store.GraphStore.SearchNodesAsync(titleQuery, limit);
                    matchedNodes.AddRange(kbNodes);
                }
                if (matchedNodes.Count > 0)
                {
                    var lines = matchedNodes.Take(limit).Select((n, i) => $"[{i + 1}] ID: {n.Id} | 标题: 《{n.Title}》 | 类型: {n.Type}");
                    return $"## 知识库图谱匹配节点（共 {matchedNodes.Count} 条）\n" + string.Join("\n", lines);
                }
            }

            if (scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources() != null)
                return "受限数据源授权下请使用词法检索查找笔记。";
            var configManager = scope.ServiceProvider.GetRequiredService<ConfigManager>();

            var config = configManager.Load();
            if (!config.Indexing.EmbeddingEnabled || config.Search.EnableLexical ||
                LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db")))
                return "当前图谱可能未同步，请使用词法检索查找笔记。";
            var graphStore = scope.ServiceProvider.GetRequiredService<IGraphStore>();
            var vectorStore = scope.ServiceProvider.GetRequiredService<IVectorStore>();
            var enabledSources = config.Sources
                .Where(s => s.Enabled)
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (config.Sources.Count > 0 && enabledSources.Count == 0)
                return $"未找到标题含「{titleQuery}」的笔记节点（所有数据源均已停用）。";

            limit = Math.Clamp(limit, 1, 50);
            var nodes = await graphStore.SearchNodesAsync(titleQuery, limit * 2);

            var filteredNodes = new List<GraphNode>();
            if (config.Sources.Count > 0)
            {
                var paths = nodes.Select(n =>
                {
                    var hashIdx = n.Id.IndexOf('#');
                    return hashIdx >= 0 ? n.Id[..hashIdx] : n.Id;
                }).Distinct().ToList();

                var files = (await vectorStore.GetFilesByPathsAsync(paths))
                    .Where(f => !string.IsNullOrEmpty(f.Source) && enabledSources.Contains(f.Source))
                    .ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);

                foreach (var node in nodes)
                {
                    var hashIdx = node.Id.IndexOf('#');
                    var p = hashIdx >= 0 ? node.Id[..hashIdx] : node.Id;
                    if (files.ContainsKey(p))
                    {
                        filteredNodes.Add(node);
                        if (filteredNodes.Count >= limit) break;
                    }
                }
            }
            else
            {
                filteredNodes = nodes.Take(limit).ToList();
            }

            if (filteredNodes.Count == 0)
                return $"未找到标题含「{titleQuery}」的笔记节点。";

            var sb = new StringBuilder();
            sb.AppendLine($"## 图谱节点搜索（标题：{titleQuery}）");
            sb.AppendLine();
            foreach (var node in filteredNodes)
            {
                sb.AppendLine($"- 《{node.Title}》  类型: {node.Type}");
                sb.AppendLine($"  ID: {node.Id}");
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SearchNoteByTitle 失败: {Query}", titleQuery);
            return $"图谱搜索失败：{ex.Message}";
        }
    }

    [Description("获取文件的章节目录结构（标题 + 行号范围），不含正文，用于规划后续精准读取。不传 filePaths 时返回当前知识库的目录树。文件路径用逗号分隔，单次最多 20 个。")]
    private async Task<string> GetFileStructureAsync(
        [Description("文件绝对路径列表，多个路径用英文逗号分隔。留空则返回当前挂载知识库的目录树与连接器路径")] string? filePaths = null)
    {
        RecordExecutedTool("GetFileStructure");
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var paths = (filePaths ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (paths.Length == 0)
                return await BuildKnowledgeBaseTreeAsync(scope.ServiceProvider);
            if (paths.Length > 20) return "单次最多查询 20 个文件。";

            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            var configManager = scope.ServiceProvider.GetRequiredService<ConfigManager>();

            var config = configManager.Load();
            var enabledSources = config.Sources
                .Where(s => s.Enabled)
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allowedSources != null) enabledSources.IntersectWith(allowedSources);

            var sb = new StringBuilder();
            sb.AppendLine("## 文件章节结构");
            sb.AppendLine();

            foreach (var rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains(".."))
                {
                    sb.AppendLine($"- {rawPath}: 路径无效");
                    continue;
                }

                var normalizedPath = Path.GetFullPath(rawPath);
                var (file, chunks) = await GetChatDocumentAsync(scope.ServiceProvider, config, normalizedPath, allowedSources);

                if (file == null)
                {
                    var kbHint = await TryResolveKnowledgeBaseDocumentAsync(scope.ServiceProvider, normalizedPath);
                    sb.AppendLine($"- {rawPath}: {kbHint ?? "文件未被索引"}");
                    continue;
                }

                if ((config.Sources.Count > 0 || allowedSources != null) && (!enabledSources.Contains(file.Source ?? "")))
                {
                    sb.AppendLine($"- {rawPath}: 文件所属数据源已停用");
                    continue;
                }

                sb.AppendLine($"### {(string.IsNullOrEmpty(file.Title) ? file.Path : file.Title)}");
                sb.AppendLine($"路径: {file.Path}");
                foreach (var chunk in chunks)
                {
                    sb.AppendLine($"  - {chunk.HeadingPath}（行 {chunk.StartLine}-{chunk.EndLine}）");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetFileStructure 失败");
            return $"获取文件结构失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 无文件路径时的目录树分支：读物理知识库的连接器与目录层级。
    /// 旧实现直接返回「不能为空」，模型拿不到任何真实结构就自行编造目录树（真机实测出现虚构的 React/Python 工程树）。
    /// </summary>
    private async Task<string> BuildKnowledgeBaseTreeAsync(IServiceProvider services)
    {
        var kbService = services.GetService<IKnowledgeBaseService>();
        if (kbService == null) return "文件路径列表不能为空。";

        var boundKbs = _currentRequestKnowledgeBaseIds.Value;
        var targetIds = boundKbs is { Count: > 0 }
            ? boundKbs.ToList()
            : (await kbService.ListKnowledgeBasesAsync()).Where(k => k.Enabled).Select(k => k.Id).ToList();
        if (targetIds.Count == 0) return "当前没有已启用的知识库，无法列出目录结构。";

        var kbs = (await kbService.ListKnowledgeBasesAsync()).ToDictionary(k => k.Id);
        var sb = new StringBuilder();
        sb.AppendLine("## 知识库目录树");
        sb.AppendLine();

        foreach (var kbId in targetIds)
        {
            if (!kbs.TryGetValue(kbId, out var kb)) continue;

            var connectors = await kbService.GetConnectorsAsync(kbId);
            sb.AppendLine($"### {kb.Name}（knowledgeBaseId: {kb.Id}）");

            if (connectors.Count == 0)
            {
                sb.AppendLine("  （无连接器）");
                sb.AppendLine();
                continue;
            }

            foreach (var conn in connectors)
            {
                sb.AppendLine($"- 连接器 {conn.Id}：{conn.TargetPath}"
                    + $"（{conn.DocumentCount} 篇文档 / {conn.ChunkCount} 切片，{(conn.Enabled ? "启用" : "停用")}）");
            }

            var paths = await kbService.GetPathsAsync([kbId]);
            foreach (var src in paths.Sources)
            {
                sb.AppendLine($"  - {src.Name}：{src.RootPath}");
                foreach (var folder in src.Folders)
                {
                    sb.AppendLine($"    - {folder}");
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("如需查看某个文件的具体章节与行号，请把该文件的绝对路径传给 filePaths。");
        return sb.ToString();
    }

    [Description("按行范围精准读取文件内容。startLine=0 且 endLine=0 时读取全文。建议先用 GetFileStructure 确认目标章节行号再调用。")]
    private async Task<string> ReadFileContentAsync(
        [Description("文件绝对路径")] string filePath,
        [Description("起始行，0 表示从头")] int startLine = 0,
        [Description("结束行，0 表示到末尾")] int endLine = 0)
    {
        RecordExecutedTool("ReadFileContent");
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains(".."))
                return "文件路径无效。";

            if (startLine < 0 || endLine < 0)
                return "startLine / endLine 不能为负数。";

            if (startLine > 0 && endLine > 0 && startLine > endLine)
                return $"startLine ({startLine}) 不能大于 endLine ({endLine})。";

            using var scope = _scopeFactory.CreateScope();
            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            var configManager = scope.ServiceProvider.GetRequiredService<ConfigManager>();

            var config = configManager.Load();
            var enabledSources = config.Sources
                .Where(s => s.Enabled)
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allowedSources != null) enabledSources.IntersectWith(allowedSources);

            var normalizedPath = Path.GetFullPath(filePath);
            var (file, allChunks) = await GetChatDocumentAsync(scope.ServiceProvider, config, normalizedPath, allowedSources);

            if (file == null)
            {
                // KB 文档的 Locator 不在 config.Sources 下，故 GetChatDocumentAsync 必然落空。
                // 这里显式给出可执行的下一步，而不是让模型以为「文件不存在」。
                var kbHint = await TryResolveKnowledgeBaseDocumentAsync(scope.ServiceProvider, normalizedPath);
                return kbHint ?? "文件未被索引。";
            }

            if ((config.Sources.Count > 0 || allowedSources != null) && (!enabledSources.Contains(file.Source ?? "")))
                return "该文件所属数据源已停用，无法读取内容。";

            var filtered = allChunks.OrderBy(c => c.ChunkOrder);
            var hasRange = startLine > 0 || endLine > 0;
            if (hasRange)
            {
                var start = startLine > 0 ? startLine : 1;
                var end = endLine > 0 ? endLine : int.MaxValue;
                filtered = filtered.Where(c => c.StartLine <= end && c.EndLine >= start)
                                   .OrderBy(c => c.ChunkOrder);
            }

            const int maxFileChars = 6000;
            var sb = new StringBuilder();
            foreach (var chunk in filtered)
            {
                var text = chunk.Content ?? string.Empty;
                if (sb.Length + text.Length > maxFileChars)
                {
                    var remain = Math.Max(0, maxFileChars - sb.Length);
                    if (remain > 100)
                    {
                        sb.AppendLine(text[..remain]);
                    }
                    sb.AppendLine("\n... [为保护模型上下文窗口，已截断后续内容。建议传入具体的 startLine 与 endLine 分段精准读取]");
                    break;
                }
                sb.AppendLine(text);
            }

            return sb.Length == 0 ? "未读取到内容。" : sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReadFileContent 失败: {Path}", filePath);
            return $"读取文件失败：{ex.Message}";
        }
    }

    private static async Task<(FileRecord? File, IReadOnlyList<ChunkRecord> Chunks)> GetChatDocumentAsync(
        IServiceProvider services, ObsidianRagConfig config, string path, IReadOnlyList<string>? allowedSources)
    {
        var lexical = config.Search.EnableLexical && config.Search.ChatQueryMode == QueryMode.Lexical;
        FileRecord? file;
        if (lexical)
        {
            var sources = config.Sources.Where(s => s.Enabled &&
                (allowedSources == null || allowedSources.Contains(s.Name, StringComparer.OrdinalIgnoreCase))).Select(s => s.Name);
            var scope = new LexicalSearchScope(sources, fileAllowed: f => ChatFileIsAllowed(config, f, allowedSources));
            var result = await services.GetRequiredService<LexicalIndexCoordinator>().ReadAuthorizedFileAsync(path, scope);
            var latest = services.GetRequiredService<ConfigManager>().Load();
            var currentGrants = services.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            if (result.File != null && (!ChatFileIsAllowed(latest, result.File, allowedSources) ||
                                        !ChatFileIsAllowed(latest, result.File, currentGrants)))
                return (null, Array.Empty<ChunkRecord>());
            return (result.File, result.Chunks.OrderBy(c => c.ChunkOrder).ToList());
        }
        else
        {
            if (!config.Indexing.EmbeddingEnabled || config.Search.EnableLexical ||
                LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db")))
                throw new SearchCapabilityException("vector_index_incomplete", "旧原文索引可能过期，请使用词法检索模式。");
            file = await services.GetRequiredService<IVectorStore>().GetFileByPathAsync(path);
        }
        if (file == null) return (null, Array.Empty<ChunkRecord>());
        if (!ChatFileIsAllowed(config, file, allowedSources))
            return (null, Array.Empty<ChunkRecord>());
        var chunks = await services.GetRequiredService<IVectorStore>().GetChunksByFileAsync(file.Id);
        var latestConfig = services.GetRequiredService<ConfigManager>().Load();
        var latestGrants = services.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
        if (!ChatFileIsAllowed(latestConfig, file, allowedSources) || !ChatFileIsAllowed(latestConfig, file, latestGrants))
            return (null, Array.Empty<ChunkRecord>());
        return (file, chunks.OrderBy(c => c.ChunkOrder).ToList());
    }

    /// <summary>
    /// KB 文档兜底：文件路径不在 config.Sources 时，检查它是否属于某个物理知识库的文档 Locator。
    /// 命中则返回可执行指引（含 knowledgeBaseId 与 documentId），供模型改用 KB 展开。
    /// 检索复用 GetDocumentsAsync 的 source_key/locator LIKE 过滤，避免全库扫描。
    /// </summary>
    private static async Task<string?> TryResolveKnowledgeBaseDocumentAsync(IServiceProvider services, string normalizedPath)
    {
        var kbService = services.GetService<IKnowledgeBaseService>();
        if (kbService == null) return null;

        try
        {
            var kbs = await kbService.ListKnowledgeBasesAsync();
            if (kbs.Count == 0) return null;

            var fileName = Path.GetFileName(normalizedPath);
            foreach (var kb in kbs.Where(k => k.Enabled))
            {
                var (documents, _) = await kbService.GetDocumentsAsync(kb.Id, page: 1, pageSize: 20, search: fileName);
                var hit = documents.FirstOrDefault(d =>
                    string.Equals(d.Locator, normalizedPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeSlashes(d.Locator), NormalizeSlashes(normalizedPath), StringComparison.OrdinalIgnoreCase));
                if (hit == null) continue;

                return $"该文件属于知识库「{kb.Name}」（knowledgeBaseId: {kb.Id}，documentId: {hit.Id}），不在旧索引中。\n"
                     + "请改用 knowledgeBaseId + documentId 读取内容（或先 SearchKnowledge 检索该库）。";
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeSlashes(string? path) =>
        path?.Replace('\\', '/');

    private static bool ChatFileIsAllowed(ObsidianRagConfig config, FileRecord file, IReadOnlyList<string>? allowedSources)
    {
        var source = IndexService.FindLexicalSource(Path.GetFullPath(file.Path), config.Sources);
        return source != null && source.Enabled && string.Equals(source.Name, file.Source, StringComparison.OrdinalIgnoreCase) &&
            (allowedSources == null || allowedSources.Contains(source.Name, StringComparer.OrdinalIgnoreCase)) &&
            IndexService.IsLexicalPathAllowed(file.Path, source);
    }

    [Description("获取知识库当前索引状态：向量分块总数、BM25 文档总数。")]
    private async Task<string> GetIndexStatusAsync()
    {
        RecordExecutedTool("GetIndexStatus");
        try
        {
            using var scope = _scopeFactory.CreateScope();

            var boundKbs = _currentRequestKnowledgeBaseIds.Value;
            var kbStorage = scope.ServiceProvider.GetService<IKnowledgeBaseStorageManager>();
            var catalog = scope.ServiceProvider.GetService<ICatalogStore>();

            List<string>? targetKbIds = boundKbs?.ToList();
            if ((targetKbIds == null || targetKbIds.Count == 0) && catalog != null)
            {
                var allKbs = await catalog.ListKnowledgeBasesAsync();
                targetKbIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (kbStorage != null && targetKbIds != null && targetKbIds.Count > 0)
            {
                var kbService = scope.ServiceProvider.GetService<IKnowledgeBaseService>();
                var names = kbService != null
                    ? (await kbService.ListKnowledgeBasesAsync()).ToDictionary(k => k.Id, k => k.Name)
                    : new Dictionary<string, string>();

                var sbKb = new StringBuilder("挂载知识库（共 " + targetKbIds.Count + " 个库）：");
                long totalChunks = 0;
                long totalVectors = 0;
                foreach (var kbId in targetKbIds)
                {
                    if (!await kbStorage.ExistsAsync(kbId)) continue;
                    await using var lease = await kbStorage.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly);
                    // 纯词法库没有向量（ActiveVectorCount=0），只看向量会把「已就绪」误报成「空」。
                    var lexical = await lease.Store.GetLexicalStatsAsync();
                    var manifest = await lease.Store.GetManifestAsync();
                    totalChunks += lexical.TotalChunks;
                    totalVectors += manifest.ActiveVectorCount;
                    var label = names.TryGetValue(kbId, out var name) ? name : kbId;
                    sbKb.Append($"\n- {label}（{kbId}）：{lexical.TotalChunks} 个分块（{lexical.TotalDocuments} 篇文档），{manifest.ActiveVectorCount} 个向量");
                }
                return sbKb.Append($"\n合计：{totalChunks} 个分块，{totalVectors} 个向量。").ToString();
            }

            if (scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources() != null)
                return "受限数据源授权下不提供全局索引统计。";
            var vectorStore = scope.ServiceProvider.GetRequiredService<IVectorStore>();
            var bm25Store = scope.ServiceProvider.GetRequiredService<IBM25Store>();
            var vectorStats = await vectorStore.GetVectorStatsAsync();
            var bm25Stats = await bm25Store.GetStatsAsync();
            return $"向量索引：{vectorStats.Sum(v => v.VectorCount)} 个分块；BM25 索引：{bm25Stats.TotalDocuments} 个文档";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetIndexStatus 失败");
            return $"获取状态失败：{ex.Message}";
        }
    }

    [Description("获取当前智能助手内置已挂载的所有工具清单与功能描述。")]
    private Task<string> GetAvailableToolsAsync()
    {
        RecordExecutedTool("GetAvailableTools");
        var sb = new StringBuilder();
        sb.AppendLine("当前 ReferenceRAG 智能助手已就绪并挂载以下工具：");
        int idx = 1;
        foreach (var tool in _tools)
        {
            if (tool is AIFunction func)
            {
                sb.AppendLine($"{idx}. **`{func.Name}`**：{func.Description}");
                idx++;
            }
        }
        sb.AppendLine();
        sb.AppendLine("您可以在提问中直接指示相应操作（如“搜索知识库关于 Docker 的笔记”、“查看知识库文件结构”、“查询索引状态”），系统将自动为您调度执行。");
        return Task.FromResult(sb.ToString());
    }

    // ── 会话管理 ──────────────────────────────────────────────────────

    public string CreateSession()
    {
        RemoveExpiredSessions();
        _lastChatActivityUtc = DateTime.UtcNow;
        while (_sessions.Count >= _maxSessions)
        {
            var oldest = _sessions.MinBy(item => item.Value.LastAccessUtc);
            if (oldest.Key is null || !_sessions.TryRemove(oldest.Key, out _)) break;
        }

        var sessionId = Guid.NewGuid().ToString("N");
        _sessions[sessionId] = new ChatSession([new ChatMessage(ChatRole.System, _systemPrompt)], _timeProvider.GetUtcNow());
        return sessionId;
    }

    public bool DeleteSession(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public IReadOnlyList<string> GetToolDescriptions()
    {
        return _tools.Select(t =>
        {
            var func = t as AIFunction;
            return func != null ? $"{func.Name}（{func.Description?.Split('。')[0] ?? ""}）" : "";
        }).Where(s => !string.IsNullOrEmpty(s)).ToList();
    }

    public IAsyncEnumerable<SseEvent> StreamAsync(
        string sessionId,
        string userMessage,
        CancellationToken ct = default)
        => StreamAsync(sessionId, userMessage, null, null, ct);

    public IAsyncEnumerable<SseEvent> StreamAsync(
        string sessionId,
        string userMessage,
        IReadOnlyList<string>? images,
        CancellationToken ct = default)
        => StreamAsync(sessionId, userMessage, images, null, ct);

    public async IAsyncEnumerable<SseEvent> StreamAsync(
        string sessionId,
        string userMessage,
        IReadOnlyList<string>? images,
        IReadOnlyList<string>? knowledgeBaseIds,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        _currentRequestKnowledgeBaseIds.Value = knowledgeBaseIds;
        var client = _client;
        if (client is null)
        {
            var msg = _isLocalGguf
                ? "本地聊天模型未就绪或未找到模型文件，请在设置中检查模型配置"
                : "聊天 API Key 未配置，请在项目设置中配置 Chat ApiKey 后使用";
            yield return new SseEvent("error", Message: msg);
            yield return new SseEvent("done");
            yield break;
        }

        // 校验输入图像列表安全合规性与当前模型多模态能力
        if (images != null && images.Count > 0)
        {
            var caps = GetCapabilities();
            if (!caps.SupportsVision)
            {
                var warnBadge = $"> ⚠️ **【多模态提示】** 当前加载的模型【{_model}】为纯语言模型（LLM），未挂载多模态视觉投影器（mmproj），无法直接识别图像。本次回答已安全降级，将优先基于您的提问文字与知识库内容为您解答。\n\n";
                yield return new SseEvent("text", Delta: warnBadge);
                // 传 null 避免在提示词中拼接误导小模型的图像标记，防止小模型产生“无法访问外部图像”的幻觉解释
                images = null;
            }
            else
            {
                var (valid, validationErr) = _multimodalAdapter.ValidateImages(images);
                if (!valid)
                {
                    yield return new SseEvent("error", Message: validationErr ?? "图片校验失败");
                    yield return new SseEvent("done");
                    yield break;
                }
            }
        }

        RemoveExpiredSessions();
        _currentRequestExecutedTools.Value = new List<string>();
        _lastChatActivityUtc = DateTime.UtcNow;
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            yield return new SseEvent("error", Message: "会话不存在，请创建新会话");
            yield return new SseEvent("done");
            yield break;
        }

        // 状态机全生命周期初始化（借鉴 MAF 工作流与状态机模式 State Machine Pattern）
        var turnContext = new ChatTurnContext
        {
            SessionId = sessionId,
            UserMessage = userMessage
        };
        var fsm = new ToolCallingExecutionStateMachine(turnContext);

        session.LastAccessUtc = _timeProvider.GetUtcNow();
        List<ChatMessage> history;
        lock (session.Messages)
        {
            session.Messages.Add(_multimodalAdapter.AdaptUserMessage(userMessage, images));
            TrimHistory(session.Messages);
            history = [.. session.Messages];
        }

        // 1. 前置意图路由阶段 (Routing State)
        fsm.TransitionTo(ChatTurnState.Routing, "评估前置意图路由先验分流");
        RoutingDecision decision;
        IList<AITool> selectedTools;

        if (_enableIntentRouting)
        {
            decision = await (_intentRouter ?? CompositeIntentRouter.Default).RouteAsync(userMessage, _tools, ct);
            if (!decision.Handled && decision.Reason.Contains("闲聊模式", StringComparison.OrdinalIgnoreCase))
            {
                selectedTools = Array.Empty<AITool>();
            }
            else
            {
                var toolStrategy = new IntentAdaptiveToolSelectionStrategy();
                selectedTools = toolStrategy.SelectTools(userMessage, _tools, decision, GetCapabilities());
            }
        }
        else
        {
            decision = RoutingDecision.Unhandled("Disabled", "意图识别已在设置中关闭");
            var toolStrategy = new AllToolsSelectionStrategy();
            selectedTools = toolStrategy.SelectTools(userMessage, _tools, decision, GetCapabilities());
        }

        turnContext.RoutingDecision = decision;

        var options = new ChatOptions
        {
            Tools = [.. selectedTools],
            MaxOutputTokens = 4096,
            Temperature = _temperature,
            TopP = _topP,
            FrequencyPenalty = _frequencyPenalty,
            PresencePenalty = _presencePenalty,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["RepeatPenalty"] = _repeatPenalty,
                ["PenaltyCount"] = _penaltyCount,
                ["EnableRepetitionCircuitBreaker"] = _enableRepetitionCircuitBreaker
            }
        };
        var responseText = new StringBuilder();
        var streamedBadge = false;

        // 3. 确定性直接工具分发（若前置意图路由直接决断，如搜索前缀、GetIndexStatus 等）
        if (decision is { Handled: true, FunctionName: not null } &&
            _tools.OfType<AIFunction>().FirstOrDefault(f => f.Name.Equals(decision.FunctionName, StringComparison.OrdinalIgnoreCase)) is { } targetFunc)
        {
            fsm.TransitionTo(ChatTurnState.DirectToolExecuting, $"前置确定性命中工具 {decision.FunctionName}");
            fsm.TransitionTo(ChatTurnState.ToolExecuting, $"服务端直接执行分发工具 {decision.FunctionName}");
            turnContext.ExecutedTools.Add(decision.FunctionName);
            RecordExecutedTool(decision.FunctionName);

            var directBadge = $"> 🔧 **已执行工具**: `{decision.FunctionName}`\n\n";
            responseText.Append(directBadge);
            yield return new SseEvent("text", Delta: directBadge);
            streamedBadge = true;

            string toolResult;
            try
            {
                var args = decision.Arguments ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var invokeResult = await targetFunc.InvokeAsync(new AIFunctionArguments(args), ct);
                toolResult = invokeResult?.ToString() ?? "无返回结果";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "直接分发工具 {ToolName} 执行异常", decision.FunctionName);
                toolResult = $"工具执行异常: {ex.Message}";
            }

            // 结构化事实类工具（目录树 / 索引统计）返回的是**权威文本**，模型再复述只会失真。
            // 真机实测：DeepSeek-V3 在 Phase 2 会把真实目录树改写成虚构的工程结构，
            // 因此这里直接原样回显，不让模型二次加工。
            if (IsVerbatimToolResult(decision.FunctionName))
            {
                var verbatim = $"```text\n{toolResult.Trim()}\n```\n";
                responseText.Append(verbatim);
                yield return new SseEvent("text", Delta: verbatim);
                fsm.TransitionTo(ChatTurnState.OutputSanitizing, "结构化事实类工具结果原样回显");
            }
            else
            {
                var phase2History = new List<ChatMessage>(history)
                {
                    new(ChatRole.Assistant, directBadge.TrimEnd()),
                    new(ChatRole.Tool, toolResult)
                };

                var phase2Options = new ChatOptions
                {
                    Tools = [], // 总结阶段不再挂载工具，专注生成纯粹总结
                    MaxOutputTokens = 4096,
                    Temperature = _temperature,
                    TopP = _topP,
                    FrequencyPenalty = _frequencyPenalty,
                    PresencePenalty = _presencePenalty,
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["RepeatPenalty"] = _repeatPenalty,
                        ["PenaltyCount"] = _penaltyCount,
                        ["EnableRepetitionCircuitBreaker"] = _enableRepetitionCircuitBreaker
                    }
                };

                var phase2Breaker = _enableRepetitionCircuitBreaker ? new RepetitionCircuitBreaker() : null;
                await foreach (var update in client.GetStreamingResponseAsync(phase2History, phase2Options, ct))
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        if (phase2Breaker != null && !phase2Breaker.ProcessToken(update.Text, out var safeChunk))
                        {
                            _logger.LogWarning("[MafChatService] Phase 2 总结流式生成触发自回归重复熔断: {Reason}", phase2Breaker.BreakReason);
                            if (!string.IsNullOrEmpty(safeChunk))
                            {
                                responseText.Append(safeChunk);
                                yield return new SseEvent("text", Delta: safeChunk);
                            }
                            break;
                        }

                        responseText.Append(update.Text);
                        yield return new SseEvent("text", Delta: update.Text);
                    }
                }
            }
        }
        else
        {
            // 正常大模型自主推理与工具决策 (Phase 1 Inferencing)
            fsm.TransitionTo(ChatTurnState.Phase1Inferencing, "大模型自主推理与工具决策");

            var phase1Breaker = _enableRepetitionCircuitBreaker ? new RepetitionCircuitBreaker() : null;
            await foreach (var update in client.GetStreamingResponseAsync(history, options, ct))
            {
                if (!streamedBadge && _currentRequestExecutedTools.Value is { Count: > 0 } execTools)
                {
                    fsm.TransitionTo(ChatTurnState.ToolExecuting, "模型产生工具调用并执行");
                    fsm.TransitionTo(ChatTurnState.Phase2Synthesizing, "工具执行完毕转入总结");

                    foreach (var t in execTools)
                    {
                        if (!turnContext.ExecutedTools.Contains(t))
                            turnContext.ExecutedTools.Add(t);
                    }

                    var badge = $"> 🔧 **已执行工具**: {string.Join(", ", execTools.Select(t => $"`{t}`"))}\n\n";
                    responseText.Append(badge);
                    yield return new SseEvent("text", Delta: badge);
                    streamedBadge = true;
                }

                if (!string.IsNullOrEmpty(update.Text))
                {
                    if (phase1Breaker != null && !phase1Breaker.ProcessToken(update.Text, out var safeChunk))
                    {
                        _logger.LogWarning("[MafChatService] 流式响应触发自回归重复熔断: {Reason}", phase1Breaker.BreakReason);
                        if (!string.IsNullOrEmpty(safeChunk))
                        {
                            responseText.Append(safeChunk);
                            yield return new SseEvent("text", Delta: safeChunk);
                        }
                        break;
                    }

                    responseText.Append(update.Text);
                    yield return new SseEvent("text", Delta: update.Text);
                }
            }
        }

        // 4. 输出清洗与规范化 (Output Sanitizing)
        var rawText = responseText.ToString();
        turnContext.RawOutput = rawText;

        if (fsm.CurrentState == ChatTurnState.Phase1Inferencing || fsm.CurrentState == ChatTurnState.Phase2Synthesizing)
        {
            fsm.TransitionTo(ChatTurnState.OutputSanitizing, "执行响应清洗与标签自愈");
        }

        var sanitized = ChatToolCallingHelper.SanitizeAssistantResponse(rawText);

        if (_currentRequestExecutedTools.Value is { Count: > 0 } finishedTools)
        {
            var badge = $"> 🔧 **已执行工具**: {string.Join(", ", finishedTools.Select(t => $"`{t}`"))}\n\n";
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                sanitized = badge + "工具执行完毕。";
            }
            else if (!sanitized.StartsWith("> 🔧 **已执行工具**", StringComparison.Ordinal))
            {
                sanitized = badge + sanitized;
            }
        }

        // 5. 自愈保底判定 (Self-Healing Fallback)
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = fsm.TriggerSelfHealing("检测到输出为空或模型截断");
        }
        else if (fsm.CurrentState == ChatTurnState.OutputSanitizing)
        {
            fsm.TransitionTo(ChatTurnState.Completed, "本轮对话成功结束");
        }

        turnContext.SanitizedOutput = sanitized;

        if (!string.IsNullOrEmpty(sanitized))
        {
            if (!string.Equals(sanitized, rawText, StringComparison.Ordinal))
            {
                yield return new SseEvent("replace", Delta: sanitized);
            }

            lock (session.Messages)
            {
                session.Messages.Add(new ChatMessage(ChatRole.Assistant, sanitized));
                TrimHistory(session.Messages);
                session.LastAccessUtc = _timeProvider.GetUtcNow();
            }
        }

        // 6. 附带全生命周期遥测指标的上下文用量通知 (Telemetry in context event)
        var finalUsage = GetSessionContextUsage(sessionId);
        var telemetryPayload = new
        {
            finalUsage.UsedTokens,
            finalUsage.MaxContextTokens,
            finalUsage.Percent,
            StateDurations = turnContext.StateDurationMs,
            StateTransitions = turnContext.StateTransitions.Select(s => s.ToString()).ToList(),
            ExecutedTools = turnContext.ExecutedTools
        };
        yield return new SseEvent("context", Delta: JsonSerializer.Serialize(telemetryPayload));

        yield return new SseEvent("done");
    }

    /// <summary>
    /// 检索本地知识库并格式化为 RAG 知识注入提示词（用于 OpenAI 兼容接口 reference-rag 模式）
    /// </summary>
    public async Task<string> RetrieveRagContextAsync(string query, int topK = 5, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query)) return string.Empty;

            using var scope = _scopeFactory.CreateScope();
            var allowedSources = scope.ServiceProvider.GetService<IRequestSourceScopeAccessor>()?.GetAllowedSources();
            if (allowedSources is { Count: 0 }) return string.Empty;
            var searchService = scope.ServiceProvider.GetRequiredService<ISearchService>();
            var request = new AIQueryRequest
            {
                Query = query,
                TopK = topK,
                Mode = scope.ServiceProvider.GetService<ConfigManager>()?.Load().Search.ChatQueryMode ?? QueryMode.HybridRerank,
                ContextWindow = 1,
                Sources = allowedSources?.ToList()
            };
            var response = await searchService.SearchAsync(request, ct);

            if (response.Chunks.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();
            sb.AppendLine("## 本地知识库参考片段 (Local Knowledge Base Context)");
            sb.AppendLine("以下内容检索自用户的本地知识库。请优先结合这些参考资料准确回答问题，并在引用的观点后标注对应出处，例如 [1] 或《笔记标题》：\n");

            for (int i = 0; i < response.Chunks.Count; i++)
            {
                var c = response.Chunks[i];
                var title = c.Title ?? Path.GetFileNameWithoutExtension(c.FilePath);
                var heading = string.IsNullOrEmpty(c.HeadingPath) ? "" : $" > {c.HeadingPath}";
                sb.AppendLine($"[{i + 1}] 《{title}》{heading} (来源: {c.FilePath})");
                sb.AppendLine("```markdown");
                sb.AppendLine(c.Content);
                sb.AppendLine("```");
                sb.AppendLine();
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RetrieveRagContextAsync 失败: {Query}", query);
            return string.Empty;
        }
    }

    /// <summary>
    /// 无状态多轮流式生成（供 OpenAI 兼容 POST /v1/chat/completions 调用）
    /// </summary>
    public async IAsyncEnumerable<string> StreamCompletionAsync(
        IList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var client = _client;
        if (client is null)
        {
            var msg = _isLocalGguf
                ? "本地聊天模型未就绪或未找到模型文件，请在设置中检查模型配置"
                : "Chat API Key 未配置，请在设置中配置 Chat ApiKey 后使用";
            throw new InvalidOperationException(msg);
        }

        _currentRequestExecutedTools.Value = new List<string>();
        options ??= new ChatOptions
        {
            Tools = [.. _tools],
            Temperature = _temperature,
            TopP = _topP,
            FrequencyPenalty = _frequencyPenalty,
            PresencePenalty = _presencePenalty,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["RepeatPenalty"] = _repeatPenalty,
                ["PenaltyCount"] = _penaltyCount,
                ["EnableRepetitionCircuitBreaker"] = _enableRepetitionCircuitBreaker
            }
        };
        _lastChatActivityUtc = DateTime.UtcNow;
        var streamedBadge = false;
        var completionBreaker = _enableRepetitionCircuitBreaker ? new RepetitionCircuitBreaker() : null;
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, ct))
        {
            if (!streamedBadge && _currentRequestExecutedTools.Value is { Count: > 0 } execTools)
            {
                yield return $"> 🔧 **已执行工具**: {string.Join(", ", execTools.Select(t => $"`{t}`"))}\n\n";
                streamedBadge = true;
            }

            if (!string.IsNullOrEmpty(update.Text))
            {
                if (completionBreaker != null && !completionBreaker.ProcessToken(update.Text, out var safeChunk))
                {
                    _logger.LogWarning("[MafChatService] StreamCompletionAsync 触发自回归重复熔断: {Reason}", completionBreaker.BreakReason);
                    if (!string.IsNullOrEmpty(safeChunk))
                    {
                        yield return safeChunk;
                    }
                    break;
                }

                yield return update.Text;
            }
        }
    }

    /// <summary>
    /// 无状态多轮单次响应生成（供 OpenAI 兼容 POST /v1/chat/completions 调用）
    /// </summary>
    public async Task<string> CompleteAsync(
        IList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var client = _client;
        if (client is null)
        {
            var msg = _isLocalGguf
                ? "本地聊天模型未就绪或未找到模型文件，请在设置中检查模型配置"
                : "Chat API Key 未配置，请在设置中配置 Chat ApiKey 后使用";
            throw new InvalidOperationException(msg);
        }

        _currentRequestExecutedTools.Value = new List<string>();
        options ??= new ChatOptions
        {
            Tools = [.. _tools],
            Temperature = _temperature,
            TopP = _topP,
            FrequencyPenalty = _frequencyPenalty,
            PresencePenalty = _presencePenalty,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["RepeatPenalty"] = _repeatPenalty,
                ["PenaltyCount"] = _penaltyCount,
                ["EnableRepetitionCircuitBreaker"] = _enableRepetitionCircuitBreaker
            }
        };
        _lastChatActivityUtc = DateTime.UtcNow;
        var response = await client.GetResponseAsync(messages, options, ct);
        var rawText = response?.Text ?? string.Empty;
        var sanitized = ChatToolCallingHelper.SanitizeAssistantResponse(rawText);
        if (_currentRequestExecutedTools.Value is { Count: > 0 } finishedTools)
        {
            var badge = $"> 🔧 **已执行工具**: {string.Join(", ", finishedTools.Select(t => $"`{t}`"))}\n\n";
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                sanitized = badge + "工具执行完毕。";
            }
            else if (!sanitized.StartsWith("> 🔧 **已执行工具**", StringComparison.Ordinal))
            {
                sanitized = badge + sanitized;
            }
        }
        else if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "抱歉，当前模型未能生成有效回答，请重试或调整提问。";
        }
        return sanitized;
    }

    private void RemoveExpiredSessions()
    {
        var cutoff = _timeProvider.GetUtcNow() - _sessionIdleTimeout;
        foreach (var item in _sessions)
            if (item.Value.LastAccessUtc < cutoff)
                _sessions.TryRemove(item.Key, out _);
    }

    internal void TrimHistory(List<ChatMessage> messages)
    {
        var removable = messages.Count - _maxMessagesPerSession;
        if (removable <= 0) return;

        messages.RemoveRange(1, Math.Min(removable, messages.Count - 1));

        // 协议保护：截断后首条非系统消息不能是 Tool 响应，
        // 必须向前丢弃直到遇到首个 User 消息，保证 OpenAI / MAF 会话协议合法性
        while (messages.Count > 1 && messages[1].Role != ChatRole.User)
        {
            messages.RemoveAt(1);
        }
    }

    private sealed class ChatSession(List<ChatMessage> messages, DateTimeOffset lastAccessUtc)
    {
        public List<ChatMessage> Messages { get; } = messages;
        public DateTimeOffset LastAccessUtc { get; set; } = lastAccessUtc;
    }
}
