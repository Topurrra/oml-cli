using System.Text.Json;

namespace OmlCli;

static partial class SelfTest
{
    // JavaScript syntax check: a broken JavaScript node or Script refuses the apply with JavaScriptSyntax newErrors (line and
    // column in the snippet); return, await and $parameters in a node parse. Skipped when Service Studio has no node.exe.
    // node.exe's positions are compared, so Service Studio's checker is kept out (OML_JS_CHECK=node) while it runs.
    static void JavaScriptSyntaxTest(string blank, string dir, List<string> failures)
    {
        var saved = Environment.GetEnvironmentVariable("OML_JS_CHECK");
        Environment.SetEnvironmentVariable("OML_JS_CHECK", "node");
        try { JavaScriptSyntaxNodeTest(blank, dir, failures); }
        finally { Environment.SetEnvironmentVariable("OML_JS_CHECK", saved); }
    }

    static void JavaScriptSyntaxNodeTest(string blank, string dir, List<string> failures)
    {
        if (JavaScriptSyntax.NodePath() is null) { Console.Error.WriteLine("self-test: " + JavaScriptSyntax.NotFound); return; }
        var folder = Path.Combine(dir, "javascript");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "bad.js"), "window.f = function (a) {\n  return a +;\n};\n");
        const string good = """{ "kind": "javaScript", "name": "Ok", "javaScript": "var x = await Promise.resolve(1);\nif (!x) { return; }\n$parameters.Out = x;\n$resolve();", "outputs": [ { "name": "Out", "type": "Integer" } ] }""";
        var spec = Path.Combine(folder, "bad.json");
        File.WriteAllText(spec, $$"""
            { "scripts": [ { "name": "BadLib", "file": "bad.js" } ],
              "clientActions": [ { "name": "JsGood", "flow": [ {{good}} ] },
                                 { "name": "JsBad", "flow": [ { "kind": "javaScript", "name": "Broken", "javaScript": "var a = 1;\nconsole.log(a;" } ] } ] }
            """);
        var (code, report) = Apply.Execute(blank, spec, Path.Combine(folder, "bad.oml"));
        var text = JsonSerializer.Serialize(report);
        if (code == 0 || File.Exists(Path.Combine(folder, "bad.oml"))) failures.Add("javascript: a broken JavaScript node was saved");
        foreach (var expected in new[] { "JsBad/Broken", "BadLib", "JavaScriptSyntax", "line 2, column 13" })
            if (!text.Contains(expected)) failures.Add($"javascript: the report lacks '{expected}': {text}");
        if (text.Contains("JsGood")) failures.Add("javascript: a valid node with await and return was reported: " + text);

        File.WriteAllText(spec, $$"""{ "clientActions": [ { "name": "JsGood", "flow": [ {{good}} ] } ] }""");
        var output = Path.Combine(folder, "good.oml");
        var (goodCode, goodReport) = Apply.Execute(blank, spec, output);
        if (goodCode != 0) { failures.Add("javascript: a valid JavaScript node was refused: " + JsonSerializer.Serialize(goodReport)); return; }
        using var m = Model.Load(output);
        var snippets = JavaScriptSyntax.Collect(m);
        if (snippets.Count != 1 || !snippets[0].Body) failures.Add($"javascript: validate found {snippets.Count} snippets, expected the one node");
        if (JavaScriptSyntax.Check(snippets) is { errors.Length: > 0 } or { note: not null }) failures.Add("javascript: validate reports the valid node");

        // An unclosed bracket takes the wrapper's } or ): node stops on the wrapper's closing line at a ) or } the user never
        // wrote (live: "line 3, column 2: Unexpected token ')'" and an empty "line 3: "). Said in the user's terms, at the
        // text's last line that is not blank, with the one closer that makes it compile; none: what it can be.
        static string Said(OutSystems.Model.IValidationMessage[] list) => string.Join(" | ", list.Select(e => $"{e.Type}: {e.Message} ({e.Detail})"));
        foreach (var (code2, expected, line) in new[]
        {
            ("function f() {\n  return 1;", "at line 2, column 12: Unexpected end of input: a { is not closed; with one more } at the end the text compiles", "line 2: return 1;"),
            ("function f() {\n  return 1;\n\n", "at line 2, column 12: Unexpected end of input: a { is not closed; with one more } at the end the text compiles", "line 2: return 1;"),
            ("var a = [1,\n  2", "at line 2, column 4: Unexpected end of input: a [ is not closed; with one more ] at the end the text compiles", "line 2: 2"),
            ("foo();\n}", "at line 2, column 2: the text ends before a {, (, [, string, template or comment is closed, or a } or ) closes more than it opens (node.exe reports Unexpected token '}'", "line 2: }"),
            // A stray } inside the text closes the wrapper: node blamed the next line (live: "line 3, column 1: Unexpected
            // identifier 'console'"). Said at the } itself.
            ("var a = 1;\n}\nconsole.log(a);", "at line 2, column 1: this } closes more than it opens, so it ends the function the platform runs a JavaScript node in (node.exe reports Unexpected identifier 'console' at line 3, column 1", "line 2: }"),
            ("if (a) {\n  b();\n}  }\nfoo();", "at line 3, column 4: this } closes more than it opens", "line 3: }  }"),
            // A stray } with a comment after it (a common style) is still said at the }.
            ("var a = 1;\n} // end\nconsole.log(a);", "at line 2, column 1: this } closes more than it opens", "line 2: } // end"),
            ("var a = 1;\n} /* end */\nconsole.log(a);", "at line 2, column 1: this } closes more than it opens", "line 2: } /* end */"),
            // A stray } before an error of its own: the bare text stops at the } itself.
            ("var a = 1;\n}\nconsole.log(a;", "at line 2, column 1: this } closes more than it opens", "line 2: }"),
            // A } before an error of its own is not the cause: node's message and position stay.
            ("if (a) { b(); }\n)", "at line 2, column 1: Unexpected token ')'", "line 2: )"),
            // Taking out a } the code needs only moves the error to the end; that is no stray }. Review: a missing comma
            // after an object's method and a do without while were told to delete the }.
            ("var o = {\n  f: function () {\n    return 1;\n  }\n  g: 1\n};", "at line 5, column 3: Unexpected identifier 'g'", "line 5: g: 1"),
            ("do {\n  a();\n}\nb();", "at line 4, column 1: Unexpected identifier 'b'", "line 4: b();"),
        })
        {
            var got = JavaScriptSyntax.Check([new JavaScriptSyntax.Snippet(m, "k", code2, true)]).errors;
            if (got is not [{ } e] || !e.Message.Contains(expected, StringComparison.Ordinal) || !e.Detail.Contains(line, StringComparison.Ordinal))
                failures.Add($"javascript: '{code2}' should be an error {expected}, quoting {line}: {Said(got)}");
        }
        // A plain script has no wrapper: node's own message, unchanged.
        if (JavaScriptSyntax.Check([new JavaScriptSyntax.Snippet(m, "k", "function f() {\n  return 1;", false)]).errors is not [{ } plain] || !plain.Message.EndsWith(": Unexpected end of input", StringComparison.Ordinal))
            failures.Add("javascript: an unclosed { in a Script should keep node's 'Unexpected end of input'");
    }
}
