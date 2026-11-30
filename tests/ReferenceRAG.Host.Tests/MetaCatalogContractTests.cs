using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReferenceRAG.ApiHost.Controllers;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Security;
using ReferenceRAG.Service.McpTools;
using Xunit;

namespace ReferenceRAG.Host.Tests;

/// <summary>
/// G-CAT-1 门禁：/api/apikeys/meta-catalog 目录契约与前后端信息完整性校验。
/// 确保 ocr 模块、REST 二级动作权限节点、统一 ISourceCatalog 数据源、KnowledgeBases 以及 catalogDigest 均如实输出。
/// </summary>
public sealed class MetaCatalogContractTests
{
    [Fact]
    public async Task MetaCatalog_ReturnsAllModulesIncludingOcr_RestActions_SourcesAndKnowledgeBases()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"meta_cat_{Guid.NewGuid():N}.db");
        var tempConfigDir = Path.Combine(Path.GetTempPath(), $"meta_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempConfigDir);
        var origDir = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(tempConfigDir);

        try
        {
            using var store = new ApiKeyStore(tempDb, NullLogger<ApiKeyStore>.Instance);
            await store.InitializeAsync();
            var configManager = new ConfigManager();

            var sourceCatalogMock = new Mock<ISourceCatalog>();
            sourceCatalogMock
                .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SourceDescriptor>
                {
                    new("DocsSource", "/data/docs", true, "config"),
                    new("KBConnector", "/data/kb1", true, "connector", KnowledgeBaseId: "kb_01")
                });

            var kbServiceMock = new Mock<IKnowledgeBaseService>();
            kbServiceMock
                .Setup(k => k.ListKnowledgeBasesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<KnowledgeBaseDefinition>
                {
                    new("kb_01", "工程知识库", "测试库", true, 1, 1, "spec_emb_default", DateTime.UtcNow, DateTime.UtcNow)
                });

            var controller = new ApiKeysController(
                store,
                configManager,
                NullLogger<ApiKeysController>.Instance,
                sourceCatalogMock.Object,
                kbServiceMock.Object);

            var actionResult = await controller.GetMetaCatalog();
            var ok = Assert.IsType<OkObjectResult>(actionResult);

            using var jsonDoc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
            var root = jsonDoc.RootElement;

            static string? GetPropStr(JsonElement el, string camel, string pascal)
                => el.TryGetProperty(camel, out var v1) ? v1.GetString()
                 : el.TryGetProperty(pascal, out var v2) ? v2.GetString()
                 : null;

            // 1. 核验 categories 包含 ocr 及所有预期模块
            var categories = root.GetProperty("categories").EnumerateArray().ToList();
            var moduleCodes = categories.Select(c => GetPropStr(c, "moduleCode", "ModuleCode")).ToList();
            foreach (var expected in new[] { "chat", "search", "files", "ocr", "sources", "index", "models", "system" })
            {
                Assert.Contains(expected, moduleCodes);
            }

            // 2. 核验 ocr 模块包含 REST 二级动作与 MCP 工具
            var ocrCat = categories.Single(c => GetPropStr(c, "moduleCode", "ModuleCode") == "ocr");
            var ocrRestActionsEl = ocrCat.TryGetProperty("restActions", out var ra) ? ra : ocrCat.GetProperty("RestActions");
            var ocrRestScopes = ocrRestActionsEl
                .EnumerateArray()
                .Select(a => GetPropStr(a, "scope", "Scope"))
                .ToList();
            Assert.Contains("ocr:read", ocrRestScopes);
            Assert.Contains("ocr:recognize", ocrRestScopes);
            Assert.Contains("ocr:profiles:write", ocrRestScopes);

            // 3. 核验合并数据源与知识库列表均已下发
            var sources = root.GetProperty("sources").EnumerateArray().ToList();
            Assert.Equal(2, sources.Count);

            var kbs = root.GetProperty("knowledgeBases").EnumerateArray().ToList();
            Assert.Single(kbs);
            Assert.Equal("kb_01", kbs[0].GetProperty("id").GetString());

            // 4. 核验目录版本指纹存在
            var digest = root.GetProperty("catalogDigest").GetString();
            Assert.False(string.IsNullOrWhiteSpace(digest));
            Assert.Equal(McpCatalogRegistry.ComputeCatalogDigest(), digest);
        }
        finally
        {
            Directory.SetCurrentDirectory(origDir);
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
            try { Directory.Delete(tempConfigDir, true); } catch { }
        }
    }
}
