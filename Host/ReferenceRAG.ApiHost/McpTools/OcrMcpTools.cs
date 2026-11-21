using System;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Service.McpTools;

/// <summary>
/// 通用图像 OCR MCP 协议工具套件（多模态视觉感知工具）
/// </summary>
[McpServerToolType]
public class OcrMcpTools
{
    private readonly IServiceProvider _serviceProvider;

    public OcrMcpTools(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// 对单张图片执行 OCR 文字识别与排版转录
    /// </summary>
    [McpServerTool(Title = "通用图像 OCR 识别", UseStructuredContent = true)]
    [Description("对磁盘文件路径或 Base64 编码的单张图片执行端侧 OCR 文字识别与版面分析，提取纯文本与置信度。")]
    public async Task<string> OcrRecognizeImage(
        [Description("本地磁盘图片文件的完整路径，若提供 Base64 则此项可留空")] string? filePath = null,
        [Description("图片的 Base64 编码字符串（支持 data:image/png;base64,... 前缀），若提供文件路径则此项可留空")] string? base64Data = null,
        [Description("最小置信度过滤阈值 (0.0 ~ 1.0，默认 0.5)")] float? minConfidence = null)
    {
        using var scope = _serviceProvider.CreateScope();
        try
        {
            byte[] imageBytes = Array.Empty<byte>();

            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                imageBytes = await File.ReadAllBytesAsync(filePath);
            }
            else if (!string.IsNullOrWhiteSpace(base64Data))
            {
                var clean = base64Data;
                var comma = clean.IndexOf(',');
                if (comma >= 0) clean = clean[(comma + 1)..];
                imageBytes = Convert.FromBase64String(clean);
            }

            if (imageBytes.Length == 0)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "未提供有效的图片文件路径或 Base64 数据"
                });
            }

            var ocrService = scope.ServiceProvider.GetRequiredService<IOcrService>();
            var configHub = scope.ServiceProvider.GetRequiredService<IComponentConfigHub>();

            var ocrOpts = await configHub.GetOptionsAsync<OcrExecutionOptions>("ocr");
            if (minConfidence.HasValue) ocrOpts.ConfidenceThreshold = minConfidence.Value;

            var result = await ocrService.RecognizeImageAsync(imageBytes, ocrOpts);

            return JsonSerializer.Serialize(new
            {
                success = true,
                fullText = result.FullText,
                lineCount = result.Lines.Count,
                averageConfidence = result.AverageConfidence,
                engineName = result.EngineName,
                elapsedMs = result.ElapsedTime.TotalMilliseconds
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = $"OCR 识别异常: {ex.Message}"
            });
        }
    }
}
