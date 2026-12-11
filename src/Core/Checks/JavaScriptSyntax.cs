using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Inspection;
using OutSystems.Model;

namespace OmlCli.Core.Checks;

// JavaScript syntax check for `oml validate` and `oml apply`. Headless validation never checks JavaScript: Service
// Studio's editor sets that error, so a module built by oml could hold JavaScript that breaks only in Studio or at
// publish. The node.exe that ships with Service Studio compiles every snippet in one process (vm.Script, compile only:
// nothing runs). A JavaScript node is compiled as the body of an async function, as the platform wraps it, so return,
// await and $parameters, $actions, $resolve parse. Scripts, the module's and a Traditional Web screen's or block's
// JavaScript are compiled as plain scripts. Without node.exe the check is skipped with a note.
static class JavaScriptSyntax
{
    public const string Id = "JavaScriptSyntax";
    const int TimeoutSeconds = 60;

    internal sealed record Snippet(IObjectSignature Owner, string Key, string Code, bool Body);

    static readonly System.Text.RegularExpressions.Regex ActionUse = new(
        @"(?<![\w$])\$actions\s*(?:\.\s*([A-Za-z_][A-Za-z0-9_]*)|\[\s*([""'])([A-Za-z_][A-Za-z0-9_]*)\2\s*\])", System
            .Text.RegularExpressions.RegexOptions.CultureInvariant);

    // The client actions a JavaScript node names through $actions, each once, in the order the code first names them:
    // what the platform checks, and what runs. The platform's check (Unknown 'X' action used, measured on apply) reads
    // the text with its own simple scanner: a quote opens a string that runs to the same quote, across lines (a quote
    // in a regular expression too); /* */ is a comment anywhere outside strings; // is a comment only at the start of a
    // line. Every $actions.Name outside those comments counts, in strings and after code too: deleting that action
    // breaks the module, so the name is a use. $actions . Name and $actions["Name"] run but are not checked; they count
    // as well.
    internal static List<string> Actions(string code) =>
        ActionUse.Matches(Checked(code)).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value)
            .Distinct(StringComparer.Ordinal).ToList();

    // The text the platform's check reads: without /* */ comments and lines that are only a // comment.
    static string Checked(string code)
    {
        var text = new StringBuilder(code.Length);
        bool LineStart()
        {
            for (var k = text.Length - 1; k >= 0 && text[k] != '\n'; k--) if (!char.IsWhiteSpace(text[k])) return false;
            return true;
        }
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            var next = i + 1 < code.Length ? code[i + 1] : '\0';
            if (c is '"' or '\'' or '`')
            {
                var start = i;
                for (i++; i < code.Length && code[i] != c; i++) if (code[i] == '\\') i++;
                text.Append(code, start, Math.Min(i, code.Length - 1) - start + 1);
            }
            else if (c == '/' && next == '*')
            {
                var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? code.Length : end + 1;
                text.Append(' ');
            }
            else if (c == '/' && next == '/' && LineStart()) { while (i + 1 < code.Length && code[i + 1] != '\n') i++; }
            else text.Append(c);
        }
        return text.ToString();
    }

    // Service Studio's own node.exe. Null when there is none.
    static string Candidate => Path.Combine(Model.ServiceStudioDir, "node.exe");

    internal static string? NodePath() => File.Exists(Candidate) ? Candidate : null;

    internal static string NotFound =>
        $"JavaScript syntax was not checked: {Candidate} was not found. node.exe ships with Service Studio 11; reinstall it, or check the JavaScript in Service Studio.";

    // Every element with a JavaScript text that is not empty. Referenced elements (proxies) have no body and are
    // skipped.
    internal static List<Snippet> Collect(IESpace m)
    {
        var list = new List<Snippet>();
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>();
        pending.Push(m);
        while (pending.TryPop(out var o))
        {
            // Widgets hold no JavaScript text.
            if (!seen.Add(o) || o is OutSystems.Model.UI.IWidgetSignature
                || o.GetType().Name.StartsWith("Reference", StringComparison.Ordinal)) continue;
            if (Reflect.Property(o, "JavaScript") is { CanRead: true } property)
            {
                string code;
                try { code = Describe.Text(property.GetValue(o)); }
                catch (System.Reflection.TargetInvocationException) { code = ""; } // a Service module has none: the getter throws
                if (code.Trim().Length > 0)
                    list.Add(
                        new Snippet(
                            o,
                            o.GlobalKey.ToString()!,
                            code,
                            ElementPaths.Kind(o).Equals("JavaScriptNode", StringComparison.OrdinalIgnoreCase)));
            }
            // A screen's or block's Children reads its whole widget tree (most of the walk on a big module); of a
            // screen or block only the actions can hold JavaScript nodes. Most of the time left is the model loading
            // each action's flow.
            List<IObjectSignature> children;
            try
            {
                children =
                    o is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(o) ? Items(o, "ScreenActions")
                    : o.Children.ToList();
            }
            catch (Exception e) when (e is NotSupportedException or NullReferenceException or InvalidCastException
                or System.Reflection.TargetInvocationException)
            { continue; }
            foreach (var child in children) pending.Push(child);
        }
        return list;
    }

    static List<IObjectSignature> Items(IObjectSignature o, string property) =>
        (Reflect.Get(o, property) as System.Collections.IEnumerable)?.OfType<IObjectSignature>().ToList() ?? [];

    // The JavaScript texts by element key, to find the snippets an apply added or changed.
    internal static Dictionary<string, string> Snapshot(IESpace m) =>
        Collect(m).GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.First().Code);

    // One node process for all snippets. note: why the check did not run (no node.exe, node failed); null when it ran.
    internal static (IValidationMessage[] errors, string? note) Check(IReadOnlyList<Snippet> snippets)
    {
        if (snippets.Count == 0) return ([], null);
        if (NodePath() is not { } node) return ([], NotFound);
        var input =
            new JsonArray(
                snippets.Select(s => (JsonNode)new JsonObject { ["code"] = s.Code, ["body"] = s.Body }).ToArray())
                    .ToJsonString();
        var info = new ProcessStartInfo(node)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(Program);
        // Never pass on switches from the caller's environment that load or run other code (--require, --import).
        info.Environment.Remove("NODE_OPTIONS");
        string output;
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("no process");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            process.StandardInput.Write(input);
            process.StandardInput.Close();
            if (!stdout.Wait(TimeSpan.FromSeconds(TimeoutSeconds)))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { } // exited in the meantime
                return ([], $"JavaScript syntax was not checked: node.exe did not answer in {TimeoutSeconds} s.");
            }
            process.WaitForExit(5000);
            output = stdout.Result;
            if (process.ExitCode != 0 || output.Length == 0)
                return (
                    [],
                    $"JavaScript syntax was not checked: node.exe failed (exit {process.ExitCode}): {First(stderr.Wait(2000) ? stderr.Result : "")}");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return ([], $"JavaScript syntax was not checked: node.exe did not start ({e.Message}).");
        }
        var errors = new List<IValidationMessage>();
        foreach (var item in JsonNode.Parse(output)!.AsArray())
        {
            var snippet = snippets[item!["i"]!.GetValue<int>()];
            int line = item["line"]!.GetValue<int>(), column = item["column"]!.GetValue<int>();
            var text = item["message"]!.GetValue<string>();
            // An error on the wrapper's closing line (past the text's last line): said in the user's terms, at the
            // text's last line that is not blank, never a ) or } on a line the user cannot see.
            if (item["end"]?.GetValue<bool>() == true)
            {
                var reported = $"{text} at line {line}, column {column}";
                (line, column) = LastLine(snippet);
                text = EndText(item["close"]?.GetValue<string>(), reported);
            }
            // A } that closes more than it opens: node stops past it, at the next token; said at the } itself.
            else if (item["stray"]?.GetValue<bool>() == true)
                text =
                    $"this }} closes more than it opens, so it ends the function the platform runs a JavaScript node in (node.exe reports {item["reported"]?.GetValue<string>()}, the first token after it)";
            var source = snippet.Code.Replace("\r\n", "\n").Split('\n').ElementAtOrDefault(line - 1)?.Trim() ?? "";
            var what =
                snippet.Body ? "JavaScript node" : snippet.Owner is IESpace ? "module JavaScript"
                : ElementPaths.Kind(snippet.Owner) + " JavaScript";
            errors.Add(
                new SyntaxMessage(snippet.Owner, $"JavaScript syntax error at line {line}, column {column}: {text}",
                $"{what}; line {line}: {source}"));
        }
        return (errors.ToArray(), null);
    }

    // The platform runs a JavaScript node's text inside a function (the wrapper in Program below). An unclosed {, ( or
    // [ takes that function's } or ), so node stops on its closing line, a line past the text's end, at a ) or } the
    // user never wrote.
    const string WrapperLine = "the closing line of the function the platform runs a JavaScript node in";

    // The text's last line that is not blank, and the column after it.
    static (int line, int column) LastLine(Snippet snippet)
    {
        var lines = snippet.Code.Replace("\r\n", "\n").Split('\n');
        var last = Array.FindLastIndex(lines, l => l.Trim().Length > 0);
        if (last < 0) last = lines.Length - 1;
        return (last + 1, lines[last].TrimEnd().Length + 1);
    }

    // What an error on the wrapper's closing line means. close: the one } ) or ] that makes the text compile, when
    // known.
    static string EndText(string? close, string reported)
    {
        var said = $"(node.exe reports {reported} on {WrapperLine})";
        if (close is null)
            return "the text ends before a {, (, [, string, template or comment is closed, or a } or ) closes more than it opens " + said;
        var open = close switch { "}" => "{", ")" => "(", _ => "[" };
        return $"Unexpected end of input: a {open} is not closed; with one more {close} at the end the text compiles "
            + said;
    }

    static string First(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } l ? l : "no message";

    // Reads [{code, body}] on stdin, writes [{i, line, column, message}] for each snippet that does not compile.
    // vm.Script only compiles; nothing is run. The first stack line is "js:<line>"; the caret line marks the column.
    // A JavaScript node whose error is past its last line (the wrapper's closing line) also gets end: true and close:
    // the one } ) or ] that, added at the end of the text, makes it compile (none: no close). One whose error comes
    // just after a } that closes the wrapper early (the text compiles without that }, or the bare text stops at it)
    // gets stray: true, the }'s line and column, and reported: node's own message and position.
    const string Program = """
        const vm = require('vm'); let s = ''; process.stdin.setEncoding('utf8');
        process.stdin.on('data', d => s += d);
        process.stdin.on('end', () => {
          const out = [];
          JSON.parse(s).forEach((x, i) => {
            const start = '(async function($parameters, $actions, $roles, $public, $resolve, $reject) {\n';
            const src = x.body ? start + x.code + '\n})' : x.code;
            try { new vm.Script(src, { filename: 'js', lineOffset: x.body ? -1 : 0 }); }
            catch (e) {
              if (!e || e.name !== 'SyntaxError') return;
              const lines = String(e.stack || '').split('\n');
              const m = /^js:(\d+)/.exec(lines[0] || '');
              const caret = (lines[2] || '').indexOf('^');
              const item = { i, line: m ? Math.max(1, +m[1]) : 1, column: caret >= 0 ? caret + 1 : 1, message: e.message };
              if (x.body && m && +m[1] > x.code.replace(/\r\n/g, '\n').split('\n').length) {
                item.end = true;
                const close = ['}', ')', ']'].find(c => { try { new vm.Script(start + x.code + '\n' + c + '\n})'); return true; } catch (_) { return false; } });
                if (close) item.close = close;
              } else if (x.body && m) {
                // A } that closes more than it opens closes the wrapper function: node stops at the next token, past the }.
                // The } is the last thing before the error (blanks and comments aside); it is the stray one when the text
                // without it compiles, or when the bare text (no wrapper) stops at that very } with "Unexpected token '}'".
                // A failure that only moves later is not enough: taking out a } the code needs often just moves the error
                // to the end (a missing comma after an object's method, a do without while).
                const rows = x.code.split('\n');
                let at = 0;
                for (let r = 0; r < item.line - 1 && r < rows.length; r++) at += rows[r].length + 1;
                at += item.column - 1;
                let k = Math.min(at, x.code.length) - 1;
                for (let moved = true; moved && k >= 0;) {
                  moved = false;
                  while (k >= 0 && /\s/.test(x.code[k])) { k--; moved = true; }
                  if (k >= 1 && x.code[k] === '/' && x.code[k - 1] === '*') {
                    const open = x.code.lastIndexOf('/*', k - 2);
                    if (open >= 0) { k = open - 1; moved = true; continue; }
                  }
                  const lineStart = x.code.lastIndexOf('\n', k) + 1;
                  // A // after an even count of each quote on its line starts a comment (not a URL in a string).
                  const slash = x.code.slice(lineStart, k + 1).indexOf('//');
                  const lead = slash >= 0 ? x.code.slice(lineStart, lineStart + slash) : '';
                  if (slash >= 0 && ["'", '"', '`'].every(q => lead.split(q).length % 2 === 1)) { k = lineStart + slash - 1; moved = true; }
                }
                if (k >= 0 && x.code[k] === '}') {
                  let stray = false;
                  try { new vm.Script(start + x.code.slice(0, k) + ' ' + x.code.slice(k + 1) + '\n})'); stray = true; } catch (_) { }
                  if (!stray) {
                    try { new vm.Script(x.code, { filename: 'js' }); }
                    catch (e3) {
                      const l3 = String(e3.stack || '').split('\n');
                      const m3 = /^js:(\d+)/.exec(l3[0] || '');
                      const c3 = (l3[2] || '').indexOf('^') + 1;
                      const upTo = x.code.slice(0, k).split('\n');
                      stray = !!e3 && e3.name === 'SyntaxError' && e3.message === "Unexpected token '}'" && !!m3
                        && +m3[1] === upTo.length && c3 === upTo[upTo.length - 1].length + 1;
                    }
                  }
                  if (stray) {
                    const before = x.code.slice(0, k).split('\n');
                    item.reported = e.message + ' at line ' + item.line + ', column ' + item.column;
                    item.line = before.length;
                    item.column = before[before.length - 1].length + 1;
                    item.stray = true;
                  }
                }
              }
              out.push(item);
            }
          });
          process.stdout.write(JSON.stringify(out));
        });
        """;

    // A validation message of oml's own, in the shape the model's messages have, so reports group and subtract it the
    // same way.
    sealed class SyntaxMessage(IObjectSignature owner, string message, string detail) : IValidationMessage
    {
        public string Id => JavaScriptSyntax.Id;
        public ValidationMessageType Type => ValidationMessageType.Error;
        public string Message { get; } = message;
        public string Detail { get; } = detail;
        public bool Hidden { get; set; }
        public IObjectSignature Owner { get; } = owner;
    }
}
