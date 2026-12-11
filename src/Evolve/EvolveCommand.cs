using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Memory;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OmlCli.Skills;

namespace OmlCli.Evolve;

// `oml learn`: oml learns from what happened, and a person decides. `report` reads local evidence and changes nothing;
// `propose` writes proposals (files under .oml/evolve and draft skills under .oml/skills), never a change; only
// `accept <id>` applies one (installs the skill, writes the memory records, or applies the patch), and `undo <id>`
// takes it back. `reject <id>` is remembered, so the same lines are not proposed again. No network, no model: the
// proposals are built from templates and the evidence they cite. Runs in the launcher, without Service Studio.
static class EvolveCommand
{
    public static readonly string[] ReadSubcommands = ["report", "show", "history"];

    public static int Run(string[] args)
    {
        args = Evidence.TakeNow(args);
        return CommandRunner.Run(() =>
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help" || args.Contains("--help")
                || args.Contains("-h"))
            {
                (args.Length == 0 ? Console.Error : Console.Out).WriteLine(CliUsage.For("learn"));
                return args.Length == 0 ? 2 : 0;
            }
            if (args[0] == "usage") return UsageLog.Summary(args[1..], "learn usage");
            var o = Opts.Parse(args[1..]);
            return args[0] switch
            {
                "report" => Report(o),
                "propose" => Propose(o),
                "show" => Show(o),
                "accept" => Accept(o),
                "reject" => Reject(o),
                "history" => History(o),
                "undo" => Undo(o),
                _ => throw new CommandException($"Unknown evolve command '{args[0]}'.", 2, "Run 'oml learn --help'."),
            };
        }, CommandFailure.Files("Cannot read or write the evolve files: "));
    }

    // The options of one learn command; --file, --check and --review are paths and become absolute.
    sealed class Opts(ParsedOptions parsed)
    {
        public List<string> Words => parsed.Words;
        public List<string> Files { get; } = [.. parsed.All("--file").Select(Path.GetFullPath)];
        public List<string> Checks { get; } = [.. parsed.All("--check", "--review").Select(Path.GetFullPath)];
        public bool Maintainer => parsed.Has("--maintainer");
        public string? Get(string name) => parsed.Get(name);
        public string Folder => Path.GetFullPath(Get("--dir") ?? ".");

        public static Opts Parse(string[] args) => new(OptionReader.Read(args,
            ["--file", "--check", "--review", "--dir", "--since", "--md", "--repo", "--why"], ["--maintainer"],
            "Run 'oml learn --help'.", a => CliUsage.UnknownOption("learn", a)));
    }

    // State: .oml/evolve/state.json in the project folder

    static string EvolveDir(string folder) => Path.Combine(folder, ".oml", "evolve");
    static string StatePath(string folder) => Path.Combine(EvolveDir(folder), "state.json");

    static JsonObject LoadState(string folder)
    {
        var path = StatePath(folder);
        JsonObject state;
        try
        {
            state = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            throw new CommandException(
                $"{path} is not valid JSON. It was changed outside oml; restore it, or move it away to start again.",
                1);
        }
        state["proposals"] ??= new JsonObject();
        state["rejected"] ??= new JsonObject();
        state["accepted"] ??= new JsonArray();
        return state;
    }

    static void SaveState(string folder, JsonObject state)
    {
        Directory.CreateDirectory(EvolveDir(folder));
        var path = StatePath(folder);
        var temp = path + ".tmp";
        File.WriteAllText(temp, state.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    static JsonObject Proposals(JsonObject state) => (JsonObject)state["proposals"]!;
    static JsonArray Accepted(JsonObject state) => (JsonArray)state["accepted"]!;

    static JsonObject Find(JsonObject state, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new CommandException("Give one proposal id, such as e3fa2c1.", 2, "List them with: oml learn show");
        return Proposals(state)[id] as JsonObject
            ?? throw new CommandException($"No proposal {id}.", 1, "List them with: oml learn show");
    }

    static string Now() => Evidence.Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    static List<string> LogFiles(Opts o)
    {
        foreach (var f in o.Files) if (!File.Exists(f)) throw new CommandException($"No usage log at {f}.", 2);
        if (o.Files.Count > 0) return o.Files;
        return Evidence.DefaultFile() is { } file ? [file]
            : throw new CommandException(
                "No usage log yet. oml adds one line per command (unless usage.log is off); use it for a while.", 1,
                "Or give a log file with --file <usage.jsonl>.");
    }

    static DateTime? Since(Opts o) => o.Get("--since") is not { } s ? null
        : DateTime.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d
        : throw new CommandException("--since takes a date such as 2026-10-01.", 2);

    static (EvolveAnalysis Analysis, JsonObject Report) Analyze(Opts o, JsonObject state)
    {
        foreach (var c in o.Checks) if (!File.Exists(c)) throw new CommandException($"Report not found: {c}", 2);
        var a = EvolveAnalysis.Build(LogFiles(o), Since(o), o.Folder, o.Checks);
        return (a, a.Report(a.Effects(Accepted(state))));
    }

    static int Report(Opts o)
    {
        if (o.Words.Count > 0)
            throw new CommandException($"Unexpected '{o.Words[0]}'.", 2,
                "Usage: oml learn report [--since <date>] [--file <usage.jsonl>]");
        var (_, report) = Analyze(o, LoadState(o.Folder));
        if (o.Get("--md") is { } md)
        {
            File.WriteAllText(Path.GetFullPath(md), EvolveAnalysis.Markdown(report));
            report["md"] = Path.GetFullPath(md);
        }
        TerminalOutput.PrintNode(report);
        return 0;
    }

    static HashSet<string> Closed(JsonObject state)
    {
        var closed = new HashSet<string>(((JsonObject)state["rejected"]!).Select(kv => kv.Key), StringComparer.Ordinal);
        foreach (var a in Accepted(state).OfType<JsonObject>().Where(a => a["undoneAt"] is null))
            foreach (var key in a["keys"] as JsonArray ?? []) closed.Add(key!.GetValue<string>());
        return closed;
    }

    static int Propose(Opts o)
    {
        if (o.Words.Count > 0)
            throw new CommandException($"Unexpected '{o.Words[0]}'.", 2,
                "Usage: oml learn propose [--maintainer] [--since <date>] [--file <usage.jsonl>]...");
        var folder = o.Folder;
        var state = LoadState(folder);
        var (analysis, report) = Analyze(o, state);
        var stamp = Evidence.Now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var runDir = Path.Combine(EvolveDir(folder), stamp);
        for (var n = 2; Directory.Exists(runDir); n++) runDir = Path.Combine(EvolveDir(folder), stamp + "-" + n);
        var repo = o.Maintainer ? Path.GetFullPath(o.Get("--repo") ?? ".") : null;
        var made = EvolveProposals.Make(analysis, folder, o.Maintainer, repo, Closed(state), runDir);

        Directory.CreateDirectory(runDir);
        foreach (var (path, content) in made.Files)
        {
            if (EvolveProposals.IsRules(path)) throw new InvalidOperationException("never write rules.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        // Proposals of earlier runs that this run did not make again are superseded: the evidence changed.
        var all = Proposals(state);
        var ids = made.Proposals.OfType<JsonObject>().Select(p => p["id"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (id, node) in all.ToList())
            if (node is JsonObject p && p["status"]?.GetValue<string>() == "open" && !ids.Contains(id)
                && p["level"]?.GetValue<string>() == (o.Maintainer ? "product" : "project"))
                p["status"] = "superseded";
        foreach (var p in made.Proposals.OfType<JsonObject>())
        {
            var id = p["id"]!.GetValue<string>();
            p["created"] = Now();
            p["run"] = runDir;
            all[id] = p.DeepClone();
        }
        SaveState(folder, state);
        File.WriteAllText(Path.Combine(runDir, "report.json"), report.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        File.WriteAllText(Path.Combine(runDir, "proposals.json"),
            new JsonObject
            {
                ["proposals"] = made.Proposals.DeepClone(),
                ["flags"] = made.Flags.DeepClone()
            }.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        File.WriteAllText(Path.Combine(runDir, "report.md"),
            EvolveAnalysis.Markdown(report, made.Proposals, made.Flags));
        TerminalOutput.PrintNode(new JsonObject
        {
            ["run"] = runDir,
            ["proposals"] = new JsonArray(made.Proposals.OfType<JsonObject>().Select(Summary).ToArray()),
            ["flags"] = made.Flags.DeepClone(),
            ["md"] = Path.Combine(runDir, "report.md"),
            ["hint"] = made.Proposals.Count == 0 ? "Nothing to propose from this evidence."
                : "Proposals only. A person reads each one (oml learn show <id>) and runs oml learn accept <id> or reject <id>. An agent never accepts on the user's behalf.",
        });
        return 0;
    }

    static JsonNode Summary(JsonObject p) => new JsonObject
    {
        ["id"] = p["id"]!.DeepClone(),
        ["kind"] = p["kind"]!.DeepClone(),
        ["title"] = p["title"]!.DeepClone(),
        ["status"] = p["status"]!.DeepClone(),
        ["lines"] = (p["lines"] as JsonArray)?.Count ?? 0,
        ["target"] = p["target"]!.DeepClone(),
        ["accept"] = p["accept"]!.DeepClone(),
    };

    static int Show(Opts o)
    {
        var state = LoadState(o.Folder);
        if (o.Words.Count == 1)
        {
            TerminalOutput.PrintNode(Find(state, o.Words[0]).DeepClone());
            return 0;
        }
        if (o.Words.Count > 1)
            throw new CommandException("Give at most one proposal id.", 2, "Usage: oml learn show [<id>]");
        var open = Proposals(state).Select(kv => kv.Value as JsonObject)
            .Where(p => p?["status"]?.GetValue<string>() == "open").ToList();
        TerminalOutput.PrintNode(new JsonObject
        {
            ["folder"] = EvolveDir(o.Folder),
            // Full proposals, so the dashboard can show the evidence and the diff without another call.
            ["proposals"] = new JsonArray(open.Select(p => (JsonNode)p!.DeepClone()).ToArray()),
            ["hint"] = open.Count == 0 ? "No open proposals. Run 'oml learn propose'."
                : "A person accepts: oml learn accept <id>, or rejects: oml learn reject <id> --why \"<reason>\".",
        });
        return 0;
    }

    static int Reject(Opts o)
    {
        if (o.Words.Count != 1)
            throw new CommandException("Give one proposal id.", 2, "Usage: oml learn reject <id> [--why <text>]");
        var folder = o.Folder;
        var state = LoadState(folder);
        var p = Find(state, o.Words[0]);
        if (p["status"]?.GetValue<string>() is "accepted")
            throw new CommandException($"Proposal {o.Words[0]} is accepted. Undo it first: oml learn undo {o.Words[0]}",
                1);
        var why = MemoryFormat.Sanitize(o.Get("--why") ?? "");
        if (MemorySecrets.Find(why) is { } secret)
            throw new CommandException($"--why holds what looks like a {secret}. Nothing was written.", 2);
        var rejected = (JsonObject)state["rejected"]!;
        foreach (var key in (p["lines"] as JsonArray ?? []).Select(l => l!["key"]!.GetValue<string>()))
            rejected[key] =
                new JsonObject { ["id"] = o.Words[0], ["why"] = why.Length == 0 ? null : why, ["at"] = Now() };
        p["status"] = "rejected";
        p["rejectedAt"] = Now();
        if (why.Length > 0) p["why"] = why;
        SaveState(folder, state);
        TerminalOutput.PrintObject(
            new
            {
                rejected = o.Words[0],
                lines = (p["lines"] as JsonArray)?.Count ?? 0,
                hint = "These lines are not proposed again."
            });
        return 0;
    }

    static int Accept(Opts o)
    {
        if (o.Words.Count != 1) throw new CommandException("Give one proposal id.", 2, "Usage: oml learn accept <id>");
        var folder = o.Folder;
        var id = o.Words[0];
        var state = LoadState(folder);
        var p = Find(state, id);
        var status = p["status"]?.GetValue<string>();
        if (status != "open")
            throw new CommandException($"Proposal {id} is {status}; only an open proposal can be accepted.", 1,
                "Run 'oml learn propose' for current proposals.");
        var apply = (JsonObject)p["apply"]!;
        var undo = new JsonObject();
        object result = p["kind"]!.GetValue<string>() switch
        {
            "memory" => AcceptMemory(folder, id, apply, undo),
            "skill" => AcceptSkill(folder, id, apply, undo),
            "patch" => AcceptPatch(folder, id, apply, undo),
            _ => throw new CommandException($"Proposal {id} has an unknown kind.", 1),
        };
        p["status"] = "accepted";
        p["acceptedAt"] = Now();
        Accepted(state).Add(new JsonObject
        {
            ["id"] = id,
            ["title"] = p["title"]!.DeepClone(),
            ["kind"] = p["kind"]!.DeepClone(),
            ["at"] = Now(),
            ["commands"] = p["commands"]!.DeepClone(),
            ["keys"] = new JsonArray((p["lines"] as JsonArray ?? [])
                .Select(l => (JsonNode)JsonValue.Create(l!["key"]!.GetValue<string>())!).ToArray()),
            ["undo"] = undo,
        });
        SaveState(folder, state);
        TerminalOutput.PrintObject(result);
        return 0;
    }

    static object AcceptMemory(string folder, string id, JsonObject apply, JsonObject undo)
    {
        var ids = new JsonArray();
        foreach (var r in (JsonArray)apply["records"]!)
        {
            var args = new List<string> { "add", r!["text"]!.GetValue<string>(), "--kind",
                r["kind"]!.GetValue<string>(), "--why", r["why"]!.GetValue<string>(), "--tags", "evolve", "--src",
                "evolve", "--dir", folder };
            if (r["module"] is JsonValue m) args.AddRange(["--module", m.GetValue<string>()]);
            var (code, output) = Captured(() => MemoryCommand.Run([.. args]));
            if (code != 0 || output?["id"] is not JsonValue rid)
                throw new CommandException("oml memory add refused the record: "
                    + (output?["error"]?.GetValue<string>() ?? "no output"), 1, output?["hint"]?.GetValue<string>());
            ids.Add(rid.GetValue<int>());
        }
        undo["records"] = ids;
        return new { accepted = id, records = ids.Select(x => x!.GetValue<int>()).ToArray() };
    }

    static object AcceptSkill(string folder, string id, JsonObject apply, JsonObject undo)
    {
        var name = apply["skill"]!.GetValue<string>();
        var draft = apply["draft"]!.GetValue<string>();
        if (!File.Exists(draft))
            throw new CommandException($"The draft {draft} is gone. Run 'oml learn propose' again.", 1);
        string? backup = null;
        if (CompanySkills.Installed().TryGetValue(name, out var installed))
        {
            backup = Path.Combine(EvolveDir(folder), "backup", $"{id}-{name}.md");
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(installed, backup, overwrite: true);
        }
        var (code, output) = Captured(() => CompanySkills.Run(["add", draft, "--force"]));
        if (code != 0)
            throw new CommandException("oml skills add refused the draft: "
                + (output?["error"]?.GetValue<string>() ?? "no output"), 1, "Fix the draft file, then accept again.");
        undo["skill"] = name;
        undo["backup"] = backup;
        return new
        {
            accepted = id,
            skill = name,
            file = output?["file"]?.GetValue<string>(),
            open = $"oml doc {name}"
        };
    }

    static object AcceptPatch(string folder, string id, JsonObject apply, JsonObject undo)
    {
        var file = apply["file"]!.GetValue<string>();
        if (EvolveProposals.IsRules(file)) throw new CommandException("A proposal never changes rules.md.", 2);
        if (!File.Exists(file)) throw new CommandException($"File not found: {file}", 1);
        var before = File.ReadAllText(file);
        var lines = ((JsonArray)apply["insert"]!).Select(x => x!.GetValue<string>()).ToList();
        if (lines.All(l => before.Contains(l, StringComparison.Ordinal)))
            throw new CommandException($"{Path.GetFileName(file)} has these lines already.", 1);
        var after = EvolveProposals.InsertUnder(before, apply["heading"]!.GetValue<string>(), lines);
        if (before.Contains("\r\n")) after = after.Replace("\n", "\r\n");
        var backup = Path.Combine(EvolveDir(folder), "backup", $"{id}-{Path.GetFileName(file)}");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllText(backup, before);
        File.WriteAllText(file, after);
        undo["file"] = file;
        undo["backup"] = backup;
        undo["after"] = Hash(after);
        undo["insert"] = new JsonArray(lines.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray());
        return new { accepted = id, file, lines = lines.Count };
    }

    static int Undo(Opts o)
    {
        if (o.Words.Count != 1) throw new CommandException("Give one proposal id.", 2, "Usage: oml learn undo <id>");
        var folder = o.Folder;
        var id = o.Words[0];
        var state = LoadState(folder);
        var entry = Accepted(state).OfType<JsonObject>()
            .LastOrDefault(a => a["id"]?.GetValue<string>() == id && a["undoneAt"] is null)
            ?? throw new CommandException($"Proposal {id} is not accepted, or was undone already.", 1,
                "See: oml learn history");
        var undo = (JsonObject)entry["undo"]!;
        object result;
        switch (entry["kind"]!.GetValue<string>())
        {
            case "memory":
            {
                var retracted = new List<int>();
                foreach (var rid in (JsonArray)undo["records"]!)
                {
                    var recordId = rid!.GetValue<int>();
                    var (code, output) =
                        Captured(() =>
                            MemoryCommand.Run(
                                ["retract", recordId.ToString(CultureInfo.InvariantCulture), "--why",
                                    $"undone with oml learn undo {id}", "--src", "evolve", "--dir", folder]));
                    if (code != 0 && output?["error"]?.GetValue<string>() is { } error
                        && !error.Contains("already", StringComparison.Ordinal))
                        throw new CommandException("oml memory retract failed: " + error, 1);
                    retracted.Add(recordId);
                }
                result = new { undone = id, retracted };
                break;
            }
            case "skill":
            {
                var name = undo["skill"]!.GetValue<string>();
                if (CompanySkills.Installed().ContainsKey(name)) Captured(() => CompanySkills.Run(["remove", name]));
                if (undo["backup"]?.GetValue<string>() is { } backup && File.Exists(backup))
                    Captured(() => CompanySkills.Run(["add", backup, "--force"]));
                result = new { undone = id, skill = name, restored = undo["backup"] is not null };
                break;
            }
            case "patch":
            {
                var file = undo["file"]!.GetValue<string>();
                var now = File.ReadAllText(file);
                if (Hash(now) == undo["after"]!.GetValue<string>())
                    File.WriteAllText(file, File.ReadAllText(undo["backup"]!.GetValue<string>()));
                else
                {
                    // The file changed since: take out only the inserted lines, when they are still there together.
                    var nl = now.Contains("\r\n") ? "\r\n" : "\n";
                    var block = string.Join(nl, ((JsonArray)undo["insert"]!).Select(x => x!.GetValue<string>())) + nl;
                    if (!now.Contains(block, StringComparison.Ordinal))
                        throw new CommandException(
                            $"{Path.GetFileName(file)} changed since the proposal was accepted, and the added lines are not there as they were. Remove them by hand.",
                            1);
                    File.WriteAllText(file, now.Replace(block, "", StringComparison.Ordinal));
                }
                result = new { undone = id, file };
                break;
            }
            default: throw new CommandException($"Proposal {id} has an unknown kind.", 1);
        }
        entry["undoneAt"] = Now();
        if (Proposals(state)[id] is JsonObject p) p["status"] = "undone";
        SaveState(folder, state);
        TerminalOutput.PrintObject(result);
        return 0;
    }

    static int History(Opts o)
    {
        var state = LoadState(o.Folder);
        var accepted = Accepted(state);
        JsonArray? effects = null;
        if (o.Files.Count > 0 || Evidence.DefaultFile() is not null)
            effects = EvolveAnalysis.Build(LogFiles(o), null, o.Folder, []).Effects(accepted);
        TerminalOutput.PrintNode(new JsonObject
        {
            ["accepted"] = new JsonArray(accepted.OfType<JsonObject>().Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a["id"]!.DeepClone(),
                ["title"] = a["title"]!.DeepClone(),
                ["kind"] = a["kind"]!.DeepClone(),
                ["at"] = a["at"]!.DeepClone(),
                ["undoneAt"] = a["undoneAt"]?.DeepClone(),
                ["effect"] = effects?.OfType<JsonObject>()
                    .FirstOrDefault(e => e["id"]?.GetValue<string>() == a["id"]!.GetValue<string>())?.DeepClone(),
                ["undo"] = a["undoneAt"] is null ? $"oml learn undo {a["id"]}" : null,
            }).ToArray()),
            ["rejected"] = ((JsonObject)state["rejected"]!).Count,
        });
        return 0;
    }

    static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))))
        .ToLowerInvariant()[..16];

    // Runs another oml command of the launcher and reads its JSON, without printing it.
    static (int Code, JsonNode? Output) Captured(Func<int> run)
    {
        var (previous, previousRun) = (Console.Out, TerminalOutput.InRun);
        var sw = new StringWriter();
        Console.SetOut(sw);
        TerminalOutput.InRun = true; // machine JSON, never the human view
        int code;
        try { code = run(); }
        finally { Console.SetOut(previous); TerminalOutput.InRun = previousRun; }
        // A command that printed text, not JSON, gives a null json.
        return (code, JsonText.TryParse(sw.ToString()));
    }
}
