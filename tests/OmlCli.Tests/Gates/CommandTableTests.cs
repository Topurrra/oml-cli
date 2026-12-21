using OmlCli.Cli;
using CoreCli = OmlCli.Core.Commands.Cli;

namespace OmlCli.Tests.Gates;

// What oml mcp's tools and the dashboard may run (src/Cli/CommandTable.cs): McpToolsOfLine over every command,
// subcommand and option the rules name, the dashboard's rules against Core's own list, and the dashboard's Host, Origin
// and key checks (src/Dashboard/Dashboard.cs). tests/mcp-check.ps1 and tests/dashboard-check.ps1 run them through oml.exe.
public class CommandTableTests
{
    // McpToolsOfLine before its rules became the McpRules table, kept as the reference the table must agree with.
    static string[] Reference(string[] a)
    {
        var (cmd, sub) = (a.FirstOrDefault() ?? "", a.Length > 1 ? a[1] : "");
        if (cmd == "afk") return sub is "show" or "list" ? ["read"] : ["write"];
        if (cmd == "memory" && sub is "add" or "retract" or "dream" or "init") return ["write"];
        if (cmd == "map" && sub == "build") return ["write"];
        if (cmd == "map" && a.Contains("--html")) return ["write"];
        if (cmd == "studio" && sub == "open") return ["gated"];
        if (cmd == "studio" && sub == "performance" && a.Contains("--reset")) return ["write"];
        if (cmd == "studio" && sub == "pull") return ["write"];
        if (cmd == "studio" && sub == "permit") return a.Length > 2 ? [] : ["read"];
        if (cmd == "studio" && sub is "start" or "setup") return ["gated"];
        if (cmd == "apply" && a.Contains("--user-approved")) return ["gated"];
        if (cmd == "skills" && sub is "add" or "remove") return ["write"];
        if (cmd == "skills" && sub == "sync") return ["gated"];
        if (cmd == "doc" && sub == "library")
            return a.Length > 2 && a[2] is "fetch" or "update" ? ["gated"] : ["read"];
        if (cmd == "spec" && sub is "model-types" or "widget-types" or "expr") return ["read"];
        if (cmd == "map" && sub == "mock") return [];
        if (cmd == "test" && sub == "data" && a.Length > 2 && a[2] is "allow" or "create" or "update" or "cleanup")
            return ["gated"];
        var tools = CommandTable.All.FirstOrDefault(c => c.Name == cmd)?.Mcp?.Split(' ') ?? [];
        return tools.Contains("read") && CommandTable.WritesFile(a) ? ["write"] : tools;
    }

    static readonly string[] Words =
    [
        "show", "list", "plan", "report", "add", "retract", "dream", "init", "recall", "build", "impact", "mock", "open",
        "performance", "pull", "permit", "start", "setup", "tabs", "sync", "remove", "library", "fetch", "update", "model-types",
        "widget-types", "expr", "check", "data", "allow", "create", "cleanup", "module", "bdd", "x.oml",
    ];

    // The third words any rule looks at, and one it does not.
    static readonly string[] Thirds = ["fetch", "update", "allow", "create", "cleanup", "module", "x.oml"];

    static readonly string[][] Tails =
        [[], ["--reset"], ["--html"], ["--user-approved"], ["--out", "f.json"], ["--json"], ["x"]];

    [Fact]
    public void Mcp_rules_classify_every_line_as_before()
    {
        var commands = CommandTable.All.Select(c => c.Name).Append("").Append("nosuch").ToArray();
        var differ = new List<string>();
        foreach (var command in commands)
            foreach (var second in Words.Cast<string?>().Prepend(null))
                foreach (var third in second is null ? new string?[] { null } : Thirds.Cast<string?>().Prepend(null))
                    foreach (var tail in Tails)
                    {
                        string[] line =
                            [.. new[] { command, second, third }.Where(w => w is not null).Cast<string>(), .. tail];
                        var (now, before) = (CommandTable.McpToolsOfLine(line), Reference(line));
                        if (!now.SequenceEqual(before))
                            differ.Add($"{string.Join(' ', line)}: [{string.Join(',', now)}], was [{string.Join(',', before)}]");
                    }
        Assert.True(differ.Count == 0, string.Join(Environment.NewLine, differ.Take(20)));
    }

    [Theory]
    [InlineData("inspect App.oml", "read")]
    [InlineData("inspect App.oml --out x.json", "write")]
    [InlineData("openapi App.oml", "write")]
    [InlineData("architecture --publish-order", "read")]
    [InlineData("apply A.oml s.json B.oml", "write")]
    [InlineData("apply A.oml s.json --user-approved", "gated")]
    [InlineData("install A.oml", "gated")]
    [InlineData("studio open A.oml", "gated")]
    [InlineData("studio permit", "read")]
    [InlineData("studio permit grant", "")]
    [InlineData("doc library fetch", "gated")]
    [InlineData("map mock", "")]
    [InlineData("dashboard", "")]
    [InlineData("code run", "")]
    public void Mcp_tools_of_a_line(string line, string tools) =>
        Assert.Equal(tools, string.Join(' ', CommandTable.McpToolsOfLine(line.Split(' '))));

    [Fact]
    public void Every_rule_names_a_command_of_the_table()
    {
        var names = CommandTable.All.Select(c => c.Name).ToHashSet();
        Assert.All(CommandTable.McpRules, r => Assert.Contains(r.Form.Words.Split(' ')[0], names));
    }

    [Fact]
    public void Tool_descriptions_name_every_rule_of_their_tool()
    {
        foreach (var tool in new[] { "read", "write", "gated" })
            foreach (var rule in CommandTable.McpRules.Where(r => r.Tools.Contains(tool)))
                Assert.Contains(rule.Form.Text, CommandTable.McpSummary(tool));
    }

    // The forms the launcher sends to Core are exactly the ones Core lets by on its own (the second lock).
    [Fact]
    public void Dashboard_core_forms_are_cores_own_list()
    {
        var forms =
            CommandTable.DashboardRules.Where(r => !r.Launcher && r.Refusal is null)
                .SelectMany(
                    r => r.Form.Next is { Length: > 0 } next
                        ? next.Select(n => r.Form.Words + " " + n) : [r.Form.Words])
                .Order(StringComparer.Ordinal);
        Assert.Equal(CoreCli.DashboardAllowed.Order(StringComparer.Ordinal), forms);
    }

    [Theory]
    [InlineData("inspect A.oml", "core")]
    [InlineData("studio apps", "launcher")]
    [InlineData("studio tabs", "core")]
    [InlineData("learn report", "launcher")]
    [InlineData("learn accept 1", "refused")]
    [InlineData("afk show", "launcher")]
    [InlineData("afk plan", "refused")]
    [InlineData("map build", "refused")]
    [InlineData("map uses X", "launcher")]
    [InlineData("memory add x", "launcher")]
    [InlineData("memory list", "refused")]
    [InlineData("test bdd A.oml", "core")]
    [InlineData("test scenarios A.oml", "none")]
    [InlineData("app pack x", "none")]
    [InlineData("install A.oml", "none")]
    [InlineData("apply A.oml s.json", "none")]
    public void Dashboard_rule_of_a_line(string line, string expected)
    {
        var rule = CommandTable.DashboardRuleOf(line.Split(' '));
        var actual = rule is null ? "none" : rule.Refusal is not null ? "refused" : rule.Launcher ? "launcher" : "core";
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("127.0.0.1:4100", true)]
    [InlineData("localhost:4100", true)]
    [InlineData("127.0.0.1:4101", false)]
    [InlineData("evil.example:4100", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData(null, false)]
    public void Dashboard_host(string? host, bool allowed) => Assert.Equal(allowed, Dashboard.HostAllowed(host, 4100));

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://127.0.0.1:4100", true)]
    [InlineData("http://localhost:4100", true)]
    [InlineData("https://127.0.0.1:4100", false)]
    [InlineData("http://evil.example", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    public void Dashboard_origin(string? origin, bool allowed) =>
        Assert.Equal(allowed, Dashboard.OriginAllowed(origin, 4100));

    [Theory]
    [InlineData("k3y", true)]
    [InlineData("k3", false)]
    [InlineData("K3Y", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Dashboard_key(string? given, bool matches) => Assert.Equal(matches, Dashboard.KeyMatches(given, "k3y"));
}
