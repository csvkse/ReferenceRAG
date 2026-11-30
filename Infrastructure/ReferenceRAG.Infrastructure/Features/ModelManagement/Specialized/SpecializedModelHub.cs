using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Infrastructure.Features.ModelManagement.Specialized;

public static class SpecializedCapability
{
    public const string Ocr = "ocr";
    public const string Ner = "ner";
}

public sealed record SpecializedModelPackageDto(
    string Id,
    string Capability,
    string DisplayName,
    string Description,
    string RepoId,
    string ModelFile,
    string? VocabFile,
    string? ModelPath,
    string? VocabPath,
    bool IsDownloaded,
    bool IsActive,
    string EstimatedSize,
    IReadOnlyList<string> Tags);

public interface ISpecializedModelAdapter
{
    string Capability { get; }
    IReadOnlyList<SpecializedModelPackageDto> ListPackages();
    Task<SpecializedModelPackageDto> DownloadAsync(string packageId, string? customRepoId = null, string? customModelFile = null, string? customVocabFile = null, CancellationToken ct = default);
    SpecializedModelPackageDto Activate(string packageId);
    void Deactivate();
}

public sealed class NerSpecializedAdapter : ISpecializedModelAdapter
{
    private readonly ConfigManager _configManager;
    private readonly Func<HttpClient>? _httpClientFactory;

    public string Capability => SpecializedCapability.Ner;

    private static readonly (string Id, string DisplayName, string Description, string RepoId, string ModelFile, string VocabFile, string Size, string[] Tags)[] Recommended =
    {
        (
            "ner_bert_mini_quantized_zh",
            "BERT-Mini 中文轻量量化 NER (ONNX INT8)",
            "轻量高速中文命名实体识别模型（CPU 毫秒级推理，含 ONNX 量化权重、vocab.txt 与 config.json）",
            "TomatoMTL/bert-mini-finetuned-ner-chinese-onnx",
            "onnx/model_quantized.onnx",
            "vocab.txt",
            "~15 MB",
            new[] { "中文", "轻量", "INT8", "ONNX", "推荐" }
        ),
        (
            "ner_bert_chinese_onnx",
            "BERT-Base 中文全量 NER (bert-chinese-ner-onnx)",
            "标准 12 层中文 BERT 命名实体识别 ONNX 模型（支持人名、地名、机构等 BIO 序列标注）",
            "TangoBeeAkto/bert-chinese-ner-onnx",
            "model.onnx",
            "vocab.txt",
            "~390 MB",
            new[] { "中文", "BERT-Base", "ONNX" }
        )
    };

    public NerSpecializedAdapter(ConfigManager configManager, Func<HttpClient>? httpClientFactory = null)
    {
        _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
        _httpClientFactory = httpClientFactory;
    }

    public IReadOnlyList<SpecializedModelPackageDto> ListPackages()
    {
        var cfg = _configManager.Load();
        var modelsRoot = cfg.ModelsRootPath ?? "models";
        var nerRoot = Path.Combine(modelsRoot, "ner");
        var activePath = cfg.Ner?.OnnxModelPath;
        var list = new List<SpecializedModelPackageDto>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in Recommended)
        {
            var safeDir = Path.Combine(nerRoot, rec.RepoId.Replace('/', '_'));
            var localModel = Path.Combine(safeDir, "model.onnx");
            var localVocab = Path.Combine(safeDir, "vocab.txt");
            bool downloaded = File.Exists(localModel) && new FileInfo(localModel).Length > 0;
            bool active = downloaded && !string.IsNullOrWhiteSpace(activePath) &&
                          string.Equals(Path.GetFullPath(localModel), Path.GetFullPath(activePath), StringComparison.OrdinalIgnoreCase);
            seenDirs.Add(Path.GetFullPath(safeDir));
            list.Add(new SpecializedModelPackageDto(
                rec.Id,
                SpecializedCapability.Ner,
                rec.DisplayName,
                rec.Description,
                rec.RepoId,
                rec.ModelFile,
                rec.VocabFile,
                downloaded ? localModel : null,
                File.Exists(localVocab) ? localVocab : null,
                downloaded,
                active,
                rec.Size,
                rec.Tags));
        }

        if (Directory.Exists(nerRoot))
        {
            foreach (var file in Directory.EnumerateFiles(nerRoot, "*.onnx", SearchOption.AllDirectories).Take(40))
            {
                var dir = Path.GetDirectoryName(file) ?? string.Empty;
                var fullDir = Path.GetFullPath(dir);
                if (!seenDirs.Add(fullDir)) continue;
                var vocab = Path.Combine(dir, "vocab.txt");
                var folderName = Path.GetFileName(dir);
                bool active = !string.IsNullOrWhiteSpace(activePath) &&
                              string.Equals(Path.GetFullPath(file), Path.GetFullPath(activePath), StringComparison.OrdinalIgnoreCase);
                list.Add(new SpecializedModelPackageDto(
                    $"ner_local_{folderName}",
                    SpecializedCapability.Ner,
                    $"本地 NER 模型 ({folderName})",
                    $"本地目录 {dir}",
                    folderName,
                    Path.GetFileName(file),
                    File.Exists(vocab) ? "vocab.txt" : null,
                    file,
                    File.Exists(vocab) ? vocab : null,
                    true,
                    active,
                    $"{Math.Max(1, new FileInfo(file).Length / (1024 * 1024))} MB",
                    new[] { "本地", "ONNX" }));
            }
        }

        return list;
    }

    public async Task<SpecializedModelPackageDto> DownloadAsync(
        string packageId,
        string? customRepoId = null,
        string? customModelFile = null,
        string? customVocabFile = null,
        CancellationToken ct = default)
    {
        var rec = Recommended.FirstOrDefault(r => string.Equals(r.Id, packageId, StringComparison.OrdinalIgnoreCase));
        var repoId = !string.IsNullOrWhiteSpace(customRepoId)
            ? customRepoId.Trim()
            : (rec.Id != null ? rec.RepoId : "TomatoMTL/bert-mini-finetuned-ner-chinese-onnx");
        var modelFile = !string.IsNullOrWhiteSpace(customModelFile)
            ? customModelFile.Trim()
            : (rec.Id != null ? rec.ModelFile : null);
        var vocabFile = !string.IsNullOrWhiteSpace(customVocabFile)
            ? customVocabFile.Trim()
            : (rec.Id != null ? rec.VocabFile : "vocab.txt");

        var cfg = _configManager.Load();
        var nerRoot = Path.Combine(cfg.ModelsRootPath ?? "models", "ner");
        var safeName = repoId.Replace('/', '_').Replace('\\', '_');
        var targetDir = Path.Combine(nerRoot, safeName);
        Directory.CreateDirectory(targetDir);

        var baseUrl = string.IsNullOrWhiteSpace(cfg.ModelHub?.HfEndpoint)
            ? "https://hf-mirror.com"
            : cfg.ModelHub.HfEndpoint.TrimEnd('/');

        var http = _httpClientFactory?.Invoke() ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        if (!string.IsNullOrWhiteSpace(cfg.ModelHub?.HfToken))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ModelHub.HfToken);

        async Task<string> FetchAsync(string subPath, string localName)
        {
            var dest = Path.Combine(targetDir, localName);
            if (File.Exists(dest) && new FileInfo(dest).Length > 0) return dest;
            var url = $"{baseUrl}/{repoId}/resolve/main/{subPath.TrimStart('/')}";
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            await resp.Content.CopyToAsync(fs, ct);
            return dest;
        }

        var localVocab = await FetchAsync(vocabFile, "vocab.txt");
        try { await FetchAsync("config.json", "config.json"); } catch { }

        string localOnnx;
        if (!string.IsNullOrWhiteSpace(modelFile))
        {
            localOnnx = await FetchAsync(modelFile, "model.onnx");
        }
        else
        {
            string? resolved = null;
            Exception? lastEx = null;
            foreach (var candidate in new[] { "model.onnx", "onnx/model.onnx", "onnx/model_quantized.onnx" })
            {
                try { resolved = await FetchAsync(candidate, "model.onnx"); break; }
                catch (Exception ex) { lastEx = ex; }
            }
            localOnnx = resolved ?? throw (lastEx ?? new FileNotFoundException("未在仓库中找到 ONNX 模型文件"));
        }

        cfg.Ner ??= new NerConfig();
        cfg.Ner.OnnxModelName = repoId;
        cfg.Ner.OnnxModelPath = localOnnx;
        cfg.Ner.OnnxVocabPath = localVocab;
        _configManager.Save(cfg);

        return ListPackages().First(p =>
            string.Equals(p.RepoId, repoId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.ModelPath, localOnnx, StringComparison.OrdinalIgnoreCase));
    }

    public SpecializedModelPackageDto Activate(string packageId)
    {
        var pkg = ListPackages().FirstOrDefault(p => string.Equals(p.Id, packageId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"未找到 NER 模型包: {packageId}");
        if (!pkg.IsDownloaded || string.IsNullOrWhiteSpace(pkg.ModelPath) || !File.Exists(pkg.ModelPath))
            throw new InvalidOperationException($"模型包尚未下载: {pkg.DisplayName}");

        var cfg = _configManager.Load();
        cfg.Ner ??= new NerConfig();
        cfg.Ner.OnnxModelName = pkg.RepoId;
        cfg.Ner.OnnxModelPath = pkg.ModelPath;
        cfg.Ner.OnnxVocabPath = pkg.VocabPath;
        _configManager.Save(cfg);

        return pkg with { IsActive = true };
    }

    public void Deactivate()
    {
        var cfg = _configManager.Load();
        cfg.Ner ??= new NerConfig();
        cfg.Ner.OnnxModelName = null;
        cfg.Ner.OnnxModelPath = null;
        cfg.Ner.OnnxVocabPath = null;
        _configManager.Save(cfg);
    }
}

public sealed class SpecializedModelHub
{
    private readonly IReadOnlyDictionary<string, ISpecializedModelAdapter> _adapters;

    public SpecializedModelHub(IEnumerable<ISpecializedModelAdapter> adapters)
    {
        _adapters = adapters.ToDictionary(a => a.Capability, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<SpecializedModelPackageDto> ListAll(string? capability = null)
    {
        if (!string.IsNullOrWhiteSpace(capability) && _adapters.TryGetValue(capability.Trim(), out var adapter))
            return adapter.ListPackages();
        return _adapters.Values.SelectMany(a => a.ListPackages()).ToList();
    }

    public ISpecializedModelAdapter GetAdapter(string capability)
        => _adapters.TryGetValue(capability, out var adapter)
            ? adapter
            : throw new KeyNotFoundException($"未注册的专用模型能力: {capability}");
}
