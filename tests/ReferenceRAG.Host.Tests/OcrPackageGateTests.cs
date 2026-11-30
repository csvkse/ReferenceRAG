using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Net;
using System.Security.Cryptography;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Controllers;
using ReferenceRAG.Service.McpTools;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class OcrPackageGateTests
{
    [Fact]
    public async Task McpRejectsAnUnregisteredPathAndNonImageBytesBeforeStartingOcr()
    {
        var catalog = new Mock<ISourceCatalog>();
        catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<SourceDescriptor>());
        using var provider = new ServiceCollection().AddSingleton(catalog.Object).BuildServiceProvider();
        var tool = new OcrMcpTools(provider);

        var denied = McpToolResult.Parse(await tool.OcrRecognizeImage(filePath: Path.Combine(Path.GetTempPath(), "unregistered.png")));
        Assert.True(denied.IsError);
        Assert.Contains("可访问的数据源", denied.Text);
        var invalid = McpToolResult.Parse(await tool.OcrRecognizeImage(base64Data: Convert.ToBase64String("not an image"u8)));
        Assert.True(invalid.IsError);
        Assert.Contains("无效的图像输入", invalid.Text);
    }

    [Fact]
    public async Task InstallerVerifiesHashesBeforePublishingAndCanRetry()
    {
        var root = Directory.CreateTempSubdirectory("ocr-install-gate-");
        try
        {
            var bytes = "model fixture"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            OcrModelAsset Asset(string name) => new(name, hash, bytes.Length);
            var package = new OcrModelPackage("fixture", "fixture", "fixture", 0,
                Asset("det.onnx"), Asset("cls.onnx"), Asset("rec.onnx"), Asset("keys.txt"));
            using var handler = new FixtureDownloader(bytes);
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
            var installer = new OcrPackageInstaller(factory.Object, Mock.Of<IHostApplicationLifetime>(), NullLogger<OcrPackageInstaller>.Instance);

            installer.Start(root.FullName, package);
            await WaitForResultAsync("Failed");
            Assert.False(Directory.Exists(package.DirectoryUnder(root.FullName)));

            handler.Corrupt = false;
            installer.Start(root.FullName, package);
            await WaitForResultAsync("Completed");
            Assert.True(package.IsInstalled(root.FullName));
            foreach (var asset in package.Assets)
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(package.DirectoryUnder(root.FullName), asset.FileName)));

            var detectorPath = Path.Combine(package.DirectoryUnder(root.FullName), package.Detector.FileName);
            await File.WriteAllBytesAsync(detectorPath, new byte[bytes.Length]);
            Assert.True(package.IsInstalled(root.FullName));
            installer.Start(root.FullName, package);
            await WaitForResultAsync("Completed");
            Assert.Equal(bytes, await File.ReadAllBytesAsync(detectorPath));

            async Task WaitForResultAsync(string expected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (installer.GetProgress(root.FullName, package).Status == "Downloading")
                    await Task.Delay(10, timeout.Token);
                Assert.Equal(expected, installer.GetProgress(root.FullName, package).Status);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class FixtureDownloader(byte[] bytes) : HttpMessageHandler
    {
        public bool Corrupt { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(request.Headers.UserAgent.Any(agent => agent.Product?.Name == "ReferenceRAG-OCR")
                ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = new ByteArrayContent(Corrupt ? new byte[bytes.Length] : bytes)
            });
    }

    [Fact]
    public async Task PackageListingRejectsPlaceholderWeightsAndUnknownPackage()
    {
        var root = Directory.CreateTempSubdirectory("ocr-package-gate-");
        try
        {
            foreach (var file in new[] { "ch_PP-OCRv4_det_infer.onnx", "ch_PP-OCRv4_rec_infer.onnx", "ch_ppocr_mobile_v2.0_cls_infer.onnx", "ppocr_keys_v1.txt" })
                await File.WriteAllBytesAsync(Path.Combine(root.FullName, file), new byte[1024]);
            var config = new Mock<IComponentConfigHub>();
            config.Setup(h => h.GetOptionsAsync<OcrExecutionOptions>("ocr", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OcrExecutionOptions { CustomModelDirectory = root.FullName });
            var installer = new OcrPackageInstaller(Mock.Of<IHttpClientFactory>(), Mock.Of<IHostApplicationLifetime>(),
                NullLogger<OcrPackageInstaller>.Instance);
            var controller = new OcrController(Mock.Of<IOcrService>(), config.Object, new ConfigManager(), NullLogger<OcrController>.Instance, installer);

            var result = await controller.GetPackages();
            var list = Assert.IsType<List<OcrPackageItem>>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.All(list, package => Assert.False(package.IsDownloaded));
            Assert.IsType<NotFoundObjectResult>(await controller.DownloadPackage("unknown"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
