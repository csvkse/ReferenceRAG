using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Features.Presets;

namespace ReferenceRAG.Core.Features.Rules;

public sealed class DynamicRuleRecord
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long? ExpectedUpdate { get; set; }
    public string Namespace { get; set; } = string.Empty; // structure.boundary, nlp.stopwords, domain.lexicon, ingest.ignore, search.synonym, ...
    public string RuleId { get; set; } = string.Empty;
    public string ScopeKbId { get; set; } = "*";
    public string GroupPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RuleKind { get; set; } = "regex"; // regex, wordlist, kv_map, json_config
    public string Payload { get; set; } = string.Empty; // regex string, comma-separated wordlist, or JSON
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }
    public int Priority { get; set; } = 100;
    public string? Description { get; set; }
    public long UpdatedAtUtcMs { get; set; }
}

public sealed class RuleRevisionRecord
{
    public long RevisionId { get; set; }
    public string Namespace { get; set; } = string.Empty;
    public string RuleId { get; set; } = string.Empty;
    public string SnapshotJson { get; set; } = "{}";
    public string? OperatorNote { get; set; }
    public long CreatedAtUtcMs { get; set; }
}

public sealed class RuleTreeNode
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public List<RuleTreeNode> Children { get; set; } = new();
    public List<DynamicRuleRecord> Rules { get; set; } = new();
}

public sealed class RuleTestRequest
{
    public string RuleKind { get; set; } = "regex";
    public string Payload { get; set; } = string.Empty;
    public string SampleText { get; set; } = string.Empty;
}

public sealed record RuleTestResult(bool Ok, string? Error, int MatchCount, IReadOnlyList<string> SampleMatches);

public interface IDynamicRuleRegistry
{
    long SnapshotVersion { get; }
    IReadOnlyList<DynamicRuleRecord> GetSnapshot(string? ns = null, string? kbId = null);
    Regex? GetCompiledRegex(string ns, string ruleId);
    Task<IReadOnlyList<RuleTreeNode>> GetRuleTreeAsync(string? ns = null, CancellationToken ct = default);
    Task<DynamicRuleRecord> UpsertAsync(DynamicRuleRecord rule, string? operatorNote = null, CancellationToken ct = default);
    Task<IReadOnlyList<RuleRevisionRecord>> ListRevisionsAsync(string ns, string ruleId, int limit = 20, CancellationToken ct = default);
    Task<DynamicRuleRecord?> RollbackAsync(string ns, string ruleId, long revisionId, CancellationToken ct = default);
    Task<bool> DeleteAsync(string ns, string ruleId, CancellationToken ct = default);
    RuleTestResult TestRule(RuleTestRequest request);
}

internal sealed class ImmutableRuleSnapshot
{
    public long Version { get; init; }
    public IReadOnlyList<DynamicRuleRecord> Rules { get; init; } = Array.Empty<DynamicRuleRecord>();
    public IReadOnlyDictionary<string, Regex> CompiledRegexes { get; init; } = new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 统一动态字典与规则注册中心（独立 data/system/rules.db WAL + 双缓冲不可变快照 O(1) 零锁读 + 版本历史与秒级回滚 + ReDoS 防护）。
/// </summary>
public sealed class SqliteDynamicRuleRegistry : IDynamicRuleRegistry
{
    private static readonly IReadOnlyList<DynamicRuleRecord> BuiltInSeeds = new[]
    {
        // 1. 结构边界规则 (卷/章/代码类方法/合同条款)
        new DynamicRuleRecord { Namespace = "structure.boundary", RuleId = "cn_chapter", GroupPath = "structure/novel", DisplayName = "中文章节标题", RuleKind = "regex", IsBuiltIn = true, Priority = 10, Payload = @"^\s*(第\s*([0-9零〇一二两三四五六七八九十百千万]+)\s*[章节回][^\r\n]{0,40})", Description = "行首中文章节边界" },
        new DynamicRuleRecord { Namespace = "structure.boundary", RuleId = "en_chapter", GroupPath = "structure/novel", DisplayName = "英文章节标题", RuleKind = "regex", IsBuiltIn = true, Priority = 20, Payload = @"^\s*(Chapter\s+(\d+)[^\r\n]{0,40})", Description = "行首英文章节边界" },
        new DynamicRuleRecord { Namespace = "structure.boundary", RuleId = "code_def", GroupPath = "structure/code", DisplayName = "代码类与方法定义", RuleKind = "regex", IsBuiltIn = true, Priority = 10, Payload = @"\b(?:class|interface|record|struct|func|function|def)\s+([A-Za-z_][A-Za-z0-9_]{2,50})", Description = "多语言符号定义边界" },
        new DynamicRuleRecord { Namespace = "structure.boundary", RuleId = "contract_article", GroupPath = "structure/contract", DisplayName = "合同条款编号", RuleKind = "regex", IsBuiltIn = true, Priority = 10, Payload = @"^\s*(第\s*[0-9一二三四五六七八九十百]+\s*条[^\r\n]{0,40})", Description = "法务合同条款边界" },

        // 2. 停用词与白名单
        new DynamicRuleRecord { Namespace = "nlp.stopwords", RuleId = "cn_short_whitelist", GroupPath = "nlp/whitelist", DisplayName = "中文短人名白名单", RuleKind = "wordlist", IsBuiltIn = true, Payload = "凌,大黑,小纯,小龙,小山,小凤,小白,小强,小雪,小月" },

        // 3. 领域词典
        new DynamicRuleRecord { Namespace = "domain.lexicon", RuleId = "contract_risk_words", GroupPath = "domain/contract", DisplayName = "合同风险预警词库", RuleKind = "wordlist", IsBuiltIn = true, Payload = "自动续约,单方解除,概不负责,最终解释权,无条件,连带责任,不可撤销" },
        new DynamicRuleRecord { Namespace = "domain.lexicon", RuleId = "novel_sensory_words", GroupPath = "domain/novel", DisplayName = "小说感官描写词库", RuleKind = "wordlist", IsBuiltIn = true, Payload = "光芒,火焰,冰冷,炽热,震耳,轰鸣,漆黑,耀眼,微风,气息,眼神,声音" },

        // 4. 忽略黑名单与检索同义词
        new DynamicRuleRecord { Namespace = "ingest.ignore", RuleId = "default_code_blacklist", GroupPath = "ingest/code", DisplayName = "默认代码构建产物黑名单", RuleKind = "wordlist", IsBuiltIn = true, Payload = "node_modules,bin,obj,.git,dist,build,target,.next,__pycache__,.venv" },
        new DynamicRuleRecord { Namespace = "search.synonym", RuleId = "default_tech_synonyms", GroupPath = "search/tech", DisplayName = "技术缩写同义词映射", RuleKind = "kv_map", IsBuiltIn = true, Payload = "{\"k8s\":\"kubernetes\",\"pfd\":\"prodfordev\",\"rag\":\"retrieval augmented generation\"}" },

        // 5. 项目根与清单文件识别规则 (Priority < 50 为 Tier1 清单文件，>= 50 为 Tier2 源码入口兜底)
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_dotnet", GroupPath = "project/manifest", DisplayName = "C#/.NET", RuleKind = "wordlist", IsBuiltIn = true, Priority = 10, Payload = "*.sln,*.slnx,*.csproj,*.fsproj", Description = ".NET 解决方案与项目清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_node", GroupPath = "project/manifest", DisplayName = "Node/JS/TS", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "package.json", Description = "Node/前端项目清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_go", GroupPath = "project/manifest", DisplayName = "Go", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "go.mod", Description = "Go 模块清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_python", GroupPath = "project/manifest", DisplayName = "Python", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "pyproject.toml,requirements.txt", Description = "Python 项目清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_java", GroupPath = "project/manifest", DisplayName = "Java", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "pom.xml,build.gradle", Description = "Java/Maven/Gradle 清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_rust", GroupPath = "project/manifest", DisplayName = "Rust", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "cargo.toml", Description = "Rust Cargo 清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "manifest_cpp", GroupPath = "project/manifest", DisplayName = "C/C++", RuleKind = "wordlist", IsBuiltIn = true, Priority = 15, Payload = "cmakelists.txt", Description = "CMake 项目清单" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "entry_dotnet", GroupPath = "project/entrypoint", DisplayName = "C#/.NET", RuleKind = "wordlist", IsBuiltIn = true, Priority = 60, Payload = "program.cs,startup.cs", Description = ".NET 源码入口兜底" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "entry_vue_web", GroupPath = "project/entrypoint", DisplayName = "Vue/Web", RuleKind = "wordlist", IsBuiltIn = true, Priority = 60, Payload = "vite.config.*,vue.config.*,nuxt.config.*,next.config.*,app.vue", Description = "Vue/前端源码入口兜底" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "entry_go", GroupPath = "project/entrypoint", DisplayName = "Go", RuleKind = "wordlist", IsBuiltIn = true, Priority = 60, Payload = "main.go", Description = "Go 源码入口兜底" },
        new DynamicRuleRecord { Namespace = "project.markers", RuleId = "entry_python", GroupPath = "project/entrypoint", DisplayName = "Python", RuleKind = "wordlist", IsBuiltIn = true, Priority = 60, Payload = "main.py,manage.py,app.py", Description = "Python 源码入口兜底" },

        // 6. AI 分析提示词模板 (可在线热调优 + 版本回滚)
        new DynamicRuleRecord { Namespace = "prompt.templates", RuleId = "map_system", GroupPath = "prompt/workflow", DisplayName = "Map 证据提炼系统提示词", RuleKind = "text", IsBuiltIn = true, Priority = 10, Payload = "你是严谨的文档证据分析助手。请严格基于给定片段，围绕分析目标提炼 1~2 句精炼事实摘要（不超过 120 字），严禁编造片段中不存在的信息。", Description = "ai_scoped_analysis Map 阶段默认系统提示词" },
        new DynamicRuleRecord { Namespace = "prompt.templates", RuleId = "reduce_system", GroupPath = "prompt/workflow", DisplayName = "Reduce 有序汇总系统提示词", RuleKind = "text", IsBuiltIn = true, Priority = 10, Payload = "你是严谨的知识库分析专家。请将按顺序排列的分段证据汇总为一份结构清晰、连贯的中文总结（不超过 400 字），并保留关键行号引用。", Description = "ai_scoped_analysis Reduce 阶段默认系统提示词" },

        // 7. 安全脱敏规则
        new DynamicRuleRecord { Namespace = "security.redaction", RuleId = "api_keys", GroupPath = "security/pii", DisplayName = "常见 API Key 脱敏", RuleKind = "regex", IsBuiltIn = true, Priority = 10, Payload = @"\b(sk-[A-Za-z0-9]{16,}|lwt_gw_[A-Za-z0-9]{16,}|ghp_[A-Za-z0-9]{20,})\b", Description = "OpenAI / LWT Gateway / GitHub Token 脱敏" },

        // 8. 入库后缀白名单与品类判定
        new DynamicRuleRecord { Namespace = "ingest.extensions", RuleId = "code_and_manifests", GroupPath = "ingest/extensions", DisplayName = "代码与项目清单后缀白名单", RuleKind = "wordlist", IsBuiltIn = true, Priority = 10, Payload = ".cs,.ts,.js,.mjs,.vue,.go,.py,.rs,.java,.sln,.slnx,.csproj,.json,.yaml,.yml,.toml,.md,.txt,.sql,.proto", Description = "推荐入库的源码与清单后缀" },
        new DynamicRuleRecord { Namespace = "classifier.profile", RuleId = "contract_detector", GroupPath = "classifier/rules", DisplayName = "合同品类判定词", RuleKind = "wordlist", IsBuiltIn = true, Priority = 10, Payload = "甲方,乙方,违约责任,合同编号", Description = "自动判定为 contract 品类的关键词" }
    };

    private readonly string _dbPath;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private SqliteConnection? _conn;
    private volatile ImmutableRuleSnapshot _snapshot = new();
    private long _versionSeq;

    public SqliteDynamicRuleRegistry()
    {
        var sysDir = Path.Combine(Directory.GetCurrentDirectory(), "data", "system");
        Directory.CreateDirectory(sysDir);
        _dbPath = Path.Combine(sysDir, "rules.db");
        InitializeSync();
    }

    public long SnapshotVersion => _snapshot.Version;

    private void InitializeSync()
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
        _conn = new SqliteConnection(cs);
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS dynamic_rules (
                namespace TEXT NOT NULL,
                rule_id TEXT NOT NULL,
                scope_kb_id TEXT NOT NULL DEFAULT '*',
                group_path TEXT NOT NULL DEFAULT '',
                display_name TEXT NOT NULL,
                rule_kind TEXT NOT NULL DEFAULT 'regex',
                payload TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                priority INTEGER NOT NULL DEFAULT 100,
                description TEXT,
                updated_at_utc_ms INTEGER NOT NULL,
                PRIMARY KEY (namespace, rule_id)
            );
            CREATE TABLE IF NOT EXISTS rule_revisions (
                revision_id INTEGER PRIMARY KEY AUTOINCREMENT,
                namespace TEXT NOT NULL,
                rule_id TEXT NOT NULL,
                snapshot_json TEXT NOT NULL,
                operator_note TEXT,
                created_at_utc_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_rule_rev ON rule_revisions(namespace, rule_id, revision_id DESC);
            """;
        cmd.ExecuteNonQuery();
        RebuildSnapshotLocked();
    }

    private void RebuildSnapshotLocked()
    {
        var map = BuiltInSeeds.ToDictionary(r => $"{r.Namespace}:{r.RuleId}", StringComparer.OrdinalIgnoreCase);
        using var cmd = _conn!.CreateCommand();
        cmd.CommandText = "SELECT namespace, rule_id, scope_kb_id, group_path, display_name, rule_kind, payload, enabled, priority, description, updated_at_utc_ms FROM dynamic_rules;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var ns = r.GetString(0);
            var id = r.GetString(1);
            var key = $"{ns}:{id}";
            map[key] = new DynamicRuleRecord
            {
                Namespace = ns,
                RuleId = id,
                ScopeKbId = r.GetString(2),
                GroupPath = r.GetString(3),
                DisplayName = r.GetString(4),
                RuleKind = r.GetString(5),
                Payload = r.GetString(6),
                Enabled = r.GetInt32(7) != 0,
                IsBuiltIn = map.ContainsKey(key) && map[key].IsBuiltIn,
                Priority = r.GetInt32(8),
                Description = r.IsDBNull(9) ? null : r.GetString(9),
                UpdatedAtUtcMs = r.GetInt64(10)
            };
        }

        var ordered = map.Values.OrderBy(x => x.Namespace, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Priority).ThenBy(x => x.RuleId, StringComparer.OrdinalIgnoreCase).ToList();
        var regexes = new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ordered.Where(x => x.Enabled && string.Equals(x.RuleKind, "regex", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                regexes[$"{item.Namespace}:{item.RuleId}"] = new Regex(item.Payload, RegexOptions.Compiled | RegexOptions.Multiline, TimeSpan.FromMilliseconds(250));
            }
            catch { /* invalid regex skipped safely */ }
        }

        // Atomic pointer swap (zero-lock hot-path reads!)
        _snapshot = new ImmutableRuleSnapshot
        {
            Version = Interlocked.Increment(ref _versionSeq),
            Rules = ordered,
            CompiledRegexes = regexes
        };
    }

    public IReadOnlyList<DynamicRuleRecord> GetSnapshot(string? ns = null, string? kbId = null)
    {
        var snap = _snapshot.Rules;
        IEnumerable<DynamicRuleRecord> q = snap;
        if (!string.IsNullOrWhiteSpace(ns))
            q = q.Where(r => string.Equals(r.Namespace, ns.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(kbId))
            q = q.Where(r => r.ScopeKbId == "*" || string.Equals(r.ScopeKbId, kbId.Trim(), StringComparison.OrdinalIgnoreCase));
        return q.ToList();
    }

    public Regex? GetCompiledRegex(string ns, string ruleId)
        => _snapshot.CompiledRegexes.TryGetValue($"{ns}:{ruleId}", out var rx) ? rx : null;

    public Task<IReadOnlyList<RuleTreeNode>> GetRuleTreeAsync(string? ns = null, CancellationToken ct = default)
    {
        var rules = GetSnapshot(ns);
        var roots = new Dictionary<string, RuleTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            var gp = string.IsNullOrWhiteSpace(r.GroupPath) ? r.Namespace.Replace('.', '/') : r.GroupPath.Trim('/');
            var segs = gp.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) segs = new[] { "general" };

            if (!roots.TryGetValue(segs[0], out var curr))
            {
                curr = new RuleTreeNode { Name = segs[0], Path = segs[0] };
                roots[segs[0]] = curr;
            }
            var acc = segs[0];
            for (int i = 1; i < segs.Length; i++)
            {
                acc += "/" + segs[i];
                var next = curr.Children.FirstOrDefault(c => string.Equals(c.Name, segs[i], StringComparison.OrdinalIgnoreCase));
                if (next == null)
                {
                    next = new RuleTreeNode { Name = segs[i], Path = acc };
                    curr.Children.Add(next);
                }
                curr = next;
            }
            curr.Rules.Add(r);
        }
        return Task.FromResult<IReadOnlyList<RuleTreeNode>>(roots.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public async Task<DynamicRuleRecord> UpsertAsync(DynamicRuleRecord rule, string? operatorNote = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.Namespace) || string.IsNullOrWhiteSpace(rule.RuleId))
            throw new ArgumentException("namespace 与 ruleId 不能为空");

        rule.Namespace = rule.Namespace.Trim().ToLowerInvariant();
        rule.RuleId = rule.RuleId.Trim().ToLowerInvariant();
        rule.RuleKind = string.IsNullOrWhiteSpace(rule.RuleKind) ? "regex" : rule.RuleKind.Trim().ToLowerInvariant();
        rule.ScopeKbId = string.IsNullOrWhiteSpace(rule.ScopeKbId) ? "*" : rule.ScopeKbId.Trim();
        rule.GroupPath = string.IsNullOrWhiteSpace(rule.GroupPath) ? rule.Namespace.Replace('.', '/') : rule.GroupPath.Trim('/');
        rule.DisplayName = string.IsNullOrWhiteSpace(rule.DisplayName) ? rule.RuleId : rule.DisplayName.Trim();
        rule.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (rule.RuleKind == "regex")
        {
            var (ok, err) = RegexSafetyValidator.Validate(rule.Payload);
            if (!ok) throw new ArgumentException(err);
        }

        await _writeLock.WaitAsync(ct);
        try
        {
            using var tx = _conn!.BeginTransaction();
            if (rule.ExpectedUpdate is long expected)
            {
                using var check = _conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT updated_at_utc_ms FROM dynamic_rules WHERE namespace=$ns AND rule_id=$id";
                check.Parameters.AddWithValue("$ns", rule.Namespace);
                check.Parameters.AddWithValue("$id", rule.RuleId);
                if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) != expected)
                    throw new System.Data.DBConcurrencyException("规则已变化");
                rule.UpdatedAtUtcMs = Math.Max(expected + 1, rule.UpdatedAtUtcMs);
            }
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO dynamic_rules (namespace, rule_id, scope_kb_id, group_path, display_name, rule_kind, payload, enabled, priority, description, updated_at_utc_ms)
                VALUES ($ns, $id, $kb, $gp, $dn, $rk, $pay, $en, $pri, $desc, $now)
                ON CONFLICT(namespace, rule_id) DO UPDATE SET
                    scope_kb_id = excluded.scope_kb_id,
                    group_path = excluded.group_path,
                    display_name = excluded.display_name,
                    rule_kind = excluded.rule_kind,
                    payload = excluded.payload,
                    enabled = excluded.enabled,
                    priority = excluded.priority,
                    description = excluded.description,
                    updated_at_utc_ms = excluded.updated_at_utc_ms;
                """;
            cmd.Parameters.AddWithValue("$ns", rule.Namespace);
            cmd.Parameters.AddWithValue("$id", rule.RuleId);
            cmd.Parameters.AddWithValue("$kb", rule.ScopeKbId);
            cmd.Parameters.AddWithValue("$gp", rule.GroupPath);
            cmd.Parameters.AddWithValue("$dn", rule.DisplayName);
            cmd.Parameters.AddWithValue("$rk", rule.RuleKind);
            cmd.Parameters.AddWithValue("$pay", rule.Payload ?? string.Empty);
            cmd.Parameters.AddWithValue("$en", rule.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$pri", rule.Priority);
            cmd.Parameters.AddWithValue("$desc", (object?)rule.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", rule.UpdatedAtUtcMs);
            await cmd.ExecuteNonQueryAsync(ct);

            using var rev = _conn.CreateCommand();
            rev.Transaction = tx;
            rev.CommandText = "INSERT INTO rule_revisions (namespace, rule_id, snapshot_json, operator_note, created_at_utc_ms) VALUES ($ns, $id, $js, $note, $now);";
            rev.Parameters.AddWithValue("$ns", rule.Namespace);
            rev.Parameters.AddWithValue("$id", rule.RuleId);
            rev.Parameters.AddWithValue("$js", JsonSerializer.Serialize(rule));
            rev.Parameters.AddWithValue("$note", (object?)operatorNote ?? DBNull.Value);
            rev.Parameters.AddWithValue("$now", rule.UpdatedAtUtcMs);
            await rev.ExecuteNonQueryAsync(ct);

            tx.Commit();
            RebuildSnapshotLocked();
        }
        finally { _writeLock.Release(); }
        return rule;
    }

    public async Task<IReadOnlyList<RuleRevisionRecord>> ListRevisionsAsync(string ns, string ruleId, int limit = 20, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var list = new List<RuleRevisionRecord>();
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT revision_id, namespace, rule_id, snapshot_json, operator_note, created_at_utc_ms FROM rule_revisions WHERE namespace = $ns AND rule_id = $id ORDER BY revision_id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$ns", ns.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$id", ruleId.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 100));
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new RuleRevisionRecord
                {
                    RevisionId = r.GetInt64(0),
                    Namespace = r.GetString(1),
                    RuleId = r.GetString(2),
                    SnapshotJson = r.GetString(3),
                    OperatorNote = r.IsDBNull(4) ? null : r.GetString(4),
                    CreatedAtUtcMs = r.GetInt64(5)
                });
            }
            return list;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<DynamicRuleRecord?> RollbackAsync(string ns, string ruleId, long revisionId, CancellationToken ct = default)
    {
        var revs = await ListRevisionsAsync(ns, ruleId, 100, ct);
        var target = revs.FirstOrDefault(x => x.RevisionId == revisionId);
        if (target == null) return null;
        var restored = JsonSerializer.Deserialize<DynamicRuleRecord>(target.SnapshotJson);
        if (restored == null) return null;
        return await UpsertAsync(restored, $"rollback_to_rev_{revisionId}", ct);
    }

    public async Task<bool> DeleteAsync(string ns, string ruleId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "DELETE FROM dynamic_rules WHERE namespace = $ns AND rule_id = $id;";
            cmd.Parameters.AddWithValue("$ns", ns.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$id", ruleId.Trim().ToLowerInvariant());
            var affected = await cmd.ExecuteNonQueryAsync(ct) > 0;
            if (affected) RebuildSnapshotLocked();
            return affected;
        }
        finally { _writeLock.Release(); }
    }

    public RuleTestResult TestRule(RuleTestRequest req)
    {
        var text = req.SampleText ?? string.Empty;
        if (string.Equals(req.RuleKind, "wordlist", StringComparison.OrdinalIgnoreCase))
        {
            var words = (req.Payload ?? string.Empty).Split(new[] { ',', '，', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var hits = words.Where(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)).ToList();
            return new RuleTestResult(true, null, hits.Count, hits.Take(20).ToList());
        }

        var (ok, err) = RegexSafetyValidator.Validate(req.Payload);
        if (!ok) return new RuleTestResult(false, err, 0, Array.Empty<string>());
        try
        {
            var rx = new Regex(req.Payload, RegexOptions.Multiline, TimeSpan.FromMilliseconds(250));
            var matches = rx.Matches(text).Select(m => m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).ToList();
            return new RuleTestResult(true, null, matches.Count, matches.Take(20).ToList());
        }
        catch (Exception ex)
        {
            return new RuleTestResult(false, ex.Message, 0, Array.Empty<string>());
        }
    }
}

public static class DynamicRuleRegistryExtensions
{
    public static IServiceCollection AddDynamicRuleRegistry(this IServiceCollection services)
    {
        services.AddSingleton<IDynamicRuleRegistry, SqliteDynamicRuleRegistry>();
        return services;
    }
}
