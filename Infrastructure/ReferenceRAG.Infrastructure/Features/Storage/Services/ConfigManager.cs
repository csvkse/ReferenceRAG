using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Infrastructure.Features.Storage.Bootstrap;
using ReferenceRAG.Infrastructure.Features.Storage.Migrations;

namespace ReferenceRAG.Core.Services;

/// <summary>
/// 配置管理器 - 统一从 appsettings.json 读取和保存 ReferenceRAG 配置
/// </summary>
public class ConfigManager
{
    private ObsidianRagConfig? _config;
    private static readonly ILogger _logger = StaticLogger.GetLogger("ConfigManager");
    private static readonly object _fileLock = new();
    private readonly string? _customConfigPath;

    public ConfigManager(ObsidianRagConfig? initialConfig = null, string? customConfigPath = null)
    {
        _config = initialConfig;
        _customConfigPath = customConfigPath;
        if (_config != null)
        {
            ApplyEnvironmentVariables(_config);
        }
    }

    /// <summary>
    /// 手动设置内存配置（主要用于测试或动态切换）
    /// </summary>
    public void SetConfig(ObsidianRagConfig config)
    {
        lock (_fileLock)
        {
            _config = config;
        }
    }

    private static readonly JsonSerializerOptions _readOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private string GetAppSettingsPath()
    {
        return _customConfigPath ?? ConfigPathResolver.ResolveConfigPath();
    }

    public static string GetConfigPath() => ConfigPathResolver.ResolveConfigPath();

    /// <summary>
    /// 加载配置 - 仅从 appsettings.json 的 ReferenceRAG 节读取
    /// </summary>
    public ObsidianRagConfig Load()
    {
        if (_config != null) return _config;

        lock (_fileLock)
        {
            if (_config != null) return _config;

            var appSettingsPath = GetAppSettingsPath();
            // 确保配置文件就绪（缺失自动创建、损坏自动自愈、存量自动迁移）
            ConfigBootstrap.EnsureInitialized(customConfigPath: appSettingsPath);

            if (File.Exists(appSettingsPath))
            {
                try
                {
                    var json = File.ReadAllText(appSettingsPath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("ReferenceRAG", out var ragConfig))
                    {
                        _config = ragConfig.Deserialize<ObsidianRagConfig>(_readOptions);
                        if (_config != null)
                        {
                            _logger.LogInformation("[ConfigManager] 已从 appsettings.json 加载配置 (SchemaVersion {Version})", _config.SchemaVersion);
                            ApplyEnvironmentVariables(_config);
                            return _config;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"[ConfigManager] 配置文件解析失败: {ex.Message}");
                }
            }

            _config ??= new ObsidianRagConfig();
            ApplyEnvironmentVariables(_config);

            return _config;
        }
    }

    /// <summary>
    /// 保存配置 - 写回 appsettings.json 的 ReferenceRAG 节
    /// </summary>
    public void Save(ObsidianRagConfig config)
    {
        lock (_fileLock)
        {
            var appSettingsPath = GetAppSettingsPath();

            try
            {
                var dir = Path.GetDirectoryName(appSettingsPath);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                JsonObject root;
                if (File.Exists(appSettingsPath))
                {
                    var json = File.ReadAllText(appSettingsPath);
                    root = JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
                }
                else
                {
                    root = new JsonObject();
                }

                config.SchemaVersion = 2;
                root["ReferenceRAG"] = JsonSerializer.SerializeToNode(config, _writeOptions) ?? new JsonObject();
                File.WriteAllText(appSettingsPath, root.ToJsonString(_writeOptions));

                _config = config;
                if (!string.IsNullOrWhiteSpace(config.ModelHub?.HfToken))
                {
                    Environment.SetEnvironmentVariable("HF_TOKEN", config.ModelHub.HfToken);
                }
                if (!string.IsNullOrWhiteSpace(config.ModelHub?.HfEndpoint))
                {
                    Environment.SetEnvironmentVariable("HF_ENDPOINT", config.ModelHub.HfEndpoint);
                }
                _logger.LogInformation($"[ConfigManager] 配置已保存到: {appSettingsPath}");
            }
            catch (Exception ex)
            {
                _logger.LogError($"[ConfigManager] 保存配置失败: {ex.Message}");
                throw;
            }
        }
    }

    /// <summary>
    /// 添加源文件夹
    /// </summary>
    public bool AddSource(SourceFolder source)
    {
        var config = Load();

        if (config.Sources.Any(s => s.Path.Equals(source.Path, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation($"[ConfigManager] 源路径已存在: {source.Path}");
            return false;
        }

        if (string.IsNullOrEmpty(source.Name))
        {
            source.Name = Path.GetFileName(source.Path) ?? $"Source{config.Sources.Count + 1}";
        }

        if (source.FilePatterns == null || source.FilePatterns.Count == 0)
        {
            source.FilePatterns = new List<string> { "*.md", "*.txt" };
        }

        config.Sources.Add(source);
        Save(config);

        _logger.LogInformation($"[ConfigManager] 已添加源: {source.Name} ({source.Path})");
        return true;
    }

    /// <summary>
    /// 重绑连接器后同步迁移源的投影路径。
    /// 源是连接器在「源管理」中的投影，若只改连接器 target_path 而不迁移源路径，
    /// 旧路径会残留为 Unlinked 投影、新路径会多出一条「仅知识库」行。
    /// </summary>
    /// <returns>迁移后的源；未命中或目标路径冲突时返回 null（不视为错误）</returns>
    public SourceFolder? RenameSourcePath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return null;
        }

        var config = Load();
        var source = config.Sources.FirstOrDefault(s => s.Path.Equals(oldPath, StringComparison.OrdinalIgnoreCase));
        if (source == null)
        {
            return null;
        }

        if (config.Sources.Any(s => !ReferenceEquals(s, source) && s.Path.Equals(newPath, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation("[ConfigManager] 迁移源路径跳过：目标路径已存在 {Path}", newPath);
            return null;
        }

        source.Path = newPath;
        Save(config);

        _logger.LogInformation("[ConfigManager] 已迁移源路径: {Name} {Old} -> {New}", source.Name, oldPath, newPath);
        return source;
    }

    /// <summary>
    /// 移除源文件夹
    /// </summary>
    public bool RemoveSource(string pathOrName)
    {
        var config = Load();

        var source = config.Sources.FirstOrDefault(s =>
            s.Path.Equals(pathOrName, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Equals(pathOrName, StringComparison.OrdinalIgnoreCase));

        if (source == null)
        {
            _logger.LogInformation($"[ConfigManager] 未找到源: {pathOrName}");
            return false;
        }

        config.Sources.Remove(source);
        Save(config);

        _logger.LogInformation($"[ConfigManager] 已移除源: {source.Name}");
        return true;
    }

    /// <summary>
    /// 启用/禁用源
    /// </summary>
    public bool ToggleSource(string pathOrName, bool enabled)
    {
        var config = Load();

        var source = config.Sources.FirstOrDefault(s =>
            s.Path.Equals(pathOrName, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Equals(pathOrName, StringComparison.OrdinalIgnoreCase));

        if (source == null)
        {
            _logger.LogInformation($"[ConfigManager] 未找到源: {pathOrName}");
            return false;
        }

        source.Enabled = enabled;
        Save(config);

        _logger.LogInformation($"[ConfigManager] 已{(enabled ? "启用" : "禁用")}源: {source.Name}");
        return true;
    }

    /// <summary>
    /// 获取所有启用的源
    /// </summary>
    public List<SourceFolder> GetEnabledSources()
    {
        var config = Load();
        return config.Sources.Where(s => s.Enabled).ToList();
    }

    /// <summary>
    /// 应用环境变量覆盖
    /// </summary>
    private void ApplyEnvironmentVariables(ObsidianRagConfig config)
    {
        LoadDotEnvDevIfPresent();

        var sourcePath = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_SOURCE_PATH");
        if (!string.IsNullOrEmpty(sourcePath))
        {
            var name = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_SOURCE_NAME") ?? "Default";

            if (!config.Sources.Any(s => s.Path.Equals(sourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                config.Sources.Add(new SourceFolder
                {
                    Path = sourcePath,
                    Name = name,
                    Type = SourceType.Markdown
                });
                _logger.LogInformation($"[ConfigManager] 从环境变量添加源: {name} ({sourcePath})");
            }
        }

        var sourcesJson = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_SOURCES");
        if (!string.IsNullOrEmpty(sourcesJson))
        {
            try
            {
                var sources = JsonSerializer.Deserialize<List<SourceFolder>>(sourcesJson, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (sources != null)
                {
                    foreach (var source in sources)
                    {
                        if (!config.Sources.Any(s => s.Path.Equals(source.Path, StringComparison.OrdinalIgnoreCase)))
                        {
                            config.Sources.Add(source);
                        }
                    }
                    _logger.LogInformation($"[ConfigManager] 从环境变量加载 {sources.Count} 个源");
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation($"[ConfigManager] 解析环境变量 OBSIDIAN_RAG_SOURCES 失败: {ex.Message}");
            }
        }

        var dataPath = Environment.GetEnvironmentVariable("REFERENCERAG_DATA_PATH")
                       ?? Environment.GetEnvironmentVariable("OBSIDIAN_RAG_DATA_PATH")
                       ?? Environment.GetEnvironmentVariable("DataPath");
        if (!string.IsNullOrEmpty(dataPath))
        {
            config.DataPath = dataPath;
        }

        var modelsPath = Environment.GetEnvironmentVariable("REFERENCERAG_MODELS_PATH")
                         ?? Environment.GetEnvironmentVariable("ModelsPath");
        if (!string.IsNullOrEmpty(modelsPath))
        {
            config.ModelsRootPath = modelsPath;
        }

        var modelPath = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_MODEL_PATH");
        if (!string.IsNullOrEmpty(modelPath))
        {
            config.Embedding.ModelPath = modelPath;
        }

        var modelName = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_MODEL_NAME");
        if (!string.IsNullOrEmpty(modelName))
        {
            config.Embedding.ModelName = modelName;
        }

        var useCuda = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_USE_CUDA");
        if (!string.IsNullOrEmpty(useCuda) && bool.TryParse(useCuda, out var cuda))
        {
            config.Embedding.Acceleration.Backend = cuda ? AccelerationBackend.Cuda : AccelerationBackend.Cpu;
        }

        ApplyString("REFERENCERAG_EMBEDDING_MODE", value => config.Embedding.Mode = value);
        ApplyString("REFERENCERAG_EMBEDDING_API_BASE_URL", value => config.Embedding.ApiBaseUrl = value);
        ApplyString("REFERENCERAG_EMBEDDING_API_KEY", value => config.Embedding.ApiKey = value);
        ApplyString("REFERENCERAG_EMBEDDING_MODEL_NAME", value => config.Embedding.ModelName = value);
        var embeddingDimension = Environment.GetEnvironmentVariable("REFERENCERAG_EMBEDDING_API_DIMENSION");
        if (int.TryParse(embeddingDimension, out var dimension) && dimension > 0)
            config.Embedding.ApiDimension = dimension;

        ApplyString("REFERENCERAG_RERANK_MODE", value => config.Rerank.Mode = value);
        ApplyString("REFERENCERAG_RERANK_API_BASE_URL", value => config.Rerank.ApiBaseUrl = value);
        ApplyString("REFERENCERAG_RERANK_API_KEY", value => config.Rerank.ApiKey = value);
        ApplyString("REFERENCERAG_RERANK_MODEL_NAME", value => config.Rerank.ModelName = value);
        var rerankEnabled = Environment.GetEnvironmentVariable("REFERENCERAG_RERANK_ENABLED");
        if (bool.TryParse(rerankEnabled, out var enabled))
            config.Rerank.Enabled = enabled;

        config.ModelHub ??= new ModelHubConfig();
        ApplyString("HF_TOKEN", value => config.ModelHub.HfToken = value);
        ApplyString("HF_ENDPOINT", value => config.ModelHub.HfEndpoint = value);

        var idleTimeout = Environment.GetEnvironmentVariable("REFERENCERAG_MODEL_IDLE_TIMEOUT_SECONDS");
        if (!string.IsNullOrEmpty(idleTimeout) && int.TryParse(idleTimeout, out var timeoutSec))
        {
            config.ModelIdleTimeoutSeconds = timeoutSec;
        }

        var port = Environment.GetEnvironmentVariable("OBSIDIAN_RAG_PORT");
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var portNum))
        {
            config.Service.Port = portNum;
        }

        // SiliconFlow (硅基流动) 集中式服务商自动识别与注册
        var sfApiKey = Environment.GetEnvironmentVariable("SILICONFLOW_API_KEY");
        if (!string.IsNullOrWhiteSpace(sfApiKey) && !sfApiKey.StartsWith("<", StringComparison.Ordinal))
        {
            var sfBaseUrl = Environment.GetEnvironmentVariable("SILICONFLOW_BASE_URL") ?? "https://api.siliconflow.cn/v1";
            config.ModelProviders ??= new List<ModelProviderConfig>();

            var sfProvider = config.ModelProviders.FirstOrDefault(p => string.Equals(p.Id, "prov_sf", StringComparison.OrdinalIgnoreCase));
            if (sfProvider == null)
            {
                sfProvider = new ModelProviderConfig
                {
                    Id = "prov_sf",
                    Name = "SiliconFlow",
                    ProviderType = "OpenAI",
                    BaseUrl = sfBaseUrl,
                    ApiKey = sfApiKey,
                    Enabled = true
                };
                config.ModelProviders.Add(sfProvider);
            }
            else
            {
                sfProvider.BaseUrl = sfBaseUrl;
                sfProvider.ApiKey = sfApiKey;
                sfProvider.Enabled = true;
            }

            sfProvider.Models ??= new List<RegisteredModelAsset>();
            if (!sfProvider.Models.Any(m => m.ModelId.Equals("BAAI/bge-m3", StringComparison.OrdinalIgnoreCase)))
            {
                sfProvider.Models.Add(new RegisteredModelAsset
                {
                    ModelId = "BAAI/bge-m3",
                    DisplayName = "BAAI / BGE-M3 (1024d)",
                    ModelType = "embedding",
                    Dimension = 1024,
                    MaxTokens = 8192,
                    Enabled = true
                });
            }

            if (!sfProvider.Models.Any(m => m.ModelId.Equals("BAAI/bge-reranker-v2-m3", StringComparison.OrdinalIgnoreCase)))
            {
                sfProvider.Models.Add(new RegisteredModelAsset
                {
                    ModelId = "BAAI/bge-reranker-v2-m3",
                    DisplayName = "BAAI / BGE-Reranker-v2-m3",
                    ModelType = "rerank",
                    Dimension = 0,
                    MaxTokens = 8192,
                    Enabled = true
                });
            }

            if (!sfProvider.Models.Any(m => m.ModelId.Equals("deepseek-ai/DeepSeek-V3", StringComparison.OrdinalIgnoreCase)))
            {
                sfProvider.Models.Add(new RegisteredModelAsset
                {
                    ModelId = "deepseek-ai/DeepSeek-V3",
                    DisplayName = "DeepSeek V3 (SiliconFlow)",
                    ModelType = "chat",
                    Dimension = 0,
                    MaxTokens = 8192,
                    Enabled = true
                });
            }

            if (config.Chat != null &&
                !string.Equals(config.Chat.ActiveBackend, "LocalGguf", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(config.Chat.ActiveBackend, "LocalOnnxGenAi", StringComparison.OrdinalIgnoreCase) &&
                config.Chat.ActiveModelUrn?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) != true &&
                (string.IsNullOrEmpty(config.Chat.OpenAiApi?.ApiKey) ||
                 config.Chat.OpenAiApi.ApiKey.StartsWith("sk-mock", StringComparison.OrdinalIgnoreCase) ||
                 config.Chat.ActiveModelUrn?.Contains("prov_13882dbaa", StringComparison.OrdinalIgnoreCase) == true))
            {
                config.Chat.ActiveModelUrn = "provider:prov_sf:deepseek-ai/DeepSeek-V3";
                config.Chat.ActiveBackend = "OpenAiApi";
                config.Chat.OpenAiApi ??= new OpenAiApiChatProfile();
                config.Chat.OpenAiApi.Endpoint = sfBaseUrl;
                config.Chat.OpenAiApi.ApiKey = sfApiKey;
                config.Chat.OpenAiApi.Model = "deepseek-ai/DeepSeek-V3";
                config.Chat.OpenAiApi.ApiKeyConfigured = true;
            }

            if (config.Embedding != null && (config.Embedding.ActiveModelUrn?.Contains("prov_13882dbaa", StringComparison.OrdinalIgnoreCase) == true ||
                                            config.Embedding.ApiKey?.StartsWith("sk-mock", StringComparison.OrdinalIgnoreCase) == true))
            {
                config.Embedding.ActiveModelUrn = "provider:prov_sf:BAAI/bge-m3";
                config.Embedding.ActiveBackend = "OpenAiApi";
                config.Embedding.Mode = "openai";
                config.Embedding.ApiBaseUrl = sfBaseUrl;
                config.Embedding.ApiKey = sfApiKey;
                config.Embedding.ModelName = "BAAI/bge-m3";
                config.Embedding.ApiDimension = 1024;
            }

            if (config.Rerank != null && (config.Rerank.ActiveModelUrn?.Contains("prov_13882dbaa", StringComparison.OrdinalIgnoreCase) == true ||
                                         config.Rerank.OpenAiApi?.ApiKey?.StartsWith("sk-mock", StringComparison.OrdinalIgnoreCase) == true))
            {
                config.Rerank.ActiveModelUrn = "provider:prov_sf:BAAI/bge-reranker-v2-m3";
                config.Rerank.ActiveBackend = "OpenAiApi";
                config.Rerank.ModelName = "BAAI/bge-reranker-v2-m3";
                config.Rerank.Mode = "openai";
                config.Rerank.ApiBaseUrl = sfBaseUrl;
                config.Rerank.OpenAiApi ??= new OpenAiApiRerankProfile();
                config.Rerank.OpenAiApi.BaseUrl = sfBaseUrl;
                config.Rerank.OpenAiApi.ApiKey = sfApiKey;
                config.Rerank.OpenAiApi.ModelName = "BAAI/bge-reranker-v2-m3";
            }
        }

        // TypeSafe AI System One (Jev) 极速认知决策引擎自动识别与注册
        var typeSafeKey = Environment.GetEnvironmentVariable("TYPESAFE_API_KEY");
        if (!string.IsNullOrWhiteSpace(typeSafeKey) && !typeSafeKey.StartsWith("<", StringComparison.Ordinal))
        {
            config.SystemOne ??= new SystemOneConfig();
            config.SystemOne.ApiKey = typeSafeKey;
            config.SystemOne.BaseUrl = Environment.GetEnvironmentVariable("TYPESAFE_BASE_URL") ?? "https://api.typesafe.ai/v1/systemone";
            config.SystemOne.Model = Environment.GetEnvironmentVariable("TYPESAFE_MODEL") ?? "jev-latest";
            config.SystemOne.Enabled = true;

            config.Chat.SystemOne = config.SystemOne;
        }

        static void ApplyString(string name, Action<string> apply)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) apply(value);
        }
    }

    /// <summary>
    /// 从 env/.envdev（如果存在）提取配置键值并注入进程环境变量（仅当当前环境变量未设置时）
    /// </summary>
    public static void LoadDotEnvDevIfPresent()
    {
        try
        {
            var candidates = new[]
            {
                Path.Combine(Directory.GetCurrentDirectory(), "env", ".envdev"),
                Path.Combine(Directory.GetCurrentDirectory(), "..", "env", ".envdev"),
                Path.Combine(AppContext.BaseDirectory, "env", ".envdev"),
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "env", ".envdev"),
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "env", ".envdev")
            };

            foreach (var file in candidates)
            {
                if (File.Exists(file))
                {
                    foreach (var line in File.ReadAllLines(file))
                    {
                        var trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#")) continue;

                        var eqIdx = trimmed.IndexOf('=');
                        if (eqIdx > 0)
                        {
                            var key = trimmed.Substring(0, eqIdx).Trim();
                            var val = trimmed.Substring(eqIdx + 1).Trim().Trim('"');

                            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                            {
                                Environment.SetEnvironmentVariable(key, val);
                            }
                        }
                    }
                    break;
                }
            }
        }
        catch
        {
            // 静默容错，避免文件权限等引发启动故障
        }
    }

    /// <summary>
    /// 验证配置
    /// </summary>
    public (bool Valid, List<string> Errors, List<string> Warnings) Validate(ObsidianRagConfig config)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (config.Sources.Count == 0)
        {
            errors.Add("未配置任何源文件夹");
        }
        else
        {
            foreach (var source in config.Sources)
            {
                if (string.IsNullOrEmpty(source.Path))
                {
                    errors.Add($"源 '{source.Name}' 路径为空");
                }
                else if (!Directory.Exists(source.Path))
                {
                    warnings.Add($"源 '{source.Name}' 路径不存在: {source.Path}");
                }

                if (source.FilePatterns.Count == 0)
                {
                    warnings.Add($"源 '{source.Name}' 未配置文件模式，将使用默认 *.md, *.txt");
                }
            }
        }

        if (string.IsNullOrEmpty(config.DataPath))
        {
            errors.Add("DataPath 未配置");
        }

        if (!string.IsNullOrEmpty(config.Embedding.ModelPath) &&
            !File.Exists(config.Embedding.ModelPath))
        {
            warnings.Add($"模型文件不存在: {config.Embedding.ModelPath} (将使用模拟模式)");
        }

        if (config.Service.Port < 1 || config.Service.Port > 65535)
        {
            errors.Add($"无效的端口号: {config.Service.Port}");
        }

        ValidateChunkingEmbeddingBudget(config, errors, warnings);

        return (errors.Count == 0, errors, warnings);
    }

    /// <summary>
    /// 校验分块预算与嵌入预算的一致性：
    /// chunk 的 MaxTokens 必须 ≤ 嵌入模型的序列上限，并预留特殊 token（BOS/EOS/[CLS]/[SEP]）
    /// 与增强文本（标题/章节/标签等）的空间，否则嵌入会被 tokenizer 静默截断。
    /// </summary>
    private static void ValidateChunkingEmbeddingBudget(ObsidianRagConfig config, List<string> errors, List<string> warnings)
    {
        var maxTokens = config.Chunking.MaxTokens;
        if (maxTokens <= 0) return;

        // 对嵌入输入的有效预算：嵌入序列上限 - 特殊 token 预留
        var embeddingBudget = config.Embedding.Mode.Equals("openai", StringComparison.OrdinalIgnoreCase)
            ? config.Embedding.ApiMaxInputTokens ?? config.Embedding.MaxSequenceLength
            : config.Embedding.MaxSequenceLength;
        if (embeddingBudget <= 0) return;

        const int specialTokens = 2;   // BOS/EOS 或 [CLS]/[SEP]
        const int enhanceReserve = 32; // 标题/章节/标签/要点句增强前缀的保守预留
        var effectiveBudget = embeddingBudget - specialTokens - enhanceReserve;

        if (maxTokens > effectiveBudget)
        {
            errors.Add(
                $"分块 MaxTokens={maxTokens} 超过了嵌入预算（序列上限 {embeddingBudget} - 特殊token {specialTokens} - 增强文本预留 {enhanceReserve} = {effectiveBudget}）。" +
                "请调低 Chunking.MaxTokens 或调高 Embedding.MaxSequenceLength/ApiMaxInputTokens，否则长 chunk 会被嵌入 tokenizer 截断。");
        }
        else if (maxTokens > embeddingBudget - specialTokens)
        {
            warnings.Add(
                $"分块 MaxTokens={maxTokens} 接近嵌入序列上限 {embeddingBudget}，" +
                "配合增强文本（标题/章节/标签）时仍可能被 tokenizer 截断，建议 ≤ " + effectiveBudget + "。");
        }
    }
}
