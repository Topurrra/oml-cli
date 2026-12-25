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

            // Deterministic rerun via LayeredLayout directly yields identical coordinates.
            var layered1 = FlowLayout.LayeredLayout(nodes, new FlowLayout.Steps(FlowLayout.RowSteps, FlowLayout.ColSteps, 2));
            var layered2 = FlowLayout.LayeredLayout(nodes, new FlowLayout.Steps(FlowLayout.RowSteps, FlowLayout.ColSteps, 2));
            Assert.Equal(layered1.Count, layered2.Count);
            foreach (var n in nodes)
                Assert.Equal(layered1[n], layered2[n]);
            Assert.Equal(0, FlowLayout.ScoreLayout(nodes, layered1).Overlaps);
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
