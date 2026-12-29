using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.Rules;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed record CodeCallEdge(
    string CallerFile,
    string CallerSymbol,
    string CalleeSymbol,
    int Line);

public sealed record CodeCallGraphReport(
    string KnowledgeBaseId,
    string TargetSymbol,
    int MaxDepth,
    IReadOnlyList<CodeCallEdge> DirectCallers,
    IReadOnlyList<CodeCallEdge> DirectCallees,
    IReadOnlyList<string> ImpactedFiles);

public sealed record DiscoveredProjectItem(
    string ProjectName,
    string RootPath,
    string Stack,
    string MarkerFile,
    int FileCount);

public sealed record ProjectDiscoveryReport(
    string KnowledgeBaseId,
    int TotalScannedDocuments,
    int TotalProjectsFound,
    IReadOnlyList<DiscoveredProjectItem> Projects);

public interface ICodeCallGraphService
{
    Task<CodeCallGraphReport> AnalyzeSymbolAsync(string kbId, string symbol, int maxDepth = 2, CancellationToken ct = default);
    Task<ProjectDiscoveryReport> DiscoverProjectsAsync(string kbId, int maxProjects = 50, CancellationToken ct = default);
}

/// <summary>
/// 轻量纯托管代码方法调用关系与影响半径分析器（复用 kb.db 代码切片，兼容 C#/JS/TS/Go/Python，零原生依赖）。
/// </summary>
public sealed class CodeCallGraphService : ICodeCallGraphService
{
    private static readonly Regex DefRegex = new(@"\b(?:class|interface|record|struct|func|function|def|Task<[^>]+>|Task|void|async\s+\w+)\s+([A-Za-z_][A-Za-z0-9_]{2,50})\s*[\(\{<:]", RegexOptions.Compiled);
    private static readonly Regex CallRegex = new(@"\b([A-Za-z_][A-Za-z0-9_]{2,50})\s*\(", RegexOptions.Compiled);

    private readonly IServiceProvider _sp;

    public CodeCallGraphService(IServiceProvider sp)
    {
        _sp = sp;
    }

    public async Task<CodeCallGraphReport> AnalyzeSymbolAsync(string kbId, string symbol, int maxDepth = 2, CancellationToken ct = default)
    {
        maxDepth = Math.Clamp(maxDepth, 1, 5);
        using var scope = _sp.CreateScope();
        var search = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseSearchService>();

        var req = new KnowledgeBaseSearchRequest(
            Query: symbol,
            KnowledgeBaseIds: new[] { kbId },
            Mode: "lexical",
            TopK: 40);
        var resp = await search.SearchAsync(req, ct);

        var callers = new List<CodeCallEdge>();
        var callees = new List<CodeCallEdge>();
        var impacted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ruleReg = _sp.GetService<IDynamicRuleRegistry>();
        var activeDefRegex = ruleReg?.GetCompiledRegex("structure.boundary", "code_def") ?? DefRegex;

        foreach (var hit in resp.Hits)
        {
            var file = hit.SourceKey;
            var text = hit.Excerpt;
            var defs = activeDefRegex.Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
            var isDefinitionChunk = defs.Any(d => string.Equals(d, symbol, StringComparison.OrdinalIgnoreCase));

            if (isDefinitionChunk)
            {
                foreach (Match m in CallRegex.Matches(text))
                {
                    var callee = m.Groups[1].Value;
                    if (string.Equals(callee, symbol, StringComparison.OrdinalIgnoreCase)) continue;
                    if (callee is "if" or "for" or "while" or "switch" or "catch" or "return" or "nameof" or "typeof") continue;
                    callees.Add(new CodeCallEdge(file, symbol, callee, hit.StartLine));
                }
                impacted.Add(file);
            }
            else if (text.Contains($"{symbol}(", StringComparison.OrdinalIgnoreCase) || text.Contains($".{symbol}", StringComparison.OrdinalIgnoreCase))
            {
                var callerSym = defs.FirstOrDefault() ?? hit.HeadingPath ?? "module";
                callers.Add(new CodeCallEdge(file, callerSym, symbol, hit.StartLine));
                impacted.Add(file);
            }
        }

        return new CodeCallGraphReport(
            KnowledgeBaseId: kbId,
            TargetSymbol: symbol,
            MaxDepth: maxDepth,
            DirectCallers: callers.DistinctBy(e => $"{e.CallerFile}:{e.CallerSymbol}:{e.Line}").Take(30).ToList(),
            DirectCallees: callees.DistinctBy(e => $"{e.CallerFile}:{e.CalleeSymbol}").Take(30).ToList(),
            ImpactedFiles: impacted.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(40).ToList());
    }

    public async Task<ProjectDiscoveryReport> DiscoverProjectsAsync(string kbId, int maxProjects = 50, CancellationToken ct = default)
    {
        maxProjects = Math.Clamp(maxProjects, 1, 200);
        using var scope = _sp.CreateScope();
        var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();

        var allPaths = new List<string>();
        int page = 1;
        while (allPaths.Count < 50_000)
        {
            var (docs, total) = await kbSvc.GetDocumentsAsync(kbId, page, 500, ct: ct);
            if (docs.Count == 0) break;
            foreach (var d in docs)
                allPaths.Add((d.SourceKey ?? string.Empty).Replace('\\', '/'));
            if (page * 500 >= total) break;
            page++;
        }

        // Identify project roots by marker files
        var rootMap = new Dictionary<string, (string Stack, string Marker)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in allPaths)
        {
            var slash = path.LastIndexOf('/');
            var dir = slash > 0 ? path[..slash] : string.Empty;
            var file = slash >= 0 ? path[(slash + 1)..] : path;
            var lower = file.ToLowerInvariant();

            string? stack = null;
            if (lower.EndsWith(".sln") || lower.EndsWith(".slnx") || lower.EndsWith(".csproj")) stack = "C#/.NET";
            else if (lower == "package.json") stack = "Node/JS/TS";
            else if (lower == "go.mod") stack = "Go";
            else if (lower == "pyproject.toml" || lower == "requirements.txt") stack = "Python";
            else if (lower == "pom.xml" || lower == "build.gradle") stack = "Java";
            else if (lower == "cargo.toml") stack = "Rust";
            else if (lower == "cmakelists.txt") stack = "C/C++";

            if (stack != null && !rootMap.ContainsKey(dir))
                rootMap[dir] = (stack, file);
        }

        // Count files under each discovered project root
        var items = new List<DiscoveredProjectItem>(rootMap.Count);
        foreach (var kv in rootMap)
        {
            var root = kv.Key;
            var prefix = string.IsNullOrEmpty(root) ? string.Empty : root + "/";
            int count = string.IsNullOrEmpty(prefix)
                ? allPaths.Count
                : allPaths.Count(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            var name = string.IsNullOrEmpty(root) ? kbId : root.Split('/').Last();
            items.Add(new DiscoveredProjectItem(name, root, kv.Value.Stack, kv.Value.Marker, count));
        }

        var ordered = items.OrderByDescending(i => i.FileCount).ThenBy(i => i.RootPath, StringComparer.OrdinalIgnoreCase).ToList();
        return new ProjectDiscoveryReport(kbId, allPaths.Count, ordered.Count, ordered.Take(maxProjects).ToList());
    }
}
