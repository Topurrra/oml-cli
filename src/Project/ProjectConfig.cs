using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Project;

// `oml config`: the project configuration, `.oml/oml-config.json` in the project root. A person turns parts of the work
// on or off there (phone and tablet, dark theme, browser checks, questions, which steps need a yes, which commands may
// run, apply's layout, migrate's choices, the hooks), and agents get the result as a few plain lines they must follow
// instead of deciding or asking each time:
//   oml config                    the profile for an agent: only the lines that differ from the default work
//   oml config show               every setting: value, default, choices and what it does
//   oml config set <key> <value>  change one setting (the file is made when it is missing)
//   oml config presets            the work styles (careful, solo, devfast, readonly) and which one the project matches
//   oml config preset <name>      set the approval and command keys of one work style (--dry-run: only show them)
//   oml config init               write the file with every setting, to edit by hand
// The file holds only settings: no secrets, no paths outside the project. A missing file or key means the default.
// Settings are per project only: per key, defaults < the project's file < the environment variables that exist today.
// Every write (set, preset, the dashboard, create, init) rewrites the whole file: every setting with its value and a
// comment line with what it does, grouped by section, plus "omlVersion" (the oml that wrote it).
// A per-user file of older oml versions (%APPDATA%\oml-cli\oml-config.json) is never read for settings; oml create
// copies its non-default values once, and oml config names the keys of it that differ from the project's.
// autoApprove.* true means agents run that step without asking; commands.* off makes oml refuse the command. The .oml
// write guard is locked on. oml hooks read the same file: the session-start hook gives the profile to the agent, the
// pre-tool hook follows the hooks.* and testing.browser settings, the end-of-turn hook follows memory.reminder.
// Older versions named the file .oml/config.json: that name is still read, and the next change writes the new one.
static partial class ProjectConfig
{
    const string Usage =
        "Usage: oml config [show | init | example | presets | preset <name> [--dry-run] | set <key> <value>] [--dir <project folder>]";
    internal const string FileName = "oml-config.json";
    internal const string LegacyFileName = "config.json";

    // The test settings that moved into testing.*: old key -> the new key it feeds. A file that still has an old key is
    // read through ResolveLegacy (the next write saves only the new keys); `oml config set <old key>` names the new
    // key.
    internal static readonly Dictionary<string, string> Renamed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["checks.qa"] = "testing.browser",
        ["checks.browser"] = "testing.browser",
        ["browser"] = "testing.browser",
        ["checks.uiPreview"] = "testing.uiPreview",
        ["checks.testScenarios"] = "testing.scenarios",
        ["checks.testData"] = "testing.data",
        ["checks.checkDiff"] = "testing.beforeInstall",
        ["checks.validate"] = "testing.beforeInstall",
        ["ask.testing"] = "testing.ask",
        ["ask.testScenarios"] = "testing.ask",
        ["ask.devUrl"] = "testing.ask",
        ["app.devUrl"] = "testing.devUrl",
    };

    // The old keys that are booleans; the rest (browser, app.devUrl) are a choice and a text.
    static bool IsOldBool(string key) => key is not ("browser" or "app.devUrl");

    // What a file or snapshot with old keys means in the new ones, from the old values in their stored form
    // (true/false, oml/agent, a text). Only the new keys that an old key feeds are returned. testing.browser:
    // checks.browser (or checks.qa) off gives off, else browser (oml or agent), else oml. A merged boolean is off when
    // any old one was off.
    internal static Dictionary<string, string> ResolveLegacy(IReadOnlyDictionary<string, string> old)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Of(string key) => old.TryGetValue(key, out var v) ? v : null;
        foreach (var (from, to) in new[]
        {
            ("checks.uiPreview", "testing.uiPreview"),
            ("checks.testScenarios", "testing.scenarios"),
            ("checks.testData", "testing.data"),
            ("app.devUrl", "testing.devUrl")
        })
            if (Of(from) is { } value) result[to] = value;
        void Merge(string to, params string[] from)
        {
            var given = from.Select(Of).Where(v => v is not null).ToList();
            if (given.Count > 0) result[to] = given.Contains("false") ? "false" : "true";
        }
        Merge("testing.beforeInstall", "checks.checkDiff", "checks.validate");
        Merge("testing.ask", "ask.testing", "ask.testScenarios", "ask.devUrl");
        var gate = Of("checks.browser") ?? Of("checks.qa");
        if (gate == "false") result["testing.browser"] = "off";
        else if (Of("browser") is { } who) result["testing.browser"] = who;
        else if (gate is not null) result["testing.browser"] = "oml";
        return result;
    }

    // The message for a key that is no setting: the new key of an old one, else "unknown".
    internal static string UnknownSetting(string key) =>
        Renamed.TryGetValue(key, out var to)
            ? $"{key} was renamed to {to}{(to == "testing.browser" ? " (off, oml or agent)" : to is "testing.beforeInstall" or "testing.ask" ? " (it merges several old settings)" : "")}. Use oml config set {to} <value>."
            : $"Unknown setting '{key}'.";

    internal static Setting? Find(string key) =>
        Settings.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    // On while the self-test runs (Cli.Isolate): no project has a profile, so every reader (Load, the commands.* gate,
    // the concern of a line) sees the defaults. The self-test checks oml's engine, never a project's settings.
    internal static volatile bool DefaultsOnly;

    // The project root: the nearest folder, from `start` upwards, that has .oml/oml-config.json (or the older
    // .oml/config.json); null when none has.
    internal static string? RootOf(string? start)
    {
        if (DefaultsOnly) return null;
        try
        {
            for (var dir =
                new DirectoryInfo(
                    Path.GetFullPath(
                        string.IsNullOrWhiteSpace(start) ? Environment.CurrentDirectory
                            : start)); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, ".oml", FileName))
                    || File.Exists(Path.Combine(dir.FullName, ".oml", LegacyFileName))) return dir.FullName;
        }
        // a folder that cannot be read ends the search: no project is found
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        { }
        return null;
    }

    // Where the file is written.
    internal static string PathIn(string root) => Path.Combine(root, ".oml", FileName);
    static string LegacyPathIn(string root) => Path.Combine(root, ".oml", LegacyFileName);
    // Where it is read: the new name, else the older one while it is the only one there.
    internal static string ReadPathIn(string root) =>
        !File.Exists(PathIn(root)) && File.Exists(LegacyPathIn(root)) ? LegacyPathIn(root) : PathIn(root);

    // Settings that were renamed or replaced: the message a file that still has them gets.
    static readonly Dictionary<string, string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ask.install"] = "replaced by autoApprove.install (true: agents install without asking).",
        ["ask.publish"] =
            "replaced by autoApprove.publish and autoApprove.references (true: agents do it without asking).",
        ["ask.dataDeletion"] = "replaced by autoApprove.dataDeletion (true: agents delete data without asking).",
        ["output.cap"] =
            "removed: oml never cuts what it returns (only an explicit --top, --limit, --max-chars or --depth leaves something out, and says so).",
    };

    // Old defaults oml itself wrote into every profile it made (oml create writes every setting). A stored value equal
    // to one is read as today's default, so a changed default reaches existing projects, and oml config says so under
    // `problems`. code.maxResultChars 24000 cut what a program returns to the agent; oml never cuts now (0 = whole).
    static readonly Dictionary<string, (string Value, string Why)> RetiredDefaults =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["code.maxResultChars"] =
            (
                "24000",
                "24000 was oml's old default, which cut what a program returns; the whole result applies now (0). Set another number only to cut on purpose."),
        };

    // The values of a project: the file's values over the defaults. A file that cannot be read gives the defaults and
    // an error text; a decision never reads one Values itself but a Concern, which fails closed on that error.
    internal sealed class Values
    {
        readonly Dictionary<string, string> set = new(StringComparer.OrdinalIgnoreCase);
        // The project's file (null: no project).
        public string? File { get; internal set; }
        public string? Error { get; internal set; }
        // The file Error is about.
        public string? ErrorFile { get; internal set; }
        public List<string> Problems { get; } = [];
        // "omlVersion" of the file: the oml that last wrote the file (null: an older file without it).
        public string? OmlVersion { get; internal set; }
        // Keys the file holds that are no setting: kept when the file is written again (name as typed, value as JSON).
        internal List<(string Key, JsonNode? Value)> Unknown { get; } = [];
        // Old test keys the file holds (see Renamed), in their stored form; they are turned into the new keys after the
        // read.
        internal Dictionary<string, string> Old { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsSet(string key) => set.ContainsKey(key);
        public string Get(string key) => set.TryGetValue(key, out var v) ? v : Find(key)?.Default ?? "";
        public bool On(string key) => Get(key) == "true";
        public string[] List(string key) =>
            Get(key).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A "paths" setting: folders, stored with | between them (a path may hold a comma; Windows paths never hold |).
        public string[] Paths(string key) =>
            Get(key).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        internal void Put(string key, string value) => set[key] = value;
        // Where the value comes from: "project" (the file sets it) or "default".
        public string Origin(string key) => set.ContainsKey(key) ? "project" : "default";
        // The file that decides this key: the project's file (null when there is none).
        public string? FileOf(string key) => File;
    }

    // The defaults, then the project's file, key by key.
    internal static Values Load(string? start)
    {
        var values = new Values();
        if (DefaultsOnly) return values;
        if (RootOf(start) is { } root)
        {
            values.File = ReadPathIn(root);
            ReadFile(values, values.File);
        }
        return values;
    }

    static void ReadFile(Values values, string file)
    {
        JsonObject? json;
        try
        {
            json =
                JsonNode.Parse(
                    System.IO.File.ReadAllText(file),
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    }) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            values.Error ??= $"{file} cannot be read ({e.Message}); the defaults apply.";
            values.ErrorFile ??= file;
            return;
        }
        if (json is null)
        {
            values.Error ??= $"{file} is not a JSON object; the defaults apply.";
            values.ErrorFile ??= file;
            return;
        }
        Read(json, "", values);
        // Old test keys feed the new ones, unless the file sets the new key itself.
        foreach (var (key, value) in ResolveLegacy(values.Old)) if (!values.IsSet(key)) values.Put(key, value);
    }

    // The file is nested ({"ui":{"targets":[...]}}); a dotted key at the top ("ui.targets") is read too.
    static void Read(JsonObject o, string prefix, Values values)
    {
        foreach (var (name, node) in o)
        {
            var key = prefix + name;
            if (key == "version") continue;
            if (key == "omlVersion") { values.OmlVersion = node?.ToString(); continue; }
            if (node is JsonObject child && Find(key) is null) { Read(child, key + ".", values); continue; }
            if (Replaced.TryGetValue(key, out var replaced))
            {
                values.Problems.Add($"{key}: {replaced} (ignored)");
                continue;
            }
            // The one source of oml team-rules sync (before oml skills sync took a list): it is the first entry of
            // skills.sources.
            if (key == "teamRules.source")
            {
                if (node?.ToString() is { Length: > 0 } oldSource && !values.IsSet("skills.sources"))
                    values.Put("skills.sources", oldSource);
                continue;
            }
            if (Find(key) is null && Renamed.ContainsKey(key)) { ReadOld(key, node, values); continue; }
            if (Find(key) is not { } setting)
            {
                values.Problems.Add($"{key}: unknown setting (ignored).");
                values.Unknown.Add((key, node?.DeepClone()));
                continue;
            }
            var text = node switch
            {
                JsonArray a => string.Join(setting.Kind == "paths" ? "|" : ",", a.Select(x => x?.ToString() ?? "")),
                JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
                null => "",
                _ => node.ToString(),
            };
            if (Normalize(setting, text, out var value, fromFile: true) is { } problem)
            {
                values.Problems.Add($"{key}: {problem} The default applies.");
                continue;
            }
            if (setting.Locked && value != setting.Default)
            {
                values.Problems.Add($"{key}: cannot be turned off. It stays {setting.Default}.");
                continue;
            }
            if (RetiredDefaults.TryGetValue(setting.Key, out var retired) && value == retired.Value)
            {
                values.Problems.Add($"{key}: {retired.Why}");
                continue;
            }
            values.Put(setting.Key, value);
        }
    }

    static readonly Setting OldBool = new("old", "bool", "true", null, "");

    // An old key of a file: its value, checked as the old setting was, is kept for ResolveLegacy (which ReadFile runs
    // last).
    static void ReadOld(string key, JsonNode? node, Values values)
    {
        var text =
            node is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : node?.ToString() ?? "";
        string? problem;
        string value;
        if (IsOldBool(key)) problem = Normalize(OldBool, text, out value, fromFile: true);
        else if (key == "browser")
            problem =
                Normalize(new Setting("old", "choice", "oml", ["oml", "agent"], ""), text, out value, fromFile: true);
        else problem = Normalize(Find("testing.devUrl")!, text, out value, fromFile: true);
        if (problem is not null) values.Problems.Add($"{key}: {problem} It is ignored.");
        else values.Old[key] = value;
    }

    // The value in its stored form, or what is wrong with it.
    internal static string? Normalize(Setting s, string text, out string value, bool fromFile = false)
    {
        value = text.Trim();
        // search.semantic was on or off (a bool) before it had gated: true and false in a file or on the line still
        // mean on and off.
        if (s.Key == "search.semantic")
            value = value.ToLowerInvariant() switch
            {
                "true" or "yes" or "1" => "on",
                "false" or "no" or "0" => "off",
                var other => other
            };
        switch (s.Kind)
        {
            case "bool":
                var lower = value.ToLowerInvariant();
                if (lower is "true" or "on" or "yes" or "1") { value = "true"; return null; }
                if (lower is "false" or "off" or "no" or "0") { value = "false"; return null; }
                return $"'{text}' is not on or off.";
            case "choice":
                value = value.ToLowerInvariant();
                return s.Choices!.Contains(value) ? null : $"'{text}' is not one of {string.Join(", ", s.Choices!)}.";
            case "list":
                var items =
                    value.ToLowerInvariant()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()
                        .ToArray();
                if (items.Length == 0) return $"give at least one of {string.Join(", ", s.Choices!)}.";
                if (items.FirstOrDefault(i => !s.Choices!.Contains(i)) is { } bad)
                    return $"'{bad}' is not one of {string.Join(", ", s.Choices!)}.";
                value = string.Join(",", s.Choices!.Where(items.Contains)); // always in the order of Choices
                return null;
            case "paths":
                // Folders, separated by | (a file's array holds one per item). Empty clears the list. A missing folder
                // is not an error here: the search warns with the fix, so a vault on a drive that is not connected
                // today does not block the config.
                var folders =
                    value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(f => f.Trim('"')).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                if (folders.Any(f => f.Any(char.IsControl))) return "a folder path on one line.";
                value = string.Join("|", folders);
                return value.Length > s.Max ? $"at most {s.Max} characters of folder paths." : null;
            case "number":
                if (!int.TryParse(
                    value,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var number) || number < s.Min || number > s.Max)
                    return $"'{text}' is not a whole number from {s.Min} to {s.Max}.";
                value = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return null;
            case "url" or "url-local":
                if (value.Length == 0) return null;
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                    || uri.UserInfo.Length > 0 || value.Length > 300)
                    return $"'{text}' is not an http or https address (and it holds no user name or password).";
                // The file is shared with the repository: an address in it must not send a module to another machine.
                if (s.Kind == "url-local" && !uri.IsLoopback)
                    return "Service Studio's MCP server runs on this computer: use 127.0.0.1 or localhost.";
                if (s.Kind == "url" && uri.Scheme != "https" && !uri.IsLoopback) return "use an https address.";
                value = uri.ToString();
                return null;
            default:
                if (value.Length > s.Max || value.Any(char.IsControl))
                    return $"a text of at most {s.Max} characters on one line.";
                if (s.Key == "project.prefix")
                {
                    // One prefix or a comma list. Empty is the unset state, so a file may hold it; a person who sets it
                    // gives a prefix.
                    if (value.Length == 0)
                        return fromFile ? null
                            : "give a prefix such as CIB (several: CIB,CBS). To pull every application once, use oml studio pull --all --no-prefix; to remove the prefix, set \"prefix\": \"\" under \"project\" in .oml/oml-config.json.";
                    var parts = value.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Any(p => p.Length == 0))
                        return "an empty entry in the list: write the prefixes as CIB,CBS, each with at least one character.";
                    value = string.Join(",", parts.Distinct(StringComparer.OrdinalIgnoreCase));
                    return null;
                }
                // Only when a person sets it: the hooks load this file on every tool call, and the secret patterns are
                // slow to build.
                if (!fromFile && value.Length > 0 && MemorySecrets.Find(value) is not null)
                    return "this looks like a secret; the config file holds no secrets.";
                return null;
        }
    }

}
