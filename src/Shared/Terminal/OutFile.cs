using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Terminal;

// What `--out <file>` asks for: the file, and whether --force allows replacing it.
internal sealed record OutRequest(string Path, bool Force, string[] Command);

// `--out <file>` on any command that prints JSON and has no --out of its own: the whole answer (or, with --select, the
// selected part) goes to the file, and a short summary is printed instead: where it is, how big, its shape and the
// --select paths that read parts of it. Meant for agents whose tool results enter their context whole (oml mcp). Taken
// in the same three places as --select (Program.RunSelected, Commands.Run RunStep, McpServer). A command with its own
// --out (doc read, check, review, image, ...) keeps its meaning: the usage text decides (CliUsage.Names).
internal static class OutFile
{
    public const string Option = "--out";

    public static bool Has(string[] args)
    {
        foreach (var a in args)
            if (a == Option || a.StartsWith(Option + "=", StringComparison.Ordinal)) return true;
        return false;
    }

    // Is this --out the generic one: given, and the command has none of its own? args are normalized, command first.
    public static bool Wants(string[] args)
    {
        if (!Has(args)) return false;
        var line = args.SkipWhile(a => a.StartsWith('-')).ToArray();
        if (line.Length == 0 || line[0] is "code" or "help" || line.Contains("--help") || line.Contains("-h"))
            return false;   // a request for help prints the usage
        // describe has --out only with --css, --js or --sql (the text of one node): its JSON answer takes the generic
        // one.
        if (line[0] == "describe") return !line.Any(a => a is "--css" or "--js" or "--sql");
        // doc: only `doc read` has one (its other usage lines are written `doc commands[#<section>]`, which no
        // subcommand lookup finds).
        if (line[0] == "doc") return line.Length < 2 || line[1] != "read";
        // browser: run, recorder, the tools and the session commands take --out as their own file or folder; its one
        // usage line in CliUsage cannot say which, so browser keeps --out for itself everywhere.
        if (line[0] == "browser") return false;
        return !CliUsage.Names(line, Option);
    }

    // The arguments without --out <file> (or --out=<file>) and the --force that goes with it (unless the command names
    // --force itself); the request; null when the generic --out is not there. Refuses an existing file without --force
    // before the command runs.
    public static string[] Take(string[] args, out OutRequest? request)
    {
        request = null;
        if (!Wants(args)) return args;
        var rest = new List<string>(args.Length);
        string? path = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == Option)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new SelectError(
                        "--out needs a file after it, for example --out answer.json. It saves the whole JSON answer there and prints a short summary.");
                path = args[++i];
            }
            else if (a.StartsWith(Option + "=", StringComparison.Ordinal)) path = a[(Option.Length + 1)..];
            else rest.Add(a);
        }
        if (string.IsNullOrWhiteSpace(path))
            throw new SelectError("--out needs a file after it, for example --out answer.json.");
        var line = rest.SkipWhile(a => a.StartsWith('-')).ToArray();
        var force = rest.Contains("--force");
        if (force && !CliUsage.Names(line, "--force")) rest.RemoveAll(a => a == "--force");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new SelectError($"--out {path}: {e.Message}");
        }
        if (!force && File.Exists(full))
            throw new SelectError($"{full} exists. Add --force to replace it, or give another file.");
        if (Directory.Exists(full)) throw new SelectError($"{full} is a folder: --out takes a file.");
        var command = rest.Where(a => a is not ("--json" or "--pretty" or "--human")).ToArray();
        request = new OutRequest(full, force, command);
        return [.. rest];
    }

    // Like Take, for a check that only needs the command itself: never throws.
    public static string[] Strip(string[] args)
    {
        try { return Take(args, out _); }
        catch (SelectError) { return args; }
    }

    // What a command printed (or --select kept), saved: (exit code, text for stdout). An error answer is printed whole
    // and is never written; a command that failed before printing JSON keeps its message and exit code; text is exit 2.
    public static (int Code, string Text) Finish(OutRequest request, int code, string stdout, string? select)
    {
        var text = stdout.Trim();
        if (code != 0 && (text.Length == 0 || text[0] is not ('{' or '['))) return (code, stdout);
        if (text.Length == 0)
            return (
                2,
                Error("--out works on commands that print JSON, and this one printed nothing. Run it without --out."));
        JsonNode? root;
        try { root = JsonNode.Parse(text, null, new System.Text.Json.JsonDocumentOptions { MaxDepth = 1024 }); }
        catch (System.Text.Json.JsonException)
        {
            return (
                2,
                Error(
                    "--out works on commands that print JSON, and this one printed text. Run it without --out, or read the text as it is."));
        }
        if (root is JsonObject { } o && o["error"] is not null) return (code, text);
        try { return (code, Save(request.Path, request.Force, text, root, request.Command, null, select)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { return (2, Error($"--out: cannot write {request.Path}: {e.Message}")); }
    }

    // Writes text (UTF-8, no BOM, a closing new line) and returns the summary JSON. why: only for an answer oml saved
    // on its own.
    public static string Save(string path, bool force, string text, JsonNode? root, string[] command, string? why,
        string? select = null)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var content = text + Environment.NewLine;
        if (force) File.WriteAllText(path, content, new UTF8Encoding(false));
        else
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);   // never replaces a file that appeared meanwhile
            var bytes = new UTF8Encoding(false).GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
        return JsonOutput.Write(Summary(path, Encoding.UTF8.GetByteCount(content), root, command, why, select));
    }

    static string Error(string message) => JsonOutput.Serialize(new { error = message });

    static JsonObject Summary(string path, int bytes, JsonNode? root, string[] command, string? why, string? select)
    {
        var summary = new JsonObject { ["savedTo"] = path, ["bytes"] = bytes };
        var keys = new List<string>();
        var paths = new List<string>();
        switch (root)
        {
            case JsonObject o:
                summary["kind"] = "object";
                keys.AddRange(o.Select(p => p.Key));
                // Parts worth reading: the lists and objects (a list's items by their first fields), then the plain
                // values.
                foreach (var (key, value) in o)
                {
                    if (paths.Count >= 3) break;
                    var name = Name(key);
                    if (value is JsonArray { Count: > 0 } list)
                        paths.Add(list[0] is JsonObject first ? $"{name}[*].{Pick(first)}" : name);
                    else if (value is JsonObject) paths.Add(name);
                }
                var plain =
                    o.Where(p => p.Value is not (JsonObject or JsonArray)).Select(p => Name(p.Key)).Take(4).ToList();
                if (plain.Count > 0) paths.Add("{" + string.Join(",", plain) + "}");
                break;
            case JsonArray a:
                summary["kind"] = "array";
                summary["length"] = a.Count;
                if (a.Count > 0 && a[0] is JsonObject item)
                {
                    keys.AddRange(item.Select(p => p.Key));
                    paths.Add($"[*].{Pick(item)}");
                }
                if (a.Count > 0) paths.Add("[0]");
                paths.Add("length");
                break;
            case JsonValue v:
                summary["kind"] = v.GetValueKind().ToString().ToLowerInvariant();
                break;
            default:
                summary["kind"] = "null";
                break;
        }
        if (root is JsonObject or JsonArray)
            summary["keys"] = new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        if (why is not null) summary["why"] = why;
        var line = "oml " + string.Join(' ', command.Select(Quote));
        if (select?.Trim() is { } prefix && prefix != ".")
        {
            if (prefix.IndexOfAny(['\'', '\r', '\n']) >= 0) paths.Clear();
            else if (SelectPath.HasProjection(prefix)) paths = [prefix];
            else
                for (var i = 0; i < paths.Count; i++)
                    paths[i] = prefix + (paths[i].StartsWith('[') ? "" : ".") + paths[i];
        }
        summary["next"] =
            new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create($"{line} --select '{p}'")).ToArray());
        return summary;
    }

    // A key as a --select name: quoted when it holds a character of the path syntax.
    static string Name(string key) =>
        key.IndexOfAny(['.', '[', ']', '{', '}', ',', '"', '\'']) >= 0
        ? "\"" + key.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("'", "") + "\"" : key;
    static string Pick(JsonObject item) => "{" + string.Join(",", item.Select(p => Name(p.Key)).Take(3)) + "}";
    static string Quote(string a) =>
        a.Length > 0
        && a.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '\\' or ':' or '=' or ',') ? a
        : "\"" + a.Replace("\"", "\\\"") + "\"";
}
