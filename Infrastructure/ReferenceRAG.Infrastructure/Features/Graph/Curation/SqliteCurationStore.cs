using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace ReferenceRAG.Infrastructure.Features.Graph.Curation;

/// <summary>
/// 基于全局目录库 (data/system/catalog.db) 的策展规则、多作用域绑定与渠道路由持久化仓库。
/// </summary>
public sealed class SqliteCurationStore : ICurationStore
{
    private readonly string _dbPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public SqliteCurationStore(string dbPath)
    {
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
    }

    private SqliteConnection CreateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        return conn;
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS curation_rule_groups (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    priority INTEGER NOT NULL DEFAULT 100,
                    channels TEXT NOT NULL DEFAULT '["fts","graph","reader","query"]',
                    target_providers TEXT NOT NULL DEFAULT '["all"]',
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS curation_rules (
                    id TEXT PRIMARY KEY,
                    group_id TEXT NOT NULL,
                    rule_type TEXT NOT NULL,
                    pattern TEXT NOT NULL,
                    canonical_name TEXT,
                    entity_type TEXT,
                    channels TEXT NOT NULL DEFAULT '["inherit"]',
                    target_providers TEXT NOT NULL DEFAULT '["inherit"]',
                    salience INTEGER NOT NULL DEFAULT 100,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    source TEXT NOT NULL DEFAULT 'user',
                    status TEXT NOT NULL DEFAULT 'active',
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_curation_rules_group ON curation_rules(group_id);

                CREATE TABLE IF NOT EXISTS curation_group_bindings (
                    id TEXT PRIMARY KEY,
                    group_id TEXT NOT NULL,
                    scope_type TEXT NOT NULL,
                    kb_id TEXT,
                    document_id TEXT,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_curation_bindings_group ON curation_group_bindings(group_id);

                CREATE TABLE IF NOT EXISTS ner_channel_provider_bindings (
                    id TEXT PRIMARY KEY,
                    channel TEXT NOT NULL,
                    kb_id TEXT,
                    provider_id TEXT NOT NULL DEFAULT 'jieba',
                    fallback_provider_id TEXT DEFAULT 'jieba',
                    config_json TEXT NOT NULL DEFAULT '{}',
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();

            SeedDefaultBaseline(conn);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void SeedDefaultBaseline(SqliteConnection conn)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM curation_rule_groups";
        if (Convert.ToInt32(check.ExecuteScalar()) > 0) return;

        var now = DateTime.UtcNow.ToString("O");
        const string groupId = "grp_default_cn_noise";
        using (var g = conn.CreateCommand())
        {
            g.CommandText = """
                INSERT INTO curation_rule_groups (id, name, description, priority, channels, target_providers, is_enabled, created_at, updated_at)
                VALUES (@id, @name, @desc, 50, @ch, '["all"]', 1, @now, @now);
                INSERT INTO curation_group_bindings (id, group_id, scope_type, kb_id, document_id, created_at)
                VALUES ('bnd_default_global', @id, 'global', NULL, NULL, @now);
                """;
            g.Parameters.AddWithValue("@id", groupId);
            g.Parameters.AddWithValue("@name", "通用中文称谓与切词噪声过滤组");
            g.Parameters.AddWithValue("@desc", "默认全局降噪：屏蔽称谓敬辞、伪方位地名及人名尾部单字动作粘连（不影响 FTS5 原文索引）。");
            g.Parameters.AddWithValue("@ch", JsonSerializer.Serialize(new[] { "graph", "reader", "query" }));
            g.Parameters.AddWithValue("@now", now);
            g.ExecuteNonQuery();
        }

        var defaultStopwords = new[]
        {
            "伯父", "伯母", "仁兄", "令尊", "令爱", "严妈妈", "师兄", "师弟", "师姐", "师妹",
            "上山", "下山", "上马", "下马", "中那", "之极", "之土", "中自", "仰天", "乌龟"
        };
        var defaultSuffixTrims = new[] { "心", "见", "大", "听", "笑", "摇", "忙", "叹", "自", "道", "问", "想" };

        using var tx = conn.BeginTransaction();
        int idx = 1;
        foreach (var word in defaultStopwords)
        {
            using var r = conn.CreateCommand();
            r.Transaction = tx;
            r.CommandText = """
                INSERT INTO curation_rules (id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at)
                VALUES (@id, @gid, 'stopword', @pat, NULL, NULL, '["inherit"]', '["inherit"]', 100, 1, 'system', 'active', @now)
                """;
            r.Parameters.AddWithValue("@id", $"rule_seed_sw_{idx++}");
            r.Parameters.AddWithValue("@gid", groupId);
            r.Parameters.AddWithValue("@pat", word);
            r.Parameters.AddWithValue("@now", now);
            r.ExecuteNonQuery();
        }
        foreach (var affix in defaultSuffixTrims)
        {
            using var r = conn.CreateCommand();
            r.Transaction = tx;
            r.CommandText = """
                INSERT INTO curation_rules (id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at)
                VALUES (@id, @gid, 'affix_trim', @pat, 'suffix', 'person', '["inherit"]', '["jieba"]', 100, 1, 'system', 'active', @now)
                """;
            r.Parameters.AddWithValue("@id", $"rule_seed_af_{idx++}");
            r.Parameters.AddWithValue("@gid", groupId);
            r.Parameters.AddWithValue("@pat", affix);
            r.Parameters.AddWithValue("@now", now);
            r.ExecuteNonQuery();
        }

        // 默认渠道路由
        foreach (var ch in new[] { CurationChannel.Graph, CurationChannel.Reader, CurationChannel.Query })
        {
            using var p = conn.CreateCommand();
            p.Transaction = tx;
            p.CommandText = """
                INSERT INTO ner_channel_provider_bindings (id, channel, kb_id, provider_id, fallback_provider_id, config_json, is_enabled, updated_at)
                VALUES (@id, @ch, NULL, 'jieba', 'jieba', '{}', 1, @now)
                """;
            p.Parameters.AddWithValue("@id", $"npb_default_{ch}");
            p.Parameters.AddWithValue("@ch", ch);
            p.Parameters.AddWithValue("@now", now);
            p.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public async Task<IReadOnlyList<CurationRuleGroup>> GetGroupsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, description, priority, channels, target_providers, is_enabled, created_at, updated_at FROM curation_rule_groups ORDER BY priority DESC, name ASC";
            using var r = cmd.ExecuteReader();
            var list = new List<CurationRuleGroup>();
            while (r.Read())
            {
                list.Add(new CurationRuleGroup(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetInt32(3),
                    ParseList(r.GetString(4)),
                    ParseList(r.GetString(5)),
                    r.GetInt32(6) != 0,
                    r.GetString(7),
                    r.GetString(8)));
            }
            return list;
        }
        finally { _gate.Release(); }
    }

    public async Task<CurationRuleGroup> UpsertGroupAsync(CurationRuleGroup group, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var id = string.IsNullOrWhiteSpace(group.Id) ? $"grp_{Guid.NewGuid():N}"[..16] : group.Id.Trim();
            var now = DateTime.UtcNow.ToString("O");
            var created = string.IsNullOrWhiteSpace(group.CreatedAt) ? now : group.CreatedAt;
            var updated = now;

            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO curation_rule_groups (id, name, description, priority, channels, target_providers, is_enabled, created_at, updated_at)
                VALUES (@id, @name, @desc, @prio, @ch, @prov, @en, @ca, @ua)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    description = excluded.description,
                    priority = excluded.priority,
                    channels = excluded.channels,
                    target_providers = excluded.target_providers,
                    is_enabled = excluded.is_enabled,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@name", group.Name.Trim());
            cmd.Parameters.AddWithValue("@desc", group.Description ?? string.Empty);
            cmd.Parameters.AddWithValue("@prio", group.Priority);
            cmd.Parameters.AddWithValue("@ch", JsonSerializer.Serialize(group.Channels?.Count > 0 ? group.Channels : CurationChannel.All));
            cmd.Parameters.AddWithValue("@prov", JsonSerializer.Serialize(group.TargetProviders?.Count > 0 ? group.TargetProviders : new[] { "all" }));
            cmd.Parameters.AddWithValue("@en", group.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@ca", created);
            cmd.Parameters.AddWithValue("@ua", updated);
            cmd.ExecuteNonQuery();

            return group with { Id = id, CreatedAt = created, UpdatedAt = updated };
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteGroupAsync(string groupId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM curation_group_bindings WHERE group_id = @id;
                DELETE FROM curation_rules WHERE group_id = @id;
                DELETE FROM curation_rule_groups WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", groupId);
            return cmd.ExecuteNonQuery() > 0;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<CurationRuleItem>> GetRulesAsync(string? groupId = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(groupId)
                ? "SELECT id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at FROM curation_rules ORDER BY salience DESC, updated_at DESC"
                : "SELECT id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at FROM curation_rules WHERE group_id = @gid ORDER BY salience DESC, updated_at DESC";
            if (!string.IsNullOrWhiteSpace(groupId))
                cmd.Parameters.AddWithValue("@gid", groupId);

            using var r = cmd.ExecuteReader();
            var list = new List<CurationRuleItem>();
            while (r.Read())
            {
                list.Add(new CurationRuleItem(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    ParseList(r.GetString(6)),
                    ParseList(r.GetString(7)),
                    r.GetInt32(8),
                    r.GetInt32(9) != 0,
                    r.GetString(10),
                    r.GetString(11),
                    r.GetString(12)));
            }
            return list;
        }
        finally { _gate.Release(); }
    }

    public async Task<CurationRuleItem> UpsertRuleAsync(CurationRuleItem rule, CancellationToken ct = default)
    {
        var saved = rule with
        {
            Id = string.IsNullOrWhiteSpace(rule.Id) ? $"rule_{Guid.NewGuid():N}"[..18] : rule.Id.Trim(),
            UpdatedAt = DateTime.UtcNow.ToString("O")
        };
        await UpsertRulesBatchAsync(new[] { saved }, ct);
        return saved;
    }

    public async Task<int> UpsertRulesBatchAsync(IEnumerable<CurationRuleItem> rules, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            int count = 0;
            var now = DateTime.UtcNow.ToString("O");
            foreach (var rule in rules)
            {
                var id = string.IsNullOrWhiteSpace(rule.Id) ? $"rule_{Guid.NewGuid():N}"[..18] : rule.Id.Trim();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO curation_rules (id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at)
                    VALUES (@id, @gid, @rt, @pat, @canon, @etype, @ch, @prov, @sal, @en, @src, @st, @ua)
                    ON CONFLICT(id) DO UPDATE SET
                        group_id = excluded.group_id,
                        rule_type = excluded.rule_type,
                        pattern = excluded.pattern,
                        canonical_name = excluded.canonical_name,
                        entity_type = excluded.entity_type,
                        channels = excluded.channels,
                        target_providers = excluded.target_providers,
                        salience = excluded.salience,
                        is_enabled = excluded.is_enabled,
                        source = excluded.source,
                        status = excluded.status,
                        updated_at = excluded.updated_at
                    """;
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@gid", rule.GroupId);
                cmd.Parameters.AddWithValue("@rt", rule.RuleType.Trim().ToLowerInvariant());
                cmd.Parameters.AddWithValue("@pat", rule.Pattern.Trim());
                cmd.Parameters.AddWithValue("@canon", (object?)rule.CanonicalName?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@etype", (object?)rule.EntityType?.Trim().ToLowerInvariant() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ch", JsonSerializer.Serialize(rule.Channels?.Count > 0 ? rule.Channels : new[] { "inherit" }));
                cmd.Parameters.AddWithValue("@prov", JsonSerializer.Serialize(rule.TargetProviders?.Count > 0 ? rule.TargetProviders : new[] { "inherit" }));
                cmd.Parameters.AddWithValue("@sal", rule.Salience);
                cmd.Parameters.AddWithValue("@en", rule.IsEnabled ? 1 : 0);
                cmd.Parameters.AddWithValue("@src", string.IsNullOrWhiteSpace(rule.Source) ? "user" : rule.Source);
                cmd.Parameters.AddWithValue("@st", string.IsNullOrWhiteSpace(rule.Status) ? CurationRuleRuntimeStatus.Active : rule.Status);
                cmd.Parameters.AddWithValue("@ua", string.IsNullOrWhiteSpace(rule.UpdatedAt) ? now : rule.UpdatedAt);
                cmd.ExecuteNonQuery();
                count++;
            }
            tx.Commit();
            return count;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> DeleteRulesBatchAsync(IEnumerable<string> ruleIds, CancellationToken ct = default)
    {
        var ids = ruleIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return 0;

        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            int affected = 0;
            foreach (var id in ids)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM curation_rules WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                affected += cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return affected;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> MoveRulesToGroupAsync(IEnumerable<string> ruleIds, string targetGroupId, CancellationToken ct = default)
    {
        var ids = ruleIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return 0;

        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            int affected = 0;
            var now = DateTime.UtcNow.ToString("O");
            foreach (var id in ids)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE curation_rules SET group_id = @gid, updated_at = @ua WHERE id = @id";
                cmd.Parameters.AddWithValue("@gid", targetGroupId);
                cmd.Parameters.AddWithValue("@ua", now);
                cmd.Parameters.AddWithValue("@id", id);
                affected += cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return affected;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<CurationGroupBinding>> GetBindingsAsync(string? groupId = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(groupId)
                ? "SELECT id, group_id, scope_type, kb_id, document_id, created_at FROM curation_group_bindings ORDER BY created_at DESC"
                : "SELECT id, group_id, scope_type, kb_id, document_id, created_at FROM curation_group_bindings WHERE group_id = @gid ORDER BY created_at DESC";
            if (!string.IsNullOrWhiteSpace(groupId))
                cmd.Parameters.AddWithValue("@gid", groupId);

            using var r = cmd.ExecuteReader();
            var list = new List<CurationGroupBinding>();
            while (r.Read())
            {
                list.Add(new CurationGroupBinding(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.GetString(5)));
            }
            return list;
        }
        finally { _gate.Release(); }
    }

    public async Task ReplaceGroupBindingsAsync(string groupId, IEnumerable<CurationGroupBinding> bindings, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM curation_group_bindings WHERE group_id = @gid";
                del.Parameters.AddWithValue("@gid", groupId);
                del.ExecuteNonQuery();
            }

            var now = DateTime.UtcNow.ToString("O");
            foreach (var b in bindings)
            {
                var id = string.IsNullOrWhiteSpace(b.Id) ? $"bnd_{Guid.NewGuid():N}"[..16] : b.Id.Trim();
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO curation_group_bindings (id, group_id, scope_type, kb_id, document_id, created_at)
                    VALUES (@id, @gid, @st, @kb, @doc, @ca)
                    """;
                ins.Parameters.AddWithValue("@id", id);
                ins.Parameters.AddWithValue("@gid", groupId);
                ins.Parameters.AddWithValue("@st", b.ScopeType.Trim().ToLowerInvariant());
                ins.Parameters.AddWithValue("@kb", (object?)b.KbId ?? DBNull.Value);
                ins.Parameters.AddWithValue("@doc", (object?)b.DocumentId ?? DBNull.Value);
                ins.Parameters.AddWithValue("@ca", string.IsNullOrWhiteSpace(b.CreatedAt) ? now : b.CreatedAt);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<NerChannelProviderBinding>> GetChannelProvidersAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, channel, kb_id, provider_id, fallback_provider_id, config_json, is_enabled, updated_at FROM ner_channel_provider_bindings ORDER BY channel ASC, kb_id ASC";
            using var r = cmd.ExecuteReader();
            var list = new List<NerChannelProviderBinding>();
            while (r.Read())
            {
                list.Add(new NerChannelProviderBinding(
                    r.GetString(0),
                    r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.GetString(5),
                    r.GetInt32(6) != 0,
                    r.GetString(7)));
            }
            return list;
        }
        finally { _gate.Release(); }
    }

    public async Task<NerChannelProviderBinding> UpsertChannelProviderAsync(NerChannelProviderBinding binding, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var id = string.IsNullOrWhiteSpace(binding.Id)
                ? $"npb_{binding.Channel}_{(string.IsNullOrWhiteSpace(binding.KbId) ? "global" : binding.KbId)}"
                : binding.Id.Trim();
            var now = DateTime.UtcNow.ToString("O");
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ner_channel_provider_bindings (id, channel, kb_id, provider_id, fallback_provider_id, config_json, is_enabled, updated_at)
                VALUES (@id, @ch, @kb, @pid, @fb, @cfg, @en, @ua)
                ON CONFLICT(id) DO UPDATE SET
                    channel = excluded.channel,
                    kb_id = excluded.kb_id,
                    provider_id = excluded.provider_id,
                    fallback_provider_id = excluded.fallback_provider_id,
                    config_json = excluded.config_json,
                    is_enabled = excluded.is_enabled,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@ch", binding.Channel.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("@kb", string.IsNullOrWhiteSpace(binding.KbId) ? DBNull.Value : binding.KbId.Trim());
            cmd.Parameters.AddWithValue("@pid", binding.ProviderId.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("@fb", string.IsNullOrWhiteSpace(binding.FallbackProviderId) ? "jieba" : binding.FallbackProviderId.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("@cfg", string.IsNullOrWhiteSpace(binding.ConfigJson) ? "{}" : binding.ConfigJson);
            cmd.Parameters.AddWithValue("@en", binding.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@ua", now);
            cmd.ExecuteNonQuery();
            return binding with { Id = id, UpdatedAt = now };
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteChannelProviderAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        await EnsureInitializedAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM ner_channel_provider_bindings WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id.Trim());
            return cmd.ExecuteNonQuery() > 0;
        }
        finally { _gate.Release(); }
    }

    private static IReadOnlyList<string> ParseList(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
