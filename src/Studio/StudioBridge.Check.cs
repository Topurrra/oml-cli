using System.Text.Json.Nodes;
using OmlCli.Shared.Studio;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // check <Module>: Service Studio's own TrueChange messages of the module open in it (getTrueChange), every one, as
    // its TrueChange tab lists them; --keys keeps those on these elements or inside them (the keys apply and describe
    // report); --cached reads Studio's verify caches as they are instead of bringing them up to date. Exit 1 with
    // errors or missing keys, 2 when Studio could not verify.
    static (JsonObject, int) CheckModule(Client client, string module, string? keys, bool cached)
    {
        JsonNode? result;
        try
        {
            result =
                client.Call(
                    "check",
                    "getTrueChange",
                    Args(("module", module), ("keys", keys), ("cachedOnly", cached ? true : null)),
                next: $"Open {module} in Service Studio first (oml studio open {Quote(module)} asks the user), then run oml studio check {Quote(module)} again.");
        }
        // Not open: when the environment has no module by that name either, the error says so, and the next step is to
        // find the name, never to open a module that does not exist. Only for the add-on's not-open refusal of a plain
        // name (no '/' of a tabId, not a key: the list matches names): any other failure, or a key or tabId, keeps the
        // add-on's message.
        catch (BridgeError e) when (IsNoSuchModule(e))
        {
            // The add-on's own NotOpenOrMissing found no such module: its message names the host and close matches.
            throw FindNameInstead(e, module);
        }
        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning && IsNotOpen(e.Message)
            && IsPlainName(module))
        {
            if (NoSuchModule(client, module) is { } missing) throw missing;
            throw;
        }
        // A tabId or a module key that no open tab matches: never "oml studio open <tabId>" (open takes a name).
        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning && IsNotOpen(e.Message)
            && !IsPlainName(module))
        {
            throw NotOpenByTabOrKey(e, module, "check");
        }
        var o = TrueChange.Shape(result);
        var errors = Int(Prop(o, "errors")) ?? 0;
        var unverified = TrueChange.CouldNotVerify(o);
        var keysMissing = Prop(o, "keysMissing") is JsonArray { Count: > 0 };
        var keysNext =
            keysMissing
            ? SortMissingKeys(
                client,
                o,
                Page.ResultOf(result),
                Text(o, "module") is { Length: > 0 } open ? open : module,
                keys) : null;
        o["next"] = unverified
            ? $"Service Studio could not verify {Quote(module)} just now: the messages above come from its caches and may be empty or out of date, so this is not a clean result. Run oml studio check {Quote(module)} again shortly."
            : keysNext is not null
            ? keysNext
            : errors > 0
                ? "Fix each error at its element (elementKey and path say where; oml describe <module.oml> <Element> shows it), apply, open the changed module in Service Studio again, then check again."
                : "Service Studio reports no errors on this module.";
        // Exit 1 with errors or with keys the open copy lacks (nothing verified for them); 2 when Studio could not
        // verify.
        return (o, unverified ? 2 : errors > 0 || keysMissing ? 1 : 0);
    }

    // The add-on's refusal of a tabId or module key that no open tab matches, with a step that works: a tabId is found
    // again through the module's name (open takes a name, never a tabId), a key through the module list. The add-on's
    // message stays, with the MCP tool it names (listOpenModules) said as the oml command that shows the open modules.
    static BridgeError NotOpenByTabOrKey(BridgeError e, string module, string verb)
    {
        // The add-on's words for its MCP tool listOpenModules are already the oml command (UserWords, in Client.Call).
        return new BridgeError(UserWords(e.Message))
        {
            Next = module.Contains('/')
                ? $"That tabId matches no open tab (a tabId stops matching once its tab closes or holds another module): run oml studio {verb} <Module> with the module's name; oml studio tabs lists the open modules. A name open in more than one tab gets an error that lists each tab's tabId."
                : $"No open tab holds the module with that key: oml studio modules lists the modules' names; open it in Service Studio (oml studio open <Module> asks the user), then run oml studio {verb} <Module> by name.",
        };
    }

    // check --keys: the keys the open copy lacks, sorted by why, so only a key of this module that the copy lacks says
    // "open another version". keysMalformed: no "<moduleKey>*<elementKey>" shape. keysOtherModule: the part before '*'
    // is another module's key (named when the module list has it). The rest stay as missing from this copy. keysMissing
    // keeps every key not found (the exit code is 1 for each). The open module's key comes from the answer (ModuleKey,
    // when the add-on gives it), else the keys that were found, else the module list. Returns the next step; rewrites
    // note (the add-on's says "another version" for every key).
    static string SortMissingKeys(Client client, JsonObject o, JsonNode? answer, string module, string? asked)
    {
        var missing =
            ((Prop(o, "keysMissing") as JsonArray) ?? []).Select(k => k?.GetValue<string>() ?? "")
                .Where(k => k.Length > 0).ToList();
        var askedKeys =
            (asked ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        static string? PartOf(string key) =>
            key.IndexOf('*') is var star and > 0 && star < key.Length - 1 ? key[..star] : null;
        var malformed = missing.Where(k => PartOf(k) is null).ToList();
        // The open module's key: the add-on's, else the one part every found key shares.
        var own = Text(answer, "ModuleKey") is { Length: > 0 } given ? given : null;
        if (own is null
            && askedKeys.Where(k => !missing.Contains(k)).Select(PartOf).OfType<string>().Distinct()
                .ToArray() is [var shared]) own = shared;
        // The module list (by key) names the module a part belongs to; read only when a key has a part to look up.
        var rows = new List<(string Name, string Key)>();
        if (missing.Any(k => PartOf(k) is not null))
            try
            {
                foreach (var m in Page.Of(client.Call("check", "listModules", Args(("details", true)))).Items)
                    if (Text(m, "Name") is { Length: > 0 } n && Text(m, "Key") is { Length: > 0 } k) rows.Add((n, k));
            }
            catch (BridgeError e) when (!e.NotRunning) { }   // without the module list the keys are sorted by key alone
        if (own is null
            && rows.FirstOrDefault(
                r => r.Name.Equals(module, StringComparison.OrdinalIgnoreCase)) is { Key.Length: > 0 } self)
            own = self.Key;
        var other = new List<(string Key, string? Owner)>();
        var absent = new List<string>();
        var unsure = new List<string>();
        foreach (var key in missing.Where(k => PartOf(k) is not null))
        {
            var part = PartOf(key)!;
            string? owner = rows.FirstOrDefault(r => SameModuleKey(part, r.Key)).Name;
            if (own is not null && SameModuleKey(part, own)) absent.Add(key);
            else if (owner is not null && !owner.Equals(module, StringComparison.OrdinalIgnoreCase))
                other.Add((key, owner));
            else if (owner is not null || own is null) (owner is not null ? absent : unsure).Add(key);
            else other.Add((key, null));
        }
        if (malformed.Count > 0)
            o["keysMalformed"] = new JsonArray(malformed.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray());
        if (other.Count > 0)
            o["keysOtherModule"] =
                new JsonArray(other.Select(x => (JsonNode)Row(("key", x.Key), ("module", x.Owner))).ToArray());
        static string Them(List<string> keys) => string.Join(", ", keys);
        static string Is(int n) => n == 1 ? "is" : "are";
        var notes = new List<string>();
        var steps = new List<string>();
        if (malformed.Count > 0)
        {
            notes.Add(
                $"{Them(malformed)} {Is(malformed.Count)} not {(malformed.Count == 1 ? "an element key" : "element keys")}: an element key is <moduleKey>*<elementKey>, as oml apply and oml describe print it.");
            steps.Add($"Correct {Them(malformed)} (copy the key from oml apply's or oml describe's output).");
        }
        foreach (var group in other.GroupBy(x => x.Owner))
        {
            var list = group.Select(x => x.Key).ToList();
            notes.Add(group.Key is { } owner
                ? $"{Them(list)} {(list.Count == 1 ? "belongs" : "belong")} to {owner}, not {module}."
                : $"{Them(list)} {(list.Count == 1 ? "belongs" : "belong")} to another module: the part before '*' is not {module}'s key.");
            steps.Add(
                group.Key is { } o2 ? $"oml studio check {Quote(o2)} --keys {Quote(string.Join(",", list))}."
                    : $"Check {Them(list)} on the module {(list.Count == 1 ? "it belongs" : "they belong")} to.");
        }
        if (absent.Count > 0)
        {
            notes.Add(
                $"{Them(absent)} {Is(absent.Count)} {module}'s but not in the copy open in Service Studio: it is not the version {(absent.Count == 1 ? "it was" : "they were")} made in.");
            steps.Add(
                $"Open the changed module file in Service Studio, then run oml studio check {Quote(module)} again.");
        }
        if (unsure.Count > 0)
        {
            notes.Add(
                $"{Them(unsure)} {Is(unsure.Count)} not in the copy of {module} open in Service Studio: either that copy is another version than the one {(unsure.Count == 1 ? "it was" : "they were")} made in, or {(unsure.Count == 1 ? "the key is" : "the keys are")} another module's (the part before '*' is the module's key; {module}'s could not be read).");
            steps.Add(
                $"If {(unsure.Count == 1 ? "the key is" : "the keys are")} {module}'s, open the changed module file in Service Studio and run oml studio check {Quote(module)} again; otherwise check the module {(unsure.Count == 1 ? "it belongs" : "they belong")} to.");
        }
        var askedCount = Math.Max(askedKeys.Length, missing.Count);
        o["note"] =
            (askedCount == 1 ? "The key asked for was not found. "
            : $"{missing.Count} of the {askedCount} keys asked for {(missing.Count == 1 ? "was" : "were")} not found. ")
            + string.Join(" ", notes);
        return string.Join(" ", steps);
    }

    // Whether the part of an element key before '*' is this module key: the same text, or the module list's key (a
    // GUID) written as the element keys write it (its 16 bytes in base64, '/' as '_', no padding; both byte orders are
    // tried).
    static bool SameModuleKey(string part, string key)
    {
        static string Norm(string s) => s.Trim().TrimEnd('=').Replace('/', '_').Replace('-', '+');
        if (Norm(part) == Norm(key)) return true;
        if (!Guid.TryParse(key, out var guid)) return false;
        if (Guid.TryParse(part, out var other)) return other == guid;
        var bytes = guid.ToByteArray();
        var bigEndian = (byte[])bytes.Clone();
        Array.Reverse(bigEndian, 0, 4); Array.Reverse(bigEndian, 4, 2); Array.Reverse(bigEndian, 6, 2);
        return Norm(Convert.ToBase64String(bytes)) == Norm(part)
            || Norm(Convert.ToBase64String(bigEndian)) == Norm(part);
    }
}
