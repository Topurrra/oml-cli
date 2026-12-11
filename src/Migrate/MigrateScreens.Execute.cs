using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        void Execute(JsonObject n, JsonObject o, string at)
        {
            var action = S(n["action"]) ?? S(n["_ref"]) ?? "";
            var nodeName = S(n["name"]);
            var leaf = Leaf(action);
            if (block && IsNotify(n)) { ExecuteNotify(n, o, at, nodeName); return; }
            if (leaf.Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase))
            {
                ExecuteMessage(n, o, at, nodeName);
                return;
            }
            // A Traditional UI library action with an OutSystems UI client action (by the map), called directly or
            // through a local copy of RichWidgets.
            if ((UiLibraryMap.IsLibrary(action) || !action.Contains('.'))
                && UiLibraryMap.Action(
                    action.Contains('.') ? action
                        : "RichWidgets." + leaf) is { ReactiveKind: "clientAction", Reactive: { Length: > 0 } ra } row)
            {
                ExecuteLibrary(n, o, at, nodeName, action, leaf, ra, row);
                return;
            }
            if (leaf.Equals("List_Navigation_ResetStartIndex", StringComparison.OrdinalIgnoreCase)
                && (n["args"] as JsonObject)?.Select(kv => Regex.Match(S(kv.Value) ?? "", @"^\s*(\w+)\.Id\s*$"))
                    .FirstOrDefault(x => x.Success && paging.ContainsKey(x.Groups[1].Value)) is { } rt)
            {
                o["kind"] = "assign";
                if (nodeName is not null) o["name"] = nodeName;
                o["assign"] = new JsonObject { [paging[rt.Groups[1].Value].Start] = "0" };
                if (S(n["next"]) is { } rn) o["next"] = rn;
                return;
            }
            ExecuteCall(n, o, at, nodeName, action, leaf);
        }

        // The block's Notify event (Go adds it): the parent's handler gets the message as the input Message.
        void ExecuteNotify(JsonObject n, JsonObject o, string at, string? nodeName)
        {
            o["kind"] = "triggerEvent";
            if (nodeName is not null) o["name"] = nodeName;
            o["event"] = "Notify";
            if ((n["args"] as JsonObject)?.FirstOrDefault().Value is { } msg && S(msg) is { Length: > 0 } mt)
                o["args"] = new JsonObject { ["Message"] = Rw(mt, at) };
            if (S(n["next"]) is { } tn) o["next"] = tn;
            notifies = true;
        }

        void ExecuteMessage(JsonObject n, JsonObject o, string at, string? nodeName)
        {
            var args = n["args"] as JsonObject;
            string? Arg(string key) =>
                args?.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { } v ? S(v)
                : null;
            // the RichWidgets action names its inputs MessageText and MessageType
            var typeArg = Arg("Type") ?? Arg("MessageType");
            var type = MessageType(typeArg);
            o["kind"] = "message";
            if (nodeName is not null) o["name"] = nodeName;
            o["message"] = Rw(Arg("Message") ?? Arg("MessageText") ?? "\"\"", at);
            o["type"] = type ?? "info";
            if (type is null && typeArg is { } raw)
                Todo(
                    $"{at} shows a message whose type {raw} is not Info, Success, Warning or Error, so it was built as info; set the type");
            if (S(n["next"]) is { } nx) o["next"] = nx;
        }

        void ExecuteLibrary(
            JsonObject n,
            JsonObject o,
            string at,
            string? nodeName,
            string action,
            string leaf,
            string ra,
            UiLibraryMap.Row row)
        {
            o["kind"] = "execute";
            if (nodeName is not null) o["name"] = nodeName;
            o["action"] = ra;
            var mapped = new JsonObject();
            foreach (var (k, v) in n["args"] as JsonObject ?? [])
            {
                var target = row.Inputs.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (S(target.Value) is { Length: > 0 } to) mapped[to] = Rw(S(v), at);
                else Todo($"{at} calls {action} with {k} = {S(v)}, which {ra} has no input for");
            }
            if (leaf.Equals("Input_FocusFirstInvalid", StringComparison.OrdinalIgnoreCase))
            {
                if (forms.Count == 1) mapped["WidgetId"] = forms.Keys.First() + ".Id";
                else
                    Todo(
                        $"{at} calls Input_FocusFirstInvalid, now {ra}: set its WidgetId to the Id of the form or container to search");
            }
            if (mapped.Count > 0) o["args"] = mapped;
            if (S(n["next"]) is { } ln) o["next"] = ln;
        }

        void ExecuteCall(JsonObject n, JsonObject o, string at, string? nodeName, string action, string leaf)
        {
            o["kind"] = "execute";
            if (nodeName is not null) o["name"] = nodeName;
            var argKeys = (n["args"] as JsonObject)?.Select(kv => kv.Key).ToList() ?? [];
            var wrapper = cx.Wrappers.FirstOrDefault(kv => kv.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
            var m = EntityAction.Match(action);
            var isEntity = wrapper.Key is not null
                || (m.Success && !action.Contains('.') && argKeys.Count == 1
                    && (m.Groups[1].Value == "Delete" ? argKeys[0] == "Id" : argKeys[0] == "Source"));
            if (isEntity)
            {
                var entityName = wrapper.Key ?? action;
                if (!entityActions.Contains(entityName, StringComparer.OrdinalIgnoreCase))
                    entityActions.Add(entityName);
                if (wrapper.Key is not null) o["action"] = $"{cx.OldModule}.{wrapper.Value}";
                else
                {
                    o["action"] = action;
                    Todo(
                        $"{at} calls the entity action {action}, which a Reactive module does not have and for which no wrapper is known; add the wrapper {m.Groups[2].Value}_{m.Groups[1].Value} to the old module and call it as {cx.OldModule}.{m.Groups[2].Value}_{m.Groups[1].Value}");
                }
                o["name"] = nodeName ?? action;
            }
            else
            {
                o["action"] = action;
                // Calls that would be built but do nothing, or nothing right, from a client action: said here rather
                // than left to a person to find.
                if (UiLibraryMap.IsLibrary(action))
                    Todo(
                        $"{at} calls {action} of a Traditional UI library, which the new module does not reference"
                            + (UiLibraryMap.Action(action) is { } lib
                        ? (lib.Reactive is { Length: > 0 } r ? $"; the map gives {r} ({lib.ReactiveKind}): {lib.Notes}"
                            : $"; {lib.Notes}") : "; replace or remove the call"));
                else if (!InData && PageOnly.TryGetValue(leaf, out var instead)
                    && (!action.Contains('.') || action.StartsWith("(System).", StringComparison.OrdinalIgnoreCase)
                    || action.StartsWith("System.", StringComparison.OrdinalIgnoreCase)))
                    Todo(
                        $"{at} calls {leaf}, which works on the page a Traditional server request renders; a Reactive screen action runs in the browser: {instead}");
            }
            if (n["args"] is JsonObject args2 && args2.Count > 0) o["args"] = RwTree(args2, at);
            // the client variable that used to be a session variable
            if (cx.SessionInputs?.GetValueOrDefault(action) is { Count: > 0 } carried)
            {
                if (InData)
                    daProblem ??= $"{at} calls {action}, which takes a client variable that a data action cannot read";
                var a3 = o["args"] as JsonObject ?? new JsonObject();
                foreach (var (input, variable) in carried) if (!a3.ContainsKey(input)) a3[input] = "Client." + variable;
                o["args"] = a3;
            }
            if (S(n["next"]) is { } next) o["next"] = next;
        }

        static string? MessageType(string? expr)
        {
            if (expr is null) return null;
            var t = (Literal(expr) ?? Leaf(expr.Trim())).Trim().ToLowerInvariant();
            return t is "info" or "success" or "warning" or "error" ? t : null;
        }
    }
}
