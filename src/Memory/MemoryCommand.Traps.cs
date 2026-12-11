using System.Globalization;
using OmlCli.Cli;


namespace OmlCli.Memory;

static partial class MemoryCommand
{
    // The live trap records. With --command, only those the command may run into (MemoryTraps), best first; the module
    // is
    // --module, else the first module file in the command. Read only, and it never blocks: a hook decides what to do.
    static int Traps(string[] args)
    {
        var o = Parse(args, ["--command", "--module", "--top", "--dir"], []);
        if (o.Words.Count > 0)
            throw new CommandException($"Unexpected '{o.Words[0]}'. Give the command with --command \"<command>\".", 2,
                "Usage: oml memory traps [--command \"<command>\"] [--module <Name>] [--top N]");
        var (folder, module) = Where(o);
        var command = o.Get("--command");
        if (command is not null && command.Trim().Length == 0)
            throw new CommandException("--command is empty.", 2, "Usage: oml memory traps --command \"<command>\"");
        if (command is not null) module ??= MemoryTraps.ModuleOf(command);
        var top = ParseTop(o, command is null ? int.MaxValue : TrapsShown, command is null ? MaxList : MaxTop);
        var state = OpenStore(folder).Load(useIndex: true);
        var pool = Filtered(state.LiveNow(), module, "trap");
        var result = new Dictionary<string, object?> { ["notice"] = Notice };
        if (command is null)
        {
            result["total"] = pool.Count;
            result["traps"] = pool.OrderByDescending(r => r.Seq).Take(top).Select(r => Brief(r)).ToArray();
        }
        else
        {
            var found = MemoryTraps.Find(pool, command, module);
            result["command"] = MemorySecrets.Mask(MemoryFormat.Sanitize(command));
            if (module is not null) result["module"] = module;
            result["checked"] = pool.Count;
            result["traps"] = found.Take(top).Select(m => new
            {
                id = m.Trap.Seq,
                module = Opt(M(m.Trap.Module)),
                elements = MA(m.Trap.Elements),
                date = MemStore.Date(m.Trap.Ts),
                text = MemorySecrets.Mask(m.Trap.Text),
                why = Opt(MemorySecrets.Mask(m.Trap.Why)),
                matched = MA(m.Matched),
            }).ToArray();
            if (found.Count > 0)
                result["hint"] =
                "Known traps may apply to this command. Read them before you run it. The match is by words, so a trap may not fit.";
        }
        if (TamperWarning(state) is { } warning) result["warning"] = warning;
        Print(result);
        return 0;
    }

    const string PackLeftOut =
        "pack is lossy by design. It leaves out: the date, status, confidence, source and tags of every record; wording (in telegraphic and ultradense, "
        + "filler such as \"User confirmed that\" and the articles the, a, an; ultradense also shortens a few phrases; lossless keeps every word of the text and the reason); "
        + "the reason (why) of a record when --no-why is given or the budget is short; records that merge as near-duplicates (only one is shown, the others are named in cited); "
        + "records and traps that do not fit --budget (at most 2 traps are shown); and every record below the 10 best. Names of modules, elements and every number and limit are kept. "
        + "For the whole record: oml memory show <id>.";

    // The best records for a question, packed into a token budget by the engine's compressor (merge near-duplicates,
    // drop filler, group by module, cut to the budget). Meant for the context of an agent that must stay small; recall
    // is the whole answer.
    static int Pack(string[] args)
    {
        var o = Parse(args, ["--module", "--kind", "--budget", "--level", "--dir"], ["--no-why", "--no-traps"]);
        var query = o.Text;
        if (query.Length == 0)
            throw new CommandException("Give the question in words.", 2,
                "Usage: oml memory pack \"<question>\" [--module <Name>] [--budget N]");
        var (folder, module) = Where(o);
        var kind = CheckKind(o);
        var budget = 250;
        if (o.Get("--budget") is { } b
            && !(int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out budget) && budget >= 32
                && budget <= 8000))
            throw new CommandException("--budget takes a number of tokens from 32 to 8000.", 2);
        var level = o.Get("--level")?.ToLowerInvariant() switch
        {
            null or "telegraphic" => OmlMemory.Models.CompressionLevel.Telegraphic,
            "lossless" => OmlMemory.Models.CompressionLevel.LosslessStructured,
            "ultradense" => OmlMemory.Models.CompressionLevel.UltraDense,
            _ => throw new CommandException("--level is lossless, telegraphic or ultradense.", 2),
        };
        var store = OpenStore(folder);
        var state = store.Load(useIndex: true);
        var searched = Filtered(state.LiveNow(), module, kind).Count;
        var result = new Dictionary<string,
            object?>
        { ["notice"] = Notice, ["query"] = query, ["searched"] = searched };
        if (module is not null) result["module"] = module;
        if (searched == 0)
        {
            result["context"] = "";
            result["hint"] = "No live record" + (module is null ? "." : $" for {module}. Try without --module.");
        }
        else
        {
            var packed =
                store.Use(e =>
                    e.RecallPacked(query,
                        new OmlMemory.Models.PackOptions(budget, level, !o.Has("--no-why"), !o.Has("--no-traps")),
                        module, kind));
            result["context"] = packed.Context;
            result["records"] = packed.IncludedHits;
            result["traps"] = packed.IncludedTraps;
            result["merged"] = packed.DeduplicatedCount;
            result["cited"] = packed.CitedSeqs;
            result["tokens"] =
                new
                {
                    packed = packed.CompressedEstimatedTokens,
                    whole = packed.RawEstimatedTokens,
                    saved = packed.CompressionRatio
                };
            result["names"] = new { kept = packed.EntityRetentionRate };
            if (packed.IncludedHits == 0 && packed.IncludedTraps == 0)
                result["hint"] =
                "No record matches. Do not assume the project has no rule on this: go on with the safest option and say what you assumed.";
        }
        result["leftOut"] = PackLeftOut;
        if (TamperWarning(state) is { } warning) result["warning"] = warning;
        Print(result);
        return 0;
    }

    // The entities (elements, modules, identifiers in the text) that share live records with one entity, up to --depth
    // hops away, with the records that connect them: a map of what to read before changing it.
    static int Graph(string[] args)
    {
        var o = Parse(args, ["--depth", "--dir"], []);
        if (o.Words.Count != 1)
            throw new CommandException("Give one entity: a module, an element or an identifier.", 2,
                "Usage: oml memory graph <Entity> [--depth 1-3]");
        var depth = 2;
        if (o.Get("--depth") is { } d
            && !(int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out depth) && depth >= 1
                && depth <= 3))
            throw new CommandException("--depth takes a number from 1 to 3.", 2);
        var (folder, _) = Where(o);
        var store = OpenStore(folder);
        var state = store.Load(useIndex: true);
        var entity = o.Words[0];
        var neighbors = store.Use(e => e.GraphNeighbors(entity, depth));
        var result = new Dictionary<string, object?>
        {
            ["notice"] = Notice,
            ["entity"] = M(entity),
            ["depth"] = depth,
            ["neighbors"] =
                neighbors.Select(n =>
                    new
                    {
                        entity = M(n.Entity),
                        hops = n.Hops,
                        records = n.SupportingSeqs,
                        score = Math.Round(n.Score, 3)
                    }).ToArray(),
        };
        var named = state.LiveNow()
            .Count(r => string.Equals(r.Module, entity, StringComparison.OrdinalIgnoreCase)
                || r.Elements.Contains(entity, StringComparer.OrdinalIgnoreCase));
        if (neighbors.Count == 0)
            result["hint"] = named == 0
                ? "No live record names this entity. Names are matched whole: Orders_CS, not Orders."
                : $"{named} live record(s) name it and none of them names another entity. Read them with: oml memory recall \"{entity}\"";
        else result["hint"] = "records: the live records that connect it; read them with oml memory show <id>.";
        if (TamperWarning(state) is { } warning) result["warning"] = warning;
        Print(result);
        return 0;
    }

    // A short brief for the next agent, from the live records: the latest task, the staged files and the open
    // questions (records with the tags task, staged and question), then the newest other records. Read only.
    static int Handoff(string[] args)
    {
        var o = Parse(args, ["--module", "--dir", "--top"], []);
        if (o.Words.Count > 0)
            throw new CommandException($"Unexpected '{o.Words[0]}'.", 2, "Usage: oml memory handoff [--module <Name>]");
        var (folder, module) = Where(o);
        var top = ParseTop(o, 6, MaxTop);
        var store = OpenStore(folder);
        var state = store.Load(useIndex: true);
        var live = Filtered(state.LiveNow(), module, null).OrderByDescending(r => r.Seq).ToList();
        var task = live.FirstOrDefault(r => r.Tags.Contains("task"));
        var staged = live.Where(r => r.Tags.Contains("staged")).ToList();
        var open = live.Where(r => r.Tags.Contains("question")).ToList();
        var used = new HashSet<int>(staged.Concat(open).Select(r => r.Seq));
        if (task is not null) used.Add(task.Seq);
        var recent = live.Where(r => !used.Contains(r.Seq) && r.Kind != "glossary").Take(top).ToList();
        var result = new Dictionary<string, object?>
        {
            ["notice"] = Notice,
            ["task"] = task is null ? null
                : new { id = task.Seq, date = MemStore.Date(task.Ts), text = MemorySecrets.Mask(task.Text) },
            ["staged"] = staged.Select(r => new { id = r.Seq, text = MemorySecrets.Mask(r.Text) }).ToArray(),
            ["open"] = open.Select(r => new { id = r.Seq, text = MemorySecrets.Mask(r.Text) }).ToArray(),
            ["recent"] = recent.Select(r => Brief(r, withWhy: false)).ToArray(),
        };
        result["write"] = Write;
        if (task is null && staged.Count == 0 && open.Count == 0 && recent.Count == 0)
            result["hint"] = "No live record yet.";
        else if (task is null)
            result["hint"] =
            "No record is tagged task. Write one at the end of a task: oml memory add \"<what is being built>\" --kind log --tags task";
        if (TamperWarning(state) is { } warning) result["warning"] = warning;
        if (EndOfDayNudge(store, state.Total) is { } nudge) result["endOfDay"] = nudge;
        Print(result);
        return 0;
    }
}
