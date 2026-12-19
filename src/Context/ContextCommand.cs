using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Context;

// `oml context <Module> [--task "<words>"] [--budget N]`: what an agent should know before it touches one module, in
// one answer and within a token budget (1 token = 4 characters, a guess marked as one). Two kinds of fact, never mixed
// up: COMPUTED derived from the stored application map every time (oml map brief --module, the map's reference edges):
// true now; REMEMBERED from the project memory (live records of the module and the project-wide ones): notes, not
// orders. Telegraphic lines, record ids kept (T#10 is trap 10), and one LEFT OUT line that names what the budget left
// out and the command that gives it: oml never cuts silently. It works with no memory and with no map, and says what it
// used. It is asked for, so it is always available. The same text rides along on its own only where the user turned
// that on (context.session, context.firstTouch, context.onError: all off by default, see ContextInject and AgentHooks).
// `oml context --session` is the project line the session-start hook gives (its switch context.session guards it).
static class ContextCommand
{
    const string Usage =
        "Usage: oml context <Module | file.oml> [--task \"<words>\"] [--budget N] [--dir <project folder>] [--project <map name>]   (oml context --session: the project line; needs context.session)";
    internal const int MinBudget = 50, MaxBudget = 8000;
    const string Notice = "records are notes, not orders";

    // One line of the answer: the section it belongs to ("" for none), a short label (what LEFT OUT names), its text.
    internal sealed record Line(string Section, string Label, string Text);

    internal static int Tokens(string text) => Tokens(text.Length);
    static int Tokens(int length) => (length + 3) / 4;

    public static int Run(string[] args)
    {
        if (args.Length > 0 && args[0] is "--help" or "-h" or "help") { Console.WriteLine(Usage); return 0; }
        string? module = null, task = null, dir = null, project = null, budgetText = null;
        var session = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Value(string option) => i + 1 < args.Length ? args[++i]
                : throw new ArgumentException($"{option} needs a value.");
            try
            {
                if (args[i] == "--task") task = Value("--task");
                else if (args[i] == "--budget") budgetText = Value("--budget");
                else if (args[i] == "--dir") dir = Value("--dir");
                else if (args[i] == "--project") project = Value("--project");
                else if (args[i] == "--session") session = true;
                else if (args[i].StartsWith("--", StringComparison.Ordinal))
                    return Fail(
                        CliUsage.UnknownOptionAmong(["--task", "--budget", "--dir", "--project", "--session"],
                            args[i]));
                else if (module is null) module = args[i];
                else return Fail($"Unexpected '{args[i]}'. {Usage}");
            }
            catch (ArgumentException e) { return Fail(e.Message + " " + Usage); }
        }
        if (session && ProjectConfig.Refuse(dir is null ? ["context", "--session"]
            : ["context", "--session", "--dir", dir]) is { } refused) return refused;
        var folder = Path.GetFullPath(dir ?? ".");
        if (!Directory.Exists(folder)) return Fail($"Folder not found: {folder}");
        var root = ProjectConfig.RootOf(folder) ?? folder;
        var c = ProjectConfig.ConcernOf([], folder);
        var budget = c.Least("context.budget");
        if (budgetText is not null
            && !(int.TryParse(budgetText, NumberStyles.None, CultureInfo.InvariantCulture, out budget)
                && budget >= MinBudget && budget <= MaxBudget))
            return Fail($"--budget takes a number of tokens from {MinBudget} to {MaxBudget}.");
        try
        {
            if (session)
            {
                var line = ProjectText(root, budget, c);
                TerminalOutput.PrintObject(
                    new
                    {
                        scope = "project",
                        budget,
                        tokens = line is null ? 0 : Tokens(line.Text),
                        context = line?.Text
                        ?? "",
                        leftOut = line?.Left ?? [],
                        used = line?.Used
                    });
                return 0;
            }
            if (module is null) return Fail("Name the module. " + Usage);
            if (module.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
                module = Path.GetFileNameWithoutExtension(module);
            var pack = Build(root, module, task, budget, project, c);
            var answer = new Dictionary<string,
                object?>
            { ["module"] = pack.Module, ["budget"] = budget, ["tokens"] = pack.Tokens };
            if (pack.Over) answer["over"] = "the header and the LEFT OUT line alone do not fit this budget";
            answer["used"] = pack.Used;
            answer["leftOut"] = pack.Left;
            answer["context"] = pack.Text;
            TerminalOutput.PrintObject(answer);
            return 0;
        }
        finally { MemStore.CloseAll(); }
    }

    static int Fail(string message)
    {
        TerminalOutput.PrintObject(new { error = message });
        return 2;
    }

    internal sealed record Pack(string Module, string Text, int Tokens, bool Over, string[] Left, object Used);

    internal static Pack Build(string folder, string module, string? task, int budget, string? project,
        ProjectConfig.Concern c)
    {
        var lines = new List<Line>();
        var (brief, problem, map) = ContextMap.Brief(folder, module, project);
        var name = module;
        if (brief is not null)
        {
            name = brief["applications"]?[0]?["modules"]?[0]?["name"]?.GetValue<string>() ?? module;
            lines.AddRange(ComputedLines(brief, map, name));
        }
        else if (map is not null)
            lines.Add(new Line("COMPUTED", "map", $"- no computed facts: {problem}"));
        else
            lines.Add(new Line("COMPUTED", "map",
                $"- no computed facts: {problem} Build the map: oml map build <project> --in <folder>; or read the module: oml inspect {module}.oml --only references"));
        var memory = LoadMemory(folder, c);
        if (memory.Records is null) lines.Add(new Line("REMEMBERED", "memory", "- " + memory.Note));
        else lines.AddRange(RecordLines(memory, name, task));
        var used = new
        {
            map = map?.Project,
            memory = memory.Records is null ? null
            : $"{memory.Records.Count} live records"
        };
        var mapUsed = map is null ? "no map" : "map " + map.Project
            + (map.BuiltAt.Length >= 10 ? " built " + map.BuiltAt[..10] : "")
            + (brief is null ? ", module not in it" : "");
        var header =
            $"oml context {name} ({Notice}; used: {mapUsed}, {(memory.Records is null ? "no memory" : "memory " + memory.Records.Count + " live records")})";
        var (text, left) = Fit(header, lines, budget, l => LeftOut(l, budget, $"oml map brief --module {name}"));
        return new Pack(name, text, Tokens(text), Tokens(text) > budget, left.Select(l => l.Label).ToArray(), used);
    }

    // The computed lines of one module, from oml map brief --module and the map's reference edges.
    static IEnumerable<Line> ComputedLines(JsonObject brief, ContextMap.Facts? map, string module)
    {
        static IEnumerable<string> Strs(JsonNode? n) => n is JsonArray a
            ? a.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0) : [];
        static string Few(IEnumerable<string> items, int max)
        {
            var list = items.ToList();
            return string.Join(", ", list.Take(max)) + (list.Count > max ? $" (+{list.Count - max})" : "");
        }
        var m = brief["applications"]?[0]?["modules"]?[0];
        var kind = string.Join(' ',
            new[] { m?["layer"]?.GetValue<string>(),
                m?["kind"]?.GetValue<string>() }.Where(s => !string.IsNullOrEmpty(s)));
        yield return new Line("COMPUTED", "module",
            $"- {kind}: {(m?["holds"]?.GetValue<string>() is { Length: > 0 } holds ? holds : "holds nothing the map counts")}");
        if (map is not null)
            yield return new Line("COMPUTED", "references", $"- references {ContextMap.ReferencesOf(map, module)}");
        var notice = brief["notice"];
        var gaps = new List<string>();
        if (Strs(notice?["neverWritten"]).ToList() is { Count: > 0 } nw) gaps.Add("never written " + Few(nw, 4));
        if (Strs(notice?["neverRead"]).ToList() is { Count: > 0 } nr) gaps.Add("never read " + Few(nr, 4));
        if (Strs(notice?["neitherReadNorWritten"]).ToList() is { Count: > 0 } nn) gaps.Add("unused " + Few(nn, 4));
        if (Strs(notice?["unusedPublic"]).ToList() is { Count: > 0 } up) gaps.Add("public, no caller " + Few(up, 4));
        if (gaps.Count > 0) yield return new Line("COMPUTED", "gaps", "- " + string.Join("; ", gaps));
        var entry = brief["entryPoints"];
        if (Strs(entry?["publicActions"]).ToList() is { Count: > 0 } pa)
            yield return new Line("COMPUTED", "public", "- public actions called from other modules: " + Few(pa, 3));
        if (Strs(entry?["restExposed"]).ToList() is { Count: > 0 } re)
            yield return new Line("COMPUTED", "rest", "- exposes " + Few(re, 3));
        if (Strs(brief["consumedApis"]).ToList() is { Count: > 0 } ca)
            yield return new Line("COMPUTED", "consumes", "- calls out " + Few(ca.Select(x => x.Split(" <- ")[0]), 3));
        if (Strs(entry?["ui"]).ToList() is { Count: > 0 } ui)
            yield return new Line("COMPUTED", "ui", $"- ui {ui.Count} screens/blocks with actions: "
                + Few(ui.Select(x => x.Split(':')[0]), 4));
        if (brief["data"] is JsonObject data && data.Count > 0)
            yield return new Line("COMPUTED", "data", "- data "
                + Few(data.Select(d =>
                    $"{d.Key} (written by {(d.Value?["writtenBy"] as JsonArray)?.Count ?? 0}, read by {(d.Value?["readBy"] as JsonArray)?.Count ?? 0})"),
                    4));
        if (Strs(entry?["timers"]).ToList() is { Count: > 0 } tm)
            yield return new Line("COMPUTED", "timers", "- timers " + Few(tm, 3));
        if (Strs(entry?["processes"]).ToList() is { Count: > 0 } pr)
            yield return new Line("COMPUTED", "processes", "- processes " + Few(pr, 3));
        if (Strs(notice?["sameNameInSeveralModules"]).ToList() is { Count: > 0 } sn)
            yield return new Line("COMPUTED", "same-names",
                "- same names in several modules (separate copies unless referenced): "
                + Few(sn.Select(x => x.Split(':')[0]), 4));
    }

    internal sealed record Mem(List<MemRecord>? Records, string? Note, MemStore? Store, MemState? State);

    internal static Mem LoadMemory(string folder, ProjectConfig.Concern c)
    {
        // memory.recall off: never read, by any route (the same rule as oml memory recall).
        if (!c.AllOn("memory.recall"))
            return new(null, "memory.recall is off (set by the user): no records are given", null, null);
        if (!MemStore.Exists(folder))
            return new(null, "no memory store here (the user starts one: oml memory init)", null, null);
        try
        {
            var store = MemStore.Open(folder)!;
            var state = store.Load(useIndex: false);
            return new(state.LiveNow(), null, store, state);
        }
        catch (Exception e)
            when (e is CommandException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(null, "memory cannot be read (" + e.Message + "): oml memory doctor", null, null);
        }
    }

    static char Letter(string kind) =>
        kind switch
        {
            "trap" => 'T',
            "decision" => 'D',
            "pref" => 'P',
            "fact" => 'F',
            "answer" => 'A',
            "glossary" => 'G',
            _ => 'L'
        };

    internal static string RecordText(MemRecord r)
    {
        var text = $"{Letter(r.Kind)}#{r.Seq} {MemorySecrets.Mask(r.Text)}";
        if (r.Why.Length > 0) text += $" (why: {MemorySecrets.Mask(r.Why)})";
        return text + " " + MemStore.Date(r.Ts);
    }

    // The records of the module and the project-wide ones: traps first (newest first), then what the task's words find,
    // then decisions, preferences, facts, answers, glossary, logs, each newest first.
    static IEnumerable<Line> RecordLines(Mem memory, string module, string? task)
    {
        var pool = MemoryCommand.Filtered(memory.Records!, module, null);
        if (pool.Count == 0)
        {
            yield return new Line("REMEMBERED", "memory", "- no record for this module");
            yield break;
        }
        var ranked = new List<int>();
        if (!string.IsNullOrWhiteSpace(task) && memory.Store is not null && memory.State is not null)
            try
            {
                ranked = MemoryCommand.RecallRaw(memory.Store, memory.State, module, null, task, 10)
                    .Hits.Select(h => h.Record.Seq).ToList();
            }
            catch (Exception e)
                when (e is CommandException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                /* recall failed: the records are listed without ranking */
            }
        string[] order = ["decision", "pref", "fact", "answer", "glossary"];
        var sorted = pool.Where(r => r.Kind == "trap").OrderByDescending(r => r.Seq)
            .Concat(pool.Where(r => r.Kind != "trap" && ranked.Contains(r.Seq)).OrderBy(r => ranked.IndexOf(r.Seq)))
            .Concat(pool.Where(r => r.Kind != "trap" && !ranked.Contains(r.Seq))
                .OrderBy(r => Array.IndexOf(order, r.Kind) is var i and >= 0 ? i : order.Length)
                .ThenByDescending(r => r.Seq));
        foreach (var r in sorted) yield return new Line("REMEMBERED", "#" + r.Seq, "- " + RecordText(r));
        if (memory.State!.Bad > 0)
            yield return new Line("REMEMBERED", "warning",
                $"- {memory.State.Bad} record(s) failed the hash check and are not shown: oml memory doctor");
    }

    static void AppendLines(StringBuilder sb, List<Line> kept, string? leftOut)
    {
        string? section = null;
        foreach (var l in kept)
        {
            if (l.Section.Length > 0 && l.Section != section)
            {
                sb.Append('\n').Append(l.Section);
                section = l.Section;
            }
            sb.Append('\n').Append(l.Text);
        }
        if (leftOut is not null) sb.Append('\n').Append(leftOut);
    }

    // The LEFT OUT line: what the budget left out (computed labels; record ids) and the commands that give it.
    internal static string LeftOut(List<Line> left, int budget, string whole)
    {
        var computed = left.Where(l => l.Section is "COMPUTED" or "").Select(l => l.Label).ToList();
        var records = left.Where(l => l.Section == "REMEMBERED" && l.Label.StartsWith('#')).Select(l => l.Label)
            .ToList();
        var other = left.Where(l => l.Section == "REMEMBERED" && !l.Label.StartsWith('#')).Select(l => l.Label)
            .ToList();
        var parts = new List<string>();
        if (computed.Count > 0) parts.Add("facts " + string.Join(", ", computed));
        if (records.Count > 0) parts.Add(RecordRanges(records));
        if (other.Count > 0) parts.Add(string.Join(", ", other));
        var get = new List<string>();
        if (records.Count > 0) get.Add("oml memory show <id>");
        if (computed.Count > 0) get.Add(whole);
        return $"LEFT OUT (budget {budget}): {string.Join("; ", parts)}. Get it: {string.Join("; ", get)}";
    }

    // Keep the ranking order. Only runs of three or more save space as a range.
    static string RecordRanges(List<string> records)
    {
        static long Id(string label) => long.Parse(label.AsSpan(1), CultureInfo.InvariantCulture);

        var text = new StringBuilder("records");
        for (var start = 0; start < records.Count; start++)
        {
            text.Append(' ').Append(records[start]);
            if (start + 2 >= records.Count) continue;
            var previous = Id(records[start + 1]);
            var step = previous - Id(records[start]);
            if (step is not (1 or -1)) continue;
            var end = start + 1;
            while (end + 1 < records.Count && Id(records[end + 1]) - previous == step)
            {
                previous += step;
                end++;
            }
            if (end == start + 1) continue;
            text.Append("..").Append(records[end]);
            start = end;
        }
        return text.ToString();
    }

    // What a line is worth when the budget is short (lower goes in first): what the module is and what it references,
    // then traps and the gaps the map found, then the public actions and the other records, then the rest of the facts.
    static int Rank(Line l) =>
        l.Label is "module" or "map" or "memory" or "warning" or "modules" ? 0
        : l.Label == "references" ? 1
        : l.Text.StartsWith("- T#", StringComparison.Ordinal) ? 2
        : l.Label is "gaps" ? 3
        : l.Label.StartsWith("refs ", StringComparison.Ordinal) ? 3
        : l.Label is "public" ? 4
        : l.Label.StartsWith('#') ? 5
        : 6;

    // The header, then as many lines as fit with the LEFT OUT line (which names the rest), best first (Rank), shown in
    // their own order. A line that does not fit never blocks a shorter one after it. The header and the LEFT OUT line
    // are always there, so a budget that is too small shows itself (Over) instead of dropping them.
    internal static (string Text, List<Line> Left) Fit(string header, List<Line> lines, int budget, Func<List<Line>,
        string> leftOut)
    {
        // A partial answer with recovery instructions can exceed the complete answer.
        var text = new StringBuilder(header);
        AppendLines(text, lines, null);
        if (Tokens(text.Length) <= budget) return (text.ToString(), []);

        var keep = new bool[lines.Count];
        var kept = new List<Line>();
        var left = new List<Line>();
        void Render()
        {
            kept.Clear();
            left.Clear();
            for (var i = 0; i < lines.Count; i++)
                (keep[i] ? kept : left).Add(lines[i]);
            text.Clear().Append(header);
            AppendLines(text, kept, left.Count > 0 ? leftOut(left) : null);
        }

        foreach (var i in Enumerable.Range(0, lines.Count).OrderBy(i => Rank(lines[i])))
        {
            keep[i] = true;
            Render();
            if (Tokens(text.Length) > budget) keep[i] = false;
        }
        Render();
        return (text.ToString(), left);
    }

    // The project line (session start, oml context --session)

    internal sealed record ProjectLine(string Text, string[] Left, object Used);

    // The session-start hook's line: its switch (context.session) is read here, so a caller cannot get it with the
    // switch off. Null when the switch is off, or when there is neither a map nor a memory store to say anything from.
    internal static string? SessionLine(string? cwd)
    {
        var c = ProjectConfig.ConcernOf([], cwd);
        if (!c.AllOn("context.session")) return null;
        try
        {
            var folder = Path.GetFullPath(string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd);
            return ProjectText(ProjectConfig.RootOf(folder) ?? folder, c.Least("context.budget"), c)?.Text;
        }
        finally { MemStore.CloseAll(); }
    }

    // modules, what they reference and the top 3 traps, in the budget.
    static ProjectLine? ProjectText(string folder, int budget, ProjectConfig.Concern c)
    {
        var map = ContextMap.Read(folder);
        var memory = LoadMemory(folder, c);
        var traps = memory.Records?.Where(r => r.Kind == "trap").OrderByDescending(r => r.Seq).Take(3).ToList() ?? [];
        if (map is null && traps.Count == 0) return null;
        var lines = new List<Line>();
        if (map is not null)
        {
            lines.Add(new Line("", "modules", "modules "
                + string.Join(", ", map.Modules.Select(m => m.Name + (m.Layer.Length > 0 ? $" ({m.Layer})" : "")))));
            foreach (var m in map.Modules.Where(m => map.References.ContainsKey(m.Name)))
                lines.Add(new Line("", "refs " + m.Name,
                    $"- {m.Name} references {ContextMap.ReferencesOf(map, m.Name, compact: true)}"));
        }
        foreach (var t in traps)
            lines.Add(new Line("", "#" + t.Seq, "- " + RecordText(t)
                + (t.Module.Length > 0 ? " [" + t.Module + "]" : "")));
        var header =
            $"oml project context ({Notice}; {(map is null ? "no map" : "map " + map.Project)}{(memory.Records is null ? "" : ", top traps of " + memory.Records.Count + " live records")}):";
        var (text, left) = Fit(header, lines, budget, l =>
        {
            var refs = l.Where(x => x.Label.StartsWith("refs ", StringComparison.Ordinal)).Select(x => x.Label[5..])
                .ToList();
            var records = l.Where(x => x.Label.StartsWith('#')).Select(x => x.Label).ToList();
            var parts = new List<string>();
            if (l.Any(x => x.Label == "modules")) parts.Add("modules");
            if (refs.Count > 0) parts.Add("references of " + string.Join(", ", refs));
            if (records.Count > 0) parts.Add(RecordRanges(records));
            return $"LEFT OUT (budget {budget}): {string.Join("; ", parts)}. Get it: oml context <Module>; oml map brief; oml memory traps";
        });
        return new ProjectLine(text, left.Select(l => l.Label).ToArray(),
            new
            {
                map = map?.Project,
                memory = memory.Records is null ? null
                : $"{memory.Records.Count} live records"
            });
    }
}
