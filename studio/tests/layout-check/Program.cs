// The layout check: runs FlowLayout.Arrange on the corpus (Corpus.cs), one flow at a time, and compares each flow's
// result (every node's position, every note's position and text, the report) with positions.txt, a digest per flow.
// LAYOUT.md makes this layout the standard, so a change that moves one node by one unit fails here.
//   LayoutCheck [--golden <file>]          check; exit 0 when every flow matches, 1 when one differs
//   LayoutCheck --write [--golden <file>]  write the digests from the layout as it is (only from an unchanged layout)
//   LayoutCheck --dump <path>              print the full result of the flows whose path contains <path>
//   LayoutCheck --dump / --extra <count>   the same over count more generated flows: run it with the layout before
//                                          and after a change and compare the two outputs
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using LayoutCheck;
using ServiceStudioBridge.Layout;

var golden = Path.Combine(Path.GetDirectoryName(SourceFile())!, "positions.txt");
var write = false;
string? dump = null;
var extra = 0;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--write": write = true; break;
        case "--golden" when i + 1 < args.Length: golden = args[++i]; break;
        case "--dump" when i + 1 < args.Length: dump = args[++i]; break;
        case "--extra" when i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out extra):
            i++;
            break;
        default:
            Console.Error.WriteLine(
                $"unknown argument {args[i]}: use --write, --golden <file>, --dump <path> or --extra <count>");
            return 2;
    }
}
if (extra > 0 && dump == null)
{
    Console.Error.WriteLine("--extra goes with --dump: positions.txt pins the corpus only");
    return 2;
}

var clock = Stopwatch.StartNew();
var flows = Corpus.Build(extra);
var results = new List<(string Path, string Text)>();
foreach (var flow in flows) results.Add((flow.Path, Run(flow)));
results.Add(("(only)", RunOnly()));
clock.Stop();

if (dump != null)
{
    foreach (var (_, text) in results.Where(r => r.Path.Contains(dump, StringComparison.Ordinal))) Console.Write(text);
    return 0;
}

var lines = results.Select(r => $"{Digest(r.Text)} {r.Path}").ToList();
if (write)
{
    File.WriteAllText(golden, string.Join("\n", lines) + "\n");
    Console.WriteLine($"wrote {lines.Count} digests to {golden}");
    return 0;
}
if (!File.Exists(golden))
{
    Console.Error.WriteLine($"FAIL layout: no {golden}; write it from the unchanged layout with --write");
    return 1;
}
var expected = File.ReadAllLines(golden).Where(l => l.Length > 0).ToList();
var differing = lines.Where((line, i) => i >= expected.Count || expected[i] != line).ToList();
if (expected.Count != lines.Count || differing.Count > 0)
{
    Console.WriteLine(
        $"FAIL layout: {differing.Count} of {lines.Count} flows differ from {golden} ({expected.Count} expected)");
    foreach (var line in differing.Take(5))
        Console.Write(results.First(r => line.EndsWith(" " + r.Path, StringComparison.Ordinal)).Text);
    return 1;
}
var nodes = flows.Sum(f => f.Nodes.Count);
var kinds = string.Join(
    ", ",
    flows.SelectMany(f => f.Nodes).GroupBy(n => n.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));
Console.WriteLine(
    $"ok   layout: {flows.Count} flows, {nodes} nodes ({kinds}) placed as positions.txt says, "
    + $"in {clock.ElapsedMilliseconds} ms");
return 0;

// One flow laid out on its own: its nodes and notes in the model's order, then the report's line.
static string Run(Flow flow)
{
    var text = new StringBuilder();
    text.Append("# ").Append(flow.Path).Append('\n');
    try
    {
        var report = FlowLayout.Arrange([flow], []);
        Describe(text, flow);
        Report(text, report);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
        or IndexOutOfRangeException or NullReferenceException)
    {
        // The layout throwing on a flow is part of its behaviour too: pinned like a position.
        text.Append("threw ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
    }
    return text.ToString();
}

// The flows' filter: by path and by name together, then a name that matches nothing (the refusal lists every path).
static string RunOnly()
{
    var text = new StringBuilder("# (only)\n");
    var flows = Corpus.Build();
    Report(text, FlowLayout.Arrange(flows, ["/Chain", "Diamond", "Generated004", "ForEachRing3"]));
    foreach (var flow in flows.Where(f => f.Path is "/Chain" or "/Diamond" or "/Generated004" or "/ForEachRing3"))
        Describe(text, flow);
    try
    {
        FlowLayout.Arrange(flows.Take(3).ToList(), ["Chain", "NoSuchFlow"]);
        text.Append("no refusal\n");
    }
    catch (ArgumentException ex)
    {
        text.Append("refused: ").Append(ex.Message).Append('\n');
    }
    return text.ToString();
}

static void Describe(StringBuilder text, Flow flow)
{
    for (var i = 0; i < flow.Nodes.Count; i++)
    {
        var n = flow.Nodes[i];
        text.Append(CultureInfo.InvariantCulture, $"{i} {n.Kind} {n.X} {n.Y}");
        if (n.Kind == NodeKind.Comment) text.Append(' ').Append(n.Text == null ? "(null)" : Escape(n.Text));
        text.Append('\n');
    }
}

static void Report(StringBuilder text, LayoutReport report)
{
    text.Append(
        CultureInfo.InvariantCulture,
        $"report {report.Scanned} {report.Changing} {report.Moving} {report.Wrapping}\n");
    foreach (var line in report.Lines) text.Append("  ").Append(line).Append('\n');
}

static string Escape(string s) => "\""
    + s.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal)
    + "\"";

static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

static string SourceFile([CallerFilePath] string path = "") => path;
