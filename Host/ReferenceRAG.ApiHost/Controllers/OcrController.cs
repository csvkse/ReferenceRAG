using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.McpTools;

namespace ReferenceRAG.Service.Controllers;

public sealed class OcrRecognizeRequest
{
    [JsonPropertyName("imageBase64")]
    public string? ImageBase64 { get; set; }

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }

    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("options")]
    public OcrCustomParameters? Options { get; set; }

    [JsonPropertyName("minConfidence")]
    public float? MinConfidence { get; set; }

    [JsonPropertyName("minMeaningfulChars")]
    public int? MinMeaningfulChars { get; set; }
}

public sealed class OcrBatchInputItem
{
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("imageBase64")]
    public string? ImageBase64 { get; set; }

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }
}

public sealed class OcrBatchRecognizeRequest
{
    [JsonPropertyName("images")]
    public List<OcrBatchInputItem> Images { get; set; } = new();

    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("options")]
    public OcrCustomParameters? Options { get; set; }
}

public sealed class OcrCreateJobRequest
{
    [JsonPropertyName("items")]
    public List<OcrBatchInputItem> Items { get; set; } = new();

    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("options")]
    public OcrCustomParameters? Options { get; set; }

    [JsonPropertyName("startPage")]
    public int StartPage { get; set; } = 1;

    [JsonPropertyName("maxPages")]
    public int? MaxPages { get; set; }

    [JsonPropertyName("pageRange")]
    public string? PageRange { get; set; }
}

public sealed class OcrSaveProfileRequest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("parameters")]
    public OcrCustomParameters Parameters { get; set; } = new();
}

public sealed class OcrPackageItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("sizeMb")]
    public double SizeMb { get; set; }

    [JsonPropertyName("isDownloaded")]
    public bool IsDownloaded { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "idle";

    [JsonPropertyName("requiredFiles")]
    public IReadOnlyList<string> RequiredFiles { get; set; } = Array.Empty<string>();

    [JsonPropertyName("sourceMirror")]
    public string SourceMirror { get; set; } = "RapidOCR / ModelScope";
}

/// <summary>
/// 通用 OCR 基础设施与自定义参数识别服务 API
/// </summary>
[ApiController]
[Route("api/[controller]")]
[RequireScope("ocr:read")]
public class OcrController : ControllerBase
{
    private readonly IOcrService _ocrService;
    private readonly IComponentConfigHub _configHub;
    private readonly ConfigManager _configManager;
    private readonly ILogger<OcrController> _logger;
    private readonly OcrPackageInstaller _installer;
    private readonly IOcrProfileStore _profileStore;
    private readonly OcrBatchJobManager? _jobManager;

    private static readonly JsonSerializerOptions JsonCaseInsensitive = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [ActivatorUtilitiesConstructor]
    public OcrController(
        IOcrService ocrService,
        IComponentConfigHub configHub,
        ConfigManager configManager,
        ILogger<OcrController> logger,
        OcrPackageInstaller installer,
        IOcrProfileStore? profileStore = null,
        OcrBatchJobManager? jobManager = null)
    {
        _ocrService = ocrService;
        _configHub = configHub;
        _configManager = configManager;
        _logger = logger;
        _installer = installer;
        _profileStore = profileStore ?? new OcrProfileStore(configHub);
        _jobManager = jobManager;
    }

    /// <summary>
    /// 对单张外部或数据源图像执行通用自定义参数 OCR 识别
    /// </summary>
    [HttpPost("recognize")]
    [RequireScope("ocr:recognize", "Execute")]
    [RequestSizeLimit(15 * 1024 * 1024)]
    public async Task<ActionResult<OcrResult>> Recognize(
        [FromQuery] float? minConfidence = null,
        [FromQuery] int? minMeaningfulChars = null,
        [FromQuery] string? profile = null,
        [FromQuery] string? engine = null,
        [FromQuery] string? outputFormat = null,
        [FromQuery] string? granularity = null,
        [FromQuery] bool? includeBoxes = null,
        CancellationToken ct = default)
    {
        try
        {
            var ocrOptions = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
            if (!ocrOptions.Enabled || string.Equals(ocrOptions.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                return StatusCode(503, new { error = "OCR 基础设施已被全局禁用。" });

            byte[] imageBytes = Array.Empty<byte>();
            OcrCustomParameters? customParams = null;

            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync(ct);
                var formFile = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (formFile != null && formFile.Length > 0)
                {
                    await using var stream = formFile.OpenReadStream();
                    imageBytes = await OcrImageInput.ReadStreamAsync(stream, ct);
                }

                if (form.TryGetValue("options", out var optionsField) && !string.IsNullOrWhiteSpace(optionsField))
                {
                    customParams = JsonSerializer.Deserialize<OcrCustomParameters>(optionsField.ToString(), JsonCaseInsensitive);
                }
                if (form.TryGetValue("profile", out var formProfile) && !string.IsNullOrWhiteSpace(formProfile))
                {
                    profile = formProfile.ToString();
                }
                if (imageBytes.Length == 0 && form.TryGetValue("imageUrl", out var formUrl) && !string.IsNullOrWhiteSpace(formUrl))
                {
                    imageBytes = await OcrExternalImageFetcher.FetchAsync(formUrl.ToString(), ocrOptions, allowPdf: false, ct);
                }
            }
            else if (Request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                var bodyRequest = await JsonSerializer.DeserializeAsync<OcrRecognizeRequest>(
                    Request.Body,
                    JsonCaseInsensitive,
                    ct);

                if (bodyRequest != null)
                {
                    imageBytes = await ResolveInputBytesAsync(
                        bodyRequest.ImageBase64,
                        bodyRequest.ImageUrl,
                        bodyRequest.FilePath,
                        ocrOptions,
                        allowPdf: false,
                        ct);

                    customParams = bodyRequest.Options;
                    if (!string.IsNullOrWhiteSpace(bodyRequest.Profile)) profile = bodyRequest.Profile;
                    if (bodyRequest.MinConfidence.HasValue) minConfidence = bodyRequest.MinConfidence;
                    if (bodyRequest.MinMeaningfulChars.HasValue) minMeaningfulChars = bodyRequest.MinMeaningfulChars;
                }
            }
            else if (Request.Body != null && Request.ContentLength > 0)
            {
                imageBytes = await OcrImageInput.ReadStreamAsync(Request.Body, ct);
            }

            if (imageBytes.Length == 0)
            {
                return BadRequest(new { error = "未提供有效图像数据（支持 FormFile 上传、ImageBase64、ImageUrl 或授权文件路径）" });
            }

            customParams = MergeFlatQueryOverrides(customParams, profile, engine, outputFormat, granularity, includeBoxes, minConfidence, minMeaningfulChars);

            if (!_ocrService.IsAvailable)
                return StatusCode(503, new { error = "当前没有任何可用的 OCR 模型或视觉引擎。" });

            var result = await _ocrService.RecognizeAsync(imageBytes, customParams, ocrOptions, ct);
            return MapOcrResultToActionResult(result);
        }
        catch (Exception ex) when (ex is ExternalFetchDeniedException or FileAccessDeniedException or UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = ex.Message });
        }
        catch (JsonException ex)
        {
            return BadRequest(new { error = $"请求 JSON 参数格式错误: {ex.Message}" });
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { error = "图像文件不存在。" });
        }
        catch (IOException ex)
        {
            return StatusCode(502, new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[OcrController] 图像识别处理失败");
            return StatusCode(500, new { error = "图像识别失败，请检查推理日志。" });
        }
    }

    /// <summary>
    /// 批量同步识别（上限 10 张图），共享参数配置
    /// </summary>
    [HttpPost("recognize/batch")]
    [RequireScope("ocr:recognize", "Execute")]
    [RequestSizeLimit(55 * 1024 * 1024)]
    public async Task<ActionResult> RecognizeBatch(
        [FromBody] OcrBatchRecognizeRequest request,
        CancellationToken ct = default)
    {
        if (request?.Images == null || request.Images.Count == 0)
            return BadRequest(new { error = "images 列表不能为空。" });
        if (request.Images.Count > 10)
            return BadRequest(new { error = "单次同步批量识别最多支持 10 张图片；大批量或长 PDF 请改用 POST /api/ocr/jobs。" });

        try
        {
            var ocrOptions = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
            if (!ocrOptions.Enabled || string.Equals(ocrOptions.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                return StatusCode(503, new { error = "OCR 基础设施已被全局禁用。" });

            var custom = MergeFlatQueryOverrides(request.Options, request.Profile, null, null, null, null, null, null);
            OcrParameterResolver.ValidateCustomParameters(custom);

            var items = new List<object>(request.Images.Count);
            int idx = 0;
            int succeeded = 0;
            foreach (var img in request.Images)
            {
                idx++;
                try
                {
                    var bytes = await ResolveInputBytesAsync(img.ImageBase64, img.ImageUrl, img.FilePath, ocrOptions, allowPdf: false, ct);
                    if (bytes.Length == 0)
                    {
                        items.Add(new { index = idx, label = img.Label, success = false, error = "未提供有效图像数据" });
                        continue;
                    }

                    var res = await _ocrService.RecognizeAsync(bytes, custom, ocrOptions, ct);
                    if (res.IsSuccess) succeeded++;
                    items.Add(new
                    {
                        index = idx,
                        label = img.Label,
                        success = res.IsSuccess,
                        result = res
                    });
                }
                catch (Exception ex) when (ex is ExternalFetchDeniedException or FileAccessDeniedException or ArgumentException or FormatException or InvalidDataException or IOException)
                {
                    items.Add(new { index = idx, label = img.Label, success = false, error = ex.Message });
                }
            }

            return Ok(new
            {
                success = succeeded > 0,
                total = request.Images.Count,
                succeeded,
                failed = request.Images.Count - succeeded,
                items
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// 创建异步 OCR 作业（支持多图批量与外部多页 PDF 按页光栅化识别）
    /// </summary>
    [HttpPost("jobs")]
    [RequireScope("ocr:recognize", "Execute")]
    [RequestSizeLimit(60 * 1024 * 1024)]
    public async Task<ActionResult> CreateJob(CancellationToken ct = default)
    {
        if (_jobManager == null)
            return StatusCode(503, new { error = "异步 OCR 作业调度器未注册。" });

        OcrCreateJobRequest? request = null;
        var payloads = new List<OcrBatchJobPayloadItem>();

        try
        {
            var ocrOptions = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
            if (!ocrOptions.Enabled || string.Equals(ocrOptions.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                return StatusCode(503, new { error = "OCR 基础设施已被全局禁用。" });

            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync(ct);
                var profile = form.TryGetValue("profile", out var fp) ? fp.ToString() : null;
                OcrCustomParameters? customOpts = null;
                if (form.TryGetValue("options", out var optStr) && !string.IsNullOrWhiteSpace(optStr))
                {
                    customOpts = JsonSerializer.Deserialize<OcrCustomParameters>(optStr.ToString(), JsonCaseInsensitive);
                }

                int startPage = form.TryGetValue("startPage", out var spVal) && int.TryParse(spVal, out var spNum) ? spNum : 1;
                int? maxPages = form.TryGetValue("maxPages", out var mpVal) && int.TryParse(mpVal, out var mpNum) ? mpNum : null;
                string? pageRange = form.TryGetValue("pageRange", out var prVal) && !string.IsNullOrWhiteSpace(prVal) ? prVal.ToString() : null;

                request = new OcrCreateJobRequest
                {
                    Profile = profile,
                    Options = customOpts,
                    StartPage = startPage,
                    MaxPages = maxPages,
                    PageRange = pageRange
                };

                if (form.Files.Count == 0)
                    return BadRequest(new { error = "multipart 上传请至少附带一个图片或 PDF 文件。" });
                if (form.Files.Count > 50)
                    return BadRequest(new { error = "单次异步作业最多支持 50 个输入文件。" });

                foreach (var formFile in form.Files)
                {
                    if (formFile.Length == 0) continue;
                    await using var stream = formFile.OpenReadStream();
                    var bytes = await OcrImageInput.ReadStreamAsync(stream, ct);
                    if (bytes.Length == 0) continue;
                    payloads.Add(new OcrBatchJobPayloadItem(
                        SourceLabel: string.IsNullOrWhiteSpace(formFile.FileName) ? $"file-{payloads.Count + 1}" : formFile.FileName,
                        Bytes: bytes,
                        IsPdf: BinaryMagicGuard.IsPdf(bytes)));
                }

                if (payloads.Count == 0)
                    return BadRequest(new { error = "上传的文件内容为空。" });
            }
            else
            {
                request = await JsonSerializer.DeserializeAsync<OcrCreateJobRequest>(
                    Request.Body,
                    JsonCaseInsensitive,
                    ct);
                if (request?.Items == null || request.Items.Count == 0)
                    return BadRequest(new { error = "items 列表不能为空。" });
                if (request.Items.Count > 50)
                    return BadRequest(new { error = "单次异步作业最多支持 50 个输入文件。" });

                int idx = 0;
                foreach (var item in request.Items)
                {
                    idx++;
                    var bytes = await ResolveInputBytesAsync(item.ImageBase64, item.ImageUrl, item.FilePath, ocrOptions, allowPdf: true, ct);
                    if (bytes.Length == 0)
                        return BadRequest(new { error = $"第 {idx} 项未提供有效的图像或 PDF 数据。" });

                    payloads.Add(new OcrBatchJobPayloadItem(
                        SourceLabel: string.IsNullOrWhiteSpace(item.Label) ? $"item-{idx}" : item.Label.Trim(),
                        Bytes: bytes,
                        IsPdf: BinaryMagicGuard.IsPdf(bytes)));
                }
            }

            var custom = MergeFlatQueryOverrides(request.Options, request.Profile, null, null, null, null, null, null);
            OcrParameterResolver.ValidateCustomParameters(custom);

            var snapshot = _jobManager.Enqueue(payloads, custom, request.StartPage, request.MaxPages, request.PageRange);
            return Accepted(snapshot);
        }
        catch (Exception ex) when (ex is ExternalFetchDeniedException or FileAccessDeniedException or UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = ex.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (IOException ex)
        {
            return StatusCode(502, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 查询异步 OCR 作业状态与识别结果
    /// </summary>
    [HttpGet("jobs/{jobId}")]
    public ActionResult GetJob(string jobId, [FromQuery] bool includeItems = true)
    {
        if (_jobManager == null)
            return StatusCode(503, new { error = "异步 OCR 作业调度器未注册。" });

        var snapshot = _jobManager.GetStatus(jobId, includeItems);
        if (snapshot == null)
            return NotFound(new { error = $"未找到 OCR 作业: {jobId}" });

        return Ok(snapshot);
    }

    /// <summary>
    /// 取消正在运行或排队中的异步 OCR 作业
    /// </summary>
    [HttpPost("jobs/{jobId}/cancel")]
    [RequireScope("ocr:recognize", "Execute")]
    public ActionResult CancelJob(string jobId)
    {
        if (_jobManager == null)
            return StatusCode(503, new { error = "异步 OCR 作业调度器未注册。" });

        if (!_jobManager.Cancel(jobId))
            return NotFound(new { error = $"作业不存在或已处于终态: {jobId}" });

        return Ok(new { success = true, jobId, message = "已提交取消请求" });
    }

    /// <summary>
    /// 获取当前 OCR 基础设施全量能力矩阵（引擎健康与熔断状态、预置/自定义预设、大小限制、硬件加速配置）
    /// </summary>
    [HttpGet("capabilities")]
    public async Task<ActionResult> GetCapabilities(CancellationToken ct = default)
    {
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var engines = await _ocrService.GetEngineStatusesAsync(ct);
        var profiles = await _profileStore.ListAsync(ct);

        return Ok(new
        {
            enabled = options.Enabled,
            executionMode = options.ExecutionMode,
            defaultEngine = options.Engine,
            defaultProfile = options.DefaultProfile,
            preferredBackend = options.PreferredBackend,
            allowExternalUrl = options.AllowExternalUrl,
            maxImageBytes = OcrImageInput.MaxBytes,
            maxDocumentBytes = OcrImageInput.MaxDocumentBytes,
            engines,
            profiles = profiles.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                description = p.Description,
                isBuiltin = p.IsBuiltin
            }),
            supportedFormats = new[] { "plain_text", "markdown", "json" },
            supportedGranularities = new[] { "text_only", "line", "word", "char" },
            supportedStrategies = new[] { "auto", "explicit", "cascade", "fallback" },
            supportedPreprocessing = new[] { "roi", "maxSideLen", "limitSideLen", "padding", "rotateAngle", "grayscale", "contrast", "brightness", "binarizeThreshold", "sharpen" }
        });
    }

    /// <summary>
    /// 列出全部内置及自定义 OCR 参数预设
    /// </summary>
    [HttpGet("profiles")]
    public async Task<ActionResult<IReadOnlyList<OcrNamedProfile>>> GetProfiles(CancellationToken ct = default)
    {
        return Ok(await _profileStore.ListAsync(ct));
    }

    /// <summary>
    /// 获取指定 ID 的 OCR 参数预设详情
    /// </summary>
    [HttpGet("profiles/{id}")]
    public async Task<ActionResult<OcrNamedProfile>> GetProfile(string id, CancellationToken ct = default)
    {
        var profile = await _profileStore.GetAsync(id, ct);
        return profile != null ? Ok(profile) : NotFound(new { error = $"未找到预设: {id}" });
    }

    /// <summary>
    /// 创建或更新自定义 OCR 参数预设
    /// </summary>
    [HttpPut("profiles/{id}")]
    [RequireScope("ocr:profiles:write", "Dangerous")]
    public async Task<ActionResult<OcrNamedProfile>> SaveProfile(
        string id,
        [FromBody] OcrSaveProfileRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var saved = await _profileStore.SaveAsync(new OcrNamedProfile
            {
                Id = id,
                Name = request.Name,
                Description = request.Description ?? string.Empty,
                Parameters = request.Parameters ?? new OcrCustomParameters()
            }, ct);
            HttpContext?.RequestServices?.GetService<OcrResultCache>()?.Clear();
            return Ok(saved);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// 删除自定义 OCR 参数预设（或恢复被覆盖的内置预设为默认）
    /// </summary>
    [HttpDelete("profiles/{id}")]
    [RequireScope("ocr:profiles:write", "Dangerous")]
    public async Task<ActionResult> DeleteProfile(string id, CancellationToken ct = default)
    {
        try
        {
            var removed = await _profileStore.DeleteAsync(id, ct);
            if (!removed) return NotFound(new { error = $"未找到可删除的自定义预设: {id}" });
            HttpContext?.RequestServices?.GetService<OcrResultCache>()?.Clear();
            return Ok(new { success = true, id, message = "预设已删除" });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// 获取当前 OCR 基础设施状态与加载目录
    /// </summary>
    [HttpGet("status")]
    public async Task<ActionResult> GetStatus(CancellationToken ct = default)
    {
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var root = OcrModelPackage.ResolveRoot(_configManager, options);
        var package = OcrModelPackage.Find(options.ModelPackage);
        var modelsDir = package?.DirectoryUnder(root) ?? root;
        var onnxFiles = Directory.Exists(modelsDir)
            ? Directory.GetFiles(modelsDir, "*.onnx").Select(Path.GetFileName).ToList()
            : new List<string?>();
        var engines = await _ocrService.GetEngineStatusesAsync(ct);

        return Ok(new
        {
            engineName = _ocrService.EngineName,
            isAvailable = _ocrService.IsAvailable,
            executionMode = options.ExecutionMode,
            engine = options.Engine,
            defaultProfile = options.DefaultProfile,
            preferredBackend = options.PreferredBackend,
            enabled = options.Enabled,
            modelsDirectory = modelsDir,
            installedFiles = onnxFiles,
            confidenceThreshold = options.ConfidenceThreshold,
            minMeaningfulChars = options.MinMeaningfulCharThreshold,
            engines
        });
    }

    /// <summary>
    /// 获取预置 OCR 模型包列表与下载状态
    /// </summary>
    [HttpGet("packages")]
    public async Task<ActionResult<List<OcrPackageItem>>> GetPackages(CancellationToken ct = default)
    {
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var root = OcrModelPackage.ResolveRoot(_configManager, options);
        return Ok(OcrModelPackage.All.Select(package => new OcrPackageItem
        {
            Id = package.Id,
            Name = package.Name,
            Description = package.Description,
            SizeMb = package.SizeMb,
            RequiredFiles = package.Assets.Select(asset => asset.FileName).ToList(),
            Status = _installer.GetProgress(root, package).Status.ToLowerInvariant(),
            IsDownloaded = package.IsInstalled(root)
        }).ToList());
    }

    /// <summary>
    /// 触发指定 OCR 预置模型包下载
    /// </summary>
    [HttpPost("packages/{packageId}/download")]
    [RequireScope("models:write", "Execute")]
    public async Task<ActionResult> DownloadPackage(string packageId, CancellationToken ct = default)
    {
        var package = OcrModelPackage.Find(packageId);
        if (package == null) return NotFound(new { error = "未知的 OCR 模型包。" });
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        _installer.Start(OcrModelPackage.ResolveRoot(_configManager, options), package);
        return Ok(new { message = $"OCR 模型包 {packageId} 下载任务已启动", packageId });
    }

    /// <summary>
    /// 获取模型包下载进度
    /// </summary>
    [HttpGet("packages/{packageId}/progress")]
    public async Task<ActionResult<OcrPackageProgress>> GetPackageProgress(string packageId, CancellationToken ct = default)
    {
        var package = OcrModelPackage.Find(packageId);
        if (package == null) return NotFound(new { error = "未知的 OCR 模型包。" });
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        return Ok(_installer.GetProgress(OcrModelPackage.ResolveRoot(_configManager, options), package));
    }

    private async Task<byte[]> ResolveInputBytesAsync(
        string? imageBase64,
        string? imageUrl,
        string? filePath,
        OcrExecutionOptions ocrOptions,
        bool allowPdf,
        CancellationToken ct)
    {
        int providedCount = (!string.IsNullOrWhiteSpace(imageBase64) ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(imageUrl) ? 1 : 0)
                          + (!string.IsNullOrWhiteSpace(filePath) ? 1 : 0);

        if (providedCount > 1)
            throw new ArgumentException("imageBase64、imageUrl 与 filePath 每次只能选择一种输入源。");

        if (!string.IsNullOrWhiteSpace(imageBase64))
            return OcrImageInput.DecodeBase64(imageBase64, allowPdf);

        if (!string.IsNullOrWhiteSpace(imageUrl))
            return await OcrExternalImageFetcher.FetchAsync(imageUrl, ocrOptions, allowPdf, ct);

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var catalog = HttpContext.RequestServices.GetRequiredService<ISourceCatalog>();
            var key = HttpContext.Items["CurrentApiKey"] as ApiKeyEntity;
            return await OcrImageInput.ReadPathAsync(
                catalog,
                key,
                filePath,
                ocrOptions.AllowedExternalImageRoots,
                allowPdf,
                ct,
                logger: _logger);
        }

        return Array.Empty<byte>();
    }

    private static OcrCustomParameters MergeFlatQueryOverrides(
        OcrCustomParameters? custom,
        string? profile,
        string? engine,
        string? outputFormat,
        string? granularity,
        bool? includeBoxes,
        float? minConfidence,
        int? minMeaningfulChars)
    {
        var merged = custom ?? new OcrCustomParameters();
        merged.IsExternalInvocation = true;

        if (!string.IsNullOrWhiteSpace(profile))
            merged.Profile = profile.Trim();

        if (!string.IsNullOrWhiteSpace(engine))
        {
            merged.Engine ??= new OcrEngineOptionsInput();
            if (string.Equals(engine.Trim(), "cascade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(engine.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                merged.Engine.Strategy = engine.Trim().ToLowerInvariant();
            }
            else
            {
                merged.Engine.Strategy ??= "explicit";
                merged.Engine.PreferredEngine = engine.Trim();
            }
        }

        if (minConfidence.HasValue || minMeaningfulChars.HasValue || !string.IsNullOrWhiteSpace(granularity))
        {
            merged.Recognition ??= new OcrRecognitionOptions();
            if (minConfidence.HasValue) merged.Recognition.MinConfidence = minConfidence;
            if (minMeaningfulChars.HasValue) merged.Recognition.MinMeaningfulChars = minMeaningfulChars;
            if (!string.IsNullOrWhiteSpace(granularity)) merged.Recognition.Granularity = granularity;
        }

        if (!string.IsNullOrWhiteSpace(outputFormat) || includeBoxes.HasValue)
        {
            merged.Output ??= new OcrOutputOptions();
            if (!string.IsNullOrWhiteSpace(outputFormat)) merged.Output.Format = outputFormat;
            if (includeBoxes.HasValue) merged.Output.IncludeBoxes = includeBoxes;
        }

        return merged;
    }

    private ActionResult<OcrResult> MapOcrResultToActionResult(OcrResult result)
    {
        if (result.IsSuccess) return Ok(result);

        return result.FailureCategory switch
        {
            OcrFailureCategory.InvalidArgument => BadRequest(result),
            OcrFailureCategory.RateLimited => StatusCode(429, result),
            OcrFailureCategory.Timeout => StatusCode(504, result),
            OcrFailureCategory.Disabled or OcrFailureCategory.Unavailable => StatusCode(503, result),
            _ => StatusCode(503, result)
        };
    }
}
