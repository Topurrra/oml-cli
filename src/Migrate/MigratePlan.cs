using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

// The pure decisions of `oml migrate plan` that go beyond data and logic, in MigratePlan.*.cs by concern: session
// variables and the content no inspect section lists (this file), export and translation (Translate), the translator's
// context (Context), the 4-screens.json spec, layout and progress (Spec), style sheets (Theme) and the whole plan
// (Assemble). Assemble is the plan as a function of what the child processes print: the shell (Migrate.cs) only passes
// `run` and writes the files, and the unit tests pass canned answers instead of child processes, so the real order of
// calls is what is tested.
static partial class Migrate
{
    static readonly HashSet<string> BasicTypes =
        new(
            [
                "Text",
                "Integer",
                "Long Integer",
                "Decimal",
                "Boolean",
                "Date",
                "Time",
                "Date Time",
                "Phone Number",
                "Email",
                "Currency"],
            StringComparer.OrdinalIgnoreCase);
    internal static bool IsBasicType(string type) =>
        BasicTypes.Contains(type.Trim()) || type.Trim().EndsWith(" Identifier", StringComparison.OrdinalIgnoreCase);

    // The launcher cannot call the secret-name test of oml check (it lives in Core, private), so this is a small one of
    // its own: the same words, plus pin, ssn and card. It looks at the words of a CamelCase or snake_case name, so
    // ShippingMethod is not a pin.
    static readonly string[] SecretWords =
        [
            "password",
            "passwd",
            "secret",
            "token",
            "apikey",
            "privatekey",
            "accesskey",
            "clientkey",
            "connectionstring",
            "credential"];

    internal static bool SensitiveName(string name)
    {
        var words =
            Regex.Matches(name, @"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+").Select(m => m.Value.ToLowerInvariant()).ToArray();
        var joined = string.Concat(words);
        return SecretWords.Any(joined.Contains)
            || words.Any(w => w is "pin" or "ssn" or "card");
    }

    // A session variable is "client" when only screens and blocks use it, it holds a basic type and its name is not
    // sensitive; the reasons otherwise are said in plain words. serverActions are the copied server and service actions
    // whose describe text names Session.<Name>. threads: the plan can pass the value to the copied server logic as an
    // input (ThreadSession); without it, server use is a reason for a person.
    internal static (string decision, string why) DecideSession(
        string name,
        string type,
        string[] serverActions,
        bool usedByScreens,
        bool hasDefault = false,
        bool threads = false)
    {
        var why = new List<string>();
        if (serverActions.Length > 0 && !threads)
            why.Add(
                $"used by copied server logic ({string.Join(", ", serverActions)}): client variables do not exist on the server, so the value must come in as an input parameter or be read on the server");
        if (!IsBasicType(type)) why.Add($"its type ({(type.Length > 0 ? type : "unknown")}) is not a basic type");
        if (SensitiveName(name))
            why.Add(
                "its name looks sensitive and a client variable can be read by the user: never put it in the browser");
        if (!usedByScreens && serverActions.Length == 0)
            why.Add("no screen or block was found using it, so check by hand whether it is still needed");
        if (why.Count > 0) return ("manual", string.Join("; ", why));
        var head = serverActions.Length > 0
            ? $"a basic type: becomes a client variable of the same name in 4-screens.json; the copied server actions that read it ({string.Join(", ", serverActions)}) get it as an input (2-source.json), and screens pass Client.{name}"
            : "used only by screens and blocks and a basic type: becomes a client variable of the same name in 4-screens.json";
        return (
            "client",
            head
                + (hasDefault ? ", with its default value"
                : "; its default value is not read (this inspect does not give it), so set it by hand if it had one"));
    }

    // Reactive has no session variables. A session variable that copied server logic reads (and does not write) stays
    // in the browser as a client variable and reaches the server as an input: every copied action that reads
    // Session.<Name> gets an input (the variable's name, or Session<Name> when the action has a name like it already)
    // with the variable's default, its reads become that input (rewrite), and every copied action that calls one of
    // them gets the input too and passes it on (setArgs), up to the screens, which pass Client.<Name> (SessionInputs).
    // A caller with no session (a timer, a process) passes nothing, so the input's default is used, as the session
    // variable's default was. Returns the edits for 2-source.json and the input of each action, or why it cannot be
    // done.
    internal sealed record SessionThread(List<JsonObject> Edits, Dictionary<string, string> InputOf, string? Why);

    internal static SessionThread ThreadSession(
        string variable,
        string type,
        string? def,
        IReadOnlyList<string> readers,
        IReadOnlyDictionary<string, string> texts,
            IReadOnlyList<ActionCall> calls,
            IReadOnlyList<(string query, string name)> logic)
    {
        var queryOf = logic.ToDictionary(l => l.name, l => l.query, StringComparer.OrdinalIgnoreCase);
        var writes =
            new Regex(
                @"(?m)^\s*set Session\." + Regex.Escape(variable) + @"(?![\w])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (readers.FirstOrDefault(a => texts.TryGetValue(a, out var t) && writes.IsMatch(t)) is { } writer)
            return new(
                [],
                [],
                $"copied server logic writes it ({writer}), and a value written on the server cannot reach the browser's copy");
        var needs = new HashSet<string>(readers, StringComparer.OrdinalIgnoreCase);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var c in calls)
                if (needs.Contains(c.Callee) && !needs.Contains(c.Caller) && queryOf.ContainsKey(c.Caller))
                    grew |= needs.Add(c.Caller);
        }
        if (needs.FirstOrDefault(a => !queryOf.ContainsKey(a)) is { } unknown)
            return new([], [], $"{unknown} is not one of the copied actions");
        string Param(string action)
        {
            var text = texts.GetValueOrDefault(action) ?? "";
            var own =
                new Regex(
                    @"(?<![\w.])" + Regex.Escape(variable) + @"(?!\w)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return own.IsMatch(
                Regex.Replace(
                    text,
                    @"Session\." + Regex.Escape(variable),
                    "",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) ? "Session" + variable : variable;
        }
        var inputOf = needs.ToDictionary(a => a, Param, StringComparer.OrdinalIgnoreCase);
        var edits = new List<JsonObject>();
        foreach (var a in needs.Order(StringComparer.Ordinal))
        {
            var input = new JsonObject { ["name"] = inputOf[a], ["type"] = type, ["mandatory"] = false };
            if (!string.IsNullOrEmpty(def)) input["default"] = def;
            edits.Add(
                new JsonObject { ["op"] = "addVariables", ["action"] = queryOf[a], ["inputs"] = new JsonArray(input) });
        }
        foreach (var a in readers.Order(StringComparer.Ordinal))
            edits.Add(
                new JsonObject
                {
                    ["op"] = "rewrite",
                    ["element"] = queryOf[a],
                    ["from"] = "Session." + variable,
                    ["to"] = inputOf[a]
                });
        foreach (var c in calls.Where(c => needs.Contains(c.Callee) && needs.Contains(c.Caller)))
            edits.Add(
                new JsonObject
                {
                    ["op"] = "setArgs",
                    ["element"] = c.Path,
                    ["args"] = new JsonObject { [inputOf[c.Callee]] = inputOf[c.Caller] }
                });
        return new(edits, inputOf, null);
    }

    // The server store for the session variables that cannot live in the browser (written by server logic, a sensitive
    // name, a record or list) but that copied server logic uses. 2-source.json creates, in the working copy (so the
    // copy brings them along):
    //   - the entity SessionValue (SessionKey, UserId, Name, Value as JSON, ChangedOn), one row per variable, session
    //   key and user;
    //   - per variable a structure SessionBox_<X> { Value } (any type serializes the same way) and the server actions
    //     GetSession_<X>(SessionKey) (a function: the stored value, else the variable's default) and
    //     SetSession_<X>(SessionKey, Value).
    // Edits: every copied action that uses one of them, and every copied caller of those, gets the input SessionKey and
    // passes it on; a reader's Session.<X> becomes GetSession_<X>(SessionKey); a writer gets a local Session<X>, loaded
    // after Start and saved by SetSession_<X> after each Assign that writes it. Screens pass Client.SessionKey, a key
    // the browser makes once (4-screens.json). A row is read only for the signed-in user (UserId = GetUserId()), so a
    // key alone does not reach another user's values.
    internal sealed record StoreVariable(string Name, string Type, string? Default, string[] Users);
    internal sealed record SessionStorePlan(
        JsonObject Creation, List<JsonObject> Edits, List<string> Actions, List<string> CopyPaths);

    internal const string SessionKey = "SessionKey";

    internal static SessionStorePlan StoreSessions(
        IReadOnlyList<StoreVariable> vars,
        IReadOnlyList<ActionCall> calls,
        IReadOnlyList<SessionWrite> writes,
        IReadOnlyList<(string query, string name)> logic)
    {
        var queryOf = logic.ToDictionary(l => l.name, l => l.query, StringComparer.OrdinalIgnoreCase);
        var structures = new JsonArray();
        var actions = new JsonArray();
        var copy = new List<string> { "SessionValue" };
        foreach (var v in vars)
        {
            var box = $"SessionBox_{v.Name}";
            structures.Add(BoxStructure(v, box));
            var filters =
                new JsonArray(
                    $"SessionValue.SessionKey = {SessionKey}",
                    $"SessionValue.Name = \"{v.Name}\"",
                    "SessionValue.UserId = GetUserId()");
            actions.Add(GetSessionAction(v, box, filters));
            actions.Add(SetSessionAction(v, box, filters));
            copy.AddRange([box, $"GetSession_{v.Name}", $"SetSession_{v.Name}"]);
        }
        var creation = new JsonObject
        {
            ["entities"] = new JsonArray(SessionValueEntity()),
            ["structures"] = structures,
            ["serverActions"] = actions
        };
        // Who needs the key: every copied action that uses a stored variable, and its copied callers, up to the
        // screens.
        var needs =
            new HashSet<string>(
                vars.SelectMany(v => v.Users).Where(queryOf.ContainsKey), StringComparer.OrdinalIgnoreCase);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var c in calls)
                if (needs.Contains(c.Callee) && !needs.Contains(c.Caller) && queryOf.ContainsKey(c.Caller))
                    grew |= needs.Add(c.Caller);
        }
        var edits = new List<JsonObject>();
        foreach (var a in needs.Order(StringComparer.Ordinal)) edits.Add(KeyInputEdit(a, queryOf[a], vars));
        var writers =
            writes.Where(w => vars.Any(v => v.Name.Equals(w.Variable, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var v in vars)
            foreach (var a in v.Users.Where(queryOf.ContainsKey).Order(StringComparer.Ordinal))
                edits.AddRange(
                    VariableUseEdits(
                        v,
                        queryOf[a],
                        writers.Where(
                            w =>
                                w.Action.Equals(a, StringComparison.OrdinalIgnoreCase)
                                && w.Variable.Equals(v.Name, StringComparison.OrdinalIgnoreCase)).ToList()));
        foreach (var c in calls.Where(c => needs.Contains(c.Callee) && needs.Contains(c.Caller)))
            edits.Add(
                new JsonObject
                {
                    ["op"] = "setArgs",
                    ["element"] = c.Path,
                    ["args"] = new JsonObject { [SessionKey] = SessionKey }
                });
        return new(creation, edits, needs.Order(StringComparer.Ordinal).ToList(), copy);
    }

    static JsonObject BoxStructure(StoreVariable v, string box) => new()
    {
        ["name"] = box,
        ["description"] =
            $"The value of the former session variable {v.Name}, as stored in SessionValue (oml migrate).",
        ["attributes"] = new JsonArray(new JsonObject { ["name"] = "Value", ["type"] = v.Type })
    };

    static JsonObject GetSessionAction(StoreVariable v, string box, JsonArray filters)
    {
        var get = new JsonArray(
            new JsonObject
            {
                ["kind"] = "aggregate",
                ["name"] = "Stored",
                ["sources"] = new JsonArray("SessionValue"),
                ["filters"] = filters.DeepClone(),
                ["maxRecords"] = "1",
                ["next"] = "Found"
            },
            new JsonObject
            {
                ["kind"] = "if",
                ["name"] = "Found",
                ["condition"] = "Stored.List.Empty",
                ["true"] = string.IsNullOrEmpty(v.Default) ? "End" : "UseDefault",
                ["false"] = "Parse"
            },
            new JsonObject
            {
                ["kind"] = "jsonDeserialize",
                ["name"] = "Parse",
                ["jsonString"] = "Stored.List.Current.SessionValue.Value",
                ["dataType"] = box,
                ["next"] = "Take"
            },
            new JsonObject
            {
                ["kind"] = "assign",
                ["name"] = "Take",
                ["assign"] = new JsonObject { ["Value"] = "Parse.Data.Value" },
                ["next"] = "End"
            });
        if (!string.IsNullOrEmpty(v.Default))
            get.Add(
                new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = "UseDefault",
                    ["assign"] = new JsonObject { ["Value"] = v.Default },
                    ["next"] = "End"
                });
        return new JsonObject
        {
            ["name"] = $"GetSession_{v.Name}",
            ["function"] = true,
            ["description"] =
                $"The value of the former session variable {v.Name} for this session key and user, else its default (oml migrate).",
            ["inputs"] =
                new JsonArray(new JsonObject { ["name"] = SessionKey, ["type"] = "Text", ["mandatory"] = false }),
            ["outputs"] = new JsonArray(new JsonObject { ["name"] = "Value", ["type"] = v.Type }),
            ["flow"] = get
        };
    }

    static JsonObject SetSessionAction(StoreVariable v, string box, JsonArray filters) => new()
    {
        ["name"] = $"SetSession_{v.Name}",
        ["description"] = $"Stores the former session variable {v.Name} for this session key and user (oml migrate).",
        ["inputs"] =
            new JsonArray(
                new JsonObject { ["name"] = SessionKey, ["type"] = "Text", ["mandatory"] = false },
                new JsonObject { ["name"] = "Value", ["type"] = v.Type, ["mandatory"] = false }),
        ["locals"] =
            new JsonArray(
                new JsonObject { ["name"] = "Box", ["type"] = box },
                new JsonObject { ["name"] = "Row", ["type"] = "SessionValue" }),
        ["flow"] = new JsonArray(
            new JsonObject
            {
                ["kind"] = "assign",
                ["name"] = "Fill",
                ["assign"] = new JsonObject { ["Box.Value"] = "Value" },
                ["next"] = "ToJson"
            },
            new JsonObject { ["kind"] = "jsonSerialize", ["name"] = "ToJson", ["data"] = "Box", ["next"] = "Stored" },
            new JsonObject
            {
                ["kind"] = "aggregate",
                ["name"] = "Stored",
                ["sources"] = new JsonArray("SessionValue"),
                ["filters"] = filters.DeepClone(),
                ["maxRecords"] = "1",
                ["next"] = "Prepare"
            },
            new JsonObject
            {
                ["kind"] = "assign",
                ["name"] = "Prepare",
                ["assign"] = new JsonObject
                {
                    ["Row"] = "Stored.List.Current.SessionValue",
                    ["Row.SessionKey"] = SessionKey,
                    ["Row.Name"] = $"\"{v.Name}\"",
                    ["Row.UserId"] = "GetUserId()",
                    ["Row.Value"] = "ToJson.JSON",
                    ["Row.ChangedOn"] = "CurrDateTime()"
                },
                ["next"] = "Save"
            },
            new JsonObject
            {
                ["kind"] = "execute",
                ["name"] = "Save",
                ["action"] = "CreateOrUpdateSessionValue",
                ["args"] = new JsonObject { ["Source"] = "Row" },
                ["next"] = "End"
            })
    };

    static JsonObject SessionValueEntity() => new()
    {
        ["name"] = "SessionValue",
        ["description"] =
            "The values of the former session variables, by session key and user (oml migrate). Delete old rows with a timer.",
        ["attributes"] = new JsonArray(
            new JsonObject { ["name"] = "SessionKey", ["length"] = 50, ["mandatory"] = true },
            new JsonObject { ["name"] = "UserId", ["type"] = "User Identifier" },
            new JsonObject { ["name"] = "Name", ["length"] = 100, ["mandatory"] = true },
            new JsonObject { ["name"] = "Value", ["length"] = 5000 },
            new JsonObject { ["name"] = "ChangedOn", ["type"] = "Date Time" }),
        ["indexes"] = new JsonArray(new JsonObject { ["attributes"] = new JsonArray("SessionKey", "Name") }),
    };

    // The input SessionKey of a copied action, and a local for each stored variable it uses.
    static JsonObject KeyInputEdit(string action, string query, IReadOnlyList<StoreVariable> vars)
    {
        var edit = new JsonObject
        {
            ["op"] = "addVariables",
            ["action"] = query,
            ["inputs"] =
                new JsonArray(new JsonObject { ["name"] = SessionKey, ["type"] = "Text", ["mandatory"] = false })
        };
        var locals = vars.Where(v => v.Users.Contains(action, StringComparer.OrdinalIgnoreCase))
            .Select(v => (JsonNode?)new JsonObject { ["name"] = "Session" + v.Name, ["type"] = v.Type }).ToArray();
        if (locals.Length > 0) edit["locals"] = new JsonArray(locals);
        return edit;
    }

    // A local holds the value in the action (an expression cannot read a member of a function's result): loaded after
    // Start, saved after each Assign that writes it.
    static List<JsonObject> VariableUseEdits(StoreVariable v, string query, List<SessionWrite> writes)
    {
        var local = "Session" + v.Name;
        var edits = new List<JsonObject>
        {
            new() { ["op"] = "rewrite", ["element"] = query, ["from"] = "Session." + v.Name, ["to"] = local },
            new()
            {
                ["op"] = "insertNodes",
                ["action"] = query,
                ["after"] = "Start",
                ["connector"] = "next",
                ["flow"] =
                    new JsonArray(
                        new JsonObject
                        {
                            ["kind"] = "assign",
                            ["name"] = "Load" + local,
                            ["assign"] = new JsonObject { [local] = $"GetSession_{v.Name}({SessionKey})" }
                        })
            }
        };
        for (var i = 0; i < writes.Count; i++)
            edits.Add(new JsonObject
            {
                ["op"] = "insertNodes",
                ["action"] = query,
                ["after"] = writes[i].Path[(writes[i].Path.LastIndexOf('/') + 1)..],
                ["connector"] = "next",
                ["flow"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "execute",
                    ["name"] = "Save" + local + (i > 0 ? (i + 1).ToString(CultureInfo.InvariantCulture) : ""),
                    ["action"] = $"SetSession_{v.Name}",
                    ["args"] = new JsonObject { [SessionKey] = SessionKey, ["Value"] = local }
                })
            });
        return edits;
    }

    // Variable -> the actions whose describe text names Session.<Variable> as a whole identifier. texts: action query
    // (Kind:Name) -> text.
    internal static Dictionary<string, string[]> SessionUse(
        IReadOnlyDictionary<string, string> texts, IEnumerable<string> variables)
    {
        var use = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in variables)
        {
            var re =
                new Regex(
                    @"(?<![\w.])Session\." + Regex.Escape(v) + @"(?!\w)",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            var actions =
                texts.Where(t => re.IsMatch(t.Value)).Select(t => t.Key[(t.Key.IndexOf(':') + 1)..])
                    .Order(StringComparer.Ordinal).ToArray();
            if (actions.Length > 0) use[v] = actions;
        }
        return use;
    }

    // What becomes of an element that no inspect section lists (otherContent), by its kind name. Inspect writes
    // ReviewModel.Kind, that is the model interface name without its leading I and without "Signature" (ISOAPClient ->
    // SOAPClient, IEmail -> Email); a name with the I is accepted too.
    internal static (string decision, string why) DecideOther(string kind)
    {
        bool Has(string w) => kind.Contains(w, StringComparison.OrdinalIgnoreCase);
        if (Has("WebService") && !Has("Reference"))
            return (
                "stay",
                "exposed SOAP web service: stays in the old module, so its consumers keep working; copy it by hand if the new module must expose it");
        if (Has("SOAP") || Has("WebReference") || Has("Integration"))
            return (
                "copy",
                "consumed SOAP or other integration element: copied by name; its Service Center configuration does not follow, set it again for the new module");
        if (Has("Email"))
            return (
                "translate",
                "email: exported and translated like a screen when its Preparation loads no data (it lands in 4-screens.md)");
        if (Has("Entry"))
            return (
                "manual",
                "entry point: Reactive has no entry points; the URL of a screen or a redirect screen replaces it");
        if (Has("OnException"))
            return (
                "translate",
                "a UI flow's exception handler: translated into onException of 4-screens.json, unless the template's flow of that name has one (a note then says what the old one did)");
        return ("manual", "not covered by oml migrate: rebuild or check it by hand");
    }
}
