using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using JiebaNet.Segmenter.PosSeg;

namespace ReferenceRAG.Infrastructure.Features.Graph.Services;

/// <summary>
/// 基于 jieba.NET 词性标注 + 领域正则的轻量级命名实体识别 (NER) 与共现抽取器。
/// 识别人名 (person: nr/nrfg/nrt)、地名 (location: ns)、机构/门派 (org: nt)、专名/技术术语 (term: nz/PascalCase)。
/// </summary>
public sealed partial class EntityNerExtractor
{
    public sealed record ExtractedEntity(string Name, string Type, int Frequency);
    public sealed record EntityCooccurrence(string SourceName, string SourceType, string TargetName, string TargetType, int Weight);

    [GeneratedRegex(@"\b(?:[A-Z][a-z0-9]+){2,}\b")]
    private static partial Regex PascalCaseTermRegex();

    private static readonly Lazy<PosSegmenter?> _segmenter = new(() =>
    {
        try
        {
            return new PosSegmenter();
        }
        catch
        {
            return null;
        }
    });

    private static readonly HashSet<string> StopEntities = new(StringComparer.Ordinal)
    {
        "自己", "什么", "怎么", "时候", "地方", "这里", "那里", "哪里", "大家", "我们", "你们", "他们", "她们",
        "众人", "姑娘", "公子", "先生", "小姐", "少爷", "老爷", "夫人", "大人", "师父", "师兄", "师弟",
        "师姐", "师妹", "师哥", "弟子", "长老", "帮主", "教主", "掌门", "皇帝", "皇上", "陛下", "将军",
        "大王", "二人", "三人", "一人", "两人", "国剑士", "吴士", "剑士", "宝剑", "利剑", "长剑", "短剑", "胡子", "山羊",
        "如此", "这般", "那样", "这样", "不知", "只见", "说道", "问道", "笑道", "心想", "暗想", "突然",
        "忽然", "立刻", "马上", "已经", "虽然", "但是", "不过", "只是", "因为", "所以", "如果",
        "中国", "世界", "天下", "朝廷", "江湖", "入门", "出口", "入口", "基础", "默认", "常见", "主要",
        "今日", "明日", "昨日", "今年", "明年", "去年", "现在", "如今", "此时", "当时", "刚才", "以后", "以前",
        "之中", "之上", "之下", "之内", "之外", "左右", "前后", "上下", "东西", "南北",
        "文档", "文件", "系统", "代码", "服务", "配置", "数据", "模型", "接口", "方法", "参数", "结果",
        "问题", "方案", "功能", "测试", "环境", "目录", "路径", "内容", "信息", "状态", "类型", "名称", "列表"
    };

    public static string? MapPosFlagToEntityType(string flag) => flag switch
    {
        "nr" or "nrfg" or "nrt" => "person",
        "ns" => "location",
        "nt" => "org",
        "nz" => "term",
        _ => null
    };

    /// <summary>
    /// 从文本中抽取高频核心实体，并可选计算段落共现关系。
    /// </summary>
    public (IReadOnlyList<ExtractedEntity> Entities, IReadOnlyList<EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 80,
        int minFrequency = 2)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (Array.Empty<ExtractedEntity>(), Array.Empty<EntityCooccurrence>());

        var seg = _segmenter.Value;
        if (seg == null)
            return (Array.Empty<ExtractedEntity>(), Array.Empty<EntityCooccurrence>());

        // 短文档降门槛为 1，超长文本提高至 3 以过滤偶发误识别
        int effectiveMinFreq = text.Length < 800 ? 1 : (text.Length > 10000 ? Math.Max(3, minFrequency) : Math.Max(1, minFrequency));

        var counts = new Dictionary<(string Name, string Type), int>();
        var paragraphEntities = new List<List<(string Name, string Type)>>();

        // 按自然段切分，既控制单次分词内存，又天然形成共现窗口
        var paragraphs = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawPara in paragraphs)
        {
            var para = rawPara.Trim();
            if (para.Length < 4) continue;

            // 单段过长时截断分段扫描，防止超长单行拖慢
            var slice = para.Length > 4000 ? para[..4000] : para;
            var inPara = new HashSet<(string Name, string Type)>();

            foreach (var pair in seg.Cut(slice))
            {
                var entityType = MapPosFlagToEntityType(pair.Flag);
                if (entityType == null) continue;

                var word = pair.Word?.Trim();
                if (string.IsNullOrEmpty(word) || word.Length < 2 || word.Length > 12) continue;
                if (StopEntities.Contains(word)) continue;
                if (word.All(c => char.IsDigit(c) || char.IsPunctuation(c) || char.IsWhiteSpace(c))) continue;

                var key = (word, entityType);
                counts[key] = counts.GetValueOrDefault(key) + 1;
                inPara.Add(key);
            }

            // 补充提取技术文档中的 PascalCase 专有名词 (如 ReferenceRAG, GraphRAG, OnnxRuntime)
            foreach (Match m in PascalCaseTermRegex().Matches(slice))
            {
                var term = m.Value;
                if (term.Length < 4 || term.Length > 32) continue;
                var key = (term, "term");
                counts[key] = counts.GetValueOrDefault(key) + 1;
                inPara.Add(key);
            }

            if (inPara.Count >= 2)
            {
                paragraphEntities.Add(inPara.ToList());
            }
        }

        // 同一词若被标为多种词性，保留频次最高的类型
        var merged = counts
            .GroupBy(kv => kv.Key.Name, StringComparer.Ordinal)
            .Select(g =>
            {
                var best = g.OrderByDescending(x => x.Value).First();
                return new ExtractedEntity(best.Key.Name, best.Key.Type, g.Sum(x => x.Value));
            })
            .Where(e => e.Frequency >= effectiveMinFreq)
            .OrderByDescending(e => e.Frequency)
            .Take(maxEntities)
            .ToList();

        var topSet = merged.ToDictionary(e => e.Name, e => e.Type, StringComparer.Ordinal);
        var edgeWeights = new Dictionary<(string A, string B), int>();

        foreach (var paraEnts in paragraphEntities)
        {
            var valid = paraEnts
                .Where(e => topSet.ContainsKey(e.Name))
                .Select(e => e.Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            for (int i = 0; i < valid.Count; i++)
            {
                for (int j = i + 1; j < valid.Count; j++)
                {
                    var pairKey = (valid[i], valid[j]);
                    edgeWeights[pairKey] = edgeWeights.GetValueOrDefault(pairKey) + 1;
                }
            }
        }

        var cooccurrences = edgeWeights
            .OrderByDescending(kv => kv.Value)
            .Take(maxEntities * 3)
            .Select(kv => new EntityCooccurrence(
                kv.Key.A,
                topSet[kv.Key.A],
                kv.Key.B,
                topSet[kv.Key.B],
                kv.Value))
            .ToList();

        return (merged, cooccurrences);
    }
}
