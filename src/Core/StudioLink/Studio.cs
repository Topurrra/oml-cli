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
static partial class Studio
{
    // Live, not cached: a long-lived process (mcp, dashboard, warm worker) can switch project profile between commands.
    internal static string Url => Locations.StudioUrl;
    // The token is an authorization secret: keep it in the temp folder, never in a project.
    internal static string TokenFile => Locations.StudioTokenFile;
    // No client-wide timeout: every call waits as long as Service Studio's own timeout for its tool, plus a grace
    // (StudioSettings.WaitFor).
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static int nextId;
    static TimeSpan? callTimeout; // set around one best-effort call; null means the tool's own wait
    // createSessionToken waits for a person to answer Service Studio's approval dialog, which has no Studio timeout.
    static readonly TimeSpan ApprovalWait = TimeSpan.FromMinutes(5);

    // Said on stderr before oml waits for the approval, so a person (or an agent that tells them) knows what the wait is.
    internal static string ApprovalNeededLine(TimeSpan wait) =>
        $"Service Studio is showing an Approve dialog for 'oml-cli'. A person must click Approve in Service Studio; oml waits up to {(int)wait.TotalMinutes} minutes.";

    // The failure after a refused or timed-out approval: what to click, then the same command again.
    internal static string ApprovalFailure(string studioText) =>
        $"Service Studio did not approve oml-cli: {(studioText.Trim() is var t && (t.EndsWith('.') || t.Length == 0) ? t : t + ".")} Click Approve on the 'oml-cli' dialog in Service Studio, then run the same command again.";

    // "approved" when a session token is cached (Service Studio may still have dropped it after a restart: oml asks
    // again then), else "needed". Reads a file only, so it never opens a dialog.
    internal static string PublishApproval(bool tokenCached) => tokenCached ? "approved" : "needed";

    const string ManualPublish =
        "Publish it manually instead: open the module in Service Studio and use 1-Click Publish.";
    const string ManualRefresh =
        "Refresh them manually instead: in Service Studio open Manage Dependencies and use Refresh All.";

    public static object Status() =>
        Guard("Reading Service Studio's open modules", "Check Edit > MCP Server in Service Studio.", () =>
    {
        Connect();
        // Connect got a token (cached or just approved) and the list call below proves it: approved by now.
        var apps = ListApps()["apps"];
        var canOpen = Has("openModule");   // reads the tool list, which also gives the contract number
        var (contract, warning) = ContractInfo();
        if (warning is not null) Console.Error.WriteLine("warning: " + warning);
        return new { url = Url, server = serverLine, canOpen, apps, publishApproval = PublishApproval(true), mcpContract = contract, warning };
    });

    // The names of the modules open now; the batch publish checks them before it publishes anything.
    public static List<string> OpenModuleNames() =>
        Guard("Reading Service Studio's open modules", "Check Edit > MCP Server in Service Studio.", () =>
    {
        Connect();
        return (ListApps()["apps"] as JsonArray ?? new())
            .Where(a => a?["isOpen"]?.GetValue<bool>() == true).Select(a => a!["name"]!.GetValue<string>()).ToList();
    });

    // Quietly reads open module names only when a session token is already cached (never triggers an Approve dialog).
    internal static List<string>? TryOpenModulesQuiet()
    {
        if (!Locations.StudioTokenCached()) return null;
        try
        {
            Connect();
            return (ListApps()["apps"] as JsonArray ?? new())
                .Where(a => a?["isOpen"]?.GetValue<bool>() == true).Select(a => a!["name"]!.GetValue<string>()).ToList();
        }
        catch (Exception e) when (e is CliError or JsonException or InvalidOperationException
            or HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    // `oml query <Module> "<ModelQL>" --live`: the read-only runQuery tool on the open module. A refused query comes
    // back as {"error": {"message"}}, so oml query prints the tool's message with its hint; the answer as {"result":
    // ...}.
    public static JsonNode Query(string module, string query) =>
        Guard(
            "Querying the open module in Service Studio",
            "Run the query without --live on the module's .oml file.",
            () =>
    {
        Connect();
        if (!IsOpen(module)) throw new CliError($"Module '{module}' is not open in Service Studio.", 2);   // Guard adds: run the query without --live
        try
        {
            return (JsonNode)new JsonObject
            {
                ["result"] =
                    LiveRead("runQuery", new JsonObject { ["eSpaceName"] = module, ["query"] = query }).DeepClone()
            };
        }
        catch (StudioToolError e) when (e.Tool == "runQuery")
        {
            return new JsonObject { ["error"] = new JsonObject { ["message"] = e.Detail } };
        }
    });

    public static int Publish(string target, bool close = false)
    {
        var r = PublishOne(target, close);
        Cli.Emit(
            new
            {
                module = r.module,
                published = r.published,
                warning = r.warning,
                fileUpdated = r
                .fileUpdated,
                backup = r.backup,
                consumers = r.consumers,
                result = r.result,
                manualStep = r.published
                ? null : ManualPublish
            });
        return r.published ? 0 : 1;
    }

    // `oml studio close <Module>`: closes that module's tab, only when its label is certain and it has no unsaved
    // changes.
    public static int CloseModule(string module) => Guard("Closing the module in Service Studio", "", () =>   // every refusal below says what to do; no fixed step fits them all
    {
        Connect();
        if (StudioGuards.SameNameRefusal(ListApps(), module) is { } refusal) throw new CliError(refusal, 2);
        var open = OpenModuleNames();
        if (!open.Contains(module))
            throw new CliError(
                $"Module '{module}' is not open in Service Studio. "
                    + (open.Count == 0 ? "No module is open." : $"Open modules: {string.Join(", ", open)}."),
                2);
        StudioUi.Close(module, open, OpenModuleNames);
        Cli.Emit(
            new JsonObject
            {
                ["module"] = module,
                ["closed"] = true,
                ["stillOpen"] = JsonOutput.Keep(OpenModuleNames().Select(n => (JsonNode?)JsonValue.Create(n)))
            });
        return 0;
    });

    // `oml studio open <Module> [--environment <host>]`: searchApps finds the module on the environment Service Studio
    // is logged in to, openModule opens it in a new tab (Service Studio 11.55.99.65452 and later). Never closes
    // anything.
    public static int OpenFromServer(string module, string? environment) =>
        Guard("Opening the module in Service Studio",
        "Open it in Service Studio with Open from Environment.", () =>
    {
        Connect();
        if (!Has("openModule"))
        {
            string? build = null;
            try { build = Model.InstalledBuild(); } catch (Exception) { } // the model API throws odd exception types; message works without build
            throw new CliError(
                $"oml studio open needs Service Studio 11.55.99.65452 or later{(build is null ? "" : $"; this one is {build}")}: older builds have no openModule tool in their MCP server. " +
                               $"Ask the user to open {module} in Service Studio with Open from Environment (or to update Service Studio), then continue with oml pull {module}.", 2);
        }
        var search = new JsonObject { ["search"] = module };
        if (environment is not null) search["environment"] = environment;
        var found = Call("searchApps", search);
        var matches = (found["apps"] as JsonArray ?? new()).SelectMany(a => (a?["modules"] as JsonArray ?? new())
                .Select(m => (app: a!["name"]?.GetValue<string>() ?? "", m: m!)))
            .Where(x => string.Equals(x.m["name"]?.GetValue<string>(), module, StringComparison.OrdinalIgnoreCase))
                .ToList();
        var env = found["environment"]?.GetValue<string>();
        if (matches.Count == 0)
            throw new CliError(
                $"No module named '{module}' on {env ?? "the environment Service Studio is logged in to"}." +
                               (found["message"]?.GetValue<string>() is { Length: > 0 } hint ? " " + hint : ""), 2);
        if (matches.Count > 1)
            throw new CliError(
                $"Several modules named '{module}': {string.Join(", ", matches.Select(x => $"{x.m["name"]} ({x.app})"))}. Open the one you mean in Service Studio.",
                2);
        var (appName, row) = matches[0];
        var name = row["name"]!.GetValue<string>();
        if (row["isOpen"]?.GetValue<bool>() == true)
        {
            Cli.Emit(
                new
                {
                    module = name,
                    application = appName,
                    environment = env,
                    status = "alreadyOpen",
                    tabIds = row[
                    "tabIds"]
                });
            return 0;
        }
        var open = new JsonObject { ["moduleKey"] = row["key"]!.GetValue<string>() };
        if (environment is not null) open["environment"] = environment;
        JsonNode result = new JsonObject();
        for (var attempt = 0; attempt < 8; attempt++)   // each call waits up to 45 s while Service Studio downloads and loads it
        {
            result = Call("openModule", (JsonObject)open.DeepClone());
            if (result["status"]?.GetValue<string>() != "opening") break;
            TerminalProgress.Message(
                result["message"]?.GetValue<string>() ?? "Service Studio is still opening the module...");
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
            next = status == "opening"
                ? $"Service Studio is still opening it; if it shows a dialog, answer it there, then run oml studio open {name} again." : null,
        });
        return status is "opened" or "alreadyOpen" ? 0 : 1;
    });

    // One publish, without printing: `publish` prints it, and the batch publish (PublishBatch) collects it.
    public static PublishBatch.PublishResult PublishOne(string target, bool close = false)
    {
        PlatformGuard.RefuseTarget(target);   // before Service Studio is asked anything
        return PublishOneGuarded(target, close);
    }

    static PublishBatch.PublishResult PublishOneGuarded(string target, bool close) =>
        Guard("Publishing through Service Studio", ManualPublish, () =>
    {
        string name, how; List<string> pushed;
        var inputDigest = target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)
            ? PublishedFile.Digest(target) : null;
        (name, how, pushed) = OpenModule(target, close: close);
        JsonNode? apps = null;
        try { apps = ListApps(); } catch (CliError) { } // only for the warning: a failed lookup never blocks a publish
        var warnings = new List<string>();
        // Read before the publish, said after it only when the publish did not succeed (StudioGuards.VersionZeroAfter).
        var zero = StudioGuards.PublishWarning(name, StudioGuards.FindApp(apps, name));
        var result = Call("omlPublish", new JsonObject { ["eSpaceName"] = name });
        // A file Service Studio has just opened can still be loading: its first publish answers "busy". Wait and try
        // again.
        for (var waited =
            0; how == "opened" && waited < 120 && !Flag(result, "published", "omlPublish") && Busy(result); waited += 5)
        {
            Thread.Sleep(5000);
            result = Call("omlPublish", new JsonObject { ["eSpaceName"] = name });
        }
        // Without the user's permission for automatic merge and publish, omlPublish answers at once with status
        // "blocked".
        var blocked = StudioGuards.Blocked(result);
        if (blocked)
            warnings.Add(
                $"Service Studio blocked the publish of '{name}': oml-cli has no permission to merge and publish. Do not run the publish again until that is changed. " +
                         "In Service Studio open the AI agent configuration dialog (MCP Configuration) and tick the option \"allow automatic merge and publish\" (only the user can; it is the publish approval). " +
                         $"Then run: oml publish {target}. Or publish '{name}' in Service Studio yourself.");
        if (how == "pushed")
            warnings.Add(pushed.Count == 0
                ? $"'{name}' was open in Service Studio and already matched this file; the open copy was published."
                : $"'{name}' was open in Service Studio, so these texts were set in the open copy from the file, then it was published: {string.Join(", ", pushed)}.");
        if (StudioPush.UploadSkipped(result))
            warnings.Add(
                "Service Studio skipped the upload: the server already has this version, so nothing new was deployed." +
                         (how == "module"
                             ? " If you installed a newer file, publish the file instead: oml publish <file.oml>."
                             : ""));
        var published = Flag(result, "published", "omlPublish");
        var concurrent = StudioGuards.ConcurrentPublication(result);
        if (concurrent)
            warnings.Add(
                $"Service Studio answered 'concurrent publication': this file is not based on the version on the server (a file from a package is version 0 to Service Studio). " +
                         $"Close the open '{name}' tab without saving and open it from the server: oml studio open {name} --environment <server host> (Service Studio 11.55.99.65452 and later; ask the user first), or the user uses Open from Environment. Then oml pull {name} --out <file.oml>, apply the spec to that file and publish it. " +
                         StudioGuards.ConcurrentAfterPublish(name));
        // First only when it may be the cause: after 'concurrent publication' or a blocked publish, that warning leads.
        if (StudioGuards.VersionZeroAfter(name, zero, published, concurrent) is { } zeroAfter)
            if (concurrent || blocked) warnings.Add(zeroAfter); else warnings.Insert(0, zeroAfter);
        // The server has a new version: what oml studio keeps of the environment is stale (StudioPublishRecord).
        if (published) StudioPublishRecord.Note(name, DateTime.UtcNow);
        // The server now has the open copy: the file becomes that copy, so the next cycle starts from the server's
        // version.
        string? fileUpdated = null, backup = null;
        string? writtenDigest = null;
        if (published && how == "pushed")
            try { (fileUpdated, backup, writtenDigest) = WriteBack(Path.GetFullPath(target), name); }
            catch (CliError e)
            {
                warnings.Add(
                    $"The published version was not written back to the file ({e.Message}). Before the next change, get it with: oml pull {name} --out <new.oml>.");
            }
        if (published && !StudioPush.UploadSkipped(result) && how is "opened" or "pushed")
            PublishedFile.Note(target, name, how == "opened" ? inputDigest : writtenDigest);
        var consumers = published ? Consumers(name, target, result, pushed, how) : [];
        if (consumers.Count > 0)
            warnings.Add(
                $"Theme and script changes reach a consumer only when it is republished. Republish: {string.Join(", ", consumers.Select(c => c.module))}.");
        var warning = warnings.Count == 0 ? null : string.Join(" ", warnings);
        return new PublishBatch.PublishResult(
            name, published, warning, result, fileUpdated, backup, consumers.Count == 0 ? null : consumers);
    });

    // A copy of the module as it is open now (just published), over the file, with a backup. Service Studio can be busy
    // right after a publish.
    static (string file, string backup, string? digest) WriteBack(string path, string name)
    {
        for (var attempt = 1; ; attempt++)
        {
            var temp =
                Path.Combine(Path.GetTempPath(), "oml-cli", "writeback-" + Guid.NewGuid().ToString("N") + ".oml");
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            try
            {
                StartSession(name, "oml publish");
                try { File.Copy(SessionSave(name, "eSpace => { }"), temp); }
                finally { Call("endOmlEditSession", new JsonObject { ["eSpaceName"] = name }); }
                // Never over a file that holds more than the open copy (a changed file is not lost to the write-back).
                string? refusal;
                using (var copy = Model.Load(temp))
                using (var file = Model.Load(path)) refusal = StudioPush.WriteBackRefusal(name, copy, file);
                if (refusal is not null) throw new CliError(refusal, 2);
                var digest = PublishedFile.Digest(temp);
                return (path, StudioPush.ReplaceWithBackup(path, temp), digest);
            }
            catch (CliError e) when (attempt < 4 && e.Kind == CliErrorKind.StudioBusy)
            {
                Thread.Sleep(5000);
            }
            finally { File.Delete(temp); }
        }
    }

    // The consumers to republish: those the publish result names, and, after a theme or script push, the modules next
    // to the file that reference this one.
    static List<PublishBatch.Consumer> Consumers(
        string name, string target, JsonNode result, List<string> pushed, string how)
    {
        var named = StudioGuards.OutdatedConsumers(result, name);
        var textChange =
            how == "pushed"
            && pushed.Any(
                p =>
                    p.StartsWith("theme ", StringComparison.Ordinal)
                    || p.StartsWith("script ", StringComparison.Ordinal));
        if (textChange && target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            named = named.Union(StudioPush.ConsumersInFolder(Path.GetFullPath(target), name)).ToList();
        if (named.Count == 0) return [];
        List<string> open = [];
        try { open = OpenModuleNames(); } catch (CliError) { } // only for the "next" text
        return named.OrderBy(n => n, StringComparer.Ordinal).Select(n => new PublishBatch.Consumer(n, open.Contains(n),
            open.Contains(n) ? $"oml publish {n}" : $"open {n} in Service Studio, then oml publish {n}")).ToList();
    }

    static bool Busy(JsonNode result) => result.ToJsonString().Contains("busy", StringComparison.OrdinalIgnoreCase);

    public static int References(string target, string[]? producers = null)
    {
        PlatformGuard.RefuseTarget(target);   // before Service Studio is asked anything
        return ReferencesGuarded(target, producers);
    }

    internal static (string Tool, JsonObject Input) RefreshRequest(string name, bool modern, string[]? producers)
    {
        var input = new JsonObject { ["eSpaceName"] = name };
        if (producers is not null)
        {
            if (!modern || producers.Length == 0 || producers.Any(string.IsNullOrWhiteSpace))
                throw new CliError("A targeted refresh needs producer names and Studio's refreshReferences tool.", 2);
            input["producers"] = new JsonArray(producers.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
        }
        return (modern ? "refreshReferences" : "omlRefreshReferences", input);
    }

    const string ManualSelective = "Refresh only the requested producers in Manage Dependencies.";

    static int ReferencesGuarded(string target, string[]? producers) =>
        Guard("Refreshing references through Service Studio", producers is null ? ManualRefresh : ManualSelective, () =>
    {
        var name = OpenModule(target, push: false).name;
        var modern = Has("refreshReferences");
        if (producers is not null && !supportsProducers)
            throw new CliError("This Studio server does not advertise a producer filter. Nothing was refreshed.", 2);
        var (tool, input) = RefreshRequest(name, modern, producers);
        var result = Call(tool, input);
        var (refreshed, problem) = StudioGuards.RefreshOutcome(result);
        var manual = producers is null ? ManualRefresh : ManualSelective;
        if (!refreshed)
        {
            Cli.Emit(new { module = name, refreshed = false, message = problem, result, manualStep = manual });
            return 1;
        }
        var hasErrors = Flag(result, "hasErrors", tool);
        var incomplete = hasErrors || result["unmatchedProducers"] is JsonArray { Count: > 0 };
        Cli.Emit(new
        {
            module = name,
            refreshed = true,
            result,
            manualStep = incomplete ? manual : null,
            next = incomplete ? manual : ProfileSteps.Publish(name) is { } publish
                ? "The refreshed module is open in Service Studio. " + publish
                : "The refreshed module is open in Service Studio; save or publish it there.",
        });
        return incomplete ? 1 : 0;
    });

    const string ManualPull = "Save it manually instead: in Service Studio, save the module as an .oml file.";

    // Service Studio 11.55.93+ edit sessions: check out a working copy, save it with an empty change, copy the
    // saved file, then end the session. Nothing is merged, so the live module never changes.
    public static int Pull(string? module, string? output)
    {
        // A wrong output path is the user's to fix, not a Service Studio failure: check it before connecting.
        if (output is not null && File.Exists(Path.GetFullPath(output)))
            throw new CliError(
                $"Output already exists: {Path.GetFullPath(output)}. Use a new output path, or delete that file first.",
                2);
        return Guard("Pulling the open module from Service Studio", ManualPull, () => PullOpen(module, output));
    }

    static int PullOpen(string? module, string? output)
    {
        Connect();
        var open = (ListApps()["apps"] as JsonArray ?? new())
            .Where(a => a?["isOpen"]?.GetValue<bool>() == true).Select(a => a!["name"]!.GetValue<string>()).ToList();
        var name = module ?? (open.Count == 1 ? open[0]
            : throw new CliError(open.Count == 0 ? "No module is open in Service Studio. Open the module first."
                : $"Several modules are open ({string.Join(", ", open)}). Name the one to pull: oml pull <Module>.",
                    2));
        if (!open.Contains(name))
            throw new CliError($"Module '{name}' is not open in Service Studio. Open it first.", 2);
        var path = Path.GetFullPath(output ?? name + ".oml");
        if (File.Exists(path))
            throw new CliError($"Output already exists: {path}. Use a new output path, or delete that file first.", 2);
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
                    var studio =
                        StudioCompare.ParseErrors(
                            LiveRead(
                                "getValidationMessages",
                                new JsonObject { ["eSpaceName"] = name, ["filter"] = new JsonArray("error") }));
                    studioCount = studio.Count;
                    flags =
                        StudioCompare.InStudio(
                            errors.Select(e => new StudioCompare.Message(e.Id, e.Message)).ToList(), studio);
                    found = flags.Count(f => f);
                }
                catch (Exception e) { failure = e.Message; }   // best effort, and Studio calls throw odd types: the failure is reported in the result
                finally { callTimeout = null; }
                var byMessage =
                    flags is null ? null
                    : errors.Zip(flags)
                        .ToDictionary(p => (object)p.First, p => p.Second, ReferenceEqualityComparer.Instance);
                grouped = Model.Grouped(errors, byMessage is null ? null : e => byMessage[e], pulled);
            }
        }
        const string note =
            "Taken from the module as it is open in Service Studio now. The open module was not changed.";
        if (errors.Length == 0)
        {
            Cli.Emit(new { module = pulled, file = path, bytes = new FileInfo(path).Length, note });
            return 0;
        }
        // Service Studio's MCP has no plain save (Ctrl+S): pull saves an edit-session copy with an empty change, and
        // that copy can show errors the open module does not have. The comparison above tells which ones.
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
        const string beta =
            "This uses Service Studio's built-in MCP server, whose write tools are a Beta feature and may change between Service Studio releases.";
        TerminalProgress.Message(what + "...");
        try { return run(); }
        catch (CliError e) when (e.ExitCode == 2)
        {
            // A message that already says what the person does (it names Open from Environment, or ends with how the
            // person allows a launch) needs no second hint.
            throw new CliError(
                $"{what} failed: {e.Message}"
                    + (manualStep.Length == 0 || e.Message.Contains(manualStep, StringComparison.Ordinal)
                    || e.Message.Contains("Open from Environment", StringComparison.Ordinal)
                    || e.Message.EndsWith(StudioLaunch.PermitHint, StringComparison.Ordinal) ? "" : " " + manualStep),
                2);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException
            or KeyNotFoundException
                                       or HttpRequestException or TaskCanceledException)
        {
            throw new CliError(
                $"{what} failed: unexpected reply from Service Studio ({e.GetType().Name}: {e.Message}). {beta} {manualStep}",
                2);
        }
    }

    static bool Flag(JsonNode result, string field, string tool) =>
        result[field] is JsonValue v && v.TryGetValue<bool>(out var flag) ? flag
            : throw new CliError($"{tool} returned no '{field}' field (got: {result.ToJsonString()}); " +
                                 "Service Studio's MCP tool may have changed in this release.", 2);

    // A module name must already be open ("module"). A file is opened in Service Studio first ("opened"). When a module
    // with the file's name is already open, publishing would act on that copy: if the file differs from it only in
    // theme style sheets and scripts, those texts are set in the open copy ("pushed", StudioPush); otherwise this
    // refuses.
}
