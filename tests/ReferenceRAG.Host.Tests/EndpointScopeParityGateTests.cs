using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using ReferenceRAG.ApiHost.Authentication;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Controllers;
using ReferenceRAG.Service.Hubs;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace ReferenceRAG.Host.Tests;

/// <summary>
/// G-RBAC-1 门禁：全站 ASP.NET Core Endpoint 与统一权限作用域目录零遗漏一致性门禁。
/// 彻底封堵“新增控制器或更改路由前缀后忘记配置鉴权拦截，导致端点静默绕过 HasScope”的回归问题。
/// </summary>
public sealed class EndpointScopeParityGateTests
{
    private static async Task<WebApplication> BuildIntrospectionAppAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Services.AddControllers()
            .AddApplicationPart(typeof(AIQueryController).Assembly);
        builder.Services.AddSignalR();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = "Parity Gate", Version = "v1" });
            c.OperationFilter<RequireScopeOperationFilter>();
        });

        var app = builder.Build();
        app.UseRouting();
        app.MapControllers();
        app.MapHub<IndexHub>("/hubs/index")
            .WithMetadata(new RequireScopeAttribute("index:read", "Read"));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task AllControllerAndHubEndpoints_MustDeclareValidScopeOrAllowAnonymous()
    {
        await using var app = await BuildIntrospectionAppAsync();
        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        var endpoints = dataSource.Endpoints;
        Assert.NotEmpty(endpoints);

        var unguarded = new List<string>();
        var unregistered = new List<string>();
        var inspectedActions = 0;

        foreach (var endpoint in endpoints)
        {
            var actionDesc = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            var isHub = endpoint.DisplayName?.Contains("IndexHub", StringComparison.OrdinalIgnoreCase) == true;
            if (actionDesc == null && !isHub)
            {
                continue;
            }

            inspectedActions++;
            var allowsAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null;
            var scopes = EndpointScopeResolver.ResolveRequiredScopes(endpoint);

            if (allowsAnonymous)
            {
                continue;
            }

            var label = actionDesc != null
                ? $"{actionDesc.ControllerTypeInfo.Name}.{actionDesc.MethodInfo.Name} ({endpoint.DisplayName})"
                : endpoint.DisplayName ?? "<unknown>";

            if (scopes.Count == 0)
            {
                unguarded.Add(label);
                continue;
            }

            foreach (var s in scopes)
            {
                if (!McpCatalogRegistry.IsRegisteredScope(s.Scope))
                {
                    unregistered.Add($"{label} -> '{s.Scope}'");
                }
            }
        }

        Assert.True(inspectedActions >= 250, $"预期至少扫描到 250 个控制器端点，实际仅扫描到 {inspectedActions}");
        Assert.True(unguarded.Count == 0,
            "以下端点既未标记 [AllowAnonymous] 也未声明 [RequireScope]（会引发 RBAC 越权绕过）：\n" + string.Join("\n", unguarded));
        Assert.True(unregistered.Count == 0,
            "以下端点声明的 [RequireScope] 未在 McpCatalogRegistry 中注册：\n" + string.Join("\n", unregistered));
    }

    [Fact]
    public async Task CriticalOcrAndAiQueryEndpoints_ResolveToExpectedStrictScopes()
    {
        await using var app = await BuildIntrospectionAppAsync();
        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();

        IReadOnlyList<string> GetScopesForAction(string controllerName, string actionName)
        {
            var ep = dataSource.Endpoints.FirstOrDefault(e =>
            {
                var ad = e.Metadata.GetMetadata<ControllerActionDescriptor>();
                return ad != null &&
                       string.Equals(ad.ControllerTypeInfo.Name, controllerName, StringComparison.Ordinal) &&
                       string.Equals(ad.MethodInfo.Name, actionName, StringComparison.Ordinal);
            });
            Assert.NotNull(ep);
            return EndpointScopeResolver.ResolveRequiredScopes(ep).Select(s => s.Scope).ToList();
        }

        // 曾拼写错误漏管的前缀 /api/ai/* 必须要求 search:read
        Assert.Contains("search:read", GetScopesForAction(nameof(AIQueryController), nameof(AIQueryController.Query)));
        // 知识库文档 OCR 旁路必须同时具备 ocr:recognize 与 index:write
        var kbOcrScopes = GetScopesForAction(nameof(KnowledgeBasesController), nameof(KnowledgeBasesController.OcrDocument));
        Assert.Contains("ocr:recognize", kbOcrScopes);
        Assert.Contains("index:write", kbOcrScopes);
        // OCR 预设写删禁止与普通识别共享同一个粗粒度权限
        Assert.Contains("ocr:profiles:write", GetScopesForAction(nameof(OcrController), nameof(OcrController.SaveProfile)));
        Assert.Contains("ocr:profiles:write", GetScopesForAction(nameof(OcrController), nameof(OcrController.DeleteProfile)));
        Assert.Contains("ocr:recognize", GetScopesForAction(nameof(OcrController), nameof(OcrController.Recognize)));
        // GPU 显存释放属于 system:write 高危运维动作
        Assert.Contains("system:write", GetScopesForAction(nameof(GpuController), nameof(GpuController.Shrink)));
    }

    [Fact]
    public async Task SwaggerDocument_Projects_RequiredScopes_ForOcrEndpoints()
    {
        await using var app = await BuildIntrospectionAppAsync();
        var swaggerProvider = app.Services.GetRequiredService<ISwaggerProvider>();
        var doc = swaggerProvider.GetSwagger("v1");
        Assert.NotNull(doc);
        var ocrPath = doc.Paths
            .FirstOrDefault(p => string.Equals(p.Key, "/api/ocr/recognize", StringComparison.OrdinalIgnoreCase))
            .Value;
        Assert.NotNull(ocrPath);
        var postOp = ocrPath!.Operations?[System.Net.Http.HttpMethod.Post];
        Assert.NotNull(postOp);
        Assert.NotNull(postOp!.Extensions);
        Assert.True(postOp.Extensions!.ContainsKey("x-required-scope"), "OpenAPI Operation 缺少 x-required-scope 扩展字段");
    }
}
