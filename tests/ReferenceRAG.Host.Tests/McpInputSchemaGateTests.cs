using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using McpHelper.McpTools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Service.McpTools;
using Xunit;

namespace ReferenceRAG.Host.Tests;

/// <summary>
/// G-MCP-1 / G-MCP-3 门禁：MCP tools/list 契约合规。
///
/// 背景：McpHelper.Core 的 SSE 适配层只读 [Description] 文本、不反射参数，
/// 导致每个工具的 inputSchema 都是空 properties —— 客户端据此认为工具无参数，
/// 模型无法得知必填字段。本门禁锁定：所有已注册工具都必须带合法 schema，
/// 且目录（权限矩阵）与实际注册工具集一致。
/// </summary>
public sealed class McpInputSchemaGateTests
{
    private static IMcpToolRegistry BuildRegistry()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        McpHelper.Extensions.McpToolRegistryExtensions.AddMcpToolRegistry(services, registry =>
        {
            registry.RegisterLocalTool<RagSearchTools>();
            registry.RegisterLocalTool<EmbeddingTools>();
            registry.RegisterLocalTool<KnowledgeFileTools>();
            registry.RegisterLocalTool<GraphSearchTools>();
            registry.RegisterLocalTool<IndexStatusTools>();
            registry.RegisterLocalTool<SourceManagementTools>();
            registry.RegisterLocalTool<KnowledgeBaseMcpTools>();
            registry.RegisterLocalTool<OcrMcpTools>();
            registry.RegisterLocalTool<TestTools>();
        });
        var sp = services.BuildServiceProvider();
        var registry = (IMcpToolRegistry)sp.GetService(
            typeof(McpToolRegistry).Assembly.GetTypes().First(t => t.Name == "IMcpToolRegistry"))!;

        // schema 由 SDK 2.1.0 在 RegisterLocalTool 时生成，无需宿主补齐
        return registry;
    }

    [Fact]
    public void EveryRegisteredTool_HasValidInputSchema()
    {
        var registry = BuildRegistry();
        var tools = registry.GetAllTools();
        Assert.NotEmpty(tools);

        var invalid = new List<string>();
        foreach (var (name, descriptor) in tools)
        {
            var schema = descriptor.InputSchema;
            if (schema is null)
            {
                invalid.Add($"{name}: schema=null");
                continue;
            }

            var type = schema["type"]?.GetValue<string>();
            if (type != "object")
            {
                invalid.Add($"{name}: type='{type}'");
                continue;
            }

            var properties = schema["properties"] as System.Text.Json.Nodes.JsonObject;
            if (properties is null)
            {
                // 无参工具的合规形态：显式 additionalProperties:false（MCP 规范推荐写法）
                if (schema["additionalProperties"]?.GetValue<bool>() != false)
                {
                    invalid.Add($"{name}: no properties and additionalProperties not false");
                }
                continue;
            }

            // 无参工具必须显式声明 additionalProperties:false（MCP 规范对无参工具的要求）
            if (properties.Count == 0 && schema["additionalProperties"]?.GetValue<bool>() != false)
            {
                invalid.Add($"{name}: empty properties but additionalProperties not false");
            }
        }

        Assert.True(invalid.Count == 0,
            "以下工具的 inputSchema 不合规：" + string.Join("; ", invalid));
    }

    [Fact]
    public void ToolsWithRequiredParameters_DeclareThemInRequiredArray()
    {
        var registry = BuildRegistry();
        var mismatched = new List<string>();

        foreach (var (name, descriptor) in registry.GetAllTools())
        {
            var method = FindMethodForTool(name);
            if (method is null) continue;

            var nonDefaultParams = method.GetParameters()
                .Where(p => !p.HasDefaultValue
                            && p.ParameterType != typeof(CancellationToken)
                            && p.ParameterType != typeof(IServiceProvider)
                            && p.ParameterType != typeof(ModelContextProtocol.Server.McpServer))
                .Select(p => p.Name!)
                .ToList();

            var required = (descriptor.InputSchema?["required"] as System.Text.Json.Nodes.JsonArray)?
                .Select(n => n!.GetValue<string>()).ToList() ?? new List<string>();

            if (!nonDefaultParams.OrderBy(x => x).SequenceEqual(required.OrderBy(x => x)))
            {
                mismatched.Add($"{name}: expected=[{string.Join(",", nonDefaultParams)}] actual=[{string.Join(",", required)}]");
            }
        }

        Assert.True(mismatched.Count == 0,
            "required 数组与方法签名不一致：" + string.Join("; ", mismatched));
    }

    [Fact]
    public void CatalogToolNames_MatchRegisteredTools()
    {
        var registry = BuildRegistry();
        var registered = registry.GetAllTools().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var catalogNames = ReferenceRAG.Core.Services.McpCatalogRegistry.GetCatalog()
            .SelectMany(c => c.Tools)
            .Select(t => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(t.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missingInRegistry = catalogNames.Where(n => !registered.Contains(n)).ToList();
        var missingInCatalog = registered.Where(n => !catalogNames.Contains(n)).ToList();

        Assert.True(missingInRegistry.Count == 0,
            "目录声明但未注册（幽灵工具）：" + string.Join(", ", missingInRegistry));
        Assert.True(missingInCatalog.Count == 0,
            "已注册但目录缺失（权限矩阵无法授权）：" + string.Join(", ", missingInCatalog));
    }

    [Fact]
    public void RegisteredNames_MatchBclSnakeCaseLower()
    {
        // SDK 2.1.0 起工具名由 JsonNamingPolicy.SnakeCaseLower 派生（历史手写实现在缩写上分叉）
        string Derived(string methodName) =>
            System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(methodName);

        Assert.Equal("semantic_search", Derived("SemanticSearch"));
        Assert.Equal("knowledge_base_drill_down", Derived("KnowledgeBaseDrillDown"));
        Assert.Equal("ping", Derived("Ping"));
        Assert.Equal("graph_search_by_title", Derived("GraphSearchByTitle"));
        Assert.Equal("get_ip_address", Derived("GetIPAddress"));
    }

    [Fact]
    public void EveryRegisteredTool_HasAiReadableDescriptions()
    {
        var registry = BuildRegistry();
        foreach (var (name, descriptor) in registry.GetAllTools())
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description),
                $"{name} 缺少 description，模型无法判断用途");
        }
    }

    [Theory]
    [InlineData("list_sources", "knowledgeBaseIds")]
    [InlineData("list_files", "knowledgeBaseIds")]
    [InlineData("list_files", "connectorId")]
    [InlineData("list_files", "pathKeyword")]
    [InlineData("get_document_info", "knowledgeBaseId")]
    public void IndexAndSourceTools_ExposeKnowledgeBaseScope(string toolName, string parameter)
    {
        // v2 门禁：这些工具曾只能读旧单库，Agent 无法按库过滤或定位 KB 切片。
        var registry = BuildRegistry();
        var descriptor = registry.GetAllTools()[toolName];
        var props = descriptor.InputSchema!["properties"] as System.Text.Json.Nodes.JsonObject;
        Assert.NotNull(props);
        Assert.True(props!.ContainsKey(parameter), $"{toolName} 缺少 {parameter} 参数");
        Assert.Equal("string", props[parameter]!["type"]?.GetValue<string>());
    }

    [Fact]
    public void ListFiles_NoLongerExposesAmbiguousSourceId()
    {
        // sourceId 曾是「旧索引源名 / KB 路径关键词」双语义，KB 分支还走未转义 LIKE。
        // 拆成 connectorId（精确）+ pathKeyword（模糊）后，旧参数必须消失，否则模型会继续用它。
        var registry = BuildRegistry();
        var props = registry.GetAllTools()["list_files"].InputSchema!["properties"] as System.Text.Json.Nodes.JsonObject;
        Assert.NotNull(props);
        Assert.False(props!.ContainsKey("sourceId"), "sourceId 双语义参数必须删除，避免静默换语义");
    }

    [Fact]
    public void ListFiles_DeclaresOutputSchema()
    {
        var registry = BuildRegistry();
        var outputSchema = registry.GetAllTools()["list_files"].OutputSchema;
        Assert.NotNull(outputSchema);

        // 2.4.0 起 outputSchema 是 anyOf[成功形态, 失败信封]（规范要求失败载荷也符合 schema），
        // 因此字段断言取第一个分支。
        var props = (outputSchema!["anyOf"] is System.Text.Json.Nodes.JsonArray variants
                        && variants.Count > 0
                        ? variants[0]?["properties"]
                        : outputSchema["properties"])
                    as System.Text.Json.Nodes.JsonObject;
        Assert.NotNull(props);
        foreach (var field in new[] { "success", "count", "totalMatched", "truncated", "appliedFilters", "files" })
        {
            Assert.True(props!.ContainsKey(field), $"outputSchema 缺少 {field}（字段名必须是 camelCase 与实际输出一致）");
        }
    }


    private static MethodInfo? FindMethodForTool(string snakeName)
    {
        var assembly = typeof(McpInputSchemaGateTests).Assembly;
        foreach (var type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolTypeAttribute>() is null) continue;
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            {
                if (m.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolAttribute>() is null) continue;
                if (System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(
                        m.Name.EndsWith("Async") ? m.Name[..^5] : m.Name) == snakeName) return m;
            }
        }
        return null;
    }
}
