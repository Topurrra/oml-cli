using OmlCli.Cli;

namespace OmlCli.Memory;

static class MemoryLinks
{
    const int MaxEvidenceLinks = 4096;

    internal sealed record Endpoint(int Id, string LogicalId, string Revision);
    internal sealed record Edge(Endpoint From, Endpoint To, string Relation, bool Confirmed, string Why, string At);

    internal static bool RelationKnown(string relation) =>
        relation is "supported_by" or "depends_on" or "contradicts" or "related_to";

    internal static string LinkFile(MemStore store) => Path.Combine(store.Dir, "links.v1");

    internal static List<Edge> ReadLinks(MemStore store)
    {
        static bool Invalid(Endpoint? e) => e is null || e.Id < 0 || string.IsNullOrEmpty(e.LogicalId)
            || string.IsNullOrEmpty(e.Revision);
        var links = MemorySidecar.Read<List<Edge>>(LinkFile(store));
        if (links.Count > MaxEvidenceLinks
            || links.Any(e => e is null || Invalid(e.From) || Invalid(e.To) || e.From.Id == e.To.Id
                || !RelationKnown(e.Relation) || e.Why is null || string.IsNullOrEmpty(e.At)
                || e.Confirmed && string.IsNullOrWhiteSpace(e.Why))
            || links.DistinctBy(e => (e.From, e.To, e.Relation)).Count() != links.Count)
            throw MemorySidecar.Damaged(LinkFile(store));
        return links;
    }

    internal static void SaveLinks(MemStore store, List<Edge> links)
    {
        if (links.Count > MaxEvidenceLinks)
            throw new CommandException("Memory link capacity reached. Remove unused links first.", 1);
        MemorySidecar.Save(LinkFile(store), links);
    }

    internal static Endpoint Reference(MemStore store, MemRecord r) => new(r.Seq, store.LogicalId(r), store.Revision(r));

    internal static bool Supports(Edge edge) => edge.Confirmed && edge.Relation == "supported_by";

    internal static bool Circular(List<Edge> links, Edge edge)
    {
        var graph = links.Where(Supports).ToLookup(e => e.From, e => e.To);
        var seen = new HashSet<Endpoint>();
        var todo = new Stack<Endpoint>();
        todo.Push(edge.To);
        while (todo.TryPop(out var next))
        {
            if (next == edge.From) return true;
            if (seen.Add(next))
                foreach (var child in graph[next]) todo.Push(child);
        }
        return false;
    }

    internal static HashSet<int> LinkedIds(MemStore store) =>
        ReadLinks(store).SelectMany(e => new[] { e.From.Id, e.To.Id }).ToHashSet();
}
