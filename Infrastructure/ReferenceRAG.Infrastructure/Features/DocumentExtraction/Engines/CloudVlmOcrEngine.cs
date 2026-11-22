using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Engines;

/// <summary>
/// 基于云端 OpenAI 兼容多模态视觉 API (如 SiliconFlow Qwen3-VL / GLM-4V) 的 OCR 推理适配器 (适配器模式)
/// </summary>
public sealed class CloudVlmOcrEngine : IOcrInferenceEngine, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<CloudVlmOcrEngine>? _logger;
    private readonly string? _apiKey;
    private readonly string _baseUrl;
    private readonly string _modelName;

    public CloudVlmOcrEngine(
        HttpClient? httpClient = null,
        string? apiKey = null,
        string? baseUrl = null,
        string? modelName = null,
        ILogger<CloudVlmOcrEngine>? logger = null)
    {
        _logger = logger;
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            _ownsHttpClient = true;
        }

        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("SILICONFLOW_API_KEY");
        _baseUrl = (baseUrl ?? Environment.GetEnvironmentVariable("SILICONFLOW_BASE_URL") ?? "https://api.siliconflow.cn/v1").TrimEnd('/');
        _modelName = modelName ?? Environment.GetEnvironmentVariable("SILICONFLOW_VLM_MODEL") ?? "Qwen/Qwen3-VL-8B-Instruct";
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(_apiKey);

    public string EngineName => $"CloudVlm({_modelName})";

    public async Task<OcrRecognitionResult> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsAvailable)
        {
            _logger?.LogWarning("[CloudVlmOcrEngine] 缺少 API 密钥配置，跳过云端 VLM 识别");
            return new OcrRecognitionResult(string.Empty, 0f, EngineName);
        }

        if (imageBytes.IsEmpty)
        {
            return new OcrRecognitionResult(string.Empty, 1f, EngineName);
        }

        try
        {
            var mime = BinaryMagicGuard.DetectImageMimeType(imageBytes.Span);
            var base64 = Convert.ToBase64String(imageBytes.Span);
            var dataUrl = $"data:{mime};base64,{base64}";

            var payload = new
            {
                model = _modelName,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "请提取并识别图像中的所有文字内容，保留原有换行排版，直接输出纯文本内容，不要包含任何前缀、问候或额外解释说明。" },
                            new { type = "image_url", image_url = new { url = dataUrl } }
                        }
                    }
                },
                max_tokens = 2048,
                temperature = 0.01
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var errorText = await response.Content.ReadAsStringAsync(ct);
                _logger?.LogWarning("[CloudVlmOcrEngine] API 返回错误: {Code} {Body}", response.StatusCode, errorText);
                return new OcrRecognitionResult(string.Empty, 0f, EngineName);
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            var recognizedText = content?.Trim() ?? string.Empty;
            _logger?.LogInformation("[CloudVlmOcrEngine] 视觉 OCR 成功转录 {Count} 字符", recognizedText.Length);
            return new OcrRecognitionResult(recognizedText, 0.98f, EngineName);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[CloudVlmOcrEngine] 视觉 OCR 推理异常");
            return new OcrRecognitionResult(string.Empty, 0f, EngineName);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
