using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // layout <Module>: getFlowLayout of a module open in Service Studio, whole.
    static (JsonObject, int) Layout(Client client, string module, string? flows)
    {
        JsonNode? result;
        try { result = client.Call("layout", "getFlowLayout", Args(("module", module), ("flows", flows))); }
        catch (BridgeError e) when (IsNoSuchModule(e))
        {
            // The add-on found no such module in the environment (its NotOpenOrMissing): its message names the host and
            // the close matches, said once; the step is to find the name, never to open it or to drop --flows.
            throw FindNameInstead(e, module);
        }
        catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null && IsNotOpen(e.Message))
        {
            // Not open, or no such module (an older add-on says not open for both): for a module given by name, the
            // environment's module list tells them apart (opening a module that does not exist would cost a person an
            // approval for nothing), as oml studio check does. A key or tabId keeps the add-on's message.
            if (IsPlainName(module) && NoSuchModule(client, module) is { } missing) throw missing;
            // A tabId or key: open takes a module's name, never a tabId or key.
            if (!IsPlainName(module)) throw NotOpenByTabOrKey(e, module, "layout");
            throw new BridgeError(e.Message)
            {
                Next =
                    "oml studio tabs; open it first with oml studio open " + Quote(
                        module) + " (a person approves opening a module)"
            };
        }
        catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null && e.Next is null && flows is not null
            && e.Message.Contains("has no logic flow", StringComparison.Ordinal))
        {
            // The add-on's refusal of a --flows name ("<Module> has no logic flow X"): no step to open anything. Any
            // other failure (busy, a timeout) keeps its own message. An older add-on named its tool (getFlowLayout):
            // oml's words.
            throw new BridgeError(StudioBridge.UserWords(e.Message))
            {
                Next =
                    "oml studio layout " + Quote(module) + " (without --flows) reads every flow, with each one's path"
            };
        }
        var body = Page.ResultOf(result);
        // --flows: every name must match a flow, as layoutFlows refuses it. The add-on refuses only when none matches;
        // a name that matches nothing next to one that does is refused here too, never dropped in silence.
        if (flows is not null && UnmatchedFlows(flows, Prop(body, "Flows")) is { Length: > 0 } unmatched)
        {
            string[] every = [];
            try
            {
                every =
                    ((Prop(
                        Page.ResultOf(client.Call("layout", "getFlowLayout", Args(("module", module)))),
                        "Flows") as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0).ToArray();
            }
            catch (BridgeError e) when (!e.NotRunning) { }   // the error below then names no flows to choose from
            var shown =
                ((Prop(body, "Flows") as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0)
                    .ToArray();
            var close =
                unmatched.SelectMany(u => Closest(u.TrimStart('/'), every.Select(p => p.TrimStart('/'))))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var name = Text(body, "Module") is { Length: > 0 } real ? real : module;
            throw new BridgeError(
                $"{name} has no logic flow {string.Join(", ", unmatched)} (--flows matched {(shown.Length == 0 ? "nothing else" : string.Join(", ", shown))})."
                + (close.Length > 0 ? $" Closest: {string.Join(", ", close.Select(c => "/" + c))}." : "")
                + " Names are paths or flow names, as each flow's path gives them"
                    + (every.Length > 0 ? $" (\"{every[0]}\")." : shown.Length > 0 ? $" (\"{shown[0]}\")." : "."))
            {
                Next =
                    "oml studio layout " + Quote(module) + " (without --flows) reads every flow, with each one's path"
            };
        }
        var o = new JsonObject { ["environment"] = Page.HostOf(result) };
        foreach (var (key, value) in (body as JsonObject) ?? [])
            o[char.ToLowerInvariant(key[0]) + key[1..]] = Lower(value);
        // Said in oml's words: the add-on's sizeNote named its own tool (layoutFlows), and oml has no layout dry run to
        // point at.
        if (o["sizeNote"] is JsonValue size) o["sizeNote"] = StudioBridge.UserWords(size.ToString());
        o["next"] = "Positions are the module's own; width and height are null: the model holds no size.";
        // The human view shows width and height as null and keeps a comment's line breaks (TerminalRender, for every
        // command).
        return (o, 0);
    }

    // The --flows names no flow of the answer matches, as the add-on matches them: the whole path, the path without its
    // leading '/', or the last part of the path (an action's name), in any case.
    static string[] UnmatchedFlows(string flows, JsonNode? answered)
    {
        var paths = ((answered as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0).ToArray();
        static bool Named(string path, string wanted) => string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.TrimStart('/'), wanted.TrimStart('/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(path[(path.LastIndexOf('/') + 1)..], wanted, StringComparison.OrdinalIgnoreCase);
        return flows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !paths.Any(p => Named(p, w))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The add-on names fields in PascalCase; oml's answers use camelCase. Empty (null) values are left out, except a
    // null branch target inside an array, which means "leads nowhere", and Width and Height, which are null on purpose
    // (the model holds no size: the add-on's sizeNote says so) and stay as null keys so a reader finds them.
    static readonly HashSet<string> KeptNulls = new(["Width", "Height"], StringComparer.OrdinalIgnoreCase);

    static JsonNode? Lower(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(
            obj.Where(p => p.Value is not null || KeptNulls.Contains(p.Key))
                .Select(p => KeyValuePair.Create(char.ToLowerInvariant(p.Key[0]) + p.Key[1..], Lower(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Lower).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
