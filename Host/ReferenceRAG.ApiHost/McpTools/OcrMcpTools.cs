using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Service.McpTools;

/// <summary>
/// 通用图像 OCR MCP 协议工具套件（多模态视觉感知工具）
/// </summary>
[McpServerToolType]
public class OcrMcpTools
{
    private readonly IServiceProvider _serviceProvider;
    private static readonly JsonSerializerOptions JsonCaseInsensitive = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public OcrMcpTools(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// 对外部或授权数据源图片执行通用自定义参数 OCR 文字识别
    /// </summary>
    [McpServerTool(Title = "通用图像 OCR 识别", UseStructuredContent = true, OutputSchemaType = typeof(OcrRecognizeResult))]
    [Description("对本地授权路径、Base64 或 HTTP/HTTPS 外部图片执行通用自定义参数 OCR 文字识别与排版提取。不确定预设或引擎时可先调用 ocr_list_profiles。")]
    public async Task<string> OcrRecognizeImage(
        [Description("当前调用者有权限的数据源或授权目录内图片绝对路径，图像上限 10 MB，与 base64Data / imageUrl 三选一")] string? filePath = null,
        [Description("图片的 Base64 编码字符串（支持 data:image/png;base64,... 前缀），与 filePath / imageUrl 三选一")] string? base64Data = null,
        [Description("外部 HTTP/HTTPS 图片 URL（经 SSRF 安全校验，上限 10 MB），与 filePath / base64Data 三选一")] string? imageUrl = null,
        [Description("参数预设名称（如 balanced、document-hd、receipt-enhance、table-markdown、fast-screenshot）")] string? preset = null,
        [Description("推理引擎选择：auto（智能）、rapidocr（端侧）、cloudvlm（云端视觉）、localvlm（本地视觉）、cascade（端侧优先低置信度升级VLM）")] string? engine = null,
        [Description("输出格式：text（纯文本）、markdown（排版还原）或 json")] string? outputFormat = null,
        [Description("VLM 模式自定义识别指令或结构化抽取提示词")] string? prompt = null,
        [Description("可选语言提示（如 auto、ch、en、ch+en）")] string? language = null,
        [Description("最小置信度过滤阈值 (0.0 ~ 1.0，默认 0.5)")] float? minConfidence = null,
        [Description("是否返回每行坐标多边形（默认 false 以节省上下文；需要定位坐标时传 true）")] bool includeBoxes = false,
        [Description("识别粒度：line（按行，默认）、word（按词/字）或 char（单字）")] string? granularity = null,
        [Description("高级自定义参数 JSON 字符串（可精细覆盖 preprocessing、detection、vlm、output 等子配置）")] string? customOptionsJson = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var services = scope.ServiceProvider;
        if (!McpPermissionGuard.CheckPermission(services, nameof(OcrRecognizeImage), out var error))
            return error ?? McpResult.Fail("权限校验失败。", McpErrorCodes.Forbidden);

        int providedSources = (!string.IsNullOrWhiteSpace(filePath) ? 1 : 0)
                            + (!string.IsNullOrWhiteSpace(base64Data) ? 1 : 0)
                            + (!string.IsNullOrWhiteSpace(imageUrl) ? 1 : 0);

        if (providedSources != 1 ||
            (minConfidence.HasValue && (!float.IsFinite(minConfidence.Value) || minConfidence is < 0 or > 1)))
        {
            return McpResult.Fail(
                "请在 filePath、base64Data、imageUrl 中恰好选择一种图像来源，且 minConfidence 须在 0 至 1 之间。",
                McpErrorCodes.InvalidArgument);
        }

        OcrCustomParameters customParams;
        try
        {
            customParams = string.IsNullOrWhiteSpace(customOptionsJson)
                ? new OcrCustomParameters()
                : (JsonSerializer.Deserialize<OcrCustomParameters>(customOptionsJson, JsonCaseInsensitive)
                   ?? new OcrCustomParameters());
        }
        catch (JsonException)
        {
            return McpResult.Fail(
                "customOptionsJson 必须是合法的 JSON 对象（包含 engine、preprocessing、detection、recognition、vlm、output 等字段）。",
                McpErrorCodes.InvalidArgument);
        }

        customParams.IsExternalInvocation = true;
        if (!string.IsNullOrWhiteSpace(preset)) customParams.Profile = preset.Trim();

        if (!string.IsNullOrWhiteSpace(engine))
        {
            customParams.Engine ??= new OcrEngineOptionsInput();
            var normEng = engine.Trim().ToLowerInvariant();
            if (normEng is "auto" or "cascade")
            {
                customParams.Engine.Strategy = normEng;
            }
            else
            {
                customParams.Engine.Strategy ??= "explicit";
                customParams.Engine.PreferredEngine = normEng switch
                {
                    "rapidocr" => "rapid_ocr",
                    "cloudvlm" => "cloud_vlm",
                    "localvlm" => "local_vlm",
                    _ => normEng
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            customParams.Vlm ??= new OcrVlmOptions();
            customParams.Vlm.Prompt = prompt.Trim();
        }

        if (!string.IsNullOrWhiteSpace(language) || minConfidence.HasValue || !string.IsNullOrWhiteSpace(granularity))
        {
            customParams.Recognition ??= new OcrRecognitionOptions();
            if (!string.IsNullOrWhiteSpace(language)) customParams.Recognition.Language = language.Trim();
            if (minConfidence.HasValue) customParams.Recognition.MinConfidence = minConfidence;
            if (!string.IsNullOrWhiteSpace(granularity)) customParams.Recognition.Granularity = granularity.Trim();
        }

        customParams.Output ??= new OcrOutputOptions();
        customParams.Output.IncludeBoxes = includeBoxes;
        if (!string.IsNullOrWhiteSpace(outputFormat))
        {
            customParams.Output.Format = outputFormat.Trim().ToLowerInvariant() == "text" ? "plain_text" : outputFormat.Trim();
        }

        var context = services.GetService<IHttpContextAccessor>()?.HttpContext;
        var ct = context?.RequestAborted ?? default;

        try
        {
            var configHub = services.GetService<IComponentConfigHub>();
            var ocrOpts = configHub != null
                ? await configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct)
                : new OcrExecutionOptions();
            if (!ocrOpts.Enabled || string.Equals(ocrOpts.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                return McpResult.Fail("OCR 基础设施已被全局禁用。", McpErrorCodes.ServiceUnavailable);

            byte[] imageBytes;
            if (!string.IsNullOrWhiteSpace(base64Data))
            {
                imageBytes = OcrImageInput.DecodeBase64(base64Data);
            }
            else if (!string.IsNullOrWhiteSpace(imageUrl))
            {
                imageBytes = await OcrExternalImageFetcher.FetchAsync(imageUrl, ocrOpts, allowPdf: false, ct);
            }
            else
            {
                imageBytes = await OcrImageInput.ReadPathAsync(
                    services.GetRequiredService<ISourceCatalog>(),
                    context?.Items["CurrentApiKey"] as ApiKeyEntity,
                    filePath!,
                    ocrOpts.AllowedExternalImageRoots,
                    allowPdf: false,
                    ct,
                    logger: services.GetService<ILogger<OcrMcpTools>>());
            }

            var ocrService = services.GetRequiredService<IOcrService>();
            if (!ocrService.IsAvailable)
                return McpResult.Fail("OCR 已禁用或当前模型与视觉引擎未就绪。", McpErrorCodes.ServiceUnavailable);

            var result = await ocrService.RecognizeAsync(imageBytes, customParams, ocrOpts, ct);
            if (!result.IsSuccess)
            {
                var errCode = result.FailureCategory switch
                {
                    OcrFailureCategory.RateLimited => McpErrorCodes.RateLimited,
                    OcrFailureCategory.Timeout => McpErrorCodes.Timeout,
                    OcrFailureCategory.InvalidArgument => McpErrorCodes.InvalidArgument,
                    OcrFailureCategory.Disabled or OcrFailureCategory.Unavailable => McpErrorCodes.ServiceUnavailable,
                    _ => McpErrorCodes.OcrFailed
                };
                return McpResult.Fail(result.ErrorMessage ?? "图像 OCR 未能完成。", errCode);
            }

            return McpResult.OkBounded(new OcrRecognizeResult
            {
                Success = true,
                FullText = result.FullText,
                Format = result.Format,
                LineCount = result.Lines.Count,
                AverageConfidence = result.AverageConfidence,
                EngineName = result.EngineName,
                AppliedProfile = result.AppliedProfile,
                Degraded = result.Degraded,
                DegradationReason = result.DegradationReason,
                CacheHit = result.CacheHit,
                ElapsedMs = result.ElapsedTime.TotalMilliseconds,
                Timings = result.Timings != null
                    ? new OcrTimingsContract
                    {
                        Decode = result.Timings.Decode,
                        Preprocess = result.Timings.Preprocess,
                        QueueWait = result.Timings.QueueWait,
                        Inference = result.Timings.Inference,
                        Postprocess = result.Timings.Postprocess,
                        Total = result.Timings.Total
                    }
                    : null,
                Lines = result.Lines.Select(l => new OcrRecognizeLineItem
                {
                    Text = l.Text,
                    Confidence = l.Confidence,
                    Box = l.Box != null
                        ? new OcrBoundingBoxContract
                        {
                            TopLeft = new OcrPointContract { X = l.Box.TopLeft.X, Y = l.Box.TopLeft.Y },
                            TopRight = new OcrPointContract { X = l.Box.TopRight.X, Y = l.Box.TopRight.Y },
                            BottomRight = new OcrPointContract { X = l.Box.BottomRight.X, Y = l.Box.BottomRight.Y },
                            BottomLeft = new OcrPointContract { X = l.Box.BottomLeft.X, Y = l.Box.BottomLeft.Y }
                        }
                        : null,
                    Words = l.Words?.Select(w => new OcrWordBoxContract
                    {
                        Text = w.Text,
                        Confidence = w.Confidence,
                        Box = w.Box != null
                            ? new OcrBoundingBoxContract
                            {
                                TopLeft = new OcrPointContract { X = w.Box.TopLeft.X, Y = w.Box.TopLeft.Y },
                                TopRight = new OcrPointContract { X = w.Box.TopRight.X, Y = w.Box.TopRight.Y },
                                BottomRight = new OcrPointContract { X = w.Box.BottomRight.X, Y = w.Box.BottomRight.Y },
                                BottomLeft = new OcrPointContract { X = w.Box.BottomLeft.X, Y = w.Box.BottomLeft.Y }
                            }
                            : null
                    }).ToList()
                }).ToList()
            });
        }
        catch (ExternalFetchDeniedException ex)
        {
            return McpResult.Fail(ex.Message, McpErrorCodes.ExternalFetchDenied);
        }
        catch (Exception ex) when (ex is FileAccessDeniedException or UnauthorizedAccessException)
        {
            return McpResult.Fail("图像路径不在当前调用者可访问的数据源或授权目录内。", McpErrorCodes.PathDenied);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException)
        {
            return McpResult.Fail($"无效的图像输入或参数：{ex.Message}", McpErrorCodes.InvalidArgument);
        }
        catch (IOException ex)
        {
            return McpResult.Fail($"图像文件不可读取或下载失败：{ex.Message}", McpErrorCodes.NotFound);
        }
    }

    /// <summary>
    /// 查询系统可用 OCR 引擎状态及内置/自定义参数预设清单
    /// </summary>
    [McpServerTool(Title = "OCR 引擎与预设清单", UseStructuredContent = true, OutputSchemaType = typeof(OcrListProfilesResult))]
    [Description("列出当前系统可用的 OCR 识别引擎、熔断健康状态与全部内置/自定义参数预设。调用 ocr_recognize_image 前不确定预设或引擎时使用。")]
    public async Task<string> OcrListProfiles()
    {
        using var scope = _serviceProvider.CreateScope();
        var services = scope.ServiceProvider;
        if (!McpPermissionGuard.CheckPermission(services, nameof(OcrListProfiles), out var error))
            return error ?? McpResult.Fail("权限校验失败。", McpErrorCodes.Forbidden);

        var ct = services.GetService<IHttpContextAccessor>()?.HttpContext?.RequestAborted ?? default;
        var configHub = services.GetRequiredService<IComponentConfigHub>();
        var ocrOpts = await configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var ocrService = services.GetRequiredService<IOcrService>();
        var profileStore = services.GetRequiredService<IOcrProfileStore>();

        var engines = await ocrService.GetEngineStatusesAsync(ct);
        var profiles = await profileStore.ListAsync(ct);

        return McpResult.Ok(new OcrListProfilesResult
        {
            Success = true,
            Enabled = ocrOpts.Enabled,
            DefaultEngine = ocrOpts.Engine,
            DefaultProfile = ocrOpts.DefaultProfile,
            Engines = engines.Select(e => new OcrEngineStatusContract
            {
                EngineId = e.EngineId,
                DisplayName = e.DisplayName,
                Kind = e.Kind,
                IsAvailable = e.IsAvailable,
                CircuitState = e.CircuitState
            }).ToList(),
            Profiles = profiles.Select(p => new OcrProfileSummaryContract
            {
                Id = p.Id,
                Name = p.Name,
                Description = p.Description,
                IsBuiltin = p.IsBuiltin
            }).ToList()
        });
    }
}
