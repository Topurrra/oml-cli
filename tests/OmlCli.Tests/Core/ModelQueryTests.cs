using System.Text.Json.Nodes;
using OmlCli.Core.Inspection;

namespace OmlCli.Tests.Core;

// oml query's decisions without oml-tool: which @filter conditions run, how a big result is cut, the hint for an error.
// tests/query-check.ps1 runs real queries through oml-tool (and skips when it is absent).
public class ModelQueryTests
{
    static string Q(string condition) => "Root { Entities @filter(condition: \"" + condition.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\") { Name } }";

    [Theory]
    [InlineData("Root { Entities { Name Attributes { Name } } }")]
    [InlineData("Root { AllDescendants(ofType: \"IMobileScreen\", limit: 5) { Name } }")]
    [InlineData("__type(name: \"ESpace\") { fields { name } }")]
    [InlineData("Root { Entities(name: \"System.Exit\") { Name } }")]
    public void Refusal_lets_plain_queries_and_names_pass(string query) => Assert.Null(ModelQuery.Refusal(query));

    [Theory]
    [InlineData("_.Name.StartsWith(\"Get\")")]
    [InlineData("_.Name == \"Order\" || _.Name.Length > 5 && !_.IsPublic")]
    [InlineData("_.Description != null && _.Description.ToLower().Contains(\"x\")")]
    [InlineData("_?.Name?.EndsWith('s') == true")]
    public void Refusal_lets_safe_filter_conditions_pass(string condition) => Assert.Null(ModelQuery.Refusal(Q(condition)));

    [Theory]
    [InlineData("System.IO.File.Exists(\"C:/x\")")]
    [InlineData("_.Name.GetType().Assembly != null")]
    [InlineData("new System.Object() != null")]
    [InlineData("typeof(string) != null")]
    [InlineData("true)); System.Console.Beep(); ((true")]
    [InlineData("_.Name = \"x\"")]
    [InlineData("$\"{_.Name}\" == \"a\"")]
    [InlineData("@\"a\" == _.Name")]
    [InlineData("(string)_.Name == \"a\"")]
    [InlineData("_.Nodes.Any(n => true)")]
    [InlineData("_(1)")]
    [InlineData("_.Name[0] == 'a'")]
    [InlineData("\\u0053ystem.Environment.Exit(0) == null")]
    [InlineData("_.Save() == null")]
    public void Refusal_stops_filter_conditions_that_run_code(string condition) => Assert.NotNull(ModelQuery.Refusal(Q(condition)));

    [Theory]
    [InlineData("Root { Entities @filter(condition: \"_.Name == \\u0022a\\u0022 || System.GC.GetTotalMemory(false) > 0\") { Name } }", "escapes are read as the engine reads them")]
    [InlineData("Root { Entities @filter(condition: [\"System.Environment.Exit(1) == null\"]) { Name } }", "a list value is checked too")]
    [InlineData("Root { Entities @filter(condition: \"\"\"System.Environment.Exit(1) == null\"\"\") { Name } }", "block strings are refused")]
    [InlineData("Root { AllDescendants(ofType: \"IEntity) || true\") { Name } }", "a type name with code is refused")]
    public void Refusal_reads_the_query_the_way_the_engine_does(string query, string why) => Assert.True(ModelQuery.Refusal(query) is not null, why);

    static JsonNode Sample() => JsonNode.Parse("""{"Root":{"Entities":[{"Name":"A","Attributes":[{"Name":"1"},{"Name":"2"},{"Name":"3"}]},{"Name":"B"},{"Name":"C"}]}}""")!;

    [Fact]
    public void Shape_cuts_lists_to_the_limit_and_names_path_and_total()
    {
        var data = Sample();
        var shaped = ModelQuery.Shape(data, 2, 100000);
        Assert.True(shaped.Fits);
        Assert.Equal(["Root.Entities:3", "Root.Entities[0].Attributes:3"], shaped.Cuts.Select(c => $"{c.Path}:{c.Total}"));
        Assert.Equal(3, data["Root"]!["Entities"]!.AsArray().Count);
    }

    [Fact]
    public void Shape_halves_the_limit_over_the_size_cap()
    {
        var small = ModelQuery.Shape(Sample(), 50, 80);
        Assert.True(small.Fits && small.Limit < 3 && small.Chars <= 80, $"limit {small.Limit}, {small.Chars} chars");
    }

    [Fact]
    public void Shape_reports_a_result_too_big_even_with_one_item_per_list() => Assert.False(ModelQuery.Shape(Sample(), 50, 10).Fits);

    [Fact]
    public void Shape_returns_the_result_whole_when_no_limit_is_given()
    {
        var data = Sample();
        var whole = ModelQuery.Shape(data, int.MaxValue, int.MaxValue);
        Assert.True(whole.Fits && whole.Cuts.Count == 0);
        Assert.Equal(data.ToJsonString(), whole.Data.ToJsonString());
    }

    [Fact]
    public void Hint_points_a_missing_field_to_fields_of_its_type() =>
        Assert.Contains("--fields MobileFlow", ModelQuery.Hint("The query is malformed: Schema is not configured correctly to fetch field 'Screens' from type 'MobileFlow'.", "m.oml", false));

    [Fact]
    public void Hint_shows_the_form_of_a_condition_error() =>
        Assert.Contains("_.Name", ModelQuery.Hint("The @filter condition could not be compiled", "m.oml", false));
}
