using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Network;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Engines;

/// <summary>
/// 云端 OpenAI 兼容多模态视觉 API OCR 适配器 (Adapter Pattern)
/// 优先级解析：请求显式服务商/模型 -> OcrExecutionOptions -> 系统 ModelProviders / Chat.OpenAiApi -> 环境变量。
/// 支持自定义 Prompt、Markdown/JSON 输出格式、JSON Schema 结构化抽取及系统统一代理。
/// </summary>
public sealed class CloudVlmOcrEngine : IOcrInferenceEngine, IOcrEngineAdapter, IDisposable
{
    private readonly HttpClient? _explicitHttpClient;
    private readonly IComponentConfigHub? _configHub;
    private readonly ConfigManager? _configManager;
    private readonly ILogger<CloudVlmOcrEngine>? _logger;
    private readonly string? _fallbackApiKey;
    private readonly string? _fallbackBaseUrl;
    private readonly string? _fallbackModelName;
    private readonly HttpClient _proxyClient;

    public CloudVlmOcrEngine(
        HttpClient? httpClient = null,
        string? apiKey = null,
        string? baseUrl = null,
        string? modelName = null,
        ILogger<CloudVlmOcrEngine>? logger = null,
        IComponentConfigHub? configHub = null,
        ConfigManager? configManager = null)
    {
        _explicitHttpClient = httpClient;
        _configHub = configHub;
        _configManager = configManager;
        _logger = logger;
        _fallbackApiKey = apiKey;
        _fallbackBaseUrl = baseUrl;
        _fallbackModelName = modelName;

        var handler = new SocketsHttpHandler
        {
            Proxy = configManager != null
                ? new DynamicWebProxyAdapter(() => configManager.Load().Network?.Proxy ?? new ProxyConfig())
                : null,
            UseProxy = configManager != null
        };
        _proxyClient = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(150) };
    }

    public string EngineId => "cloud_vlm";
    public string DisplayName => "云端多模态视觉模型 (Cloud VLM)";
    public OcrEngineKind Kind => OcrEngineKind.RemoteIo;
    public OcrEngineCapabilities Capabilities { get; } = new(
        SupportsBoxes: false,
        SupportsWordBoxes: false,
        SupportsPrompt: true,
        SupportsJsonSchema: true,
        SupportsCustomHyperparams: false);

    public bool IsAvailable
    {
        get
        {
            var resolved = ResolveEndpoint(null, null);
            return !string.IsNullOrWhiteSpace(resolved.ApiKey);
        }
    }

    public string EngineName
    {
        get
        {
            var resolved = ResolveEndpoint(null, null);
            return $"CloudVlm({resolved.Model})";
        }
    }

    public async Task<OcrRecognitionResult> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct = default)
    {
        var frame = new OcrImageFrame(imageBytes, BinaryMagicGuard.DetectImageMimeType(imageBytes.Span), 0, 0, string.Empty);
        var output = await RecognizeAsync(frame, new OcrEffectiveOptions(), ct);
        return new OcrRecognitionResult(output.Text, output.Confidence, output.ModelName, output.Lines);
    }

    public async Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var endpoint = ResolveEndpoint(options.VlmProviderId, options.VlmModel);
        string engineLabel = $"CloudVlm({endpoint.Model})";

        if (string.IsNullOrWhiteSpace(endpoint.ApiKey))
        {
            _logger?.LogWarning("[CloudVlmOcrEngine] 缺少云端视觉模型 API 密钥配置");
            return new OcrEngineOutput(string.Empty, 0f, engineLabel, IsSuccess: false, ErrorMessage: "缺少云端 VLM API 密钥配置。");
        }

        if (frame.EncodedBytes.IsEmpty)
        {
            return new OcrEngineOutput(string.Empty, 1f, engineLabel, IsSuccess: true);
        }

        try
        {
            var mime = string.IsNullOrWhiteSpace(frame.MimeType)
                ? BinaryMagicGuard.DetectImageMimeType(frame.EncodedBytes.Span)
                : frame.MimeType;
            var base64 = Convert.ToBase64String(frame.EncodedBytes.Span);
            var dataUrl = $"data:{mime};base64,{base64}";

            string promptText = BuildPrompt(options);
            var payloadDict = new Dictionary<string, object?>
            {
                ["model"] = endpoint.Model,
                ["messages"] = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = promptText },
                            new { type = "image_url", image_url = new { url = dataUrl } }
                        }
                    }
                },
                ["max_tokens"] = Math.Clamp(options.MaxTokens, 64, 16384),
                ["temperature"] = Math.Clamp(options.Temperature, 0f, 2f)
            };

            if (string.Equals(options.VlmOutputFormat, "json", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(options.JsonSchema))
            {
                payloadDict["response_format"] = new { type = "json_object" };
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint.BaseUrl}/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payloadDict), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);

            var client = _explicitHttpClient ?? _proxyClient;
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var errorText = await response.Content.ReadAsStringAsync(ct);
                _logger?.LogWarning("[CloudVlmOcrEngine] API 返回错误: {Code} {Body}", response.StatusCode, errorText);
                return new OcrEngineOutput(
                    string.Empty,
                    0f,
                    engineLabel,
                    IsSuccess: false,
                    ErrorMessage: $"云端视觉 API 返回 HTTP {(int)response.StatusCode}");
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            var recognizedText = ReasoningOutputSanitizer.StripReasoningBlocks(content);
            var lines = string.IsNullOrWhiteSpace(recognizedText)
                ? Array.Empty<OcrLine>()
                : recognizedText.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => new OcrLine(l.Trim(), 0.96f))
                    .ToArray();

            _logger?.LogInformation("[CloudVlmOcrEngine] 视觉 OCR 成功转录 {Count} 字符 (Model={Model})", recognizedText.Length, endpoint.Model);
            return new OcrEngineOutput(recognizedText, 0.96f, engineLabel, lines, IsSuccess: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[CloudVlmOcrEngine] 视觉 OCR 推理异常");
            return new OcrEngineOutput(string.Empty, 0f, engineLabel, IsSuccess: false, ErrorMessage: ex.Message);
        }
    }

    public static string BuildPrompt(OcrEffectiveOptions options)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(options.Prompt))
        {
            sb.Append(options.Prompt.Trim());
        }
        else if (string.Equals(options.VlmOutputFormat, "markdown", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("请精确识别并转录图像中的所有文字内容，使用标准 Markdown 格式保留标题层级、列表和表格结构，直接输出正文，不要包含任何前缀问候或额外解释说明。");
        }
        else if (string.Equals(options.VlmOutputFormat, "json", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("请精确提取图像中的文字与结构化信息，仅输出合法的 JSON 对象，不要包含 Markdown 代码块包裹或额外说明文字。");
        }
        else
        {
            sb.Append("请提取并识别图像中的所有文字内容，保留原有换行排版，直接输出纯文本内容，不要包含任何前缀、问候或额外解释说明。");
        }

        if (!string.IsNullOrWhiteSpace(options.Language) && !string.Equals(options.Language, "auto", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($" 图像主要语言提示: {options.Language}。");
        }

        if (!string.IsNullOrWhiteSpace(options.JsonSchema))
        {
            sb.Append($" 请严格按照以下 JSON Schema 结构输出纯 JSON：{options.JsonSchema}");
        }

        return sb.ToString();
    }

    private (string BaseUrl, string? ApiKey, string Model) ResolveEndpoint(string? requestProviderId, string? requestModel)
    {
        OcrExecutionOptions? ocrOpts = null;
        if (_configHub != null)
        {
            try
            {
                ocrOpts = _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr").GetAwaiter().GetResult();
            }
            catch { }
        }

        var appCfg = _configManager?.Load();
        string? providerId = !string.IsNullOrWhiteSpace(requestProviderId) ? requestProviderId : ocrOpts?.VlmProviderId;
        string? desiredModel = !string.IsNullOrWhiteSpace(requestModel) ? requestModel : ocrOpts?.VlmModel;

        if (appCfg?.ModelProviders is { Count: > 0 })
        {
            ModelProviderConfig? matchedProvider = null;
            if (!string.IsNullOrWhiteSpace(providerId))
            {
                matchedProvider = appCfg.ModelProviders.FirstOrDefault(p =>
                    p.Enabled && string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(desiredModel))
            {
                matchedProvider = appCfg.ModelProviders.FirstOrDefault(p =>
                    p.Enabled && !string.IsNullOrWhiteSpace(p.ApiKey) &&
                    p.Models.Any(m => m.Enabled && string.Equals(m.ModelId, desiredModel, StringComparison.OrdinalIgnoreCase)));
            }

            if (matchedProvider != null && !string.IsNullOrWhiteSpace(matchedProvider.ApiKey) && !string.IsNullOrWhiteSpace(matchedProvider.BaseUrl))
            {
                var modelName = !string.IsNullOrWhiteSpace(desiredModel)
                    ? desiredModel
                    : matchedProvider.Models.FirstOrDefault(m => m.Enabled)?.ModelId
                      ?? "Qwen/Qwen3-VL-8B-Instruct";
                return (matchedProvider.BaseUrl.TrimEnd('/'), matchedProvider.ApiKey, modelName);
            }
        }

        if (appCfg?.Chat?.ActiveBackend == "OpenAiApi" &&
            !string.IsNullOrWhiteSpace(appCfg.Chat.OpenAiApi?.ApiKey) &&
            !string.IsNullOrWhiteSpace(appCfg.Chat.OpenAiApi?.Endpoint))
        {
            var chatModel = !string.IsNullOrWhiteSpace(desiredModel) ? desiredModel : appCfg.Chat.OpenAiApi.Model;
            if (!string.IsNullOrWhiteSpace(requestProviderId) || !string.IsNullOrWhiteSpace(ocrOpts?.VlmProviderId) || IsLikelyVisionModel(chatModel))
            {
                return (appCfg.Chat.OpenAiApi.Endpoint.TrimEnd('/'), appCfg.Chat.OpenAiApi.ApiKey, chatModel);
            }
        }

        var apiKey = _fallbackApiKey ?? Environment.GetEnvironmentVariable("SILICONFLOW_API_KEY");
        var baseUrl = (_fallbackBaseUrl ?? Environment.GetEnvironmentVariable("SILICONFLOW_BASE_URL") ?? "https://api.siliconflow.cn/v1").TrimEnd('/');
        var fallbackModel = !string.IsNullOrWhiteSpace(desiredModel)
            ? desiredModel
            : (_fallbackModelName ?? Environment.GetEnvironmentVariable("SILICONFLOW_VLM_MODEL") ?? "Qwen/Qwen3-VL-8B-Instruct");
        return (baseUrl, apiKey, fallbackModel);
    }

    private static bool IsLikelyVisionModel(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("vl", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("gpt-4o", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("claude-3", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("glm-4v", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("omni", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        _proxyClient.Dispose();
    }
}
