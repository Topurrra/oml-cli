using System.Security.Cryptography;
using System.Text.Json;
using OmlCli.Cli;
using OmlMemory.Contradiction;
using OmlSearch.Text;
using static OmlCli.Memory.MemoryLinks;

namespace OmlCli.Memory;

static partial class MemoryCommand
{
    sealed class EvidenceView(MemStore store, MemState? snapshot = null)
    {
        readonly MemState state = snapshot ?? store.Load(useIndex: true);
        public readonly List<Edge> Links = ReadLinks(store);

        public string Validity(Endpoint endpoint)
        {
            var record = store.ReadAt(endpoint.Id);
            if (record is null) return "missing";
            var status = Status(record, state);
            if (status != "live") return status;
            return Reference(store, record) == endpoint ? "live" : "changed";
        }

        public object Source(MemRecord r) => new
        {
            id = r.Seq,
            logicalId = store.LogicalId(r),
            revision = store.Revision(r),
            kind = M(r.Kind),
            module = Opt(M(r.Module)),
            elements = MA(r.Elements),
            tags = MA(r.Tags),
            text = M(r.Text),
            why = Opt(M(r.Why)),
            src = M(r.Src),
            at = r.Ts,
            from = r.From,
            until = r.Until
        };

        public IEnumerable<object> Neighbors(Endpoint anchor)
        {
            var neighbors = Links.Where(e => e.From == anchor || e.To == anchor)
                .Select(e => (Edge: e, Other: e.From == anchor ? e.To : e.From));
            foreach (var (edge, other) in neighbors)
            {
                var status = Validity(other);
                yield return new
                {
                    from = edge.From.Id,
                    to = edge.To.Id,
                    revision = edge.From.Revision,
                    targetRevision = edge.To.Revision,
                    relation = edge.Relation,
                    confirmed = edge.Confirmed,
                    at = edge.At,
                    status,
                    why = status == "live" ? Opt(M(edge.Why)) : null,
                    source = status == "live" ? Source(Need(store, other.Id)) : null
                };
            }
        }

        public IEnumerable<object> Citations(Endpoint anchor)
        {
            var graph = Links.Where(Supports).ToLookup(e => e.From);
            var parents = new Queue<Endpoint>();
            parents.Enqueue(anchor);
            while (parents.TryDequeue(out var parent))
            {
                foreach (var edge in graph[parent])
                {
                    if (Validity(edge.To) != "live") continue;
                    yield return new
                    {
                        from = parent.Id,
                        to = edge.To.Id,
                        why = M(edge.Why),
                        source = Source(Need(store, edge.To.Id))
                    };
                    if (parent == anchor) parents.Enqueue(edge.To);
                }
            }
        }

        public IEnumerable<object> Pairs(MemRecord anchor)
        {
            var reference = Reference(store, anchor);
            var contrary = Links.Where(e => e.Relation == "contradicts" && (e.From == reference || e.To == reference))
                .Select(e => e.From == reference ? e.To : e.From).ToHashSet();
            var terms = TextAnalyzer.Terms(anchor.Text).ToHashSet(StringComparer.Ordinal);
            var detector = MemStore.Options.ContradictionDetector;
            var candidates = state.LiveNow().Where(r => r.Seq != anchor.Seq
                && r.Module.Equals(anchor.Module, StringComparison.OrdinalIgnoreCase));
            foreach (var other in candidates.Reverse())
            {
                var linkedConflict = contrary.Count > 0 && contrary.Contains(Reference(store, other));
                if (!linkedConflict && (other.Kind != anchor.Kind || !other.Elements.SequenceEqual(anchor.Elements)
                    || !other.Tags.SequenceEqual(anchor.Tags))) continue;
                var conflict = linkedConflict
                    || detector.Classify(anchor.Text, other.Text) == ContradictionRelation.Contradiction;
                if (!conflict)
                {
                    var words = TextAnalyzer.Terms(other.Text).ToHashSet(StringComparer.Ordinal);
                    var overlap = words.Count(terms.Contains);
                    var minimum = anchor.Kind is "decision" or "trap" ? 0.85 : 0.7;
                    if (overlap < 2 || overlap < minimum * (terms.Count + words.Count - overlap)) continue;
                }
                // Quote both versions. Even a single changed term can describe another environment.
                var summary = conflict ? null : $"#{anchor.Seq} {M(anchor.Text)} · #{other.Seq} {M(other.Text)}";
                yield return new { conflict, summary, source = Source(other) };
            }
        }
    }

    static object EvidenceDoctor(MemStore store, MemState state)
    {
        var view = new EvidenceView(store, state);
        var links = view.Links;
        return new
        {
            links = links.Count,
            invalid = links.Count(e => view.Validity(e.From) != "live" || view.Validity(e.To) != "live"),
            proposed = links.Count(e => !e.Confirmed),
            confirmed = links.Count(e => e.Confirmed)
        };
    }

    static int Why(string[] args) => ReadEvidence(args, "why");
    static int Inspect(string[] args) => ReadEvidence(args, "inspect");
    static int Consolidate(string[] args) => ReadEvidence(args, "consolidate");

    static int ReadEvidence(string[] args, string action)
    {
        var o = Parse(args, ["--dir", "--top", "--revision", "--version"], []);
        if (o.Words.Count != 1) throw new CommandException($"Usage: oml memory {action} <id> [--top N]", 2);
        var top = ParseTop(o, 5, 20);
        var store = OpenStore(Where(o).Folder);
        return store.WithWriteLock(() =>
        {
            var id = ParseId(o.Words[0]);
            var record = store.RequireCurrent(id, o.Get("--revision") ?? store.Revision(Need(store, id)));
            var anchor = Reference(store, record);
            var view = new EvidenceView(store);
            if (view.Validity(anchor) != "live")
                throw new CommandException($"Record {record.Seq} is not the requested live revision.", 1);
            var rows = action switch
            {
                "why" => view.Citations(anchor),
                "inspect" => view.Neighbors(anchor),
                _ => view.Pairs(record)
            };
            var shown = new List<object>();
            var key = action switch { "why" => "citations", "inspect" => "links", _ => "pairs" };
            var result = new Dictionary<string, object?>
            {
                ["notice"] = Notice,
                ["record"] = view.Source(record),
                [key] = shown,
                ["truncated"] = false
            };
            var budget = 16 * 1024 - 512 - JsonSerializer.SerializeToUtf8Bytes(result).Length;
            if (budget < 0) throw new CommandException("Record exceeds the inspection budget.", 1);
            foreach (var row in rows)
            {
                if (shown.Count >= top || (budget -= JsonSerializer.SerializeToUtf8Bytes(row).Length + 1) < 0)
                {
                    result["truncated"] = true;
                    break;
                }
                shown.Add(row);
            }
            if (action == "why") result["status"] = shown.Count == 0 ? "unknown" : "supported";
            if (action == "consolidate") result["preview"] = true;
            var version = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(result)));
            result["version"] = version;
            result["stale"] = o.Get("--version") is { } supplied && supplied != version;
            Print(result);
            return 0;
        });
    }
}
