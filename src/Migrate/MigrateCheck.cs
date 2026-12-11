using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Shared.Terminal;

namespace OmlCli.Migrate;

// `oml migrate check <old.oml> <new.oml>`: is the new Reactive module a correct copy of the old one, beyond the names
// that `migrate status` compares? Each check is pass, warn or fail; exit 1 when one fails.
//   validation   the new module's errors (fail) and warnings (warn)
//   signatures a server or service action in both modules keeps every input and output with its type (a removed or
//   retyped
//                one fails: callers break); an added input warns (expected for session variables the plan threads
//                through)
//   screens a screen in both keeps its inputs (links and destinations pass them). Its roles say who may open it: a new
//   screen
//                that lets in someone the old one did not (Anonymous added; Registered where only custom roles were; a
//                new custom role) fails, as a security change; a role no longer there warns (those users cannot open it
//                now)
//   blocks       a block in both keeps its inputs (warn when one is missing)
//   todos        the "TODO migrate" stubs still in the new module's screens and blocks, per element (warn)
static partial class Migrate
{
    static int CheckCommand(string[] a)
    {
        var files = a.Where(x => !x.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (a.FirstOrDefault(x => x.StartsWith("--", StringComparison.Ordinal)) is { } option)
            throw new Refusal(
                CliUsage.UnknownOption("migrate check", option), "Usage: oml migrate check <old.oml> <new.oml>");
        if (files.Count != 2)
            throw new Refusal("migrate check takes two modules: oml migrate check <old.oml> <new.oml>.");
        foreach (var f in files) if (!File.Exists(f)) throw new Refusal($"{Path.GetFullPath(f)} does not exist.");
        var (oldPath, newPath) = (Path.GetFullPath(files[0]), Path.GetFullPath(files[1]));
        var three =
            InOrder(
                () => Child("inspect", oldPath),
                () => Child("inspect", newPath),
                () => Child(["validate", newPath, "--warnings"], tolerateFailure: true));
        var (oldI, newI, validation) = (three[0], three[1], three[2]);
        // The describe text of every screen and block of the new module, for the stubs the translator left.
        var notes = new List<string>();
        var elements =
            Names(newI, "screens").Select(n => ($"Screen:{n}", n))
                .Concat(Names(newI, "blocks").Select(n => ($"Block:{n}", n))).ToList();
        var texts =
            elements.Count == 0 ? new Dictionary<string, string>()
            : Describe(
                (args, stdin) => Child(args, tolerateFailure: true, stdin: stdin),
                newPath,
                elements,
                notes,
                "--depth",
                "0");
        var result = Check(oldI, newI, validation, texts);
        if (notes.Count > 0) result["notes"] = Arr(notes);
        TerminalOutput.PrintNode(result);
        return result["ok"]!.GetValue<bool>() ? 0 : 1;
    }

    // "OrdersWeb.Order Identifier" and "Order Identifier" are the same type: the new module references the old one's
    // entities.
    static string TypeText(string? t) => Regex.Replace(t ?? "", @"\b\w+\.(?=\w)", "").Trim();

    static Dictionary<string, string> Params(JsonObject action, string key) =>
        Rows(action, key).Where(p => S(p, "name") is not null)
            .GroupBy(p => S(p, "name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => TypeText(S(g.First(), "type")), StringComparer.OrdinalIgnoreCase);

    // The pure part: inspect of both modules, the validate output of the new one, and describe texts by element name.
    internal static JsonObject Check(
        JsonNode oldI, JsonNode newI, JsonNode validation, IReadOnlyDictionary<string, string> texts)
    {
        var checks =
            new JsonArray(
                ValidationCheck(validation),
                SignatureCheck(oldI, newI),
                ScreenCheck(oldI, newI),
                BlockCheck(oldI, newI),
                TodoCheck(texts));
        var statuses = checks.Select(c => c!["status"]!.GetValue<string>()).ToList();
        return new JsonObject
        {
            ["old"] = S(oldI, "name"),
            ["new"] = S(newI, "name"),
            ["ok"] = !statuses.Contains("fail"),
            ["line"] = string.Join("; ", checks.Select(c => $"{c!["check"]} {c["status"]}")),
            ["checks"] = checks,
            ["next"] =
                statuses.Contains("fail")
                ? "Fix every failed check in a new staged copy of the new module, then run oml migrate check again."
                : statuses.Contains("warn") ? "Review each warning; the todos are listed in 4-screens.md of the plan."
                    : "The new module matches the old one on every check. Test it in the browser (oml browser sweep, oml test scenarios).",
        };
    }

    static JsonObject CheckEntry(string name, string status, IEnumerable<string> details, string summary)
    {
        var list = details.ToList();
        return new JsonObject
        {
            ["check"] = name,
            ["status"] = status,
            ["summary"] = summary,
            ["details"] = list.Count > 0 ? Arr(list) : null
        };
    }

    static JsonObject ValidationCheck(JsonNode validation)
    {
        var errors = P(validation, "errorCount")?.GetValue<int>() ?? Rows(validation, "errors").Length;
        var warnings = P(validation, "warningCount")?.GetValue<int>() ?? 0;
        var errorLines =
            Rows(validation, "errors")
                .SelectMany(
                    e => Rows(e, "samples").Select(s => $"{S(e, "id")}: {S(s, "message")} {S(s, "detail")}".Trim()));
        return CheckEntry(
            "validation",
            errors > 0 ? "fail" : warnings > 0 ? "warn" : "pass",
            errorLines,
            $"{errors} errors, {warnings} warnings in the new module");
    }

    static Dictionary<string, JsonObject> ByName(JsonNode inspect, string kind) =>
        Rows(inspect, kind).Where(r => S(r, "name") is not null)
            .GroupBy(r => S(r, "name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    // Signatures of the actions in both modules.
    static JsonObject SignatureCheck(JsonNode oldI, JsonNode newI)
    {
        var wrappers = Set(WrappersIn(oldI));
        var sigFails = new List<string>(); var sigWarns = new List<string>(); var compared = 0;
        foreach (var kind in new[] { "serverActions", "serviceActions" })
        {
            var now = ByName(newI, kind);
            foreach (var old in Rows(oldI, kind))
            {
                if (S(old, "name") is not { } n || wrappers.Contains(n) || !now.TryGetValue(n, out var copy)) continue;
                compared++;
                foreach (var key in new[] { "inputs", "outputs" })
                {
                    var (before, after) = (Params(old, key), Params(copy, key));
                    foreach (var (p, type) in before)
                        if (!after.TryGetValue(p, out var t)) sigFails.Add($"{n}: {key[..^1]} {p} is missing");
                        else if (!string.Equals(t, type, StringComparison.OrdinalIgnoreCase))
                            sigFails.Add($"{n}: {key[..^1]} {p} was {type}, is {t}");
                    foreach (var p in after.Keys.Where(p => !before.ContainsKey(p)))
                        (key == "inputs" ? sigWarns : sigFails).Add(
                            $"{n}: new {key[..^1]} {p} ({after[p]}){(key == "inputs" ? ", every caller must pass it" : "")}");
                }
            }
        }
        return CheckEntry(
            "signatures",
            sigFails.Count > 0 ? "fail" : sigWarns.Count > 0 ? "warn" : "pass",
            sigFails.Concat(sigWarns),
            $"{compared} actions in both modules: {sigFails.Count} broken, {sigWarns.Count} with new inputs");
    }

    // Screens in both modules: inputs and roles.
    static JsonObject ScreenCheck(JsonNode oldI, JsonNode newI)
    {
        var screenFails = new List<string>(); var screenWarns = new List<string>(); var screensCompared = 0;
        var newScreens = ByName(newI, "screens");
        foreach (var old in Rows(oldI, "screens"))
        {
            if (S(old, "name") is not { } n || !newScreens.TryGetValue(n, out var now)) continue;
            screensCompared++;
            var inputs = Set(Strings(now, "inputs"));
            foreach (var i in Strings(old, "inputs").Where(i => !inputs.Contains(i)))
                screenFails.Add($"{n}: input {i} is missing (links and destinations pass it)");
            CompareRoles(n, Set(Strings(old, "roles")), Set(Strings(now, "roles")), screenFails, screenWarns);
        }
        return CheckEntry(
            "screens",
            screenFails.Count > 0 ? "fail" : screenWarns.Count > 0 ? "warn" : "pass",
            screenFails.Concat(screenWarns),
            $"{screensCompared} screens in both modules: {screenFails.Count} problems, {screenWarns.Count} narrower");
    }

    // Anonymous lets everyone in, Registered every signed-in user; a custom role only its members.
    static void CompareRoles(
        string screen, HashSet<string> rolesBefore, HashSet<string> rolesNow, List<string> fails, List<string> warns)
    {
        static bool Open(HashSet<string> roles) => roles.Contains("Anonymous");
        static bool AnyUser(HashSet<string> roles) => Open(roles) || roles.Contains("Registered");
        if (Open(rolesNow) && !Open(rolesBefore))
            fails.Add($"{screen}: Anonymous can open it now; the old screen needed a login");
        else if (AnyUser(rolesNow) && !AnyUser(rolesBefore))
            fails.Add(
                $"{screen}: every signed-in user can open it now (Registered); the old screen needed {string.Join(" or ", rolesBefore.Order(StringComparer.Ordinal))}");
        else if (!AnyUser(rolesBefore))
            foreach (var r in rolesNow.Where(r => !rolesBefore.Contains(r)).Order(StringComparer.Ordinal))
                fails.Add($"{screen}: role {r} can open it now; it could not before");
        foreach (var r in rolesBefore.Where(r => !rolesNow.Contains(r)).Order(StringComparer.Ordinal))
            if (!(r == "Registered" && Open(rolesNow)) && !(r != "Anonymous" && r != "Registered" && AnyUser(rolesNow)))
                warns.Add($"{screen}: role {r} can no longer open it");
    }

    // Blocks in both modules: inputs.
    static JsonObject BlockCheck(JsonNode oldI, JsonNode newI)
    {
        var blockWarns = new List<string>(); var blocksCompared = 0;
        var newBlocks = ByName(newI, "blocks");
        foreach (var old in Rows(oldI, "blocks"))
        {
            if (S(old, "name") is not { } n || !newBlocks.TryGetValue(n, out var now)) continue;
            blocksCompared++;
            var inputs = Set(Strings(now, "inputs"));
            foreach (var i in Strings(old, "inputs").Where(i => !inputs.Contains(i)))
                blockWarns.Add($"{n}: input {i} is missing");
        }
        return CheckEntry(
            "blocks",
            blockWarns.Count > 0 ? "warn" : "pass",
            blockWarns,
            $"{blocksCompared} blocks in both modules: {blockWarns.Count} missing inputs");
    }

    // The stubs the translator left.
    static JsonObject TodoCheck(IReadOnlyDictionary<string, string> texts)
    {
        var todos =
            texts.Select(
                kv =>
                    (
                        name: kv.Key,
                        count: Regex.Count(
                            kv.Value,
                            @"TODO migrate",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))).Where(x => x.count > 0)
            .OrderByDescending(x => x.count).ThenBy(x => x.name, StringComparer.Ordinal).ToList();
        return CheckEntry("todos", todos.Count > 0 ? "warn" : "pass", todos.Select(t => $"{t.name}: {t.count}"),
            $"{todos.Sum(t => t.count)} TODO migrate stubs in {todos.Count} of {texts.Count} screens and blocks");
    }
}
