using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Shared;

// Aggregates token and time savings from UsageLog rows (`oml gain` and the Dashboard Savings view).
internal static class SavingsReport
{
    public const string Usage =
        "Usage: oml gain [--days N] [--all] [--human]   (show tokens and time saved by shell filters, output budgets, --select/--out, Code Mode and hook rewrites)";

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        var days = 30;
        var all = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--all") { all = true; continue; }
            if (args[i] == "--days" && i + 1 < args.Length
                && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0)
            {
                days = d;
                i++;
                continue;
            }
            if (args[i].StartsWith("--days=", StringComparison.Ordinal)
                && int.TryParse(args[i][7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d2) && d2 > 0)
            {
                days = d2;
                continue;
            }
            Console.WriteLine(JsonOutput.Serialize(new { error = $"Unknown option '{args[i]}'. {Usage}" }));
            return 2;
        }

        var file = UsageLog.FilePath ?? UsageLog.DefaultPath;
        List<UsageLog.Row> rows = [];
        if (File.Exists(file))
        {
            try { rows = UsageLog.Read(file, 8L * 1024 * 1024); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { rows = []; }
        }

        var report = Build(rows, all ? null : days, DateTime.UtcNow);
        if (TerminalOutput.HumanMode())
        {
            Console.WriteLine(FormatHuman(report));
            return 0;
        }
        TerminalOutput.PrintNode(report);
        return 0;
    }

    public static JsonObject Build(IReadOnlyList<UsageLog.Row> allRows, int? days, DateTime nowUtc)
    {
        var cutoff = days is { } d ? nowUtc.Date.AddDays(-(d - 1)) : DateTime.MinValue;
        var rows = allRows.Where(r => !r.InRun && r.Ts >= cutoff).ToList();
        var optimized = rows.Where(r => r.SavedBytes > 0 || r.SavedMs > 0).ToList();

        long rawBytes = optimized.Sum(r => r.RawBytes > 0 ? r.RawBytes : r.Bytes);
        long sentBytes = optimized.Sum(r => r.RawBytes > 0 ? r.Bytes : 0);
        long savedBytes = optimized.Sum(r => r.SavedBytes);
        long savedMs = optimized.Sum(r => r.SavedMs);
        long rawTokens = Tokens(rawBytes);
        long sentTokens = Tokens(sentBytes);
        long savedTokens = Tokens(savedBytes);
        var savedPct = rawBytes > 0 ? Math.Round(100.0 * savedBytes / rawBytes, 1) : 0.0;

        var todayDate = nowUtc.ToLocalTime().Date;
        var todayRows = allRows.Where(r => !r.InRun && r.Ts.ToLocalTime().Date == todayDate).ToList();
        var todayOpt = todayRows.Where(r => r.SavedBytes > 0 || r.SavedMs > 0).ToList();
        long todayRaw = todayOpt.Sum(r => r.RawBytes > 0 ? r.RawBytes : r.Bytes);
        long todaySavedBytes = todayOpt.Sum(r => r.SavedBytes);
        long todaySavedMs = todayOpt.Sum(r => r.SavedMs);

        var byVia = new JsonArray();
        foreach (var g in optimized
            .GroupBy(r => string.IsNullOrEmpty(r.Via) ? "other" : r.Via, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.SavedBytes)))
        {
            long gRaw = g.Sum(x => x.RawBytes > 0 ? x.RawBytes : x.Bytes);
            long gSaved = g.Sum(x => x.SavedBytes);
            long gMs = g.Sum(x => x.SavedMs);
            byVia.Add(new JsonObject
            {
                ["via"] = g.Key,
                ["runs"] = g.Count(),
                ["rawTokens"] = Tokens(gRaw),
                ["savedTokens"] = Tokens(gSaved),
                ["savedPct"] = gRaw > 0 ? Math.Round(100.0 * gSaved / gRaw, 1) : 0.0,
                ["savedMs"] = gMs,
                ["savedTime"] = FormatDuration(gMs),
            });
        }

        var topCommands = new JsonArray();
        foreach (var g in optimized
            .GroupBy(r => r.Cmd, StringComparer.Ordinal)
            .OrderByDescending(g => g.Sum(x => x.SavedBytes))
            .ThenByDescending(g => g.Sum(x => x.SavedMs))
            .Take(15))
        {
            long cRaw = g.Sum(x => x.RawBytes > 0 ? x.RawBytes : x.Bytes);
            long cSent = g.Sum(x => x.RawBytes > 0 ? x.Bytes : 0);
            long cSaved = g.Sum(x => x.SavedBytes);
            long cMs = g.Sum(x => x.SavedMs);
            topCommands.Add(new JsonObject
            {
                ["command"] = g.Key,
                ["runs"] = g.Count(),
                ["rawTokens"] = Tokens(cRaw),
                ["sentTokens"] = Tokens(cSent),
                ["savedTokens"] = Tokens(cSaved),
                ["savedPct"] = cRaw > 0 ? Math.Round(100.0 * cSaved / cRaw, 1) : 0.0,
                ["savedMs"] = cMs,
                ["savedTime"] = FormatDuration(cMs),
            });
        }

        var daily = new JsonArray();
        foreach (var g in optimized
            .GroupBy(r => r.Ts.ToLocalTime().Date)
            .OrderByDescending(g => g.Key)
            .Take(14)
            .OrderBy(g => g.Key))
        {
            daily.Add(new JsonObject
            {
                ["date"] = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["runs"] = g.Count(),
                ["savedTokens"] = Tokens(g.Sum(x => x.SavedBytes)),
                ["savedMs"] = g.Sum(x => x.SavedMs),
            });
        }

        return new JsonObject
        {
            ["days"] = days is null ? JsonValue.Create("all") : JsonValue.Create(days.Value),
            ["runs"] = rows.Count,
            ["optimizedRuns"] = optimized.Count,
            ["rawTokens"] = rawTokens,
            ["sentTokens"] = sentTokens,
            ["savedTokens"] = savedTokens,
            ["savedPct"] = savedPct,
            ["savedMs"] = savedMs,
            ["savedTime"] = FormatDuration(savedMs),
            ["today"] = new JsonObject
            {
                ["runs"] = todayRows.Count,
                ["optimizedRuns"] = todayOpt.Count,
                ["savedTokens"] = Tokens(todaySavedBytes),
                ["savedPct"] = todayRaw > 0 ? Math.Round(100.0 * todaySavedBytes / todayRaw, 1) : 0.0,
                ["savedMs"] = todaySavedMs,
                ["savedTime"] = FormatDuration(todaySavedMs),
            },
            ["byVia"] = byVia,
            ["topCommands"] = topCommands,
            ["daily"] = daily,
        };
    }

    public static string FormatHuman(JsonObject report)
    {
        var sb = new StringBuilder();
        var period = report["days"]?.ToString() == "all" ? "all time" : $"last {report["days"]} days";
        sb.AppendLine(CultureInfo.InvariantCulture, $"oml token & time savings ({period})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Optimized runs : {report["optimizedRuns"]} / {report["runs"]}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Tokens saved   : {FormatTokens(report["savedTokens"]?.GetValue<long>() ?? 0)} ({report["savedPct"]}% cut, {FormatTokens(report["rawTokens"]?.GetValue<long>() ?? 0)} -> {FormatTokens(report["sentTokens"]?.GetValue<long>() ?? 0)})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Time saved     : {report["savedTime"]}");
        if (report["byVia"] is JsonArray { Count: > 0 } via)
        {
            sb.AppendLine("  By source:");
            foreach (var item in via.OfType<JsonObject>())
                sb.AppendLine(CultureInfo.InvariantCulture, $"    - {item["via"],-8} {item["runs"],4} runs  {FormatTokens(item["savedTokens"]?.GetValue<long>() ?? 0),7} tok ({item["savedPct"]}%)  {item["savedTime"]}");
        }
        if (report["topCommands"] is JsonArray { Count: > 0 } top)
        {
            sb.AppendLine("  Top commands:");
            foreach (var item in top.OfType<JsonObject>().Take(10))
                sb.AppendLine(CultureInfo.InvariantCulture, $"    - {item["command"],-24} {item["runs"],4} runs  {FormatTokens(item["savedTokens"]?.GetValue<long>() ?? 0),7} tok ({item["savedPct"]}%)  {item["savedTime"]}");
        }
        return sb.ToString().TrimEnd('\n');
    }

    static long Tokens(long bytes) => bytes <= 0 ? 0 : (bytes + 3) / 4;

    public static string FormatTokens(long tokens) =>
        tokens >= 1_000_000 ? (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : tokens >= 1_000 ? (tokens / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k"
        : tokens.ToString(CultureInfo.InvariantCulture);

    public static string FormatDuration(long ms)
    {
        if (ms <= 0) return "0s";
        if (ms < 1000) return string.Create(CultureInfo.InvariantCulture, $"{ms}ms");
        var totalSeconds = ms / 1000.0;
        if (totalSeconds < 60) return totalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        var minutes = (long)(totalSeconds / 60);
        var seconds = (long)Math.Round(totalSeconds % 60);
        if (minutes < 60) return seconds > 0 ? string.Create(CultureInfo.InvariantCulture, $"{minutes}m {seconds}s") : string.Create(CultureInfo.InvariantCulture, $"{minutes}m");
        var hours = minutes / 60;
        var remMin = minutes % 60;
        return remMin > 0 ? string.Create(CultureInfo.InvariantCulture, $"{hours}h {remMin}m") : string.Create(CultureInfo.InvariantCulture, $"{hours}h");
    }
}
