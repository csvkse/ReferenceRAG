using System;
using System.Collections.Generic;
using System.IO;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Domain;

public enum DocumentContentProfile
{
    TechDoc = 0,
    Code = 1,
    Narrative = 2,
    StructuredData = 3
}

public interface IDocumentProfileClassifier
{
    DocumentContentProfile Classify(string sourceKey, long sizeBytes = 0);
    bool ShouldRunChineseNer(DocumentContentProfile profile);
}

/// <summary>
/// Microsecond zero-allocation document content profile classifier for hybrid KBs.
/// Routes Code / TechDoc / Narrative / StructuredData without requiring any ML model.
/// </summary>
public sealed class DefaultDocumentProfileClassifier : IDocumentProfileClassifier
{
    public static readonly DefaultDocumentProfileClassifier Default = new();

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".csproj", ".sln", ".props", ".targets",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".go", ".rs", ".java", ".kt", ".kts",
        ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd",
        ".css", ".scss", ".less", ".vue", ".svelte",
        ".rb", ".php", ".swift", ".lua", ".dockerfile"
    };

    private static readonly HashSet<string> StructuredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".yaml", ".yml", ".xml", ".csv", ".tsv", ".toml", ".ini", ".log", ".sql"
    };

    private static readonly HashSet<string> NarrativeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".epub", ".txt"
    };

    public DocumentContentProfile Classify(string sourceKey, long sizeBytes = 0)
    {
        var ext = Path.GetExtension(sourceKey ?? string.Empty);
        if (CodeExtensions.Contains(ext)) return DocumentContentProfile.Code;
        if (StructuredExtensions.Contains(ext)) return DocumentContentProfile.StructuredData;
        if (NarrativeExtensions.Contains(ext)) return DocumentContentProfile.Narrative;
        return DocumentContentProfile.TechDoc;
    }

    public bool ShouldRunChineseNer(DocumentContentProfile profile)
        => profile is DocumentContentProfile.TechDoc or DocumentContentProfile.Narrative;
}

public enum MixedKbPipelineState
{
    Idle = 0,
    Normal = 1,
    HeavyLoad = 2,
    Throttled = 3,
    Degraded = 4
}

/// <summary>
/// Thread-safe FSM governing mixed-KB ingestion load shedding and jitter control.
/// </summary>
public sealed class MixedKbPipelineStateMachine
{
    private readonly object _gate = new();
    private MixedKbPipelineState _state = MixedKbPipelineState.Idle;
    private int _consecutiveSlowCommits;

    public MixedKbPipelineState CurrentState { get { lock (_gate) return _state; } }

    public void BeginJob()
    {
        lock (_gate)
        {
            _state = MixedKbPipelineState.Normal;
            _consecutiveSlowCommits = 0;
        }
    }

    public void OnDocumentStarted(long contentBytes, int activeSearches)
    {
        lock (_gate)
        {
            if (activeSearches > 0 && contentBytes > 512 * 1024)
            {
                _state = MixedKbPipelineState.Throttled;
            }
            else if (contentBytes > 4L * 1024 * 1024)
            {
                _state = MixedKbPipelineState.HeavyLoad;
            }
            else if (_state == MixedKbPipelineState.Idle)
            {
                _state = MixedKbPipelineState.Normal;
            }
        }
    }

    public void OnCommitCompleted(long elapsedMs)
    {
        lock (_gate)
        {
            if (elapsedMs > 500)
            {
                _consecutiveSlowCommits++;
                if (_consecutiveSlowCommits >= 3)
                    _state = MixedKbPipelineState.Throttled;
            }
            else
            {
                _consecutiveSlowCommits = 0;
                if (_state is MixedKbPipelineState.HeavyLoad or MixedKbPipelineState.Throttled)
                    _state = MixedKbPipelineState.Normal;
            }
        }
    }

    public void MarkDegraded()
    {
        lock (_gate) { _state = MixedKbPipelineState.Degraded; }
    }

    public void CompleteJob()
    {
        lock (_gate)
        {
            _state = MixedKbPipelineState.Idle;
            _consecutiveSlowCommits = 0;
        }
    }
}
