using System.Text.Json;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class FlowLayoutTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Flows_are_laid_out_top_down_without_overlaps_or_crossings()
    {
        var (blank, dir, failures) = Start();
        FlowLayoutTest(blank, dir, failures);
        Done(failures);
    }

    static void FlowLayoutTest(string blank, string dir, List<string> failures)
    {
        var path = Path.Combine(dir, "layout.json");
        string? Build(string source, string spec, string name)
        {
            File.WriteAllText(path, spec);
            var output = Path.Combine(dir, "layout-" + name + ".oml");
            var (code, report) = Apply.Execute(source, path, output);
            if (code == 0) return output;
            failures.Add("flow layout " + name + ": " + JsonSerializer.Serialize(report));
            return null;
        }
        void Require(bool condition, string message) { if (!condition) failures.Add("flow layout: " + message); }
        Dictionary<string, (int x, int y)> Positions(IObjectSignature root) => ProductionRules.Walk(root)
            .OfType<IFlowNode>().ToDictionary(n => n.GlobalKey.ToString()!, n => (n.HorizontalPosition, n.VerticalPosition));
        void Same(IObjectSignature root, Dictionary<string, (int x, int y)> expected, string message)
        {
            var actual = Positions(root);
            Require(actual.OrderBy(p => p.Key).SequenceEqual(expected.OrderBy(p => p.Key)), message + ": "
                + string.Join("; ", ProductionRules.Walk(root).OfType<IFlowNode>()
                    .Where(n => !expected.TryGetValue(n.GlobalKey.ToString()!, out var old)
                        || old != (n.HorizontalPosition, n.VerticalPosition))
                    .Select(n => $"{Model.NameOf(n)} {expected.GetValueOrDefault(n.GlobalKey.ToString()!)} -> ({n.HorizontalPosition}, {n.VerticalPosition})")));
        }
        void Check(IObjectSignature owner)
        {
            var nodes = FlowLayout.Nodes(owner).Where(n => !FlowLayout.IsComment(n)).ToList();
            for (var i = 0; i < nodes.Count; i++)
                for (var j = i + 1; j < nodes.Count; j++)
                    // Actual Studio default node bounds, independently measured with oml spec model-types NodeSizes.
                    Require(Math.Abs(nodes[i].HorizontalPosition - nodes[j].HorizontalPosition) >= 914
                        || Math.Abs(nodes[i].VerticalPosition - nodes[j].VerticalPosition) >= 928,
                        $"overlap in {Model.NameOf(owner)}: {Model.NameOf(nodes[i])}, {Model.NameOf(nodes[j])}");
            // Below, or right on the same row (a comb's Switch beside the Start, a comb row's End).
            static bool After(IFlowNode a, IFlowNode b) => a.VerticalPosition < b.VerticalPosition
                || (a.VerticalPosition == b.VerticalPosition && a.HorizontalPosition < b.HorizontalPosition);
            foreach (var start in nodes.OfType<IStartNode>())
                foreach (var (target, _) in FlowLayout.Edges(start))
                    Require(After(start, target), "Start is not above its successor");
            // An End beside its predecessor on its row may sit on either side (an End between two paths on one row).
            foreach (var from in nodes)
                foreach (var (target, _) in FlowLayout.Edges(from).Where(e => e.target is IEndNode))
                    Require(After(from, target) || from.VerticalPosition == target.VerticalPosition, "End is not below its predecessor");
            foreach (var note in FlowLayout.Nodes(owner).Where(FlowLayout.IsComment))
                foreach (var node in nodes)
                    Require(Math.Abs(note.HorizontalPosition - node.HorizontalPosition) >= 914
                        || Math.Abs(note.VerticalPosition - node.VerticalPosition) >= 928, "node overlaps fixed comment");
        }

        // Every node but Start on whole grid steps from 0 (Start stays at Studio's y 800, half a step off).
        void OnGrid(IObjectSignature owner, string when)
        {
            foreach (var node in FlowLayout.Nodes(owner).Where(n => !FlowLayout.IsComment(n) && n is not IStartNode))
                Require(node.VerticalPosition == FlowLayout.Snap(node.VerticalPosition, FlowLayout.Grid),
                    $"{when}: {Model.NameOf(owner)}/{Model.NameOf(node)} is off the grid at y {node.VerticalPosition}");
        }

        var chain = Enumerable.Range(0, 64).Select(i => new { kind = "assign", name = "Step" + i, assign = new { N = "N + 1" } });
        var spec = """
            {"clientActions":[
              {"name":"Keep","flow":[{"kind":"javaScript","name":"Work","javaScript":"void 0;"}]},
              {"name":"FxComplex","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
                {"kind":"if","name":"Gate","condition":"True","true":"Pick","false":"Loop"},
                {"kind":"switch","name":"Pick","cases":[{"condition":"N = 0","next":"A"},{"condition":"N = 1","next":"B"}],"otherwise":"Other"},
                {"kind":"assign","name":"A","assign":{"N":"1"},"next":"Join"},
                {"kind":"assign","name":"B","assign":{"N":"2"},"next":"Join"},
                {"kind":"end","name":"Other"},
                {"kind":"assign","name":"Join","assign":{"N":"3"},"next":"Done"},
                {"kind":"end","name":"Done"},
                {"kind":"forEach","name":"Loop","recordList":"Rows","cycle":"Body","next":"End"},
                {"kind":"assign","name":"Body","assign":{"N":"N + 1"},"next":"Loop"},
                {"kind":"comment","name":"Note","text":"Keep my position"},
                {"kind":"exceptionHandler","name":"OnError","exception":"AllExceptions","next":"Recover"},
                {"kind":"assign","name":"Recover","assign":{"N":"0"}}
              ]}],
              "screens":[{"name":"CopyText","flow":"Showcase","actions":[{"name":"Copy","flow":[{"kind":"javaScript","javaScript":"void 0;"}]}]}]
            }
            """;
        var json = System.Text.Json.Nodes.JsonNode.Parse(spec)!;
        json["clientActions"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        { name = "FxLong", locals = new[] { new { name = "N", type = "Integer" } }, flow = chain }));
        // Big switches: five cases in a loop, each returning to the For Each (the fan); five cases each ending (the comb).
        var fan = new List<object>
        {
            new { kind = "forEach", name = "Loop", recordList = "Rows", cycle = "Pick", next = "Done" },
            new { kind = "switch", name = "Pick", cases = Enumerable.Range(1, 5).Select(i => new { condition = $"N = {i}", next = $"Map{i}" }).ToArray(), otherwise = "Loop" },
            new { kind = "end", name = "Done" },
        };
        var comb = new List<object>
        {
            new { kind = "switch", name = "Pick", cases = Enumerable.Range(1, 5).Select(i => new { condition = $"N = {i}", next = $"Map{i}" }).ToArray(), otherwise = "Other" },
            new { kind = "end", name = "Other" },
        };
        foreach (var i in Enumerable.Range(1, 5))
        {
            fan.Add(new { kind = "assign", name = $"Map{i}", assign = new { N = $"{i}" } });
            fan.Add(new { kind = "assign", name = $"Save{i}", assign = new { N = "N + 1" }, next = "Loop" });
            comb.Add(new { kind = "assign", name = $"Map{i}", assign = new { N = $"{i}" } });
            comb.Add(new { kind = "assign", name = $"Save{i}", assign = new { N = "N + 1" } });
            comb.Add(new { kind = "end", name = $"End{i}" });
        }
        var locals = new object[] { new { name = "Rows", type = "List of Integer" }, new { name = "N", type = "Integer" } };
        json["clientActions"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { name = "FxFan", locals, flow = fan }));
        json["clientActions"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { name = "FxComb", locals, flow = comb }));
        // A comb with long case conditions: its first case column moves right so the conditions stay readable.
        var wide = new List<object>
        {
            new { kind = "switch", name = "Pick", cases = Enumerable.Range(1, 5).Select(i => new { condition = $"N = {i} and N <> {i * 1000} and N <> {i * 2000}", next = $"Map{i}" }).ToArray(), otherwise = "Other" },
            new { kind = "end", name = "Other" },
        };
        foreach (var i in Enumerable.Range(1, 5))
        {
            wide.Add(new { kind = "assign", name = $"Map{i}", assign = new { N = $"{i}" } });
            wide.Add(new { kind = "end", name = $"End{i}" });
        }
        json["clientActions"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { name = "FxWideComb", locals, flow = wide }));
        // Unnamed Assigns get a developer's label; a comment goes left of the node that follows it; checks that share one
        // Raise run straight down with the Raise beside them.
        json["clientActions"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
            {"name":"FxDraw","locals":[{"name":"N","type":"Integer"},{"name":"M","type":"Integer"},{"name":"K","type":"Integer"}],"flow":[
              {"kind":"comment","text":"Starts from zero"},
              {"kind":"assign","assign":{"N":"0"}},
              {"kind":"assign","assign":{"M":"0","N":"1"}},
              {"kind":"assign","assign":{"M":"0","N":"1","K":"2"}},
              {"kind":"comment","text":"Every check fails into one Raise"},
              {"kind":"if","name":"C1","condition":"N > 0","true":"C2","false":"Stop"},
              {"kind":"if","name":"C2","condition":"M > 0","true":"C3","false":"Stop"},
              {"kind":"if","name":"C3","condition":"K > 0","true":"Work","false":"Stop"},
              {"kind":"assign","name":"Work","assign":{"N":"N + 1"},"next":"End"},
              {"kind":"raiseException","name":"Stop","exception":"SelfTestError","message":"\"stop\""},
              {"kind":"comment","text":"A note on no node"}
            ]}
            """));
        // The owner's picks (taste): a loop body's exit path along the row, lobes, a half-height ring, a plain chain on the
        // trunk with the End between three paths, an End per path where a shared End sits far away.
        foreach (var taste in new[]
        {
            """
            {"name":"FxExitRow","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
              {"kind":"forEach","name":"Loop","recordList":"Rows","cycle":"Match","next":"End"},
              {"kind":"if","name":"Match","condition":"N > 0","true":"Pick","false":"Loop"},
              {"kind":"assign","name":"Pick","assign":{"N":"1"},"next":"Keep1"},
              {"kind":"assign","name":"Keep1","assign":{"N":"2"},"next":"Found"},
              {"kind":"end","name":"Found"}]}
            """,
            """
            {"name":"FxLobes","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
              {"kind":"assign","name":"Prep","assign":{"N":"0"}},
              {"kind":"forEach","name":"Loop","recordList":"Rows","cycle":"Has","next":"End"},
              {"kind":"if","name":"Has","condition":"N > 0","true":"Take","false":"Need"},
              {"kind":"assign","name":"Take","assign":{"N":"1"},"next":"Kept"},
              {"kind":"assign","name":"Kept","assign":{"N":"2"},"next":"Loop"},
              {"kind":"if","name":"Need","condition":"N < 0","true":"Fail","false":"Skip"},
              {"kind":"raiseException","name":"Fail","exception":"SelfTestError","message":"\"need\""},
              {"kind":"assign","name":"Skip","assign":{"N":"3"},"next":"Loop"}]}
            """,
            """
            {"name":"FxHalf","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
              {"kind":"if","name":"Gate","condition":"N > 0","true":"Prep","false":"Loop"},
              {"kind":"assign","name":"Prep","assign":{"N":"0"},"next":"Loop"},
              {"kind":"forEach","name":"Loop","recordList":"Rows","cycle":"Fill","next":"End"},
              {"kind":"assign","name":"Fill","assign":{"N":"1"},"next":"Save"},
              {"kind":"assign","name":"Save","assign":{"N":"2"},"next":"Loop"}]}
            """,
            """
            {"name":"FxTrunk","locals":[{"name":"N","type":"Integer"}],"flow":[
              {"kind":"if","name":"Ask","condition":"N > 0","true":"ToChat","false":"Build1"},
              {"kind":"assign","name":"ToChat","assign":{"N":"0"},"next":"End"},
              {"kind":"assign","name":"Build1","assign":{"N":"1"}},
              {"kind":"assign","name":"Build2","assign":{"N":"2"}},
              {"kind":"if","name":"Failed","condition":"N > 2","true":"ShowErr","false":"Place"},
              {"kind":"assign","name":"ShowErr","assign":{"N":"3"},"next":"End"},
              {"kind":"switch","name":"Place","cases":[{"condition":"N = 4","next":"Fees"},{"condition":"N = 5","next":"Freeze"}],"otherwise":"Other"},
              {"kind":"assign","name":"Fees","assign":{"N":"4"},"next":"Done"},
              {"kind":"assign","name":"Freeze","assign":{"N":"5"},"next":"Done"},
              {"kind":"assign","name":"Other","assign":{"N":"6"},"next":"Done"},
              {"kind":"assign","name":"Done","assign":{"N":"7"},"next":"End"}]}
            """,
            """
            {"name":"FxEnds","locals":[{"name":"N","type":"Integer"}],"flow":[
              {"kind":"if","name":"Have","condition":"N > 0","true":"End","false":"S1"},
              {"kind":"assign","name":"S1","assign":{"N":"1"}},
              {"kind":"assign","name":"S2","assign":{"N":"2"}},
              {"kind":"assign","name":"S3","assign":{"N":"3"}},
              {"kind":"assign","name":"S4","assign":{"N":"4"},"next":"End"}]}
            """,
        })
            json["clientActions"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(taste));
        json["exceptions"] = new System.Text.Json.Nodes.JsonArray("SelfTestError");
        void Taste(IESpace module, string when)
        {
            Dictionary<string, IFlowNode> Named(string flow) => FlowLayout.Nodes(ElementPaths.Resolve(module, flow))
                .Where(n => !FlowLayout.IsComment(n) && n is not IEndNode && Model.NameOf(n) is { Length: > 0 }).ToDictionary(n => Model.NameOf(n)!);
            IFlowNode EndOf(IFlowNode n) => FlowLayout.Edges(n).Select(e => e.target).First(t => t is IEndNode);
            var x = Named("FxExitRow");
            var found = EndOf(x["Keep1"]);
            Require(new[] { x["Match"], x["Pick"], x["Keep1"], found }.All(n => n.VerticalPosition == x["Loop"].VerticalPosition)
                && x["Loop"].HorizontalPosition < x["Match"].HorizontalPosition && x["Match"].HorizontalPosition < x["Pick"].HorizontalPosition
                && x["Pick"].HorizontalPosition < x["Keep1"].HorizontalPosition && x["Keep1"].HorizontalPosition < found.HorizontalPosition,
                $"{when}: the loop body's exit path does not run along the For Each's row");
            var l = Named("FxLobes");
            var raise = FlowLayout.Edges(l["Need"]).Select(e => e.target).Single(t => t is IRaiseExceptionNode);
            Require(l["Has"].VerticalPosition == l["Loop"].VerticalPosition && l["Has"].HorizontalPosition > l["Kept"].HorizontalPosition
                && l["Take"].HorizontalPosition == l["Has"].HorizontalPosition && l["Take"].VerticalPosition < l["Has"].VerticalPosition
                && l["Kept"].VerticalPosition == l["Take"].VerticalPosition && l["Kept"].HorizontalPosition > l["Loop"].HorizontalPosition
                && l["Need"].HorizontalPosition == l["Has"].HorizontalPosition && l["Need"].VerticalPosition > l["Has"].VerticalPosition
                && l["Skip"].VerticalPosition == l["Need"].VerticalPosition && l["Skip"].HorizontalPosition == l["Kept"].HorizontalPosition
                && raise.VerticalPosition == l["Need"].VerticalPosition && raise.HorizontalPosition > l["Need"].HorizontalPosition,
                $"{when}: the loop body's two branches are not lobes above and below the For Each's row");
            var h = Named("FxHalf");
            Require(h["Fill"].HorizontalPosition == h["Save"].HorizontalPosition && h["Fill"].HorizontalPosition > h["Loop"].HorizontalPosition
                && h["Fill"].VerticalPosition < h["Loop"].VerticalPosition && h["Save"].VerticalPosition > h["Loop"].VerticalPosition
                && Math.Abs((h["Loop"].VerticalPosition - h["Fill"].VerticalPosition) - (h["Save"].VerticalPosition - h["Loop"].VerticalPosition)) <= 1
                && h["Save"].VerticalPosition - h["Fill"].VerticalPosition < 2 * 6 * FlowLayout.Grid,
                $"{when}: a two-node body of a joined For Each is not a half-height ring");
            var t = Named("FxTrunk");
            var end = EndOf(t["ToChat"]);
            Require(t["ToChat"].HorizontalPosition == t["Ask"].HorizontalPosition && t["Build1"].HorizontalPosition > t["Ask"].HorizontalPosition
                && t["Build1"].VerticalPosition == t["Ask"].VerticalPosition, $"{when}: the plain chain does not stay on the trunk");
            Require(ReferenceEquals(EndOf(t["ShowErr"]), end) && ReferenceEquals(EndOf(t["Done"]), end)
                && end.VerticalPosition == t["ToChat"].VerticalPosition && end.VerticalPosition == t["Done"].VerticalPosition
                && t["ToChat"].HorizontalPosition < end.HorizontalPosition && end.HorizontalPosition < t["Done"].HorizontalPosition
                && t["ShowErr"].HorizontalPosition == end.HorizontalPosition, $"{when}: the End is not between ToChat and Done on one row");
            var e = Named("FxEnds");
            var ends = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxEnds")).OfType<IEndNode>().ToList();
            var early = EndOf(e["Have"]);
            Require(ends.Count == 2 && !ReferenceEquals(early, EndOf(e["S4"])) && early.VerticalPosition == e["Have"].VerticalPosition
                && early.HorizontalPosition > e["Have"].HorizontalPosition, $"{when}: the far shared End was not split ({ends.Count} Ends)");
        }
        void Drawn(IESpace module, string when, bool notesToo)
        {
            var flow = ElementPaths.Resolve(module, "FxDraw");
            var all = FlowLayout.Nodes(flow);
            var assigns = all.OfType<IAssignNode>().Select(a => a.Label).ToList();
            foreach (var label in new[] { "Set N", "Set M, N", "Set M and 2 more", "Work" })
                Require(assigns.Contains(label), $"{when}: no Assign labelled '{label}' (labels: {string.Join(", ", assigns)})");
            var named = all.Where(n => !FlowLayout.IsComment(n) && Model.NameOf(n) is { Length: > 0 }).GroupBy(n => Model.NameOf(n)!).ToDictionary(g => g.Key, g => g.First());
            var notes = all.Where(FlowLayout.IsComment).ToDictionary(n => Describe.CommentText(n));
            var first = named["Set N"];
            if (notesToo) Require(notes["Starts from zero"].VerticalPosition == first.VerticalPosition && notes["Starts from zero"].HorizontalPosition < first.HorizontalPosition - 457,
                $"{when}: the first comment is not left of its node on its row");
            if (notesToo) Require(notes["Every check fails into one Raise"].VerticalPosition == named["C1"].VerticalPosition && notes["Every check fails into one Raise"].HorizontalPosition < named["C1"].HorizontalPosition,
                $"{when}: the checks' comment is not left of C1 on its row");
            if (notesToo) Require(notes["A note on no node"].HorizontalPosition > first.HorizontalPosition, $"{when}: a comment on no node left the right of the flow");
            var raise = all.OfType<IRaiseExceptionNode>().Single();
            var checks = new[] { "C1", "C2", "C3" }.Select(c => named[c]).ToList();
            Require(checks.All(c => c.HorizontalPosition == checks[0].HorizontalPosition) && checks[0].VerticalPosition < checks[1].VerticalPosition && checks[1].VerticalPosition < checks[2].VerticalPosition
                && named["Work"].HorizontalPosition == checks[0].HorizontalPosition, $"{when}: the checks do not run straight down the main column");
            Require(raise.HorizontalPosition > checks[0].HorizontalPosition && raise.VerticalPosition == checks[1].VerticalPosition,
                $"{when}: the shared Raise is not right of the middle check");
            var w = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxWideComb")).Where(n => Model.NameOf(n) is "Pick" or "Map1").ToDictionary(n => Model.NameOf(n)!);
            var c = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxComb")).Where(n => Model.NameOf(n) is "Pick" or "Map1").ToDictionary(n => Model.NameOf(n)!);
            var shortGap = c["Map1"].HorizontalPosition - c["Pick"].HorizontalPosition;
            var wideGap = w["Map1"].HorizontalPosition - w["Pick"].HorizontalPosition;
            Require(shortGap >= FlowLayout.Snap(FlowLayout.ColSteps * FlowLayout.Grid, 1) - 1
                && shortGap <= FlowLayout.Snap(9 * FlowLayout.Grid, 1), $"{when}: a comb with short conditions moved its cases ({shortGap})");
            Require(wideGap > shortGap, $"{when}: a comb with long conditions left them no room (short={shortGap}, wide={wideGap})");
        }
        // The figures: in the fan no Switch-to-case line crosses a return line; in the comb each case's nodes are on one
        // row, steps in columns, the Switch on the middle case's row.
        void Figures(IESpace module, string when)
        {
            static bool Cross(IFlowNode a, IFlowNode b, IFlowNode c, IFlowNode d)
            {
                static double Ccw(IFlowNode p, IFlowNode q, IFlowNode r) => (double)(r.VerticalPosition - p.VerticalPosition) * (q.HorizontalPosition - p.HorizontalPosition)
                    - (double)(q.VerticalPosition - p.VerticalPosition) * (r.HorizontalPosition - p.HorizontalPosition);
                double d1 = Ccw(c, d, a), d2 = Ccw(c, d, b), d3 = Ccw(a, b, c), d4 = Ccw(a, b, d);
                return d1 * d2 < 0 && d3 * d4 < 0;
            }
            var fanNodes = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxFan")).Where(n => !FlowLayout.IsComment(n)).ToList();
            var f = fanNodes.Where(n => Model.NameOf(n) is { Length: > 0 }).ToDictionary(n => Model.NameOf(n)!);
            Require(f["Pick"].VerticalPosition == f["Loop"].VerticalPosition, $"{when}: the fan's Switch is not on the For Each's row");
            var cases = Enumerable.Range(1, 5).Select(i => (f["Pick"], f[$"Map{i}"])).ToList();
            var returns = Enumerable.Range(1, 5).Select(i => (f[$"Save{i}"], f["Loop"])).ToList();
            foreach (var (a, b) in cases)
                foreach (var (c, d) in returns)
                    Require(!Cross(a, b, c, d), $"{when}: in the fan, {Model.NameOf(b)}'s case line crosses {Model.NameOf(c)}'s return");
            var combNodes = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxComb")).Where(n => !FlowLayout.IsComment(n)).ToList();
            var k = combNodes.Where(n => n is not IEndNode && Model.NameOf(n) is { Length: > 0 }).ToDictionary(n => Model.NameOf(n)!);
            foreach (var i in Enumerable.Range(1, 5))
            {
                var end = FlowLayout.Edges(k[$"Save{i}"]).Single().target;
                Require(k[$"Save{i}"].VerticalPosition == k[$"Map{i}"].VerticalPosition && end.VerticalPosition == k[$"Map{i}"].VerticalPosition
                    && k[$"Map{i}"].HorizontalPosition < k[$"Save{i}"].HorizontalPosition && k[$"Save{i}"].HorizontalPosition < end.HorizontalPosition,
                    $"{when}: comb case {i} is not one row running right");
                Require(k[$"Map{i}"].HorizontalPosition == k["Map1"].HorizontalPosition && k[$"Save{i}"].HorizontalPosition == k["Save1"].HorizontalPosition,
                    $"{when}: comb steps are not in columns");
                if (i > 1) Require(k[$"Map{i}"].VerticalPosition > k[$"Map{i - 1}"].VerticalPosition, $"{when}: comb rows are not in case order");
            }
            Require(k["Pick"].VerticalPosition == k["Map3"].VerticalPosition && k["Pick"].HorizontalPosition < k["Map1"].HorizontalPosition,
                $"{when}: the comb's Switch is not at the left on the middle row");
        }
        var built = Build(blank, json.ToJsonString(), "built");
        if (built is null) return;
        Dictionary<string, (int x, int y)> keep, complex, copy, longSeed;
        // Each comment's nearest nodes when seeded (any of them when tied), with the comment's offset to each.
        Dictionary<string, List<(string node, int dx, int dy)>> comments;
        var seeded = Path.Combine(dir, "layout-seeded.oml");
        using (var module = Model.Load(built))
        {
            foreach (var flow in FlowLayout.Flows(module)) { Check(flow); OnGrid(flow, "new flow"); }
            Figures(module, "new flow");
            Drawn(module, "new flow", true);
            Taste(module, "new flow");
            var action = ElementPaths.Resolve(module, "FxComplex");
            var nodes = FlowLayout.Nodes(action).Where(n => n is not IEndNode && !FlowLayout.IsComment(n))
                .ToDictionary(n => Model.NameOf(n)!);
            // Both of Gate's branches end: the shorter one (the loop) goes right on Gate's row, the longer one runs down.
            Require(nodes["Pick"].HorizontalPosition == nodes["Gate"].HorizontalPosition && nodes["Pick"].VerticalPosition > nodes["Gate"].VerticalPosition, "the longer If branch must run down");
            Require(nodes["Loop"].HorizontalPosition > nodes["Gate"].HorizontalPosition && nodes["Loop"].VerticalPosition == nodes["Gate"].VerticalPosition, "the shorter If branch must run right on the If's row");
            Require(nodes["Body"].HorizontalPosition > nodes["Loop"].HorizontalPosition, "loop body must run right");
            var afterLoop = FlowLayout.Edges(nodes["Loop"]).Single(e => e.kind == "Sequence").target;
            Require(afterLoop.VerticalPosition > nodes["Body"].VerticalPosition, "loop continuation must follow its body");
            Require(FlowLayout.Edges(nodes["Body"]).Any(e => ReferenceEquals(e.target, nodes["Loop"])), "loop return connector was lost");
            Require(nodes["A"].HorizontalPosition != nodes["B"].HorizontalPosition
                && nodes["A"].VerticalPosition == nodes["B"].VerticalPosition, "switch cases must be side by side");
            Require(nodes["Join"].VerticalPosition > Math.Max(nodes["A"].VerticalPosition, nodes["B"].VerticalPosition), "join must follow both branches");
            Require(nodes["OnError"].HorizontalPosition > nodes["Pick"].HorizontalPosition, "handler must have a separate column");
            var longNodes = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxLong")).OrderBy(n => n.VerticalPosition).ToList();
            Require(longNodes.Count >= 66, "large flow missing nodes");
            Require(longNodes.All(n => n.HorizontalPosition == longNodes[0].HorizontalPosition)
                && longNodes.Zip(longNodes.Skip(1)).Skip(1).All(p => Math.Abs(p.Second.VerticalPosition - p.First.VerticalPosition - FlowLayout.RowSteps * FlowLayout.Grid) <= 1)
                && Math.Abs(longNodes[1].VerticalPosition - longNodes[0].VerticalPosition - (FlowLayout.RowSteps + FlowLayout.RowPhase) * FlowLayout.Grid) <= 1,
                "large chain must have a straight column and an even row step on the grid (the first row RowPhase further)");
            foreach (var flow in FlowLayout.Flows(module))
            {
                var i = 0;
                // A developer's own layout, in the flow's order top to bottom (as just laid out): the model gives Nodes() in
                // no fixed order, and an End seeded above its predecessor stays there when an edit keeps the layout.
                foreach (var node in FlowLayout.Nodes(flow).OrderBy(n => n.VerticalPosition).ThenBy(n => n.HorizontalPosition).ToList())
                {
                    node.HorizontalPosition = 17000;
                    node.VerticalPosition = 9000 + i++ * 1900;
                }
            }
            keep = Positions(ElementPaths.Resolve(module, "Keep"));
            complex = Positions(action);
            copy = Positions(ElementPaths.Resolve(module, "Showcase/CopyText/Copy"));
            longSeed = Positions(ElementPaths.Resolve(module, "FxLong"));
            var plain = FlowLayout.Nodes(action).Where(n => !FlowLayout.IsComment(n)).ToList();
            comments = FlowLayout.Nodes(action).Where(FlowLayout.IsComment).ToDictionary(n => n.GlobalKey.ToString()!, note =>
            {
                double D(IFlowNode p) => Math.Sqrt(Math.Pow(p.HorizontalPosition - note.HorizontalPosition, 2) + Math.Pow(p.VerticalPosition - note.VerticalPosition, 2));
                var best = plain.Min(D);
                return plain.Where(p => D(p) - best < 1).Select(p => (p.GlobalKey.ToString()!, note.HorizontalPosition - p.HorizontalPosition, note.VerticalPosition - p.VerticalPosition)).ToList();
            });
            Model.Save(module, seeded);
        }
        // An insert into a flow oml laid out keeps it on the grid: right below Start, and in the middle.
        var gridEdit = Build(built, """
            {"edits":[{"op":"insertNodes","action":"Keep","after":"Start","flow":[{"kind":"comment","text":"Inserted note"},{"kind":"javaScript","name":"First","javaScript":"void 1;"}]},
                       {"op":"insertNodes","action":"FxLong","after":"Step10","flow":[{"kind":"assign","name":"Middle","assign":{"N":"0"}}]}]}
            """, "grid-edit");
        if (gridEdit is not null)
            using (var module = Model.Load(gridEdit))
                foreach (var name in new[] { "Keep", "FxLong" })
                {
                    var flow = ElementPaths.Resolve(module, name);
                    Check(flow);
                    OnGrid(flow, "insert");
                    var start = FlowLayout.Nodes(flow).OfType<IStartNode>().Single();
                    Require(start.VerticalPosition == FlowLayout.StartY, $"insert: {name}'s Start moved");
                    if (name != "Keep") continue;
                    // A new comment in an edit goes left of the node it annotates, on its row.
                    var firstNode = FlowLayout.Nodes(flow).Single(n => Model.NameOf(n) == "First");
                    var note = FlowLayout.Nodes(flow).Single(n => FlowLayout.IsComment(n) && Describe.CommentText(n) == "Inserted note");
                    Require(note.VerticalPosition == firstNode.VerticalPosition && note.HorizontalPosition < firstNode.HorizontalPosition,
                        $"insert: the new comment is not left of its node ({note.HorizontalPosition}, {note.VerticalPosition}) vs ({firstNode.HorizontalPosition}, {firstNode.VerticalPosition})");
                }
        var noOp = Build(seeded, "{}", "noop");
        if (noOp is null) return;
        using (var module = Model.Load(noOp))
        {
            Same(ElementPaths.Resolve(module, "Keep"), keep, "empty spec moved untouched action");
            Same(ElementPaths.Resolve(module, "FxComplex"), complex, "empty spec moved complex action");
        }
        var edited = Build(seeded, """
            {"edits":[{"op":"insertNodes","action":"FxLong","after":"Start","flow":[{"kind":"assign","name":"Inserted","assign":{"N":"0"}}]},
                       {"op":"delete","element":"FxLong/Step0"}]}
            """, "edited");
        if (edited is null) return;
        using (var module = Model.Load(edited))
        {
            Check(ElementPaths.Resolve(module, "FxLong"));
            // An edit keeps the developer's layout: Start stays, the new node goes right below it in its column.
            var longNodes = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxLong"));
            var start = longNodes.Single(n => n is IStartNode);
            var inserted = longNodes.Single(n => Model.NameOf(n) == "Inserted");
            Require((start.HorizontalPosition, start.VerticalPosition) == longSeed[start.GlobalKey.ToString()!], "an edit moved the Start of the flow it changed");
            Require(inserted.HorizontalPosition == start.HorizontalPosition && inserted.VerticalPosition > start.VerticalPosition, "the inserted node is not below Start");
            Same(ElementPaths.Resolve(module, "Keep"), keep, "editing another flow moved Keep");
            Same(ElementPaths.Resolve(module, "FxComplex"), complex, "editing another flow moved FxComplex");
        }
        var tidy = Build(seeded, """{"tidyFlows":["Fx*","Showcase/CopyText/Copy"]}""", "tidy");
        if (tidy is null) return;
        Dictionary<string, (int x, int y)> stable;
        using (var module = Model.Load(tidy))
        {
            Same(ElementPaths.Resolve(module, "Keep"), keep, "tidy pattern moved unmatched flow");
            foreach (var name in new[] { "FxLong", "FxComplex", "Showcase/CopyText/Copy", "FxFan", "FxComb" })
            {
                Check(ElementPaths.Resolve(module, name));
                OnGrid(ElementPaths.Resolve(module, name), "tidyFlows");
            }
            Figures(module, "tidyFlows");
            Drawn(module, "tidyFlows", false);
            Taste(module, "tidyFlows");
            Require(!Positions(ElementPaths.Resolve(module, "FxComplex")).OrderBy(p => p.Key).SequenceEqual(complex.OrderBy(p => p.Key)), "tidy pattern had no effect");
            Require(!Positions(ElementPaths.Resolve(module, "Showcase/CopyText/Copy")).OrderBy(p => p.Key).SequenceEqual(copy.OrderBy(p => p.Key)), "qualified tidy path had no effect");
            // A comment moves with the node it sits beside: the same offset (further right only to clear a node).
            var fx = FlowLayout.Nodes(ElementPaths.Resolve(module, "FxComplex")).ToDictionary(n => n.GlobalKey.ToString()!);
            foreach (var note in FlowLayout.Nodes(ElementPaths.Resolve(module, "FxComplex")).OfType<ICommentNode>())
                Require(comments[note.GlobalKey.ToString()!].Any(a => fx.TryGetValue(a.node, out var p)
                    && note.VerticalPosition - p.VerticalPosition == a.dy && note.HorizontalPosition - p.HorizontalPosition >= a.dx), "comment did not move with its node");
            stable = Positions(ElementPaths.Resolve(module, "FxComplex"));
        }
        var again = Build(tidy, """{"tidyFlows":["*"]}""", "again");
        if (again is null) return;
        using (var module = Model.Load(again))
        {
            foreach (var flow in FlowLayout.Flows(module)) { Check(flow); OnGrid(flow, "second tidy"); }
            Same(ElementPaths.Resolve(module, "FxComplex"), stable, "layout changed on a second run");
            Require(FlowLayout.Nodes(ElementPaths.Resolve(module, "Keep")).OfType<IStartNode>().Single().HorizontalPosition == 3196, "tidy * did not select Keep");
        }
    }
}
