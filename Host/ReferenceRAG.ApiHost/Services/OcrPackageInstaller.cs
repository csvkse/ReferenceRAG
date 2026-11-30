using System.Collections.Concurrent;
using System.Security.Cryptography;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.ApiHost.Services;

public sealed record OcrPackageProgress(string PackageId, string Status, double ProgressPercentage, string Message);

public sealed class OcrPackageInstaller(
    IHttpClientFactory httpClientFactory,
    IHostApplicationLifetime lifetime,
    ILogger<OcrPackageInstaller> logger,
    RapidOcrOnnxEngine? rapidOcrEngine = null)
{
    private readonly ConcurrentDictionary<string, OcrPackageProgress> _progress = new(StringComparer.Ordinal);

    public OcrPackageProgress GetProgress(string root, OcrModelPackage package) =>
        _progress.TryGetValue(package.DirectoryUnder(root), out var progress) ? progress : package.IsInstalled(root)
            ? new(package.Id, "Completed", 100, "OCR 模型包已安装")
            : new(package.Id, "Idle", 0, "未处于下载任务中");

    public void Start(string root, OcrModelPackage package)
    {
        var target = package.DirectoryUnder(root);
        lock (_progress)
        {
            if (_progress.TryGetValue(target, out var active) && active.Status == "Downloading") return;
            _progress[target] = new(package.Id, "Downloading", 0, "正在连接 RapidOCR 模型仓库");
            _ = Task.Run(() => InstallAsync(target, package));
        }
    }

    private async Task InstallAsync(string target, OcrModelPackage package)
    {
        var staging = target + ".download-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(staging);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            cts.CancelAfter(TimeSpan.FromMinutes(15));
            using var client = httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ReferenceRAG-OCR");
            var assets = package.Assets;
            for (var i = 0; i < assets.Length; i++)
            {
                var asset = assets[i];
                var destination = Path.Combine(staging, asset.FileName);
                using var response = await client.GetAsync(asset.DownloadUri, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cts.Token);
                await using var output = File.Create(destination);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cts.Token)) != 0)
                {
                    total += read;
                    if (total > asset.Bytes) throw new InvalidDataException($"{asset.FileName} 的下载大小异常。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    var fraction = total / (double)asset.Bytes;
                    _progress[target] = new(package.Id, "Downloading", (i + fraction) * 98 / assets.Length,
                        $"下载并校验 {i + 1}/{assets.Length} · {asset.FileName}");
                }
                if (total != asset.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{asset.FileName} 的 SHA-256 校验失败。");
            }

            cts.Token.ThrowIfCancellationRequested();
            if (rapidOcrEngine != null)
            {
                try { await rapidOcrEngine.UnloadAsync(); } catch { }
            }
            Directory.CreateDirectory(target);
            foreach (var asset in package.Assets)
                File.Move(Path.Combine(staging, asset.FileName), Path.Combine(target, asset.FileName), overwrite: true);
            _progress[target] = new(package.Id, "Completed", 100, "OCR 模型包已下载并通过完整性校验");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OCR 模型包 {PackageId} 安装失败", package.Id);
            var message = ex switch
            {
                InvalidDataException => ex.Message,
                HttpRequestException { StatusCode: { } status } => $"模型仓库返回 HTTP {(int)status}，请稍后重试。",
                OperationCanceledException => "模型下载已取消或超时，请重试。",
                _ => "模型包下载或写入失败，请检查网络和模型目录后重试。"
            };
            _progress[target] = new(package.Id, "Failed", 0, message);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException ex) { logger.LogWarning(ex, "清理 OCR 下载临时目录失败"); }
            catch (UnauthorizedAccessException ex) { logger.LogWarning(ex, "清理 OCR 下载临时目录失败"); }
        }
    }
}
