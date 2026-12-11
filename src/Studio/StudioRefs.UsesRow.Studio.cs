using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    sealed record StudioConsumersResult(
        string Status,
        string? Reason,
        List<JsonObject> Consumers,
        List<JsonObject> Unchecked,
        bool Counted,
        int? ConsumersKept,
        string? Described);

    static StudioConsumersResult FetchStudioConsumers(
        Client? client, string? needsStudio, string? owner, string element, string? kind, bool wantCount, bool canCount)
    {
        var consumers = new List<JsonObject>();
        var unchecked_ = new List<JsonObject>();
        if (client is null)
            return new(
                "needsStudio",
                needsStudio
                    + " The consumers of an element come from Service Studio; the map half below is what the flows say.",
                consumers,
                unchecked_,
                false,
                null,
                null);

        JsonNode? Ask(string? askKind)
        {
            var a = Args(("element", element), ("producer", owner), ("kind", askKind));
            if (canCount) a["countUsages"] = true;
            var answer = Page.ResultOf(client.CallUntilDone("uses", "getElementConsumers", a, "Counting usages"));
            // An empty list oml studio kept (CacheAgeSeconds above 0) may predate a consumer published since, and an
            // empty list is what can make the element safe to delete: asked again, fetched now. A list with consumers
            // is not safe either way, so it is not fetched again.
            if (Int(Prop(answer, "CacheAgeSeconds")) is > 0 && Page.Of(answer).Items.Length == 0
                && !a.ContainsKey("refresh") && client.Takes("getElementConsumers", "refresh"))
            {
                var again = Args(("element", element), ("producer", owner), ("kind", askKind), ("refresh", true));
                if (canCount) again["countUsages"] = true;
                answer = Page.ResultOf(client.CallUntilDone("uses", "getElementConsumers", again, "Counting usages"));
            }
            return answer;
        }

        try
        {
            // --kind in Service Studio's words: its kind Action is a server action (oml's ServerAction). oml takes
            // --kind Action for any action, as the map half does: a ClientAction or ServiceAction Service Studio does
            // not find as Action is asked for again without the kind, and the row says so, so Studio's notFound never
            // sits next to the map's inUse.
            var studioKind =
                kind is not null && NormalKind(kind).Equals("ServerAction", StringComparison.OrdinalIgnoreCase)
                ? "Action" : kind;
            JsonNode? result;
            string? kindNote = null;
            try { result = Ask(studioKind); }
            catch (BridgeError e) when (kind is not null
                && NormalKind(kind).Equals("Action", StringComparison.OrdinalIgnoreCase)
                && e.Message.StartsWith("No module exposes a public element named", StringComparison.Ordinal))
            {
                var any = Ask(null);
                var foundKind =
                    Text(any, "Element") is { Length: > 0 } said
                    && System.Text.RegularExpressions.Regex.Match(said, @"\(([^()]+)\) in .+$") is { Success: true } km
                    ? km.Groups[1].Value : "";
                if (foundKind.Length == 0 || !KindMatches("Action", foundKind)) throw;
                result = any;
                kindNote =
                    $"Service Studio's kind Action means a server action, and {element} is {An(foundKind)} there, so it was asked without --kind (oml takes --kind Action for any action, as the map half does).";
            }
            int? consumersKept =
                Int(Prop(result, "CacheAgeSeconds")) is > 0 && Page.Of(result).Items.Length == 0
                ? Int(Prop(result, "CacheAgeSeconds")) : null;
            var counted = canCount && Prop(result, "Searched") is not null;
            var described = Text(result, "Element") is { Length: > 0 } d ? d : null;
            foreach (var c in Page.Of(result).Items.OfType<JsonObject>())
                consumers.Add(
                    Row(
                        ("module", Text(c, "Name")),
                        ("application", Text(c, "Application")),
                        ("usages", counted ? Int(Prop(c, "Usages")) : null)));
            foreach (var u in (Prop(result, "Unchecked") as JsonArray)?.OfType<JsonObject>() ?? [])
                unchecked_.Add(Row(("module", Text(u, "Name")), ("reason", Text(u, "Reason"))));
            string? studioReason = null;
            if (!wantCount)
                studioReason = "Not counted (--no-count): these are references from published versions, not uses.";
            else if (!canCount)
                studioReason =
                    "Not counted: the running oml studio is older than this oml and cannot count usages; these are references, not uses.";
            if (kindNote is not null) studioReason = studioReason is null ? kindNote : kindNote + " " + studioReason;
            return new("answered", studioReason, consumers, unchecked_, counted, consumersKept, described);
        }
        catch (BridgeError e)
        {
            var status = e.NotRunning ? "needsStudio"
                : e.MissingTool is not null ? "failed"
                : e.Message.Contains(ExtensionMark, StringComparison.Ordinal) ? "notCovered"
                : e.Message.Contains("public elements match", StringComparison.Ordinal) ? "ambiguous"
                : e.Message.StartsWith("No module exposes a public element named", StringComparison.Ordinal)
                    ? "notFound"
                : "failed";
            return new(status, e.Message, consumers, unchecked_, false, null, null);
        }
    }

    static void CollectUsedIn(
        JsonNode mapAnswer,
        bool skipForKindMismatch,
        List<JsonObject> usedIn,
        out int calls,
        out int others,
        out int reads)
    {
        static string ModuleOf(string flow) => flow.Contains('/') ? flow[..flow.IndexOf('/')] : flow;
        List<JsonObject> callRows =
            skipForKindMismatch ? [] : (Prop(mapAnswer, "calledBy") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        List<string> readRows =
            skipForKindMismatch ? []
            : (Prop(mapAnswer, "readBy") as JsonArray)?.Select(n => n?.GetValue<string>() ?? "")
                .Where(s => s.Length > 0).ToList() ?? [];
        List<JsonObject> timerRows =
            skipForKindMismatch ? [] : (Prop(mapAnswer, "startedBy") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        calls = callRows.Count + timerRows.Count;
        // Uses outside the flows (screen and block expressions, properties; the map marks them outside): counted with
        // the calls, and said apart. A flow node that names the action is a reference inside a flow, not one of them.
        others =
            callRows.Count(
                c => Prop(c, "outside") is JsonValue flag && flag.TryGetValue<bool>(out var isOutside) && isOutside);
        reads = readRows.Count;
        var modules =
            callRows.Select(c => ModuleOf(Text(c, "flow"))).Concat(readRows.Select(ModuleOf))
                .Concat(timerRows.Select(t => Text(t, "module")))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            var mine =
                callRows.Where(c => ModuleOf(Text(c, "flow")).Equals(module, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            var myReads = readRows.Where(f => ModuleOf(f).Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
            var myTimers =
                timerRows.Where(t => Text(t, "module").Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
            usedIn.Add(
                Row(
                    ("module", module),
                    ("application", mine.Select(c => Text(c, "application")).FirstOrDefault(s => s.Length > 0)),
                    ("calls", mine.Count + myTimers.Count),
                    ("reads", myReads.Count),
                ("flows", new JsonArray(
                    mine.Select(
                        c =>
                            (JsonNode)JsonValue.Create(
                                Text(c, "flow") + (Text(c, "node") is { Length: > 0 } n ? " (" + n + ")" : ""))!)
                    .Concat(myReads.Select(f => (JsonNode)JsonValue.Create(f + " (reads)")!))
                    .Concat(myTimers.Select(t => (JsonNode)JsonValue.Create($"timer {Text(t, "timer")} (runs it)")!))
                        .ToArray()))));
        }
    }
}
