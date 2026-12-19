using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Tests.Select;

// --select (src/Shared/Terminal/SelectPath.cs): every form of the syntax, the edge cases (empty arrays, missing keys, nested [*],
// filters on numbers, booleans and null as text, bad syntax), Take, Strip, Has and Apply. tests/select-check.ps1 runs --select
// through oml.exe.
public class SelectPathTests
{
    static readonly JsonNode Doc = JsonNode.Parse("""
    {
      "name": "App", "count": 3, "ratio": 1.50, "on": true, "none": null, "empty": [], "emptyObj": {},
      "screens": [
        { "name": "Home", "kind": "web", "rule": 0, "ok": true, "path": "a.b/Home", "actions": [ { "id": "A1", "type": "nav" }, { "id": "A2", "type": "save" } ] },
        { "name": "Edit", "kind": "web", "rule": 1, "ok": false, "path": "a.b/Edit", "actions": [ { "id": "A3", "type": "save" } ], "desc": "the editor" },
        { "name": "Big Screen", "kind": "mobile", "rule": 0, "ok": null, "actions": [] }
      ],
      "attrs": [ { "name": "x", "length": 50 }, { "name": "y" } ],
      "matrix": [[1, 2], [3], []],
      "settings": [ { "key": "a", "source": "project" }, { "key": "b", "source": "user" }, { "key": "c.d", "source": "project" } ],
      "a b": { "x.y": 5 }
    }
    """)!;

    static string Ok(string path)
    {
        try { return SelectPath.Evaluate(Doc, path)?.ToJsonString() ?? "null"; }
        catch (SelectError e) { return "ERROR " + e.Message; }
    }

    static string Whole() => Doc.ToJsonString();

    [Theory]
    [InlineData("rows[?on=true][-1].name")]
    [InlineData("rows[?on=true][-2].name")]
    [InlineData("rows[?on=true][-3]")]
    [InlineData("rows[?on=false][0]")]
    [InlineData("rows[*].{text:name,nested:{value:name},ids:items[*].id}")]
    [InlineData("rows[*].missing")]
    [InlineData("rows[*].{bad:}")]
    public void Parsed_selection_matches_text_and_preserves_the_input(string path)
    {
        const string json = """
            {"rows":[{"on":true,"name":"雪 \"\\&","items":[{"id":1}]},{"on":true,"name":null,"items":[]}]}
            """;
        var envelope = new JsonObject { ["output"] = JsonNode.Parse(json) };
        var before = envelope.ToJsonString();
        Assert.Equal(SelectPath.Apply(path, 0, json), SelectPath.ApplyParsed(path, 0, envelope["output"]));
        Assert.Equal(before, envelope.ToJsonString());
    }

    [Theory]
    [InlineData("name", "\"App\"")]
    [InlineData(".name", "\"App\"")]
    [InlineData("count", "3")]
    [InlineData("ratio", "1.50")]
    [InlineData("on", "true")]
    [InlineData("none", "null")]
    [InlineData("screens[0].name", "\"Home\"")]
    [InlineData("screens.length", "3")]
    [InlineData("screens[0].actions[1].type", "\"save\"")]
    [InlineData("\"a b\".\"x.y\"", "5")]
    [InlineData("a b.\"x.y\"", "5")]
    [InlineData("[\"a b\"][\"x.y\"]", "5")]
    public void Names_and_dots(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData(".")]
    [InlineData("")]
    public void An_empty_path_or_a_dot_is_the_whole_value(string path) => Assert.Equal(Whole(), Ok(path));

    [Theory]
    [InlineData("screens[-1].name", "\"Big Screen\"")]
    [InlineData("screens[-3].name", "\"Home\"")]
    [InlineData("matrix[1][0]", "3")]
    public void Index_and_negative_index(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("screens[3]", "[3] is out of range|3 items|0..2")]
    [InlineData("screens[-4]", "out of range|-1..-3")]
    [InlineData("screens[?kind=web][-3]", "out of range|2 items|-1..-2")]
    [InlineData("screens[?kind=web][-2147483648]", "out of range|2 items")]
    [InlineData("empty[0]", "the array is empty")]
    [InlineData("name[0]", "needs an array|a string")]
    [InlineData("screens[x]", "'[x]' is not an index")]
    public void Index_errors_say_what_is_there(string path, string contains) => Fails(path, contains);

    [Theory]
    [InlineData("screens[*].name", "[\"Home\",\"Edit\",\"Big Screen\"]")]
    [InlineData("screens[*].kind", "[\"web\",\"web\",\"mobile\"]")]
    [InlineData("empty[*]", "[]")]
    [InlineData("empty[*].x", "[]")]
    [InlineData("screens[*].actions[*].id", "[\"A1\",\"A2\",\"A3\"]")]          // nested [*] flattens
    [InlineData("screens[*].actions[0].id", "[\"A1\",\"A3\"]")]                  // [n] after a mapped step: per item; the empty one is skipped
    [InlineData("matrix[*][*]", "[1,2,3]")]
    [InlineData("screens[*].desc", "[\"the editor\"]")]                          // an item without the key is skipped
    [InlineData("screens[*].actions.length", "[2,1,0]")]                         // length per item after a mapped step
    [InlineData("attrs[*].length", "[50]")]                                      // an item key named length wins over the count
    [InlineData("screens[*].length", "3")]                                       // no item has one: the count of the list
    [InlineData("screens[*][*].name", "[\"Home\",\"Edit\",\"Big Screen\"]")]     // [*] right after [*] is already there
    [InlineData("matrix[*].length", "3")]                                        // right after [*]: the count of the list
    [InlineData("screens[*][0]", "{\"name\":\"Home\",\"kind\":\"web\",\"rule\":0,\"ok\":true,\"path\":\"a.b/Home\",\"actions\":[{\"id\":\"A1\",\"type\":\"nav\"},{\"id\":\"A2\",\"type\":\"save\"}]}")]
    [InlineData("screens[*][-1].name", "\"Big Screen\"")]
    public void Star_and_projections(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("screens[*].nmae", "no key 'nmae'|'screens[*]'|name, kind, rule")]
    [InlineData("screens[*].name.x", "no key 'x'|a string")]
    [InlineData("name[*]", "[*] needs an array|a string")]
    [InlineData("screens.nmae", "no key 'nmae'|'screens'|name, kind, rule")]
    [InlineData("screens.actions.zzz", "no key 'zzz'|id, type")]
    [InlineData("settings[?sorce=project]", "no key 'sorce'|key, source")]
    [InlineData("screens[*].actions[?tpye=save]", "no key 'tpye'|id, type")]
    [InlineData("emptyObj.x", "no key 'x'|none (an empty object)")]
    [InlineData("settings[*].zzz.q", "no key 'zzz'|key, source")]
    public void A_missing_key_lists_the_keys_there(string path, string contains) => Fails(path, contains);

    [Theory]
    [InlineData("screens.name", "[\"Home\",\"Edit\",\"Big Screen\"]")]          // a dotted path goes through arrays
    [InlineData("screens.actions.id", "[\"A1\",\"A2\",\"A3\"]")]                // through two levels
    [InlineData("screens.actions[?type=save].id", "[\"A2\",\"A3\"]")]
    [InlineData("screens.desc", "[\"the editor\"]")]
    [InlineData("matrix.length", "3")]                                           // length and keys stay the array's own
    [InlineData("screens[*].actions[?type=save].id", "[\"A2\",\"A3\"]")]
    public void A_dotted_path_goes_through_arrays(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("screens[?rule=0].name", "[\"Home\",\"Big Screen\"]")]
    [InlineData("screens[?rule!=0].name", "[\"Edit\"]")]
    [InlineData("screens[?rule=1][0].name", "\"Edit\"")]                        // right after a filter: the first match
    [InlineData("screens[?rule=0].length", "2")]
    [InlineData("screens[?rule=9]", "[]")]
    [InlineData("screens[?rule=9].name", "[]")]
    [InlineData("screens[?kind=web][?rule=1].name", "[\"Edit\"]")]               // a filter on the matches
    [InlineData("screens[?ok=true].name", "[\"Home\"]")]                         // booleans as text
    [InlineData("screens[?ok=false].name", "[\"Edit\"]")]
    [InlineData("screens[?ok=null].name", "[\"Big Screen\"]")]                   // null as text
    [InlineData("screens[?ok!=true].name", "[\"Edit\",\"Big Screen\"]")]
    [InlineData("screens[?name=Home].kind", "[\"web\"]")]
    [InlineData("screens[?name=\"Big Screen\"].kind", "[\"mobile\"]")]
    [InlineData("screens[?name='Big Screen'].kind", "[\"mobile\"]")]
    [InlineData("screens[?name=big screen].kind", "[]")]                         // case-sensitive
    [InlineData("screens[?name=Big Screen].kind", "[\"mobile\"]")]               // unquoted spaces are kept
    [InlineData("screens[?path=\"a.b/Home\"].name", "[\"Home\"]")]
    [InlineData("screens[?desc!=x].name", "[\"Home\",\"Edit\",\"Big Screen\"]")] // a missing field is not equal
    [InlineData("screens[?desc=x].name", "[]")]
    [InlineData("screens[?actions.length=1].name", "[]")]                        // a dotted field reads keys only
    [InlineData("screens[?rule == 1].name", "[\"Edit\"]")]
    [InlineData("settings[?source=project].key", "[\"a\",\"c.d\"]")]
    [InlineData("settings[?key=\"c.d\"].source", "[\"project\"]")]
    [InlineData("settings[?source=project].{key}", "[{\"key\":\"a\"},{\"key\":\"c.d\"}]")]
    public void Filters(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("name[?x=1]", "needs an array")]
    [InlineData("screens[?rule]", "a filter is")]
    [InlineData("screens[?=1]", "a filter is")]
    [InlineData("screens[?rule=1", "never closed")]
    [InlineData("screens[?name=\"Home]", "quote is never closed")]
    public void Filter_errors(string path, string contains) => Fails(path, contains);

    [Theory]
    [InlineData("{name,count}", "{\"name\":\"App\",\"count\":3}")]
    [InlineData("screens[*].{name,kind}", "[{\"name\":\"Home\",\"kind\":\"web\"},{\"name\":\"Edit\",\"kind\":\"web\"},{\"name\":\"Big Screen\",\"kind\":\"mobile\"}]")]
    [InlineData("screens[*].{name, desc}", "[{\"name\":\"Home\"},{\"name\":\"Edit\",\"desc\":\"the editor\"},{\"name\":\"Big Screen\"}]")]
    [InlineData("screens[0].{name}", "{\"name\":\"Home\"}")]
    [InlineData("screens[?kind=web].{name}", "[{\"name\":\"Home\"},{\"name\":\"Edit\"}]")]
    [InlineData("empty[*].{a}", "[]")]
    [InlineData("{\"a b\"}", "{\"a b\":{\"x.y\":5}}")]
    public void Pick(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("{name,nope}", "no key 'nope'|the top level|name, count")]
    [InlineData("screens[*].{name,nope}", "no key 'nope'|'screens[*]'")]
    [InlineData("name.{x}", "picks fields of an object|a string")]
    [InlineData("screens.{name}", "picks fields of an object|array of 3 items")]
    [InlineData("{name", "never closed")]
    [InlineData("{}", "expected a field name")]
    [InlineData("{name,}", "expected a field name")]
    public void Pick_errors(string path, string contains) => Fails(path, contains);

    [Theory]
    [InlineData("keys", "[\"name\",\"count\",\"ratio\",\"on\",\"none\",\"empty\",\"emptyObj\",\"screens\",\"attrs\",\"matrix\",\"settings\",\"a b\"]")]
    [InlineData("screens[0].keys", "[\"name\",\"kind\",\"rule\",\"ok\",\"path\",\"actions\"]")]
    [InlineData("length", "12")]
    [InlineData("name.length", "3")]
    [InlineData("empty.length", "0")]
    [InlineData("emptyObj.length", "0")]
    [InlineData("emptyObj.keys", "[]")]
    [InlineData("attrs[0].length", "50")]                                        // a real key wins over length
    public void Keys_and_length(string path, string expected) => Assert.Equal(expected, Ok(path));

    [Theory]
    [InlineData("screens.keys", "'keys' lists the names of an object|array of 3 items")]
    [InlineData("count.length", "no key 'length'|a number")]
    [InlineData("on.keys", "a boolean")]
    public void Keys_and_length_errors(string path, string contains) => Fails(path, contains);

    [Theory]
    [InlineData("screens.", "ends with '.'")]
    [InlineData("screens..name", "'..'")]
    [InlineData("screens[", "never closed")]
    [InlineData("screens[0", "never closed")]
    [InlineData("screens[*", "expected ']'")]
    [InlineData("screens]", "unexpected ']'")]
    [InlineData("screens,name", "unexpected ','")]
    [InlineData("\"screens", "quote is never closed")]
    [InlineData("a.b.c", "no key 'a'|the top level|name, count")]
    [InlineData("screens[0].", "ends with '.'")]
    public void Syntax_errors(string path, string contains) => Fails(path, contains);

    [Fact]
    public void A_syntax_error_prints_the_syntax_line() => Assert.Contains("Syntax: ", Ok("screens[x]"));

    [Fact]
    public void Roots_that_are_not_objects()
    {
        var root = JsonNode.Parse("""[ {"a":1,"b":[1,2]}, {"a":2,"b":[]} ]""")!;
        var f = new Failures();
        f.Check(SelectPath.Evaluate(root, "[*].a")!.ToJsonString() == "[1,2]", "root array [*].a");
        f.Check(SelectPath.Evaluate(root, "[0].b[1]")!.ToJsonString() == "2", "root array [0].b[1]");
        f.Check(SelectPath.Evaluate(root, "length")!.ToJsonString() == "2", "root array length");
        f.Check(SelectPath.Evaluate(root, "[?a=2].b")!.ToJsonString() == "[[]]", "root filter then a field that is an empty array");
        f.Check(SelectPath.Evaluate(JsonNode.Parse("[]"), "[*].x")!.ToJsonString() == "[]", "empty root array");
        f.Check(SelectPath.Evaluate(JsonNode.Parse("\"s\""), "length")!.ToJsonString() == "1", "string root length");
        f.Check(SelectPath.Evaluate(JsonNode.Parse("{\"a\":[{\"b\":null}]}"), "a[*].b")!.ToJsonString() == "[null]", "null values are kept");
        f.Done();
    }

    [Fact]
    public void Selecting_does_not_change_the_tree()
    {
        var before = Doc.ToJsonString();
        SelectPath.Evaluate(Doc, "screens[*].{name}");
        SelectPath.Evaluate(Doc, "screens[*].actions[*]");
        Assert.Equal(before, Doc.ToJsonString());
    }

    [Fact]
    public void Take_removes_the_option_and_returns_the_path()
    {
        var f = new Failures();
        var rest = SelectPath.Take(["inspect", "A.oml", "--select", "a.b", "--own"], out var p);
        f.Check(p == "a.b" && rest.SequenceEqual(["inspect", "A.oml", "--own"]), "Take --select <path>");
        rest = SelectPath.Take(["find", "X", "A.oml", "--select=m[*].n"], out p);
        f.Check(p == "m[*].n" && rest.SequenceEqual(["find", "X", "A.oml"]), "Take --select=<path>");
        rest = SelectPath.Take(["inspect", "A.oml"], out p);
        f.Check(p is null && rest.SequenceEqual(["inspect", "A.oml"]), "Take without --select");
        f.Done();
    }

    [Fact]
    public void Take_without_a_path_says_what_to_give()
    {
        var e = Assert.Throws<SelectError>(() => SelectPath.Take(["inspect", "A.oml", "--select"], out _));
        Assert.Contains("needs a path", e.Message);
        Assert.Contains("Syntax:", e.Message);
    }

    [Fact]
    public void Strip_and_Has()
    {
        var f = new Failures();
        f.Check(SelectPath.Strip(["a", "--select", "x", "b"]).SequenceEqual(["a", "b"]), "Strip");
        f.Check(SelectPath.Strip(["a", "--select"]).SequenceEqual(["a"]), "Strip without a path");
        f.Check(SelectPath.Has(["a", "--select=x"]) && !SelectPath.Has(["a", "--selectx"]), "Has");
        f.Done();
    }

    [Fact]
    public void Apply_selects_from_what_a_command_printed()
    {
        var f = new Failures();
        var (code, text) = SelectPath.Apply("screens[*].name", 0, Doc.ToJsonString());
        f.Check(code == 0 && text == "[\"Home\",\"Edit\",\"Big Screen\"]", "Apply: " + text);
        (code, text) = SelectPath.Apply("name", 1, Doc.ToJsonString() + "\r\n");
        f.Check(code == 1 && text == "\"App\"", "Apply keeps the command's exit code and prints a string as JSON: " + text);
        (code, text) = SelectPath.Apply("nope", 0, Doc.ToJsonString());
        f.Check(code == 2 && text.Contains("\"error\"") && text.Contains("no key 'nope'") && text.Contains("name, count"), "Apply on a missing path: " + text);
        (code, text) = SelectPath.Apply("name", 0, "{\"name\":\"café\"}");
        f.Check(code == 0 && text == "\"caf\\u00E9\"", "Apply writes ASCII: " + text);
        (code, text) = SelectPath.Apply("big", 0, "{\"big\":12345678901234567890123}");
        f.Check(code == 0 && text == "12345678901234567890123", "Apply keeps a big number as it is: " + text);
        (code, text) = SelectPath.Apply("[*]", 0, "{\"a\":1}");
        f.Check(code == 2 && text.Contains("needs an array"), "Apply [*] on an object: " + text);
        f.Done();
    }

    [Fact]
    public void Apply_keeps_a_failed_commands_answer_whole()
    {
        var f = new Failures();
        var (code, text) = SelectPath.Apply("x", 1, "{\"error\":\"boom\",\"hint\":\"h\"}");
        f.Check(code == 1 && text == "{\"error\":\"boom\",\"hint\":\"h\"}", "Apply keeps an error answer whole: " + text);
        (code, text) = SelectPath.Apply("x", 2, "usage: oml thing\nmore text");
        f.Check(code == 2 && text == "usage: oml thing\nmore text", "Apply keeps a failed command's own text and exit code: " + text);
        (code, text) = SelectPath.Apply("x", 3, "");
        f.Check(code == 3 && text == "", "Apply keeps a failed command's exit code when it printed nothing: " + text);
        f.Done();
    }

    [Fact]
    public void Apply_refuses_text_and_nothing()
    {
        var f = new Failures();
        var (code, text) = SelectPath.Apply("x", 0, "usage: oml thing\nmore text");
        f.Check(code == 2 && text.Contains("printed text"), "Apply on text: " + text);
        (code, text) = SelectPath.Apply("x", 0, "   ");
        f.Check(code == 2 && text.Contains("printed nothing"), "Apply on nothing: " + text);
        f.Done();
    }

    [Theory]
    [InlineData("screens[*].actions[*].id", "[\"A1\",\"A2\",\"A3\"]")]
    [InlineData("screens[*].{name,ids:actions[*].id}", "[{\"name\":\"Home\",\"ids\":[\"A1\",\"A2\"]},{\"name\":\"Edit\",\"ids\":[\"A3\"]},{\"name\":\"Big Screen\",\"ids\":[]}]")]
    [InlineData("screens[*].{n:name}", "[{\"n\":\"Home\"},{\"n\":\"Edit\"},{\"n\":\"Big Screen\"}]")]
    [InlineData("screens[0].{first:actions[0].id,count:actions.length}", "{\"first\":\"A1\",\"count\":2}")]
    [InlineData("screens[*].{name,saves:actions[?type=save].id}", "[{\"name\":\"Home\",\"saves\":[\"A2\"]},{\"name\":\"Edit\",\"saves\":[\"A3\"]},{\"name\":\"Big Screen\",\"saves\":[]}]")]
    [InlineData("screens[*].{\"the name\":name}", "[{\"the name\":\"Home\"},{\"the name\":\"Edit\"},{\"the name\":\"Big Screen\"}]")]
    [InlineData("screens[?kind=web].{n:name,sub:{id:actions[0].id}}", "[{\"n\":\"Home\",\"sub\":{\"id\":\"A1\"}},{\"n\":\"Edit\",\"sub\":{\"id\":\"A3\"}}]")]
    public void Projection_with_key_and_path(string path, string expected) =>
        Assert.Equal(expected, Ok(path));

    [Fact]
    public void Projection_with_path_keeps_errors_clear()
    {
        Fails("screens[*].{n:}", "expected a path after ':'");
        Fails("screens[*].{n:actions[}", "never closed");
        Fails("screens[*].{n:actions[x]}", "not an index");
        Fails("screens[0].{n:nope}", "no key 'nope'");
        Fails("screens[*].{name", "never closed");
        Fails("screens[*].{name[*]}", "expected ',' or '}'");
        Fails("screens[*].{zzz}", "no key 'zzz'");
    }

    static void Fails(string path, string contains)
    {
        var got = Ok(path);
        var needed = contains.Split('|');
        Assert.True(got.StartsWith("ERROR ") && needed.All(got.Contains), $"{path}: expected an error with [{string.Join(" | ", needed)}], got {got}");
    }
}
