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
            Assert.Equal(gap, fan[2].HorizontalPosition - fan[1].HorizontalPosition);
            Assert.Equal(gap, fan[3].HorizontalPosition - fan[2].HorizontalPosition);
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
