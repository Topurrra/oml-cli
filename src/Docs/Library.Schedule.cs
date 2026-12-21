using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;

namespace OmlCli.Docs;

static partial class Library
{
    static string ScheduleFile => Path.Combine(Root, "auto-update.json");
    internal static int Interval(string mode) => mode switch { "weekly" => 7, "monthly" => 30, _ => 0 };

    // A file handle works across CLI processes, terminals and projects sharing the same local library.
    static FileStream? TryLock()
    {
        try
        {
            Directory.CreateDirectory(Root);
            return new FileStream(Path.Combine(Root, ".update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static JsonObject State()
    {
        try { return JsonNode.Parse(File.ReadAllText(ScheduleFile)) as JsonObject ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    static void Save(JsonObject state)
    {
        var temp = ScheduleFile + ".tmp";
        File.WriteAllText(temp, state.ToJsonString());
        File.Move(temp, ScheduleFile, overwrite: true);
    }

    static DateTimeOffset? Date(JsonNode? node) =>
        DateTimeOffset.TryParse(node?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToUniversalTime() : null;

    // A local --from import has no upstream commit. Never replace it automatically.
    internal static DateTimeOffset? NextCheck(JsonNode source, DateTimeOffset? checkedAt, string mode)
    {
        var days = Interval(mode);
        if (days == 0 || !IsCommit(source["commit"]?.ToString() ?? "")) return null;
        var fetched = Date(source["fetchedUtc"]) ?? DateTimeOffset.UnixEpoch;
        var latest = checkedAt > fetched ? checkedAt.Value : fetched;
        return latest > DateTimeOffset.MaxValue.AddDays(-days) ? DateTimeOffset.MaxValue : latest.AddDays(days);
    }

    static IEnumerable<(string Name, DateTimeOffset Due)> Checks(JsonObject state, string mode)
    {
        var retry = Date(state["retryAfter"]);
        foreach (var (name, repo) in Sources)
        {
            var file = Path.Combine(Root, repo, "source.json");
            if (!File.Exists(file)) continue;
            var source = JsonNode.Parse(File.ReadAllText(file));
            if (source is JsonObject && NextCheck(source, Date(state[name]), mode) is { } due)
                yield return (name, retry > due ? retry.Value : due);
        }
    }

    static void ScheduleStatus(JsonObject output)
    {
        var mode = ProjectSettings.Current.LibraryAutoUpdate;
        var state = State();
        output["autoUpdate"] = mode;
        output["lastChecked"] = Date(state["lastChecked"]);
        output["nextCheck"] = Checks(state, mode).Select(c => (DateTimeOffset?)c.Due).Min();
        output["lastResult"] = state["result"]?.DeepClone();
        output["retryAfter"] = Date(state["retryAfter"]);
    }

    internal static void Schedule(string[] args)
    {
        var mode = ProjectSettings.Current.LibraryAutoUpdate;
        if (Interval(mode) == 0 || args is [] or ["config" or "help" or "create", ..] or ["doc", "library", ..]
            || args.Contains("--no-profile") || args.Contains("--help") || !Directory.Exists(Root)) return;
        try
        {
            if (!Checks(State(), mode).Any(c => c.Due <= DateTimeOffset.UtcNow)) return;
            if (Environment.ProcessPath is not { } host) return;
            var info = new ProcessStartInfo(host)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(Library).Assembly.Location);
            info.ArgumentList.Add("--library-maintenance");
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        { } // Maintenance must not break the foreground command.
    }

    internal static int Maintain()
    {
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        var mode = ProjectConfig.Load(null).Get("library.autoUpdate");
        if (Interval(mode) == 0 || !Directory.Exists(Root)) return 0;
        using var lease = TryLock();
        if (lease is null) return 0;
        var state = State();
        var now = DateTimeOffset.UtcNow;
        try
        {
            var due = Checks(state, mode).Where(c => c.Due <= now).ToArray();
            if (due.Length == 0) return 0;
            state["result"] = "started";
            state["retryAfter"] = now.AddHours(1);
            Save(state);
            var failed = false;
            foreach (var (name, _) in due)
            {
                if (Update(["--source", name], automatic: true) == 0) state[name] = DateTimeOffset.UtcNow;
                else failed = true;
            }
            state["lastChecked"] = DateTimeOffset.UtcNow;
            state["result"] = failed ? "failed" : "ok";
            if (!failed) state.Remove("retryAfter");
            Save(state);
            return failed ? 2 : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or AggregateException)
        {
            state["result"] = "failed";
            state["retryAfter"] = now.AddHours(1);
            try { Save(state); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return 2;
        }
    }

    internal static void ReplaceSource(string temp, string target)
    {
        var backup = target + ".previous-" + Guid.NewGuid().ToString("N");
        if (!Directory.Exists(target)) { Directory.Move(temp, target); return; }
        Directory.Move(target, backup);
        try { Directory.Move(temp, target); }
        catch
        {
            Directory.Move(backup, target);
            throw;
        }
        BestEffort.DeleteFolder(backup);
    }
}
