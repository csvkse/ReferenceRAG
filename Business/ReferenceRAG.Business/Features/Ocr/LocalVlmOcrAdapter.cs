using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Business.Features.Chat.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Service.Services;

namespace ReferenceRAG.Business.Features.Ocr;

/// <summary>
/// 本地多模态视觉模型 (GGUF MtmdWeights / ONNX OGA Vision) OCR 适配器
/// 复用系统已有 MafChatService 及其多模态 IChatClient，无需重复加载多份大模型权重。
/// </summary>
public sealed class LocalVlmOcrAdapter : IOcrEngineAdapter
{
    private readonly MafChatService _chatService;
    private readonly ILogger<LocalVlmOcrAdapter>? _logger;

    public LocalVlmOcrAdapter(MafChatService chatService, ILogger<LocalVlmOcrAdapter>? logger = null)
    {
        _chatService = chatService ?? throw new ArgumentNullException(nameof(chatService));
        _logger = logger;
    }

    public string EngineId => "local_vlm";

    public string DisplayName
    {
        get
        {
            var caps = _chatService.GetCapabilities();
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
            if (!_chatService.IsConfigured || !_chatService.IsLocalChat) return false;
            var caps = _chatService.GetCapabilities();
            return caps.SupportsVision;
        }
    }

    public async Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var client = _chatService.Client;
        var caps = _chatService.GetCapabilities();
        if (client == null || !_chatService.IsLocalChat || !caps.SupportsVision)
        {
            return new OcrEngineOutput(
                string.Empty,
                0f,
                DisplayName,
                IsSuccess: false,
                ErrorMessage: caps.VisionUnsupportedReason ?? "本地对话模型未启用多模态视觉能力或未加载投影器 (mmproj)。");
        }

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

            var chatOptions = new ChatOptions
            {
                Temperature = Math.Clamp(options.Temperature, 0f, 2f),
                MaxOutputTokens = Math.Clamp(options.MaxTokens, 64, 8192)
            };

            var response = await client.GetResponseAsync([userMessage], chatOptions, ct);
            var text = response.Text?.Trim() ?? string.Empty;
            var lines = string.IsNullOrWhiteSpace(text)
                ? Array.Empty<OcrLine>()
                : text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => new OcrLine(l.Trim(), 0.94f))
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
    }
}
