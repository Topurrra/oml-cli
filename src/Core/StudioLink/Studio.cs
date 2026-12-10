using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Commands;
using OmlCli.Core.Packaging;
using OmlCli.Shared;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;

namespace OmlCli.Core.StudioLink;

// Client for the MCP server built into Service Studio 11.55.91+ (Edit > MCP Server > Start MCP server).
// Publishing and refreshing references need the live Service Studio session, so these commands drive it there.
static class Studio
{
    static readonly int Port = Locations.StudioPort;
    static readonly string Url = Locations.StudioUrl;
    // The token is an authorization secret: keep it in the temp folder, never in a project.
    static readonly string TokenFile = Path.Combine(Path.GetTempPath(), "oml-cli", $"studio-token-{Port}");
    // No client-wide timeout: every call waits as long as Service Studio's own timeout for its tool, plus a grace (StudioSettings.WaitFor).
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static int nextId;
    static TimeSpan? callTimeout; // set around one best-effort call; null means the tool's own wait
    // createSessionToken waits for a person to answer Service Studio's approval dialog, which has no Studio timeout.
    static readonly TimeSpan ApprovalWait = TimeSpan.FromMinutes(5);

    const string ManualPublish = "Publish it manually instead: open the module in Service Studio and use 1-Click Publish.";
    const string ManualRefresh = "Refresh them manually instead: in Service Studio open Manage Dependencies and use Refresh All.";

    public static object Status() => Guard("Reading Service Studio's open modules", "Check Edit > MCP Server in Service Studio.", () =>
    {
        Connect();
        return new { url = Url, server = serverLine, canOpen = Has("openModule"), apps = ListApps()["apps"] };
    });

    // The names of the modules open now; the batch publish checks them before it publishes anything.
    public static List<string> OpenModuleNames() => Guard("Reading Service Studio's open modules", "Check Edit > MCP Server in Service Studio.", () =>
    {
        Connect();
        return (ListApps()["apps"] as JsonArray ?? new())
            .Where(a => a?["isOpen"]?.GetValue<bool>() == true).Select(a => a!["name"]!.GetValue<string>()).ToList();
    });

    // `oml query <Module> "<ModelQL>" --live`: the read-only runQuery tool on the open module. A refused query comes back
    // as {"error": {"message"}}, so oml query prints the tool's message with its hint; the answer as {"result": ...}.
    public static JsonNode Query(string module, string query) => Guard("Querying the open module in Service Studio", "Run the query without --live on the module's .oml file.", () =>
    {
        Connect();
        if (!IsOpen(module)) throw new CliError($"Module '{module}' is not open in Service Studio.", 2);   // Guard adds: run the query without --live
        try { return (JsonNode)new JsonObject { ["result"] = LiveRead("runQuery", new JsonObject { ["eSpaceName"] = module, ["query"] = query }).DeepClone() }; }
        catch (CliError e) when (e.Message.StartsWith("runQuery: ", StringComparison.Ordinal))
        {
            return new JsonObject { ["error"] = new JsonObject { ["message"] = e.Message["runQuery: ".Length..] } };
        }
    });

    public static int Publish(string target, bool close = false)
    {
        var r = PublishOne(target, close);
        Cli.Emit(new { module = r.module, published = r.published, warning = r.warning, fileUpdated = r.fileUpdated, backup = r.backup, consumers = r.consumers, result = r.result, manualStep = r.published ? null : ManualPublish });
        return r.published ? 0 : 1;
    }

    // `oml studio close <Module>`: closes that module's tab, only when its label is certain and it has no unsaved changes.
    public static int CloseModule(string module) => Guard("Closing the module in Service Studio", "", () =>   // every refusal below says what to do; no fixed step fits them all
    {
        Connect();
        if (StudioGuards.SameNameRefusal(ListApps(), module) is { } refusal) throw new CliError(refusal, 2);
        var open = OpenModuleNames();
        if (!open.Contains(module))
            throw new CliError($"Module '{module}' is not open in Service Studio. " + (open.Count == 0 ? "No module is open." : $"Open modules: {string.Join(", ", open)}."), 2);
        StudioUi.Close(module, open, OpenModuleNames);
        Cli.Emit(new JsonObject { ["module"] = module, ["closed"] = true, ["stillOpen"] = JsonOutput.Keep(OpenModuleNames().Select(n => (JsonNode?)JsonValue.Create(n))) });
        return 0;
    });

    // `oml studio open <Module> [--environment <host>]`: searchApps finds the module on the environment Service Studio is
    // logged in to, openModule opens it in a new tab (Service Studio 11.55.99.65452 and later). Never closes anything.
    public static int OpenFromServer(string module, string? environment) => Guard("Opening the module in Service Studio",
        "Open it in Service Studio with Open from Environment.", () =>
    {
        Connect();
        if (!Has("openModule"))
        {
            string? build = null;
            try { build = Model.InstalledBuild(); } catch (Exception) { /* the message works without it */ }
            throw new CliError($"oml studio open needs Service Studio 11.55.99.65452 or later{(build is null ? "" : $"; this one is {build}")}: older builds have no openModule tool in their MCP server. " +
                               $"Ask the user to open {module} in Service Studio with Open from Environment (or to update Service Studio), then continue with oml pull {module}.", 2);
        }
        var search = new JsonObject { ["search"] = module };
        if (environment is not null) search["environment"] = environment;
        var found = Call("searchApps", search);
        var matches = (found["apps"] as JsonArray ?? new()).SelectMany(a => (a?["modules"] as JsonArray ?? new())
                .Select(m => (app: a!["name"]?.GetValue<string>() ?? "", m: m!)))
            .Where(x => string.Equals(x.m["name"]?.GetValue<string>(), module, StringComparison.OrdinalIgnoreCase)).ToList();
        var env = found["environment"]?.GetValue<string>();
        if (matches.Count == 0)
            throw new CliError($"No module named '{module}' on {env ?? "the environment Service Studio is logged in to"}." +
                               (found["message"]?.GetValue<string>() is { Length: > 0 } hint ? " " + hint : ""), 2);
        if (matches.Count > 1)
            throw new CliError($"Several modules named '{module}': {string.Join(", ", matches.Select(x => $"{x.m["name"]} ({x.app})"))}. Open the one you mean in Service Studio.", 2);
        var (appName, row) = matches[0];
        var name = row["name"]!.GetValue<string>();
        if (row["isOpen"]?.GetValue<bool>() == true)
        {
            Cli.Emit(new { module = name, application = appName, environment = env, status = "alreadyOpen", tabIds = row["tabIds"] });
            return 0;
        }
        var open = new JsonObject { ["moduleKey"] = row["key"]!.GetValue<string>() };
        if (environment is not null) open["environment"] = environment;
        JsonNode result = new JsonObject();
        for (var attempt = 0; attempt < 8; attempt++)   // each call waits up to 45 s while Service Studio downloads and loads it
        {
            result = Call("openModule", (JsonObject)open.DeepClone());
            if (result["status"]?.GetValue<string>() != "opening") break;
            TerminalProgress.Message(result["message"]?.GetValue<string>() ?? "Service Studio is still opening the module...");
        }
        var status = result["status"]?.GetValue<string>() ?? "unknown";
        Cli.Emit(new
        {
            module = name,
            application = appName,
            environment = env,
            status,
            message = result["message"]?.GetValue<string>(),
            tabId = result["module"]?["tabId"]?.GetValue<string>(),
            inNewWindow = result["inNewWindow"]?.GetValue<bool>(),
            next = status == "opening" ? $"Service Studio is still opening it; if it shows a dialog, answer it there, then run oml studio open {name} again." : null,
        });
        return status is "opened" or "alreadyOpen" ? 0 : 1;
    });

    // One publish, without printing: `publish` prints it, and the batch publish (PublishBatch) collects it.
    public static PublishBatch.PublishResult PublishOne(string target, bool close = false)
    {
        PlatformGuard.RefuseTarget(target);   // before Service Studio is asked anything
        return PublishOneGuarded(target, close);
    }

    static PublishBatch.PublishResult PublishOneGuarded(string target, bool close) => Guard("Publishing through Service Studio", ManualPublish, () =>
    {
        string name, how; List<string> pushed;
        (name, how, pushed) = OpenModule(target, close: close);
        JsonNode? apps = null;
        try { apps = ListApps(); } catch (CliError) { } // only for the warning: a failed lookup never blocks a publish
        var warnings = new List<string>();
        // Read before the publish, said after it only when the publish did not succeed (StudioGuards.VersionZeroAfter).
        var zero = StudioGuards.PublishWarning(name, StudioGuards.FindApp(apps, name));
        var result = Call("omlPublish", new JsonObject { ["eSpaceName"] = name });
        // A file Service Studio has just opened can still be loading: its first publish answers "busy". Wait and try again.
        for (var waited = 0; how == "opened" && waited < 120 && !Flag(result, "published", "omlPublish") && Busy(result); waited += 5)
        {
            Thread.Sleep(5000);
            result = Call("omlPublish", new JsonObject { ["eSpaceName"] = name });
        }
        // Without the user's permission for automatic merge and publish, omlPublish answers at once with status "blocked".
        var blocked = StudioGuards.Blocked(result);
        if (blocked)
            warnings.Add($"Service Studio blocked the publish of '{name}': oml-cli has no permission to merge and publish. Do not run the publish again until that is changed. " +
                         "In Service Studio open the AI agent configuration dialog (MCP Configuration) and tick the option \"allow automatic merge and publish\" (only the user can; it is the publish approval). " +
                         $"Then run: oml publish {target}. Or publish '{name}' in Service Studio yourself.");
        if (how == "pushed")
            warnings.Add(pushed.Count == 0
                ? $"'{name}' was open in Service Studio and already matched this file; the open copy was published."
                : $"'{name}' was open in Service Studio, so these texts were set in the open copy from the file, then it was published: {string.Join(", ", pushed)}.");
        if (StudioPush.UploadSkipped(result))
            warnings.Add("Service Studio skipped the upload: the server already has this version, so nothing new was deployed." +
                         (how == "module" ? " If you installed a newer file, publish the file instead: oml publish <file.oml>." : ""));
        var published = Flag(result, "published", "omlPublish");
        var concurrent = StudioGuards.ConcurrentPublication(result);
        if (concurrent)
            warnings.Add($"Service Studio answered 'concurrent publication': this file is not based on the version on the server (a file from a package is version 0 to Service Studio). " +
                         $"Close the open '{name}' tab without saving and open it from the server: oml studio open {name} --environment <server host> (Service Studio 11.55.99.65452 and later; ask the user first), or the user uses Open from Environment. Then oml pull {name} --out <file.oml>, apply the spec to that file and publish it.");
        // First only when it may be the cause: after 'concurrent publication' or a blocked publish, that warning leads.
        if (StudioGuards.VersionZeroAfter(name, zero, published, concurrent) is { } zeroAfter)
            if (concurrent || blocked) warnings.Add(zeroAfter); else warnings.Insert(0, zeroAfter);
        // The server has a new version: what oml studio keeps of the environment is stale (StudioPublishRecord).
        if (published) StudioPublishRecord.Note(name, DateTime.UtcNow);
        // The server now has the open copy: the file becomes that copy, so the next cycle starts from the server's version.
        string? fileUpdated = null, backup = null;
        if (published && how == "pushed")
            try { (fileUpdated, backup) = WriteBack(Path.GetFullPath(target), name); }
            catch (CliError e) { warnings.Add($"The published version was not written back to the file ({e.Message}). Before the next change, get it with: oml pull {name} --out <new.oml>."); }
        var consumers = published ? Consumers(name, target, result, pushed, how) : [];
        if (consumers.Count > 0)
            warnings.Add($"Theme and script changes reach a consumer only when it is republished. Republish: {string.Join(", ", consumers.Select(c => c.module))}.");
        var warning = warnings.Count == 0 ? null : string.Join(" ", warnings);
        return new PublishBatch.PublishResult(name, published, warning, result, fileUpdated, backup, consumers.Count == 0 ? null : consumers);
    });

    // A copy of the module as it is open now (just published), over the file, with a backup. Service Studio can be busy right after a publish.
    static (string file, string backup) WriteBack(string path, string name)
    {
        for (var attempt = 1; ; attempt++)
        {
            var temp = Path.Combine(Path.GetTempPath(), "oml-cli", "writeback-" + Guid.NewGuid().ToString("N") + ".oml");
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            try
            {
                StartSession(name, "oml publish");
                try { File.Copy(SessionSave(name, "eSpace => { }"), temp); }
                finally { Call("endOmlEditSession", new JsonObject { ["eSpaceName"] = name }); }
                return (path, StudioPush.ReplaceWithBackup(path, temp));
            }
            catch (CliError e) when (attempt < 4 && e.Message.Contains("busy", StringComparison.OrdinalIgnoreCase)) { Thread.Sleep(5000); }
            finally { File.Delete(temp); }
        }
    }

    // The consumers to republish: those the publish result names, and, after a theme or script push, the modules next to the file that reference this one.
    static List<PublishBatch.Consumer> Consumers(string name, string target, JsonNode result, List<string> pushed, string how)
    {
        var named = StudioGuards.OutdatedConsumers(result, name);
        var textChange = how == "pushed" && pushed.Any(p => p.StartsWith("theme ", StringComparison.Ordinal) || p.StartsWith("script ", StringComparison.Ordinal));
        if (textChange && target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)) named = named.Union(StudioPush.ConsumersInFolder(Path.GetFullPath(target), name)).ToList();
        if (named.Count == 0) return [];
        List<string> open = [];
        try { open = OpenModuleNames(); } catch (CliError) { } // only for the "next" text
        return named.OrderBy(n => n, StringComparer.Ordinal).Select(n => new PublishBatch.Consumer(n, open.Contains(n),
            open.Contains(n) ? $"oml publish {n}" : $"open {n} in Service Studio, then oml publish {n}")).ToList();
    }

    static bool Busy(JsonNode result) => result.ToJsonString().Contains("busy", StringComparison.OrdinalIgnoreCase);

    public static int References(string target)
    {
        PlatformGuard.RefuseTarget(target);   // before Service Studio is asked anything
        return ReferencesGuarded(target);
    }

    static int ReferencesGuarded(string target) => Guard("Refreshing references through Service Studio", ManualRefresh, () =>
    {
        var name = OpenModule(target, push: false).name;
        var result = Call("omlRefreshReferences", new JsonObject { ["eSpaceName"] = name });
        var (refreshed, busy) = StudioGuards.RefreshOutcome(result);
        if (!refreshed)
        {
            Cli.Emit(new { module = name, refreshed = false, message = busy, result, manualStep = ManualRefresh });
            return 1;
        }
        var hasErrors = Flag(result, "hasErrors", "omlRefreshReferences");
        Cli.Emit(new
        {
            module = name,
            refreshed = true,
            result,
            manualStep = hasErrors ? ManualRefresh : null,
            next = ProfileSteps.Publish(name) is { } publish ? "The refreshed module is open in Service Studio. " + publish : "The refreshed module is open in Service Studio; save or publish it there.",
        });
        return hasErrors ? 1 : 0;
    });

    const string ManualPull = "Save it manually instead: in Service Studio, save the module as an .oml file.";

    // Service Studio 11.55.93+ edit sessions: check out a working copy, save it with an empty change, copy the
    // saved file, then end the session. Nothing is merged, so the live module never changes.
    public static int Pull(string? module, string? output)
    {
        // A wrong output path is the user's to fix, not a Service Studio failure: check it before connecting.
        if (output is not null && File.Exists(Path.GetFullPath(output)))
            throw new CliError($"Output already exists: {Path.GetFullPath(output)}. Use a new output path, or delete that file first.", 2);
        return Guard("Pulling the open module from Service Studio", ManualPull, () => PullOpen(module, output));
    }

    static int PullOpen(string? module, string? output)
    {
        Connect();
        var open = (ListApps()["apps"] as JsonArray ?? new())
            .Where(a => a?["isOpen"]?.GetValue<bool>() == true).Select(a => a!["name"]!.GetValue<string>()).ToList();
        var name = module ?? (open.Count == 1 ? open[0]
            : throw new CliError(open.Count == 0 ? "No module is open in Service Studio. Open the module first."
                : $"Several modules are open ({string.Join(", ", open)}). Name the one to pull: oml pull <Module>.", 2));
        if (!open.Contains(name)) throw new CliError($"Module '{name}' is not open in Service Studio. Open it first.", 2);
        var path = Path.GetFullPath(output ?? name + ".oml");
        if (File.Exists(path)) throw new CliError($"Output already exists: {path}. Use a new output path, or delete that file first.", 2);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); // before the session, so a bad path costs nothing

        StartSession(name, "oml pull");
        try { File.Copy(SessionSave(name, "eSpace => { }"), path); }
        finally { Call("endOmlEditSession", new JsonObject { ["eSpaceName"] = name }); }

        string pulled;
        OutSystems.Model.IValidationMessage[] errors;
        object[] grouped = []; // read while the module is open: owner names need it
        int? studioCount = null; int found = 0; string? failure = null;
        using (var m = Model.Load(path))
        {
            pulled = ((OutSystems.Model.Applications.IModule)m).Name;
            errors = Model.Errors(m);
            if (errors.Length > 0)
            {
                // Ask Service Studio what it shows for the open module. A failed call keeps the 1.5.1 behavior.
                bool[]? flags = null;
                try
                {
                    // Best effort: this one call gets 30 s, so a hung Service Studio cannot hold the pull.
                    callTimeout = TimeSpan.FromSeconds(30);
                    var studio = StudioCompare.ParseErrors(LiveRead("getValidationMessages", new JsonObject { ["eSpaceName"] = name, ["filter"] = new JsonArray("error") }));
                    studioCount = studio.Count;
                    flags = StudioCompare.InStudio(errors.Select(e => new StudioCompare.Message(e.Id, e.Message)).ToList(), studio);
                    found = flags.Count(f => f);
                }
                catch (Exception e) { failure = Shorten(e.Message); }
                finally { callTimeout = null; }
                var byMessage = flags is null ? null : errors.Zip(flags).ToDictionary(p => (object)p.First, p => p.Second, ReferenceEqualityComparer.Instance);
                grouped = Model.Grouped(errors, byMessage is null ? null : e => byMessage[e], pulled);
            }
        }
        const string note = "Taken from the module as it is open in Service Studio now. The open module was not changed.";
        if (errors.Length == 0)
        {
            Cli.Emit(new { module = pulled, file = path, bytes = new FileInfo(path).Length, note });
            return 0;
        }
        // Service Studio's MCP has no plain save (Ctrl+S): pull saves an edit-session copy with an empty change, and that
        // copy can show errors the open module does not have. The comparison above tells which ones.
        Cli.Emit(new
        {
            module = pulled,
            file = path,
            bytes = new FileInfo(path).Length,
            note,
            errors = grouped,
            attention = StudioCompare.Attention(pulled, errors.Length, studioCount, found, failure),
        });
        return 1;
    }
    // publish/references use Service Studio's Beta MCP write tools, which may change in a later release. Whatever
    // breaks (tool renamed, result reshaped, non-JSON reply), fail with one clear message and the manual step.
    static T Guard<T>(string what, string manualStep, Func<T> run)
    {
        const string beta = "This uses Service Studio's built-in MCP server, whose write tools are a Beta feature and may change between Service Studio releases.";
        TerminalProgress.Message(what + "...");
        try { return run(); }
        catch (CliError e) when (e.ExitCode == 2)
        {
            // A message that already says what the person does (it names Open from Environment, or ends with how the person allows a launch) needs no second hint.
            throw new CliError($"{what} failed: {e.Message}" + (manualStep.Length == 0 || e.Message.Contains(manualStep, StringComparison.Ordinal) || e.Message.Contains("Open from Environment", StringComparison.Ordinal) || e.Message.EndsWith(StudioLaunch.PermitHint, StringComparison.Ordinal) ? "" : " " + manualStep), 2);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException
                                       or HttpRequestException or TaskCanceledException)
        {
            throw new CliError($"{what} failed: unexpected reply from Service Studio ({e.GetType().Name}: {e.Message}). {beta} {manualStep}", 2);
        }
    }

    static bool Flag(JsonNode result, string field, string tool) =>
        result[field] is JsonValue v && v.TryGetValue<bool>(out var flag) ? flag
            : throw new CliError($"{tool} returned no '{field}' field (got: {Shorten(result.ToJsonString())}); " +
                                 "Service Studio's MCP tool may have changed in this release.", 2);

    static string Shorten(string text) => text; // whole: Service Studio's message is the answer

    // A module name must already be open ("module"). A file is opened in Service Studio first ("opened"). When a module
    // with the file's name is already open, publishing would act on that copy: if the file differs from it only in theme
    // style sheets and scripts, those texts are set in the open copy ("pushed", StudioPush); otherwise this refuses.
    static (string name, string how, List<string> pushed) OpenModule(string target, bool push = true, bool close = false)
    {
        if (!target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
        {
            Connect();
            return StudioGuards.SameNameRefusal(ListApps(), target) is { } refusal ? throw new CliError(refusal, 2)
                : IsOpen(target) ? (target, "module", []) : throw new CliError($"Module '{target}' is not open in Service Studio. Open it, or pass its .oml file.", 2);
        }

        // A missing or unreadable file is refused before oml connects: every connection brings Service Studio to the front.
        var path = Path.GetFullPath(target);
        if (!File.Exists(path)) throw new CliError($"File not found: {path}", 2);
        string name;
        using (var m = Model.Load(path)) name = ((OutSystems.Model.Applications.IModule)m).Name;
        Connect();
        // The launch slot: a person is present and no other launch is starting. Taken before the open copy is closed, so a
        // refusal leaves the person's tab as it is, and held until the module has opened.
        IDisposable? slot = null;
        try
        {
            if (IsOpen(name))
            {
                if (StudioGuards.SameNameRefusal(ListApps(), name) is { } refusal) throw new CliError(refusal, 2);
                if (!push) throw new CliError($"A module named '{name}' is already open in Service Studio, so this file would not be the one used. " +
                                              $"Close it there and run again, or run with '{name}' to use the open copy.", 2);
                if (PushTexts(path, name, closeIfNeeded: close) is { } pushedTexts) return (name, "pushed", pushedTexts);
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
            throw new CliError($"Service Studio did not open '{name}' within {(limit == 180 ? "3 minutes" : limit + " seconds")}.", 2);
        }
        finally { slot?.Dispose(); }
    }

    // oml opens a .oml file in Service Studio only when a person is present, one launch at a time on this machine, and
    // counts it toward the limit only when it starts a new Service Studio (StudioLaunch). Each refusal is exit 2 and names
    // the manual step. A batch publish takes this slot for each module it opens, like a single publish.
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
            File.Copy(SessionSave(name, "eSpace => { }"), openCopy);
            List<StudioPush.TextEdit> edits; List<string> other; string? stale;
            using (var open = Model.Load(openCopy))
            using (var file = Model.Load(path))
            {
                (edits, other) = StudioPush.Differences(open, file);
                stale = other.Count == 0 ? null : StudioPush.StaleBase(name, ModuleHeader.Read(openCopy)?.GeneralHash, StudioPush.History(open), ModuleHeader.Read(path)?.GeneralHash, StudioPush.History(file));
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
                throw new CliError($"Setting the texts in the open '{name}' did not take for: {string.Join(", ", wrong)}. Nothing was merged; close '{name}' in Service Studio and run again.", 2);
            var merged = Call("omlMerge", new JsonObject { ["eSpaceName"] = name, ["mutatedOmlPath"] = edited });
            if (merged["merged"] is JsonValue ok && ok.TryGetValue<bool>(out var done) && !done)
                throw new CliError($"Service Studio did not merge the texts into '{name}' ({Shorten(merged.ToJsonString())}).", 2);
            return edits.Select(e => $"{e.Kind} {e.Name}").ToList();
        }
        finally
        {
            try { Call("endOmlEditSession", new JsonObject { ["eSpaceName"] = name }); } catch (CliError) { }
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static void StartSession(string name, string command)
    {
        try { Call("startOmlEditSession", new JsonObject { ["eSpaceName"] = name }); }
        catch (CliError e) when (e.Message.Contains("already", StringComparison.OrdinalIgnoreCase))
        {
            // Never end a session another agent started: it would discard that agent's unmerged work.
            throw new CliError($"Another agent already has an edit session on '{name}', and Service Studio allows only one. " +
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
        if (applied["exceptionMessage"] is JsonValue ex && ex.TryGetValue<string>(out var message) && message.Length > 0)
            throw new CliError($"applyModelApiCode failed: {Shorten(message)}", 2);
        var saved = applied["mutatedOmlPath"]?.GetValue<string>();
        if (string.IsNullOrEmpty(saved) || !File.Exists(saved))
            throw new CliError($"applyModelApiCode returned no saved file (got: {Shorten(applied.ToJsonString())}).", 2);
        return saved;
    }

    static bool IsOpen(string name) =>
        (ListApps()["apps"] as JsonArray ?? new()).Any(a =>
            a?["name"]?.GetValue<string>() == name && a["isOpen"]?.GetValue<bool>() == true);

    static string? token;
    static string? serverLine;          // the first line of the server's instructions: "Service Studio <v>, MCP contract <N>." (none on contract 1)
    static HashSet<string>? toolNames;  // from tools/list, once per run

    static bool Has(string tool)
    {
        if (toolNames is null)
            try { toolNames = ((Rpc("tools/list", new JsonObject())["tools"] as JsonArray) ?? new()).Select(t => t?["name"]?.GetValue<string>()).OfType<string>().ToHashSet(); }
            catch (CliError) { toolNames = []; }   // no tool list: behave as the early builds (listApps)
        return toolNames.Contains(tool);
    }

    // The open modules as {"apps": [...]}. Service Studio 11.55.98.65437 and later replaced listApps with listOpenModules
    // (rows under "modules", one per open tab); the rows have the same fields, so the rest of oml reads them the same way.
    // Contract 1 builds can also list loaded references (isReference: true, isOpen: false): every reader here takes open
    // rows only, and StudioGuards.FindApp skips reference rows. Modules are still addressed by name: SameNameRefusal
    // refuses a name open in two tabs.
    static JsonObject ListApps()
    {
        var rows = Has("listOpenModules") ? Call("listOpenModules", input: null)["modules"] : Call("listApps", input: null)["apps"];
        return new JsonObject { ["apps"] = rows?.DeepClone() ?? new JsonArray() };
    }

    static void Connect()
    {
        if (token is not null) return;
        try
        {
            var init = Rpc("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "oml-cli", ["version"] = "1" },
            });
            serverLine = init["instructions"]?.GetValue<string>()?.Split('\n')[0].Trim() is { Length: > 0 } line && line.Contains("MCP contract") ? line : null;
        }
        catch (HttpRequestException e)
        {
            throw new CliError($"Service Studio's MCP server is not reachable at {Url} ({e.Message}). Open a module in Service Studio, " +
                               "then Edit > MCP Server > Start MCP server. For another port run: oml config set outsystems.mcpServer http://127.0.0.1:<port>/mcp", 2);
        }
        Notify("notifications/initialized");
        token = File.Exists(TokenFile) ? File.ReadAllText(TokenFile).Trim() : null;
        if (string.IsNullOrEmpty(token)) NewToken();
    }

    // Service Studio shows the user an approval dialog naming this client; the call returns once they answer.
    static void NewToken()
    {
        Console.Error.WriteLine("Approve 'oml-cli' in the Service Studio dialog...");
        var result = Rpc("tools/call", new JsonObject
        {
            ["name"] = "createSessionToken",
            ["arguments"] = new JsonObject { ["clientName"] = "oml-cli" },
        });
        if (result["isError"]?.GetValue<bool>() == true)
            throw new CliError("Service Studio did not approve oml-cli: " + Text(result), 2);
        token = Text(result).Trim();
        Directory.CreateDirectory(Path.GetDirectoryName(TokenFile)!);
        File.WriteAllText(TokenFile, token);
    }

    // Every tool but listApps and listOpenModules wraps its arguments in "input"; every tool takes the token.
    static JsonNode Call(string tool, JsonObject? input, bool retried = false)
    {
        var args = new JsonObject { ["sessionToken"] = token };
        if (input is not null) args["input"] = input;
        JsonNode result;
        try { result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args }); }
        catch (CliError e) when (!retried && e.Message.Contains("session token", StringComparison.OrdinalIgnoreCase))
        {
            NewToken(); // stale after a Service Studio restart or a revoke; ask once, never loop
            return Call(tool, input, retried: true);
        }
        if (result["isError"]?.GetValue<bool>() == true)
        {
            var message = Text(result);
            if (StudioToolErrors.Explain(tool, message, StudioSettings.Current) is { } explained) throw new CliError(explained, 2);
            throw new CliError($"{tool}: {Shorten(message)}" + (
                message.Contains("MODULE_AMBIGUOUS") ? " Close the other tabs of that module in Service Studio, then run again." :
                message.Contains("ENVIRONMENT_REQUIRED") ? " Pass --environment <host>, one of the environments the message names." : ""), 2);
        }
        if (result["structuredContent"] is { } structured) return structured;
        var text = Text(result);
        try { return JsonNode.Parse(text) ?? new JsonObject(); }
        catch (JsonException) { throw new CliError($"{tool} returned text instead of JSON: {Shorten(text)}", 2); }
    }

    // A read outside an edit session (runQuery, getValidationMessages). The first read after openModule or
    // endOmlEditSession writes a new snapshot of the module (<runId>-in.oml) and deletes the previous one, so reads fired
    // at that moment (parallel oml query --live) can fail with "OML not found: ...-in.oml" or "Could not find file
    // '...-in.oml'". Such a read passes when run again: try it once more after a short, random wait.
    static JsonNode LiveRead(string tool, JsonObject input)
    {
        try { return Call(tool, (JsonObject)input.DeepClone()); }
        catch (CliError e) when (StudioGuards.SnapshotRace(e.Message))
        {
            Thread.Sleep(500 + Random.Shared.Next(1000));
            return Call(tool, (JsonObject)input.DeepClone());
        }
    }

    static string Text(JsonNode result) =>
        string.Concat((result["content"] as JsonArray ?? new()).Select(c => c?["text"]?.GetValue<string>()));

    static JsonNode Rpc(string method, JsonObject parameters)
    {
        var tool = method == "tools/call" ? parameters["name"]?.GetValue<string>() : null;
        var response = Post(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++nextId, ["method"] = method, ["params"] = parameters }, tool ?? method, WaitFor(tool));
        if (response?["error"] is { } error)
        {
            var message = error["message"]?.ToString() ?? error.ToJsonString();
            if (tool is not null && StudioToolErrors.Explain(tool, message, StudioSettings.Current) is { } explained) throw new CliError(explained, 2);
            // -32601/-32602: unknown method or tool; it may have been renamed or removed in this release.
            var unknown = error["code"]?.ToString() is "-32601" or "-32602"
                          && !message.Contains("session token", StringComparison.OrdinalIgnoreCase);
            throw new CliError(tool is not null && unknown
                ? $"Service Studio does not accept the tool '{tool}' ({message}); it may have been renamed or removed in this release."
                : $"{tool ?? method}: {message}", 2);
        }
        return response?["result"] ?? throw new CliError($"{method}: empty response", 2);
    }

    static void Notify(string method) => Post(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, method, WaitFor(null));

    // How long oml waits for one call: Service Studio's own timeout for the tool (Settings.xml, else 120 s read / 300 s
    // write) plus a grace, so Service Studio's OML_TOOL_TIMEOUT answer arrives before oml gives up.
    static TimeSpan WaitFor(string? tool) =>
        tool == "createSessionToken" ? ApprovalWait : StudioSettings.Current.WaitFor(tool ?? "");

    // The endpoint wants both content types and answers JSON or SSE ("data: {...}" lines).
    static JsonNode? Post(JsonObject body, string what, TimeSpan wait)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var limit = callTimeout ?? wait;
        using var cts = new CancellationTokenSource(limit);
        HttpResponseMessage? response = null;
        string text;
        try
        {
            response = Http.Send(request, cts.Token);
            text = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            response?.Dispose();
            var own = callTimeout is null && what != "createSessionToken"
                ? $" (its own timeout of {StudioSettings.Current.TimeoutOf(what)} s plus {StudioSettings.GraceSeconds} s)" : "";
            throw new CliError($"Service Studio did not answer {what} within {(int)limit.TotalSeconds} s{own}. " +
                               "It may be stuck or waiting for you in a dialog. Answer any dialog in Service Studio, then run the same command again.", 2);
        }
        using var _ = response;
        var json = text.TrimStart().StartsWith('{') ? text
            : string.Join("", text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()));
        if (!response.IsSuccessStatusCode && !json.TrimStart().StartsWith('{'))
            throw new CliError($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} from {Url}: {Shorten(text)}", 2);
        return json.Length == 0 ? null : JsonNode.Parse(json);
    }
}
