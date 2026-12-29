using System;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

// These collections can span multiple knowledge bases. Restricted keys cannot read
// a global history until every record has a verified resource binding.
[AttributeUsage(AttributeTargets.Class)]
public sealed class WorkflowBoundaryAttribute : Attribute, IAuthorizationFilter, IResultFilter
{
    public static bool Global(ApiKeyEntity key) =>
        ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key) == null &&
        ApiKeyPermissionMatrix.GetEffectiveAllowedSources(key) == null;

    public static bool Safe(JsonElement payload) => payload.ValueKind switch
    {
        JsonValueKind.Object => payload.EnumerateObject().All(p =>
            p.Name.ToLowerInvariant() is not ("llmapikey" or "llmendpoint" or "apikey" or "password" or "authorization" or "secret") && Safe(p.Value)),
        JsonValueKind.Array => payload.EnumerateArray().All(Safe),
        _ => true
    };

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var path = context.HttpContext.Request.Path;
        if (string.Equals(path.Value?.TrimEnd('/'), "/api/workflows/profile", StringComparison.OrdinalIgnoreCase)) return;
        if (context.HttpContext.Items["CurrentApiKey"] is ApiKeyEntity key && !Global(key))
            context.Result = new StatusCodeResult(403);
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        var path = context.HttpContext.Request.Path;
        if (!(path.StartsWithSegments("/api/workflows") || path.StartsWithSegments("/api/schedules") ||
              path.Value?.EndsWith("/scan-policy", StringComparison.OrdinalIgnoreCase) == true)) return;
        if (context.Result is ObjectResult result && result.Value != null)
        {
            result.Value = JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web);
            result.DeclaredType = typeof(JsonElement);
        }
    }
    public void OnResultExecuted(ResultExecutedContext context) { }
}
