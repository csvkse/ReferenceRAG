using System;

namespace ReferenceRAG.Core.Services;

/// <summary>
/// 声明式 API 权限作用域特性（单一事实源 Single Source of Truth）。
/// 可标注于 Controller 类作为类级默认权限，或在具体 Action 方法上标注以覆盖类级默认权限；
/// 同一 Action 可标注多个 [RequireScope]，表示必须同时满足（AND 语义）。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class RequireScopeAttribute : Attribute
{
    public string Scope { get; }
    public string RiskLevel { get; }

    public RequireScopeAttribute(string scope, string riskLevel = "Read")
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            throw new ArgumentException("Scope 不能为空", nameof(scope));
        }

        Scope = scope.Trim();
        RiskLevel = string.IsNullOrWhiteSpace(riskLevel) ? "Read" : riskLevel.Trim();
    }
}
