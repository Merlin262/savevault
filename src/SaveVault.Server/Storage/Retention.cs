using System.Globalization;

namespace SaveVault.Server.Storage;

public sealed class RetentionPolicy
{
    /// <summary>Os N snapshots mais recentes.</summary>
    public int KeepLast { get; set; } = 10;
    /// <summary>O último snapshot de cada um dos N dias mais recentes que tiveram snapshot.</summary>
    public int KeepDaily { get; set; } = 14;
    public int KeepWeekly { get; set; } = 8;
    public int KeepMonthly { get; set; } = 12;
}

/// <summary>Política no estilo do restic: mantém os últimos N, mais um por dia/semana/mês.</summary>
public static class Retention
{
    public static HashSet<string> SelectToKeep(IEnumerable<(string Id, DateTimeOffset CreatedAt)> snapshots, RetentionPolicy policy)
    {
        var ordered = snapshots.OrderByDescending(s => s.CreatedAt).ToList();
        var keep = new HashSet<string>(StringComparer.Ordinal);
        if (ordered.Count == 0)
            return keep;

        keep.Add(ordered[0].Id); // o mais recente nunca é apagado
        foreach (var s in ordered.Take(policy.KeepLast))
            keep.Add(s.Id);

        KeepPerBucket(ordered, policy.KeepDaily, s => s.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), keep);
        KeepPerBucket(ordered, policy.KeepWeekly, s =>
        {
            var d = s.CreatedAt.UtcDateTime;
            return $"{ISOWeek.GetYear(d)}-W{ISOWeek.GetWeekOfYear(d)}";
        }, keep);
        KeepPerBucket(ordered, policy.KeepMonthly, s => s.CreatedAt.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture), keep);
        return keep;
    }

    private static void KeepPerBucket(
        List<(string Id, DateTimeOffset CreatedAt)> newestFirst, int count,
        Func<(string Id, DateTimeOffset CreatedAt), string> bucketOf, HashSet<string> keep)
    {
        if (count <= 0)
            return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in newestFirst)
        {
            if (seen.Add(bucketOf(s)))
            {
                keep.Add(s.Id);
                if (seen.Count == count)
                    return;
            }
        }
    }
}
