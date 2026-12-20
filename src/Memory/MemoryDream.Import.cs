using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Evolve;
using OmlCli.Map;
using OmlCli.Shared.Search;

namespace OmlCli.Memory;

// `oml memory dream --import`: checks the agent's operations and writes the accepted ones.
static partial class MemoryCommand
{
    static int DreamImport(MemStore store, string file, ModuleCheck modules)
    {
        var ops = ReadDreamOps(file);
        var import = new DreamApplier(store, modules, ops);
        var result = import.Run();
        var output = new Dictionary<string, object?>
        {
            ["dream"] = import.DreamTime,
            ["records"] = store.Count,
            ["summary"] =
                new { submitted = ops.Count, accepted = import.Accepted.Count, rejected = import.Rejected.Count },
            ["accepted"] = import.Accepted,
            ["rejected"] = import.Rejected,
        };
        if (result is not null) output["repaired"] = Repaired(result);
        if (import.Rejected.Count > 0)
            output["next"] =
            "Fix the rejected operations and import only those again, or drop them. The accepted ones are written.";
        if (import.NotChecked)
            output["note"] =
            "elementsChecked false: no module file was found for that module, so its element names were not checked.";
        Print(output);
        return 0;
    }

    static JsonArray ReadDreamOps(string file)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(file),
                documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
        }
        catch (JsonException e)
        {
            throw new CommandException($"{file} is not valid JSON: {e.Message}", 2,
                "Save the operations as a JSON array, as instructions.md shows.");
        }
        catch (FileNotFoundException)
        {
            throw new CommandException($"No operations file at {file}.", 2,
                "Run 'oml memory dream --prepare' first, and save the operations as a JSON array.");
        }
        return node switch
        {
            JsonArray a => a,
            JsonObject obj when obj["ops"] is JsonArray a => a,
            _ => throw new CommandException(
                $"{file} must hold a JSON array of operations: [{{\"op\": \"add\", \"text\": ...}}, {{\"op\": \"retract\", \"id\": 7, \"why\": ...}}].",
                2),
        };
    }

    sealed class DreamApplier(MemStore store, ModuleCheck modules, JsonArray ops)
    {
        readonly List<MemRecord> live = [];
        readonly HashSet<int> replaced = [];
        HashSet<int> archived = [];
        HashSet<int> linked = [];
        (long Bytes, string SavedTo)? repaired;

        public List<object> Accepted { get; } = [];
        public List<object> Rejected { get; } = [];
        public bool NotChecked { get; private set; }
        public string DreamTime { get; private set; } = "";

        static string Str(JsonObject? o, string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s)
            ? s.Trim() : "";
        static string[] List(JsonObject? o, string k) => o?[k] switch
        {
            JsonArray a => a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "")
                .Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            JsonValue v when v.TryGetValue<string>(out var s) => SplitList(s),
            _ => [],
        };
        static int Id(JsonObject? o, string k)
        {
            if (o?[k] is not JsonValue v) return -1;
            if (v.TryGetValue<int>(out var n)) return n >= 0 ? n
                : throw new CommandException($"{k} {n} is not a record id.");
            return v.TryGetValue<string>(out var s) ? ParseId(s)
                : throw new CommandException($"{k} must be a record id, such as 12.");
        }

        public (long Bytes, string SavedTo)? Run()
        {
            // Element names are read before the lock: inspect takes seconds, and other writers wait for the lock.
            foreach (var o in ops.OfType<JsonObject>()
                .Where(o => string.Equals(Str(o, "op"), "add", StringComparison.OrdinalIgnoreCase)))
                modules.Missing(MemoryFormat.Sanitize(Str(o, "module")), List(o, "elements"));

            return store.WithWriteLock(Apply);
        }

        (long Bytes, string SavedTo)? Apply()
        {
            DreamTime = MemoryFormat.Iso(Evidence.Now);
            var state = store.Load(useIndex: true);
            archived = state.Archived;
            linked = MemoryLinks.LinkedIds(store);
            live.AddRange(state.LiveNow());
            replaced.UnionWith(state.Replaced.Keys);
            for (var i = 0; i < ops.Count; i++) ApplyOne(i, ops[i] as JsonObject);
            var mark = ReadMark(store);
            WriteMark(store, mark with { Last = DreamTime, Records = store.Count });
            return repaired;
        }

        void ApplyOne(int i, JsonObject? o)
        {
            var op = Str(o, "op").ToLowerInvariant();
            var text = MemoryFormat.Sanitize(Str(o, "text"));
            void Reject(string reason) => Rejected.Add(new { index = i, op = Opt(op), text = Opt(M(text)), reason });
            try
            {
                if (o is null) { Reject("not a JSON object"); return; }
                var why = MemoryFormat.Sanitize(Str(o, "why"));
                if (op == "retract") Retract(i, o, op, why, Reject);
                else if (op == "add") Add(i, o, op, text, why, Reject);
                else Reject("op must be add or retract");
            }
            catch (CommandException e) { Reject(e.Message.TrimEnd('.')); }
        }

        MemRecord Target(int id)
        {
            if (archived.Contains(id)) throw new CommandException($"restore archived record {id} first");
            if (linked.Contains(id))
                throw new CommandException($"record {id} is linked. Review it with 'oml memory inspect {id}' before editing it directly");
            var t = store.ReadAt(id) ?? throw new CommandException($"no record {id}");
            if (t.Kind == MemoryFormat.Retract) throw new CommandException($"record {id} is a retraction");
            if (replaced.Contains(id)) throw new CommandException($"record {id} is already retracted or superseded");
            return t;
        }

        void Retract(int i, JsonObject o, string op, string why, Action<string> reject)
        {
            var id = Id(o, "id");
            if (id < 0) { reject("no id: give the record to retract"); return; }
            if (why.Length == 0) { reject("no why: say why the record is no longer true"); return; }
            CheckFields(why, "", null, [], [], "dream");
            var target = Target(id);
            var record = store.Retract(id, why, "dream", out var cut);
            repaired ??= cut;
            replaced.Add(id);
            live.RemoveAll(r => r.Seq == id);
            Accepted.Add(new { index = i, op, id = record.Seq, retracted = id });
        }

        void Add(int i, JsonObject o, string op, string text, string why, Action<string> reject)
        {
            if (text.Length == 0) { reject("no text"); return; }
            var module = MemoryFormat.Sanitize(Str(o, "module"));
            var elements = List(o, "elements");
            var tags = List(o, "tags").Select(t => t.ToLowerInvariant()).ToArray();
            var kind = Str(o, "kind").ToLowerInvariant();
            if (kind.Length > 0 && !MemoryFormat.Kinds.Contains(kind))
            {
                reject($"kind must be one of: {string.Join(", ", MemoryFormat.Kinds)}");
                return;
            }
            CheckFields(text, why, module.Length == 0 ? null : module, elements, tags, "dream");
            var supersedes = Id(o, "supersedes");
            var target = supersedes >= 0 ? Target(supersedes) : null;
            if (kind.Length == 0) kind = target?.Kind ?? "fact";
            var same = live.FirstOrDefault(r => r.Seq != supersedes
                && string.Equals(r.Module, module, StringComparison.OrdinalIgnoreCase) && Norm(r.Text) == Norm(text));
            if (same is not null) { reject($"the same text is live in record {same.Seq}"); return; }
            var gone = modules.Missing(module, elements);
            if (gone is { Count: > 0 })
            {
                reject(
                    $"element {string.Join(", ", gone.Select(M))} is not in {modules.FileName(module) ?? "the --module files"}");
                return;
            }
            var written = store.Add(text, kind, module, elements, tags, why, supersedes, 80, "dream", null, null);
            if (written.Duplicate) { reject($"the same text is live in record {written.Record.Seq}"); return; }
            if (repaired is null && written.RepairedFile is { } torn) repaired = (written.RepairedBytes, torn);
            var record = MemStore.Of(written.Record);
            if (supersedes >= 0) { replaced.Add(supersedes); live.RemoveAll(r => r.Seq == supersedes); }
            live.Add(record);
            var unverified = elements.Length > 0 && gone is null;
            NotChecked |= unverified;
            Accepted.Add(
                new
                {
                    index = i,
                    op,
                    id = record.Seq,
                    superseded = supersedes >= 0 ? supersedes : (int?)null,
                    text = M(text),
                    elementsChecked = unverified ? false : (bool?)null
                });
        }
    }
}
