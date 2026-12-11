using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Migrate;

// `oml migrate plan <old.oml> --name <New> [--in <folder|file.oml>]... [--out <folder>]`, `oml migrate status <old.oml>
// <new.oml>` and `oml migrate check <old.oml> <new.oml>` (MigrateCheck.cs):
// the preparation of a Traditional Web module's move to a new Reactive module. It runs in the launcher and starts oml
// as a child process for the Core commands it needs (inspect, header, describe), so the decisions below are pure
// functions of their JSON (Build, ProducerMap, EntityWrites, Compare), tested in tests/OmlCli.Tests/Migrate. Nothing
// outside --out is written; the old module is never touched. The generated specs are applied by the existing `oml
// apply`.
static partial class Migrate
{
    sealed class Refusal(string message, string? hint = null, int code = 2) : Exception(message)
    {
        public string? Hint =
        hint; public int Code = code;
    }

    public static int Run(string[] args)
    {
        // commands.migrate (ProjectConfig.Gate)
        if (ProjectConfig.Refuse(["migrate", .. args]) is { } refused) return refused;
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(CliUsage.For("migrate"));
            return args.Length == 0 ? 2 : 0;
        }
        try
        {
            return args[0] switch
            {
                "plan" => Plan(args[1..]),
                "status" => Status(args[1..]),
                "check" => CheckCommand(args[1..]),
                _ => throw new Refusal(
                    $"Unknown migrate command '{args[0]}'.",
                    "Usage: " + CliUsage.For("migrate").Replace("\r", "").Replace("\n", " | ")),
            };
        }
        catch (Refusal r) { TerminalOutput.PrintObject(new { error = r.Message, hint = r.Hint }); return r.Code; }
    }

    static readonly Regex ModuleName = new("^[A-Za-z][A-Za-z0-9_]{0,49}$", RegexOptions.CultureInvariant);
    static JsonSerializerOptions Indented => JsonOutput.RelaxedIndented;

    static int Plan(string[] a)
    {
        string? old = null, name = null, outDir = null, template = null;
        var copyExposed = false; // exposed REST and SOAP stay unless the person asks for a copy
        var inputs = new List<string>();
        // a Traditional producer -> the Reactive module it was migrated to
        var migrated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < a.Length; i++)
            switch (a[i])
            {
                case "--name" when i + 1 < a.Length: name = a[++i]; break;
                case "--in" when i + 1 < a.Length: inputs.Add(Path.GetFullPath(a[++i])); break;
                case "--out" when i + 1 < a.Length: outDir = Path.GetFullPath(a[++i]); break;
                case "--template" when i + 1 < a.Length: template = Path.GetFullPath(a[++i]); break;
                case "--copy-exposed": copyExposed = true; break;
                case "--migrated" when i + 1 < a.Length:
                    if (a[++i].Split('=') is not [var from, var to] || !ModuleName.IsMatch(from)
                        || !ModuleName.IsMatch(to))
                        throw new Refusal(
                            $"--migrated {a[i]}: give <OldProducer>=<NewProducer>, two module names.",
                            "The new producer's .oml must be under --in.");
                    migrated[from] = to; break;
                case var o when o.StartsWith("--", StringComparison.Ordinal):
                    throw new Refusal(
                        $"Unknown or incomplete option {o}.{CliUsage.DidYouMean("migrate plan", o)}",
                        "Usage: " + CliUsage.For("migrate").Split('\n')[0].Trim());
                default:
                    if (old is not null)
                        throw new Refusal($"Unexpected argument {a[i]}: migrate plan takes one old module.");
                    old = a[i];
                    break;
            }
        // Every refusal that needs no module comes before the first child process.
        if (old is null)
            throw new Refusal("migrate plan needs the old module: oml migrate plan <old.oml> --name <NewModule>.");
        old = Path.GetFullPath(old);
        if (!File.Exists(old)) throw new Refusal($"{old} does not exist.");
        if (name is null)
            throw new Refusal("migrate plan needs --name <NewModule>, the name of the new Reactive module.");
        if (!ModuleName.IsMatch(name))
            throw new Refusal(
                $"--name {name}: use letters, digits and underscores, starting with a letter (up to 50).");
        foreach (var input in inputs)
            if (!Directory.Exists(input)
                && !(File.Exists(input) && Path.GetExtension(input).Equals(".oml", StringComparison.OrdinalIgnoreCase)))
                throw new Refusal($"--in {input}: not a folder or an .oml file.");
        if (template is not null
            && !(File.Exists(template)
            && Path.GetExtension(template).Equals(".oml", StringComparison.OrdinalIgnoreCase)))
            throw new Refusal(
                $"--template {template}: not an .oml file.",
                "Give a Reactive template module file (see oml new --templates).");
        outDir ??= Path.Combine(Environment.CurrentDirectory, "migrate", name);
        if (File.Exists(outDir) || Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            throw new Refusal(
                $"{outDir} exists and is not empty.",
                "migrate plan never writes into a folder that has files: choose another --out.");

        var inspect = Child("inspect", old);
        if (!IsTraditional(inspect))
            throw new Refusal(
                $"{Path.GetFileName(old)} is a {S(inspect, "kind")} module: oml migrate takes a Traditional Web module (kind WebResponsive or Web...).");
        if (string.Equals(S(inspect, "name"), name, StringComparison.OrdinalIgnoreCase))
            throw new Refusal($"--name {name} is the name of the old module: the new module needs another name.");

        // Producer files: one header call for every .oml found under --in.
        var files =
            inputs.SelectMany(
                i => Directory.Exists(i) ? Directory.EnumerateFiles(i, "*.oml", SearchOption.AllDirectories) : [i])
            .Select(Path.GetFullPath).Where(f => !f.Equals(old, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var header = ProducerHeaders(files);
        var (map, producerNotes) = ProducerMap(header, S(inspect, "name") ?? "");
        var reactive = ReactiveProducers(header);
        foreach (var (from, to) in migrated)
            if (!reactive.ContainsKey(to))
                throw new Refusal(
                    $"--migrated {from}={to}: no Reactive module {to} was found under --in.",
                    "Give the folder or the .oml of the migrated producer with --in.");

        // The whole plan is decided by pure code over what the child processes print (Assemble); only the files are
        // written here. The project configuration (.oml/oml-config.json) chooses what the plan does:
        // migrate.serverStore, mergeServerCalls, copyExposed. Read as every decision is (ProjectConfig.Concern): each
        // only when every project the line concerns has it on.
        var config = ProjectConfig.ConcernOf(["migrate", .. a]);
        var plan =
            Assemble(
                old,
                name,
                outDir,
                inspect,
                map,
                producerNotes,
                template,
                (args, stdin) => Child(args, tolerateFailure: true, stdin: stdin),
            copyExposed: copyExposed
                || config.AllOn("migrate.copyExposed"), serverStore: config.AllOn(
                    "migrate.serverStore"), mergeServerCalls: config.AllOn("migrate.mergeServerCalls"),
            reactive: reactive, migrated: migrated);
        WritePlanFiles(outDir, plan.Files);
        TerminalOutput.PrintNode(plan.Output);
        return 0;
    }

    // One header call per chunk of files (a command line has a length limit); the chunks are independent child
    // processes: they run together and are read back in order.
    static JsonArray ProducerHeaders(List<string> files)
    {
        var header = new JsonArray();
        var headerChunks = new List<string[]>();
        for (var at = 0; at < files.Count;)
        {
            var chunk = new List<string>(); var size = 0;
            while (at < files.Count && (chunk.Count == 0 || size + files[at].Length < 24000))
            {
                size += files[at].Length + 3;
                chunk.Add(files[at++]);
            }
            headerChunks.Add([.. chunk]);
        }
        foreach (var h in InOrder(
            headerChunks.Select(c => (Func<JsonNode>)(() => Child(["header", .. c], tolerateFailure: true))).ToArray()))
            if (h is JsonArray list) foreach (var e in list.ToArray())
            {
                list.Remove(e);
                header.Add(e);
            }
            else header.Add(h);
        return header;
    }

    static void WritePlanFiles(string outDir, IEnumerable<(string file, string text)> files)
    {
        Directory.CreateDirectory(outDir);
        foreach (var (file, text) in files)
        {
            var path = Path.Combine(outDir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew); // never overwrites
            stream.Write(new UTF8Encoding(false).GetBytes(text));
        }
    }

    static int Status(string[] a)
    {
        var files = new List<string>(); string? plan = null;
        for (var i = 0; i < a.Length; i++)
            if (a[i] == "--plan" && i + 1 < a.Length) plan = a[++i];
            else if (a[i].StartsWith("--", StringComparison.Ordinal))
                throw new Refusal(
                    $"Unknown or incomplete option {a[i]}.{CliUsage.DidYouMean("migrate status", a[i])}",
                    "Usage: " + CliUsage.For("migrate").Split('\n')[1].Trim());
            else files.Add(a[i]);
        if (files.Count != 2)
            throw new Refusal(
                "migrate status takes two modules: oml migrate status <old.oml> <new.oml> [--plan <folder>].");
        foreach (var f in files) if (!File.Exists(f)) throw new Refusal($"{Path.GetFullPath(f)} does not exist.");
        JsonNode? planJson = null;
        if (plan is not null)
        {
            var planFile = Path.Combine(Path.GetFullPath(plan), "plan.json");
            if (!File.Exists(planFile))
                throw new Refusal(
                    $"--plan {plan}: no plan.json in that folder.", "Give the --out folder of oml migrate plan.");
            try { planJson = JsonNode.Parse(File.ReadAllText(planFile)); }
            catch (JsonException e)
            {
                throw new Refusal($"{planFile} is not valid JSON: {e.Message}");
            }
        }
        var both =
            InOrder(
                () => Child("inspect", Path.GetFullPath(files[1])), () => Child("inspect", Path.GetFullPath(files[0])));
        var newInspect = both[0];
        var result = Compare(both[1], newInspect);
        if (planJson is not null)
        {
            var p = ScreenProgress(planJson, newInspect);
            result["screensProgress"] = p;
            result["progress"] = result["progress"] + "; " + p["line"];
        }
        TerminalOutput.PrintNode(result);
        return 0;
    }

    // Runs independent child calls together and returns their results in the order given. When more than one fails, the
    // first in that order is thrown, the one a serial run would have thrown (every call is waited for, so no child is
    // left running).
    static T[] InOrder<T>(params Func<T>[] work)
    {
        if (work.Length < 2) return [.. work.Select(w => w())];
        var tasks = work.Select(w => Task.Run(w)).ToArray();
        // every task is waited for; the first failure in order is thrown by GetResult below
        try { Task.WaitAll(tasks); } catch (AggregateException) { }
        return [.. tasks.Select(t => t.GetAwaiter().GetResult())];
    }

    // Starts oml with these arguments and returns its JSON output. A failed command with JSON output is returned as it
    // is when tolerated (header and describe print per-file or per-element errors); anything else is one refusal with
    // what oml said.
    static JsonNode Child(string command, string file) => Child([command, file]);
    static JsonNode Child(string[] args, bool tolerateFailure = false, string? stdin = null)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            RedirectStandardInput = stdin is not null,
            StandardInputEncoding = stdin is null ? null : new UTF8Encoding(false)
        };
        foreach (var x in args) info.ArgumentList.Add(x);
        info.ArgumentList.Add("--json");   // read by this command, whatever output.format says
        info.ArgumentList.Add(UsageLog.SuppressOption);   // the parent command is logged once
        using var p = Process.Start(info) ?? throw new Refusal("Could not start oml.", code: 1);
        var err = p.StandardError.ReadToEndAsync();
        if (stdin is not null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        JsonNode? node = null;
        // not JSON: node stays null and the failure below says what oml printed
        try { node = JsonNode.Parse(text); } catch (JsonException) { }
        var message = node is JsonObject o && o["error"] is JsonNode e ? e.ToString() : null;
        if (node is null || p.ExitCode != 0 && (!tolerateFailure || message is not null))
        {
            var said = message ?? (text.Trim().Length > 0 ? text.Trim() : err.Result.Trim());
            throw new Refusal(
                $"oml {string.Join(' ', args.Take(2).Select(x => Path.GetFileName(x)))} failed: {said}",
                "Fix this and run the command again; a migrate plan writes nothing until every call has worked.",
                1);
        }
        return node;
    }

    // oml describe with several names in one process (a long list in a few); returns name -> text, and says in notes
    // what did not describe.
    static Dictionary<string, string> Describe(
        Func<string[], string?, JsonNode> run,
        string file,
        List<(string query, string name)> names,
        List<string> notes,
        params string[] extra)
    {
        var texts = new Dictionary<string, string>();
        var chunks = new List<List<(string query, string name)>>();
        for (var at = 0; at < names.Count; at += 150) chunks.Add(names.Skip(at).Take(150).ToList());
        // One process per chunk, run together; the entries are read back in chunk order.
        var results = InOrder(chunks.Select(chunk => (Func<JsonNode>)(() =>
        {
            var args = new List<string> { "describe", file };
            args.AddRange(chunk.Select(n => n.query));
            args.AddRange(extra);
            return run([.. args], null);
        })).ToArray());
        for (var i = 0; i < chunks.Count; i++)
            foreach (var (n, entry) in Pair(results[i], chunks[i].Select(c => c.query).ToList()))
                if (S(entry, "text") is { } text) texts[n] = text.TrimEnd() + "\n";
                else
                {
                    texts[n] = $"(describe failed: {S(entry, "error") ?? "no text"})\n";
                    notes.Add($"oml describe could not read {n}: {S(entry, "error") ?? "no text"}");
                }
        return texts;
    }

}
