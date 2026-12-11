using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Terminal;
using OmlCli.Specs;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

static partial class DocSearch
{
    // Maintainer check (`oml doc --search-verify`, tests/search-check.ps1): every heading of every topic and of the
    // spec is in the index and found by its own title (top 3), every hit's command opens it, and every recipe has a
    // header.
    public static int Verify()
    {
        var problems = new List<string>();
        var ids = Corpus.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var topic in DocCommand.Topics())
        {
            var fence = false;
            foreach (var line in DocCommand.Text(topic).Split('\n'))
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
                if (fence || Regex.Match(line, @"^#{2,6} (.+?)\s*$") is not { Success: true } m) continue;
                var id = $"{topic}#{SpecDocs.Slug(m.Groups[1].Value)}";
                if (!ids.Contains(id))
                    problems.Add($"heading '{m.Groups[1].Value}' of {topic} is not in the search index");
            }
        }
        foreach (var s in SpecDocs.Sections.Where(s => s.Title != "Spec keys"))
            if (!ids.Contains("spec#" + s.Anchor)) problems.Add($"spec heading '{s.Title}' is not in the search index");
        foreach (var d in Corpus.Where(d => d.Parent is null && d.Kind is "doc" or "spec"))
        {
            // A table row of it, or any entry with the same command, counts: it opens the same text.
            var hits = Fresh.Ask(d.Title, 3).Hits;
            var found = hits.Select(h => h.Document.Id).ToList();
            if (!hits.Any(h => Answers(h.Document, d.Id)))
                problems.Add($"'{d.Title}' ({d.Id}) is not in the top 3 for its own title: {string.Join(", ", found)}");
            if (!Opens(d)) problems.Add($"'{d.Open}' does not open {d.Id}");
        }
        foreach (var d in Corpus.Where(d => d.Kind == "recipe" && !Glossary(d)))
        {
            if (d.Body.Split('\n').Count(l => l.Length > 0) < 2)
                problems.Add($"recipe {d.Title} has no header comment of at least 2 lines");
            else if (!Fresh.Ask(d.Body.Split('\n')[0], 3).Hits.Any(h => h.Document.Id == d.Id))
                problems.Add($"recipe {d.Title} is not in the top 3 for its first header line");
        }
        foreach (var d in Corpus.Where(
            d => (d.Kind is "warning" or "key" || d.Id.StartsWith("rules", StringComparison.Ordinal)) && !Glossary(d)))
            if (!Opens(d)) problems.Add($"'{d.Open}' does not open {d.Id}");
        // Exact names win: every spec key and every warning id, searched alone, gives an entry of that name first.
        foreach (var d in Corpus.Where(d => d.Kind is "warning" or "key" && !Glossary(d)))
            foreach (var n in d.Names)
                if (Fresh.Ask(n, 1).Hits is not [{ Document: { } first }, ..]
                    || !first.Names.Contains(n, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"'{n}' alone does not give an entry named {n} first");
        // Synonym words: a stem of 3 letters or less from a longer word meets unrelated words (logged -> log), and a
        // stop word is never searched.
        foreach (var w in SearchText.SynonymWords())
        {
            var stem = SearchText.Stem(w);
            if (stem.Length < 4 && w.Length > 4)
                problems.Add($"synonym '{w}' stems to '{stem}', which unrelated words share");
            if (SearchText.IsStopWord(w)) problems.Add($"synonym '{w}' is a stop word");
        }
        foreach (var rule in OmlDomainPack.Instance.Concepts)
            if (!ids.Contains(rule.TargetId))
                problems.Add(
                    $"glossary entry '{rule.Concept}' opens '{rule.TargetId}', which is not an id of the index");
        foreach (var p in problems) Console.WriteLine(p);
        if (problems.Count == 0)
            Console.WriteLine(
                $"ok: {Corpus.Count} entries; every heading is indexed, found by its title and opened by its command; every recipe has a header.");
        return problems.Count == 0 ? 0 : 1;
    }

    // True when the hit's command prints the part it was found in.
    static bool Opens(SearchDoc d)
    {
        var output = new StringWriter();
        var (previous, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(TextWriter.Null);
        int code;
        try
        {
            // The command as the launcher runs it: a merged form (`oml doc warning <id>`) becomes the command that runs
            // it.
            string[] args = ["oml", .. CliUsage.Normalize(Args(d.Open)[1..])];
            code = args[1] switch
            {
                "doc" => DocCommand.Run(args[2..]),
                "spec" => SpecCommand.Run(args[2..]),
                "explain-warning" => DocCommand.Warn(args[2..]),
                _ => 2,
            };
        }
        finally { Console.SetOut(previous); Console.SetError(previousError); }
        var text = output.ToString().Replace("\r\n", "\n");
        return code == 0 && d.Kind switch
        {
            "warning" => d.Names.Length == 0 || d.Names.All(n => text.Contains("`" + n + "`")),
            // The command prints a section, heading first: a key's own section, a row's section, or the entry itself.
            "key" => Heading(text) == Plain(d.Keys),
            _ => Heading(text) == (d.Parent is null ? d.Title : ById[d.Parent].Title),
        };
    }

    static bool Glossary(SearchDoc d) => d.Id.StartsWith("glossary:", StringComparison.Ordinal);

    static string Heading(string text) => Plain(Regex.Replace(text.Split('\n')[0], "^#+ ", ""));

    // The arguments of an open command: words, or one double-quoted text.
    static string[] Args(string command) =>
        Regex.Matches(command, "\"([^\"]*)\"|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToArray();

    // A hit answers an expected id when it is that entry, a row of that section, the section that holds that row, or
    // any entry with the same command (the command prints the expected part too).
    static bool Answers(SearchDocument hit, string expected) =>
        hit.Id == expected || hit.Parent == expected || expected.StartsWith(hit.Id + "/", StringComparison.Ordinal)
        || ById.TryGetValue(expected, out var e) && hit.Open.Length > 0
            && string.Equals(hit.Open, e.Open, StringComparison.OrdinalIgnoreCase);

    static Dictionary<string, SearchDoc>? byId;
    static Dictionary<string, SearchDoc> ById => byId ??= Corpus.ToDictionary(d => d.Id, StringComparer.Ordinal);

    // Maintainer view (`oml doc --search-terms "<text>"`): the normalized terms of a text, and the weighted terms a
    // query searches (its own terms, typo fixes from the doc index, synonyms). tests/search-check.ps1 checks
    // normalization with it.
    public static int Terms(string[] args)
    {
        var text = string.Join(" ", args);
        var result = new JsonObject
        {
            ["terms"] = new JsonArray(SearchText.Terms(text).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            ["query"] =
                new JsonObject(Index.AnalyzeQuery(text).WeightedTerms.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(Math.Round(p.Value, 2))))),
        };
        TerminalOutput.PrintNode(result);
        return 0;
    }

    // Maintainer listing (`oml doc --search-stems [min]`): the stems that several words of the docs share, one line
    // each (`stem: word count, word count`), for a person to review; tests/search-stems.txt holds the reviewed list.
    public static int Stems(string[] args)
    {
        var min =
            args.Length > 0 && int.TryParse(args[0], System.Globalization.CultureInfo.InvariantCulture, out var n) ? n
            : 3;
        foreach (var (term, words) in Vocabulary.Merges(min)) Console.WriteLine($"{term}: {string.Join(", ", words)}");
        return 0;
    }

    // Maintainer listing (`oml doc --search-list`): every entry's id, kind and title, for writing benchmark queries.
    public static int List()
    {
        foreach (var d in Corpus) Console.WriteLine($"{d.Id}	{d.Kind}	{d.Title}");
        foreach (var d in GlossaryEntries()) Console.WriteLine($"{d.Id}	{d.Kind}	{d.Title}");
        return 0;
    }

    // Maintainer benchmark (`oml doc --search-bench <bench.json> [--mode M] [--set S]`, tests/search-check.ps1): for
    // each query, the rank of the first hit whose id is one of the expected ids (or a row of an expected section).
    public static int Bench(string[] args)
    {
        try { return RunBench(args); }
        // A bad option value, a missing file, or a bench file of the wrong shape: a usage error, not a crash.
        catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException or IOException
            or JsonException
                                      or InvalidOperationException or NullReferenceException)
        { return Fail($"Search benchmark: {e.Message}"); }
    }

    // hybrid: the full engine plus the bundled model (a bench of the semantic search; "full" stays the words only).
    // gated: the words-only engine first, hybridOptions (words and meaning) for a weak result. False after printing the
    // reason.
    static bool TryMode(string mode, ref SearchOptions options, ref SearchOptions? hybridOptions)
    {
        if (mode == "gated")
        {
            options = SearchOptions.Mode("full", OmlDomainPack.Instance) with { ParseOperators = false };
            hybridOptions = options with { Embedder = SemanticModel.ForceEmbedder(), Fusion = SemanticModel.Fusion };
            if (hybridOptions.Embedder is null)
            {
                Fail(SemanticModel.Note ?? "No model for --mode gated.");
                return false;
            }
        }
        else if (mode == "hybrid")
        {
            options = SearchOptions.Mode("full", OmlDomainPack.Instance) with
            {
                Embedder = SemanticModel.ForceEmbedder(),
                Fusion = SemanticModel.Fusion,
                ParseOperators = false
            };
            if (options.Embedder is null) { Fail(SemanticModel.Note ?? "No model for --mode hybrid."); return false; }
        }
        else options = SearchOptions.Mode(mode, OmlDomainPack.Instance) with { ParseOperators = false };
        return true;
    }

    // Tuning: --set TitleWeight=3 (any public number of SearchOptions; for a switch, 0 or 1). It does not pick a
    // query set: the results name each query's set.
    static bool TrySet(string arg, ref SearchOptions options)
    {
        var pair = arg.Split('=');
        if (pair.Length != 2)
        {
            Fail(
                $"--set takes <Option>=<number> (a SearchOptions field, such as TitleWeight=3), not '{arg}'. Each result already names its query set.");
            return false;
        }
        var (key, value) = (pair[0], double.Parse(pair[1], System.Globalization.CultureInfo.InvariantCulture));
        var property =
            typeof(SearchOptions).GetProperty(key) is { PropertyType: var type } p
            && (type == typeof(bool) || type == typeof(double) || type == typeof(int)) ? p
            : throw new ArgumentException($"No search option {key}");
        options = options with { }; // a copy: the options are immutable, the setter is the init accessor
        property.SetValue(
            options,
            property.PropertyType == typeof(bool) ? value != 0 : property.PropertyType == typeof(int) ? (int)value
                : value);
        return true;
    }

    static readonly string[] BenchSets = ["tune", "held", "blind2", "blind3", "blind4", "commands"];

    static int RunBench(string[] args)
    {
        if (args.Length == 0)
            return Fail(
                "Usage: oml doc --search-bench <bench.json> [--mode full|synonyms|bm25f|bm25|grep|hybrid|gated] [--set <Option>=<number>]... [--misses]");
        var options = SearchCache.Options;
        var misses = args.Contains("--misses");
        SearchOptions? hybridOptions = null; // --mode gated: the words-only engine first, this one (words and meaning) for a weak result
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--mode" && i + 1 < args.Length)
            {
                if (!TryMode(args[++i], ref options, ref hybridOptions)) return 2;
            }
            else if (args[i] == "--set" && i + 1 < args.Length)
            {
                if (!TrySet(args[++i], ref options)) return 2;
            }
        }
        var bench =
            JsonNode.Parse(
                File.ReadAllText(args[0]),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;
        var build = System.Diagnostics.Stopwatch.StartNew();
        using var engine = SegmentSearchIndex.Build(SearchDoc.All(Corpus), options); // the first use of Corpus reads the embedded files; GlossaryDocs off leaves the glossary entries out

        var buildMs = build.ElapsedMilliseconds;
        build.Restart();
        using var hybridEngine =
            hybridOptions is null ? null : SegmentSearchIndex.Build(SearchDoc.All(Corpus), hybridOptions);
        var hybridBuildMs = build.ElapsedMilliseconds;
        var ids =
            Corpus.Select(d => d.Id).Concat(GlossaryEntries().Select(d => d.Id)).ToHashSet(StringComparer.Ordinal);
        var results = new JsonArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // { "tune": [...], "held": [...], "blind2": [...], "blind3": [...], "blind4": [...], "commands": [...] }: tune
        // is for tuning; held to blind4 were written blind; commands: plain requests a command answers.
        foreach (var (set, q) in BenchSets.SelectMany(set => (bench[set]?.AsArray() ?? []).Select(q => (set, q))))
        {
            var query = q!["q"]!.GetValue<string>();
            var expect = q["expect"]?.AsArray().Select(e => e!.GetValue<string>()).ToArray() ?? [];
            foreach (var e in expect) if (!ids.Contains(e))
                return Fail($"Benchmark query '{query}' expects '{e}', which is not an id of the index.");
            var one = System.Diagnostics.Stopwatch.StartNew();
            var found = engine.Ask(query, 10);
            var weakWords = found.Weak;
            var gated = hybridEngine is not null && (found.Hits.Count > 0 && found.Weak); // the gate: the words-only result is weak (no hit at all stays "no match")
            var searched = gated ? hybridEngine! : engine;
            if (gated) found = hybridEngine!.Ask(query, 10);
            var micros = one.Elapsed.TotalMicroseconds;
            var hits = found.Hits.ToList();
            var rank = hits.FindIndex(h => expect.Any(e => Answers(h.Document, e))) + 1;
            var row = new JsonObject
            {
                ["q"] = query,
                ["type"] = q["type"]?.GetValue<string>() ?? "plain",
                ["set"] = set,
                ["answerable"] = expect.Length > 0,
                ["rank"] = rank,
                ["weak"] = found.Weak, // what `oml doc --search` reports as weak
                ["s1"] = hits.Count > 0 ? hits[0].Score : 0,
                ["s2"] = hits.Count > 1 ? hits[1].Score : 0,
                ["cov"] = hits.Count > 0 ? Math.Round(searched.CoverageOf(hits[0].Document, query), 2) : 0,
            };
            if (hybridEngine is not null)
            {
                row["gated"] = gated;
                row["weakWords"] = weakWords;
                row["us"] = Math.Round(micros);
            }

            if (misses && rank != 1)
                row["top"] =
                    new JsonArray(hits.Take(3).Select(h => (JsonNode)JsonValue.Create(h.Document.Id)!).ToArray());
            results.Add(row);
        }
        var output = new JsonObject
        {
            ["buildMs"] = buildMs,
            ["hybridBuildMs"] = hybridEngine is null ? null : hybridBuildMs,
            ["ms"] = watch.ElapsedMilliseconds,
            ["queries"] = results.Count,
            ["results"] = results
        };
        TerminalOutput.PrintNode(output);
        return 0;
    }
}
