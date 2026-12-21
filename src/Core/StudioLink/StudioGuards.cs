using System.Text.Json.Nodes;
using OmlCli.Core.Models;

namespace OmlCli.Core.StudioLink;

// Pure decisions for install, publish and references. No Service Studio call and no model load happens here,
// so the self-test can run them on fake data.
static class StudioGuards
{
    internal readonly record struct ErrorKey(string Id, string Owner);

    // Multiset split: a staged error is "existing" when the target has an unused error with the same id and owner path.
    internal static (List<ErrorKey> added, List<ErrorKey> existing) SplitErrors(
        IEnumerable<ErrorKey> staged, IEnumerable<ErrorKey> target)
    {
        var left = target.GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        List<ErrorKey> added = [], existing = [];
        foreach (var k in staged)
            if (left.GetValueOrDefault(k) > 0) { left[k]--; existing.Add(k); } else added.Add(k);
        return (added, existing);
    }

    // The refusal text of install for a staged file with errors; null means install may go on.
    internal static string? InstallRefusal(int stagedErrors, int newErrors, bool allowExisting) =>
        stagedErrors == 0 ? null
        : newErrors > 0 && allowExisting
            ? $"Staged module has {newErrors} validation error(s) that the target does not have; refusing to install, also with --allow-existing-errors."
        : newErrors > 0 ? $"Staged module has {stagedErrors} validation errors; refusing to install."
        : allowExisting ? null
        : $"Staged module has {stagedErrors} validation errors; refusing to install. All of them also exist in the target: use --allow-existing-errors to install anyway.";

    // A module extracted from an .oap has version "0" in Service Studio, and its publish fails with a "concurrent
    // publication" error. A new module that was never published also has version "0", so this only warns. Only an app
    // with a "version" of exactly 0 (text or number) warns; any other shape returns null.
    internal static string? PublishWarning(string module, JsonNode? app)
    {
        var zero = app is JsonObject o && o["version"] is JsonValue v
            && (v.TryGetValue<string>(out var text) ? text.Trim() == "0" : v.TryGetValue<double>(out var number)
                && number == 0);
        return zero
            ? $"Module '{module}' has version 0 in Service Studio. This is normal for a new module. If the module is already on the server (a copy from a package), Service Studio rejects the publish with 'A concurrent publication was detected': " +
              $"open it from the server (oml studio open {module} --environment <server host> on Service Studio 11.55.99.65452 and later, after the user's yes; else the user uses Open from Environment), then oml pull {module} --out <file.oml>, apply the spec again to that file, then publish."
            : null;
    }

    // The version-0 note (PublishWarning, read before the publish) as the result decides it: a publish that succeeded
    // carries none (its case did not happen); when Service Studio answered 'concurrent publication', that warning
    // already explains it and only the version 0 Service Studio showed is new; any other failure keeps the whole note.
    internal static string? VersionZeroAfter(string module, string? zeroNote, bool published, bool concurrent) =>
        zeroNote is null || published ? null
        : concurrent ? $"Service Studio showed version 0 for '{module}' before the publish, which fits that cause."
        : zeroNote;

    // The listApps entry for a module; null for any other reply shape. Never throws. A contract 1 build can also list a
    // loaded reference of the same name (isReference: true): that row is never the module.
    internal static JsonNode? FindApp(JsonNode? reply, string module) =>
        reply is JsonObject o && o["apps"] is JsonArray apps
            ? apps.FirstOrDefault(
                a => a is JsonObject x && x["name"] is JsonValue n && n.TryGetValue<string>(out var s) && s == module
                                       && !(x["isReference"] is JsonValue r && r.TryGetValue<bool>(out var isReference)
                                           && isReference))
            : null;

    // omlPublish without the user's permission for automatic merge and publish: {"published": false, "status":
    // "blocked"}.
    internal static bool Blocked(JsonNode? result) =>
        result is JsonObject o && o["status"] is JsonValue v && v.TryGetValue<string>(out var s)
            && s.Equals("blocked", StringComparison.OrdinalIgnoreCase);

    // Service Studio's tool errors are free text with no code, so this is the one place that reads them: the kind is
    // set when the reply is first parsed, and every retry or recovery branches on CliError.Kind.
    internal static CliErrorKind Classify(string studioMessage) =>
        studioMessage.Contains("session token", StringComparison.OrdinalIgnoreCase) ? CliErrorKind.StudioStaleToken
        : studioMessage.Contains("already", StringComparison.OrdinalIgnoreCase) ? CliErrorKind.StudioEditSessionTaken
        : studioMessage.Contains("busy", StringComparison.OrdinalIgnoreCase) ? CliErrorKind.StudioBusy
        : SnapshotRace(studioMessage) ? CliErrorKind.StudioSnapshotRace
        : CliErrorKind.General;

    // A live read that lost the race for the module's snapshot: "OML not found: ...-in.oml" or "Could not find file
    // '...-in.oml'".
    internal static bool SnapshotRace(string message) =>
        message.Contains("-in.oml", StringComparison.OrdinalIgnoreCase)
        && (message.Contains("OML not found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Could not find file", StringComparison.OrdinalIgnoreCase));

    // listApps has no server or environment field, and publish and refresh name a module only. With two open modules of
    // one name (from two environments), Service Studio picks one and publishes it to the server it came from; refuse
    // instead. Any other reply shape returns null.
    internal static string? SameNameRefusal(JsonNode? reply, string module)
    {
        var open = reply is JsonObject o && o["apps"] is JsonArray apps
            ? apps.Count(
                a => a is JsonObject x && x["name"] is JsonValue n && n.TryGetValue<string>(out var s) && s == module
                              && x["isOpen"] is JsonValue v && v.TryGetValue<bool>(out var isOpen) && isOpen)
            : 0;
        return open > 1
            ? $"Service Studio has {open} open modules named '{module}', probably from different environments. It cannot tell them apart and would use one of them. " +
              "Close every copy but the one you mean, then run again."
            : null;
    }

    // The second cause of that answer, said after the first: a file that was published already (or was open when it
    // was published) is one version behind the server, and edits made to the older file do not carry over.
    internal static string ConcurrentAfterPublish(string module) =>
        $"If this file was published before and then changed, the server is one version ahead of it: get the latest with oml studio pull {module} --out <latest.oml>, " +
        "apply the spec to that file again (the changes made to the older file are not in it), then publish the new file.";

    internal static bool ConcurrentPublication(JsonNode? result) =>
        result?.ToJsonString().Contains("concurrent publication", StringComparison.OrdinalIgnoreCase) == true;

    // The modules a publish result names as outdated consumers: a quoted name in the message, or an object's name field
    // or extra info ("Name;Key"). Any other reply shape gives an empty list.
    internal static List<string> OutdatedConsumers(JsonNode? result, string producer)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        static bool Outdated(string s) => s.Contains("outdated consumer", StringComparison.OrdinalIgnoreCase);
        void Quoted(string s)
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                s, "['\"]([A-Za-z_][A-Za-z0-9_ ]*)['\"]")) found.Add(m.Groups[1].Value);
        }
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue v when v.TryGetValue<string>(out var text) && Outdated(text): Quoted(text); break;
                case JsonArray a: foreach (var x in a) Walk(x); break;
                case JsonObject o:
                    var texts =
                        o.Where(p => p.Value is JsonValue)
                            .Select(
                                p =>
                                    (
                                        p.Key,
                                        value: p.Value is JsonValue j && j.TryGetValue<string>(out var t) ? t : null))
                                            .Where(p => p.value is not null).ToList();
                    if (texts.Any(p => Outdated(p.value!)))
                        foreach (var (key, value) in texts)
                        {
                            if (key.Equals("extraInfo", StringComparison.OrdinalIgnoreCase))
                                found.Add(value!.Split(';')[0]);
                            else if (key.Equals("module", StringComparison.OrdinalIgnoreCase)
                                || key.Equals("eSpaceName", StringComparison.OrdinalIgnoreCase)) found.Add(value!);
                            else if (Outdated(value!)) Quoted(value!);
                        }
                    else foreach (var p in o) Walk(p.Value);
                    break;
            }
        }
        Walk(result);
        found.Remove(producer);
        return found.ToList();
    }

    // Service Studio answers "Service Studio is busy..." in a normal reply when it refreshed nothing. Only a text field
    // at the top of the reply counts: a deeper text (an element or message name) must not turn a real refresh into a
    // failure.
    internal static (bool refreshed, string? message) RefreshOutcome(JsonNode? result)
    {
        if (result is JsonObject response && response["message"] is JsonValue message
            && message.TryGetValue<string>(out var text)
            && (text.Contains("refresh failed", StringComparison.OrdinalIgnoreCase)
                || text.Contains("failed to refresh", StringComparison.OrdinalIgnoreCase)))
            return (false, text);
        var busy = result switch
        {
            JsonObject o => o.Select(p => p.Value).OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : null).FirstOrDefault(IsBusy),
            JsonValue v when v.TryGetValue<string>(out var s) && IsBusy(s) => s,
            _ => null,
        };
        return (busy is null, busy);
    }

    static bool IsBusy(string? s) => s is not null && s.Contains("is busy", StringComparison.OrdinalIgnoreCase);
}
