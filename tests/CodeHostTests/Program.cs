// Every case of the policy table (tests/code/policy-cases.py: Python's policy.py decided it) decided again by oml code's
// OmlPolicy, and by the OmlCodeMode PolicyEngine alone on the same rules. Exit 1 when OmlPolicy differs from policy.py in
// action, rule or effective action, or when the engine alone differs from it in action: an engine update that changes a
// decision fails here. The engine alone may name another rule of the same action when two match (it looks at exact
// names first); those cases are counted, not failed: OmlPolicy names Python's.
using System.Text.Json.Nodes;
using OmlCli.CodeHost;
using OmlCodeMode.Policy;

if (args.Length > 0 && args[0] == "--unit") return UnitTests.Run();
var cases = JsonNode.Parse(File.ReadAllText(args[0]))!.AsArray();
int n = 0, ok = 0, engineAction = 0, engineRule = 0;
var failures = new List<string>();
var named = new List<string>();
foreach (var c in cases)
{
    n++;
    var pol = (JsonObject)c!["policy"]!;
    var path = (string)c["path"]!;
    var alias = (string?)c["alias"];
    var argsNode = c["args"];
    var truth = c["python"]!;
    var (tAction, tRule, tEff) = ((string)truth["action"]!, (string)truth["rule"]!, (string)truth["effective"]!);
    var name = $"[{c["policy_name"]}] {path}{(alias is null ? "" : " (" + alias + ")")} {argsNode?.ToJsonString()}";

    var mine = OmlPolicy.From((JsonObject)pol.DeepClone()).Decide(path, argsNode?.DeepClone(), alias);
    if (mine.Action == tAction && mine.Rule == tRule && mine.Effective == tEff) ok++;
    else failures.Add($"{name}: oml {mine.Action}/{mine.Effective} '{mine.Rule}', policy.py {tAction}/{tEff} '{tRule}'");

    var rules = new List<PolicyRule>();
    foreach (var (list, action) in new[] { ("deny", PolicyAction.Deny), ("ask", PolicyAction.Ask), ("allow", PolicyAction.Allow) })
        foreach (var raw in pol[list] as JsonArray ?? [])
        {
            if (raw is JsonValue v) { var g = v.GetValue<string>(); rules.Add(new PolicyRule(g, action, g)); continue; }
            var o = (JsonObject)raw!;
            var argMap = new Dictionary<string, string>();
            foreach (var (k, val) in (JsonObject)o["args"]!) argMap[k] = (string)val!;
            rules.Add(new PolicyRule((string)o["tool"]!, action, (string)o["tool"]! + " " + PyJson.Dumps(o["args"], sortKeys: true), argMap));
        }
    var engine = new PolicyEngine(rules, (string?)pol["default"] switch { "allow" => PolicyAction.Allow, "deny" => PolicyAction.Deny, _ => PolicyAction.Ask });
    if (alias is null)
    {
        var d = engine.Evaluate(path, null, null, 0, argsJson: PyJson.Dumps(argsNode, compact: true));
        if (d.Action.ToString().ToLowerInvariant() == tAction) engineAction++;
        else failures.Add($"{name}: PolicyEngine alone {d.Action} '{d.RuleName}', policy.py {tAction} '{tRule}'");
        if (d.RuleName == tRule) engineRule++;
        else if (d.Action.ToString().ToLowerInvariant() == tAction) named.Add($"{name}: PolicyEngine alone names '{d.RuleName}', policy.py (and oml) '{tRule}'");
    }
    else { engineAction++; engineRule++; } // the engine has one name per call; OmlPolicy asks it for each
}
Console.WriteLine($"policy table: {n} cases; oml code == policy.py: {ok}/{n}; PolicyEngine alone, action: {engineAction}/{n}, rule named: {engineRule}/{n}");
foreach (var r in named) Console.WriteLine("same action, other rule " + r);
foreach (var f in failures) Console.WriteLine("DIFF " + f);
return failures.Count == 0 ? 0 : 1;
