using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// prompt and instructions subcommands (Host.Query.cs): Python constant extraction, template formatting, and oml guide
// section assembly.
internal sealed partial class Host
{
    // The value of NAME = """...""" in a Python source file: the text of the literal, with \\ and a trailing line
    // continuation unescaped. Null for any other escape, or a file or name that is not there.
    string? PyConst(string relative, string name)
    {
        var file = Path.Combine(Codemode, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(file)) return null;
        var source = File.ReadAllText(file, new UTF8Encoding(false)).Replace("\r\n", "\n");
        var m =
            Regex.Match(
                source,
                "^" + Regex.Escape(name) + " = \"\"\"\\\\\\n(.*?)\"\"\"",
                RegexOptions.Multiline | RegexOptions.Singleline);
        if (!m.Success) return null;
        var raw = m.Groups[1].Value;
        var sb = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { sb.Append(raw[i]); continue; }
            if (i + 1 >= raw.Length) return null;
            var next = raw[++i];
            if (next == '\\') sb.Append('\\');
            else if (next == '\n') { }
            else return null;
        }
        return sb.ToString();
    }

    // str.format with named fields: {{ and }} are braces, {name} is a value; any other brace is an error (null).
    static string? Format(string text, Dictionary<string, string> values)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{' && i + 1 < text.Length && text[i + 1] == '{') { sb.Append('{'); i++; }
            else if (c == '}' && i + 1 < text.Length && text[i + 1] == '}') { sb.Append('}'); i++; }
            else if (c == '{')
            {
                var end = text.IndexOf('}', i);
                if (end < 0 || !values.TryGetValue(text[(i + 1)..end], out var value)) return null;
                sb.Append(value);
                i = end;
            }
            else if (c == '}') return null;
            else sb.Append(c);
        }
        return sb.ToString();
    }

    static readonly (string Name, string Text)[] OmlFallback =
    [
        ("read",
            "commands that only read: inspect, describe, find, query, tree, flow, stats, header, export, check, review, "
                 + "architecture --publish-order, map, doc, spec, explain-warning, memory recall/list, batch, help and a command's --help."),
        ("write",
            "commands that write a new file: new, apply (to a staged copy), migrate, spec check, memory add/retract; "
                  + "architecture, app extract/pack, openapi, test bdd, test scenarios, test data module (they write a file by default); "
                  + "a read command with a file output (--out, --html, --md, --notes, --save, --prepare, --assets, --init-rules, --force, check --json <file>)."),
        ("gated", "install, publish, references, pull, apply --user-approved, studio open."),
    ];

    // oml_guide.prompt(tools): tools are (name, description, policy) as the server and the policy give them; none: the
    // fallback list.
    string? OmlPrompt(List<(string Name, string Text, string? Action)> tools)
    {
        var body = PyConst("oml_guide.py", "_BODY");
        string reads;
        try
        {
            reads =
                File.ReadAllText(Path.Combine(Codemode, "oml_reads.txt"), new UTF8Encoding(false)).Replace("\r\n", "\n")
                    .TrimEnd('\n');
        }
        catch (IOException) { return null; }
        if (body is null) return null;
        var words = new Dictionary<string, string>
        {
            ["allow"] = "runs at once",
            ["ask"] = "pauses until the user approves",
            ["deny"] = "denied"
        };
        var defaults = new Dictionary<string, string> { ["read"] = "allow", ["write"] = "allow", ["gated"] = "ask" };
        var lines = new List<string>
        {
            "The oml namespace runs the oml command line (OutSystems 11 modules). Its tools:"
        };
        foreach (var (name, text, action) in tools.Count > 0 ? tools
            : OmlFallback.Select(f => (f.Name, f.Text, (string?)defaults.GetValueOrDefault(f.Name))).ToList())
        {
            var summary =
                string.Join(
                    " ",
                    (text.Length > 0 ? text : OmlFallback.FirstOrDefault(f => f.Name == name).Text ?? "")
                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            lines.Add(
                $"- oml.{name}: {summary}{(words.TryGetValue(action ?? "", out var policy) ? $" ({policy})" : "")}");
        }
        return string.Join("\n", lines) + "\n" + body.Replace("{READS}", reads);
    }

    // The oml tools as the server describes them, for the prompt: none when the server cannot be asked.
    List<(string Name, string Text, string? Action)> OmlTools()
    {
        try
        {
            var (hits, _) = Catalog.Search("", int.MaxValue, "oml", false, full: true);
            return hits.Select(
                h =>
                    (
                        PyJson.Str(h!["path"])![(PyJson.Str(h["path"])!.IndexOf('.') + 1)..],
                        PyJson.Str(h["description"]) ?? "",
                        PyJson.Str(h["policy"]))).ToList();
        }
        catch (Gateway.ToolFail) { return []; }
    }

    // Runtime.tool_description plus oml's section; null when the Python host has to say it (a server that does not
    // answer, a guidance file).
    string? ToolDescription()
    {
        var body = PyConst("codemode_runtime/runtime.py", "_TOOL_DESCRIPTION");
        if (body is null) return null;
        var lines = new List<string>();
        var total = 0;
        var counts = new List<(string Name, int Count)>();
        foreach (var name in Connectors.Keys)
        {
            try
            {
                var count = Catalog.List(name).Count;
                counts.Add((name, count));
                total += count;
                lines.Add($"{name} ({count} tools)");
            }
            catch (Gateway.ToolFail) { return null; }
        }
        var text = body + "\n\nNamespaces: " + string.Join(", ", lines) + ".";
        if (total is > 0 and <= 15)
        {
            var names = new List<string>();
            foreach (var (name, count) in counts)
                if (count > 0)
                    names.AddRange(Catalog.Search("", 15, name, false).Hits.Select(h => PyJson.Str(h!["path"])!));
            if (names.Count > 0) text += " Tools: " + string.Join(", ", names.Take(15)) + ".";
        }
        List<string> modules;
        try { modules = CurrentHelpers().Select(p => p.Key).Order(StringComparer.Ordinal).ToList(); }
        catch (HostError) { modules = []; }
        if (modules.Count > 0)
            text +=
                $" Helpers: helpers.<module>.<function>(); modules: {string.Join(", ", modules.Take(30))}. search() lists them.";
        if (!Guidance(out var own)) return null;
        if (own.Length > 0) text += "\n\nFrom this project:\n" + own;
        if (Connectors.ContainsKey("oml"))
        {
            var section = OmlPrompt(OmlTools());
            if (section is null) return null;
            text += "\n\n" + section;
        }
        return text;
    }

    int? CmdPrompt(List<string> rest, bool json)
    {
        if (ParseQuery(rest, [], [], 0) is null || !PlainConfig()) return null;
        var text = ToolDescription();
        if (text is null) return null;
        if (json) OutU(PyJson.Dumps(new JsonObject { ["name"] = "execute", ["description"] = text })); else OutU(text);
        return 0;
    }

    // project.folder_in_project: the folder below the root with forward slashes, or null when it is the root or not
    // inside it.
    static string? FolderInProject(string folder, string root)
    {
        var f = Path.GetFullPath(folder).TrimEnd('\\', '/');
        var r = Path.GetFullPath(root).TrimEnd('\\', '/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (f.Length <= r.Length + 1 || !f.StartsWith(r, comparison) || (f[r.Length] != '\\' && f[r.Length] != '/'))
            return null;
        return f[(r.Length + 1)..].Replace('\\', '/');
    }

    int? CmdInstructions(List<string> rest, bool json)
    {
        if (ParseQuery(rest, ["--mcp"], [], 0) is not { } a || !PlainConfig()) return null;
        var mcp = a.Flags.Contains("--mcp");
        var inside = PyConst("codemode_runtime/instructions.py", "_INSIDE");
        var approvalsTemplate = PyConst("codemode_runtime/instructions.py", "_APPROVALS");
        var template = PyConst("codemode_runtime/instructions.py", mcp ? "_MCP" : "_CLI");
        var section = PyConst("oml_guide.py", "_SECTION");
        if (inside is null || approvalsTemplate is null || template is null || section is null) return null;
        var data = FolderInProject(Home, Environment.CurrentDirectory) ?? Path.GetFullPath(Home).Replace('\\', '/');
        if (!Guidance(out var own)) return null;
        var work = WorkDir()!;
        var approvals = Format(approvalsTemplate, new() { ["data"] = data.TrimEnd('/') });
        var text =
            approvals is null ? null
            : Format(
                template,
                new()
                {
                    ["cmd"] = Cmd(),
                    ["work"] = work.TrimEnd('/'),
                    ["inside"] = inside,
                    ["approvals"] = approvals
                });
        if (text is null) return null;
        // The project's helper functions, read and never run: (signature, first line of the docstring).
        List<(string Signature, string Doc)> helpers;
        try
        {
            helpers =
                Catalog.Search("", int.MaxValue, "helpers", false).Hits
                    .Select(h => (PyJson.Str(h!["signature"])!, PyJson.Str(h["description"]) ?? "")).ToList();
        }
        catch (Exception e) when (e is Gateway.ToolFail or HostError) { helpers = []; }
        if (helpers.Count > 0)
        {
            var items =
                helpers.Take(30).Select(h => $"- `{h.Signature}`{(h.Doc.Length > 0 ? ": " + h.Doc : "")}").ToList();
            if (helpers.Count > 30)
                items.Add($"- and {helpers.Count - 30} more: `search(namespace=\"helpers\")` lists them all.");
            text +=
                "\n### This project's helpers\n\nFunctions this project keeps for its programs. Use one before you write the same thing again; `describe(\"helpers.<module>.<function>\")` says more.\n\n"
                + string.Join("\n", items) + "\n";
        }
        if (own.Length > 0) text += "\n### In this project\n\n" + own + "\n";
        // oml_guide.instructions: the oml section, written for the fallback list of tools.
        var prompt = OmlPrompt([]);
        var tail = prompt is null ? null : Format(section, new() { ["prompt"] = prompt });
        if (tail is null) return null;
        text = text.TrimEnd('\n') + "\n\n" + tail.TrimEnd('\n') + "\n";
        if (json) OutU(PyJson.Dumps(new JsonObject { ["instructions"] = text })); else OutU(text);
        return 0;
    }
}
