using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Studio;

// The person's permit for their own agent (`oml studio permit --until <time> --environment <host>`): until a set time,
// at most PermitMaximum ahead, an agent's `oml studio start` and its opening of a .oml file (publish, batch publish,
// references: everything that goes through StudioLaunch) satisfy rule 1 (a person is present) when the target
// environment is the one the permit names. Rules 2 and 3 (one launch at a time, 3 new Service Studio starts in 10
// minutes) apply unchanged.
//  - Only a person creates, extends or revokes a permit: the console test of rule 1 (no agent or CI variable, stdin and
//    stdout not redirected), never oml mcp's gated tool (a permit is the person's own act, PermitCreationRefusal).
//  - One JSON file, %LOCALAPPDATA%\oml-cli\studio-permit.json: environment, until (UTC and local), created, the user
//  and the
//    machine that made it. A file that is expired, damaged, unreadable or not valid for a person's 24 hours is no
//    permit (fail closed); an expired file is removed on the next read.
//  - The environment of a launch: for a file open, the one Service Studio is signed in to (oml studio's status, asked
//  live
//    with a 3 s timeout; when oml studio does not answer, the last one oml studio saw); for oml studio start, the last
//    one oml studio saw (<studio home>\environment.json, written whenever oml studio reads its status). Unknown is no
//    match.
//  - Every launch made under a permit is a line in %LOCALAPPDATA%\oml-cli\studio-permit-log.txt (time, command,
//  environment,
//    process id when oml started the process), and oml studio permit counts them.
// The permit, like the guard, protects against well-behaved agents, not hostile code: see "What is not caught" in
// StudioLaunch.cs.
static partial class StudioLaunch
{
    public static readonly TimeSpan PermitMaximum = TimeSpan.FromHours(24);
    public const string PermitUsage = "oml studio permit --until <HH:mm | date-time> --environment <host>";

    // The ending of every agent refusal.
    internal static string PermitHint => $"The person can allow it with `{PermitUsage}` in their own terminal.";

    internal sealed record Permit(string Host, DateTime UntilUtc, DateTime CreatedUtc, string User, string Machine);

    // The permit and its log are in the person's own profile folder (%LOCALAPPDATA%\oml-cli); no variable moves them.
    internal static string PermitFile => Locations.StudioPermit;
    internal static string PermitLog => Locations.StudioPermitLog;

    // The host as permit and records spell it: no scheme, no path, lower case.
    internal static string NormalizeHost(string host)
    {
        var h = host.Trim();
        var scheme = h.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) h = h[(scheme + 3)..];
        var slash = h.IndexOf('/');
        if (slash >= 0) h = h[..slash];
        return h.ToLowerInvariant();
    }

    static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    // The permit now in force, or null: no file, an expired one (removed here; `problem` says so), a damaged or
    // unreadable one (`problem` says why). Null with no problem: there is no permit.
    internal static Permit? ReadPermit(out string? problem)
    {
        problem = null;
        var file = PermitFile;
        string text;
        try
        {
            if (!File.Exists(file)) return null;
            text = File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            problem = $"The permit file {file} cannot be read ({e.Message}), so there is no permit.";
            return null;
        }
        Permit? permit = null;
        try
        {
            if (JsonNode.Parse(text) is JsonObject o
                && o["environment"]?.GetValue<string>() is { Length: > 0 } host && NormalizeHost(host).Length > 0
                && Utc(o["untilUtc"]) is { } until && Utc(o["createdUtc"]) is { } created && until > created
                    && until - created <= PermitMaximum + TimeSpan.FromMinutes(1))
                permit =
                    new Permit(
                        NormalizeHost(host),
                        until,
                        created,
                        o["user"]?.GetValue<string>() ?? "",
                        o["machine"]?.GetValue<string>() ?? "");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }   // a damaged file is no permit: reported just below
        if (permit is null)
        {
            problem =
                $"The permit file {file} is damaged (or not a permit this oml wrote), so there is no permit. The person makes a new one with `{PermitUsage}`.";
            return null;
        }
        if (permit.UntilUtc <= DateTime.UtcNow)
        {
            BestEffort.DeleteFile(file); // best effort: the ended permit is refused whether or not the file goes
            problem = $"The permit for {permit.Host} ended at {Local(permit.UntilUtc)} (local time) and was removed.";
            return null;
        }
        return permit;
    }

    static DateTime? Utc(JsonNode? n) =>
        n?.GetValue<string>() is { } s
            && DateTime.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var t) ? t : null;

    // The creation answer: the show answer, with new: true. "created" stays the time in both.
    internal static JsonObject Created(JsonObject shown) { shown["new"] = true; return shown; }

    // The permit's text for what a person sees: oml studio permit's answer.
    internal static JsonObject DescribePermit(Permit p)
    {
        var now = DateTime.UtcNow;
        return new JsonObject
        {
            ["permit"] = true,
            ["environment"] = p.Host,
            ["until"] = p.UntilUtc.ToString("o", CultureInfo.InvariantCulture),
            ["untilLocal"] = Local(p.UntilUtc),
            ["created"] = p.CreatedUtc.ToString("o", CultureInfo.InvariantCulture),
            ["createdLocal"] = Local(p.CreatedUtc),
            ["minutesLeft"] = (int)Math.Ceiling((p.UntilUtc - now).TotalMinutes),
            ["launches"] = PermitLaunches(p),
            ["user"] = p.User,
            ["machine"] = p.Machine,
            ["log"] = PermitLog,
        };
    }

    // The launches made under a permit: the log's lines from the time it was created.
    internal static int PermitLaunches(Permit p)
    {
        try
        {
            if (!File.Exists(PermitLog)) return 0;
            return File.ReadLines(PermitLog)
                .Count(
                    line =>
                        line.Split('\t')[0] is var t
                        && DateTime.TryParse(
                            t,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var when) && when >= p.CreatedUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    // The time of --until: HH:mm (the next time the clock shows it, local) or an ISO date-time (a time zone offset
    // counts; none is local time). Refused: a time in the past, or more than PermitMaximum ahead.
    internal static bool TryParseUntil(string text, DateTime nowUtc, out DateTime untilUtc, out string error)
    {
        untilUtc = default;
        error = "";
        var t = text.Trim();
        var nowLocal = nowUtc.ToLocalTime();
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"^\d{1,2}:\d{2}$")
            && TimeSpan.TryParseExact(t, @"h\:mm", CultureInfo.InvariantCulture, out var clock)
            && clock < TimeSpan.FromHours(24))
        {
            var at = nowLocal.Date + clock;
            if (at <= nowLocal) at = at.AddDays(1);
            untilUtc = at.ToUniversalTime();
        }
        else if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var given)
            && t.Contains('-'))
            untilUtc = given.UtcDateTime;
        else
        {
            error =
                $"--until takes HH:mm (the next time the clock shows it) or an ISO date-time such as 2026-12-05T06:30, not '{text}'.";
            return false;
        }
        if (untilUtc <= nowUtc)
        {
            error = $"--until {text} is in the past (now: {Local(nowUtc)}, local time).";
            return false;
        }
        if (untilUtc > nowUtc + PermitMaximum)
        {
            error =
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"A permit lasts at most {PermitMaximum.TotalHours:0} hours: the latest --until now is {Local(nowUtc + PermitMaximum)} (local time), and {text} is {Local(untilUtc)}.");
            return false;
        }
        return true;
    }

    // A permit is the person's own act: the console test of rule 1, and never oml mcp's gated tool (its child has an
    // approval value, whoever made it, and its output is redirected too). Null for a person.
    internal static string? PermitCreationRefusal(string what, string? usage = null)
    {
        if (Environment.GetEnvironmentVariable(InternalEnv.GatedApproved) is { Length: > 0 })
            return $"{what} is the person's own act: oml mcp's gated tool is not one, whoever approves the call. The person runs `{usage ?? PermitUsage}` in their own terminal.";
        if (!PersonAtConsole())
            return $"{what} is the person's own act, and this call has no person at a console (an agent or CI variable is set, or stdin or stdout is redirected). The person runs `{usage ?? PermitUsage}` in their own terminal.";
        return null;
    }

    // Writes the permit file (a temporary file, then a move).
    internal static string? WritePermit(string host, DateTime untilUtc)
    {
        var file = PermitFile;
        var o = new JsonObject
        {
            ["schema"] = 1,
            ["about"] =
                "The person's permit for their own agent to start Service Studio and open files in it on one environment until a set time (oml studio permit). Only oml studio permit, run by a person, writes it.",
            ["environment"] = host,
            ["untilUtc"] = untilUtc.ToString("o", CultureInfo.InvariantCulture),
            ["untilLocal"] = Local(untilUtc),
            ["createdUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["user"] = Environment.UserName,
            ["machine"] = Environment.MachineName,
        };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + ".tmp";
            File.WriteAllText(temp, o.ToJsonString(JsonOutput.EscapedIndented), new UTF8Encoding(false));
            File.Move(temp, file, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Could not write the permit {file}: {e.Message}";
        }
    }

    // The environment of the permit that covered the launch this thread is making (set by FileRefusal and StartRefusal,
    // read by LogPermitLaunch once the launch happens), or null.
    [ThreadStatic] static string? permitLaunchHost;

    // Whether the permit in force covers a launch now (`covered`), else the sentence that says why not (null when there
    // is no permit and nothing to add). A file open: the environment Service Studio is signed in to; a start: the last
    // one seen.
    static (bool covered, string? note) PermitCovers(bool fileOpen)
    {
        permitLaunchHost = null;
        var permit = ReadPermit(out var problem);
        if (permit is null) return (false, problem);
        var live = false;
        string? why;
        var seen = fileOpen ? RunningEnvironment(out why, out live) : LastSeenEnvironment(out why);
        var head =
            $"A permit for {permit.Host} runs until {Local(permit.UntilUtc)} (local time), but it does not cover this launch";
        var which = live ? "Service Studio is signed in to" : "oml studio last saw Service Studio signed in to";
        if (seen is null)
            return (
                false,
                $"{head}: oml does not know which environment Service Studio is signed in to ({why}), and an unknown environment is no match.");
        if (!string.Equals(seen, permit.Host, StringComparison.OrdinalIgnoreCase))
            return (false, $"{head}: {which} {seen}, not {permit.Host}.");
        permitLaunchHost = seen;
        return (true, null);
    }

    // The launch is made: a line in the log (time, command, environment, process id when oml started one). Nothing when
    // the launch was not under a permit. A log that cannot be written does not undo the launch; the next permit check
    // still stands.
    internal static void LogPermitLaunch(string command, int? processId)
    {
        if (permitLaunchHost is not { } host) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PermitLog)!);
            File.AppendAllText(
                PermitLog,
                $"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\t{command}\t{host}\t{(processId is { } id ? "pid " + id : "no process of oml's own")}{System.Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the log is a record only: a launch is never held back by it
    }

    static string StudioHome => Locations.StudioHome;
    static string EnvironmentRecord => Path.Combine(StudioHome, "environment.json");

    // oml studio saw Service Studio signed in to this environment: kept for a start, which has no Service Studio to
    // ask.
    internal static void RememberEnvironment(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || NormalizeHost(host) is not { Length: > 0 } h) return;
        try
        {
            Directory.CreateDirectory(StudioHome);
            File.WriteAllText(
                EnvironmentRecord,
                new JsonObject
                {
                    ["environment"] = h,
                    ["seenUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                }.ToJsonString(),
                new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // without the record a start just has no environment to compare (LastSeenEnvironment says so)
    }

    static string? LastSeenEnvironment(out string why)
    {
        try
        {
            var file = EnvironmentRecord;
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject o
                && o["environment"]?.GetValue<string>() is { Length: > 0 } host)
            {
                why = "";
                return NormalizeHost(host);
            }
            why = "oml studio has not seen a signed-in Service Studio yet";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or FormatException)
        {
            why = "the record of the last environment oml studio saw cannot be read";
        }
        return null;
    }

    // The environment Service Studio is signed in to now: oml studio's status; when it does not answer, the last one
    // seen.
    static string? RunningEnvironment(out string why, out bool live)
    {
        live = false;
        var (reached, host) = AskAddin();
        if (host is not null) { why = ""; live = true; RememberEnvironment(host); return NormalizeHost(host); }
        if (reached)
        {
            why = "Service Studio runs with oml studio but is not signed in to an environment";
            return null;
        }
        return LastSeenEnvironment(out why);
    }

    // oml's part inside Service Studio: its status (initialize, then tools/call status) on the data folder's port, 3 s
    // at most. reached: it answered; host: the Host of its signed-in connection.
    static (bool reached, string? host) AskAddin()
    {
        try
        {
            var tokenFile = Path.Combine(StudioHome, "token");
            if (!File.Exists(tokenFile)) return (false, null);
            var token = File.ReadAllText(tokenFile).Trim();
            if (token.Length == 0 || token.Any(c => char.IsControl(c) || c > 126)) return (false, null);
            var port = 48720;
            var config = Path.Combine(StudioHome, "config.json");
            if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config)) is JsonObject c
                && c["port"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p is > 0 and < 65536) port = p;
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(3)
            };
            string? session = null;
            JsonNode? Send(JsonObject body, bool wantAnswer)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Accept.ParseAdd("text/event-stream");
                if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
                using var response = http.Send(request);
                if (!response.IsSuccessStatusCode) throw new HttpRequestException("status " + (int)response.StatusCode);
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) session ??= ids.FirstOrDefault();
                if (!wantAnswer) return null;
                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                // JSON, or server-sent events: the last "data:" line.
                var data =
                    text.TrimStart().StartsWith('{') ? text
                    : text.Split('\n').Select(l => l.Trim())
                        .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..].Trim() ?? "";
                return JsonNode.Parse(data);
            }
            Send(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "oml", ["version"] = "permit" }
                }
            }, true);
            try
            {
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, false);
            }
            catch (Exception e) when (e is HttpRequestException
                or TaskCanceledException)
            { }   // a notification has no answer to lose; the status call below decides
            var answer =
                Send(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = 2,
                        ["method"] = "tools/call",
                        ["params"] = new JsonObject { ["name"] = "status", ["arguments"] = new JsonObject() }
                    },
                    true);
            var result = answer?["result"];
            var status = result?["structuredContent"] as JsonObject;
            if (status is null
                && (result?["content"] as JsonArray)?.OfType<JsonObject>().Select(x => x["text"]?.GetValue<string>())
                    .FirstOrDefault(t => !string.IsNullOrEmpty(t)) is { } statusText)
                status = JsonNode.Parse(statusText) as JsonObject;
            if (status is null) return (false, null);
            var ready =
                (status["Connections"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(x => x["Ready"] is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            return (true, ready?["Host"]?.GetValue<string>() is { Length: > 0 } host ? host : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
            or TaskCanceledException or JsonException or InvalidOperationException or FormatException
            or System.Security.SecurityException)
        {
            return (false, null);
        }
    }
}
