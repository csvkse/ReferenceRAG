using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReferenceRAG.ApiHost.Controllers;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Business.Features.Chat.Services;
using ReferenceRAG.Business.Features.Ocr;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;
using ReferenceRAG.Core.Features.Ocr.StateMachine;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Security;
using ReferenceRAG.Service.Controllers;
using ReferenceRAG.Service.McpTools;
using ReferenceRAG.Service.Middleware;
using ReferenceRAG.Service.Services;
using SkiaSharp;
using System.IO.Compression;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class OcrCustomApiAndMcpTests
{
    private sealed class InMemoryConfigHub : IComponentConfigHub
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public Task<T> GetOptionsAsync<T>(string componentKey, CancellationToken ct = default) where T : class, new()
        {
            if (_store.TryGetValue(componentKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                return Task.FromResult(JsonSerializer.Deserialize<T>(raw, JsonOpts) ?? new T());
            }

            return Task.FromResult(new T());
        }

        public Task SaveOptionsAsync<T>(string componentKey, T options, CancellationToken ct = default) where T : class
        {
            _store[componentKey] = JsonSerializer.Serialize(options, JsonOpts);
            return Task.CompletedTask;
        }

        public Task<string?> GetRawJsonAsync(string componentKey, CancellationToken ct = default)
            => Task.FromResult(_store.TryGetValue(componentKey, out var raw) ? raw : null);

        public Task SaveRawJsonAsync(string componentKey, string jsonContent, CancellationToken ct = default)
        {
            _store[componentKey] = jsonContent;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> ListRawConfigsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_store, StringComparer.OrdinalIgnoreCase));

        public Task<bool> ResetToDefaultAsync(string componentKey, CancellationToken ct = default)
            => Task.FromResult(_store.TryRemove(componentKey, out _));
    }

    private sealed class StubAdapter : IOcrEngineAdapter
    {
        private readonly Func<OcrImageFrame, OcrEffectiveOptions, CancellationToken, Task<OcrEngineOutput>> _handler;

        public StubAdapter(
            string engineId,
            string displayName,
            OcrEngineKind kind,
            bool isAvailable,
            Func<OcrImageFrame, OcrEffectiveOptions, CancellationToken, Task<OcrEngineOutput>> handler)
        {
            EngineId = engineId;
            DisplayName = displayName;
            Kind = kind;
            IsAvailable = isAvailable;
            _handler = handler;
        }

        public int CallCount { get; private set; }
        public OcrImageFrame? LastFrame { get; private set; }
        public OcrEffectiveOptions? LastOptions { get; private set; }

        public string EngineId { get; }
        public string DisplayName { get; }
        public OcrEngineKind Kind { get; }
        public bool IsAvailable { get; set; }
        public OcrEngineCapabilities Capabilities { get; } = new(true, true, true, true, true);

        public Task<OcrEngineOutput> RecognizeAsync(OcrImageFrame frame, OcrEffectiveOptions options, CancellationToken ct = default)
        {
            CallCount++;
            LastFrame = frame;
            LastOptions = options;
            return _handler(frame, options, ct);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return responder(request);
        }
    }

    private static byte[] CreateTestPng(int width = 400, int height = 200)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(new SKRect(20, 20, width - 20, height - 20), paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static OcrService CreateService(
        IComponentConfigHub hub,
        params IOcrEngineAdapter[] adapters)
    {
        var profileStore = new OcrProfileStore(hub);
        return new OcrService(
            adapters,
            hub,
            new OcrParameterResolver(profileStore),
            new SkiaOcrImagePreprocessor(),
            new OcrResultCache(),
            new OcrLaneBulkhead(),
            new OcrCircuitBreakerStateMachine(failureThreshold: 2, cooldownDuration: TimeSpan.FromMilliseconds(80)),
            new OcrLayoutFormatter(),
            NullLogger<OcrService>.Instance);
    }

    [Fact]
    public async Task ComponentConfigHub_RawCacheInvalidatesImmediatelyOnSaveAndReset()
    {
        var catalog = new Mock<ICatalogStore>();
        var backing = "{\"Enabled\":true}";
        int readCalls = 0;
        catalog.Setup(c => c.GetComponentConfigAsync("ocr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { readCalls++; return backing; });
        catalog.Setup(c => c.SaveComponentConfigAsync("ocr", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((_, json, _) => { backing = json; return Task.CompletedTask; });
        catalog.Setup(c => c.DeleteComponentConfigAsync("ocr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { backing = null!; return true; });

        var hub = new ComponentConfigHub(catalog.Object);
        Assert.Equal("{\"Enabled\":true}", await hub.GetRawJsonAsync("ocr"));
        Assert.Equal("{\"Enabled\":true}", await hub.GetRawJsonAsync("ocr"));
        Assert.Equal(1, readCalls);

        await hub.SaveRawJsonAsync("ocr", "{\"Enabled\":false}");
        Assert.Equal("{\"Enabled\":false}", await hub.GetRawJsonAsync("ocr"));
        Assert.Equal(1, readCalls); // Served from write-through cache

        await hub.ResetToDefaultAsync("ocr");
        Assert.Null(await hub.GetRawJsonAsync("ocr"));
        Assert.Equal(2, readCalls);
    }

    [Fact]
    public async Task ParameterResolver_FourTierMergeAndValidation_WorkCorrectly()
    {
        var hub = new InMemoryConfigHub();
        var resolver = new OcrParameterResolver(new OcrProfileStore(hub));
        var execOpts = new OcrExecutionOptions
        {
            DefaultProfile = "balanced",
            MaxImageDimension = 1800,
            ConfidenceThreshold = 0.4f,
            VlmModel = "Qwen/Qwen3-VL-8B-Instruct"
        };

        var request = new OcrCustomParameters
        {
            Profile = "receipt-enhance",
            Preprocessing = new OcrPreprocessingOptions { Contrast = 1.6f, RotateAngle = 90 },
            Recognition = new OcrRecognitionOptions { MinConfidence = 0.85f, Language = "zh" },
            Output = new OcrOutputOptions { Format = "json", IncludeBoxes = false }
        };

        var effective = await resolver.ResolveAsync(execOpts, request);
        Assert.Equal("receipt-enhance", effective.AppliedProfile);
        Assert.Equal("cascade", effective.Strategy);
        Assert.True(effective.Grayscale); // From receipt-enhance preset
        Assert.True(effective.Sharpen); // From receipt-enhance preset
        Assert.Equal(1.6f, effective.Contrast); // Overridden by request
        Assert.Equal(90, effective.RotateAngle); // Overridden by request
        Assert.Equal(0.85f, effective.MinConfidence); // Overridden by request
        Assert.Equal("zh", effective.Language);
        Assert.Equal("json", effective.OutputFormat);
        Assert.False(effective.IncludeBoxes);
        Assert.Equal("Qwen/Qwen3-VL-8B-Instruct", effective.VlmModel);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            resolver.ResolveAsync(execOpts, new OcrCustomParameters { Profile = "nonexistent-profile" }));

        Assert.Throws<ArgumentException>(() =>
            OcrParameterResolver.ValidateCustomParameters(new OcrCustomParameters
            {
                Preprocessing = new OcrPreprocessingOptions { RotateAngle = 45 }
            }));

        Assert.Throws<ArgumentException>(() =>
            OcrParameterResolver.ValidateCustomParameters(new OcrCustomParameters
            {
                Preprocessing = new OcrPreprocessingOptions { Roi = new OcrRoi { X = 0.1, Y = 0.1, Width = 0, Height = 0.5 } }
            }));
    }

    [Fact]
    public void SkiaPreprocessor_FastPathAndTransformPipeline_ProduceExpectedDimensions()
    {
        var preprocessor = new SkiaOcrImagePreprocessor();
        var png = CreateTestPng(400, 200);

        // 1. Fast-path bypass when dimensions fit and no transforms requested
        var fastFrame = preprocessor.Preprocess(png, new OcrEffectiveOptions { MaxSideLen = 1536, Contrast = 1.0f });
        Assert.Equal(400, fastFrame.Width);
        Assert.Equal(200, fastFrame.Height);
        Assert.Equal("image/png", fastFrame.MimeType);
        Assert.Equal(png.Length, fastFrame.EncodedBytes.Length);

        // 2. ROI crop (100x50) + 90-degree rotation + grayscale/contrast -> 50x100 PNG
        var transformed = preprocessor.Preprocess(png, new OcrEffectiveOptions
        {
            Roi = new OcrRoi { X = 10, Y = 10, Width = 100, Height = 50, Unit = "pixel" },
            RotateAngle = 90,
            Grayscale = true,
            Contrast = 1.4f,
            Sharpen = true,
            MaxSideLen = 1536
        });
        Assert.Equal(50, transformed.Width);
        Assert.Equal(100, transformed.Height);
        Assert.Equal("image/png", transformed.MimeType);
        Assert.False(transformed.EncodedBytes.Span.SequenceEqual(fastFrame.EncodedBytes.Span));
    }

    [Fact]
    public async Task CircuitBreakerStateMachine_TransitionsClosedOpenHalfOpenClosed()
    {
        var cb = new OcrCircuitBreakerStateMachine(failureThreshold: 2, cooldownDuration: TimeSpan.FromMilliseconds(50));
        Assert.True(cb.AllowRequest("cloud_vlm"));
        Assert.Equal(OcrCircuitState.Closed, cb.GetSnapshot("cloud_vlm").State);

        cb.RecordFailure("cloud_vlm", "err1");
        Assert.Equal(OcrCircuitState.Closed, cb.GetSnapshot("cloud_vlm").State);

        cb.RecordFailure("cloud_vlm", "err2");
        Assert.Equal(OcrCircuitState.Open, cb.GetSnapshot("cloud_vlm").State);
        Assert.False(cb.AllowRequest("cloud_vlm"));

        await Task.Delay(80);
        // First request enters HalfOpen probe; concurrent second request must still be rejected
        Assert.True(cb.AllowRequest("cloud_vlm"));
        Assert.False(cb.AllowRequest("cloud_vlm"));
        Assert.Equal(OcrCircuitState.HalfOpen, cb.GetSnapshot("cloud_vlm").State);

        cb.RecordSuccess("cloud_vlm");
        Assert.Equal(OcrCircuitState.Closed, cb.GetSnapshot("cloud_vlm").State);
        Assert.True(cb.AllowRequest("cloud_vlm"));
    }

    [Fact]
    public async Task LaneBulkhead_EnforcesBoundedQueueAndThrowsRateLimit()
    {
        using var bulkhead = new OcrLaneBulkhead();
        var runningSlot = await bulkhead.AcquireAsync(OcrEngineKind.LocalCompute, maxLocalConcurrency: 1, maxRemoteConcurrency: 1, maxQueuedRequests: 1, CancellationToken.None);

        var waitingTask = bulkhead.AcquireAsync(OcrEngineKind.LocalCompute, maxLocalConcurrency: 1, maxRemoteConcurrency: 1, maxQueuedRequests: 1, CancellationToken.None);

        // Third concurrent request exceeds maxQueuedRequests = 1 and rejects immediately
        await Assert.ThrowsAsync<OcrRateLimitException>(() =>
            bulkhead.AcquireAsync(OcrEngineKind.LocalCompute, maxLocalConcurrency: 1, maxRemoteConcurrency: 1, maxQueuedRequests: 1, CancellationToken.None));

        runningSlot.Dispose();
        using var secondSlot = await waitingTask;
        Assert.NotNull(secondSlot);
    }

    [Fact]
    public async Task OcrService_CascadeEscalationExplicitModeAndCache_WorkEndToEnd()
    {
        var hub = new InMemoryConfigHub();
        var png = CreateTestPng(300, 120);

        var rapid = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, true, (_, _, _) =>
            Task.FromResult(new OcrEngineOutput(
                "blurry",
                0.45f,
                "RapidOCR",
                Lines:
                [
                    new OcrLine("Line 1", 0.45f, new BoundingPolygon(new(10, 10), new(100, 10), new(100, 30), new(10, 30))),
                    new OcrLine("Line 2", 0.90f, new BoundingPolygon(new(10, 80), new(100, 80), new(100, 100), new(10, 100)))
                ])));

        var vlm = new StubAdapter("cloud_vlm", "CloudVLM", OcrEngineKind.RemoteIo, true, (_, opts, _) =>
            Task.FromResult(new OcrEngineOutput(
                "Exact Invoice #42",
                0.96f,
                "CloudVLM",
                Lines: [new OcrLine("Exact Invoice #42", 0.96f)])));

        var service = CreateService(hub, rapid, vlm);

        // 1. Cascade strategy upgrades from low-confidence rapid_ocr (0.45) to cloud_vlm (0.96)
        var cascadeRes = await service.RecognizeAsync(png, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "cascade", PreferredEngine = "rapid_ocr", CascadeConfidenceThreshold = 0.72f },
            Output = new OcrOutputOptions { Format = "markdown", UseCache = true, IncludeTimings = true }
        });

        Assert.True(cascadeRes.IsSuccess);
        Assert.Equal("CloudVLM", cascadeRes.EngineName);
        Assert.False(cascadeRes.Degraded);
        Assert.Equal("markdown", cascadeRes.Format);
        Assert.False(cascadeRes.CacheHit);
        Assert.NotNull(cascadeRes.Timings);
        Assert.Equal(1, rapid.CallCount);
        Assert.Equal(1, vlm.CallCount);

        // 2. Identical request hits result cache without invoking adapters again
        var cachedRes = await service.RecognizeAsync(png, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "cascade", PreferredEngine = "rapid_ocr", CascadeConfidenceThreshold = 0.72f },
            Output = new OcrOutputOptions { Format = "markdown", UseCache = true }
        });
        Assert.True(cachedRes.CacheHit);
        Assert.Equal(1, rapid.CallCount);
        Assert.Equal(1, vlm.CallCount);

        // 3. Fallback strategy sets Degraded=true when primary fails and secondary succeeds
        var failingPrimary = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, true, (_, _, _) =>
            Task.FromResult(new OcrEngineOutput(string.Empty, 0f, "RapidOCR", IsSuccess: false, ErrorMessage: "onnx-error")));
        var backupVlm = new StubAdapter("cloud_vlm", "CloudVLM", OcrEngineKind.RemoteIo, true, (_, _, _) =>
            Task.FromResult(new OcrEngineOutput("Recovered by VLM", 0.94f, "CloudVLM")));
        var fallbackService = CreateService(hub, failingPrimary, backupVlm);
        var fallbackRes = await fallbackService.RecognizeAsync(png, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "fallback", PreferredEngine = "rapid_ocr" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.True(fallbackRes.IsSuccess);
        Assert.True(fallbackRes.Degraded);
        Assert.Contains("降级", fallbackRes.DegradationReason);

        // 4. Explicit strategy with unavailable engine fails cleanly with Unavailable instead of silent fallback
        vlm.IsAvailable = false;
        var explicitFail = await service.RecognizeAsync(png, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "cloud_vlm" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.False(explicitFail.IsSuccess);
        Assert.Equal(OcrFailureCategory.Unavailable, explicitFail.FailureCategory);

        // 4. Explicit rapid_ocr with includeBoxes=false strips box coordinates and outputs JSON format
        var rapidOnly = await service.RecognizeAsync(png, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "rapid_ocr" },
            Recognition = new OcrRecognitionOptions { MinConfidence = 0.5f },
            Output = new OcrOutputOptions { Format = "json", IncludeBoxes = false, UseCache = false }
        });
        Assert.True(rapidOnly.IsSuccess);
        Assert.Single(rapidOnly.Lines); // Filtered out Line 1 (0.45 < 0.50)
        Assert.Null(rapidOnly.Lines[0].Box);
        Assert.Equal("json", rapidOnly.Format);
        using var parsedJson = JsonDocument.Parse(rapidOnly.FullText);
        Assert.Equal("Line 2", parsedJson.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task CloudVlmOcrEngine_PropagatesPromptSchemaAndParsesCompletion()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"total\\\":\\\"128.50\\\"}\"}}]}",
                Encoding.UTF8,
                "application/json")
        });

        using var httpClient = new HttpClient(handler);
        using var engine = new CloudVlmOcrEngine(
            httpClient,
            apiKey: "test-placeholder-token",
            baseUrl: "https://api.example.invalid/v1",
            modelName: "Qwen/Qwen3-VL-8B-Instruct");

        Assert.True(engine.IsAvailable);

        var frame = new OcrImageFrame(CreateTestPng(64, 64), "image/png", 64, 64, "SHA");
        var output = await engine.RecognizeAsync(frame, new OcrEffectiveOptions
        {
            Prompt = "Extract total field",
            VlmOutputFormat = "json",
            JsonSchema = "{\"type\":\"object\"}",
            Language = "en",
            Temperature = 0.2f,
            MaxTokens = 512
        });

        Assert.True(output.IsSuccess);
        Assert.Contains("128.50", output.Text);
        Assert.NotNull(handler.LastRequestBody);
        Assert.Contains("Extract total field", handler.LastRequestBody);
        Assert.Contains("JSON Schema", handler.LastRequestBody);
        Assert.Contains("image/png;base64,", handler.LastRequestBody);
    }

    [Fact]
    public async Task ExternalImageFetcher_BlocksLoopbackPrivateLinkLocalMetadataAndIpv6Ula()
    {
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.Loopback));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.IPv6Loopback));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([10, 0, 0, 1])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([172, 16, 4, 2])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([192, 168, 1, 50])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([169, 254, 169, 254])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([100, 64, 1, 1])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([224, 0, 0, 1])));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.Parse("fe80::1")));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.Parse("fc00::1")));
        Assert.True(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.Parse("::ffff:127.0.0.1")));

        Assert.False(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([1, 1, 1, 1])));
        Assert.False(OcrExternalImageFetcher.IsBlockedIpAddress(new IPAddress([8, 8, 8, 8])));
        Assert.False(OcrExternalImageFetcher.IsBlockedIpAddress(IPAddress.Parse("2606:4700:4700::1111")));

        var opts = new OcrExecutionOptions { AllowExternalUrl = true, AllowPrivateNetworkUrls = false };
        await Assert.ThrowsAsync<ExternalFetchDeniedException>(() =>
            OcrExternalImageFetcher.FetchAsync("http://127.0.0.1:9999/test.png", opts));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            OcrExternalImageFetcher.FetchAsync("ftp://example.com/test.png", opts));
    }

    [Fact]
    public async Task ApiKeyMiddleware_EnforcesOcrModuleAndPackageModelsScope()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"rrag_ocr_scope_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new ApiKeyStore(tempDb, NullLogger<ApiKeyStore>.Instance);
            await store.InitializeAsync();

            var (_, searchOnlyKey) = await store.CreateAsync(
                name: "Search Only",
                allowApi: true,
                allowMcp: false,
                allowedScopes: "[\"search\"]",
                allowedMcpTools: "[]");

            var (_, ocrOnlyKey) = await store.CreateAsync(
                name: "OCR Key",
                allowApi: true,
                allowMcp: true,
                allowedScopes: "[\"ocr\"]",
                allowedMcpTools: "[\"OcrRecognizeImage\", \"OcrListProfiles\"]");

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Services.AddRouting();
            builder.Services.AddSingleton<IApiKeyStore>(store);
            var app = builder.Build();
            app.Use(async (ctx, next) =>
            {
                ctx.Items["ApiKeyEnabled"] = true;
                ctx.Items["ApiKeyValue"] = "master-secret-key";
                await next();
            });
            app.UseRouting();
            app.UseMiddleware<ApiKeyMiddleware>();
            app.MapPost("/api/ocr/recognize", () => Results.Ok(new { ok = true }))
                .WithMetadata(new RequireScopeAttribute("ocr:recognize", "Execute"));
            app.MapGet("/api/ocr/profiles", () => Results.Ok(new { ok = true }))
                .WithMetadata(new RequireScopeAttribute("ocr:read", "Read"));
            app.MapPost("/api/ocr/packages/pp-ocrv4-mobile/download", () => Results.Ok(new { ok = true }))
                .WithMetadata(new RequireScopeAttribute("models:write", "Execute"));
            await app.StartAsync();

            try
            {
                using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

                using var deniedOcr = new HttpRequestMessage(HttpMethod.Post, "/api/ocr/recognize");
                deniedOcr.Headers.Add("X-API-Key", searchOnlyKey);
                var deniedResp = await client.SendAsync(deniedOcr);
                Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);

                using var deniedDownload = new HttpRequestMessage(HttpMethod.Post, "/api/ocr/packages/pp-ocrv4-mobile/download");
                deniedDownload.Headers.Add("X-API-Key", ocrOnlyKey);
                var deniedPkgResp = await client.SendAsync(deniedDownload);
                Assert.Equal(HttpStatusCode.Forbidden, deniedPkgResp.StatusCode);

                using var allowedOcr = new HttpRequestMessage(HttpMethod.Post, "/api/ocr/recognize");
                allowedOcr.Headers.Add("X-API-Key", ocrOnlyKey);
                var okResp = await client.SendAsync(allowedOcr);
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    [Fact]
    public async Task OcrController_RecognizeProfilesCapabilitiesAndJobs_WorkEndToEnd()
    {
        var hub = new InMemoryConfigHub();
        var profileStore = new OcrProfileStore(hub);
        var adapter = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, true, (_, opts, _) =>
            Task.FromResult(new OcrEngineOutput(
                $"Profile:{opts.AppliedProfile}",
                0.93f,
                "RapidOCR",
                Lines: [new OcrLine($"Profile:{opts.AppliedProfile}", 0.93f)])));

        var service = CreateService(hub, adapter);
        var installer = new OcrPackageInstaller(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IHostApplicationLifetime>(),
            NullLogger<OcrPackageInstaller>.Instance);
        var lifetime = Mock.Of<IHostApplicationLifetime>();
        var jobManager = new OcrBatchJobManager(service, hub, lifetime, rasterizer: null, NullLogger<OcrBatchJobManager>.Instance);

        var controller = new OcrController(
            service,
            hub,
            new ConfigManager(),
            NullLogger<OcrController>.Instance,
            installer,
            profileStore,
            jobManager);

        // 1. Capabilities & Builtin Profiles
        var capsResult = Assert.IsType<OkObjectResult>(await controller.GetCapabilities());
        Assert.NotNull(capsResult.Value);

        // 2. Profile CRUD (Put / Get / Delete)
        var putRes = Assert.IsType<OkObjectResult>((await controller.SaveProfile("invoice-test", new OcrSaveProfileRequest
        {
            Name = "Invoice Test",
            Description = "Custom invoice preset",
            Parameters = new OcrCustomParameters
            {
                Preprocessing = new OcrPreprocessingOptions { Contrast = 1.4f, Grayscale = true },
                Output = new OcrOutputOptions { Format = "markdown" }
            }
        })).Result);
        var savedProfile = Assert.IsType<OcrNamedProfile>(putRes.Value);
        Assert.Equal("invoice-test", savedProfile.Id);
        Assert.False(savedProfile.IsBuiltin);

        // 3. Recognize JSON with custom profile & base64
        var pngBase64 = Convert.ToBase64String(CreateTestPng(256, 128));
        var reqJson = JsonSerializer.Serialize(new OcrRecognizeRequest
        {
            ImageBase64 = pngBase64,
            Profile = "invoice-test"
        });
        var httpContext = new DefaultHttpContext();
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(reqJson));
        httpContext.Request.ContentLength = reqJson.Length;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var recognizeAction = await controller.Recognize();
        var okRecognize = Assert.IsType<OkObjectResult>(recognizeAction.Result);
        var ocrResult = Assert.IsType<OcrResult>(okRecognize.Value);
        Assert.True(ocrResult.IsSuccess);
        Assert.Equal("invoice-test", ocrResult.AppliedProfile);
        Assert.Contains("Profile:invoice-test", ocrResult.FullText);

        // 4. Async batch job lifecycle (application/json + multipart/form-data)
        var jobJson = JsonSerializer.Serialize(new OcrCreateJobRequest
        {
            Items =
            [
                new OcrBatchInputItem { Label = "page-1", ImageBase64 = pngBase64 },
                new OcrBatchInputItem { Label = "page-2", ImageBase64 = pngBase64 }
            ],
            Profile = "invoice-test"
        });
        var jobBytes = Encoding.UTF8.GetBytes(jobJson);
        var jobHttp = new DefaultHttpContext();
        jobHttp.Request.ContentType = "application/json";
        jobHttp.Request.Body = new MemoryStream(jobBytes);
        jobHttp.Request.ContentLength = jobBytes.Length;
        controller.ControllerContext = new ControllerContext { HttpContext = jobHttp };
        var createJobRes = Assert.IsType<AcceptedResult>(await controller.CreateJob());
        var initialJob = Assert.IsType<OcrBatchJobSnapshot>(createJobRes.Value);

        OcrBatchJobSnapshot? completedJob = null;
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(30);
            var pollRes = Assert.IsType<OkObjectResult>(controller.GetJob(initialJob.JobId));
            completedJob = Assert.IsType<OcrBatchJobSnapshot>(pollRes.Value);
            if (completedJob.Status is OcrBatchJobStatus.Succeeded or OcrBatchJobStatus.PartiallySucceeded or OcrBatchJobStatus.Failed)
                break;
        }

        Assert.NotNull(completedJob);
        Assert.Equal(OcrBatchJobStatus.Succeeded, completedJob!.Status);
        Assert.Equal(2, completedJob.SucceededItems);

        // 5. Delete custom profile
        Assert.IsType<OkObjectResult>(await controller.DeleteProfile("invoice-test"));
        Assert.IsType<NotFoundObjectResult>((await controller.GetProfile("invoice-test")).Result);
    }

    [Fact]
    public async Task OcrMcpTools_ListProfilesAndRecognizeImageWithCustomParams_ReturnStructuredResults()
    {
        var hub = new InMemoryConfigHub();
        var profileStore = new OcrProfileStore(hub);
        var adapter = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, true, (_, opts, _) =>
            Task.FromResult(new OcrEngineOutput(
                $"Lang={opts.Language}",
                0.91f,
                "RapidOCR",
                Lines: [new OcrLine($"Lang={opts.Language}", 0.91f)])));

        var service = CreateService(hub, adapter);
        var catalog = new Mock<ISourceCatalog>();
        catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<SourceDescriptor>());

        using var provider = new ServiceCollection()
            .AddSingleton<IComponentConfigHub>(hub)
            .AddSingleton<IOcrProfileStore>(profileStore)
            .AddSingleton<IOcrService>(service)
            .AddSingleton(catalog.Object)
            .BuildServiceProvider();

        var tools = new OcrMcpTools(provider);

        var profilesResult = McpToolResult.Parse(await tools.OcrListProfiles());
        Assert.False(profilesResult.IsError);
        using var profJson = JsonDocument.Parse(profilesResult.Text);
        Assert.True(profJson.RootElement.GetProperty("success").GetBoolean());
        Assert.True(profJson.RootElement.GetProperty("profiles").GetArrayLength() >= 5);

        var pngBase64 = Convert.ToBase64String(CreateTestPng(200, 100));
        var ocrMcpRes = McpToolResult.Parse(await tools.OcrRecognizeImage(
            base64Data: pngBase64,
            preset: "balanced",
            engine: "rapidocr",
            outputFormat: "markdown",
            language: "en",
            minConfidence: 0.4f,
            includeBoxes: false,
            customOptionsJson: "{\"preprocessing\":{\"grayscale\":true,\"contrast\":1.2}}"));

        Assert.False(ocrMcpRes.IsError);
        using var ocrJson = JsonDocument.Parse(ocrMcpRes.Text);
        Assert.True(ocrJson.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("Lang=en", ocrJson.RootElement.GetProperty("fullText").GetString());
        Assert.Equal("markdown", ocrJson.RootElement.GetProperty("format").GetString());
        Assert.Equal("balanced", ocrJson.RootElement.GetProperty("appliedProfile").GetString());
    }

    // ───────────────────────── G-FS-3：REST 与 MCP 路径沙箱（CIFS 兼容 + 逃逸链接拦截） ─────────────────────────

    private sealed class MockLinkProbe(Func<string, FileSystemLinkProbeResult> fn) : IFileSystemLinkProbe
    {
        public FileSystemLinkProbeResult Inspect(string path) => fn(path);
    }

    [Fact]
    public async Task OcrImageInput_And_FileSystemGuards_AllowNonLinkEntries_AndBlockEscapingLinksAcrossMcpAndRest()
    {
        var tempRoot = Directory.CreateTempSubdirectory("rrag-ocr-path-").FullName;
        try
        {
            var srcDir = Directory.CreateDirectory(Path.Combine(tempRoot, "cifs-source")).FullName;
            var imgPath = Path.Combine(srcDir, "probe.png");
            var pngBytes = CreateTestPng(120, 60);
            await File.WriteAllBytesAsync(imgPath, pngBytes);
            var textPath = Path.Combine(srcDir, "note.md");
            await File.WriteAllTextAsync(textPath, "# Normal CIFS note");

            var outsideDir = Directory.CreateDirectory(Path.Combine(tempRoot, "outside")).FullName;
            var outsideImg = Path.Combine(outsideDir, "secret.png");
            await File.WriteAllBytesAsync(outsideImg, pngBytes);

            var catalog = new Mock<ISourceCatalog>();
            catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new SourceDescriptor("TempCifs", srcDir, true, "SourceConfig", AuthorizationName: "TempCifs")]);

            // 1. 常规实体 (含 CIFS mapposix: ReparsePoint 有但 LinkTarget=null) 可通过 OcrImageInput.ReadPathAsync
            var cifsProbe = new MockLinkProbe(p =>
            {
                var native = NativeFileSystemLinkProbe.Instance.Inspect(p);
                return native with { LinkTarget = null, FinalTarget = null };
            });
            var readOk = await OcrImageInput.ReadPathAsync(
                catalog.Object,
                key: null,
                path: imgPath,
                extraAllowedRoots: null,
                allowPdf: false,
                ct: CancellationToken.None,
                linkProbe: cifsProbe);
            Assert.Equal(pngBytes, readOk);

            // 2. 通过模拟指向外部的符号链接，验证 OcrImageInput / SourceScopedFileAccessPolicy / FileSystemController 全部拦截
            var escapeFilePath = Path.Combine(srcDir, "escape.png");
            var escapeProbe = new MockLinkProbe(p =>
            {
                var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
                if (norm.Equals(Path.TrimEndingDirectorySeparator(srcDir), StringComparison.OrdinalIgnoreCase))
                    return new FileSystemLinkProbeResult(true, true, null, null, true);
                if (norm.Equals(Path.GetFullPath(escapeFilePath), StringComparison.OrdinalIgnoreCase))
                    return new FileSystemLinkProbeResult(true, false, outsideImg, outsideImg, true);
                return NativeFileSystemLinkProbe.Instance.Inspect(p);
            });

            await Assert.ThrowsAsync<FileAccessDeniedException>(() =>
                OcrImageInput.ReadPathAsync(catalog.Object, null, escapeFilePath, null, false, CancellationToken.None, escapeProbe));

            var accessPolicy = new SourceScopedFileAccessPolicy(catalog.Object, escapeProbe);
            await Assert.ThrowsAsync<FileAccessDeniedException>(() =>
                accessPolicy.ResolveAsync(escapeFilePath, "TempCifs"));

            var fsController = new FileSystemController(NullLogger<FileSystemController>.Instance, null, null, escapeProbe);
            var fsReadDenied = Assert.IsType<ObjectResult>(await fsController.ReadText(escapeFilePath, srcDir));
            Assert.Equal(StatusCodes.Status403Forbidden, fsReadDenied.StatusCode);

            // 3. BuildDirectoryZip 在 CIFS 非链接文件下保留普通文件，在遇到真实链接时仅跳过链接
            var zipPath = Path.Combine(tempRoot, "cifs.zip");
            FileSystemController.BuildDirectoryZip(srcDir, zipPath, cifsProbe);
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                Assert.Contains(archive.Entries, e => e.FullName == "probe.png");
                Assert.Contains(archive.Entries, e => e.FullName == "note.md");
            }

            // 4. 真实源文件通过 REST POST /api/ocr/recognize JSON { filePath } 与 MCP ocr_recognize_image(filePath) 双向一致成功
            var hub = new InMemoryConfigHub();
            var profileStore = new OcrProfileStore(hub);
            var stubAdapter = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, true, (_, _, _) =>
                Task.FromResult(new OcrEngineOutput("PROBE 7788", 0.99f, "RapidOCR", [new OcrLine("PROBE 7788", 0.99f)])));
            var ocrService = CreateService(hub, stubAdapter);

            using var sp = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IComponentConfigHub>(hub)
                .AddSingleton<IOcrProfileStore>(profileStore)
                .AddSingleton<IOcrService>(ocrService)
                .AddSingleton(catalog.Object)
                .BuildServiceProvider();

            var mcpTools = new OcrMcpTools(sp);
            var mcpFilePathRes = McpToolResult.Parse(await mcpTools.OcrRecognizeImage(filePath: imgPath, engine: "rapidocr"));
            Assert.False(mcpFilePathRes.IsError);
            Assert.Contains("PROBE 7788", mcpFilePathRes.Text);

            var installer = new OcrPackageInstaller(Mock.Of<IHttpClientFactory>(), Mock.Of<IHostApplicationLifetime>(), NullLogger<OcrPackageInstaller>.Instance);
            var restController = new OcrController(ocrService, hub, new ConfigManager(), NullLogger<OcrController>.Instance, installer, profileStore);
            var restPayload = JsonSerializer.Serialize(new OcrRecognizeRequest { FilePath = imgPath });
            var restHttp = new DefaultHttpContext { RequestServices = sp };
            restHttp.Request.ContentType = "application/json";
            restHttp.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(restPayload));
            restHttp.Request.ContentLength = restPayload.Length;
            restController.ControllerContext = new ControllerContext { HttpContext = restHttp };

            var restOk = Assert.IsType<OkObjectResult>((await restController.Recognize(engine: "rapidocr")).Result);
            var restOcr = Assert.IsType<OcrResult>(restOk.Value);
            Assert.Equal("PROBE 7788", restOcr.FullText);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ───────────────────────── G-OCR-4：VLM 思维链泄漏防护与源头抑制门禁 ─────────────────────────

    [Fact]
    public async Task LocalVlmOcrAdapter_CloudVlmOcrEngine_And_OcrService_SuppressThinkingAndStripReasoningBlocks()
    {
        var capturedOptions = new List<ChatOptions?>();
        var cannedReplies = new Queue<ChatResponse>(
        [
            // Case 1: 成对多行 <think>...</think>
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "<think>\n正在分析发票行号...\n核对税率...\n</think>\n\nA-77812\n合计 128.50")),
            // Case 2: Prompt 预填 <think> 导致的孤立 </think> 前导文本 + enableThinking=true 测试
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "内联推理步骤说明\n</think>\nCLEAN-TEXT-2026")),
            // Case 3: 未闭合截断 <think> 残留 -> 应清空而不漏出推理内容
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "<think>模型思考超过 MaxTokens 尚未结束")),
            // Case 4: MEAI TextReasoningContent 与 TextContent 混出
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new TextReasoningContent("这是独立推理轨道内容"),
                    new TextContent("<thought>夹杂标签</thought>FINAL-LINE")
                ]))
        ]);

        var mockClient = new Mock<IChatClient>();
        mockClient.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((_, opts, _) => capturedOptions.Add(opts))
            .ReturnsAsync(() => cannedReplies.Dequeue());

        var fakeCaps = new ChatModelCapabilities(
            SupportsVision: true,
            SupportsToolCalling: false,
            ModelName: "Qwen3.5-0.8B-Instruct-Q4",
            BackendType: "LocalGguf",
            MaxContextTokens: 8192);

        var localVlm = new LocalVlmOcrAdapter(() => (true, mockClient.Object, fakeCaps));
        Assert.True(localVlm.IsAvailable);

        var hub = new InMemoryConfigHub();
        var service = CreateService(hub, localVlm);
        var frame = new OcrImageFrame(CreateTestPng(80, 80), "image/png", 80, 80, "TESTSHA");

        // 1. OcrService 默认调用 LocalVlm -> EnableThinking 默认关闭 (false)，成对多行思考被剥离，缓存与输出均干净
        var res1 = await service.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "local_vlm" },
            Output = new OcrOutputOptions { UseCache = true }
        });
        Assert.True(res1.IsSuccess);
        Assert.DoesNotContain("<think", res1.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</think", res1.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("核对税率", res1.FullText);
        Assert.Equal(["A-77812", "合计 128.50"], res1.Lines.Select(l => l.Text).ToArray());
        Assert.Equal(false, capturedOptions[0]!.AdditionalProperties!["EnableThinking"]);

        // 验证二次命中缓存也是清洗后的干净结果
        var res1Cached = await service.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "local_vlm" },
            Output = new OcrOutputOptions { UseCache = true }
        });
        Assert.True(res1Cached.CacheHit);
        Assert.DoesNotContain("<think", res1Cached.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.Single(capturedOptions);

        // 2. 孤立闭合 </think> 与显式 enableThinking=true 开关透传验证
        var res2 = await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = true });
        Assert.Equal("CLEAN-TEXT-2026", res2.Text);
        Assert.Equal(true, capturedOptions[1]!.AdditionalProperties!["EnableThinking"]);

        // 3. 未闭合 <think> 截断 -> 清空无泄漏
        var res3 = await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions());
        Assert.Empty(res3.Text);
        Assert.Empty(res3.Lines ?? []);

        // 4. TextReasoningContent + TextContent(<thought>) -> 只留最终 TextContent 正文
        var res4 = await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions());
        Assert.Equal("FINAL-LINE", res4.Text);
        Assert.DoesNotContain("独立推理轨道", res4.Text);
        Assert.DoesNotContain("夹杂标签", res4.Text);

        // 5. CloudVlmOcrEngine 内联 <think>/<thought> 输出同样必须被净除
        var cloudHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"<think>\\nCloud thinking process\\n</think>\\nCloud Clean Result\"}}]}",
                Encoding.UTF8,
                "application/json")
        });
        using var cloudHttp = new HttpClient(cloudHandler);
        using var cloudVlm = new CloudVlmOcrEngine(cloudHttp, "test-token", "https://api.example.invalid/v1", "Qwen/Qwen3-VL-Thinking");
        var cloudOut = await cloudVlm.RecognizeAsync(frame, new OcrEffectiveOptions());
        Assert.True(cloudOut.IsSuccess);
        Assert.Equal("Cloud Clean Result", cloudOut.Text);
        Assert.Equal("Cloud Clean Result", Assert.Single(cloudOut.Lines!).Text);
    }

    [Fact]
    public async Task LocalVlm_AppliesNonThinkingAntiCollapseTemp_And_AutoRouteRanksCloudVlmBeforeLocalVlmFallback()
    {
        var capturedTemps = new List<float?>();
        var mockClient = new Mock<IChatClient>();
        mockClient.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((_, opts, _) => capturedTemps.Add(opts?.Temperature))
            .ReturnsAsync(() => new ChatResponse(new ChatMessage(ChatRole.Assistant, "LocalVlm Ok")));

        var fakeCaps = new ChatModelCapabilities(
            SupportsVision: true,
            SupportsToolCalling: false,
            ModelName: "Qwen3.5-0.8B-Instruct-Q4",
            BackendType: "LocalGguf",
            MaxContextTokens: 8192);
        var localVlm = new LocalVlmOcrAdapter(() => (true, mockClient.Object, fakeCaps));
        var frame = new OcrImageFrame(CreateTestPng(80, 80), "image/png", 80, 80, "SHA-TEMP");

        // 1. EnableThinking=false + default near-zero Temp (0.01f) -> auto-lifted to 0.7f to avoid Qwen3.5 greedy EOS collapse
        await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = false, Temperature = 0.01f });
        // 2. Explicit non-zero Temp (0.35f) or EnableThinking=true -> respects caller setting
        await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = false, Temperature = 0.35f });
        await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = true, Temperature = 0.01f });

        Assert.Equal(3, capturedTemps.Count);
        Assert.Equal(0.7f, capturedTemps[0]!.Value, 2);
        Assert.Equal(0.35f, capturedTemps[1]!.Value, 2);
        Assert.Equal(0.01f, capturedTemps[2]!.Value, 2);

        // 3. Even when LocalVlm is registered ahead of CloudVlm in DI order, unavailable RapidOcr routes auto/fallback -> CloudVlm first
        var unavailableRapid = new StubAdapter("rapid_ocr", "RapidOCR", OcrEngineKind.LocalCompute, isAvailable: false,
            (_, _, _) => throw new InvalidOperationException("should not run"));
        var stubCloud = new StubAdapter("cloud_vlm", "CloudVLM", OcrEngineKind.RemoteIo, isAvailable: true,
            (_, _, _) => Task.FromResult(new OcrEngineOutput("Cloud Fast", 0.96f, "CloudVLM")));
        var stubLocal = new StubAdapter("local_vlm", "LocalVLM", OcrEngineKind.LocalCompute, isAvailable: true,
            (_, _, _) => Task.FromResult(new OcrEngineOutput("Local Offline Fallback", 0.94f, "LocalVLM")));

        var hub = new InMemoryConfigHub();
        var service = CreateService(hub, stubLocal, unavailableRapid, stubCloud);

        Assert.Equal("CloudVLM", service.EngineName);

        var autoRes = await service.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "auto" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.True(autoRes.IsSuccess);
        Assert.Equal("Cloud Fast", autoRes.FullText);
        Assert.Equal(1, stubCloud.CallCount);
        Assert.Equal(0, stubLocal.CallCount);

        // With semantic prompt: still ranks CloudVLM ahead of LocalVLM unless caller explicitly picked local_vlm
        var promptRes = await service.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "auto" },
            Vlm = new OcrVlmOptions { Prompt = "Extract invoice number" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.Equal("Cloud Fast", promptRes.FullText);
        Assert.Equal(2, stubCloud.CallCount);
        Assert.Equal(0, stubLocal.CallCount);

        // When CloudVLM fails in auto mode, degrades cleanly to LocalVLM fallback
        var failingCloud = new StubAdapter("cloud_vlm", "CloudVLM", OcrEngineKind.RemoteIo, isAvailable: true,
            (_, _, _) => Task.FromResult(new OcrEngineOutput(string.Empty, 0f, "CloudVLM", IsSuccess: false, ErrorMessage: "upstream-502")));
        var fallbackSvc = CreateService(hub, stubLocal, unavailableRapid, failingCloud);
        var degradedRes = await fallbackSvc.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "auto" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.True(degradedRes.IsSuccess);
        Assert.True(degradedRes.Degraded);
        Assert.Equal("Local Offline Fallback", degradedRes.FullText);
    }

    [Fact]
    public async Task LocalVlm_StripsNullBytes_AppliesSafeSampling_UpdatesActivity_And_ExplicitFailureReportsActualEngineName()
    {
        ChatOptions? capturedOpts = null;
        int activityCount = 0;
        var responses = new Queue<string>(["\0Port \0Proxy\0", "\0\0\n\0"]);

        var mockClient = new Mock<IChatClient>();
        mockClient.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((_, opts, _) => capturedOpts = opts)
            .ReturnsAsync(() => new ChatResponse(new ChatMessage(ChatRole.Assistant, responses.Dequeue())));

        var fakeCaps = new ChatModelCapabilities(
            SupportsVision: true,
            SupportsToolCalling: false,
            ModelName: "Qwen3.5-0.8B-Instruct-Q4",
            BackendType: "LocalGguf",
            MaxContextTokens: 8192);
        var localVlm = new LocalVlmOcrAdapter(
            () => (true, mockClient.Object, fakeCaps),
            onActivity: () => activityCount++);
        var frame = new OcrImageFrame(CreateTestPng(80, 80), "image/png", 80, 80, "SHA-NUL");

        // 1. NUL bytes inside content are stripped, sampling params disable MinP/penalties, activity invoked before & after
        var res1 = await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = false, Temperature = 0.01f });
        Assert.True(res1.IsSuccess);
        Assert.Equal("Port Proxy", res1.Text);
        Assert.DoesNotContain("\0", res1.Text, StringComparison.Ordinal);
        Assert.Equal(2, activityCount);
        Assert.NotNull(capturedOpts);
        Assert.Equal(0.8f, capturedOpts!.TopP!.Value, 2);
        Assert.Equal(0f, capturedOpts.FrequencyPenalty!.Value, 2);
        Assert.Equal(0f, capturedOpts.PresencePenalty!.Value, 2);
        Assert.Equal(1.0f, (float)capturedOpts.AdditionalProperties!["RepeatPenalty"]!, 2);
        Assert.Equal(20, (int)capturedOpts.AdditionalProperties["TopK"]!);
        Assert.Equal(0.0f, (float)capturedOpts.AdditionalProperties["MinP"]!, 2);

        // 2. Pure NUL output strips cleanly to empty text with 0 lines (never lineCount == 1)
        var res2 = await localVlm.RecognizeAsync(frame, new OcrEffectiveOptions { EnableThinking = false });
        Assert.True(res2.IsSuccess);
        Assert.Equal(string.Empty, res2.Text);
        Assert.Empty(res2.Lines!);

        // 3. When explicit local_vlm fails, OcrService reports LocalVLM DisplayName rather than primary CloudVLM
        var stubCloud = new StubAdapter("cloud_vlm", "云端多模态视觉模型 (Cloud VLM)", OcrEngineKind.RemoteIo, isAvailable: true,
            (_, _, _) => Task.FromResult(new OcrEngineOutput("cloud", 0.96f, "CloudVLM")));
        var failingLocal = new StubAdapter("local_vlm", "本地视觉模型 (Qwen3.5)", OcrEngineKind.LocalCompute, isAvailable: true,
            (_, _, _) => Task.FromResult(new OcrEngineOutput(string.Empty, 0f, "本地视觉模型 (Qwen3.5)", IsSuccess: false, ErrorMessage: "simulated-failure")));

        var svc = CreateService(new InMemoryConfigHub(), stubCloud, failingLocal);
        var failedRes = await svc.RecognizeAsync(frame.EncodedBytes, new OcrCustomParameters
        {
            Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "local_vlm" },
            Output = new OcrOutputOptions { UseCache = false }
        });
        Assert.False(failedRes.IsSuccess);
        Assert.Equal("本地视觉模型 (Qwen3.5)", failedRes.EngineName);
        Assert.Contains("simulated-failure", failedRes.ErrorMessage);
    }
}
