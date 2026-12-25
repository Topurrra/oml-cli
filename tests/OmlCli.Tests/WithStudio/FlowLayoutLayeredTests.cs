using System.Text.Json;
using OmlCli.Core.Authoring;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class FlowLayoutLayeredTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Sugiyama_layered_layout_handles_branching_and_converging_flows_cleanly()
    {
        var (blank, dir, failures) = Start();
        var specPath = Path.Combine(dir, "branch.json");
        var outPath = Path.Combine(dir, "branch.oml");
        File.WriteAllText(specPath, """
        {
          "serverActions": [{
            "name": "RouteOrder",
            "inputs": [{ "name": "Code", "type": "Integer" }, { "name": "Flag", "type": "Boolean" }],
            "outputs": [{ "name": "Result", "type": "Text" }],
            "flow": [
              { "kind": "switch", "name": "Pick", "cases": [
                { "condition": "Code = 1", "next": "C1" },
                { "condition": "Code = 2", "next": "C2" },
                { "condition": "Code = 3", "next": "C3" }
              ], "otherwise": "C4" },
              { "kind": "assign", "name": "C1", "assign": { "Result": "\"A\"" }, "next": "CheckFlag" },
              { "kind": "assign", "name": "C2", "assign": { "Result": "\"B\"" }, "next": "CheckFlag" },
              { "kind": "assign", "name": "C3", "assign": { "Result": "\"C\"" }, "next": "CheckFlag" },
              { "kind": "assign", "name": "C4", "assign": { "Result": "\"D\"" }, "next": "CheckFlag" },
              { "kind": "if", "name": "CheckFlag", "condition": "Flag", "true": "Yes", "false": "No" },
              { "kind": "assign", "name": "Yes", "assign": { "Result": "Result + \"+\"" }, "next": "Done" },
              { "kind": "assign", "name": "No", "assign": { "Result": "Result + \"-\"" }, "next": "Done" },
              { "kind": "end", "name": "Done" }
            ]
          }]
        }
        """);

        var (code, report) = Apply.Execute(blank, specPath, outPath);
        if (code != 0) failures.Add("apply failed: " + JsonSerializer.Serialize(report));
        if (failures.Count == 0)
        {
            using var m = Model.Load(outPath);
            var action = m.ServerActions.Single(a => a.Name == "RouteOrder");
            var nodes = FlowLayout.Nodes((IObjectSignature)action).Where(n => !FlowLayout.IsComment(n)).ToList();
            var pos = nodes.ToDictionary(n => n, n => (n.HorizontalPosition, n.VerticalPosition));
            var score = FlowLayout.ScoreLayout(nodes, pos);
            Assert.Equal(0, score.Overlaps);
            Assert.Equal(0, score.ThroughNodes);
            Assert.Equal(0, score.Crossings);
            Assert.Equal(0, score.SlantedSpines);

            // Plumb vertical spine: Start, Switch, converging If, and End share exact X.
            var start = nodes.OfType<IStartNode>().Single();
            var pick = nodes.Single(n => Model.NameOf(n) == "Pick");
            var checkFlag = nodes.Single(n => Model.NameOf(n) == "CheckFlag");
            var done = nodes.OfType<IEndNode>().Single();
            Assert.Equal(start.HorizontalPosition, pick.HorizontalPosition);
            Assert.Equal(pick.HorizontalPosition, checkFlag.HorizontalPosition);
            Assert.Equal(checkFlag.HorizontalPosition, done.HorizontalPosition);

            // All 4 Switch targets sit on one evenly spaced row, and Yes sits level right of CheckFlag.
            var fan = new[] { "C1", "C2", "C3", "C4" }
                .Select(name => nodes.Single(n => Model.NameOf(n) == name))
                .OrderBy(n => n.HorizontalPosition)
                .ToList();
            Assert.Single(fan.Select(n => n.VerticalPosition).Distinct());
            var gap = fan[1].HorizontalPosition - fan[0].HorizontalPosition;
            Assert.True(Math.Abs((fan[2].HorizontalPosition - fan[1].HorizontalPosition) - gap) <= 1);
            Assert.True(Math.Abs((fan[3].HorizontalPosition - fan[2].HorizontalPosition) - gap) <= 1);
            var yes = nodes.Single(n => Model.NameOf(n) == "Yes");
            Assert.Equal(checkFlag.VerticalPosition, yes.VerticalPosition);
            Assert.True(yes.HorizontalPosition > checkFlag.HorizontalPosition);

            // Deterministic rerun via LayeredLayout directly yields symmetric fan, zero overlaps/slant.
            var layered1 = FlowLayout.LayeredLayout(nodes, new FlowLayout.Steps(FlowLayout.RowSteps, FlowLayout.ColSteps, 2));
            var layered2 = FlowLayout.LayeredLayout(nodes, new FlowLayout.Steps(FlowLayout.RowSteps, FlowLayout.ColSteps, 2));
            Assert.Equal(layered1.Count, layered2.Count);
            foreach (var n in nodes)
                Assert.Equal(layered1[n], layered2[n]);
            var layeredScore = FlowLayout.ScoreLayout(nodes, layered1);
            Assert.Equal(0, layeredScore.Overlaps);
            Assert.Equal(0, layeredScore.SlantedSpines);
            var lFan = fan.Select(n => layered1[n].x).OrderBy(x => x).ToList();
            Assert.True(Math.Abs((lFan[0] + lFan[^1]) / 2.0 - layered1[pick].x) <= FlowLayout.Grid);
        }
        Done(failures);
    }

    [Fact]
    public void Arrow_clearance_distance_and_canvas_margin_work_cleanly()
    {
        // DistanceToSegment exact geometry
        Assert.Equal(0, FlowLayout.DistanceToSegment(5, 0, 0, 0, 10, 0), precision: 4);
        Assert.Equal(300, FlowLayout.DistanceToSegment(5, 300, 0, 0, 10, 0), precision: 4);
        Assert.Equal(500, FlowLayout.DistanceToSegment(0, 500, 0, 0, 0, 0), precision: 4);
        Assert.True(FlowLayout.DistanceToSegment(500, 400, 0, 500, 1000, 500) < FlowLayout.ArrowClearance);
    }

    [Fact]
    public void Huge_branching_looping_flow_meets_odc_spacing_and_clearance_rules()
    {
        var (blank, dir, failures) = Start();
        var specPath = Path.Combine(dir, "huge.json");
        var outPath = Path.Combine(dir, "huge.oml");
        File.WriteAllText(specPath, """
        {
          "exceptions": ["BadInput"],
          "serverActions": [{
            "name": "HugePipeline",
            "inputs": [{ "name": "Total", "type": "Integer" }, { "name": "Tier", "type": "Integer" }, { "name": "ApplyTax", "type": "Boolean" }],
            "outputs": [{ "name": "Summary", "type": "Text" }, { "name": "FinalTotal", "type": "Integer" }],
            "locals": [{ "name": "Rate", "type": "Integer" }, { "name": "Step", "type": "Integer" }, { "name": "Notes", "type": "Text" }],
            "flow": [
              { "kind": "if", "name": "GuardTotal", "condition": "Total <= 0", "true": "BadTotal", "false": "InitVars" },
              { "kind": "raiseException", "name": "BadTotal", "exception": "BadInput", "message": "\"Invalid total\"" },
              { "kind": "assign", "name": "InitVars", "assign": { "FinalTotal": "Total", "Rate": "0", "Step": "1" }, "next": "PickTier" },
              { "kind": "switch", "name": "PickTier", "cases": [
                { "condition": "Tier = 1", "next": "TierVip" },
                { "condition": "Tier = 2", "next": "TierBulk" },
                { "condition": "Tier = 3", "next": "TierPromo" }
              ], "otherwise": "TierStd" },
              { "kind": "assign", "name": "TierVip", "assign": { "Rate": "20", "Notes": "\"VIP\"" }, "next": "AfterTier" },
              { "kind": "assign", "name": "TierBulk", "assign": { "Rate": "15", "Notes": "\"Bulk\"" }, "next": "AfterTier" },
              { "kind": "assign", "name": "TierPromo", "assign": { "Rate": "10", "Notes": "\"Promo\"" }, "next": "AfterTier" },
              { "kind": "assign", "name": "TierStd", "assign": { "Rate": "0", "Notes": "\"Std\"" }, "next": "AfterTier" },
              { "kind": "assign", "name": "AfterTier", "assign": { "FinalTotal": "FinalTotal - Rate" }, "next": "CheckTax" },
              { "kind": "if", "name": "CheckTax", "condition": "ApplyTax", "true": "AddTax", "false": "CheckFloor" },
              { "kind": "assign", "name": "AddTax", "assign": { "FinalTotal": "FinalTotal + 10" }, "next": "CheckFloor" },
              { "kind": "if", "name": "CheckFloor", "condition": "FinalTotal < 0", "true": "ClampZero", "false": "BuildSummary" },
              { "kind": "assign", "name": "ClampZero", "assign": { "FinalTotal": "0" }, "next": "BuildSummary" },
              { "kind": "assign", "name": "BuildSummary", "assign": { "Summary": "Notes + \": \" + IntegerToText(FinalTotal)" }, "next": "Done" },
              { "kind": "end", "name": "Done" },
              { "kind": "exceptionHandler", "name": "OnAllErr", "exception": "AllExceptions" },
              { "kind": "assign", "name": "SetErr", "assign": { "Summary": "\"ERROR\"", "FinalTotal": "0" }, "next": "ErrEnd" },
              { "kind": "end", "name": "ErrEnd" }
            ]
          }]
        }
        """);

        var (code, report) = Apply.Execute(blank, specPath, outPath);
        if (code != 0) failures.Add("huge apply failed: " + JsonSerializer.Serialize(report));
        if (failures.Count == 0)
        {
            using var m = Model.Load(outPath);
            var action = m.ServerActions.Single(a => a.Name == "HugePipeline");
            var nodes = FlowLayout.Nodes((IObjectSignature)action).Where(n => !FlowLayout.IsComment(n)).ToList();
            var pos = nodes.ToDictionary(n => n, n => (n.HorizontalPosition, n.VerticalPosition));
            var score = FlowLayout.ScoreLayout(nodes, pos);
            Assert.Equal(0, score.Overlaps);
            Assert.Equal(0, score.ThroughNodes);
            Assert.Empty(FlowLayout.ArrowsOverNodes(nodes, pos));
            Assert.All(nodes, n => Assert.True(n.HorizontalPosition >= FlowLayout.CanvasMargin && n.VerticalPosition >= FlowLayout.CanvasMargin));
            for (var i = 0; i < nodes.Count; i++)
                for (var j = i + 1; j < nodes.Count; j++)
                {
                    var dx = (double)nodes[i].HorizontalPosition - nodes[j].HorizontalPosition;
                    var dy = (double)nodes[i].VerticalPosition - nodes[j].VerticalPosition;
                    Assert.True(Math.Sqrt(dx * dx + dy * dy) >= FlowLayout.MinNodeDistance);
                }
        }
        Done(failures);
    }

    [Fact]
    public void Html_screen_spec_builds_and_validates_with_zero_errors()
    {
        var (blank, dir, failures) = Start();
        var specPath = Path.Combine(dir, "snake.json");
        var outPath = Path.Combine(dir, "snake.oml");
        File.WriteAllText(specPath, """
        {
          "screens": [{
            "name": "SnakeGame",
            "isDefault": true,
            "locals": [{ "name": "Score", "type": "Integer", "default": "0" }],
            "html": "<style>.snake-wrap { padding: 16px; }</style><div class=\"snake-wrap\" style=\"--tile: 20px; width: 320px;\"><h1>Snake</h1><p>Score: {{ Score }}</p><svg width=\"16\" height=\"16\" viewBox=\"0 0 24 24\"><path d=\"M0 0h24v24H0z\"/></svg><canvas id=\"board\" width=\"320\" height=\"320\"></canvas></div><script>console.log('snake init');</script>"
          }]
        }
        """);

        var (code, report) = Apply.Execute(blank, specPath, outPath);
        if (code != 0) failures.Add("snake apply failed: " + JsonSerializer.Serialize(report));
        if (failures.Count == 0)
        {
            using var m = Model.Load(outPath);
            var errs = Model.Errors(m);
            Assert.Empty(errs);
            var screen = m.MobileFlows.SelectMany(f => f.Nodes).First(n => Model.NameOf(n) == "SnakeGame");
            var css = Reflect.Get(screen, "StyleSheet") as string ?? "";
            Assert.Contains(".snake-wrap", css);
            Assert.Contains("--tile: 20px", css);
            Assert.Contains("data:image/svg+xml,", css);
            var onReady = Reflect.Get(Reflect.Get(screen, "OnReady")!, "Destination");
            Assert.NotNull(onReady);
        }
        Done(failures);
    }
}
