using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Qa;

// The recording cache of agent steps, after e2e's trace cache (packages/core/src/cache, Apache-2.0, see src/Qa/E2e/VENDORED.md).
// A script step {"act": "<instruction>"} is done by the agent that runs oml, never by a model inside oml. What the agent did is
// kept in <project>/.oml/browser-cache/<id>.json, one file per key; the key is the sha256 of the script's path (from the project
// root), the step's number, the instruction (whitespace folded), the route the step starts on (minted ids as :id) and the engine.
// A step with "cache": "<name>" keys on the name instead of the path and number, so it can move or be shared.
//
// A recording comes from one of three routes: `oml browser do` in a session (oml acts and describes each target), the recorder
// snippet run in the agent's own browser (`oml browser recorder`, then `oml browser cache save`), or a session attached to a
// DevTools port the user opened. Either way it is first a pending file (pending/<id>.json); the next run replays it, and it is
// saved, with the step's end anchors, only when the next exact check (an expect) after it passes. Replay relocates each target
// by tiers (test id, then role and accessible name, then label, then placeholder; shown text only when nothing else names it):
// a tier must find exactly one element; none waits with the step's poll schedule up to its timeout; several is stale. Never
// fuzzy. A recording over 50 actions or with a typed text over 4096 characters is truncated and never replays. A secret is
// never stored: a "$env:" or "$account:" value stays the reference, and a password field typed by hand becomes "$env:APP_PASSWORD".
static class QaCache
{
    public const int AgentExit = 3;    // browser run stopped at an agent step that has no recording: the agent does it
    public const int StrictExit = 5;   // --strict-cache: an agent step's recording is missing, truncated or stale
    public const int MaxActions = 50, MaxTyped = 4096;
    const string KeyVersion = "oml-cache/1";
    public const string SecretReference = "$env:APP_PASSWORD";

    // In a session (`oml browser serve`): the pending file of the agent step the last run stopped at; `browser do` adds to it.
    public static string? Awaiting;
    public static bool InSession;   // this process is a session's `oml browser serve`

    public static string RootFor(string script)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(script))!;
        return ProjectConfig.RootOf(dir) ?? dir;
    }

    public static string FolderOf(string root) => Path.Combine(root, ".oml", "browser-cache");

    // One run's view of the cache.
    public sealed class Context
    {
        public Context(string script, Uri? baseUrl, bool strict)
        {
            Script = Path.GetFullPath(script);
            Root = RootFor(Script);
            Folder = FolderOf(Root);
            Rel = Path.GetRelativePath(Root, Script).Replace('\\', '/');
            BaseUrl = baseUrl;
            Strict = strict;
        }
        public string Script { get; }
        public string Root { get; }
        public string Folder { get; }
        public string Rel { get; }
        public Uri? BaseUrl { get; }
        public bool Strict { get; }
        public string Key(int step, string instruction, string? name, string route, string engine) => QaCache.Key(Rel, step, instruction, name, route, engine);
        public string SavedFile(string key) => Path.Combine(Folder, Id(key) + ".json");
        public string StaleFile(string key) => Path.Combine(Folder, Id(key) + ".stale.json");
        public string PendingFile(string key) => Path.Combine(Folder, "pending", Id(key) + ".json");
    }

    public static string Id(string key) => key[..24];

    public static string Key(string script, int step, string instruction, string? name, string route, string engine)
    {
        var named = !string.IsNullOrWhiteSpace(name);
        var parts = new JsonArray(JsonValue.Create(KeyVersion), JsonValue.Create(named ? "cache:" + name!.Trim() : script),
            named ? null : JsonValue.Create(step), JsonValue.Create(Normalize(instruction)), JsonValue.Create(route), JsonValue.Create(engine));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(parts.ToJsonString())));
    }

    public static string Normalize(string s) => Regex.Replace(s.Normalize(NormalizationForm.FormC), @"\s+", " ").Trim();

    // e2e's route.ts: a minted path segment or query value (a UUID, hex, a number, a long mixed id, PROJ-016, a date or token
    // in a query) reads as :id, so a recording follows the app to another record.
    static readonly Regex[] MintedSegment =
    [
        new(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^[0-9a-f]{8,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^\d+$"),
        new(@"^(?=(?:[^\d]*\d){2})(?=.*[A-Za-z])[A-Za-z0-9_-]{12,}$"),
        new(@"^[A-Za-z]+-\d{2,}$"),
        new(@"\s"),
    ];
    static readonly Regex[] MintedValue =
    [
        .. MintedSegment,
        new(@"^(?=(?:[^\d]*\d){2})(?=.*[A-Za-z])[\w.~+/=:-]{12,}$"),
        new(@"^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$"),
    ];

    static bool Minted(string s, Regex[] rules) => s.Length > 0 && rules.Any(r => r.IsMatch(s));

    // A location as the cache compares it: on the app's own origin (baseUrl's, or any when there is none) its path, query and
    // fragment, with minted parts as :id and the query sorted; another origin keeps its origin in front.
    public static string Route(string url, Uri? baseUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !u.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return url;
        static string Segments(string path) => string.Join('/', path.Split('/').Select(s => { var d = Uri.UnescapeDataString(s); return Minted(d, MintedSegment) ? ":id" : d; }));
        var query = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var eq = p.IndexOf('=');
            var k = Uri.UnescapeDataString(eq < 0 ? p : p[..eq]);
            var v = eq < 0 ? null : Uri.UnescapeDataString(p[(eq + 1)..].Replace('+', ' '));
            return (Minted(k, MintedValue) ? ":id" : k) + (v is null ? "" : "=" + (Minted(v, MintedValue) ? ":id" : v));
        }).Order(StringComparer.Ordinal).ToList();
        var route = Segments(u.AbsolutePath) + (query.Count > 0 ? "?" + string.Join('&', query) : "") + (u.Fragment.Length > 1 ? "#" + Segments(u.Fragment[1..]) : "");
        var own = baseUrl is null || string.Equals(u.GetLeftPart(UriPartial.Authority), baseUrl.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
        return own ? route : u.GetLeftPart(UriPartial.Authority) + route;
    }

    // ---- files ----


    public static JsonObject? Read(string file)
    {
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null; }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    public static void Write(string file, JsonObject recording)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, recording.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        File.Move(temp, file, overwrite: true);
    }

    public static bool Truncated(JsonObject r) => r["truncated"]?.GetValue<bool>() == true;
    public static JsonArray Actions(JsonObject r) => r["actions"] as JsonArray ?? [];

    // The pending file a run writes when it stops at an agent step: the key and where the step starts, no actions yet.
    public static JsonObject Stub(Context c, string key, int step, string instruction, string? name, string route, string engine) => new()
    {
        ["version"] = 1,
        ["key"] = key,
        ["script"] = c.Rel,
        ["step"] = step,
        ["cache"] = name,
        ["instruction"] = instruction,
        ["startRoute"] = route,
        ["engine"] = engine,
        ["source"] = null,
        ["recorded"] = null,
        ["truncated"] = false,
        ["uniques"] = QaUnique.Used(),
        ["actions"] = new JsonArray(),
    };

    // ---- one action as it is stored ----

    static readonly string[] Kinds = ["click", "fill", "select", "check", "uncheck", "press"];

    // The action to store from what was done, or a usage error. A secret never stays: a reference stays a reference, a password
    // field typed by hand becomes SecretReference (with a note), a text over MaxTyped is dropped and truncates the recording.
    public static JsonObject Stored(string kind, JsonObject? target, string? value, string? key, bool secret, List<string> notes, ref bool truncated)
    {
        if (!Kinds.Contains(kind)) throw new QaUsage($"a recorded action is one of {string.Join(", ", Kinds)}, not \"{kind}\".");
        if (kind != "press" && (target is null || Tiers(target).Count == 0))
            throw new QaUsage($"a recorded {kind} has no target to find again: it needs a test id, a role with an accessible name, a label, a placeholder or a shown text.");
        var a = new JsonObject { ["do"] = kind };
        if (target is not null) a["target"] = Clean(target);
        if (kind == "press") a["key"] = key is { Length: > 0 } ? key : throw new QaUsage("a recorded press needs its key.");
        if (kind is "fill" or "select")
        {
            var password = secret || target?["secret"]?.GetValue<bool>() == true || target?["type"]?.GetValue<string>() == "password";
            if (value is not null && (value.StartsWith("$env:", StringComparison.Ordinal) || value.StartsWith("$account:", StringComparison.Ordinal)))
            {
                a["value"] = value;
                if (password) a["secret"] = true;
            }
            else if (password)
            {
                a["value"] = SecretReference;
                a["secret"] = true;
                var note = $"a password field was typed by hand; the recording stores {SecretReference} (never the value). Set it before a replay, or change the recording to another $env: or $account:<role>.password reference.";
                if (!notes.Contains(note)) notes.Add(note);
            }
            else if (value is null || value.Length > MaxTyped)
            {
                a["value"] = null;
                truncated = true;
                notes.Add($"a typed text is over {MaxTyped} characters (or missing): the recording is truncated and never replays. Split the step, or write a fill step.");
            }
            else a["value"] = value;
        }
        return a;
    }

    static readonly string[] DescriptorKeys = ["role", "name", "testId", "label", "placeholder", "text", "tag", "type", "secret", "frame"];

    static JsonObject Clean(JsonObject t)
    {
        var o = new JsonObject();
        foreach (var k in DescriptorKeys)
            if (t[k] is JsonValue v && (v.TryGetValue<string>(out var s) ? s.Length > 0 : v.TryGetValue<bool>(out var b) && b)) o[k] = v.DeepClone();
        return o;
    }

    static string? Text(JsonObject t, string k) => t[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    // The locators a target is found again by, in order (e2e's descriptor tiers): the test id; the role with its accessible name;
    // the label; the placeholder; the shown text only when nothing else names it. Each matches the whole text, never fuzzy. A
    // target inside iframes ("frame": "frame:#pay >> frame:[name=x]") is looked for in the same frames.
    public static List<string> Tiers(JsonObject t)
    {
        var list = new List<JsonObject>();
        if (Text(t, "testId") is { } id) list.Add(new JsonObject { ["testid"] = id });
        if (Text(t, "role") is { } role && Text(t, "name") is { } name) list.Add(new JsonObject { ["role"] = role, ["name"] = name, ["exact"] = true });
        if (Text(t, "label") is { } label) list.Add(new JsonObject { ["label"] = label, ["exact"] = true });
        if (Text(t, "placeholder") is { } ph) list.Add(new JsonObject { ["placeholder"] = ph, ["exact"] = true });
        if (list.Count == 0 && Text(t, "text") is { } text) list.Add(new JsonObject { ["shown"] = text, ["exact"] = true });
        if (Text(t, "frame") is { } frame) foreach (var o in list) o["in"] = frame;
        return list.Select(o => o.ToJsonString()).ToList();
    }

    public static string Show(JsonObject? t) => t is null ? "the page"
        : (Text(t, "frame") is { } frame && frame.StartsWith("frame:", StringComparison.Ordinal) ? frame + " >> " : "") + (Text(t, "testId") is { } id ? $"testid:{id}"
        : $"{Text(t, "role") ?? Text(t, "tag") ?? "element"}{(Text(t, "name") ?? Text(t, "label") ?? Text(t, "placeholder") ?? Text(t, "text")) switch { null => "", var n => " \"" + n + "\"" }}");

    // ---- end anchors (e2e's anchors.ts, smaller) ----

    static readonly HashSet<string> Announcements = ["alert", "alertdialog", "status", "log", "dialog"];
    static readonly Regex[] Volatile =
    [
        new(@"\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}"),
        new(@"\b(?=[A-Za-z0-9_-]*\d)(?=[A-Za-z0-9_-]*[A-Za-z])[A-Za-z0-9_-]{12,}\b"),
        new(@"\b\d+\s*(?:ms|s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?|weeks?|months?|years?)\s+ago\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b\d{4}-\d{2}-\d{2}\b"),
        new(@"\b\d{1,2}[/.]\d{1,2}[/.]\d{2,4}\b"),
        new(@"\b\d{1,2}:\d{2}(?::\d{2})?\b"),
        new(@"^\d+$"),
    ];
    const int MaxAnchors = 12;

    static string Canon(JsonObject a) => new JsonObject(a.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString();

    static Dictionary<string, (JsonObject Anchor, int Count, int Order)> Count(JsonNode? snapshot)
    {
        var map = new Dictionary<string, (JsonObject, int, int)>();
        var i = 0;
        foreach (var a in (snapshot?["anchors"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var k = Canon(a);
            map[k] = map.TryGetValue(k, out var had) ? (had.Item1, had.Item2 + 1, had.Item3) : (a, 1, i);
            i++;
        }
        return map;
    }

    static bool IsVolatile(JsonObject a) => a.Where(p => p.Key is "name" or "text" or "value").Any(p => p.Value?.GetValue<string>() is { } s && Volatile.Any(r => r.IsMatch(s)));

    static bool HasSecret(JsonObject a, IReadOnlyCollection<string> secrets) =>
        secrets.Count > 0 && a.Any(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && secrets.Any(x => s.Contains(x, StringComparison.Ordinal)));

    // The step's delta between the snapshot it started on and the one it ended on: anchors that appeared and vanished
    // (a changed state is one of each), announcements first, volatile text left out while a stable anchor exists, no anchor
    // that holds a secret value, and the route it ended on.
    public static JsonObject Delta(JsonNode? start, JsonNode? end, Uri? baseUrl, IReadOnlyCollection<string> secrets)
    {
        // A run-unique value (QaUnique) is a slot in the file, so anchors that hold it are stable, not volatile, and replay with the next value.
        static JsonNode? Slots(JsonNode? s) => s is null || QaUnique.Used() is null ? s
            : new JsonObject { ["url"] = s["url"]?.DeepClone(), ["anchors"] = QaUnique.Map(s["anchors"], QaUnique.TemplateCurrent) };
        var before = Count(Slots(start));
        var after = Count(Slots(end));
        JsonArray Side(Dictionary<string, (JsonObject Anchor, int Count, int Order)> from, Dictionary<string, (JsonObject Anchor, int Count, int Order)> other)
        {
            var list = from.Where(p => p.Value.Count > (other.TryGetValue(p.Key, out var o) ? o.Count : 0) && !HasSecret(p.Value.Anchor, secrets))
                .Select(p => p.Value).OrderBy(v => Announcements.Contains(v.Anchor["role"]?.GetValue<string>() ?? "") ? 0 : 1).ThenBy(v => v.Order).Select(v => v.Anchor).ToList();
            if (list.Any(a => !IsVolatile(a))) list = list.Where(a => !IsVolatile(a)).ToList();
            return new JsonArray([.. list.Take(MaxAnchors).Select(a => (JsonNode)a.DeepClone())]);
        }
        return new JsonObject
        {
            ["appeared"] = Side(after, before),
            ["vanished"] = Side(before, after),
            ["endRoute"] = QaUnique.TemplateCurrent(Route(end?["url"]?.GetValue<string>() ?? "", baseUrl)),
        };
    }

    static int CountOf(Dictionary<string, (JsonObject Anchor, int Count, int Order)> map, JsonObject a) => map.TryGetValue(Canon(a), out var v) ? v.Count : 0;

    // What does not hold of the recorded anchors on the page now (start: the replay's own first snapshot). Empty: the delta happened again.
    public static List<string> Unmet(JsonObject anchors, JsonNode? start, JsonNode? now, Uri? baseUrl)
    {
        var problems = new List<string>();
        anchors = (JsonObject)QaUnique.Map(anchors, QaUnique.Fill)!;
        var s = Count(start);
        var n = Count(now);
        var appeared = (anchors["appeared"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var vanished = (anchors["vanished"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var a in appeared) if (CountOf(n, a) == 0) problems.Add($"{Show(a)}{States(a)} did not appear");
        foreach (var a in vanished) if (CountOf(n, a) > 0 && CountOf(n, a) >= CountOf(s, a)) problems.Add($"{Show(a)}{States(a)} did not go away");
        var routeNow = Route(now?["url"]?.GetValue<string>() ?? "", baseUrl);
        if (anchors["endRoute"]?.GetValue<string>() is { } route && route != routeNow) problems.Add($"the step ended on {routeNow}; the recording ended on {route}");
        // e2e's deltaEvidenced: a screen that already read the same before the replay is no proof the step did anything.
        if (problems.Count == 0 && appeared.Count + vanished.Count > 0 && appeared.Concat(vanished).All(a => CountOf(n, a) == CountOf(s, a))
            && Route(start?["url"]?.GetValue<string>() ?? "", baseUrl) == routeNow)
            problems.Add("nothing the recording changed changed in this replay (the screen read the same before the actions)");
        return problems;
    }

    static readonly string[] StateKeys = ["checked", "selected", "expanded", "pressed", "disabled"];

    internal static string States(JsonObject a) => (a["frame"]?.GetValue<string>() is { } f ? $" (in frame {f})" : "") + string.Concat(StateKeys.Where(k => a[k] is not null).Select(k => $" [{k}]"))
        + (a["value"]?.GetValue<string>() is { } v ? $" (value \"{v}\")" : "");

    public static async Task<JsonNode?> Snapshot(CdpEngine cdp) => JsonNode.Parse((await cdp.Anchors("data-testid")).GetRawText());

    // What the last located element is, read in the frame it is in; "frame" names the frames the locator went through.
    public static async Task<JsonObject?> Describe(CdpEngine cdp)
    {
        var d = await cdp.E2eLast("window.__omlE2e.descriptor(window.__omlqaLast, 'data-testid')");
        if (d.ValueKind != JsonValueKind.Object || JsonNode.Parse(d.GetRawText()) is not JsonObject o) return null;
        if (cdp.LastFrames is { } frames) o["frame"] = frames;
        return o;
    }

    // ---- `oml browser do` in a session ----

    static readonly string[] DoKinds = ["click", "fill", "select", "check", "uncheck", "press"];

    // browser do <click|check|uncheck> <target> | <fill|select> <target> <text> | press <key> [<target>]: one action in the
    // session's browser, as a script step runs it. When the last run stopped at an agent step, the action is added to its
    // recording, its target described by e2e's reader.
    public static async Task<(int, JsonObject)> Do(string[] args, (IQaEngine Engine, string? Note)? shared)
    {
        if (shared is not { } session)
            throw new QaUsage("browser do acts in a browser session: run oml browser start, then oml browser run <script> (it stops at the agent step), then oml browser do.");
        if (args.Length < 3 || !DoKinds.Contains(args[1]))
            throw new QaUsage("browser do <click|check|uncheck> <target> | <fill|select> <target> <text> | press <key> [<target>]. A target is a locator such as role:button[name=\"Save\"], label:Email or testid:save.");
        var kind = args[1];
        var positional = kind is "fill" or "select" ? 2 : kind == "press" && args.Length > 3 && !args[3].StartsWith("--", StringComparison.Ordinal) ? 2 : 1;
        if (args.Length < 2 + positional) throw new QaUsage($"browser do {kind}: give the target and the text, such as oml browser do {kind} label:Name \"Ana\".");
        var o = QaCommand.Options(args[(2 + positional)..]);
        var browser = session.Engine;
        var timeout = o.Int("--timeout", 15_000);
        string? target = kind == "press" ? (positional == 2 ? args[3] : null) : args[2];
        var value = kind is "fill" or "select" ? args[3] : null;
        var key = kind == "press" ? args[2] : null;
        JsonNode TargetNode(string t) => t.TrimStart().StartsWith('{') ? JsonNode.Parse(t)! : JsonValue.Create(t);
        var step = kind switch
        {
            "fill" or "select" => new JsonObject { [kind] = new JsonObject { [target!] = value } },
            "press" => new JsonObject { ["press"] = target is null ? JsonValue.Create(key) : new JsonObject { ["key"] = key, ["target"] = TargetNode(target) } },
            _ => new JsonObject { [kind] = TargetNode(target!) },
        };
        if (kind == "click") step["allowDestructive"] = true;   // the agent chose this click; the script's own clicks keep the guard
        using var doc = JsonDocument.Parse(step.ToJsonString());
        var runner = new QaRunner(browser, null, timeout, Path.Combine(Path.GetTempPath(), "oml-browser", "do"), person: null) { DescribeNext = target is not null && browser is CdpEngine };
        var result = await runner.Step(1, doc.RootElement);
        result.Remove("n");
        var described = runner.Described;
        var password = described?["secret"]?.GetValue<bool>() == true || described?["type"]?.GetValue<string>() == "password";
        if (password && value is not null && !value.StartsWith("$env:", StringComparison.Ordinal) && !value.StartsWith("$account:", StringComparison.Ordinal))
            result["do"] = $"{kind} {target}=<secret>";
        var ok = result["ok"]?.GetValue<bool>() == true;
        if (ok && Awaiting is { } file && Read(file) is { } pending)
        {
            var notes = new List<string>();
            var truncated = Truncated(pending);
            var actions = Actions(pending);
            if (actions.Count >= MaxActions) { truncated = true; notes.Add($"over {MaxActions} actions: the recording is truncated and never replays. Split the step into smaller agent steps."); }
            else if (target is not null && described is null) notes.Add("the target was not described (it left the page before oml read it); this action is not recorded. Do the step again from its start.");
            else
            {
                var uniques = pending["uniques"] as JsonObject;
                try { actions.Add(Stored(kind, QaUnique.Map(described, s => QaUnique.Template(s, uniques)) as JsonObject, value is null ? null : QaUnique.Template(value, uniques), key, password, notes, ref truncated)); }
                catch (QaUsage e) { notes.Add(e.Message + " This action is not recorded."); }
            }
            pending["truncated"] = truncated;
            pending["source"] = "do";
            pending["recorded"] = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
            Write(file, pending);
            result["recorded"] = new JsonObject
            {
                ["step"] = pending["step"]?.DeepClone(),
                ["actions"] = actions.Count,
                ["file"] = file,
                ["truncated"] = truncated ? true : null,
                ["target"] = described?.DeepClone(),
                ["notes"] = notes.Count > 0 ? new JsonArray([.. notes.Select(x => (JsonNode)x)]) : null,
                ["next"] = $"when the step is done, run the script again: oml browser run {pending["script"]}. oml replays these actions and saves them when the next check passes.",
            };
        }
        else if (ok && Awaiting is null) result["recorded"] = "no: no run is waiting at an agent step in this session (oml browser run <script> stops at one).";
        return (ok ? 0 : 1, QaCommand.Prune(result));
    }

    // ---- `oml browser cache` ----

    public static int Command(string[] args)
    {
        if (args.Length == 0) throw new QaUsage(Usage);
        var (positional, options) = Split(args[1..], ["--dir", "--script", "--step"], ["--all"]);
        switch (args[0])
        {
            case "list": TerminalOutput.PrintNode(List(options)); return 0;
            case "show" when positional.Count == 1: TerminalOutput.PrintNode(Find(options, positional[0]).Recording); return 0;
            case "clear": TerminalOutput.PrintNode(Clear(options, positional)); return 0;
            case "save" when positional.Count == 1: TerminalOutput.PrintNode(Save(options, positional[0])); return 0;
            default: throw new QaUsage(Usage);
        }
    }

    const string Usage = "oml browser cache list [--dir <project> | --script <file>] | show <id> | clear <id>... | clear --script <file> | clear --all | save --script <file> --step <n> <recording.json>";

    static (List<string>, Dictionary<string, string?>) Split(string[] args, string[] valued, string[] flags)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string?>();
        for (var i = 0; i < args.Length; i++)
            if (valued.Contains(args[i]) && i + 1 < args.Length) options[args[i]] = args[++i];
            else if (flags.Contains(args[i])) options[args[i]] = null;
            else if (args[i].StartsWith("--", StringComparison.Ordinal)) throw new QaUsage($"Unknown or incomplete option {args[i]}. {Usage}");
            else positional.Add(args[i]);
        return (positional, options);
    }

    static string FolderFor(Dictionary<string, string?> o) => FolderOf(
        o.GetValueOrDefault("--dir") is { } dir ? Path.GetFullPath(dir)
        : o.GetValueOrDefault("--script") is { } script ? RootFor(script)
        : ProjectConfig.RootOf(Environment.CurrentDirectory) ?? Environment.CurrentDirectory);

    static IEnumerable<(string File, string State)> Files(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var f in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal))
            yield return (f, f.EndsWith(".stale.json", StringComparison.OrdinalIgnoreCase) ? "stale" : "saved");
        var pending = Path.Combine(folder, "pending");
        if (Directory.Exists(pending))
            foreach (var f in Directory.EnumerateFiles(pending, "*.json").Order(StringComparer.Ordinal)) yield return (f, "pending");
    }

    static JsonObject List(Dictionary<string, string?> o)
    {
        var folder = FolderFor(o);
        var only = o.GetValueOrDefault("--script") is { } s ? new Context(s, null, false).Rel : null;
        var list = new JsonArray();
        foreach (var (file, state) in Files(folder))
        {
            var r = Read(file);
            if (r is null) { list.Add(new JsonObject { ["file"] = file, ["state"] = "unreadable" }); continue; }
            if (only is not null && r["script"]?.GetValue<string>() != only) continue;
            list.Add(new JsonObject
            {
                ["id"] = Path.GetFileName(file).Split('.')[0],
                ["state"] = Truncated(r) ? "truncated" : state == "pending" && Actions(r).Count == 0 ? "waiting" : state,
                ["script"] = r["script"]?.DeepClone(),
                ["step"] = r["step"]?.DeepClone(),
                ["cache"] = r["cache"]?.DeepClone(),
                ["instruction"] = r["instruction"]?.DeepClone(),
                ["actions"] = Actions(r).Count,
                ["source"] = r["source"]?.DeepClone(),
                ["recorded"] = r["recorded"]?.DeepClone(),
                ["file"] = file,
            });
        }
        return QaCommand.Prune(new JsonObject { ["folder"] = folder, ["recordings"] = list, ["count"] = list.Count });
    }

    static (string File, JsonObject Recording) Find(Dictionary<string, string?> o, string id)
    {
        var folder = FolderFor(o);
        foreach (var (file, _) in Files(folder))
            if (Path.GetFileName(file).StartsWith(id, StringComparison.OrdinalIgnoreCase) && id.Length >= 6 && Read(file) is { } r) return (file, r);
        throw new QaUsage($"No recording {id} in {folder}. oml browser cache list shows them.");
    }

    // Deletes recordings, only files inside the cache folder.
    static JsonObject Clear(Dictionary<string, string?> o, List<string> ids)
    {
        var folder = Path.GetFullPath(FolderFor(o));
        var only = o.GetValueOrDefault("--script") is { } s ? new Context(s, null, false).Rel : null;
        if (ids.Count == 0 && only is null && !o.ContainsKey("--all"))
            throw new QaUsage("browser cache clear: name what to clear: one or more ids (oml browser cache list), --script <file>, or --all.");
        var removed = new JsonArray();
        foreach (var (file, _) in Files(folder).ToList())
        {
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(full);
            var pick = o.ContainsKey("--all") || ids.Any(i => i.Length >= 6 && name.StartsWith(i, StringComparison.OrdinalIgnoreCase))
                || only is not null && Read(full)?["script"]?.GetValue<string>() == only;
            if (!pick) continue;
            File.Delete(full);
            removed.Add(full);
        }
        return new JsonObject { ["folder"] = folder, ["cleared"] = removed.Count, ["files"] = removed };
    }

    // browser cache save --script <file> --step <n> <recording.json>: the recorder snippet's recording (from the agent's own
    // browser) becomes the pending recording of that agent step; the next run replays it and keeps it when the next check passes.
    static JsonObject Save(Dictionary<string, string?> o, string recordingFile)
    {
        var script = o.GetValueOrDefault("--script") ?? throw new QaUsage("browser cache save: give --script <file> and --step <n>.");
        if (!int.TryParse(o.GetValueOrDefault("--step"), System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1) throw new QaUsage("browser cache save: --step is the agent step's number (1 is the first step).");
        var root = QaCommand.ReadQaFile(script);
        if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() < n)
            throw new QaUsage($"{script} has no step {n}.");
        var step = steps[n - 1];
        if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("act", out var act) || act.GetString() is not { Length: > 0 } instruction)
            throw new QaUsage($"step {n} of {script} is not an agent step ({{\"act\": \"...\"}}).");
        var name = step.TryGetProperty("cache", out var c) ? c.GetString() : null;
        Uri? baseUrl = root.TryGetProperty("baseUrl", out var b) && b.GetString() is { } bt && Uri.TryCreate(bt.EndsWith('/') ? bt : bt + "/", UriKind.Absolute, out var bu) ? bu : null;
        var context = new Context(script, baseUrl, false);
        if (!File.Exists(recordingFile)) throw new QaUsage($"No recording file at {recordingFile}.");
        JsonNode? given;
        try { given = JsonNode.Parse(File.ReadAllText(recordingFile)); }
        catch (JsonException e) { throw new QaUsage($"{recordingFile} is not valid JSON: {e.Message}"); }
        var list = given as JsonArray ?? given?["actions"] as JsonArray ?? throw new QaUsage($"{recordingFile}: give the recorder's JSON ({{\"start\": ..., \"actions\": [...]}}, from window.__omlRecording.take()).");
        var notes = new List<string>();
        var truncated = given?["truncated"]?.GetValue<bool>() == true;
        if (truncated) notes.Add($"the recorder stopped at {MaxActions} actions: the recording is truncated and never replays. Split the step.");
        if (list.Count == 0) throw new QaUsage($"{recordingFile} has no actions. Run the snippet in the page, do the step there, then take the recording.");
        // The waiting file the run wrote when it stopped at this step says where the step starts.
        var waiting = Files(context.Folder).Where(f => f.State == "pending").Select(f => (f.File, R: Read(f.File)))
            .Where(x => x.R is not null && x.R["script"]?.GetValue<string>() == context.Rel && (x.R["step"]?.GetValue<int>() == n || name is not null && x.R["cache"]?.GetValue<string>() == name)
                && Normalize(x.R["instruction"]?.GetValue<string>() ?? "") == Normalize(instruction))
            .OrderByDescending(x => File.GetLastWriteTimeUtc(x.File)).FirstOrDefault();
        JsonObject pending;
        if (waiting.R is { } w) pending = w;
        else
        {
            var start = given?["start"]?.GetValue<string>() ?? throw new QaUsage($"oml has no waiting file for step {n} and {recordingFile} has no start URL. Run oml browser run {script} first: it stops at the step and writes one.");
            var route = Route(start, baseUrl);
            pending = Stub(context, context.Key(n, instruction, name, route, "cdp"), n, instruction, name, route, "cdp");
        }
        var actions = new JsonArray();
        foreach (var item in list)
        {
            if (item is not JsonObject a) throw new QaUsage($"{recordingFile}: each action is an object such as {{\"do\": \"click\", \"target\": {{...}}}}.");
            if (actions.Count >= MaxActions) { truncated = true; notes.Add($"over {MaxActions} actions: the recording is truncated and never replays."); break; }
            var kind = a["do"]?.GetValue<string>() ?? "";
            if (kind == "frame")
            {
                // The snippet saw the keyboard go into an iframe and nothing of what was done there.
                truncated = true;
                notes.Add($"something was done inside the iframe {a["frame"]?.GetValue<string>() ?? "of the page"}, which the snippet does not see (it records the page it runs in): the recording is truncated and never replays. Do this step in a session with oml browser do (it acts inside iframes of any origin).");
                continue;
            }
            if (a["tooLong"] is not null) { truncated = true; notes.Add($"a typed text is over {MaxTyped} characters: the recording is truncated and never replays."); }
            var uniques = pending["uniques"] as JsonObject;
            actions.Add(Stored(kind, QaUnique.Map(a["target"], s => QaUnique.Template(s, uniques)) as JsonObject, a["value"]?.GetValue<string>() is { } v ? QaUnique.Template(v, uniques) : null, a["key"]?.GetValue<string>(), a["secret"]?.GetValue<bool>() == true, notes, ref truncated));
            if (a["tooLong"] is not null) actions[^1]!["value"] = null;
        }
        pending["actions"] = actions;
        pending["truncated"] = truncated;
        pending["source"] = "recorder";
        pending["recorded"] = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        var file = context.PendingFile(pending["key"]!.GetValue<string>());
        Write(file, pending);
        return QaCommand.Prune(new JsonObject
        {
            ["saved"] = "pending",
            ["file"] = file,
            ["step"] = n,
            ["actions"] = actions.Count,
            ["truncated"] = truncated ? true : null,
            ["notes"] = new JsonArray([.. notes.Select(x => (JsonNode)x)]),
            ["next"] = truncated ? "This recording never replays. Split the agent step into smaller ones and record each."
                : $"oml browser run {script}: oml replays the actions in its own browser and saves the recording when the next check passes.",
        });
    }

    // ---- `oml browser recorder` ----

    public static int Recorder(string[] args)
    {
        var (positional, o) = Split(args, ["--out", "--testid-attr"], ["--full"]);
        if (positional.Count > 0) throw new QaUsage("oml browser recorder [--full] [--testid-attr <attribute>] [--out <file.js>]");
        var snippet = QaE2e.Resource("recorder.js").Replace("__TESTID__", JsonSerializer.Serialize(o.GetValueOrDefault("--testid-attr") ?? "data-testid"));
        if (o.ContainsKey("--full")) snippet = snippet.Replace("/*READER*/null", "(" + QaE2e.Resource("read-semantics.js").Trim().TrimEnd(';') + ")");
        if (o.GetValueOrDefault("--out") is { } outFile)
        {
            File.WriteAllText(outFile, snippet);
            TerminalOutput.PrintObject(new
            {
                written = Path.GetFullPath(outFile),
                chars = snippet.Length,
                full = o.ContainsKey("--full"),
                next = "Run the file's text with your browser's JavaScript tool in the app's page, again after every page load; do the step; then evaluate JSON.stringify(window.__omlRecording.take()), write it to a file, and run oml browser cache save --script <script> --step <n> <file>."
            });
            return 0;
        }
        Console.Out.Write(snippet);
        return 0;
    }
}

// browser run stopped at an agent step: Payload is what the agent reads (or, under --strict-cache, why the run failed).
sealed class QaAgentNeeded(JsonObject payload, bool strict) : Exception("an agent step needs the agent")
{
    public JsonObject Payload { get; } = payload;
    public bool Strict { get; } = strict;
}

// A recorded target matches no element, or several: the recording does not fit the page any more.
sealed class QaStale(string message) : Exception(message);
