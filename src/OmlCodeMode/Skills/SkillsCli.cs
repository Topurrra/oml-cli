using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Records;

namespace OmlCodeMode.Skills;

/// <summary>Host-side `skills` command: list, show, add, save, remove. The guest has no way to reach any of
/// this.</summary>
public static class SkillsCli
{
    private const string Usage =
        "Usage: omlcodemode skills list [--json] | show <name> [--json] | add <name> --file <skill.py> --description \"text\" [--notes <file>] [--force] | save <name> --from <executionId> --description \"text\" [--force] | remove <name>";

    private static readonly UTF8Encoding Utf8 = new(false);

    public static int Run(string home, string[] args, bool json, TextWriter output, string? sharedDir = null)
    {
        if (args.Length == 0)
        {
            throw CodemodeException.UsageError("Missing skills subcommand.", Usage);
        }

        var store = new SkillStore(SkillStore.DefaultDir(home), sharedDir);
        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        switch (sub)
        {
            case "list":
                {
                    NoArgs(rest);
                    var list = store.List();
                    if (json)
                    {
                        output.WriteLine(JsonSerializer.Serialize(list, CoreJsonContext.Default.SkillInfoArray));
                    }
                    else
                    {
                        foreach (var s in list)
                        {
                            var mark = s.Shared == true ? " (shared)" : "";
                            output.WriteLine(
                                s.Description.Length == 0 ? s.Name + mark : $"{s.Name}{mark}  {s.Description}");
                        }
                    }

                    return ExitCodes.Ok;
                }

            case "show":
                {
                    var name = OneName(rest, "show");
                    var d = store.Show(name);
                    if (json)
                    {
                        output.WriteLine(JsonSerializer.Serialize(d, CoreJsonContext.Default.SkillDetail));
                    }
                    else
                    {
                        output.WriteLine(d.Notes.TrimEnd());
                        output.WriteLine();
                        output.WriteLine($"--- skill.py (sha256 {d.Sha256}) ---");
                        output.WriteLine(d.Source.TrimEnd());
                    }

                    return ExitCodes.Ok;
                }

            case "add":
                {
                    var o = Parse(rest, "add");
                    if (o.File is null)
                    {
                        throw CodemodeException.UsageError(
                            "Missing --file.", "Add --file <skill.py>, the Python file with the skill's functions.");
                    }

                    if (!File.Exists(o.File))
                    {
                        throw CodemodeException.UsageError(
                            $"Skill file not found: {o.File}", "Check the path of --file.");
                    }

                    var r =
                        store.Add(o.Name, File.ReadAllText(o.File, Utf8), o.Description ?? "",
                            ReadNotes(o.Notes), o.Force);
                    Saved(output, r, json);
                    return ExitCodes.Ok;
                }

            case "save":
                {
                    var o = Parse(rest, "save");
                    if (o.From is null)
                    {
                        throw CodemodeException.UsageError(
                            "Missing --from.", "Add --from <executionId> (see 'omlcodemode executions').");
                    }

                    var id = ExecutionLog.ResolveId(home, o.From)
                             ?? throw CodemodeException.NotFound(
                                 $"Execution '{o.From}' not found.",
                                 "Run 'omlcodemode executions' to list execution ids.");
                    var entries =
                        ExecutionLog.Load(
                            Path.Combine(ExecutionLog.ExecutionsDir(home), id + ".jsonl"), out var problems);
                    if (problems.Count > 0)
                    {
                        throw CodemodeException.ReplayDivergence(problems[0]);
                    }

                    var code = entries.FirstOrDefault(static e => e.Kind == "start")?.Code;
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        throw CodemodeException.NotFound(
                            $"Execution '{id}' has no program to save.",
                            "Pick another id from 'omlcodemode executions'.");
                    }

                    var r = store.Add(o.Name, code, o.Description ?? "", ReadNotes(o.Notes), o.Force);
                    Saved(output, r, json);
                    return ExitCodes.Ok;
                }

            case "remove":
                {
                    var name = OneName(rest, "remove");
                    store.Remove(name);
                    output.WriteLine(
                        json ? JsonSerializer.Serialize(new SkillRef(name, ""), CoreJsonContext.Default.SkillRef)
                            : $"removed {name}");
                    return ExitCodes.Ok;
                }

            default:
                throw CodemodeException.UsageError($"Unknown skills subcommand '{args[0]}'.", Usage);
        }
    }

    private static void Saved(TextWriter output, SkillRef r, bool json) =>
        output.WriteLine(
            json ? JsonSerializer.Serialize(r, CoreJsonContext.Default.SkillRef)
                : $"saved {r.Name} (sha256 {r.Sha256[..12]})");

    private static string? ReadNotes(string? path)
    {
        if (path is null) return null;
        if (!File.Exists(path))
        {
            throw CodemodeException.UsageError($"Notes file not found: {path}", "Check the path of --notes.");
        }

        return File.ReadAllText(path, Utf8);
    }

    private static void NoArgs(string[] rest)
    {
        if (rest.Length > 0) throw CodemodeException.UsageError($"Unexpected argument '{rest[0]}'.", Usage);
    }

    private static string OneName(string[] rest, string sub)
    {
        if (rest.Length != 1)
        {
            throw CodemodeException.UsageError(
                $"Usage: omlcodemode skills {sub} <name>", "Run 'omlcodemode skills list' to see the names.");
        }

        return rest[0];
    }

    private sealed record Opts(string Name, string? File, string? Description, string? Notes, string? From, bool Force);

    private static Opts Parse(string[] rest, string sub)
    {
        string? name = null, file = null, desc = null, notes = null, from = null;
        var force = false;
        for (var i = 0; i < rest.Length; i++)
        {
            var a = rest[i];
            if (a == "--file" && i + 1 < rest.Length) file = rest[++i];
            else if (a == "--description" && i + 1 < rest.Length) desc = rest[++i];
            else if (a == "--notes" && i + 1 < rest.Length) notes = rest[++i];
            else if (a == "--from" && i + 1 < rest.Length) from = rest[++i];
            else if (a == "--force") force = true;
            else if (!a.StartsWith("--", StringComparison.Ordinal) && name is null) name = a;
            else throw CodemodeException.UsageError($"Unexpected argument '{a}'.", Usage);
        }

        if (name is null)
        {
            throw CodemodeException.UsageError($"Usage: omlcodemode skills {sub} <name> ...", Usage);
        }

        return new Opts(name, file, desc, notes, from, force);
    }
}
