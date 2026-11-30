using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.OpenApi;
using ReferenceRAG.Core.Services;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ReferenceRAG.ApiHost.Authentication;

/// <summary>
/// ASP.NET Core 端点权限元数据解析器与 OpenAPI 扩展示例过滤器。
/// 统一读取 [AllowAnonymous] 与 [RequireScope] 元数据，驱动运行时鉴权、Swagger x-required-scope 以及自动化门禁校验。
/// </summary>
public static class EndpointScopeResolver
{
    /// <summary>
    /// 从已匹配路由的 ASP.NET Core Endpoint 解析实际生效的 Scope 要求。
    /// 优先级：AllowAnonymous（无需 Scope） &gt; Action 级 [RequireScope] &gt; Controller 类级 [RequireScope] &gt; 端点直挂元数据集合（SignalR/Minimal API）。
    /// </summary>
    public static IReadOnlyList<RequireScopeAttribute> ResolveRequiredScopes(Endpoint? endpoint)
    {
        if (endpoint == null)
        {
            return Array.Empty<RequireScopeAttribute>();
        }

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null)
        {
            return Array.Empty<RequireScopeAttribute>();
        }

        var actionDesc = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (actionDesc != null)
        {
            var methodScopes = actionDesc.MethodInfo
                .GetCustomAttributes(typeof(RequireScopeAttribute), inherit: true)
                .OfType<RequireScopeAttribute>()
                .ToArray();
            if (methodScopes.Length > 0)
            {
                return methodScopes;
            }

            var classScopes = actionDesc.ControllerTypeInfo
                .GetCustomAttributes(typeof(RequireScopeAttribute), inherit: true)
                .OfType<RequireScopeAttribute>()
                .ToArray();
            return classScopes;
        }

        return endpoint.Metadata.GetOrderedMetadata<RequireScopeAttribute>().ToArray();
    }
}

/// <summary>
/// 将 [RequireScope] 元数据自动投影至 OpenAPI / Swagger Operation 扩展字段：
/// - x-required-scope: string[]
/// - x-risk-level: string
/// </summary>
public sealed class RequireScopeOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var methodInfo = context.MethodInfo;
        var declaringType = methodInfo?.DeclaringType;

        if (methodInfo?.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length > 0 ||
            declaringType?.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length > 0)
        {
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions["x-allow-anonymous"] = new JsonNodeExtension(JsonValue.Create(true)!);
            return;
        }

        var scopes = methodInfo?.GetCustomAttributes(typeof(RequireScopeAttribute), inherit: true)
            .OfType<RequireScopeAttribute>()
            .ToArray() ?? Array.Empty<RequireScopeAttribute>();

        if (scopes.Length == 0 && declaringType != null)
        {
            scopes = declaringType.GetCustomAttributes(typeof(RequireScopeAttribute), inherit: true)
                .OfType<RequireScopeAttribute>()
                .ToArray();
        }

        if (scopes.Length == 0)
        {
            return;
        }

        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        var scopeArr = new JsonArray(scopes.Select(s => (JsonNode)JsonValue.Create(s.Scope)!).ToArray());
        operation.Extensions["x-required-scope"] = new JsonNodeExtension(scopeArr);

        var maxRisk = scopes.Any(s => string.Equals(s.RiskLevel, "Dangerous", StringComparison.OrdinalIgnoreCase))
            ? "Dangerous"
            : scopes.Any(s => string.Equals(s.RiskLevel, "Execute", StringComparison.OrdinalIgnoreCase))
                ? "Execute"
                : "Read";
        operation.Extensions["x-risk-level"] = new JsonNodeExtension(JsonValue.Create(maxRisk)!);
    }
}
