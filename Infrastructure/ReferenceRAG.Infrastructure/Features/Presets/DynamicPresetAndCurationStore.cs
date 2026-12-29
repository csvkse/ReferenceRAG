using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ReferenceRAG.Core.Features.Presets;

public sealed class CensusPresetRecord
{
    public string PresetId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Category { get; set; } = "general";
    public string GroupPath { get; set; } = "general";
    public string DefaultGranularity { get; set; } = "chapter";
    public string Pattern { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }
    public bool SkipChineseNoiseFilter { get; set; }
    public string? Description { get; set; }
    public long UpdatedAtUtcMs { get; set; }
}

public sealed class PresetTreeNode
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public List<PresetTreeNode> Children { get; set; } = new();
    public List<CensusPresetRecord> Presets { get; set; } = new();
}

public sealed class GraphCurationRuleRecord
{
    public long RuleId { get; set; }
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public string RuleType { get; set; } = "merge"; // merge, block, retype
    public string SourceName { get; set; } = string.Empty;
    public string? TargetName { get; set; } // For merge / retype
    public string? Note { get; set; }
    public long CreatedAtUtcMs { get; set; }
}

public interface IPresetAndCurationRegistry
{
    Task<IReadOnlyList<CensusPresetRecord>> ListPresetsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PresetTreeNode>> GetPresetTreeAsync(string? rootPath = null, CancellationToken ct = default);
    Task<CensusPresetRecord?> GetPresetAsync(string presetId, CancellationToken ct = default);
    Task<CensusPresetRecord> UpsertPresetAsync(CensusPresetRecord preset, CancellationToken ct = default);
    Task<bool> DeletePresetAsync(string presetId, CancellationToken ct = default);

    Task<IReadOnlyList<GraphCurationRuleRecord>> ListCurationRulesAsync(string? kbId = null, CancellationToken ct = default);
    Task<GraphCurationRuleRecord> AddCurationRuleAsync(GraphCurationRuleRecord rule, CancellationToken ct = default);
    Task<bool> DeleteCurationRuleAsync(long ruleId, CancellationToken ct = default);
}

public static class RegexSafetyValidator
{
    private static readonly Regex NestedQuantifierRegex = new(@"\([^)]*[+*][^)]*\)[+*?{]", RegexOptions.Compiled);

    public static (bool Ok, string? Error) Validate(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 500)
            return (false, "正则不能为空且长度不能超过 500 字符");
        if (NestedQuantifierRegex.IsMatch(pattern))
            return (false, "检测到潜在 ReDoS 嵌套量词，已拒绝注册");
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(250));
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"正则语法错误: {ex.Message}");
        }
    }
}

/// <summary>
/// 动态策略注册表 + 图谱在线治理规则库（独立 data/system/presets.db WAL）。
/// </summary>
public sealed class SqlitePresetAndCurationRegistry : IPresetAndCurationRegistry
{
    private static readonly IReadOnlyList<CensusPresetRecord> BuiltInPresets = new[]
    {
        new CensusPresetRecord { PresetId = "character", Category = "novel", GroupPath = "novel/character", DefaultGranularity = "chapter", DisplayName = "人物/主角", IsBuiltIn = true, Pattern = @"(?:^|[\n\r。！？？”])\s*([\u4e00-\u9fa5]{1,4})(?:忽然|突然|立刻|赶紧|连忙|微笑着|笑着|冷冷的|无奈的|疑惑的|惊讶的|兴奋的|点点头|摇摇头)?(?:道|说道|问道|笑道|喊道|叫道|答道|回道|叹道|喝道|解释道|提醒道|补充道)[：:“]", Description = "中文对话主语人物提取" },
        new CensusPresetRecord { PresetId = "character_trait", Category = "novel", GroupPath = "novel/character", DefaultGranularity = "paragraph", DisplayName = "人物设计与外貌性格", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(身穿|身着|一袭|长发|双眸|冷酷|沉稳|狡猾|霸气|温柔|高傲|腹黑|冷静|狂妄|优雅)", Description = "人物外貌、穿搭与性格特征词" },
        new CensusPresetRecord { PresetId = "expression_posture", Category = "novel", GroupPath = "novel/craft", DefaultGranularity = "paragraph", DisplayName = "姿态与神情描写", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(微笑|冷笑|苦笑|大笑|皱眉|瞪眼|叹气|点头|摇头|咬牙|转身|挥手|抱拳|瞳孔|眼神|脸色|嘴角)", Description = "角色神态、微表情与动作姿态" },
        new CensusPresetRecord { PresetId = "rhetoric_craft", Category = "novel", GroupPath = "novel/craft", DefaultGranularity = "paragraph", DisplayName = "描写手法与修辞", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(仿佛|宛如|如同|好似|犹如|只见|映入眼帘|轰然|刹那间|电光火石|排山倒海|惊天动地)", Description = "比喻、画面感与节奏修辞信号" },
        new CensusPresetRecord { PresetId = "emotion_tone", Category = "novel", GroupPath = "novel/plot", DefaultGranularity = "chapter", DisplayName = "情绪氛围与心理波动", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(愤怒|恐惧|震惊|狂喜|绝望|紧张|安心|犹豫|杀意|欣喜|惊恐|无奈|兴奋|警惕)", Description = "章节情绪张力与心理氛围曲线" },
        new CensusPresetRecord { PresetId = "time_marker", Category = "novel", GroupPath = "novel/plot", DefaultGranularity = "chapter", DisplayName = "时间节点与跨度", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(清晨|黄昏|深夜|黎明|午夜|次日|第二天|三天后|数日后|数月后|半年后|一年后|转眼间|片刻后)", Description = "故事内时间推进与跨度节点" },
        new CensusPresetRecord { PresetId = "location", Category = "novel", GroupPath = "novel/world", DefaultGranularity = "chapter", DisplayName = "地点与场景空间", IsBuiltIn = true, Pattern = @"([\u4e00-\u9fa5]{2,3}(?:山脉|峡谷|森林|要塞|神殿|广场|大厅|岛屿|海域|沙漠|草原|城堡|宫殿|酒馆|学院))", Description = "故事场景、地标与空间切换" },
        new CensusPresetRecord { PresetId = "faction", Category = "novel", GroupPath = "novel/world", DefaultGranularity = "volume", DisplayName = "集体/团体/势力", IsBuiltIn = true, Pattern = @"([\u4e00-\u9fa5]{2,3}(?:帝国|王国|公国|行会|公会|神殿|教廷|军团|联盟|家族|宗门|门派|协会|组织|城邦))", Description = "组织、国家与势力阵营" },
        new CensusPresetRecord { PresetId = "plot_turning", Category = "novel", GroupPath = "novel/plot", DefaultGranularity = "chapter", DisplayName = "剧情转折与冲突", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(突然|竟然|没想到|然而|危机|陷阱|背叛|突破|觉醒|反击|撤退|决战|逆转|伏击|偷袭)", Description = "剧情拐点、伏击与高潮冲突信号" },
        new CensusPresetRecord { PresetId = "world_rule", Category = "novel", GroupPath = "novel/world", DefaultGranularity = "volume", DisplayName = "世界观与体系设定", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(系统提示|隐藏任务|转职|晋级|领域|位面|规则|法则|契约|神格|魔力|经验值|排行榜)", Description = "等级、职业、规则与系统设定" },
        new CensusPresetRecord { PresetId = "item", Category = "novel", GroupPath = "novel/world/assets", DefaultGranularity = "chapter", DisplayName = "物品/装备/载具", IsBuiltIn = true, Pattern = @"([\u4e00-\u9fa5]{2}(?:之剑|神剑|魔剑|之刃|之盾|之翼|战甲|魔甲|装甲|戒指|指环|项链|晶石|魔晶|神石|宝珠|卷轴|神器|圣器|魔器|药水|战舰|母舰|要塞|核心|法杖|魔杖|兵符|印信|宝塔|之塔|套装|宝库))", Description = "RPG/小说关键物品与载具" },
        new CensusPresetRecord { PresetId = "skill", Category = "novel", GroupPath = "novel/world/assets", DefaultGranularity = "chapter", DisplayName = "技能/法术/禁咒", IsBuiltIn = true, Pattern = @"([\u4e00-\u9fa5]{2,4}(?:魔法|禁咒|技能|光环|法术|阵法|领域|剑法|刀法|拳法|秘术|神术|诅咒|祝福))", Description = "技能、法术与光环" },
        new CensusPresetRecord { PresetId = "code_symbol", Category = "code", GroupPath = "code/structure", DefaultGranularity = "chunk", DisplayName = "代码符号", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"\b(?:class|interface|record|struct|enum|function|def)\s+([A-Za-z_][A-Za-z0-9_]{2,40})", Description = "多语言代码类型与函数定义" },
        new CensusPresetRecord { PresetId = "code_risk", Category = "code", GroupPath = "code/quality", DefaultGranularity = "chunk", DisplayName = "代码坏味道与技术债", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"\b(TODO|FIXME|HACK|Obsolete|unsafe|NotImplementedException|Thread\.Sleep)\b", Description = "技术债、待修标记与潜在风险点" },
        new CensusPresetRecord { PresetId = "api_route", Category = "code", GroupPath = "code/contract", DefaultGranularity = "chunk", DisplayName = "接口路由与契约", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(/api/[A-Za-z0-9_\-\/{}:]+)", Description = "REST API 路由路径提取" },
        new CensusPresetRecord { PresetId = "contract_clause", Category = "contract", GroupPath = "contract/legal", DefaultGranularity = "paragraph", DisplayName = "合同关键条款与风险词", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(甲方|乙方|违约金|违约责任|赔偿|保密|仲裁|管辖|不可抗力|知识产权|自动续约|单方解除|最终解释权)", Description = "合同核心义务与风险条款信号" },
        new CensusPresetRecord { PresetId = "doc_decision", Category = "docs", GroupPath = "docs/engineering", DefaultGranularity = "chunk", DisplayName = "架构约束与注意事项", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(必须|严禁|禁止|注意|前提|限制|兼容性|破坏性变更|Deprecated|Breaking)", Description = "官方文档红线约束与废弃说明" },
        new CensusPresetRecord { PresetId = "action_item", Category = "docs", GroupPath = "docs/project", DefaultGranularity = "paragraph", DisplayName = "待办、责任人与里程碑", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(待办|跟进|负责|截止|里程碑|阻塞|风险|结论|排期|验收)", Description = "会议纪要与项目文档行动项" },
        new CensusPresetRecord { PresetId = "paper_claim", Category = "docs", GroupPath = "docs/research", DefaultGranularity = "chunk", DisplayName = "研报/论文结论与指标", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"(实验表明|准确率|召回率|吞吐|延迟|基线|提升|局限性|未来工作|显著)", Description = "论文/研报核心量化结论与局限" },
        new CensusPresetRecord { PresetId = "ops_incident", Category = "ops", GroupPath = "ops/reliability", DefaultGranularity = "chunk", DisplayName = "运维故障与异常信号", IsBuiltIn = true, SkipChineseNoiseFilter = true, Pattern = @"\b(ERROR|FATAL|OutOfMemoryException|TimeoutException|ETXTBSY|HTTP\s*429|HTTP\s*503|Deadlock)\b", Description = "日志与故障复盘核心异常类型" }
    };

    private readonly string _dbPath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SqliteConnection? _conn;

    public SqlitePresetAndCurationRegistry()
    {
        var sysDir = Path.Combine(Directory.GetCurrentDirectory(), "data", "system");
        Directory.CreateDirectory(sysDir);
        _dbPath = Path.Combine(sysDir, "presets.db");
    }

    private async Task EnsureDbAsync(CancellationToken ct)
    {
        if (_conn != null) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_conn != null) return;
            var cs = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
            _conn = new SqliteConnection(cs);
            await _conn.OpenAsync(ct);
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA busy_timeout=5000;
                CREATE TABLE IF NOT EXISTS census_presets (
                    preset_id TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    pattern TEXT NOT NULL,
                    skip_chinese_noise INTEGER NOT NULL DEFAULT 0,
                    description TEXT,
                    updated_at_utc_ms INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS graph_curation_rules (
                    rule_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    kb_id TEXT NOT NULL,
                    rule_type TEXT NOT NULL,
                    source_name TEXT NOT NULL,
                    target_name TEXT,
                    note TEXT,
                    created_at_utc_ms INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_curation_kb ON graph_curation_rules(kb_id);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            foreach (var alter in new[]
            {
                "ALTER TABLE census_presets ADD COLUMN category TEXT NOT NULL DEFAULT 'general';",
                "ALTER TABLE census_presets ADD COLUMN group_path TEXT NOT NULL DEFAULT 'general';",
                "ALTER TABLE census_presets ADD COLUMN default_granularity TEXT NOT NULL DEFAULT 'chapter';",
                "ALTER TABLE census_presets ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1;"
            })
            {
                try { using var ac = _conn.CreateCommand(); ac.CommandText = alter; await ac.ExecuteNonQueryAsync(ct); } catch { }
            }
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<CensusPresetRecord>> ListPresetsAsync(CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        var map = BuiltInPresets.ToDictionary(p => p.PresetId, StringComparer.OrdinalIgnoreCase);
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT preset_id, display_name, pattern, skip_chinese_noise, description, updated_at_utc_ms, category, group_path, default_granularity, enabled FROM census_presets ORDER BY updated_at_utc_ms DESC;";
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetString(0);
                var rec = new CensusPresetRecord
                {
                    PresetId = id,
                    DisplayName = r.GetString(1),
                    Pattern = r.GetString(2),
                    IsBuiltIn = map.ContainsKey(id) && map[id].IsBuiltIn,
                    SkipChineseNoiseFilter = r.GetInt32(3) != 0,
                    Description = r.IsDBNull(4) ? null : r.GetString(4),
                    UpdatedAtUtcMs = r.GetInt64(5),
                    Category = r.IsDBNull(6) ? "general" : r.GetString(6),
                    GroupPath = r.IsDBNull(7) ? "general" : r.GetString(7),
                    DefaultGranularity = r.IsDBNull(8) ? "chapter" : r.GetString(8),
                    Enabled = r.IsDBNull(9) || r.GetInt32(9) != 0
                };
                map[rec.PresetId] = rec;
            }
        }
        finally { _lock.Release(); }
        return map.Values.ToList();
    }

    public async Task<IReadOnlyList<PresetTreeNode>> GetPresetTreeAsync(string? rootPath = null, CancellationToken ct = default)
    {
        var all = await ListPresetsAsync(ct);
        var roots = new Dictionary<string, PresetTreeNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in all)
        {
            var gp = string.IsNullOrWhiteSpace(p.GroupPath) ? p.Category : p.GroupPath.Trim('/');
            if (!string.IsNullOrWhiteSpace(rootPath) && !gp.StartsWith(rootPath.Trim('/'), StringComparison.OrdinalIgnoreCase))
                continue;

            var segs = gp.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) segs = new[] { "general" };

            if (!roots.TryGetValue(segs[0], out var curr))
            {
                curr = new PresetTreeNode { Name = segs[0], Path = segs[0] };
                roots[segs[0]] = curr;
            }

            var accPath = segs[0];
            for (int i = 1; i < segs.Length; i++)
            {
                accPath += "/" + segs[i];
                var next = curr.Children.FirstOrDefault(c => string.Equals(c.Name, segs[i], StringComparison.OrdinalIgnoreCase));
                if (next == null)
                {
                    next = new PresetTreeNode { Name = segs[i], Path = accPath };
                    curr.Children.Add(next);
                }
                curr = next;
            }
            curr.Presets.Add(p);
        }

        return roots.Values.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<CensusPresetRecord?> GetPresetAsync(string presetId, CancellationToken ct = default)
    {
        var all = await ListPresetsAsync(ct);
        return all.FirstOrDefault(p => string.Equals(p.PresetId, presetId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<CensusPresetRecord> UpsertPresetAsync(CensusPresetRecord preset, CancellationToken ct = default)
    {
        var (ok, err) = RegexSafetyValidator.Validate(preset.Pattern);
        if (!ok) throw new ArgumentException(err);
        await EnsureDbAsync(ct);

        preset.PresetId = preset.PresetId.Trim().ToLowerInvariant();
        preset.DisplayName = string.IsNullOrWhiteSpace(preset.DisplayName) ? preset.PresetId : preset.DisplayName.Trim();
        preset.Category = string.IsNullOrWhiteSpace(preset.Category) ? "general" : preset.Category.Trim().ToLowerInvariant();
        preset.GroupPath = string.IsNullOrWhiteSpace(preset.GroupPath) ? preset.Category : preset.GroupPath.Trim('/');
        preset.DefaultGranularity = string.IsNullOrWhiteSpace(preset.DefaultGranularity) ? "chapter" : preset.DefaultGranularity.Trim().ToLowerInvariant();
        preset.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO census_presets (preset_id, display_name, pattern, skip_chinese_noise, description, updated_at_utc_ms, category, group_path, default_granularity, enabled)
                VALUES ($id, $dn, $pat, $sk, $desc, $now, $cat, $gp, $dg, $en)
                ON CONFLICT(preset_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    pattern = excluded.pattern,
                    skip_chinese_noise = excluded.skip_chinese_noise,
                    description = excluded.description,
                    updated_at_utc_ms = excluded.updated_at_utc_ms,
                    category = excluded.category,
                    group_path = excluded.group_path,
                    default_granularity = excluded.default_granularity,
                    enabled = excluded.enabled;
                """;
            cmd.Parameters.AddWithValue("$id", preset.PresetId);
            cmd.Parameters.AddWithValue("$dn", preset.DisplayName);
            cmd.Parameters.AddWithValue("$pat", preset.Pattern);
            cmd.Parameters.AddWithValue("$sk", preset.SkipChineseNoiseFilter ? 1 : 0);
            cmd.Parameters.AddWithValue("$desc", (object?)preset.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", preset.UpdatedAtUtcMs);
            cmd.Parameters.AddWithValue("$cat", preset.Category);
            cmd.Parameters.AddWithValue("$gp", preset.GroupPath);
            cmd.Parameters.AddWithValue("$dg", preset.DefaultGranularity);
            cmd.Parameters.AddWithValue("$en", preset.Enabled ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
        return preset;
    }

    public async Task<bool> DeletePresetAsync(string presetId, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "DELETE FROM census_presets WHERE preset_id = $id;";
            cmd.Parameters.AddWithValue("$id", presetId.Trim().ToLowerInvariant());
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<GraphCurationRuleRecord>> ListCurationRulesAsync(string? kbId = null, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            var list = new List<GraphCurationRuleRecord>();
            using var cmd = _conn!.CreateCommand();
            if (string.IsNullOrWhiteSpace(kbId))
                cmd.CommandText = "SELECT rule_id, kb_id, rule_type, source_name, target_name, note, created_at_utc_ms FROM graph_curation_rules ORDER BY rule_id DESC;";
            else
            {
                cmd.CommandText = "SELECT rule_id, kb_id, rule_type, source_name, target_name, note, created_at_utc_ms FROM graph_curation_rules WHERE kb_id = $kb OR kb_id = '*' ORDER BY rule_id DESC;";
                cmd.Parameters.AddWithValue("$kb", kbId);
            }
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new GraphCurationRuleRecord
                {
                    RuleId = r.GetInt64(0),
                    KnowledgeBaseId = r.GetString(1),
                    RuleType = r.GetString(2),
                    SourceName = r.GetString(3),
                    TargetName = r.IsDBNull(4) ? null : r.GetString(4),
                    Note = r.IsDBNull(5) ? null : r.GetString(5),
                    CreatedAtUtcMs = r.GetInt64(6)
                });
            }
            return list;
        }
        finally { _lock.Release(); }
    }

    public async Task<GraphCurationRuleRecord> AddCurationRuleAsync(GraphCurationRuleRecord rule, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        rule.KnowledgeBaseId = string.IsNullOrWhiteSpace(rule.KnowledgeBaseId) ? "*" : rule.KnowledgeBaseId.Trim();
        rule.RuleType = (rule.RuleType ?? "merge").Trim().ToLowerInvariant();
        rule.SourceName = rule.SourceName.Trim();
        rule.TargetName = rule.TargetName?.Trim();
        rule.CreatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO graph_curation_rules (kb_id, rule_type, source_name, target_name, note, created_at_utc_ms)
                VALUES ($kb, $rt, $src, $tgt, $note, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$kb", rule.KnowledgeBaseId);
            cmd.Parameters.AddWithValue("$rt", rule.RuleType);
            cmd.Parameters.AddWithValue("$src", rule.SourceName);
            cmd.Parameters.AddWithValue("$tgt", (object?)rule.TargetName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$note", (object?)rule.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", rule.CreatedAtUtcMs);
            rule.RuleId = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        finally { _lock.Release(); }
        return rule;
    }

    public async Task<bool> DeleteCurationRuleAsync(long ruleId, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_curation_rules WHERE rule_id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _lock.Release(); }
    }
}

public static class PresetRegistryExtensions
{
    public static IServiceCollection AddDynamicPresetsAndCuration(this IServiceCollection services)
    {
        services.AddSingleton<IPresetAndCurationRegistry, SqlitePresetAndCurationRegistry>();
        return services;
    }
}
