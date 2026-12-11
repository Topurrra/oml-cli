using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // The entry of a describe result for each name asked: an object for one name, an array in the order asked for
    // several.
    internal static List<(string name, JsonNode? entry)> Pair(JsonNode result, List<string> names)
    {
        var entries = result is JsonArray arr ? arr.ToArray() : [result];
        return names.Select((n, i) => (n, entries.Length == names.Count ? entries[i] : null)).ToList();
    }

    internal static JsonNode? P(JsonNode? o, string name) =>
        o is JsonObject obj
        ? obj.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;
    internal static string? S(JsonNode? o, string key) =>
        P(o, key) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    internal static bool? B(JsonNode? o, string key) =>
        P(o, key) is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    internal static JsonObject[] Rows(JsonNode? n, string key) =>
        (P(n, key) as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
    internal static string[] Strings(JsonNode? n, string key) =>
        (P(n, key) as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
            .OfType<string>().ToArray() ?? [];
    internal static string[] Names(JsonNode? n, string key) =>
        Rows(n, key).Select(r => S(r, "name")).OfType<string>().ToArray();
    static HashSet<string> Set(IEnumerable<string> x) => new(x, StringComparer.OrdinalIgnoreCase);
    static JsonArray Arr(IEnumerable<string> x) => new(x.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    internal static bool IsTraditional(JsonNode inspect) =>
        (S(inspect, "kind") ?? "").StartsWith("Web", StringComparison.OrdinalIgnoreCase);

    // Module name -> producer file, from the output of `oml inspect --header` (an object for one file, an array for
    // several; a file that is not a module has `error`). The property names are the header record's own (Name, Key,
    // ESpaceType); matched without case.
    internal static (Dictionary<string, string> map, List<string> notes) ProducerMap(JsonNode header, string oldName)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        foreach (var e in header is JsonArray a ? a.ToArray() : [header])
        {
            var path = S(e, "path");
            var name = S(P(e, "info"), "Name");
            if (path is null || name is null)
            {
                if (path is not null) notes.Add($"{path} is not a readable module and was skipped.");
                continue;
            }
            if (name.Equals(oldName, StringComparison.OrdinalIgnoreCase)) continue;
            if (map.TryGetValue(name, out var first))
                notes.Add($"Module {name} is in two files: {first} is used and {path} is ignored.");
            else map[name] = path;
        }
        return (map, notes);
    }

    // Module name -> file of the Reactive (or Mobile) modules among the producers: a migrated producer's blocks can be
    // used from there.
    internal static Dictionary<string, string> ReactiveProducers(JsonNode header)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in header is JsonArray a ? a.ToArray() : [header])
            if (S(e, "path") is { } path && S(P(e, "info"), "Name") is { } name
                && S(P(e, "info"), "ESpaceType") is { } type
                && !type.StartsWith("Web", StringComparison.OrdinalIgnoreCase)) map.TryAdd(name, path);
        return map;
    }

    // A Traditional-only UI kind: the new module cannot reference a web screen, block or theme. `kind` is the interface
    // name Inspect prints for a referenced element (e.GetInterface().Name); matched by the words it must contain.
    static readonly Regex UiKind =
        new("Screen|Block|Theme|Flow", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Kind is Screen, Block or Email (the emails come from otherContent); File is the describe text,
    // screens/<Name>.json is its raw export. QueryKind: the kind word of the path `Kind:Name` when it is not Kind; an
    // email takes the kind inspect printed for it (otherContent).
    internal sealed record Screen(
        string Name, string Kind, string Flow, string[] Inputs, string[] Roles, string File, string? QueryKind = null)
    { public string Query => (QueryKind ?? Kind) + ":" + Name; public string Export => File[..^4] + ".json"; }

    // One session variable of the old module and what becomes of it (item 3 of the plan): client or manual.
    internal sealed record SessionDecision(string Name, string Type, string? Default, string Decision, string Why);
    // A module element that no inspect section lists (otherContent) and what is done with it.
    internal sealed record Other(string Kind, string Name, string Decision, string Why);
    // What the screens and blocks add to the picture before the plan is final: entity actions their logic calls, the
    // session variables they use, and the session variables each copied server or service action uses (variable ->
    // actions). CopyExposed: the person chose to copy the exposed REST and SOAP services too (--copy-exposed).
    internal sealed record Extra(
        IReadOnlyList<Call> ScreenWrites,
        IReadOnlyDictionary<string, string[]> ServerSession,
        IReadOnlySet<string> ScreenSession,
        bool CopyExposed = false,
        IReadOnlyDictionary<string, string>? ServerTexts = null, IReadOnlyList<ActionCall>? ActionCalls =
            null, IReadOnlyList<SessionWrite>? SessionWrites = null,
        bool ServerStore = true)
    { public static readonly Extra None = new([], new Dictionary<string, string[]>(), new HashSet<string>()); }

    internal sealed class Result
    {
        public JsonObject Plan = new(), NewModule = new();
        public JsonObject? Prepare, Source; // Source: the repoint edits for the working copy of the prepared module
        public string Prepared = "", MigrateSource = "", OldName = "";
        public List<string> Notes = [];
        public SortedDictionary<string, int> Counts = new()
        {
            ["stay"] = 0,
            ["copy"] = 0,
            ["client"] = 0,
            ["manual"] = 0
        };
        public SortedDictionary<string, int> RefCounts = new()
        {
            ["add"] = 0,
            ["skip-ui"] = 0,
            ["unresolved"] = 0,
            ["builtin"] = 0
        };
        public int WrapperCreate, WrapperExists;
        public List<string> WrapperNames = [];
        // exposed REST and SOAP services left in the old module: the person may choose to copy them
        public List<string> ExposedKept = [];
        // "Module (A, B)": references the new module needs before the copy, added by hand
        public List<string> Unresolved = [];
        public List<Call> Calls = [];
        public List<Screen> Screens = [];
        // copied server and service actions and processes: described to find entity writes
        public List<(string query, string name)> Logic = [];
        public string[] EntityNames = [];
        public string[] Sessions = [];
        public List<SessionDecision> SessionDecisions = [];
        public List<Other> Others = [];
        public JsonArray ClientVariables = [];
        public JsonObject? ScreensSpec; // 4-screens.json, set when the screens are translated
        public Dictionary<string, string> WrapperMap = new(StringComparer.Ordinal); // entity action -> wrapper name
        // the server store for session variables that cannot live in the browser (StoreSessions)
        public SessionStorePlan? Store;
        // copied action -> inputs that carry a client variable
        public Dictionary<string, List<(string input, string variable)>> SessionInputs =
            new(StringComparer.OrdinalIgnoreCase);
        public bool NoOtherContent; // the inspect of an older Core has no otherContent key
    }

    static readonly string[] EntityOps = ["Create", "CreateOrUpdate", "Update", "Delete"];
    // Platform actions that act on a Traditional Web page from the server. Copied as they are, they do nothing useful
    // in Reactive.
    static readonly HashSet<string> PageOnly = new(StringComparer.Ordinal)
    {
        "RunJavaScript",
        "AddJavaScriptTag",
        "AddStyleSheetTag",
        "AddMetaTag",
        "AddFavicon",
        "AddPostProcessingFilter",
        "IsAjaxRequest"
    };

    // A call between copied actions, from `oml tree`: the caller's name, the call node's exact path, the called action.
    internal sealed record ActionCall(string Caller, string Path, string Callee);

    // One call of an entity action in the copied logic: `element` is the copied element, `path` the path of the Execute
    // node as `oml tree` prints it (the same in the new module), `op` is Create, CreateOrUpdate, Update or Delete.
    internal sealed record Call(string Element, string Path, string Node, string Entity, string Op)
    { public string Wrapper => Entity + "_" + Op; }

    // The Assign nodes of the copied logic that write a session variable (the target of one of their assignments is
    // Session.<Name>...), from the same tree batch: action, node path, variable.
    internal sealed record SessionWrite(string Action, string Path, string Variable);
}
