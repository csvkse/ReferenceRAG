using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Features.DocumentExtraction.Metadata;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage;
using Xunit;

namespace ReferenceRAG.Tests.KnowledgeBase;

public sealed class DateRangeAndMetadataFilterTests : IDisposable
{
    private readonly string _tempDir;

    public DateRangeAndMetadataFilterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"refr_date_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Extractor_ResolvesThreeTierDatePriority_AndMetadataFields()
    {
        // Tier 1: Frontmatter date with timezone offset (+08:00 -> UTC) overrides path & mtime
        var mdWithFrontmatter = """
            ---
            title: "Tokio 调度器尾延迟分析"
            date: 2026-12-28T08:00:00+08:00
            category: engineering
            source_id: hackernews
            tags: [rust, async, performance]
            ---
            # 正文
            详细分析内容。
            """;
        var mtime = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var rev = $"{mtime.Ticks}_128";

        var meta1 = DocumentMetadataExtractor.Default.Extract(
            mdWithFrontmatter,
            sourceKey: "signals/2026-12-27/note.md",
            sourceRevision: rev);

        Assert.Equal("frontmatter", meta1.DocDateSource);
        Assert.Equal(new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc), meta1.DocDateUtc);
        Assert.Equal("engineering", meta1.Category);
        Assert.Equal("hackernews", meta1.SourceId);
        Assert.Equal("Tokio 调度器尾延迟分析", meta1.Title);
        Assert.NotNull(meta1.Tags);
        Assert.Contains("rust", meta1.Tags);
        Assert.Equal(3, meta1.Tags.Count);
        Assert.Equal(DocumentMetadata.CurrentMetadataVersion, meta1.MetadataVersion);

        // Tier 2: No frontmatter -> Path YYYY-MM-DD (takes last valid calendar date, rejects invalid 2026-02-30)
        var meta2 = DocumentMetadataExtractor.Default.Extract(
            text: "# 普通笔记\n无 Frontmatter。",
            sourceKey: "archive/2025-01-01/signals/2026-12-27/2026-02-30-note.md",
            sourceRevision: rev);

        Assert.Equal("path", meta2.DocDateSource);
        Assert.Equal(new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc), meta2.DocDateUtc);
        Assert.Null(meta2.Category);
        Assert.Null(meta2.SourceId);

        // Tier 3: No frontmatter and no path date -> File UTC mtime from SourceRevision
        var meta3 = DocumentMetadataExtractor.Default.Extract(
            text: "# 无日期笔记",
            sourceKey: "notes/general-brief.md",
            sourceRevision: rev);

        Assert.Equal("mtime", meta3.DocDateSource);
        Assert.Equal(mtime, meta3.DocDateUtc);

        // Malformed / unclosed frontmatter gracefully falls back to path/mtime without throwing
        var malformed = """
            ---
            date: not-a-date
            category: broken
            正文忘记闭合分隔线
            """;
        var meta4 = DocumentMetadataExtractor.Default.Extract(
            text: malformed,
            sourceKey: "signals/2026-12-29/fallback.md",
            sourceRevision: rev);

        Assert.Equal("path", meta4.DocDateSource);
        Assert.Equal(new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc), meta4.DocDateUtc);
    }

    [Fact]
    public void DateRangeFilterNormalizer_ExpandsPureDateToEndOfDay_AndRejectsInvalidInputs()
    {
        var filter = DateRangeFilterNormalizer.Normalize("2026-12-28", "2026-12-28", " engineering ", " hackernews ");
        Assert.Equal(new DateTime(2026, 12, 28, 0, 0, 0, 0, DateTimeKind.Utc), filter.DateFromUtc);
        Assert.Equal(new DateTime(2026, 12, 28, 23, 59, 59, 999, DateTimeKind.Utc), filter.DateToUtc);
        Assert.Equal("engineering", filter.Category);
        Assert.Equal("hackernews", filter.SourceId);

        // dateFrom > dateTo -> ArgumentException
        Assert.Throws<ArgumentException>(() =>
            DateRangeFilterNormalizer.Normalize("2026-12-31", "2026-12-01"));

        // Invalid date string -> ArgumentException
        Assert.Throws<ArgumentException>(() =>
            DateRangeFilterNormalizer.Normalize("not-a-date", null));

        // Invalid calendar date -> ArgumentException
        Assert.Throws<ArgumentException>(() =>
            DateRangeFilterNormalizer.Normalize("2026-02-30", null));
    }

    [Fact]
    public async Task SqliteKnowledgeBaseStore_MigratesLegacySchemaIdempotently()
    {
        var dbPath = Path.Combine(_tempDir, "legacy_kb.db");

        // Create a legacy kb.db without the new metadata columns
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE documents (
                    id TEXT PRIMARY KEY,
                    connector_id TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    locator TEXT,
                    source_revision TEXT,
                    content_hash TEXT NOT NULL,
                    document_version INTEGER NOT NULL DEFAULT 1,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    UNIQUE(connector_id, source_key)
                );
                INSERT INTO documents (id, connector_id, source_key, content_hash, document_version, created_at, updated_at)
                VALUES ('legacy_doc_1', 'conn_1', 'old.md', 'abc', 1, '2025-01-01T00:00:00Z', '2025-01-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var store = new SqliteKnowledgeBaseStore("kb_legacy_mig", dbPath);
        await store.InitializeAsync();
        await store.InitializeAsync(); // Second call must remain idempotent

        using (var verifyConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await verifyConn.OpenAsync();
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var colCmd = verifyConn.CreateCommand())
            {
                colCmd.CommandText = "SELECT name FROM pragma_table_info('documents');";
                using var r = await colCmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) cols.Add(r.GetString(0));
            }

            Assert.Contains("doc_date_utc", cols);
            Assert.Contains("doc_date_epoch_ms", cols);
            Assert.Contains("doc_date_source", cols);
            Assert.Contains("category", cols);
            Assert.Contains("source_id", cols);
            Assert.Contains("metadata_version", cols);

            var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var idxCmd = verifyConn.CreateCommand())
            {
                idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='documents';";
                using var r = await idxCmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) indexes.Add(r.GetString(0));
            }

            Assert.Contains("idx_docs_date_epoch", indexes);
            Assert.Contains("idx_docs_cat_date", indexes);
            Assert.Contains("idx_docs_srcid_date", indexes);
            Assert.Contains("idx_docs_meta_ver", indexes);
        }
    }

    [Fact]
    public async Task SqliteKnowledgeBaseStore_NarrowDateWindow_PreventsFtsStarvation_AndFiltersVectorPool()
    {
        var kbId = $"kb_filter_{Guid.NewGuid():N}";
        var dbPath = Path.Combine(_tempDir, $"{kbId}.db");
        using var store = new SqliteKnowledgeBaseStore(kbId, dbPath);
        await store.InitializeAsync();

        // 1. Seed 120 old 2025 documents with high-frequency term "benchmark" and aligned vector [1, 0, 0, 0]
        var oldVec = new float[] { 1.0f, 0.0f, 0.0f, 0.0f };
        for (int i = 0; i < 120; i++)
        {
            var oldDate = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(i);
            var oldMeta = new DocumentMetadata(
                DocDateUtc: oldDate,
                DocDateEpochMs: new DateTimeOffset(oldDate).ToUnixTimeMilliseconds(),
                DocDateSource: "frontmatter",
                Category: "legacy",
                SourceId: "archive",
                Title: $"Old Benchmark {i}");

            var res = await store.CommitDocumentAsync(new IndexBatch(
                KnowledgeBaseId: kbId,
                ExpectedIndexEpoch: 0,
                ExpectedDocumentVersion: 0,
                ConnectorId: "conn_1",
                SourceKey: $"2025-06-01/old_{i}.md",
                Locator: $"2025-06-01/old_{i}.md",
                SourceRevision: $"old_{i}",
                ContentHash: $"h_old_{i}",
                Chunks: [new ChunkData($"c_old_{i}", 0, $"benchmark benchmark benchmark old report {i}", 10, StartLine: 1, EndLine: 2)],
                Vectors: [oldVec],
                Title: oldMeta.Title,
                Metadata: oldMeta));
            Assert.True(res.Success);
        }

        // 2. Seed 3 target-window 2026-12-28 documents (2 engineering/hackernews, 1 product/github)
        var targetDocs = new[]
        {
            ("2026-12-28/hn_1.md", new DateTime(2026, 12, 28, 6, 15, 0, DateTimeKind.Utc), "engineering", "hackernews", "c_new_1"),
            ("2026-12-28/hn_2.md", new DateTime(2026, 12, 28, 18, 30, 0, DateTimeKind.Utc), "engineering", "hackernews", "c_new_2"),
            ("2026-12-28/gh_1.md", new DateTime(2026, 12, 28, 20, 0, 0, DateTimeKind.Utc), "product", "github", "c_new_3")
        };

        var newVec = new float[] { 0.9f, 0.1f, 0.0f, 0.0f };
        foreach (var (key, dt, cat, src, chunkId) in targetDocs)
        {
            var meta = new DocumentMetadata(
                DocDateUtc: dt,
                DocDateEpochMs: new DateTimeOffset(dt).ToUnixTimeMilliseconds(),
                DocDateSource: "frontmatter",
                Category: cat,
                SourceId: src,
                Title: key);

            var res = await store.CommitDocumentAsync(new IndexBatch(
                KnowledgeBaseId: kbId,
                ExpectedIndexEpoch: 0,
                ExpectedDocumentVersion: 0,
                ConnectorId: "conn_1",
                SourceKey: key,
                Locator: key,
                SourceRevision: key,
                ContentHash: $"h_{chunkId}",
                Chunks: [new ChunkData(chunkId, 0, $"benchmark analysis for {key}", 10, StartLine: 1, EndLine: 2)],
                Vectors: [newVec],
                Title: key,
                Metadata: meta));
            Assert.True(res.Success);
        }

        // 3. Narrow date window lexical recall (pure date inclusive expansion 2026-12-28 -> 23:59:59.999Z)
        var dateOnlyFilter = DateRangeFilterNormalizer.Normalize("2026-12-28", "2026-12-28");
        var lexicalSnap = await store.RecallAsync(new RecallRequest(
            Query: "benchmark",
            TopK: 10,
            UseLexicalTokenizer: true,
            MetadataFilter: dateOnlyFilter));

        Assert.Equal(3, lexicalSnap.Items.Count);
        Assert.All(lexicalSnap.Items, item =>
        {
            Assert.StartsWith("2026-12-28/", item.SourceKey);
            Assert.Equal("frontmatter", item.DocDateSource);
            Assert.NotNull(item.DocDateUtc);
        });

        // 4. Combined date + category + sourceId filter on Vector SIMD pool
        var combinedFilter = DateRangeFilterNormalizer.Normalize("2026-12-28", "2026-12-28", "ENGINEERING", "HackerNews");
        var vectorSnap = await store.RecallAsync(new RecallRequest(
            Query: "benchmark",
            TopK: 10,
            QueryVector: new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            VectorOnly: true,
            MetadataFilter: combinedFilter));

        Assert.Equal(2, vectorSnap.Items.Count);
        Assert.All(vectorSnap.Items, item =>
        {
            Assert.Equal("engineering", item.Category);
            Assert.Equal("hackernews", item.SourceId);
            Assert.StartsWith("2026-12-28/hn_", item.SourceKey);
        });

        // 5. Empty-match date window must short-circuit cleanly with 0 results (no fallback leak)
        var emptyFilter = DateRangeFilterNormalizer.Normalize("2027-01-01", "2027-01-05", "engineering", "hackernews");
        var emptySnap = await store.RecallAsync(new RecallRequest(
            Query: "benchmark",
            TopK: 10,
            QueryVector: new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            MetadataFilter: emptyFilter));
        Assert.Empty(emptySnap.Items);

        // 6. GetDocumentsAsync with metadata filter
        var (docs, total) = await store.GetDocumentsAsync(page: 1, pageSize: 20, metadataFilter: combinedFilter);
        Assert.Equal(2, total);
        Assert.Equal(2, docs.Count);
        Assert.All(docs, d =>
        {
            Assert.Equal("engineering", d.Category);
            Assert.Equal("hackernews", d.SourceId);
        });
    }
}
