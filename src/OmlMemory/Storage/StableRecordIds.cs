using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

/// <summary>
/// Stable record ids for sharing memory between branches. An id never depends on the local record number,
/// the supersedes link or the hash chain, so it is the same in every copy of the store.
/// </summary>
internal static class StableRecordIds
{
    /// <summary>
    /// Deterministic content id: <c>h1-</c> + 24 hex characters of SHA-256 over the immutable fields
    /// (timestamp, kind, confidence, source, method, scope, tier, validity window, entities, tags, text, why).
    /// Old WAL records without a stored id get exactly this id, so nothing needs migrating.
    /// </summary>
    public static string Derive(MemoryRecord r)
    {
        var sb = new StringBuilder(128 + r.Text.Length + r.Why.Length);
        const char Sep = '\u001f';
        sb.Append(r.TimestampUtc).Append(Sep).Append(r.Kind).Append(Sep)
            .Append(r.Confidence.ToString(CultureInfo.InvariantCulture)).Append(Sep)
            .Append(r.Source).Append(Sep).Append(r.Method).Append(Sep).Append(r.Scope).Append(Sep)
            .Append(((int)r.ScopeTier).ToString(CultureInfo.InvariantCulture)).Append(Sep)
            .Append(r.ValidFrom is { } vf
                ? vf.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)
                : "-").Append(Sep)
            .Append(r.ValidUntil is { } vu
                ? vu.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)
                : "-").Append(Sep);
        foreach (var e in r.Entities) sb.Append(e).Append('\u001e');
        sb.Append(Sep);
        foreach (var t in r.Tags) sb.Append(t).Append('\u001e');
        sb.Append(Sep).Append(r.Text).Append(Sep).Append(r.Why);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()), hash);
        return "h1-" + Convert.ToHexString(hash[..12]).ToLowerInvariant();
    }

    /// <summary>
    /// Final unique ids for records in the given order: the explicit id when stored, else the derived one;
    /// a repeated id gets <c>-2</c>, <c>-3</c>... in order of appearance so two identical records stay distinct.
    /// </summary>
    public static string[] AssignUnique(IReadOnlyList<MemoryRecord> ordered, IReadOnlyList<string?>? explicitIds = null)
    {
        var ids = new string[ordered.Count];
        var seen = new Dictionary<string, int>(ordered.Count, StringComparer.Ordinal);
        for (var i = 0; i < ordered.Count; i++)
        {
            var explicitId = explicitIds is not null ? explicitIds[i] : ordered[i].StableId;
            var baseId = !string.IsNullOrEmpty(explicitId) ? explicitId : Derive(ordered[i]);
            if (seen.TryGetValue(baseId, out var n))
            {
                seen[baseId] = n + 1;
                ids[i] = baseId + "-" + (n + 1).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                seen[baseId] = 1;
                ids[i] = baseId;
            }
        }

        return ids;
    }
}
