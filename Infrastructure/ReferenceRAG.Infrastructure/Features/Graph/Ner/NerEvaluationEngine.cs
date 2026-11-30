using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReferenceRAG.Infrastructure.Features.Graph.Ner;

public sealed record NerCorpusPreset(
    string Id,
    string Name,
    string Category,
    string Description,
    int CharCount,
    string Text,
    IReadOnlyList<string> GroundTruth);

public sealed record NerEvaluationReport(
    double Precision,
    double Recall,
    double F1,
    double? StrictPrecision,
    double? StrictRecall,
    double? StrictF1,
    double PartialOverlapRate,
    IReadOnlyList<string> Missed,
    IReadOnlyList<string> Spurious,
    IReadOnlyList<string> TypeMismatches);

public interface INerEvaluationStrategy
{
    NerEvaluationReport Evaluate(
        IReadOnlyList<NerSpanResult> predicted,
        IReadOnlyList<string> groundTruthEntries);
}

/// <summary>
/// 借鉴 seqeval 与 nervaluate（SemEval-2013 四维评测）的实体评测策略：
/// - 支持纯实体名（"张三丰"）或带类型标注（"张三丰|person"）；
/// - 同时输出 Exact（名称匹配）、Strict（名称+类型全对）、Partial（子串重叠）与 Missed/Spurious/TypeMismatch 诊断。
/// </summary>
public sealed class SpanFourModeEvaluationStrategy : INerEvaluationStrategy
{
    public static readonly SpanFourModeEvaluationStrategy Instance = new();

    public NerEvaluationReport Evaluate(
        IReadOnlyList<NerSpanResult> predicted,
        IReadOnlyList<string> groundTruthEntries)
    {
        var predByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in predicted)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) continue;
            var key = p.Name.Trim();
            if (!predByName.ContainsKey(key))
                predByName[key] = DefaultNerLabelAdapter.Instance.NormalizeType(p.Type);
        }

        var gtList = new List<(string Name, string? Type)>();
        var seenGt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in groundTruthEntries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var sep = raw.IndexOf('|');
            string name = sep > 0 ? raw[..sep].Trim() : raw.Trim();
            string? type = sep > 0 ? DefaultNerLabelAdapter.Instance.NormalizeType(raw[(sep + 1)..]) : null;
            if (!string.IsNullOrWhiteSpace(name) && seenGt.Add(name))
                gtList.Add((name, type));
        }

        if (gtList.Count == 0)
        {
            return new NerEvaluationReport(0, 0, 0, null, null, null, 0,
                Array.Empty<string>(), predByName.Keys.ToList(), Array.Empty<string>());
        }

        int exactTp = 0;
        int strictTp = 0;
        int partialHits = 0;
        bool hasTypedGt = gtList.Any(g => g.Type != null);
        var missed = new List<string>();
        var typeMismatches = new List<string>();

        foreach (var (gtName, gtType) in gtList)
        {
            if (predByName.TryGetValue(gtName, out var predType))
            {
                exactTp++;
                partialHits++;
                if (gtType == null || string.Equals(gtType, predType, StringComparison.OrdinalIgnoreCase))
                {
                    strictTp++;
                }
                else
                {
                    typeMismatches.Add($"{gtName} (期望:{gtType}, 实际:{predType})");
                }
            }
            else
            {
                missed.Add(gtType != null ? $"{gtName}|{gtType}" : gtName);
                if (predByName.Keys.Any(p => p.Contains(gtName, StringComparison.OrdinalIgnoreCase) || gtName.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    partialHits++;
            }
        }

        var gtNameSet = gtList.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var spurious = predByName.Keys.Where(p => !gtNameSet.Contains(p)).ToList();

        double precision = predByName.Count > 0 ? (double)exactTp / predByName.Count : 0.0;
        double recall = (double)exactTp / gtList.Count;
        double f1 = (precision + recall) > 0 ? 2 * precision * recall / (precision + recall) : 0.0;

        double? sPrec = null, sRec = null, sF1 = null;
        if (hasTypedGt)
        {
            sPrec = predByName.Count > 0 ? (double)strictTp / predByName.Count : 0.0;
            sRec = (double)strictTp / gtList.Count;
            sF1 = (sPrec + sRec) > 0 ? 2 * sPrec * sRec / (sPrec + sRec) : 0.0;
        }

        double partialRate = (double)partialHits / gtList.Count;

        return new NerEvaluationReport(
            Math.Round(precision, 4),
            Math.Round(recall, 4),
            Math.Round(f1, 4),
            sPrec.HasValue ? Math.Round(sPrec.Value, 4) : null,
            sRec.HasValue ? Math.Round(sRec.Value, 4) : null,
            sF1.HasValue ? Math.Round(sF1.Value, 4) : null,
            Math.Round(partialRate, 4),
            missed,
            spurious,
            typeMismatches);
    }
}

public static class NerCorpusPresets
{
    public static readonly IReadOnlyList<NerCorpusPreset> All = BuildPresets();

    private static IReadOnlyList<NerCorpusPreset> BuildPresets()
    {
        const string wuxia =
            "张三丰在武当山创立了太极拳，并与明教教主张无忌切磋武艺。张无忌曾在光明顶力战少林寺、峨眉派与昆仑派高手。然而，因此我们必须注意，师兄与师弟之间不可轻信传言。";

        const string tech =
            "Microsoft 与 Google DeepMind 在 NeurIPS 大会上联合探讨了 ONNX Runtime 与 CUDA 硬件加速在 Retrieval-Augmented Generation (RAG) 中的优化。" +
            "在 Docker 容器内部署 ReferenceRAG 时，SQLite FTS5 与 Jieba 分词共同负责中文词法检索，而 RAID 阵列中的 AI 节点绝不能把 AI 错误切分。";

        const string legal =
            "北京字节跳动科技有限公司与上海阿里云计算有限公司于北京市海淀区签署了战略合作协议。" +
            "根据中华人民共和国国家发展和改革委员会发布的指导意见，双方将在杭州余杭区共建数据安全合规中心。";

        const string noise =
            "伯父与伯母昨日从苏州上山探望令尊，师姐和师妹也在旁边陪同。与此同时，清华大学人工智能研究院的张教授在合肥签署了科研合作备忘录。";

        // 构造 ~12,500 字跨章节长文本（验证滑窗切分、偏移还原与吞吐）
        var longSb = new StringBuilder(14000);
        string[] chapters =
        {
            "第一章 武当风云\n张三丰在武当山紫霄宫闭关参悟太极拳法，宋远桥与俞莲舟在殿外护法。江南霹雳堂与少林寺使者先后上山拜会。\n",
            "第二章 光明顶之战\n张无忌率领明教教众赴昆仑山光明顶，先后与峨眉派灭绝师太、华山派掌门交手。赵敏在大都调遣汝阳王府精锐。\n",
            "第三章 技术与架构演进\n清华大学人工智能研究院与中国科学院计算技术研究所在北京发布了新一代多模态大模型。\n",
            "第四章 产业落地合规\n深圳腾讯计算机系统有限公司与上海交通大学联合实验室宣布在浦东新区启动开源安全评测计划。\n"
        };
        int chapterIdx = 0;
        while (longSb.Length < 12500)
        {
            longSb.Append(chapters[chapterIdx % chapters.Length]);
            chapterIdx++;
        }
        var longText = longSb.ToString();

        return new[]
        {
            new NerCorpusPreset(
                "wuxia_short",
                "武侠文学（短篇）",
                "文学小说",
                "包含人名、门派、地点与称谓噪声（师兄/师弟），检验停用词与实体召回",
                wuxia.Length,
                wuxia,
                new[] { "张三丰|person", "武当山|location", "明教|org", "张无忌|person", "光明顶|location", "少林寺|org", "峨眉派|org", "昆仑派|org" }),
            new NerCorpusPreset(
                "tech_bilingual",
                "中英技术与代码混排",
                "技术文档",
                "检验英文专名、缩写词边界（AI vs RAID）与技术框架识别",
                tech.Length,
                tech,
                new[] { "Microsoft|org", "Google DeepMind|org", "ONNX Runtime|term", "CUDA|term", "ReferenceRAG|term", "Docker|term", "SQLite|term", "FTS5|term", "Jieba|term" }),
            new NerCorpusPreset(
                "business_legal",
                "商业合约与公文机构",
                "商业/法律",
                "检验长机构名边界与行政区划地名抽取",
                legal.Length,
                legal,
                new[] { "北京字节跳动科技有限公司|org", "上海阿里云计算有限公司|org", "北京市海淀区|location", "中华人民共和国国家发展和改革委员会|org", "杭州余杭区|location" }),
            new NerCorpusPreset(
                "noise_adversarial",
                "称谓与高频虚词抗性测试",
                "噪声治理",
                "密集包含“伯父/令尊/上山/师姐”等默认规则组停用词，验证治理规则过滤效果",
                noise.Length,
                noise,
                new[] { "苏州|location", "清华大学|org", "合肥|location" }),
            new NerCorpusPreset(
                "long_text_12k",
                "万字级跨章节长文本压测 (~12,500字)",
                "长文本压测",
                "验证 SlidingWindowNerProviderBase 滑窗切分、重叠去重与高吞吐稳定性",
                longText.Length,
                longText,
                new[] { "张三丰|person", "武当山|location", "张无忌|person", "明教|org", "光明顶|location", "少林寺|org", "峨眉派|org", "赵敏|person", "清华大学|org", "北京|location", "上海交通大学|org" })
        };
    }
}
