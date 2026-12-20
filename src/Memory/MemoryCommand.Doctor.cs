using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Evolve;
using OmlCli.Shared;


namespace OmlCli.Memory;

static partial class MemoryCommand
{
    static int Doctor(string[] args)
    {
        var o = Parse(args, ["--module", "--dir", "--file"], []);
        if (o.Words.Count > 0)
            throw new CommandException($"Unexpected '{o.Words[0]}'.", 2,
                "Usage: oml memory doctor [--module <file.oml>] [--file <usage.jsonl>]");
        var module = o.Get("--module");
        if (module is not null && !module.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new CommandException("--module for doctor takes a module file (Orders.oml).", 2);
        if (module is not null && !File.Exists(Path.GetFullPath(module)))
            throw new CommandException($"Module file not found: {Path.GetFullPath(module)}", 2);
        var (folder, _) = Where(o);
        var store = OpenStore(folder);
        var (records, problems, total, tail) = store.Scan();
        var state = new MemState { Total = total };
        foreach (var r in records) if (r.Sup >= 0) state.Replaced[r.Sup] = (r.Seq, r.Kind);
        state.Candidates = records.Where(r => r.Kind != MemoryFormat.Retract && !state.Replaced.ContainsKey(r.Seq))
            .ToList();
        state.Lost = records.Where(r => r.Method == MemStore.LegacyCorrupt).Select(r => r.Seq).ToList();
        var notes = new List<string>();
        if (tail > 0)
            notes.Add(
                $"memory.wal ends with a partial frame ({tail} bytes), such as a write cut short. The next 'oml memory add' keeps it in a .torn file and removes it.");
        if (store.Imported > 0 || store.Skipped > 0)
            notes.Add(
                $"{store.Imported} records were read from memory.log into memory.wal (once, on the first open). memory.log is kept as it was, as a backup; oml no longer writes to it."
                + (store.Skipped > 0
                    ? $" {store.Skipped} record(s) of it failed their check and were not imported: each is a retraction of the same number here (method legacy-corrupt: not live, never recalled), so no number moved; the original is in memory.log."
                    : ""));
        var findings = problems.Select(p => (object)new { id = p.Id, problem = p.What }).ToList();
        var missing = new List<object>();
        object? elements = null;
        if (module is not null) elements = CheckModuleElements(module, store, state, notes, missing);
        // Records removed from the end of the file leave no trace in the log. The index remembers how many there were
        // (best effort: a deleted index forgets, and so does a log that was grown again).
        var warnings = new List<string>();
        if (SyncedSeq(store) is { } synced && synced >= total)
            warnings.Add(
                $"memory.wal has {total} records, but the search index was kept in step up to record {synced}. The last {synced + 1 - total} record(s) were removed outside oml, or an older copy of the file was put back. The next recall rebuilds the index; delete .oml/memory/search to do it now.");
        // Tombstones of records that memory.log lost at the import (the engine's legacy import writes a retraction of
        // the place): they are not live, so they are a note, not a failure.
        if (state.Lost.Count > 0)
            notes.Add(
                $"Record(s) {string.Join(", ", state.Lost)} stand for records of memory.log that failed their check at the import (memory.log was changed outside oml). They are not live and recall never returns them. The originals are in memory.log.");
        var torn = store.TornFiles();
        object? evidence = null;
        try
        {
            state.Archived = MemoryRetention.Archived(store);
            state.Candidates.RemoveAll(r => state.Archived.Contains(r.Seq));
            if (File.Exists(MemoryLinks.LinkFile(store))) evidence = EvidenceDoctor(store, state);
        }
        catch (CommandException e) { warnings.Add(e.Message); }
        var ok = problems.Count == 0 && missing.Count == 0 && warnings.Count == 0;
        var suggested = SuggestedTraps(o, store, state);
        var index = store.IndexState();
        Print(new
        {
            ok,
            store = store.WalPath,
            records = total,
            live = state.LiveNow().Count,
            evidence,
            retention = MemoryRetention.Doctor(store),
            bytes = store.Length,
            chain = problems.Count == 0 ? "ok" : "broken",
            firstProblem = problems.Count > 0 ? problems[0].Id : (int?)null,
            problems = findings,
            elements,
            index,
            notes,
            warnings,
            tornFiles = torn,
            suggestedTraps = suggested.Count > 0 ? suggested : null,
            hint = problems.Count > 0 || warnings.Count > 0
                ? "Tell the user once what doctor found. recall already hides a bad record. If it matters, add a corrected record. Do not run doctor again."
                : suggested.Count > 0
                    ? "suggestedTraps: failures that repeat with no trap record. Show them to the user; run an add command only when the user agrees."
                    : null,
        });
        return ok ? 0 : 1;
    }

    // Null when the module could not be read: the reason is then added to the notes.
    static object? CheckModuleElements(string module, MemStore store, MemState state, List<string> notes,
        List<object> missing)
    {
        var (names, moduleName, error) = ModuleNames(Path.GetFullPath(module));
        if (error is not null) { notes.Add(error); return null; }
        var checkedCount = 0;
        var projectNames = ProjectModuleNames(store.Folder, [Path.GetFileNameWithoutExtension(module)]);
        foreach (var r in state.Candidates.Where(r => r.Elements.Length > 0
            && (r.Module.Length == 0 || string.Equals(r.Module, moduleName, StringComparison.OrdinalIgnoreCase))))
            foreach (var element in r.Elements)
            {
                checkedCount++;
                var name = element[(element.LastIndexOfAny(['/', '.']) + 1)..];
                if (!names.Contains(name) && !projectNames.Contains(name) && !projectNames.Contains(element)
                    && !FindsElement(Path.GetFullPath(module), name))
                    missing.Add(new { id = r.Seq, module = Opt(r.Module), element });
            }
        return new { module = moduleName, @checked = checkedCount, missing };
    }

    // Traps that repeat: the same failure 3 times or more, in 2 sessions or more, with no live trap record. Only the
    // command to add one is printed; nothing is written.
    static List<object> SuggestedTraps(ParsedOptions o, MemStore store, MemState state)
    {
        var usage = o.Get("--file") is { } usageFile ? Path.GetFullPath(usageFile) : Evidence.LoggedFile();
        if (usage is not null && !File.Exists(usage)) throw new CommandException($"No usage log at {usage}.", 2);
        // The usage log is per machine: keep the failures on this project's modules (a module file under the project
        // folder, or a module its records name), so another project's failures are not suggested here.
        var projectModules =
            new HashSet<string>(state.LiveNow().Select(r => r.Module).Where(m => m.Length > 0),
                StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(store.Folder, "*.*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 4
                }))
                if (Path.GetExtension(file).ToLowerInvariant() is ".oml" or ".oap")
                    projectModules.Add(Path.GetFileNameWithoutExtension(file));
        }
        catch (IOException) { /* an unreadable project folder only means fewer modules to match failures against */ }
        return usage is null ? [] : Evidence.TrapSuggestions(
                Evidence.Load([usage], null)
                    .Where(r => r.Module is { } m && projectModules.Contains(Path.GetFileNameWithoutExtension(m)))
                    .ToList(),
                state.LiveNow().Where(r => r.Kind == "trap"), ignoreFixed: true)
            .Select(t => (object)new
            {
                command = "oml " + t.Failure.Cmd,
                message = t.Failure.Message,
                seen = t.Failure.Rows.Count,
                sessions = t.Failure.Sessions,
                passedWith = t.PassedWith,
                // The oml versions that logged the failure ("unknown" for lines from before the log held a version), so
                // an old failure shows as old.
                omlVersions = t.Failure.Rows.Select(r => r.Version ?? "unknown").Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal).ToArray(),
                add = t.Command,
            }).ToList();
    }

    // The last record the engine's index was kept in step with (.oml/memory/search/sync.meta, first line), or null.
    static int? SyncedSeq(MemStore store)
    {
        try
        {
            return File.ReadAllLines(Path.Combine(store.IndexPath, "sync.meta")) is [var first, ..]
                && int.TryParse(first.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0
                ? n : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // The names of the elements of a module, and its own name, read with `oml inspect` (so this one needs Service
    // Studio).
    static (HashSet<string> Names, string? Module, string? Error) ModuleNames(string file)
    {
        var (code, output) = Program.RunCoreCaptured(["inspect", file, "--own"]);
        var json = JsonText.TryParse(output);
        if (code != 0 || json is null)
            return ([], null, $"Could not read {Path.GetFileName(file)} to check the element names: "
                + (json?["error"]?.GetValue<string>() ?? output.Trim()));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (key == "name" && value is JsonValue v && v.TryGetValue<string>(out var s)) names.Add(s);
                        Walk(value);
                    }
                    break;
                case JsonArray array:
                    foreach (var item in array) Walk(item);
                    break;
            }
        }
        Walk(json);
        // inspect --own leaves out the references: the producer modules and integrations a module consumes, and their
        // elements, are names a record may give too. Read apart; a module whose references cannot be read keeps what it
        // has.
        var (refCode, refOutput) = Program.RunCoreCaptured(["inspect", file, "--only", "references"]);
        try
        {
            if (refCode == 0 && JsonNode.Parse(refOutput) is JsonObject refs)
                foreach (var reference in (refs["references"] as JsonArray)?.OfType<JsonObject>() ?? [])
                {
                    if (reference["module"]?.GetValue<string>() is { Length: > 0 } producer) names.Add(producer);
                    Walk(reference);
                }
        }
        catch (JsonException) { /* the names of inspect --own stand */ }
        return (names, json["name"]?.GetValue<string>(), null);
    }

    // True when `oml find <name> <module>` finds the element at any depth (a block's data action, a screen's client
    // action, a local, an element of a referenced module): inspect lists only the top level of a module.
    static bool FindsElement(string file, string name)
    {
        if (name.Length == 0 || name.Contains('*')) return false;
        var (code, output) = Program.RunCoreCaptured(["find", name, file]);
        try { return code == 0 && JsonNode.Parse(output)?["matches"] is JsonArray { Count: > 0 }; }
        catch (JsonException) { return false; }
    }
}
