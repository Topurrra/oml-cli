// `SelectTests.exe`: unit tests of --select (src/Shared/Terminal/SelectPath.cs). Every form of the syntax, the edge cases (empty
// arrays, missing keys, nested [*], filters on numbers, booleans and null as text, bad syntax, Take, Apply). Exit 1 when a case fails.
using System.Text.Json.Nodes;
using OmlCli;

var n = 0;
var failures = new List<string>();

void Check(bool ok, string what) { n++; if (!ok) failures.Add(what); }

var doc = JsonNode.Parse("""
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

string Ok(string path)
{
    try { return SelectPath.Evaluate(doc, path)?.ToJsonString() ?? "null"; }
    catch (SelectError e) { return "ERROR " + e.Message; }
}

void Is(string path, string expected) { var got = Ok(path); Check(got == expected, $"{path}: got {got}, expected {expected}"); }
void Fails(string path, params string[] contains)
{
    var got = Ok(path);
    Check(got.StartsWith("ERROR ") && contains.All(c => got.Contains(c)), $"{path}: expected an error with [{string.Join(" | ", contains)}], got {got}");
}

// Names and dots
Is("name", "\"App\"");
Is(".name", "\"App\"");
Is(".", doc.ToJsonString());
Is("", doc.ToJsonString());
Is("count", "3");
Is("ratio", "1.50");
Is("on", "true");
Is("none", "null");
Is("screens[0].name", "\"Home\"");
Is("screens.length", "3");
Is("screens[0].actions[1].type", "\"save\"");
Is("\"a b\".\"x.y\"", "5");
Is("a b.\"x.y\"", "5");
Is("[\"a b\"][\"x.y\"]", "5");

// Index, negative index
Is("screens[-1].name", "\"Big Screen\"");
Is("screens[-3].name", "\"Home\"");
Is("matrix[1][0]", "3");
Fails("screens[3]", "[3] is out of range", "3 items", "0..2");
Fails("screens[-4]", "out of range", "-1..-3");
Fails("empty[0]", "the array is empty");
Fails("name[0]", "needs an array", "a string");
Fails("screens[x]", "'[x]' is not an index");

// [*] and projections
Is("screens[*].name", "[\"Home\",\"Edit\",\"Big Screen\"]");
Is("screens[*].kind", "[\"web\",\"web\",\"mobile\"]");
Is("empty[*]", "[]");
Is("empty[*].x", "[]");
Is("screens[*].actions[*].id", "[\"A1\",\"A2\",\"A3\"]");   // nested [*] flattens
Is("screens[*].actions[0].id", "[\"A1\",\"A3\"]");           // [n] after a mapped step: per item; the empty one is skipped
Is("matrix[*][*]", "[1,2,3]");
Is("screens[*].desc", "[\"the editor\"]");                   // an item without the key is skipped
Is("screens[*].actions.length", "[2,1,0]");                  // length per item after a mapped step
Is("attrs[*].length", "[50]");                               // an item key named length wins over the count
Is("screens[*].length", "3");                                // no item has one: the count of the list
Is("screens[*][*].name", "[\"Home\",\"Edit\",\"Big Screen\"]");   // [*] right after [*] is already there
Is("matrix[*].length", "3");                                 // right after [*]: the count of the list
Is("screens[*][0]", "{\"name\":\"Home\",\"kind\":\"web\",\"rule\":0,\"ok\":true,\"path\":\"a.b/Home\",\"actions\":[{\"id\":\"A1\",\"type\":\"nav\"},{\"id\":\"A2\",\"type\":\"save\"}]}");
Is("screens[*][-1].name", "\"Big Screen\"");
Fails("screens[*].nmae", "no key 'nmae'", "'screens[*]'", "name, kind, rule");
Fails("screens[*].name.x", "no key 'x'", "a string");
Fails("name[*]", "[*] needs an array", "a string");
Is("screens.name", "[\"Home\",\"Edit\",\"Big Screen\"]");            // a dotted path goes through arrays
Is("screens.actions.id", "[\"A1\",\"A2\",\"A3\"]");                 // through two levels
Is("screens.actions[?type=save].id", "[\"A2\",\"A3\"]");
Is("screens.desc", "[\"the editor\"]");
Is("matrix.length", "3");                                            // length and keys stay the array's own
Is("matrix[*].length", "3");
Fails("screens.nmae", "no key 'nmae'", "'screens'", "name, kind, rule");
Fails("screens.actions.zzz", "no key 'zzz'", "id, type");
Fails("settings[?sorce=project]", "no key 'sorce'", "key, source");
Fails("screens[*].actions[?tpye=save]", "no key 'tpye'", "id, type");
Is("screens[*].actions[?type=save].id", "[\"A2\",\"A3\"]");
Fails("emptyObj.x", "no key 'x'", "none (an empty object)");
Fails("settings[*].zzz.q", "no key 'zzz'", "key, source");

// Filters
Is("screens[?rule=0].name", "[\"Home\",\"Big Screen\"]");
Is("screens[?rule!=0].name", "[\"Edit\"]");
Is("screens[?rule=1][0].name", "\"Edit\"");                    // right after a filter: the first match
Is("screens[?rule=0].length", "2");
Is("screens[?rule=9]", "[]");
Is("screens[?rule=9].name", "[]");
Is("screens[?kind=web][?rule=1].name", "[\"Edit\"]");          // a filter on the matches
Is("screens[?ok=true].name", "[\"Home\"]");                    // booleans as text
Is("screens[?ok=false].name", "[\"Edit\"]");
Is("screens[?ok=null].name", "[\"Big Screen\"]");              // null as text
Is("screens[?ok!=true].name", "[\"Edit\",\"Big Screen\"]");
Is("screens[?name=Home].kind", "[\"web\"]");
Is("screens[?name=\"Big Screen\"].kind", "[\"mobile\"]");
Is("screens[?name='Big Screen'].kind", "[\"mobile\"]");
Is("screens[?name=big screen].kind", "[]");                    // case-sensitive
Is("screens[?name=Big Screen].kind", "[\"mobile\"]");          // unquoted spaces are kept
Is("screens[?path=\"a.b/Home\"].name", "[\"Home\"]");
Is("screens[?desc!=x].name", "[\"Home\",\"Edit\",\"Big Screen\"]");   // a missing field is not equal
Is("screens[?desc=x].name", "[]");
Is("screens[?actions.length=1].name", "[]");                   // a dotted field reads keys only
Is("screens[?rule == 1].name", "[\"Edit\"]");
Is("settings[?source=project].key", "[\"a\",\"c.d\"]");
Is("settings[?key=\"c.d\"].source", "[\"project\"]");
Is("screens[*].actions[?type=save].id", "[\"A2\",\"A3\"]");
Is("settings[?source=project].{key}", "[{\"key\":\"a\"},{\"key\":\"c.d\"}]");
Is("ratio", "1.50");
Fails("name[?x=1]", "needs an array");
Fails("screens[?rule]", "a filter is");
Fails("screens[?=1]", "a filter is");
Fails("screens[?rule=1", "never closed");
Fails("screens[?name=\"Home]", "quote is never closed");

// Pick
Is("{name,count}", "{\"name\":\"App\",\"count\":3}");
Is("screens[*].{name,kind}", "[{\"name\":\"Home\",\"kind\":\"web\"},{\"name\":\"Edit\",\"kind\":\"web\"},{\"name\":\"Big Screen\",\"kind\":\"mobile\"}]");
Is("screens[*].{name, desc}", "[{\"name\":\"Home\"},{\"name\":\"Edit\",\"desc\":\"the editor\"},{\"name\":\"Big Screen\"}]");
Is("screens[0].{name}", "{\"name\":\"Home\"}");
Is("screens[?kind=web].{name}", "[{\"name\":\"Home\"},{\"name\":\"Edit\"}]");
Is("empty[*].{a}", "[]");
Is("{\"a b\"}", "{\"a b\":{\"x.y\":5}}");
Fails("{name,nope}", "no key 'nope'", "the top level", "name, count");
Fails("screens[*].{name,nope}", "no key 'nope'", "'screens[*]'");
Fails("name.{x}", "picks fields of an object", "a string");
Fails("screens.{name}", "picks fields of an object", "array of 3 items");
Fails("{name", "never closed");
Fails("{}", "expected a field name");
Fails("{name,}", "expected a field name");

// keys, length
Is("keys", "[\"name\",\"count\",\"ratio\",\"on\",\"none\",\"empty\",\"emptyObj\",\"screens\",\"attrs\",\"matrix\",\"settings\",\"a b\"]");
Is("screens[0].keys", "[\"name\",\"kind\",\"rule\",\"ok\",\"path\",\"actions\"]");
Is("length", "12");
Is("name.length", "3");
Is("empty.length", "0");
Is("emptyObj.length", "0");
Is("emptyObj.keys", "[]");
Is("attrs[0].length", "50");                               // a real key wins over length
Fails("screens.keys", "'keys' lists the names of an object", "array of 3 items");
Fails("count.length", "no key 'length'", "a number");
Fails("on.keys", "a boolean");

// Syntax errors
Fails("screens.", "ends with '.'");
Fails("screens..name", "'..'");
Fails("screens[", "never closed");
Fails("screens[0", "never closed");
Fails("screens[*", "expected ']'");
Fails("screens]", "unexpected ']'");
Fails("screens,name", "unexpected ','");
Fails("\"screens", "quote is never closed");
Fails("a.b.c", "no key 'a'", "the top level", "name, count");
Fails("screens[0].", "ends with '.'");
Check(Ok("screens[x]").Contains("Syntax: "), "a syntax error prints the syntax line");

// A value that is itself JSON: arrays at the root
var root = JsonNode.Parse("""[ {"a":1,"b":[1,2]}, {"a":2,"b":[]} ]""")!;
Check(SelectPath.Evaluate(root, "[*].a")!.ToJsonString() == "[1,2]", "root array [*].a");
Check(SelectPath.Evaluate(root, "[0].b[1]")!.ToJsonString() == "2", "root array [0].b[1]");
Check(SelectPath.Evaluate(root, "length")!.ToJsonString() == "2", "root array length");
Check(SelectPath.Evaluate(root, "[?a=2].b")!.ToJsonString() == "[[]]", "root filter then a field that is an empty array");
Check(SelectPath.Evaluate(JsonNode.Parse("[]"), "[*].x")!.ToJsonString() == "[]", "empty root array");
Check(SelectPath.Evaluate(JsonNode.Parse("\"s\""), "length")!.ToJsonString() == "1", "string root length");
Check(SelectPath.Evaluate(JsonNode.Parse("{\"a\":[{\"b\":null}]}"), "a[*].b")!.ToJsonString() == "[null]", "null values are kept");

// The selected value is a copy: selecting twice from the same tree works and the tree is unchanged
var before = doc.ToJsonString();
SelectPath.Evaluate(doc, "screens[*].{name}");
SelectPath.Evaluate(doc, "screens[*].actions[*]");
Check(doc.ToJsonString() == before, "the tree is not changed by selecting");

// Take
{
    var rest = SelectPath.Take(["inspect", "A.oml", "--select", "a.b", "--own"], out var p);
    Check(p == "a.b" && rest.SequenceEqual(["inspect", "A.oml", "--own"]), "Take --select <path>");
    rest = SelectPath.Take(["find", "X", "A.oml", "--select=m[*].n"], out p);
    Check(p == "m[*].n" && rest.SequenceEqual(["find", "X", "A.oml"]), "Take --select=<path>");
    rest = SelectPath.Take(["inspect", "A.oml"], out p);
    Check(p is null && rest.SequenceEqual(["inspect", "A.oml"]), "Take without --select");
    try { SelectPath.Take(["inspect", "A.oml", "--select"], out p); Check(false, "Take --select with no path must throw"); }
    catch (SelectError e) { Check(e.Message.Contains("needs a path") && e.Message.Contains("Syntax:"), "Take error text: " + e.Message); }
    Check(SelectPath.Strip(["a", "--select", "x", "b"]).SequenceEqual(["a", "b"]), "Strip");
    Check(SelectPath.Strip(["a", "--select"]).SequenceEqual(["a"]), "Strip without a path");
    Check(SelectPath.Has(["a", "--select=x"]) && !SelectPath.Has(["a", "--selectx"]), "Has");
}

// Apply: what a command printed
{
    var (code, text) = SelectPath.Apply("screens[*].name", 0, doc.ToJsonString());
    Check(code == 0 && text == "[\"Home\",\"Edit\",\"Big Screen\"]", "Apply: " + text);
    (code, text) = SelectPath.Apply("name", 1, doc.ToJsonString() + "\r\n");
    Check(code == 1 && text == "\"App\"", "Apply keeps the command's exit code and prints a string as JSON: " + text);
    (code, text) = SelectPath.Apply("nope", 0, doc.ToJsonString());
    Check(code == 2 && text.Contains("\"error\"") && text.Contains("no key 'nope'") && text.Contains("name, count"), "Apply on a missing path: " + text);
    (code, text) = SelectPath.Apply("x", 1, "{\"error\":\"boom\",\"hint\":\"h\"}");
    Check(code == 1 && text == "{\"error\":\"boom\",\"hint\":\"h\"}", "Apply keeps an error answer whole: " + text);
    (code, text) = SelectPath.Apply("x", 2, "usage: oml thing\nmore text");
    Check(code == 2 && text == "usage: oml thing\nmore text", "Apply keeps a failed command's own text and exit code: " + text);
    (code, text) = SelectPath.Apply("x", 3, "");
    Check(code == 3 && text == "", "Apply keeps a failed command's exit code when it printed nothing: " + text);
    (code, text) = SelectPath.Apply("x", 0, "usage: oml thing\nmore text");
    Check(code == 2 && text.Contains("printed text"), "Apply on text: " + text);
    (code, text) = SelectPath.Apply("x", 0, "   ");
    Check(code == 2 && text.Contains("printed nothing"), "Apply on nothing: " + text);
    (code, text) = SelectPath.Apply("name", 0, "{\"name\":\"café\"}");
    Check(code == 0 && text == "\"caf\\u00E9\"", "Apply writes ASCII: " + text);
    (code, text) = SelectPath.Apply("big", 0, "{\"big\":12345678901234567890123}");
    Check(code == 0 && text == "12345678901234567890123", "Apply keeps a big number as it is: " + text);
    (code, text) = SelectPath.Apply("[*]", 0, "{\"a\":1}");
    Check(code == 2 && text.Contains("needs an array"), "Apply [*] on an object: " + text);
}

Console.WriteLine($"select unit tests: {n} checks, {failures.Count} failed");
foreach (var f in failures) Console.WriteLine("FAIL " + f);
return failures.Count == 0 ? 0 : 1;
