using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.HardwareAcceleration;
using ReferenceRAG.Core.Features.ModelManagement.StateMachine;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using SkiaSharp;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Engines;

/// <summary>
/// 基于 RapidOcrNet (ONNX PP-OCR) 的端侧 OCR 推理适配器
/// 集成 ModelLifecycleStateMachine 生命周期租约、滑动过期卸载、以及 AutoExecutionStrategy 硬件加速。
/// </summary>
public sealed class RapidOcrOnnxEngine : IOcrInferenceEngine, IOcrEngineAdapter, IDisposable, IAsyncDisposable
{
    public sealed class RapidOcrSessionHolder : IDisposable
    {
        public required RapidOcr Engine { get; init; }
        public required string Signature { get; init; }
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public void Dispose()
        {
            Gate.Dispose();
            Engine.Dispose();
        }
    }

    private readonly IComponentConfigHub _configHub;
    private readonly ConfigManager _configManager;
    private readonly ILogger<RapidOcrOnnxEngine>? _logger;
    private readonly ModelLifecycleStateMachine<RapidOcrSessionHolder> _lifecycle;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private string? _activeSignature;

    public RapidOcrOnnxEngine(
        IComponentConfigHub configHub,
        ConfigManager configManager,
        IGpuMemoryManager? gpuMemoryManager = null,
        ILogger<RapidOcrOnnxEngine>? logger = null)
    {
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
        _logger = logger;
        _lifecycle = new ModelLifecycleStateMachine<RapidOcrSessionHolder>(
            "RapidOcrOnnxEngine",
            gpuMemoryManager,
            idleTimeout: TimeSpan.FromMinutes(5));
    }

    public string EngineName => "RapidOcrOnnxEngine";
    public string EngineId => "rapid_ocr";
    public string DisplayName => "本地 RapidOCR (PP-OCRv4 ONNX)";
    public OcrEngineKind Kind => OcrEngineKind.LocalCompute;
    public OcrEngineCapabilities Capabilities { get; } = new(
        SupportsBoxes: true,
        SupportsWordBoxes: true,
        SupportsPrompt: false,
        SupportsJsonSchema: false,
        SupportsCustomHyperparams: true);

    public bool IsAvailable
    {
        get
        {
            var options = _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr").GetAwaiter().GetResult();
            return OcrModelPackage.Find(options.ModelPackage)?.IsInstalled(OcrModelPackage.ResolveRoot(_configManager, options)) == true;
        }
    }

    public async Task<OcrRecognitionResult> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct = default)
    {
        var options = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var effective = new OcrEffectiveOptions
        {
            ModelPackage = options.ModelPackage,
            HardwareBackend = options.PreferredBackend,
            MaxSideLen = Math.Clamp(options.MaxImageDimension, 512, 2048),
            MinConfidence = options.ConfidenceThreshold,
            Padding = 0,
            LimitSideLen = 736,
            WidthHeightRatio = 8.0f
        };

        var frame = new OcrImageFrame(imageBytes, "image/png", 0, 0, string.Empty);
        var output = await RecognizeAsync(frame, effective, ct);
        if (!output.IsSuccess)
        {
            throw new InvalidOperationException(output.ErrorMessage ?? "RapidOCR 推理失败。");
        }
        return new OcrRecognitionResult(output.Text, output.Confidence, output.ModelName, output.Lines);
    }

    public async Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var execOpts = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
        var packageId = string.IsNullOrWhiteSpace(options.ModelPackage) ? execOpts.ModelPackage : options.ModelPackage;
        var package = OcrModelPackage.Find(packageId);
        var root = OcrModelPackage.ResolveRoot(_configManager, execOpts);
        if (package == null || !package.IsInstalled(root))
        {
            return new OcrEngineOutput(
                string.Empty,
                0f,
                EngineName,
                IsSuccess: false,
                ErrorMessage: $"所选 OCR 模型包 '{packageId}' 未完整安装。");
        }

        var idleTimeout = execOpts.ModelIdleTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(execOpts.ModelIdleTimeoutSeconds)
            : (TimeSpan?)null;
        _lifecycle.UpdateRetentionPolicy(idleTimeout);

        var directory = package.DirectoryUnder(root);
        var backend = string.IsNullOrWhiteSpace(options.HardwareBackend) ? execOpts.PreferredBackend : options.HardwareBackend;
        var signature = $"{directory}|{backend}";

        var holder = await EnsureSessionLoadedAsync(package, directory, backend, signature, ct);
        var rapidOptions = BuildRapidOcrOptions(options);

        // 在专用后台线程运行解码与原生 ONNX 推理，避免阻塞线程池 HTTP I/O
        return await _lifecycle.ExecuteInferenceAsync(async sessionHolder =>
        {
            await sessionHolder.Gate.WaitAsync(ct);
            try
            {
                return await Task.Run(() => RunDetection(sessionHolder.Engine, frame.EncodedBytes, rapidOptions, package.Id, ct), ct);
            }
            finally
            {
                sessionHolder.Gate.Release();
            }
        }, ct);
    }

    private async Task<RapidOcrSessionHolder> EnsureSessionLoadedAsync(
        OcrModelPackage package,
        string directory,
        string backend,
        string signature,
        CancellationToken ct)
    {
        if (_lifecycle.IsReady &&
            _lifecycle.CurrentAdapter != null &&
            string.Equals(_activeSignature, signature, StringComparison.OrdinalIgnoreCase))
        {
            return _lifecycle.CurrentAdapter;
        }

        await _loadGate.WaitAsync(ct);
        try
        {
            if (_lifecycle.IsReady &&
                _lifecycle.CurrentAdapter != null &&
                string.Equals(_activeSignature, signature, StringComparison.OrdinalIgnoreCase))
            {
                return _lifecycle.CurrentAdapter;
            }

            var ok = await _lifecycle.TwoPhaseReloadAsync(
                () => Task.Run(() => LoadHolder(package, directory, backend, signature, ct), ct),
                ct);

            if (!ok || _lifecycle.CurrentAdapter == null)
            {
                throw new InvalidOperationException(_lifecycle.LastError?.Message ?? "RapidOCR 模型加载失败。");
            }

            _activeSignature = signature;
            return _lifecycle.CurrentAdapter;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private RapidOcrSessionHolder LoadHolder(
        OcrModelPackage package,
        string directory,
        string backend,
        string signature,
        CancellationToken ct)
    {
        foreach (var asset in package.Assets)
        {
            ct.ThrowIfCancellationRequested();
            using var file = File.OpenRead(Path.Combine(directory, asset.FileName));
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{asset.FileName} 校验失败，请重新下载模型包。");
        }

        var detPath = Path.Combine(directory, package.Detector.FileName);
        var clsPath = Path.Combine(directory, package.Classifier.FileName);
        var recPath = Path.Combine(directory, package.Recognizer.FileName);
        var dictPath = Path.Combine(directory, package.Dictionary.FileName);

        var accel = new HardwareAccelerationConfig
        {
            Backend = ParseBackend(backend),
            DeviceId = 0,
            FallbackToCpuOnFailure = true
        };

        var engine = new RapidOcr();
        try
        {
            using var sessionOptions = new SessionOptions();
            sessionOptions.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING;
            sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED;

            if (accel.Backend == AccelerationBackend.Cpu)
            {
                sessionOptions.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
            }

            OnnxExecutionProviderHelper.ConfigureHardwareAcceleration(sessionOptions, accel, _logger);

            try
            {
                engine.InitModels(detPath, clsPath, recPath, dictPath, sessionOptions);
            }
            catch (Exception ex) when (accel.Backend != AccelerationBackend.Cpu)
            {
                _logger?.LogWarning(ex, "[RapidOcrOnnxEngine] 硬件加速后端 {Backend} 初始化失败，平滑回退至 CPU", backend);
                using var cpuOptions = new SessionOptions();
                cpuOptions.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING;
                cpuOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED;
                cpuOptions.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                cpuOptions.AppendExecutionProvider_CPU();
                engine.InitModels(detPath, clsPath, recPath, dictPath, cpuOptions);
            }

            return new RapidOcrSessionHolder
            {
                Engine = engine,
                Signature = signature
            };
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    private OcrEngineOutput RunDetection(
        RapidOcr engine,
        ReadOnlyMemory<byte> imageBytes,
        RapidOcrOptions rapidOptions,
        string packageId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var data = SKData.CreateCopy(imageBytes.Span);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("无法解码图像。");
        if ((long)codec.Info.Width * codec.Info.Height > SkiaOcrImagePreprocessor.MaxPixelCount)
            throw new InvalidDataException("图像超过 OCR 像素上限。");
        using var bitmap = SKBitmap.Decode(codec) ?? throw new InvalidDataException("无法读取图像像素。");

        var result = engine.Detect(bitmap, rapidOptions);
        ct.ThrowIfCancellationRequested();

        bool includeWords = rapidOptions.ReturnWordBox;
        var lines = result.TextBlocks
            .Where(block => !string.IsNullOrWhiteSpace(block.Text))
            .Select(block =>
            {
                var points = block.BoxPoints;
                var box = points.Length == 4
                    ? new BoundingPolygon(
                        new(points[0].X, points[0].Y),
                        new(points[1].X, points[1].Y),
                        new(points[2].X, points[2].Y),
                        new(points[3].X, points[3].Y))
                    : null;
                var confidence = block.CharScores?.Length > 0 ? block.CharScores.Average() : block.BoxScore;

                IReadOnlyList<OcrWordBox>? words = null;
                if (includeWords && block.WordResults is { Length: > 0 })
                {
                    words = block.WordResults.Select(w =>
                    {
                        var wp = w.BoxPoints;
                        var wbox = wp is { Length: 4 }
                            ? new BoundingPolygon(new(wp[0].X, wp[0].Y), new(wp[1].X, wp[1].Y), new(wp[2].X, wp[2].Y), new(wp[3].X, wp[3].Y))
                            : null;
                        return new OcrWordBox(w.Text, w.Score, wbox);
                    }).ToArray();
                }

                return new OcrLine(block.Text, confidence, box, words);
            }).ToArray();

        float avgConf = lines.Length > 0 ? lines.Average(l => l.Confidence) : 0f;
        return new OcrEngineOutput(
            Text: string.Join('\n', lines.Select(line => line.Text)),
            Confidence: avgConf,
            ModelName: $"{EngineName}({packageId})",
            Lines: lines,
            IsSuccess: true);
    }

    internal static RapidOcrOptions BuildRapidOcrOptions(OcrEffectiveOptions opts)
    {
        int imgResize = opts.LimitSideLen > 0 ? 0 : Math.Clamp(opts.MaxSideLen, 256, 4096);
        int limitSideLen = opts.LimitSideLen > 0 ? Math.Clamp(opts.LimitSideLen, 256, 4096) : 736;
        bool returnWord = opts.Granularity is "word" or "char";
        bool returnChar = opts.Granularity == "char";

        return RapidOcrOptions.Default with
        {
            Padding = Math.Clamp(opts.Padding, 0, 200),
            ImgResize = imgResize,
            LimitSideLen = limitSideLen,
            MaxSideLen = Math.Clamp(opts.MaxSideLen, 512, 4096),
            MinSideLen = 30,
            WidthHeightRatio = opts.WidthHeightRatio,
            MinHeight = Math.Clamp(opts.MinHeight, 1, 500),
            TextScore = 0f, // 统一交由 OcrService 基于 MinConfidence 与级联策略处理
            ClsThresh = Math.Clamp(opts.ClsThresh, 0.1f, 1.0f),
            ClsPreserveAspectRatio = opts.ClsPreserveAspectRatio,
            BoxScoreThresh = Math.Clamp(opts.BoxScoreThresh, 0.05f, 0.95f),
            BoxThresh = Math.Clamp(opts.BoxThresh, 0.05f, 0.95f),
            UnClipRatio = Math.Clamp(opts.UnClipRatio, 1.0f, 3.5f),
            DoAngle = opts.DoAngle,
            MostAngle = opts.MostAngle,
            ReturnWordBox = returnWord,
            ReturnSingleCharBox = returnChar
        };
    }

    private static AccelerationBackend ParseBackend(string? backend) =>
        (backend ?? "Auto").Trim().ToLowerInvariant() switch
        {
            "cpu" => AccelerationBackend.Cpu,
            "cuda" => AccelerationBackend.Cuda,
            "directml" => AccelerationBackend.DirectML,
            "openvino" => AccelerationBackend.OpenVino,
            _ => AccelerationBackend.Auto
        };

    public Task UnloadAsync() => _lifecycle.UnloadAsync();

    public void Dispose()
    {
        _lifecycle.Dispose();
        _loadGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.DisposeAsync();
        _loadGate.Dispose();
    }
}
