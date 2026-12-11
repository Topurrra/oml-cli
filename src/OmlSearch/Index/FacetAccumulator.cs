using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Counts facet values over a match set; merged across segments, then capped into <see cref="FacetResult"/>s.
/// </summary>
internal sealed class FacetAccumulator
{
    public FacetAccumulator(IReadOnlyList<string> fields)
    {
        Fields = fields
            .Select(static f => f.Trim().ToLowerInvariant())
            .Where(static f => f.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Counts = new Dictionary<string, int>[Fields.Length];
        Missing = new int[Fields.Length];
        for (var i = 0; i < Fields.Length; i++)
        {
            Counts[i] = new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }

    public string[] Fields { get; }

    public Dictionary<string, int>[] Counts { get; }

    public int[] Missing { get; }

    public void Add(int field, string? value)
    {
        if (value is null)
        {
            Missing[field]++;
            return;
        }

        var c = Counts[field];
        c[value] = c.GetValueOrDefault(value) + 1;
    }

    public void Merge(FacetAccumulator other)
    {
        for (var i = 0; i < Fields.Length; i++)
        {
            Missing[i] += other.Missing[i];
            foreach (var (v, n) in other.Counts[i])
            {
                Counts[i][v] = Counts[i].GetValueOrDefault(v) + n;
            }
        }
    }

    public List<FacetResult> ToResults(int maxValues)
    {
        maxValues = Math.Max(1, maxValues);
        var results = new List<FacetResult>(Fields.Length);
        for (var i = 0; i < Fields.Length; i++)
        {
            var top = Counts[i]
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                .Take(maxValues)
                .Select(static kv => new FacetValue(kv.Key, kv.Value))
                .ToList();
            results.Add(new FacetResult(Fields[i], top, Counts[i].Count, Missing[i]));
        }

        return results;
    }
}
