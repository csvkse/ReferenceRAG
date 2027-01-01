using System.Security.Cryptography;
using System.Text;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

internal readonly record struct SearchCandidateBudget(int Recall, int Fusion, int Rerank, string Reason)
{
    internal static SearchCandidateBudget Resolve(int k, string mode, bool enabled, string? arm)
    {
        int fusion = enabled ? Math.Min(40, Math.Max(40, 3 * k)) : k;
        var normal = new SearchCandidateBudget(Math.Min(120, Math.Max(40, 5 * k)), fusion,
            enabled ? fusion : 0, "default");
        if (arm is null) return normal;
        if (!enabled || mode != "auto" || k != 10) return normal with { Reason = "control" };
        return arm switch
        {
            "E0" => new(50, 30, 30, arm),
            "E1" => new(120, 30, 30, arm),
            "E2" => new(50, 40, 30, arm),
            "E3" => new(50, 40, 40, arm),
            "E4" => new(120, 40, 40, arm),
            _ => normal with { Reason = "invalid" }
        };
    }
}

// Only the operator can install a short-lived grant in the deployment directory.
// The header carries an opaque ticket, never budget parameters or a permission override.
public sealed class RecallExperiment
{
    internal string Arm { get; }
    private readonly byte[] _salt;

    private RecallExperiment(string arm, byte[] salt) => (Arm, _salt) = (arm, salt);

    public static RecallExperiment? Open(string? ticket)
    {
        if (ticket is not { Length: 64 } || !ticket.All(Uri.IsHexDigit)) return null;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, ".recall-experiment");
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));
            foreach (var line in File.ReadLines(path).Take(5))
            {
                var p = line.Split(' ');
                if (p.Length == 4 && p[0] == digest && p[1] is "E0" or "E1" or "E2" or "E3" or "E4"
                    && long.TryParse(p[2], out long expires) && expires > now && expires <= now + 3600
                    && p[3].Length == 64 && p[3].All(Uri.IsHexDigit))
                    return new(p[1], Convert.FromHexString(p[3]));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal string Tag(string key) =>
        Convert.ToHexString(HMACSHA256.HashData(_salt, Encoding.UTF8.GetBytes(key)).AsSpan(0, 12));

    internal string Snapshot(RecallSnapshot s) => string.Join(";", s.Items.Take(120).Select((x,i) =>
        $"{Tag(s.KnowledgeBaseId + ":" + x.ChunkId)},{i+1},{x.ScoreTrace?.LexicalRank},{x.ScoreTrace?.VectorRank}"));

    internal string Ranking(IReadOnlyList<RecallItem> items) => string.Join(";", items.Take(40).Select((x,i) =>
        FormattableString.Invariant($"{Tag(x.KnowledgeBaseId + ":" + x.ChunkId)},{i+1},{x.ScoreTrace?.RrfContribution},{x.ScoreTrace?.RerankScore}")));
}
