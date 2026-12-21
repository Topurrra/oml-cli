using System.Text.Json.Nodes;
using OmlCli.Core.Commands;
using OmlCli.Core.Models;
using OmlCli.Shared;
using OmlCli.Shared.Studio;

namespace OmlCli.Core.StudioLink;

static partial class Studio
{
    static (string name, string how, List<string> pushed) OpenModule(
        string target, bool push = true, bool close = false)
    {
        if (!target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
        {
            Connect();
            var tabs = ListApps();
            return StudioGuards.SameNameRefusal(tabs, target) is { } refusal ? throw new CliError(refusal, 2)
                : IsOpen(target, tabs) ? (target, "module", [])
                    : throw new CliError(
                        $"Module '{target}' is not open in Service Studio. Open it, or pass its .oml file.", 2);
        }

        // A missing or unreadable file is refused before oml connects: every connection brings Service Studio to the
        // front.
        var path = Path.GetFullPath(target);
        if (!File.Exists(path)) throw new CliError($"File not found: {path}", 2);
        string name;
        using (var m = Model.Load(path)) name = ((OutSystems.Model.Applications.IModule)m).Name;
        Connect();
        // The launch slot: a person is present and no other launch is starting. Taken before the open copy is closed,
        // so a refusal leaves the person's tab as it is, and held until the module has opened.
        IDisposable? slot = null;
        try
        {
            var tabs = ListApps();
            if (IsOpen(name, tabs))
            {
                if (StudioGuards.SameNameRefusal(tabs, name) is { } refusal) throw new CliError(refusal, 2);
                if (!push)
                    throw new CliError(
                        $"A module named '{name}' is already open in Service Studio, so this file would not be the one used. " +
                                              $"Close it there and run again, or run with '{name}' to use the open copy.", 2);
                if (PushTexts(path, name, closeIfNeeded: close) is { } pushedTexts)
                    return (name, "pushed", pushedTexts);
                slot = LaunchSlot(path);
                var open = OpenModuleNames();
                StudioUi.Close(name, open, OpenModuleNames);
            }
            else slot = LaunchSlot(path);
            StudioLaunch.OpenFile(path); // .oml opens in Service Studio
            var limit = StudioLaunch.OpenWaitSeconds;
            for (var waited = 0; waited < limit; waited += 2)
            {
                Thread.Sleep(2000);
                if (IsOpen(name)) return (name, "opened", []);
            }
            throw new CliError(
                $"Service Studio did not open '{name}' within {(limit == 180 ? "3 minutes" : limit + " seconds")}.", 2);
        }
        finally { slot?.Dispose(); }
    }

    // oml opens a .oml file in Service Studio only when a person is present, one launch at a time on this machine, and
    // counts it toward the limit only when it starts a new Service Studio (StudioLaunch). Each refusal is exit 2 and
    // names the manual step. A batch publish takes this slot for each module it opens, like a single publish.
    static IDisposable LaunchSlot(string file)
    {
        if (StudioLaunch.FileRefusal(file) is { } refusal) throw new CliError(refusal, 2);
        return StudioLaunch.Begin(out var busy, fileOpen: true) ?? throw new CliError(busy!, 2);
    }

    // Sets the file's changed theme style sheets and script texts in the open module (see StudioPush). Refuses, with
    // nothing changed, when the file differs from the open copy in anything else.
    // closeIfNeeded (--close): returns null when the module must be closed so the file can be opened.
    static List<string>? PushTexts(string path, string name, bool closeIfNeeded = false)
    {
        StartSession(name, "oml publish");
        var temp = Path.Combine(Path.GetTempPath(), "oml-cli", "push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var openCopy = Path.Combine(temp, "open.oml");
            var saved = SessionSave(name, "eSpace => { }");
            // A save that is the file itself would compare the file with itself and call it a match.
            if (StudioPush.IsTheFile(saved, path))
                throw new CliError(
                    $"Service Studio's copy of '{name}' is this file itself, so oml cannot tell what differs. Nothing was changed. Close '{name}' in Service Studio and run again.",
                    2);
            File.Copy(saved, openCopy);
            List<StudioPush.TextEdit> edits; List<string> other; string? stale;
            using (var open = Model.Load(openCopy))
            using (var file = Model.Load(path))
            {
                (edits, other) = StudioPush.Differences(open, file);
                stale =
                    other.Count == 0 ? null
                    : StudioPush.StaleBase(
                        name,
                        ModuleHeader.Read(openCopy)?.GeneralHash,
                        StudioPush.History(open),
                        ModuleHeader.Read(path)?.GeneralHash,
                        StudioPush.History(file));
            }
            // More than texts differ, so this file would be opened in Service Studio: a stale base would fail there.
            if (stale is not null) throw new CliError(stale, 2);
            if (other.Count > 0)
            {
                if (closeIfNeeded) return null;
                throw new CliError(StudioPush.Refusal(name, other), 2);
            }
            if (edits.Count == 0) return [];
            var edited = SessionSave(name, StudioPush.Code(edits), "OutSystems.Model");
            List<string> wrong;
            using (var check = Model.Load(edited)) wrong = StudioPush.Mismatches(check, edits);
            if (wrong.Count > 0)
                throw new CliError(
                    $"Setting the texts in the open '{name}' did not take for: {string.Join(", ", wrong)}. Nothing was merged; close '{name}' in Service Studio and run again.",
                    2);
            var merged = Call("omlMerge", new JsonObject { ["eSpaceName"] = name, ["mutatedOmlPath"] = edited });
            if (merged["merged"] is JsonValue ok && ok.TryGetValue<bool>(out var done) && !done)
                throw new CliError(
                    $"Service Studio did not merge the texts into '{name}' ({merged.ToJsonString()}).", 2);
            return edits.Select(e => $"{e.Kind} {e.Name}").ToList();
        }
        finally
        {
            try { Call("endOmlEditSession", new JsonObject { ["eSpaceName"] = name }); } catch (CliError) { }   // cleanup: the edit session may already be gone
            BestEffort.DeleteFolder(temp);
        }
    }

    static void StartSession(string name, string command)
    {
        try { Call("startOmlEditSession", new JsonObject { ["eSpaceName"] = name }); }
        catch (CliError e) when (e.Kind == CliErrorKind.StudioEditSessionTaken)
        {
            // Never end a session another agent started: it would discard that agent's unmerged work.
            throw new CliError(
                $"Another agent already has an edit session on '{name}', and Service Studio allows only one. " +
                               $"Wait until it ends, then run {command} again.", 2);
        }
    }

    // Runs Model API code in the open edit session; returns the file Service Studio saved.
    static string SessionSave(string name, string code, params string[] imports)
    {
        var applied = Call("applyModelApiCode", new JsonObject
        {
            ["eSpaceName"] = name,
            ["code"] = code,
            ["imports"] = new JsonArray(imports.Select(i => (JsonNode?)i).ToArray()),
        });
        if (applied["exceptionMessage"] is JsonValue ex && ex.TryGetValue<string>(out var message)
            && message.Length > 0)
            throw new CliError($"applyModelApiCode failed: {message}", 2);
        var saved = applied["mutatedOmlPath"]?.GetValue<string>();
        if (string.IsNullOrEmpty(saved) || !File.Exists(saved))
            throw new CliError(
                $"applyModelApiCode returned no saved file (got: {applied.ToJsonString()}).", 2);
        return saved;
    }

    static bool IsOpen(string name, JsonObject? tabs = null) =>
        ((tabs ?? ListApps())["apps"] as JsonArray ?? new()).Any(a =>
            a?["name"]?.GetValue<string>() == name && a["isOpen"]?.GetValue<bool>() == true);
}
