using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Studio;

// The Service Studio update canary. Service Studio updates itself, and oml studio finds what it drives by name at run
// time, so a build can lose a member and one tool then fails. `oml studio status` compares the running Service Studio
// with the one oml saw last, reads what the add-on's own probe (status, Capabilities) says resolves, adds oml's side
// (the read tools oml calls that the running add-on lacks), and says which oml studio tools are off before an agent
// hits the failure. What it saw goes to oml's local state (Locations.StudioCanary), never into Service Studio. oml
// doctor and the dashboard read that file without asking Service Studio.
static partial class StudioBridge
{
    // The read tools oml studio's listing commands call; an add-on older than this oml may lack one. (uses and layout
    // name their own tool, getElementConsumers and getFlowLayout, when it is missing.)
    static readonly string[] OmlTools =
        ["status",
            "listApplications",
            "listModules",
            "getModuleVersions",
            "getConsumers",
            "getElementConsumers",
            "searchPublicElements",
         "getApplicationDependencies",
         "getApplicationApi",
         "listChanges",
         "downloadModule",
         "downloadModules",
         "downloadApplication"];

    // Each group of the add-on's Capabilities (studio/src/Studio.cs) and the tools it decides. A group the add-on adds
    // that oml does not know is still reported, with no tools named.
    static readonly (string Group, string[] Tools)[] CapabilityTools =
    [
        ("OpenModule", ["openModule"]),
        ("CloseModule", ["closeModule"]),
        ("CloseDialog", ["closeDialog"]),
        ("AddDependency", ["addDependency"]),
        ("EditSessionCheck", ["addDependency", "setReferenceTenantIdentifier", "layoutFlows"]),
        ("ReferenceCheck", ["addDependency"]),
        ("LayoutFlows", ["layoutFlows", "getFlowLayout"]),
        ("DialogWatch", ["openModule", "closeDialog"]),
        ("Upload", ["uploadModules"]),
        ("ElementConsumers", ["getElementConsumers"]),
        ("UsageCount", ["getElementConsumers (countUsages, part)"]),
        ("Ownership", ["listApplications", "listModules", "the write tools' guard for OutSystems modules"]),
        ("Applications", ["createApplication", "updateApplication"]),
        ("CreateModule", ["createModule"]),
        ("CloneModule", ["cloneModule"]),
        ("MoveModule", ["moveModule"]),
        ("ConvertModule", ["convertModule"]),
        ("ReferenceTenantIdentifier", ["setReferenceTenantIdentifier"]),
        ("TrueChange", ["getTrueChange"]),
        ("JavaScriptCheck", ["checkJavaScript"]),
        ("ApplicationApi", ["getApplicationApi", "listChanges"]),
        ("AppDownload", ["downloadApplication"]),
    ];

    sealed record CanaryState(
        string? ServiceStudio,
        string? Installed,
        string? Addin,
        string? CheckedAt,
        string? Previous,
        string? ChangedAt,
        string[] Off, string[] Missing);

    // What oml saw last, or null when there is no record (never checked, or the file cannot be read).
    static CanaryState? ReadCanary()
    {
        try
        {
            var file = Locations.StudioCanary;
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject o) return null;
            string[] List(string name) =>
                (Prop(o, name) as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0)
                    .ToArray() ?? [];
            string? One(string name) => Text(o, name) is { Length: > 0 } s ? s : null;
            return new CanaryState(
                One("serviceStudio"),
                One("installed"),
                One("addin"),
                One("checkedAt"),
                One("previous"),
                One("changedAt"),
                List("off"),
                List("missing"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        { return null; }
    }

    // The error text when the record could not be written, else null.
    static string? SaveCanary(CanaryState state)
    {
        try
        {
            var file = Locations.StudioCanary;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var o = new JsonObject
            {
                ["schema"] = 1,
                ["about"] =
                    "The Service Studio version oml studio last saw and which of its tools were off; written by oml studio status, read by oml doctor and the dashboard.",
                ["serviceStudio"] = state.ServiceStudio,
                ["installed"] = state.Installed,
                ["addin"] = state.Addin,
                ["checkedAt"] = state.CheckedAt,
                ["previous"] = state.Previous,
                ["changedAt"] = state.ChangedAt,
                ["off"] = new JsonArray(state.Off.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                ["missing"] = new JsonArray(state.Missing.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            };
            WriteAtomic(file, o.ToJsonString(JsonOutput.EscapedIndented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BridgeError) { return e.Message; }
    }

    // The version of the installed ServiceStudio.exe (what oml doctor shows), or null.
    internal static string? InstalledStudioVersion()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) return Locations.StudioBuild(Locations.ServiceStudio);
            var exe = Path.Combine(Locations.ServiceStudio, Locations.StudioExecutable);
            return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).FileVersion : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // oml doctor's canary check: a line to warn about, or null. Reads oml's record only; Service Studio is not asked.
    // It speaks only when the installed Service Studio is not the one oml last checked, or the last check found tools
    // off.
    internal static (string Detail, string Fix)? CanaryWarning(string? installed)
    {
        if (ReadCanary() is not { } saved) return null;
        var when = saved.CheckedAt is { Length: > 0 } t ? t : "an earlier day";
        if (installed is not null && saved.Installed is not null
            && !installed.Equals(saved.Installed, StringComparison.OrdinalIgnoreCase))
            return ($"Service Studio is {installed} now; oml studio last checked {saved.Installed} ({when}), so which oml studio tools work with this build is not known.",
                "Start Service Studio with oml studio start, then run: oml studio status");
        if (saved.Off.Length + saved.Missing.Length > 0)
            return ($"At its last check ({when}, Service Studio {saved.ServiceStudio ?? saved.Installed ?? "unknown"}) these oml studio tools were off: "
                + string.Join(
                    ", ",
                    saved.Off.Concat(saved.Missing)) + ".", "Run: oml studio status (it says why, and what to do)");
        return null;
    }

    // The canary for the running add-on: raw is its status answer. Writes oml's record and returns the report.
    static JsonObject Canary(Client client, JsonNode? raw)
    {
        var running = Text(raw, "ServiceStudio") is { Length: > 0 } r ? r : null;
        var addin =
            Text(raw, "OmlStudio") is { Length: > 0 } a ? a : Text(raw, "Bridge") is { Length: > 0 } b ? b : null;
        var installed = InstalledStudioVersion();
        var before = ReadCanary();
        var changed =
            before?.ServiceStudio is { } seen && running is not null
            && !seen.Equals(running, StringComparison.OrdinalIgnoreCase);

        // The add-on's own probe: each group "ok", "ok, through ..." (works, by a fallback) or what is missing.
        var capabilities = Prop(raw, "Capabilities") as JsonObject;
        var groups = new JsonObject();
        var off = new List<JsonObject>();
        var offTools = new SortedSet<string>(StringComparer.Ordinal);
        var degraded = new List<JsonObject>();
        if (capabilities is not null)
            foreach (var (name, value) in capabilities)
            {
                var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "";
                groups[name] = text;
                if (text == "ok") continue;
                var tools =
                    CapabilityTools.FirstOrDefault(c => c.Group.Equals(name, StringComparison.OrdinalIgnoreCase)).Tools
                    ?? [];
                if (text.StartsWith("ok", StringComparison.Ordinal))
                {
                    degraded.Add(new JsonObject { ["group"] = name, ["detail"] = text });
                    continue;
                }
                off.Add(new JsonObject
                {
                    ["group"] = name,
                    ["tools"] = new JsonArray(tools.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                    ["because"] = text,
                });
                foreach (var t in tools) offTools.Add(t);
            }

        // oml's side: a read tool oml calls that the running add-on does not have (an add-on older than this oml).
        var names = client.ToolNames();
        var missing = OmlTools.Where(t => !names.Contains(t)).ToArray();

        var report = new JsonObject
        {
            ["serviceStudio"] = running,
            ["installed"] = installed,
            ["changed"] = changed,
            ["previous"] = changed ? before!.ServiceStudio : before?.Previous,
        };
        if (before is null) report["firstCheck"] = true;
        var ok = off.Count == 0 && missing.Length == 0;
        report["ok"] = ok;
        report["toolsOff"] = new JsonArray(offTools.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
        report["off"] = new JsonArray(off.Select(o => (JsonNode)o).ToArray());
        if (degraded.Count > 0) report["degraded"] = new JsonArray(degraded.Select(d => (JsonNode)d).ToArray());
        if (missing.Length > 0)
            report["oml"] = new JsonObject
            {
                ["missingTools"] = new JsonArray(missing.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                ["because"] =
                    $"oml studio in Service Studio ({addin ?? "unknown version"}) is older than this oml ({OmlVersion}) and lacks these read tools.",
            };
        report["capabilities"] =
            capabilities is null
            ? JsonValue.Create("The running oml studio does not report Capabilities (it is older than this oml).")
            : groups;

        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var saveError =
            SaveCanary(new CanaryState(running ?? before?.ServiceStudio, installed ?? before?.Installed, addin, now,
            changed ? before!.ServiceStudio : before?.Previous, changed ? now
                : before?.ChangedAt, offTools.ToArray(), missing));
        if (saveError is not null) report["state"] = $"not saved: {saveError}";
        report["checkedAt"] = now;

        var lead = changed
            ? $"Service Studio is {running} now (oml last saw {before!.ServiceStudio}). "
            : before is null ? $"First check: Service Studio {running ?? "(version unknown)"}. "
                : $"Service Studio {running ?? "(version unknown)"}, as at the last check. ";
        // A group that works with less (or through a fallback) is named in summary and next, not only under degraded: a
        // reader of summary must not take "every tool resolves its members" for a build where one goes without a
        // member.
        var lessNames = degraded.Select(d => Text(d, "group")).ToArray();
        var less = degraded.Count == 0 ? ""
            : $"{degraded.Count} group{(degraded.Count == 1 ? " works" : "s work")} with less or through a fallback: {string.Join(", ", lessNames)} (degraded says what each does instead).";
        report["summary"] = lead + (ok
            ? degraded.Count == 0 ? "Every oml studio tool resolves its members in this build."
                : "Every oml studio tool works in this build, and none is off. " + less
            : $"{offTools.Count + missing.Length} oml studio tool{(offTools.Count + missing.Length == 1 ? " is" : "s are")} off: {string.Join(", ", offTools.Concat(missing))}." + (less.Length > 0 ? " Also, " + char.ToLowerInvariant(less[0]) + less[1..] : ""));
        var lessNext = degraded.Count == 0 ? ""
            : $"The tools of {string.Join(", ", lessNames)} still work, without the member each names in degraded and by the route it says; report the build to the oml maintainer if what they leave out matters to you.";
        report["next"] = ok
            ? degraded.Count == 0 ? "Nothing to do." : "Nothing blocks a tool. " + lessNext
            : (missing.Length > 0 && off.Count == 0
                ? "Close Service Studio and start it again with oml studio start: the oml studio inside it is older than this oml."
                : "Do not call the tools listed in toolsOff on this build: each fails with a message naming the member Service Studio dropped. Report the build and this answer to the oml maintainer; oml update may already have the fix.")
                + (lessNext.Length > 0 ? " " + lessNext : "");
        return report;
    }

    // oml studio status: oml studio inside Service Studio, with the canary. Exit 0 when every tool resolves, 1 when
    // some are off, 2 when oml studio does not answer (then lastCheck is what oml saw last).
    static (JsonObject, int) StatusVerb()
    {
        var o = AddinStatus(withCanary: true);
        if (o["ready"]?.GetValue<bool>() != true)
        {
            o["lastCheck"] = CanaryRecord();
            return (o, 2);
        }

        var ok = o["canary"]?["ok"]?.GetValue<bool>() != false && o["missingTools"] is null;
        return (o, ok ? 0 : 1);
    }

    // The stored record for the dashboard and readers that must not touch Service Studio.
    internal static JsonObject CanaryRecord()
    {
        var saved = ReadCanary();
        if (saved is null)
            return new JsonObject
            {
                ["checked"] = false,
                ["installed"] = InstalledStudioVersion(),
                ["next"] =
                    "Start Service Studio with oml studio start, then run oml studio status: it records which oml studio tools work with this build.",
            };
        var installed = InstalledStudioVersion();
        var stale =
            installed is not null && saved.Installed is not null
            && !installed.Equals(saved.Installed, StringComparison.OrdinalIgnoreCase);
        return new JsonObject
        {
            ["checked"] = true,
            ["serviceStudio"] = saved.ServiceStudio,
            ["installed"] = installed,
            ["checkedAt"] = saved.CheckedAt,
            ["previous"] = saved.Previous,
            ["changedAt"] = saved.ChangedAt,
            ["toolsOff"] = new JsonArray(saved.Off.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            ["missingTools"] = new JsonArray(saved.Missing.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            ["ok"] = !stale && saved.Off.Length + saved.Missing.Length == 0,
            ["updatedSinceCheck"] = stale,
            ["next"] = stale
                ? $"Service Studio is {installed} now, not {saved.Installed}: run oml studio status with Service Studio started by oml studio start."
                : saved.Off.Length + saved.Missing.Length > 0 ? "Run oml studio status for the reasons."
                    : "Nothing to do.",
        };
    }
}
