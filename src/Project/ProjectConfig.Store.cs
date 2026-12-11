using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Project;

static partial class ProjectConfig
{
    // Every setting with its default and a comment, as .oml/oml-config.json takes it (comments are allowed there): a
    // file to copy and change. docs/oml-config.example.jsonc is this text (the same writer as the project's file).
    internal static string Example() => Render(new Values(), example: true);

    const string ExampleHeader =
        "// .oml/oml-config.json: every setting with its default. Copy it, change what you need, delete the rest.\n"
        + "// Comments are allowed. oml config show explains each setting; oml config prints what agents follow.\n";
    const string FileHeader =
        "// .oml/oml-config.json: the settings of this project. Every setting is here with its value and what it does.\n"
        + "// Comments are allowed. oml rewrites this file whenever a setting changes (oml config set, the dashboard) and keeps\n"
        + "// only its own comments, so write your notes somewhere else. oml config show explains each setting.\n";

    static string Quote(string text) => JsonSerializer.Serialize(text, JsonOutput.Relaxed);

    static string JsonValueOf(Setting s, string value) => s.Kind switch
    {
        "bool" => value == "true" ? "true" : "false",
        "number" => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
            .ToString(System.Globalization.CultureInfo.InvariantCulture),
        "paths" => "[" + string.Join(", ", value.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(Quote)) + "]",
        "list" => "[" + string.Join(", ", value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Quote)) + "]",
        _ => Quote(value),
    };

    static string CommentOf(Setting s)
    {
        var choices = s.Kind switch
        {
            "choice" or "list" => " One" + (s.Kind == "list" ? " or more" : "") + " of: " + string.Join(
                ", ", s.Choices!) + ".",
            "number" => $" A whole number from {s.Min} to {s.Max}.",
            _ => ""
        };
        return s.About + choices;
    }

    // The whole text of the project's file: every setting (locked ones too) with its value from `values` and a comment
    // line above it, grouped by the first part of its key (a group stands where its first setting is), then the keys
    // oml does not know, kept as they are. "omlVersion" is the oml that wrote the file (always this oml's): a later oml
    // compares it with the defaults snapshot to tell the person which defaults changed since (DefaultsChangedNote).
    // example: the file `oml config example` prints (every default, no stamp, its own header).
    internal static string Render(Values values, bool example = false)
    {
        var b = new System.Text.StringBuilder();
        b.Append(example ? ExampleHeader : FileHeader);
        b.Append("{\n  \"version\": 1");
        if (!example) b.Append(CultureInfo.InvariantCulture, $",\n  \"omlVersion\": {Quote(CurrentVersion)}");
        var order = new List<string>();
        var groups = new Dictionary<string, List<Setting>>(StringComparer.Ordinal);
        foreach (var s in Settings)
        {
            var dot = s.Key.IndexOf('.');
            var g = dot < 0 ? s.Key : s.Key[..dot];
            if (!groups.TryGetValue(g, out var list)) { order.Add(g); groups[g] = list = []; }
            list.Add(s);
        }
        foreach (var g in order)
        {
            var list = groups[g];
            if (list.Count == 1 && list[0].Key == g)
            {
                b.Append(
                    CultureInfo.InvariantCulture,
                    $",\n\n  // {CommentOf(list[0])}\n  {Quote(g)}: {JsonValueOf(list[0], values.Get(g))}");
                continue;
            }
            b.Append(CultureInfo.InvariantCulture, $",\n\n  {Quote(g)}: {{");
            for (var i = 0; i < list.Count; i++)
                b.Append(
                    CultureInfo.InvariantCulture,
                    $"{(i > 0 ? "," : "")}\n    // {CommentOf(list[i])}\n    {Quote(list[i].Key[(g.Length + 1)..])}: {JsonValueOf(list[i], values.Get(list[i].Key))}");
            b.Append("\n  }");
        }
        if (!example && values.Unknown.Count > 0)
        {
            b.Append(",\n\n  // Keys oml does not know: kept as they are.");
            for (var i = 0; i < values.Unknown.Count; i++)
                b.Append(
                    CultureInfo.InvariantCulture,
                    $"{(i > 0 ? "," : "")}\n  {Quote(values.Unknown[i].Key)}: {(values.Unknown[i].Value?.ToJsonString(JsonOutput.Relaxed) ?? "null")}");
        }
        b.Append("\n}\n");
        return b.ToString();
    }

    // Writes the whole file again (Render), and removes the older .oml/config.json: its values are in the new file now.
    internal static void Save(string root, Values values)
    {
        var file = PathIn(root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Render(values));
        values.OmlVersion = CurrentVersion;   // the file says it now, so the notice of changed defaults is gone
        if (File.Exists(LegacyPathIn(root))) File.Delete(LegacyPathIn(root));
    }

    // config-defaults.json (embedded) holds the defaults of each oml version that changed one: { "2.7.0": { "<key>":
    // "<value>", ... } } with every setting, the value in its stored form (Values.Get). The unit test Snapshot
    // (ConfigTests) fails when Settings and the entry of this version differ (or, with no entry for this version, when
    // they differ from the newest older entry). A file stamped by an older oml (omlVersion) gets a notice of the
    // defaults that changed since (DefaultsChangedNote); no value is changed.
    internal static string CurrentVersion => CreateCommand.OmlVersion;

    // Today's defaults, as a snapshot entry.
    internal static Dictionary<string, string> CurrentDefaults() =>
        Settings.ToDictionary(s => s.Key, s => s.Default, StringComparer.OrdinalIgnoreCase);

    static SortedDictionary<Version, Dictionary<string, string>>? snapshots;

    // Every version in the embedded snapshot, oldest first.
    internal static SortedDictionary<Version, Dictionary<string, string>> Snapshots()
    {
        if (snapshots is not null) return snapshots;
        var all = new SortedDictionary<Version, Dictionary<string, string>>();
        using var stream = typeof(ProjectConfig).Assembly.GetManifestResourceStream("OmlCli.config-defaults.json");
        if (stream is not null && JsonNode.Parse(stream) is JsonObject root)
            foreach (var (name, node) in root)
                if (Version.TryParse(name, out var version) && node is JsonObject entry)
                    all[version] =
                        Translate(
                            entry.ToDictionary(
                                kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.OrdinalIgnoreCase));
        return snapshots = all;
    }

    // An entry written before the test settings moved into testing.*, in today's keys (the entry of a shipped version
    // keeps the keys that version had; the same ResolveLegacy that reads an old file reads it). An entry with no old
    // key stays as it is.
    internal static Dictionary<string, string> Translate(Dictionary<string, string> entry)
    {
        var old =
            entry.Where(kv => Renamed.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        if (old.Count == 0) return entry;
        var result =
            entry.Where(kv => !old.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ResolveLegacy(old)) result[key] = value;
        return result;
    }

    // The defaults the oml of `version` had: the newest snapshot entry that is not newer than it (versions that changed
    // no default have no entry); null for a version older than the first entry or one that is no version.
    internal static Dictionary<string, string>? DefaultsFor(string? version) =>
        Version.TryParse(version, out var wanted)
            ? Snapshots().Where(e => e.Key <= wanted).Select(e => e.Value).LastOrDefault() : null;

    // What is wrong between Settings and the snapshot: null when they agree. The entry of this version must equal
    // today's defaults; without one, today's defaults must equal the newest older entry.
    internal static string? SnapshotProblem()
    {
        var now = CurrentDefaults();
        var all = Snapshots();
        var current = Version.Parse(CurrentVersion);
        var entry =
            all.TryGetValue(current, out var own) ? own
            : all.Where(e => e.Key < current).Select(e => e.Value).LastOrDefault();
        var where = all.ContainsKey(current) ? $"the entry {CurrentVersion}" : "the newest older entry";
        if (entry is null)
            return $"config-defaults.json has no entry for {CurrentVersion} or older. Add the entry \"{CurrentVersion}\" with: {SnapshotEntryText()}";
        var differing = now.Where(kv => !entry.TryGetValue(kv.Key, out var was) || was != kv.Value).Select(kv => kv.Key)
            .Concat(entry.Keys.Where(k => !now.ContainsKey(k))).ToList();
        return differing.Count == 0 ? null
            : $"Settings and {where} of config-defaults.json differ in {string.Join(", ", differing)}. Add or replace the entry \"{CurrentVersion}\" with: {SnapshotEntryText()}";
    }

    // The entry to put in config-defaults.json for this version.
    internal static string SnapshotEntryText() =>
        "{ " + string.Join(", ", CurrentDefaults().Select(kv => $"{Quote(kv.Key)}: {Quote(kv.Value)}")) + " }";

    // The file was written by an older oml than this one (it has a stamp, and the stamp is older).
    internal static bool WrittenByOlder(Values v) =>
        Version.TryParse(v.OmlVersion, out var was) && Version.TryParse(CurrentVersion, out var now) && was < now;

    // For a file written by an older oml: the settings whose default changed since that oml (old default, new default,
    // and the file's value, null when the file does not set the key, so the new default applies). oml changes no value
    // of a file by itself; this only feeds the notice. Empty for a file with no stamp, one written by this oml, or a
    // version before the first snapshot entry. Old keys are in today's keys (Snapshots translates them).
    internal static List<(string Key, string OldDefault, string NewDefault, string? Yours)> ChangedDefaults(Values v) =>
        !WrittenByOlder(v) || DefaultsFor(v.OmlVersion) is not { } old ? [] : ChangedAgainst(v, old);

    // The same against a given set of old defaults (the test hands in one).
    internal static List<(string Key, string OldDefault, string NewDefault, string? Yours)> ChangedAgainst(
        Values v, Dictionary<string, string> old)
    {
        var result = new List<(string, string, string, string?)>();
        foreach (var s in Settings)
            if (old.TryGetValue(s.Key, out var was) && was != s.Default)
                result.Add((s.Key, was, s.Default, v.IsSet(s.Key) ? v.Get(s.Key) : null));
        return result;
    }

    // The notice for a file that an older oml wrote and whose defaults changed since; null when there is nothing to
    // say. It goes away with the next write, which stamps the file with this oml's version.
    // old: the old defaults to compare with (the test hands in a set); null means the snapshot entry of the file's
    // stamp.
    internal static string? DefaultsChangedNote(Values v, Dictionary<string, string>? old = null)
    {
        if (v.File is null || v.Error is not null) return null;
        var changed = old is null ? ChangedDefaults(v) : WrittenByOlder(v) ? ChangedAgainst(v, old) : [];
        if (changed.Count == 0) return null;
        static string Show(Setting s, string value) =>
            s.Kind == "bool" ? (value == "true" ? "on" : "off") : value.Length == 0 ? "\"\"" : value;
        var parts = changed.Select(c =>
        {
            var s = Find(c.Key)!;
            return $"{c.Key} {Show(s, c.OldDefault)} -> {Show(s, c.NewDefault)} ({(c.Yours is null ? "not in your file: the new default applies" : "yours: " + Show(s, c.Yours))})";
        });
        return $"oml {CurrentVersion} changed the default of {changed.Count} setting{(changed.Count == 1 ? "" : "s")} since this file was written ({v.OmlVersion}): {string.Join(", ", parts)}. "
            + $"Your values were not changed. Look at {v.File} and change any you want: oml config set <key> <value>, or the dashboard Settings page. This note goes away after the next change to the file.";
    }

    // Older oml versions read %APPDATA%\oml-cli\oml-config.json for every project. Settings are per project only: that
    // file is never read for a setting, never written and never deleted. oml create and oml config init copy its
    // non-default values into the new project's file once, and oml config says which keys of it differ from the
    // project's. APPDATA from the environment first (as oml doctor --install does), so a test can point it at a scratch
    // folder.
    internal static string OldGlobalPath() =>
        Path.Combine(Locations.RoamingApp, "oml-cli", FileName);

    // The values of the old file, or null when it is not there or cannot be read.
    static Values? ReadOldGlobal()
    {
        if (DefaultsOnly) return null;
        try
        {
            var file = OldGlobalPath();
            if (!File.Exists(file)) return null;
            var old = new Values { File = file };
            ReadFile(old, file);
            return old.Error is null ? old : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { return null; }
    }

    // The command that sets a key to a value, as oml config set takes it.
    internal static string SetCommand(Setting s, string value)
    {
        var words = s.Kind switch
        {
            "bool" => value == "true" ? "on" : "off",
            "paths" => string.Join(
                " ", value.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(f => $"\"{f}\"")),
            _ => value.Length == 0 || value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value,
        };
        return $"oml config set {s.Key} {(words.Length == 0 ? "\"\"" : words)}";
    }

    // New project: the old file's non-default values the project does not set yet go into `target`. Returns what was
    // copied.
    internal static List<(string Key, string Value)> CopyOldGlobal(Values target)
    {
        var copied = new List<(string, string)>();
        if (ReadOldGlobal() is not { } old) return copied;
        foreach (var s in Settings)
            if (old.IsSet(s.Key) && old.Get(s.Key) != s.Default && !target.IsSet(s.Key))
            {
                target.Put(s.Key, old.Get(s.Key));
                copied.Add((s.Key, old.Get(s.Key)));
            }
        return copied;
    }

    internal static string? OldGlobalCopiedNote(List<(string Key, string Value)> copied) =>
        copied.Count == 0 ? null
        : $"Copied from the old global config {OldGlobalPath()} (it is no longer read; oml never changes or deletes it): {string.Join(", ", copied.Select(c => $"{c.Key} = {c.Value}"))}.";

    // One line for oml config: the old file exists and holds values that differ from this project's, with the commands
    // that take them over. Null when there is no old file or nothing differs.
    internal static string? OldGlobalNote(Values project)
    {
        if (ReadOldGlobal() is not { } old) return null;
        var differing = Settings.Where(s => old.IsSet(s.Key) && old.Get(s.Key) != project.Get(s.Key)).ToList();
        if (differing.Count == 0) return null;
        return $"The old global config {OldGlobalPath()} is no longer read (settings are per project). It held values that differ from this project's: "
            + string.Join(", ", differing.Select(s => $"{s.Key} = {old.Get(s.Key)} (here: {project.Get(s.Key)})"))
            + ". To take them over: " + string.Join("; ", differing.Select(s => SetCommand(s, old.Get(s.Key)))) + ".";
    }

    // A project file made by oml create or oml config init gets the detected author name when it has none.
    internal static void FillAuthor(Values v)
    {
        if (v.Get("author").Length == 0 && !DefaultsOnly && AuthorDetect.Detect() is { } name
            && Normalize(Find("author")!, name, out var clean, fromFile: true) is null) v.Put("author", clean);
    }
}
