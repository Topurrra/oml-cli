using OmlDoc.Package;

namespace OmlDoc.Shared;

/// Style-chain traversal: walk a parent (basedOn) chain child-to-root.
/// A cycle is a hard error - recovery never weakens safety.
public sealed class StyleChains<TDef>
{
    private readonly Dictionary<string, (TDef Def, string? Parent)> _raw = new(StringComparer.Ordinal);

    public void Insert(string id, TDef def, string? parent) => _raw[id] = (def, parent);

    public TDef? Definition(string id) => _raw.TryGetValue(id, out var e) ? e.Def : default;

    /// Walk a chain child-to-root, visiting each definition until visit
    /// returns non-null. Unknown ids end the walk (a dangling reference is
    /// producer sloppiness, not fatal); a cycle hard-fails.
    public T? Walk<T>(string id, Func<TDef, T?> visit)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = _raw.ContainsKey(id) ? id : null;
        while (cursor is not null)
        {
            if (!visited.Add(cursor))
                throw ConvertException.Malformed($"style inheritance cycle at {PathResolver.DebugQuote(cursor)}");
            var (def, parent) = _raw[cursor];
            if (visit(def) is { } hit) return hit;
            cursor = parent is not null && _raw.ContainsKey(parent) ? parent : null;
        }
        return default;
    }
}
