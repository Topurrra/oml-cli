using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Afk;
using OmlCli.Evolve;
using OmlCli.Map;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.Upskill;

namespace OmlCli;

// `oml dashboard`: a local web page for developers who prefer not to use a terminal. It runs the same commands as the
// CLI (DashboardApi.cs) and shows their results. The page itself is plain HTML, CSS and JavaScript embedded from
// Dashboard/web.
//
// Security: the listener binds 127.0.0.1 only. A random key is in the URL the browser opens, and every API call must
// send it in the X-Oml-Key header. The Host header must be 127.0.0.1:<port> or localhost:<port> (DNS rebinding), a
// cross-origin Origin is refused, and there are no CORS headers. The API has no endpoint that installs, publishes,
// refreshes references or approves.
static partial class Dashboard
{
    const string Usage = "oml dashboard [--port N] [--no-open] [--module <file.oml>]";
    const long MaxBody = 200L * 1024 * 1024; // per request, uploads included
    static string key = "";
    static int port;
    // A person started this dashboard at their terminal (ProjectConfig.PersonAtTerminal): only then may its Settings
    // page turn a commands.* setting back on (PersonConfig). A dashboard an agent started reads its key from the
    // output.
    static bool startedByPerson;
    static readonly ManualResetEventSlim Stopping = new();

    public static int Run(string[] args)
    {
        int? requested = null;
        var open = true;
        string? module = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--no-open") open = false;
            else if (args[i] == "--module" && i + 1 < args.Length && module is null)
            {
                module = Path.GetFullPath(args[++i]);
                if (!File.Exists(module)
                    || !Path.GetExtension(module).Equals(".oml", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"--module needs an existing .oml file: {module}");
                    return 2;
                }
            }
            else if (args[i] == "--dif" && i + 1 < args.Length && difFile is null)
            {
                difFile = Path.GetFullPath(args[++i]);
                if (DifProblem(difFile) is { } problem) { Console.Error.WriteLine(problem); return 2; }
            }
            else if (args[i] == "--download-seconds" && i + 1 < args.Length
                && int.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out var life)
                && life is >= 1 and <= 600) DownloadLife = TimeSpan.FromSeconds(life);
            else if (args[i] == "--port" && i + 1 < args.Length
                && int.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out var p)
                && p is >= 1024 and <= 65535) requested = p;
            else { Console.Error.WriteLine($"Usage: {Usage} (port 1024-65535)"); return 2; }
        }

        key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        startedByPerson = ProjectConfig.PersonAtTerminal();
        HttpListener listener;
        try { listener = Listen(requested); }
        catch (HttpListenerException e)
        {
            Console.Error.WriteLine(
                $"Cannot listen on 127.0.0.1:{requested}: {e.Message}. Use another --port, or leave it out for a free one.");
            return 2;
        }
        new Thread(Worker) { IsBackground = true, Name = "oml-dashboard-commands" }.Start();
        _ = Serve(listener);

        var url = $"http://127.0.0.1:{port}/?key={key}";
        // The page opens a module on Check a module from #/check?module=<path> (see route() in web/core/router.js).
        if (module is not null) url += "#/check?module=" + Uri.EscapeDataString(module);
        else if (difFile is not null) url += "#/dif";
        TerminalOutput.PrintObject(new { url, workFolder = WorkRoot, dif = difFile });
        Console.WriteLine($"oml dashboard is running at {url}");
        Console.WriteLine("Keep this window open while you use it. Press Ctrl+C to stop.");
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stopping.Set(); };
        if (open)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            { Console.WriteLine("Could not open the browser. Open the address above yourself."); }
        }
        Stopping.Wait();
        listener.Stop();
        listener.Close();
        Console.WriteLine("oml dashboard stopped.");
        return 0;
    }

    // A free port is found by letting the system pick one, then giving it to HttpListener (http.sys); another program
    // can take it in between, so try a few times.
    static HttpListener Listen(int? requested)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (requested is { } fixedPort) port = fixedPort;
            else
            {
                var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/"); // an IP literal: http.sys binds this address only, never the LAN
            try { listener.Start(); return listener; }
            catch (HttpListenerException) when (requested is null && attempt < 10) { listener.Close(); }
        }
    }

    static async Task Serve(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException
                or InvalidOperationException)
            {
                if (!listener.IsListening) return;
                continue;
            }
            _ = Task.Run(() => Handle(context));
        }
    }

    static async Task Handle(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        try
        {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Cache-Control"] = "no-store";
            if (!HostAllowed(request) || !OriginAllowed(request) || request.HttpMethod is not ("GET" or "POST"))
            {
                await Text(response, 403, "Forbidden.");
                return;
            }
            var path = request.Url!.AbsolutePath;
            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                if (!KeyMatches(request.Headers["X-Oml-Key"]))
                {
                    await Json(
                        response,
                        403,
                        new JsonObject
                        {
                            ["error"] = "Missing or wrong dashboard key. Open the address that oml dashboard printed."
                        });
                    return;
                }
                var reply = await Api(request, path[5..]);
                await Json(response, reply.Status, reply.Body);
                return;
            }
            if (path.StartsWith("/view/", StringComparison.Ordinal) && request.HttpMethod == "GET")
            {
                await View(response, path[6..]);
                return;
            }
            if (path.StartsWith("/download/", StringComparison.Ordinal) && request.HttpMethod == "GET")
            {
                // A plain link cannot send a header, so the key comes in the query, as for the page itself.
                if (!KeyMatches(request.QueryString["key"]))
                {
                    await Text(response, 403, "Missing or wrong dashboard key.");
                    return;
                }
                await SendDownload(response, path[10..]);
                return;
            }
            if (path == "/dif-media" && request.HttpMethod == "GET")
            {
                // An <img> or <video> cannot send a header either: the key comes in the query (see DashboardDif.cs).
                if (!KeyMatches(request.QueryString["key"]))
                {
                    await Text(response, 403, "Missing or wrong dashboard key.");
                    return;
                }
                await SendDifMedia(
                    response, request.QueryString["md"], request.QueryString["path"], request.Headers["Range"]);
                return;
            }
            if (path == "/" && request.HttpMethod == "GET")
            {
                if (!KeyMatches(request.QueryString["key"]))
                {
                    await Text(
                        response,
                        403,
                        "This dashboard needs its key. Open the full address that oml dashboard printed in its window.");
                    return;
                }
                await Asset(response, "index.html");
                return;
            }
            if (request.HttpMethod == "GET" && path.Length > 1)
            {
                // Web assets live at the root or one folder level (core/, pages/, data/): see web/README.md.
                // The raw URL is used so that "..", backslashes and deeper paths are refused before any normalization.
                var raw = request.RawUrl ?? path;
                var q = raw.IndexOf('?');
                if (q >= 0) raw = raw[..q];
                if (raw.Length > 1 && AssetPath(raw[1..]) is { } rel)
                {
                    await Asset(response, rel);
                    return;
                }
            }
            await Text(response, 404, "Not found.");
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { } // the browser went away; nothing to answer
        catch (Exception e)
        {
            try
            {
                await Json(
                    response,
                    500,
                    new JsonObject { ["error"] = "The dashboard hit an unexpected problem: " + e.Message });
            }
            catch (Exception again) when (again is HttpListenerException or IOException or ObjectDisposedException
                or InvalidOperationException) { }   // the browser went away before the error answer
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception e) when (e is HttpListenerException
                or ObjectDisposedException) { }   // already closed or the client is gone
        }
    }

    // DNS rebinding: a page on another name that resolves to 127.0.0.1 still sends its own name in Host.
    static bool HostAllowed(HttpListenerRequest request) =>
        request.Headers["Host"] is { } host && (host == $"127.0.0.1:{port}" || host == $"localhost:{port}");

    static bool OriginAllowed(HttpListenerRequest request) =>
        request.Headers["Origin"] is not { } origin || origin == $"http://127.0.0.1:{port}"
            || origin == $"http://localhost:{port}";

    static bool KeyMatches(string? given) =>
        given is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key));

    static async Task Text(HttpListenerResponse response, int status, string text)
    {
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(text);
        await response.OutputStream.WriteAsync(bytes);
    }

    static async Task Json(HttpListenerResponse response, int status, JsonNode body)
    {
        var text = body.ToJsonString(JsonOutput.Relaxed);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
    }

    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".md"] = "text/markdown; charset=utf-8",
    };

    // A web asset path: one optional folder level, then a file. Folder names are [a-z0-9-], file names
    // [a-z0-9-.]; "..", backslashes, empty parts and deeper paths are refused (404). Returns the resource part
    // after "OmlCli.web." (folder separators become dots, matching the embedded resource names).
    static string? AssetPath(string rel)
    {
        if (rel.Length == 0 || rel.Contains('\\') || rel.Contains("..")) return null;
        var parts = rel.Split('/');
        if (parts.Length is < 1 or > 2) return null;
        foreach (var p in parts) if (p.Length == 0) return null;
        if (parts.Length == 2 && !System.Text.RegularExpressions.Regex.IsMatch(parts[0], "^[a-z0-9-]+$")) return null;
        if (!System.Text.RegularExpressions.Regex.IsMatch(parts[^1], "^[a-z0-9-.]+$")) return null;
        return string.Join('.', parts);
    }

    // The page and its files. A strict policy: scripts and styles from this server only, no inline script, nothing
    // remote.
#if DEBUG
    // A Debug build serves the page files from src/Dashboard/web when that folder is there, so a change to a page
    // shows on reload without a rebuild. Release builds always serve the embedded copy.
    static readonly string? WebFolder = Directory.Exists(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Dashboard", "web")))
        ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Dashboard", "web")) : null;

    static Stream? DiskAsset(string name)
    {
        if (WebFolder is null) return null;
        var parts = name.Split('.');
        var rel = parts.Length > 2 && parts[0] is "core" or "pages" or "data" ? Path.Combine(parts[0], string.Join('.', parts[1..])) : name;
        var file = Path.Combine(WebFolder, rel);
        return File.Exists(file) ? File.OpenRead(file) : null;
    }
#else
    static Stream? DiskAsset(string name) => null;
#endif

    static async Task Asset(HttpListenerResponse response, string name)
    {
        using var stream =
            DiskAsset(name) ?? typeof(Dashboard).Assembly.GetManifestResourceStream("OmlCli.web." + name);
        if (stream is null || !Types.TryGetValue(Path.GetExtension(name), out var type))
        {
            await Text(response, 404, "Not found.");
            return;
        }
        response.ContentType = type;
        // Always ask again: after an oml update the browser must not keep running the old page files.
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; media-src 'self'; " +
            "connect-src 'self'; frame-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        response.Headers["X-Frame-Options"] = "DENY";
        await stream.CopyToAsync(response.OutputStream);
    }

    // Generated HTML (architecture pages) is shown in a sandboxed frame from a short-lived, unguessable address.
    // The sandbox gives it no origin, so its scripts cannot call the API even though they run.
    static readonly ConcurrentDictionary<string, (string html, DateTime until)> Views = new();

    internal static string AddView(string html)
    {
        foreach (var old in Views.Where(v => v.Value.until < DateTime.UtcNow).Select(v => v.Key).ToArray())
            Views.TryRemove(old, out _);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Views[id] = (html, DateTime.UtcNow.AddMinutes(30));
        return id;
    }

    static async Task View(HttpListenerResponse response, string id)
    {
        if (!Views.TryGetValue(id, out var view) || view.until < DateTime.UtcNow)
        {
            await Text(response, 404, "This page has expired. Open it again.");
            return;
        }
        response.ContentType = "text/html; charset=utf-8";
        response.Headers["Content-Security-Policy"] =
            "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
            "img-src data: blob: https:; font-src data:; frame-ancestors 'self'";
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(view.html));
    }

    // Large results (zips, .oap files, reports) are fetched from /download/<id>?key=<key> instead of travelling as
    // base64 in the JSON answer. An id is random, works for 10 minutes, and needs the dashboard key.
    // The hidden option --download-seconds N (1-600) is for tests only: a short life to check that an id expires.
    internal static TimeSpan DownloadLife = TimeSpan.FromMinutes(10);
    // Only a file path is kept, never the bytes: a result is written to the work folder first.
    static readonly ConcurrentDictionary<string, (string name, string type, string file, DateTime until)> Downloads =
        new();

    internal static string AddDownload(string name, string type, string file)
    {
        SweepDownloads();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Downloads[id] = (name, type, file, DateTime.UtcNow + DownloadLife);
        return id;
    }

    static void SweepDownloads()
    {
        foreach (var old in Downloads.Where(d => d.Value.until < DateTime.UtcNow).Select(d => d.Key).ToArray())
            Downloads.TryRemove(old, out _);
    }

    static async Task SendDownload(HttpListenerResponse response, string id)
    {
        SweepDownloads();
        if (!Downloads.TryGetValue(id, out var d) || d.until < DateTime.UtcNow)
        {
            await Text(response, 404, "This download has expired. Run the action again.");
            return;
        }
        if (!File.Exists(d.file)) { await Text(response, 404, "The file is gone: " + d.file); return; }
        // A downloaded HTML report opened from here must not run as this origin.
        response.Headers["Content-Security-Policy"] = "sandbox";
        response.ContentType = d.type;
        var safe = new string(d.name.Select(c => c < 32 || c > 126 || c is '"' or '\\' or ';' ? '_' : c).ToArray());
        response.Headers["Content-Disposition"] =
            $"attachment; filename=\"{safe}\"; filename*=UTF-8''{Uri.EscapeDataString(d.name)}";
        await using var stream = new FileStream(d.file, FileMode.Open, FileAccess.Read, FileShare.Read);
        await stream.CopyToAsync(response.OutputStream);
    }

    // Every command runs on this one thread, one at a time: they share Console.Out, and Service Studio's model is not
    // meant for parallel use. Long commands make the next ones wait; the page shows them as running.
    static readonly BlockingCollection<Action> Queue = new();
    static ICoreEntry? core;   // once a command has gone to Core

    static void Worker()
    {
        foreach (var work in Queue.GetConsumingEnumerable()) work();
    }

    internal sealed record Result(int Code, JsonNode? Output, string Stderr, string Cli);

    static readonly string[] LauncherCommands =
        [
            "doctor",
            "spec",
            "doc",
            "explain-warning",
            "font",
            "log",
            "learn",
            "upskill",
            "afk",
            "config",
            "map",
            "watch",
            "memory"];

    // The only way the dashboard runs oml. The arguments are built by DashboardApi.cs, never taken from the page as
    // they are.
    internal static Task<Result> Oml(params string[] args)
    {
        var done = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            // Temporary upload and output folders mean nothing to a person: only their last part is shown.
            var temp = Path.GetTempPath();
            running =
                Tuple.Create(
                    CliText(
                        args.Select(
                            a => a.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(a) : a)),
                    DateTime.UtcNow);
            try { done.SetResult(Execute(args)); }
            catch (Exception thrown)
            {
                // The launcher's rule (Program.Guard): 2 for a path problem (CliUsage.PathProblem) or a system module
                // Service Studio refuses, each with its next step; anything else is an oml bug, 4 (CrashGuard.ExitCode)
                // with the bug hint.
                var e = thrown;
                while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
                var system = Program.IsSystemModuleRefusal(e) || Program.IsProtectedModuleRefusal(e);
                var path = !system && CliUsage.PathProblem(e);
                var failure = new JsonObject
                {
                    ["error"] = system || path ? e.Message : $"{e.GetType().Name}: {e.Message}",
                    ["hint"] =
                        system ? Program.RefusalHint(e) : path
                        ? "Check the path and the arguments of the command (oml <command> --help)."
                        : "This is a bug in oml. Report the command and this message.",
                };
                done.SetResult(new Result(system || path ? 2 : CrashGuard.ExitCode, failure, "", CliText(args)));
            }
            finally { running = null; }
        });
        return done.Task;
    }

    // What the worker runs now, so a page that waits can say what it waits for.
    static volatile Tuple<string, DateTime>? running;

    static Reply QueueState()
    {
        var r = running;
        return new(200, new JsonObject
        {
            ["running"] = r?.Item1,
            ["seconds"] = r is null ? 0 : (int)(DateTime.UtcNow - r.Item2).TotalSeconds,
            ["waiting"] = Queue.Count,
        });
    }

    // Also `oml menu explorer run`, which runs one command the same way outside the dashboard.
    internal static Result Execute(string[] args)
    {
        args = CliUsage.Normalize(args);
        string stdout, stderr;
        int code;
        // After a self-test past its limit (Core), every command is refused with its message; see
        // Cli.SelfTestAbandoned.
        if (core?.SelfTestAbandoned is { } stopped)
            return new Result(2, new JsonObject { ["error"] = stopped }, "", CliText(args));
        // oml studio's reads (applications, api, changes) and status (the Home page's canary check) run in the
        // launcher, as on the command line (CommandTable: StudioBridge); bare oml studio and its other forms go to
        // Core.
        var studioRead = args[0] == "studio" && args.Length > 1 && args[1] is "apps" or "api" or "changes" or "status";
        if (LauncherCommands.Contains(args[0]) || studioRead)
        {
            var (previousOut, previousError) = (Console.Out, Console.Error);
            var (output, error) = (new StringWriter(), new StringWriter());
            Console.SetOut(output);
            Console.SetError(error);
            var previousRun = TerminalOutput.InRun;
            TerminalOutput.InRun = true; // captured launcher output is machine JSON, never the human view
            try
            {
                JsonOutput.Pretty = false;
                var rest = args[1..];
                code = args[0] switch
                {
                    "doctor" => Doctor.Run(rest),
                    "spec" => SpecCommand.Run(rest),
                    "doc" => DocCommand.Run(rest),
                    "explain-warning" => DocCommand.Warn(rest),
                    "font" => FontAssets.Run(rest),
                    "learn" when EvolveCommand.ReadSubcommands.Contains(args[1]) => EvolveCommand.Run(rest),
                    "learn" => Refuse("The dashboard only reads: run oml learn accept, reject and undo yourself."),
                    "upskill" => UpskillCommand.Run(rest),
                    "afk" when AfkCommand.ReadSubcommands.Contains(args[1]) => AfkCommand.Run(rest),
                    "afk" => Refuse(
                        "The dashboard only reads: run oml afk plan, idea, verify and report yourself, at the end of a session."),
                    "config" => ProjectConfig.Run(rest),
                    // The map's queries only read the stored map; the Impact page builds one in a child oml
                    // (DashboardAgents.cs).
                    "map" when rest.Length > 0
                        && rest[0] == "build" => Refuse("The dashboard builds the map from the Impact page only."),
                    "map" => MapCommand.Run(rest),
                    // The memory page lists the store itself (DashboardAgents.cs); only add and retract come here, on a
                    // person's edit.
                    "memory" when rest.Length > 0 && rest[0] is "add" or "retract" => MemoryCommand.Run(rest),
                    "memory" => Refuse(
                        "The dashboard edits memory only by adding a record that supersedes one, or by retracting one."),
                    "studio" => StudioBridge.Run(rest),
                    "watch" => RunWatch(rest),
                    _ => UsageLog.Summary(rest),
                };
            }
            finally
            {
                TerminalOutput.InRun = previousRun;
                Console.SetOut(previousOut);
                Console.SetError(previousError);
            }
            (stdout, stderr) = (output.ToString(), error.ToString());
        }
        else
        {
            var ss = Locations.ServiceStudio;
            if (Program.CoreProblem(ss) is { } problem)
                return new Result(2, new JsonObject { ["error"] = problem }, "", CliText(args));
            core ??= Program.LoadCore(ss);
            (code, stdout, stderr) = core.Capture(ss, args);
        }
        JsonNode? parsed;
        var text = stdout.Trim();
        try { parsed = text.Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { parsed = JsonValue.Create(text); }
        return new Result(code, parsed, stderr.Trim(), CliText(args));
    }

    // oml watch reviews and checks through Core: here that is the dashboard's own Core (CoreRun).
    static int RunWatch(string[] args)
    {
        StudioBridge.CoreRunner = CoreRun;
        try { return StudioBridge.Watch(args); }
        finally { StudioBridge.CoreRunner = Program.RunCore; }
    }

    static int Refuse(string error)
    {
        TerminalOutput.PrintObject(new { error });
        return 2;
    }

    // One Core command from a launcher command (oml watch's reviews and checks): its output goes to the launcher's
    // captured Console.
    static int CoreRun(string[] args)
    {
        var ss = Locations.ServiceStudio;
        if (Program.CoreProblem(ss) is { } problem) { Console.Error.WriteLine(problem); return 2; }
        core ??= Program.LoadCore(ss);
        var (code, stdout, stderr) = core.Capture(ss, args);
        Console.Out.Write(stdout);
        Console.Error.Write(stderr);
        return code;
    }

    // The same command as a person would type it, so the page can teach the CLI.
    internal static string CliText(IEnumerable<string> args) =>
        "oml " + string.Join(
            " ",
            args.Select(
                a =>
                    a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>')
                    ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));

    // Outputs that a person keeps (pulled modules, OpenAPI files, architecture pages): one new folder per action, so
    // nothing is ever overwritten.
    internal static string WorkRoot => Locations.DashboardWork;

    internal static string NewWorkFolder(string kind)
    {
        var folder =
            Path.Combine(
                WorkRoot,
                kind,
                DateTime.Now.ToString(
                    "yyyyMMdd-HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(
                        RandomNumberGenerator.GetBytes(2)).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal static void RequestStop() => Stopping.Set();
}
