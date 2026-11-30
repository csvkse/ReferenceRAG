using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Business.Features.Chat.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Services;

namespace ReferenceRAG.Business.Features.Ocr;

/// <summary>
/// 本地多模态视觉模型 (GGUF MtmdWeights / ONNX OGA Vision) OCR 适配器
/// 复用系统已有 MafChatService 及其多模态 IChatClient，无需重复加载多份大模型权重。
/// </summary>
public sealed class LocalVlmOcrAdapter : IOcrEngineAdapter
{
    private readonly Func<(bool IsLocalChat, IChatClient? Client, ChatModelCapabilities Capabilities)> _clientAccessor;
    private readonly Action? _onActivity;
    private readonly ILogger<LocalVlmOcrAdapter>? _logger;

    [ActivatorUtilitiesConstructor]
    public LocalVlmOcrAdapter(MafChatService chatService, ILogger<LocalVlmOcrAdapter>? logger = null)
        : this(
            () => (chatService.IsConfigured && chatService.IsLocalChat, chatService.Client, chatService.GetCapabilities()),
            logger,
            chatService.TouchActivity)
    {
        ArgumentNullException.ThrowIfNull(chatService);
    }

    internal LocalVlmOcrAdapter(
        Func<(bool IsLocalChat, IChatClient? Client, ChatModelCapabilities Capabilities)> clientAccessor,
        ILogger<LocalVlmOcrAdapter>? logger = null,
        Action? onActivity = null)
    {
        _clientAccessor = clientAccessor ?? throw new ArgumentNullException(nameof(clientAccessor));
        _logger = logger;
        _onActivity = onActivity;
    }

    public string EngineId => "local_vlm";

    public string DisplayName
    {
        get
        {
            var (_, _, caps) = _clientAccessor();
            return $"本地视觉模型 ({caps.ModelName})";
        }
    }

    public OcrEngineKind Kind => OcrEngineKind.LocalCompute;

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
            var (isLocal, _, caps) = _clientAccessor();
            return isLocal && caps.SupportsVision;
        }
    }

    public async Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var (isLocal, client, caps) = _clientAccessor();
        if (client == null || !isLocal || !caps.SupportsVision)
        {
            return new OcrEngineOutput(
                string.Empty,
                0f,
                DisplayName,
                IsSuccess: false,
                ErrorMessage: caps.VisionUnsupportedReason ?? "本地对话模型未启用多模态视觉能力或未加载投影器 (mmproj)。");
        }

        _onActivity?.Invoke();
        try
        {
            var mime = string.IsNullOrWhiteSpace(frame.MimeType)
                ? BinaryMagicGuard.DetectImageMimeType(frame.EncodedBytes.Span)
                : frame.MimeType;
            var prompt = CloudVlmOcrEngine.BuildPrompt(options);
            var userMessage = new ChatMessage(ChatRole.User, [
                new TextContent(prompt),
                new DataContent(frame.EncodedBytes.ToArray(), mime)
            ]);

            bool enableThinking = options.EnableThinking ?? false;
            // Qwen3/3.5 等端侧视觉模型在 EnableThinking=false 预填 </think> 时，若 Temperature 处于默认极低温 (<=0.1)
            // 极易发生贪婪采样早期 EOS 坍塌并返回空串；同时端侧 OCR 需关闭惩罚与过高 MinP 裁剪，避免小模型候选集被清空或截断。
            float effectiveTemperature = !enableThinking && options.Temperature <= 0.1f
                ? 0.7f
                : Math.Clamp(options.Temperature, 0f, 2f);

            var chatOptions = new ChatOptions
            {
                Temperature = effectiveTemperature,
                TopP = enableThinking ? 0.95f : 0.8f,
                FrequencyPenalty = 0f,
                PresencePenalty = 0f,
                MaxOutputTokens = Math.Clamp(options.MaxTokens, 64, 8192),
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["EnableThinking"] = enableThinking,
                    ["RepeatPenalty"] = 1.0f,
                    ["TopK"] = 20,
                    ["MinP"] = 0.0f
                }
            };

            var response = await client.GetResponseAsync([userMessage], chatOptions, ct);
            var rawVisibleParts = response.Messages
                .SelectMany(m => m.Contents)
                .OfType<TextContent>()
                .Select(c => c.Text);
            var rawText = string.Concat(rawVisibleParts);
            if (string.IsNullOrEmpty(rawText))
            {
                rawText = response.Text ?? string.Empty;
            }

            rawText = rawText.Replace("\0", string.Empty);
            var text = ReasoningOutputSanitizer.StripReasoningBlocks(rawText).Replace("\0", string.Empty);
            if (!string.IsNullOrWhiteSpace(rawText) && string.IsNullOrWhiteSpace(text))
            {
                _logger?.LogWarning("[LocalVlmOcrAdapter] 本地 VLM 输出仅包含思维链内容，清洗后正文为空，模型={Model}", caps.ModelName);
            }

            var lines = string.IsNullOrWhiteSpace(text)
                ? Array.Empty<OcrLine>()
                : text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0)
                    .Select(l => new OcrLine(l, 0.94f))
                    .ToArray();

            _logger?.LogInformation("[LocalVlmOcrAdapter] 本地 VLM OCR 完成，模型={Model}, 字符={Chars}", caps.ModelName, text.Length);
            return new OcrEngineOutput(text, 0.94f, $"LocalVlm({caps.ModelName})", lines, IsSuccess: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[LocalVlmOcrAdapter] 本地 VLM OCR 推理异常");
            return new OcrEngineOutput(string.Empty, 0f, DisplayName, IsSuccess: false, ErrorMessage: ex.Message);
        }
        finally
        {
            _onActivity?.Invoke();
        }
    }
}
