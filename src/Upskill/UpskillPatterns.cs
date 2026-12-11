using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Upskill;

// The counting half of `oml upskill collect`: from the prompts and tool calls of UpskillSources, the counts per costly
// pattern, each with a few redacted examples. A pattern is a way time is lost, not a verdict: whether a "correction"
// was the agent failing or the person changing their mind stays the skill's judgment (skill/frontend/upskill). Counts
// are whole; only the lists of examples and of groups are limited, by --examples and --top, and each says how many
// exist.

internal sealed record UOptions(int Examples, int Top, int ExampleChars, long LongChars);
internal sealed record UHit(DateTime Ts, string Harness, string Session, string Text, string Detail, long Chars);

internal static class UpskillPatterns
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    static string Day(DateTime d) => d == default ? "" : d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static string Short(string session) => session.Length <= 8 ? session : session[..8];

    // The window that counts most: the last month, or the last third of a young history

    internal sealed record Weight(DateTime From, string Basis);

    internal static Weight? WeightOf(List<UPrompt> prompts)
    {
        var times = prompts.Select(p => p.Ts).Where(d => d != default).ToList();
        if (times.Count == 0) return null;
        var (first, last) = (times.Min(), times.Max());
        var span = last - first;
        return span.TotalDays >= 60 ? new Weight(last.AddDays(-30), "last month")
            : new Weight(first + span * 2 / 3, "last third of a history younger than two months");
    }

    // One example: when, where, the redacted text (at most --example-chars of it, and it says so), and what else
    // belongs to it.
    static JsonObject Example(UHit h, UOptions o)
    {
        var text = UpskillRedact.Text(h.Text);
        var obj = new JsonObject { ["when"] = Day(h.Ts), ["harness"] = h.Harness, ["session"] = Short(h.Session) };
        var cut = o.ExampleChars > 0 && text.Length > o.ExampleChars;
        obj["text"] = cut ? text[..o.ExampleChars] : text;
        if (cut) { obj["chars"] = text.Length; obj["cut"] = true; }
        if (h.Detail.Length > 0) obj["detail"] = UpskillRedact.Text(h.Detail);
        if (h.Chars > 0) obj["outputChars"] = h.Chars;
        return obj;
    }

    // A pattern: the whole count, how many fall in the weighted window, the sessions and days they touch, and the
    // newest examples (distinct texts). `extra` adds the pattern's own fields.
    static JsonObject Pattern(List<UHit> hits, Weight? weight, UOptions o, Action<JsonObject>? extra = null)
    {
        var obj = new JsonObject
        {
            ["count"] = hits.Count,
            ["recent"] = weight is null ? 0 : hits.Count(h => h.Ts >= weight.From),
            ["sessions"] = hits.Select(h => h.Harness + h.Session).Distinct().Count(),
            ["days"] = hits.Where(h => h.Ts != default).Select(h => h.Ts.Date).Distinct().Count(),
        };
        extra?.Invoke(obj);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var examples = new JsonArray();
        foreach (var h in hits.OrderByDescending(h => h.Ts))
        {
            if (examples.Count >= o.Examples) break;
            if (seen.Add(Normal(h.Text))) examples.Add(Example(h, o));
        }
        obj["examples"] = examples;
        if (hits.Count > examples.Count) obj["examplesOf"] = hits.Count;
        return obj;
    }

    // A list limited by --top that says how many there are.
    static JsonObject Top(IEnumerable<JsonObject> all, UOptions o)
    {
        var list = all.ToList();
        return new JsonObject
        {
            ["of"] = list.Count,
            ["shown"] = Math.Min(list.Count, o.Top),
            ["items"] = new JsonArray(list.Take(o.Top).Select(i => (JsonNode)i).ToArray())
        };
    }

    static string Normal(string text) => Regex.Replace(text.ToLowerInvariant(), @"\s+", " ").Trim();

    // A shell command by what it is: the program and up to two words after it

    static readonly Regex Segments = new(@"\s*(?:&&|\|\||;|\||\r?\n)\s*", RegexOptions.CultureInvariant, Limit);
    static readonly Regex Quoted = new(@"""[^""]*""|'[^']*'", RegexOptions.CultureInvariant, Limit);
    static readonly string[] Preludes = ["cd", "set", "export", "pushd", "popd", "echo", "sleep", "source", "."];

    internal static string CommandKey(string command)
    {
        try
        {
            foreach (var segment in Segments.Split(command.Trim()))
            {
                var s = Quoted.Replace(segment.Trim(), "\"\"");
                if (s.Length == 0 || s[0] == '$' || s[0] == '#') continue;
                var tokens = s.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var program = Path.GetFileName(tokens[0].Trim('"', '\'').Replace('\\', '/')).ToLowerInvariant();
                foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".ps1" })
                    if (program.EndsWith(ext, StringComparison.Ordinal)) program = program[..^ext.Length];
                if (program.Length == 0 || Preludes.Contains(program) || program.Contains('=')) continue;
                var words = tokens.Skip(1).TakeWhile(t => !t.StartsWith('-') && !t.StartsWith('"'))
                    .Where(t => t.Length <= 24 && t.IndexOfAny(['/', '\\', '.', ':', '=', '$']) < 0).Take(2);
                return string.Join(' ', words.Prepend(program));
            }
        }
        catch (RegexMatchTimeoutException) { /* a pathological command line: falls through to the hashed key */ }
        // Nothing but preludes or $-segments: the program name (or "shell") and a short hash of the redacted text, so
        // different commands keep different keys and the text itself, which may hold a secret, is never shown.
        var first = command.Trim().Split([' ', (char)9, ';', '&', '|'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "";
        var name = first.IndexOfAny(['=', '$', '/', (char)92]) >= 0 || first.Length > 24 ? "shell"
            : first.ToLowerInvariant();
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Normal(UpskillRedact.Text(command)))))[..6].ToLowerInvariant();
        return name + " #" + hash;
    }

    static string KeyOf(UCall c) => UpskillRedact.Text(c.Shell ? CommandKey(c.Command) : c.Tool);
    static string FirstLine(string text) => text.Split('\n', 2)[0].Trim('\r', ' ', '\t');

    static JsonObject FailedCommands(List<UCall> calls, Weight? weight, UOptions o)
    {
        var failed = calls.Where(c => c.Failed).ToList();
        var hits = failed.Select(c => new UHit(c.Ts, c.Harness, c.Session, c.Command, FirstLine(c.Head), c.Chars))
            .ToList();
        return Pattern(hits, weight, o, obj =>
        {
            obj["ofCalls"] = calls.Count;
            var groups = failed.GroupBy(KeyOf).Where(g => g.Count() >= 2).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new JsonObject
                {
                    ["command"] = g.Key,
                    ["count"] = g.Count(),
                    ["sessions"] = g.Select(c => c.Harness + c.Session).Distinct().Count(),
                    ["lastError"] = UpskillRedact.Text(FirstLine(g.OrderBy(c => c.Ts).Last().Head)),
                });
            obj["repeated"] = Top(groups, o);
        });
    }

    // A failed shell call followed, in the next six shell calls of the session (30 minutes at most), by the same
    // command again: one retry. It passed when the last run of the chain did.
    static JsonObject Retries(List<UCall> calls, Weight? weight, UOptions o)
    {
        var hits = new List<UHit>();
        var passed = 0;
        var byKey = new Dictionary<string, (int Retries, int Passed)>(StringComparer.Ordinal);
        foreach (var session in calls.Where(c => c.Shell).GroupBy(c => c.Harness + "\u0001" + c.Session))
        {
            var list = session.OrderBy(c => c.Ts).ToList();
            var linked = new HashSet<int>();
            for (var i = 0; i < list.Count; i++)
            {
                if (!list[i].Failed || linked.Contains(i)) continue;
                var key = CommandKey(list[i].Command);
                var last = i;
                for (var j = i + 1; j < list.Count && j <= i + 6 && list[j].Ts - list[last].Ts <= UsageLog.SessionGap;
                    j++)
                    if (CommandKey(list[j].Command) == key) { linked.Add(j); last = j; if (!list[j].Failed) break; }
                if (last == i) continue;
                var ok = !list[last].Failed;
                if (ok) passed++;
                var (r, p) = byKey.GetValueOrDefault(key);
                byKey[key] = (r + 1, p + (ok ? 1 : 0));
                hits.Add(new UHit(list[i].Ts, list[i].Harness, list[i].Session, list[i].Command,
                    $"failed, run again {linked.Count(x => x > i && x <= last)} time(s), {(ok ? "then passed" : "still failing")}: {FirstLine(list[i].Head)}",
                    0));
            }
        }
        return Pattern(hits, weight, o, obj =>
        {
            obj["passedAfter"] = passed;
            obj["byCommand"] =
                Top(byKey.OrderByDescending(k => k.Value.Retries).ThenBy(k => k.Key, StringComparer.Ordinal)
                .Select(k =>
                    new JsonObject
                    {
                        ["command"] = UpskillRedact.Text(k.Key),
                        ["retries"] = k.Value.Retries,
                        ["passed"] = k.Value.Passed
                    }), o);
        });
    }

    static JsonObject Refusals(List<UCall> calls, Weight? weight, UOptions o)
    {
        var refused = calls.Where(c => c.Refused).ToList();
        var hits = refused.Select(c => new UHit(c.Ts, c.Harness, c.Session, c.Command, FirstLine(c.Head), c.Chars))
            .ToList();
        return Pattern(hits, weight, o, obj =>
        {
            obj["byCommand"] =
                Top(refused.GroupBy(KeyOf).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new JsonObject { ["command"] = g.Key, ["count"] = g.Count() }), o);
            obj["reasons"] =
                Top(refused.GroupBy(c => Regex.Replace(UpskillRedact.Text(FirstLine(c.Head)), @"\d+", "#"))
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new JsonObject { ["reason"] = g.Key, ["count"] = g.Count() }), o);
        });
    }

    static JsonObject LongOutputs(List<UCall> calls, Weight? weight, UOptions o)
    {
        var big = calls.Where(c => c.Chars >= o.LongChars).ToList();
        var hits = big.Select(c => new UHit(c.Ts, c.Harness, c.Session, c.Command, "", c.Chars)).ToList();
        return Pattern(hits, weight, o, obj =>
        {
            obj["thresholdChars"] = o.LongChars;
            obj["totalChars"] = big.Sum(c => c.Chars);
            obj["byCommand"] =
                Top(big.GroupBy(KeyOf).OrderByDescending(g => g.Sum(c => c.Chars))
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
                    new JsonObject { ["command"] = g.Key, ["count"] = g.Count(), ["chars"] = g.Sum(c => c.Chars) }), o);
        });
    }

    // First match wins: what the person says went wrong. A phrase list is a signal for the skill to read, not a
    // verdict.
    static readonly (string Kind, Regex Rx)[] Corrections =
    [
        ("stillBroken",
            new(
                @"\b(still (broken|not|fails?|failing|wrong|the same|happens)|same (error|problem|issue|thing)|not working|(doesn'?t|does not|didn'?t|did not) work|it'?s broken|is broken)\b|не работает|опять|снова|все еще|всё ещё",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit)),
        ("revert", new(@"\b(revert|undo|roll ?back|put it back|go back to)\b|откати|верни",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit)),
        ("toldYou", new(
            @"\b(i (already )?(said|told you|asked|wrote)|as i said|you (forgot|missed|ignored|didn'?t|did not|broke|deleted|removed|changed)|why did you|i didn'?t ask)\b|я же (сказал|просил|писал)|ты (не|забыл|сломал|удалил)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit)),
        ("wrongTarget",
            new(
                @"^\s*(no|nope|wrong|not that|that'?s (not|wrong)|thats (not|wrong)|not what i|actually,? (no|not|that)|нет|не так|не то)\b|\b(wrong (module|file|element|screen|one|place|app)|not the (right|correct))\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit)),
    ];

    internal static string? CorrectionKind(string text)
    {
        try { foreach (var (kind, rx) in Corrections) if (rx.IsMatch(text)) return kind; }
        catch (RegexMatchTimeoutException) { /* a text that stalls the pattern is not a correction */ }
        return null;
    }

    static JsonObject CorrectionsPattern(List<UPrompt> prompts, Weight? weight, UOptions o)
    {
        var found = new List<(UPrompt Prompt, string Kind)>();
        foreach (var p in prompts) if (p.Text.Length > 0 && CorrectionKind(p.Text) is { } k) found.Add((p, k));
        var hits = found.Select(f =>
            new UHit(f.Prompt.Ts, f.Prompt.Harness, f.Prompt.Session, f.Prompt.Text, f.Kind, 0)).ToList();
        // A streak: corrections in a row in one session, each within 30 minutes of the one before ("still broken" again
        // and again).
        var streaks = new List<int>();
        foreach (var session in prompts.Where(p => p.Text.Length > 0).GroupBy(p => p.Harness + "\u0001" + p.Session))
        {
            var run = 0;
            DateTime previous = default;
            foreach (var p in session.OrderBy(x => x.Ts))
            {
                var isCorrection = CorrectionKind(p.Text) is not null;
                if (isCorrection && (run == 0 || p.Ts - previous <= UsageLog.SessionGap)) run++;
                else { if (run >= 2) streaks.Add(run); run = isCorrection ? 1 : 0; }
                previous = p.Ts;
            }
            if (run >= 2) streaks.Add(run);
        }
        return Pattern(hits, weight, o, obj =>
        {
            var kinds = new JsonObject();
            foreach (var (kind, _) in Corrections) kinds[kind] = found.Count(f => f.Kind == kind);
            obj["kinds"] = kinds;
            obj["streaks"] = streaks.Count;
            obj["longestStreak"] = streaks.Count == 0 ? 0 : streaks.Max();
            obj["share"] = prompts.Count == 0 ? 0 : Math.Round(found.Count / (double)prompts.Count, 3);
        });
    }

    // The same prompt word for word (case, spacing and edge punctuation aside), three times or more.
    static string Exact(string text) => Regex.Replace(Normal(text), @"^[\p{P}\s]+|[\p{P}\s]+$", "");

    static JsonObject RepeatedPrompts(List<UPrompt> prompts, Weight? weight, UOptions o)
    {
        var groups = prompts.Where(p => Exact(p.Text).Length >= 4).GroupBy(p => Exact(p.Text))
            .Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var hits = groups.SelectMany(g => g.Skip(1)).Select(p => new UHit(p.Ts, p.Harness, p.Session, p.Text, "", 0))
            .ToList();
        return Pattern(hits, weight, o, obj =>
        {
            obj["groups"] = Top(groups.Select(g => new JsonObject
            {
                ["times"] = g.Count(),
                ["days"] = g.Select(p => p.Ts.Date).Distinct().Count(),
                ["sessions"] = g.Select(p => p.Harness + p.Session).Distinct().Count(),
                ["first"] = Day(g.Min(p => p.Ts)),
                ["last"] = Day(g.Max(p => p.Ts)),
                ["text"] = UpskillRedact.Text(g.First().Text),
            }), o);
        });
    }

    // A question asked again: a prompt of six words or more that is not word for word an earlier one but shares at
    // least
    // 70 percent of its words with it (shared words of all words of both), in another session or 10 minutes or more
    // later. Exact: every prompt of six words or more is compared with every earlier one, whatever its length and
    // however common its words. Only pairs that cannot reach 70 percent are skipped unread: sizes too far apart, or no
    // shared word among the rarest ones (two sets at 70 percent always share one of their first |set| - ceil(0.7 |set|)
    // + 1 words, rarest first). The hit names the latest earlier prompt that qualifies. `compared` is how many prompts
    // had six words or more. Measured with a Python copy against comparing every pair: the same hits; 30,000 prompts
    // took 4 s, 10,000 prompts of the same 60 words (the worst case) 14 s.
    static JsonObject AskedAgain(List<UPrompt> prompts, Weight? weight, UOptions o)
    {
        var sets = prompts.Select(p => Regex.Matches(Normal(p.Text), @"[\p{L}\p{N}_]{2,}").Select(m => m.Value)
            .ToHashSet(StringComparer.Ordinal)).ToList();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var set in sets.Where(s => s.Count >= 6)) foreach (var w in set)
            counts[w] = counts.GetValueOrDefault(w) + 1;
        // Word ids in one order for all prompts, the rarest word first (ties by text): each prompt is a sorted id
        // array.
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in counts.OrderBy(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal))
            rank[w.Key] = rank.Count;
        var ids = sets.Select(s => s.Count >= 6 ? s.Select(w => rank[w]).Order().ToArray() : null).ToList();
        var exact = new Dictionary<int, string>();
        string ExactOf(int i) => exact.TryGetValue(i, out var e) ? e : exact[i] = Exact(prompts[i].Text);
        var index = new Dictionary<int, List<int>>();
        var hits = new List<UHit>();
        var compared = 0;
        for (var i = 0; i < prompts.Count; i++)
        {
            if (ids[i] is not { } mine) continue;
            compared++;
            var prefix = mine.Length - (7 * mine.Length + 9) / 10 + 1;
            var candidates = new HashSet<int>();
            for (var k = 0; k < prefix; k++) if (index.TryGetValue(mine[k], out var list)) candidates.UnionWith(list);
            foreach (var j in candidates.OrderDescending())
            {
                var theirs = ids[j]!;
                if (10 * theirs.Length < 7 * mine.Length || 10 * mine.Length < 7 * theirs.Length) continue;
                var (a, b) = (prompts[j], prompts[i]);
                if (a.Harness == b.Harness && a.Session == b.Session && b.Ts - a.Ts < TimeSpan.FromMinutes(10))
                    continue;
                var inter = Shared(mine, theirs);
                if (10 * inter < 7 * (mine.Length + theirs.Length - inter)) continue;
                if (ExactOf(j) == ExactOf(i)) continue;
                hits.Add(new UHit(b.Ts, b.Harness, b.Session, b.Text, $"asked before on {Day(a.Ts)}", 0));
                break;
            }
            for (var k = 0; k < prefix; k++) (index.TryGetValue(mine[k], out var l) ? l : index[mine[k]] = []).Add(i);
        }
        return Pattern(hits, weight, o, obj => obj["compared"] = compared);
    }

    // How many ids two sorted arrays share.
    static int Shared(int[] a, int[] b)
    {
        int i = 0, j = 0, n = 0;
        while (i < a.Length && j < b.Length)
            if (a[i] == b[j]) { n++; i++; j++; }
            else if (a[i] < b[j]) i++;
            else j++;
        return n;
    }

    internal sealed record Counts(JsonObject Prompts, JsonObject Patterns, Weight? Weight);

    public static Counts Build(UHistory h, UOptions o)
    {
        var prompts = h.Prompts.Where(p => p.Text.Length > 0).ToList();
        var weight = WeightOf(h.Prompts);
        var times = h.Prompts.Select(p => p.Ts).Where(d => d != default).ToList();
        var byHarness = new JsonObject();
        foreach (var g in h.Prompts.GroupBy(p => p.Harness).OrderByDescending(g => g.Count()))
            byHarness[g.Key] = g.Count();
        var slash = h.Slash.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => new JsonObject { ["name"] = s.Key, ["count"] = s.Value });
        var summary = new JsonObject
        {
            ["total"] = h.Prompts.Count,
            ["sessions"] = h.Prompts.Select(p => p.Harness + p.Session).Distinct().Count(),
            ["days"] = h.Prompts.Where(p => p.Ts != default).Select(p => p.Ts.Date).Distinct().Count(),
            ["from"] = times.Count > 0 ? Day(times.Min()) : null,
            ["to"] = times.Count > 0 ? Day(times.Max()) : null,
            ["byHarness"] = byHarness,
            ["weighted"] = weight is null ? null
                : new JsonObject
                {
                    ["from"] = Day(weight.From),
                    ["basis"] = weight.Basis,
                    ["prompts"] = h.Prompts.Count(p => p.Ts >= weight.From)
                },
            ["withImages"] = h.Prompts.Count(p => p.Images > 0),
            ["images"] = h.Prompts.Sum(p => p.Images),
            ["pastes"] = h.Prompts.Sum(p => p.Pastes),
            ["interrupted"] = h.Interrupts,
            ["slashCommands"] = Top(slash, o),
        };
        var patterns = new JsonObject
        {
            ["failedCommands"] = FailedCommands(h.Calls, weight, o),
            ["retries"] = Retries(h.Calls, weight, o),
            ["refusals"] = Refusals(h.Calls, weight, o),
            ["longOutputs"] = LongOutputs(h.Calls, weight, o),
            ["corrections"] = CorrectionsPattern(prompts, weight, o),
            ["repeatedPrompts"] = RepeatedPrompts(prompts, weight, o),
            ["askedAgain"] = AskedAgain(prompts, weight, o),
        };
        return new Counts(summary, patterns, weight);
    }
}
