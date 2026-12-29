using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed record DomainAnalysisReport(
    string KnowledgeBaseId,
    string DocumentId,
    string DetectedProfile,
    int SampledChunks,
    int TotalChunks,
    Dictionary<string, object> Metrics,
    IReadOnlyList<string> Highlights);

public interface IDomainAnalyzerAdapter
{
    string ProfileName { get; }
    DomainAnalysisReport Analyze(string kbId, string docId, IReadOnlyList<string> texts, int totalChunks);
}

public interface IDomainIntelligenceService
{
    Task<DomainAnalysisReport> AnalyzeDocumentAsync(string kbId, string docId, string? profile = null, int maxChunks = 300, CancellationToken ct = default);
}

/// <summary>
/// 小说/文学计量文体学适配器（L0 零 Token：对话占比、句长分布、节奏张力、动作/感官描写密度与风格画像）
/// </summary>
public sealed class NovelStylometryAdapter : IDomainAnalyzerAdapter
{
    private static readonly Regex QuoteRegex = new(@"[“""「]([^”""」]{1,300})[”""」]", RegexOptions.Compiled);
    private static readonly Regex SentenceSplitRegex = new(@"[。！？!?]+", RegexOptions.Compiled);
    private static readonly Regex ActionRegex = new(@"(?:冲|斩|挥|劈|跃|闪|扑|撞|轰|砸|刺|射|飞|跑|退|抓|扔|拉|推)", RegexOptions.Compiled);
    private static readonly Regex SensoryRegex = new(@"(?:光芒|火焰|血|冰冷|炽热|震耳|轰鸣|漆黑|耀眼|刺眼|微风|气息|身影|眼神|声音|味道)", RegexOptions.Compiled);

    public string ProfileName => "novel";

    public DomainAnalysisReport Analyze(string kbId, string docId, IReadOnlyList<string> texts, int totalChunks)
    {
        var full = string.Join("\n", texts);
        int totalChars = Math.Max(1, full.Length);

        int dialogueChars = 0, dialogueCount = 0;
        foreach (Match m in QuoteRegex.Matches(full))
        {
            dialogueChars += m.Groups[1].Value.Length;
            dialogueCount++;
        }

        var sentences = SentenceSplitRegex.Split(full).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        int sentCount = Math.Max(1, sentences.Count);
        double avgSentLen = Math.Round(sentences.Average(s => s.Length), 1);
        double shortSentRatio = Math.Round((double)sentences.Count(s => s.Length <= 15) / sentCount, 3);
        int exclamations = full.Count(c => c == '！' || c == '!');
        double exclPer1k = Math.Round(exclamations * 1000.0 / totalChars, 2);
        double dialogueRatio = Math.Round((double)dialogueChars / totalChars, 3);
        double actionPer1k = Math.Round(ActionRegex.Matches(full).Count * 1000.0 / totalChars, 2);
        double sensoryPer1k = Math.Round(SensoryRegex.Matches(full).Count * 1000.0 / totalChars, 2);

        var styleTags = new List<string>();
        styleTags.Add(dialogueRatio >= 0.30 ? "高对话驱动型" : dialogueRatio >= 0.15 ? "对话叙述均衡型" : "强旁白叙述型");
        styleTags.Add(avgSentLen <= 22 ? "短句快节奏" : "长句细腻铺陈");
        if (exclPer1k >= 8.0) styleTags.Add("高情绪张力(感叹密集)");
        if (actionPer1k >= 6.0) styleTags.Add("强动作/战斗描写");
        if (sensoryPer1k >= 2.5) styleTags.Add("具象感官画面感强");

        var metrics = new Dictionary<string, object>
        {
            ["sampledChars"] = totalChars,
            ["dialogueCount"] = dialogueCount,
            ["dialogueRatio"] = dialogueRatio,
            ["sentenceCount"] = sentCount,
            ["avgSentenceLength"] = avgSentLen,
            ["shortSentenceRatio"] = shortSentRatio,
            ["exclamationPer1kChars"] = exclPer1k,
            ["actionDensityPer1kChars"] = actionPer1k,
            ["sensoryDensityPer1kChars"] = sensoryPer1k,
            ["styleFingerprint"] = string.Join(" / ", styleTags)
        };

        var highlights = new List<string>
        {
            $"文风画像：{string.Join("、", styleTags)}",
            $"对话占比 {dialogueRatio * 100:F1}%，平均句长 {avgSentLen} 字，短句(<=15字)占比 {shortSentRatio * 100:F1}%",
            $"每千字含感叹号 {exclPer1k} 次、动作词 {actionPer1k} 次、感官描写词 {sensoryPer1k} 次"
        };

        return new DomainAnalysisReport(kbId, docId, ProfileName, texts.Count, totalChunks, metrics, highlights);
    }
}

/// <summary>
/// 合同/法务文档要素与风险条款扫描适配器（L0 零 Token）
/// </summary>
public sealed class ContractRiskScannerAdapter : IDomainAnalyzerAdapter
{
    private static readonly Regex MoneyRegex = new(@"(?:人民币|USD|CNY|￥|\$)\s*[0-9,]+(?:\.[0-9]+)?(?:\s*[万亿元])?|[0-9,]+(?:\.[0-9]+)?\s*[万亿]?元", RegexOptions.Compiled);
    private static readonly Regex DateRegex = new(@"\d{4}\s*[年\-/]\s*\d{1,2}\s*[月\-/]\s*\d{1,2}\s*日?", RegexOptions.Compiled);

    private static readonly (string Name, string[] Keywords)[] CriticalClauses =
    {
        ("甲乙方主体", new[] { "甲方", "乙方" }),
        ("违约责任", new[] { "违约", "违约金", "赔偿" }),
        ("保密条款", new[] { "保密", "商业秘密" }),
        ("争议解决/管辖", new[] { "仲裁", "管辖", "诉讼", "法院" }),
        ("不可抗力", new[] { "不可抗力" }),
        ("知识产权", new[] { "知识产权", "著作权", "版权" })
    };

    private static readonly string[] RiskKeywords = { "自动续约", "单方解除", "概不负责", "最终解释权", "无条件", "连带责任", "不可撤销" };

    public string ProfileName => "contract";

    public DomainAnalysisReport Analyze(string kbId, string docId, IReadOnlyList<string> texts, int totalChunks)
    {
        var full = string.Join("\n", texts);
        var amounts = MoneyRegex.Matches(full).Select(m => m.Value.Trim()).Distinct().Take(15).ToList();
        var dates = DateRegex.Matches(full).Select(m => m.Value.Trim()).Distinct().Take(15).ToList();

        var presentClauses = new List<string>();
        var missingClauses = new List<string>();
        foreach (var (name, kws) in CriticalClauses)
        {
            if (kws.Any(k => full.Contains(k, StringComparison.OrdinalIgnoreCase))) presentClauses.Add(name);
            else missingClauses.Add(name);
        }

        var riskFlags = RiskKeywords.Where(r => full.Contains(r, StringComparison.OrdinalIgnoreCase)).ToList();

        var metrics = new Dictionary<string, object>
        {
            ["amountsFound"] = amounts,
            ["datesFound"] = dates,
            ["presentClauses"] = presentClauses,
            ["missingCriticalClauses"] = missingClauses,
            ["riskFlags"] = riskFlags,
            ["completenessScore"] = Math.Round((double)presentClauses.Count / CriticalClauses.Length, 2)
        };

        var highlights = new List<string>
        {
            $"关键条款完备度：{presentClauses.Count}/{CriticalClauses.Length}（缺失：{(missingClauses.Count == 0 ? "无" : string.Join("、", missingClauses))}）",
            $"识别到金额 {amounts.Count} 处、日期 {dates.Count} 处、风险预警词 {riskFlags.Count} 项"
        };

        return new DomainAnalysisReport(kbId, docId, ProfileName, texts.Count, totalChunks, metrics, highlights);
    }
}

/// <summary>
/// CSV/表格数据零 Token 自动 Schema 与质量画像适配器
/// </summary>
public sealed class CsvTableProfilerAdapter : IDomainAnalyzerAdapter
{
    public string ProfileName => "csv";

    public DomainAnalysisReport Analyze(string kbId, string docId, IReadOnlyList<string> texts, int totalChunks)
    {
        var lines = string.Join("\n", texts)
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Take(2000).ToList();

        if (lines.Count == 0)
            return new DomainAnalysisReport(kbId, docId, ProfileName, texts.Count, totalChunks, new(), new[] { "空表格" });

        var headers = lines[0].Split(',').Select(h => h.Trim().Trim('"')).ToArray();
        int colCount = headers.Length;
        int dataRows = Math.Max(0, lines.Count - 1);
        var colStats = new List<object>();

        for (int c = 0; c < Math.Min(colCount, 30); c++)
        {
            int nulls = 0, nums = 0;
            var uniq = new HashSet<string>(StringComparer.Ordinal);
            double min = double.MaxValue, max = double.MinValue, sum = 0;

            for (int r = 1; r < lines.Count; r++)
            {
                var parts = lines[r].Split(',');
                var val = c < parts.Length ? parts[c].Trim().Trim('"') : string.Empty;
                if (string.IsNullOrEmpty(val)) { nulls++; continue; }
                if (uniq.Count < 1000) uniq.Add(val);
                if (double.TryParse(val, out var d))
                {
                    nums++;
                    if (d < min) min = d;
                    if (d > max) max = d;
                    sum += d;
                }
            }
            int nonNull = Math.Max(1, dataRows - nulls);
            bool isNum = nums >= nonNull * 0.8;
            colStats.Add(new
            {
                column = headers[c],
                inferredType = isNum ? "number" : "string",
                nullRate = dataRows > 0 ? Math.Round((double)nulls / dataRows, 3) : 0,
                uniqueSample = uniq.Count,
                min = isNum && nums > 0 ? Math.Round(min, 3) : (double?)null,
                max = isNum && nums > 0 ? Math.Round(max, 3) : (double?)null,
                avg = isNum && nums > 0 ? Math.Round(sum / nums, 3) : (double?)null
            });
        }

        var metrics = new Dictionary<string, object>
        {
            ["sampledRows"] = dataRows,
            ["columnCount"] = colCount,
            ["columns"] = colStats
        };

        return new DomainAnalysisReport(kbId, docId, ProfileName, texts.Count, totalChunks, metrics,
            new[] { $"已抽样分析 {dataRows} 行 × {colCount} 列 Schema 与数据质量" });
    }
}

/// <summary>
/// 官方文档/技术手册/网页结构化分析适配器（L0 零 Token）
/// </summary>
public sealed class OfficialDocAnalyzerAdapter : IDomainAnalyzerAdapter
{
    private static readonly Regex ErrorCodeRegex = new(@"\b(?:ERR_[A-Z0-9_]+|CS\d{4}|HTTP\s*[45]\d{2})\b", RegexOptions.Compiled);
    private static readonly Regex EnvVarRegex = new(@"\b[A-Z][A-Z0-9_]{3,35}\b", RegexOptions.Compiled);
    private static readonly Regex CliFlagRegex = new(@"--[a-z][a-z0-9\-]{1,30}", RegexOptions.Compiled);

    public string ProfileName => "official_doc";

    public DomainAnalysisReport Analyze(string kbId, string docId, IReadOnlyList<string> texts, int totalChunks)
    {
        var full = string.Join("\n", texts);
        int codeBlocks = Regex.Matches(full, @"```").Count / 2;
        int deprecatedCount = Regex.Matches(full, @"deprecated|废弃|已弃用", RegexOptions.IgnoreCase).Count;
        var errorCodes = ErrorCodeRegex.Matches(full).Select(m => m.Value).Distinct().Take(20).ToList();
        var cliFlags = CliFlagRegex.Matches(full).Select(m => m.Value).Distinct().Take(25).ToList();
        var envVars = EnvVarRegex.Matches(full).Select(m => m.Value).Where(v => v.Contains('_')).Distinct().Take(25).ToList();

        var metrics = new Dictionary<string, object>
        {
            ["codeBlockCount"] = codeBlocks,
            ["deprecatedMentions"] = deprecatedCount,
            ["errorCodes"] = errorCodes,
            ["cliFlags"] = cliFlags,
            ["envVars"] = envVars
        };

        var highlights = new List<string>
        {
            $"提取代码块 {codeBlocks} 个、CLI 参数 {cliFlags.Count} 项、环境变量 {envVars.Count} 项、错误码 {errorCodes.Count} 项",
            deprecatedCount > 0 ? $"检测到 {deprecatedCount} 处废弃/Deprecated 标记" : "未检测到废弃 API 标记"
        };

        return new DomainAnalysisReport(kbId, docId, ProfileName, texts.Count, totalChunks, metrics, highlights);
    }
}

public sealed class DomainIntelligenceService : IDomainIntelligenceService
{
    private readonly IServiceProvider _sp;
    private readonly Dictionary<string, IDomainAnalyzerAdapter> _adapters;

    public DomainIntelligenceService(IServiceProvider sp)
    {
        _sp = sp;
        IDomainAnalyzerAdapter[] list =
        {
            new NovelStylometryAdapter(),
            new ContractRiskScannerAdapter(),
            new CsvTableProfilerAdapter(),
            new OfficialDocAnalyzerAdapter()
        };
        _adapters = list.ToDictionary(a => a.ProfileName, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<DomainAnalysisReport> AnalyzeDocumentAsync(string kbId, string docId, string? profile = null, int maxChunks = 300, CancellationToken ct = default)
    {
        maxChunks = Math.Clamp(maxChunks, 10, 1000);
        using var scope = _sp.CreateScope();
        var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();

        var texts = new List<string>();
        int totalChunks = 0;
        string? sourceKey = null;
        int page = 1;
        while (texts.Count < maxChunks)
        {
            var (chunks, total) = await kbSvc.GetChunksAsync(kbId, docId, page, 200, null, true, ct);
            totalChunks = total;
            if (chunks.Count == 0) break;
            sourceKey ??= chunks[0].DocumentSourceKey;
            foreach (var c in chunks)
            {
                texts.Add(c.Text);
                if (texts.Count >= maxChunks) break;
            }
            if (page * 200 >= total) break;
            page++;
        }

        var resolvedProfile = ResolveProfile(profile, sourceKey, texts);
        var adapter = _adapters.TryGetValue(resolvedProfile, out var a) ? a : _adapters["official_doc"];
        return adapter.Analyze(kbId, docId, texts, totalChunks);
    }

    private static string ResolveProfile(string? requested, string? sourceKey, IReadOnlyList<string> texts)
    {
        if (!string.IsNullOrWhiteSpace(requested) && !string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
            return requested.Trim().ToLowerInvariant();

        var ext = System.IO.Path.GetExtension(sourceKey ?? string.Empty).ToLowerInvariant();
        if (ext == ".csv") return "csv";
        var sample = texts.Count > 0 ? texts[0] : string.Empty;
        if (sample.Contains("甲方") && sample.Contains("乙方")) return "contract";
        if (sample.Contains("第一章") || sample.Contains("第一百章") || sample.Contains("“") && ext == ".txt") return "novel";
        return "official_doc";
    }
}

public sealed class DomainAnalysisWorkflowPayload
{
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string? Profile { get; set; } = "auto";
    public int MaxChunks { get; set; } = 300;
}

public sealed class DomainAnalysisWorkflowHandler : IWorkflowHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IDomainIntelligenceService _svc;

    public string WorkflowType => "domain_analysis";

    public DomainAnalysisWorkflowHandler(IDomainIntelligenceService svc) => _svc = svc;

    public Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var p = JsonSerializer.Deserialize<DomainAnalysisWorkflowPayload>(run.PayloadJson, JsonOpts) ?? new();
        if (string.IsNullOrWhiteSpace(p.KnowledgeBaseId) || string.IsNullOrWhiteSpace(p.DocumentId))
            return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(Array.Empty<WorkflowStepRecord>());
        return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(new[]
        {
            new WorkflowStepRecord { RunId = run.RunId, StepIndex = 0, Stage = "l0_profile", UnitLabel = $"domain:{p.Profile ?? "auto"}/{p.DocumentId}", ContentHash = string.Empty, InputJson = run.PayloadJson }
        });
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        var p = JsonSerializer.Deserialize<DomainAnalysisWorkflowPayload>(step.InputJson, JsonOpts) ?? new();
        var report = await _svc.AnalyzeDocumentAsync(p.KnowledgeBaseId, p.DocumentId, p.Profile, p.MaxChunks, ct);
        return new WorkflowStepResult(true, JsonSerializer.Serialize(report, JsonOpts), 0);
    }

    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
        => Task.FromResult(steps.FirstOrDefault()?.OutputJson);
}
