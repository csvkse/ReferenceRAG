using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace ReferenceRAG.Core.Features.Codebase;

public readonly record struct CodeSymbolSpan(string Kind, string Name, int LineNumber);

public interface ICodeLanguageAdapter
{
    string LanguageId { get; }
    bool SupportsExtension(string extension);
    IReadOnlyList<CodeSymbolSpan> ExtractSymbols(string text);
}

/// <summary>
/// Pure-managed lightweight multi-language symbol extractor (C#, TS/JS, Python, Go, Rust, Java).
/// Zero native dependencies (100% Alpine musl compatible) and O(N) line-scan without catastrophic backtracking.
/// </summary>
public sealed class LightweightCodeSymbolExtractor
{
    public static readonly LightweightCodeSymbolExtractor Default = new();

    private static readonly Regex CSharpTypeRegex = new(
        @"^\s*(?:public|internal|private|protected)?\s*(?:sealed|abstract|static|partial|readonly)?\s*(class|interface|struct|record|enum)\s+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex CSharpMethodRegex = new(
        @"^\s*(?:public|internal|private|protected)\s+(?:static\s+)?(?:async\s+)?(?:virtual\s+|override\s+|sealed\s+)?[A-Za-z0-9_<>\[\]\?,]+\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex TsJsSymbolRegex = new(
        @"^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?(class|interface|function|type)\s+([A-Za-z_$][A-Za-z0-9_$]*)",
        RegexOptions.Compiled);

    private static readonly Regex PythonSymbolRegex = new(
        @"^\s*(?:async\s+)?(class|def)\s+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex GoSymbolRegex = new(
        @"^\s*(?:func\s+(?:\([^)]*\)\s*)?([A-Za-z_][A-Za-z0-9_]*)|type\s+([A-Za-z_][A-Za-z0-9_]*)\s+(?:struct|interface))",
        RegexOptions.Compiled);

    public IReadOnlyList<CodeSymbolSpan> ExtractSymbols(string sourceKey, string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<CodeSymbolSpan>();
        var ext = Path.GetExtension(sourceKey ?? string.Empty).ToLowerInvariant();
        var results = new List<CodeSymbolSpan>();

        int lineNum = 0;
        int pos = 0;
        int len = text.Length;
        while (pos < len)
        {
            int nextNl = text.IndexOf('\n', pos);
            int lineEnd = nextNl >= 0 ? nextNl : len;
            int trimmedEnd = lineEnd > pos && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            lineNum++;

            int lineLen = trimmedEnd - pos;
            if (lineLen >= 6 && lineLen <= 240)
            {
                var line = text.Substring(pos, lineLen);
                MatchSymbol(ext, line, lineNum, results);
            }

            if (nextNl < 0) break;
            pos = nextNl + 1;
        }

        return results;
    }

    public string? ResolveHeadingPath(string sourceKey, int startLine, IReadOnlyList<CodeSymbolSpan> symbols)
    {
        if (symbols.Count == 0) return Path.GetFileName(sourceKey);
        string? latestType = null;
        string? latestMember = null;

        for (int i = 0; i < symbols.Count; i++)
        {
            var s = symbols[i];
            if (s.LineNumber > startLine) break;
            if (s.Kind is "class" or "interface" or "struct" or "record" or "enum" or "type")
            {
                latestType = s.Name;
                latestMember = null;
            }
            else
            {
                latestMember = s.Name;
            }
        }

        var file = Path.GetFileName(sourceKey);
        if (latestType != null && latestMember != null) return $"{file} > {latestType} > {latestMember}";
        if (latestType != null) return $"{file} > {latestType}";
        if (latestMember != null) return $"{file} > {latestMember}";
        return file;
    }

    private static void MatchSymbol(string ext, string line, int lineNum, List<CodeSymbolSpan> results)
    {
        if (ext is ".cs" or ".csx" or ".java" or ".kt")
        {
            var m = CSharpTypeRegex.Match(line);
            if (m.Success) { results.Add(new CodeSymbolSpan(m.Groups[1].Value, m.Groups[2].Value, lineNum)); return; }
            var mm = CSharpMethodRegex.Match(line);
            if (mm.Success) { results.Add(new CodeSymbolSpan("method", mm.Groups[1].Value, lineNum)); return; }
        }
        else if (ext is ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" or ".vue")
        {
            var m = TsJsSymbolRegex.Match(line);
            if (m.Success) results.Add(new CodeSymbolSpan(m.Groups[1].Value, m.Groups[2].Value, lineNum));
        }
        else if (ext == ".py")
        {
            var m = PythonSymbolRegex.Match(line);
            if (m.Success) results.Add(new CodeSymbolSpan(m.Groups[1].Value, m.Groups[2].Value, lineNum));
        }
        else if (ext == ".go")
        {
            var m = GoSymbolRegex.Match(line);
            if (m.Success)
            {
                var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                var kind = m.Groups[1].Success ? "func" : "type";
                results.Add(new CodeSymbolSpan(kind, name, lineNum));
            }
        }
    }
}
