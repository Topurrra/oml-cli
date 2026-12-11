using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Records;
using OmlCodeMode.Sandbox;

namespace OmlCodeMode.Runtime;

/// <summary>
/// What a host hands the guest beyond the program's <c>args</c>: the original text of numbers given with <c>--arg</c>,
/// the prepared namespace, the session dict, and which extra results to report. It reaches the guest as
/// <see cref="OmlCodeMode.Sandbox.IHostGateway.RunContextJson"/>, the run frame's <c>ctx</c> property (the program
/// never sees it), and the guest answers with the <c>report</c> of its <c>done</c> frame (see <see cref="ApplyOut"/>).
/// The context is recorded in one <c>context</c> log entry and the report in one <c>run_out</c> entry, so verify and
/// resume hand the guest the same thing and compare what it reports; a run that uses none of it has no entry and an
/// unchanged log. </summary>
internal static class RunContext
{
    /// <summary>
    /// A program argument may not be named this: it was the key the run context rode under before the protocol had a
    /// <c>ctx</c> property, and the name stays refused so programs written for either keep working.
    /// </summary>
    public const string Key = "$cm";

    /// <summary>Kind of the log entry that records the context (its Text is the context JSON).</summary>
    public const string EntryKind = "context";

    /// <summary>Compact context JSON for these options, or null when none of them is used.</summary>
    public static string? Build(ExecuteOptions o)
    {
        var hasText = !string.IsNullOrWhiteSpace(o.ArgsTextJson);
        var hasSession = o.SessionJson is not null;
        var hasNamespace = !string.IsNullOrWhiteSpace(o.NamespaceJson);
        var hasInject = !string.IsNullOrWhiteSpace(o.InjectHelper);
        var rules = NormalizeRules(o.ExecRules);
        if (!hasText && o.ResultReprChars <= 0 && !o.Notes && o.VarsBudget <= 0 && !hasSession && !hasNamespace
            && !hasInject && rules.Length == 0)
            return null;

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            if (hasText)
            {
                w.WritePropertyName("at");
                WriteObject(w, "ArgsTextJson", o.ArgsTextJson!, requireStrings: true);
            }

            if (o.ResultReprChars > 0)
                w.WriteNumber("repr", o.ResultReprChars);
            // Typed --arg text has notes to give (the text was used somewhere), so it turns them on.
            if (o.Notes || hasText)
                w.WriteBoolean("notes", true);
            if (o.VarsBudget > 0)
                w.WriteNumber("vars", o.VarsBudget);
            if (hasSession)
            {
                if (o.SessionJson!.Length > o.MaxSessionBytes)
                    throw CodemodeException.UsageError(
                        $"The session is {o.SessionJson.Length} bytes; the limit is {o.MaxSessionBytes}.",
                        "Keep less in the session, or raise MaxSessionBytes.");
                w.WritePropertyName("session");
                WriteObject(w, "SessionJson", o.SessionJson, requireStrings: false);
                // A host-chosen name for the dict ("session" is the default and sends nothing, so such a run's context
                // is unchanged).
                if (!string.IsNullOrEmpty(o.SessionName) && o.SessionName != "session")
                {
                    CheckSessionName(o.SessionName);
                    w.WriteString("sname", o.SessionName);
                }
            }

            if (hasNamespace)
            {
                if (o.NamespaceJson!.Length > o.MaxValueBytes)
                    throw CodemodeException.UsageError(
                        $"NamespaceJson is {o.NamespaceJson.Length} bytes; the limit is {o.MaxValueBytes}.");
                w.WritePropertyName("ns");
                WriteObject(w, "NamespaceJson", o.NamespaceJson, requireStrings: false, requireIdentifierKeys: true);
            }

            if (hasInject)
                w.WriteString("inject", o.InjectHelper);
            if (rules.Length > 0)
            {
                w.WriteStartArray("rules");
                foreach (var rule in rules)
                    w.WriteStringValue(rule);
                w.WriteEndArray();
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>The execution rules a host can switch on (oml's): a top-level <c>return</c> anywhere, the value of a
    /// trailing if/with/try, exit() as an outcome.</summary>
    public static readonly string[] AllRules = ["return", "value", "exit"];

    /// <summary>The rules to send: the distinct known names in a fixed order ("all" is every rule); an unknown name is
    /// a usage error.</summary>
    internal static string[] NormalizeRules(string[]? rules)
    {
        if (rules is not { Length: > 0 })
            return [];
        var on = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rules)
        {
            var name = raw?.Trim().ToLowerInvariant() ?? "";
            if (name == "all")
                on.UnionWith(AllRules);
            else if (Array.IndexOf(AllRules, name) >= 0)
                on.Add(name);
            else
                throw CodemodeException.UsageError(
                    $"Unknown execution rule '{raw}'.", "Use any of: return, value, exit, all.");
        }

        return [.. AllRules.Where(on.Contains)];
    }

    /// <summary>Guest API names a session may not be called: the dict would hide them (or they would hide it) in the
    /// program.</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "args",
            "step",
            "call",
            "call_batch",
            "parallel",
            "search",
            "describe",
            "describe_many",
            "catalog",
            "snippet",
            "ToolError",
            "helpers",
        "search_tools",
            "skills",
            "use_skill",
            "repeat",
            "grep",
            "head",
            "tail",
            "summarize",
            "diff",
            "shape",
            "pick",
            "table",
    };

    private static void CheckSessionName(string name)
    {
        if (!StubGenerator.IsIdentifier(name) || name.StartsWith('_') || ReservedNames.Contains(name))
        {
            throw CodemodeException.UsageError(
                $"SessionName '{name}' cannot name the session.",
                "Use a Python identifier without a leading underscore that is not part of the guest API (args, step, call, ...). \"state\" is allowed: the session then replaces the per-run state in the program.");
        }
    }

    /// <summary>The context JSON a run recorded (the <c>context</c> entry's Text), or null.</summary>
    public static string? FromLog(IEnumerable<LogEntry> entries) =>
        entries.FirstOrDefault(static e => e.Kind == EntryKind)?.Text;

    /// <summary>The newest <c>run_out</c> entry's Text (what the guest reported at the end of the run), or
    /// null.</summary>
    public static string? OutFromLog(IEnumerable<LogEntry> entries) =>
        entries.LastOrDefault(static e => e.Kind == OutEntryKind)?.Text;

    /// <summary>Kind of the log entry that records what the guest reported at the end of the run.</summary>
    public const string OutEntryKind = "run_out";

    /// <summary>Puts a recorded report onto an outcome (every field is additive: null when the run reported
    /// nothing).</summary>
    public static ExecutionOutcome ApplyOut(ExecutionOutcome outcome, string? outJson)
    {
        if (outJson is null)
            return outcome;
        using var doc = JsonDocument.Parse(outJson, GuestJson.ParseOptions);
        var r = doc.RootElement;
        string? repr = null;
        var isRepr = false;
        if (r.TryGetProperty("repr", out var rp) && rp.ValueKind == JsonValueKind.String)
            repr = rp.GetString();
        if (r.TryGetProperty("isRepr", out var ip) && ip.ValueKind == JsonValueKind.True)
            isRepr = true;
        string[]? notes = null;
        if (r.TryGetProperty("notes", out var np) && np.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var n in np.EnumerateArray())
            {
                if (n.ValueKind == JsonValueKind.String && n.GetString() is { } s)
                    list.Add(s);
            }

            notes = list.Count > 0 ? [.. list] : null;
        }

        string? vars = null;
        string? reprs = null;
        OmittedVariable[]? omitted = null;
        if (r.TryGetProperty("vars", out var vp) && vp.ValueKind == JsonValueKind.Object)
            vars = vp.GetRawText();
        if (r.TryGetProperty("reprs", out var rrp) && rrp.ValueKind == JsonValueKind.Object)
            reprs = rrp.GetRawText();
        if (r.TryGetProperty("omitted", out var op) && op.ValueKind == JsonValueKind.Array)
        {
            omitted = [.. op.EnumerateArray().Select(static o => new OmittedVariable(
                o.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                o.TryGetProperty("chars", out var c) && c.TryGetInt32(out var ci) ? ci : 0))];
            if (omitted.Length == 0)
                omitted = null;
        }

        string? session = null;
        if (r.TryGetProperty("session", out var sp) && sp.ValueKind == JsonValueKind.Object)
            session = sp.GetRawText();

        return outcome with
        {
            SessionJson = session,
            ResultRepr = repr,
            ResultIsRepr = isRepr,
            Notes = notes,
            VariablesJson = vars,
            VariableReprsJson = reprs,
            VariablesOmitted = omitted,
        };
    }

    private static void WriteObject(
        Utf8JsonWriter w, string what, string json, bool requireStrings, bool requireIdentifierKeys = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, GuestJson.ParseOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw CodemodeException.UsageError($"{what} must be one JSON object.");
            if (requireIdentifierKeys)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (!StubGenerator.IsIdentifier(p.Name) || p.Name.StartsWith('_'))
                        throw CodemodeException.UsageError(
                            $"{what}: '{p.Name}' is not a usable Python name.",
                            "Names are letters, digits and underscores, not starting with a digit or an underscore, and not a keyword.");
                }
            }
            if (requireStrings
                && doc.RootElement.EnumerateObject().Any(static p => p.Value.ValueKind != JsonValueKind.String))
                throw CodemodeException.UsageError($"{what} must map names to text.");
            doc.RootElement.WriteTo(w);
        }
        catch (JsonException ex)
        {
            throw CodemodeException.UsageError($"{what} is not valid JSON: {ex.Message}");
        }
    }
}
