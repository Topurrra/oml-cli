using System.Text;
using System.Text.RegularExpressions;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Tests.Terminal;

// The renderer of the human view: JSON in, rendered text compared, including the color on and off paths (NO_COLOR gives no
// escape sequences). No console is needed. TerminalColors.Enabled is a static the color cases change and put back, so the
// class is in the ProcessState collection.
[Collection(ProcessStateCollection.Name)]
public class TerminalRenderTests
{
    const string ObjectJson = """{"name":"Reg","kind":"CrossDevice","hidden":null,"attrs":[{"name":"Id","type":"Long Integer"},{"name":"Label","type":"Text"}]}""";

    static string Human(string json) => TerminalRender.Human(json);

    static int Lead(string line) => line.Length - line.TrimStart(' ').Length;

    static void WithColors(bool enabled, Action body)
    {
        var previous = TerminalColors.Enabled;
        try
        {
            TerminalColors.Enabled = enabled;
            body();
        }
        finally { TerminalColors.Enabled = previous; }
    }

    [Fact]
    public void Object_lines()
    {
        var text = Human(ObjectJson);
        Assert.True(text.Contains("name: Reg") && text.Contains("kind: CrossDevice"), "object lines");
    }

    // A null that reaches the human view is meant (machine JSON drops empty values): it shows as null, in a block and in a table.
    [Fact]
    public void A_null_value_is_shown_as_null() => Assert.Contains("hidden: null", Human(ObjectJson));

    [Fact]
    public void An_empty_list_is_left_out() => Assert.DoesNotContain("Items", Human("""{"name":"x","items":[]}"""));

    [Fact]
    public void A_null_cell_shows_null_a_missing_one_dash()
    {
        var text = Human("""{"nodes":[{"name":"a","width":null},{"name":"b"}]}""");
        Assert.True(text.Contains("Width") && text.Contains("null") && Regex.IsMatch(text, @"(?m)^\s*b\s+-\s*$"), "a null cell shows null, a missing one -");
    }

    // A text's line breaks stay line breaks (they were joined into one line); a blank line stays blank.
    [Fact]
    public void Line_breaks_are_kept()
    {
        var text = Human("""{"text":"This runs when ready.\n\nDo:\n- Initialize components;"}""");
        var lines = text.Split('\n').Select(l => l.TrimEnd()).ToArray();
        Assert.True(lines.Any(l => l.EndsWith("text: This runs when ready.", StringComparison.Ordinal)) && lines.Contains("") && lines.Any(l => l.Trim() == "Do:")
            && lines.Any(l => l.Trim() == "- Initialize components;") && !text.Contains("ready. Do:"), "line breaks are kept");
    }

    // Each line kept its breaks but lost its leading indentation (code and indented comments were flattened to the left).
    [Fact]
    public void A_multi_line_text_keeps_each_lines_indentation()
    {
        var lines = Human("""{"code":"function f() {\n    if (x) {\n\ty();\n    }\n}"}""").Split('\n');
        var open = lines.FirstOrDefault(l => l.Trim() == "if (x) {");
        var call = lines.FirstOrDefault(l => l.Trim() == "y();");
        var close = lines.LastOrDefault(l => l.Trim() == "}");
        Assert.True(open != null && call != null && close != null && Lead(call) - Lead(open) == 0 && Lead(open) - Lead(close) == 4, "a multi-line text keeps each line's indentation");
    }

    // An indented line that wraps keeps its indentation, and its wrapped lines continue Indent further right, so a wrap
    // never reads as one of the text's own lines (they started at the same column, and five lines read as three).
    [Fact]
    public void An_indented_line_that_wraps_keeps_its_indentation_its_wraps_two_further()
    {
        var words = string.Join(" ", Enumerable.Range(0, 60).Select(i => $"w{i}"));
        var lines = Human("{\"code\":\"top\\n        " + words + "\"}").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains('w')).ToArray();
        var lead = lines.Length > 0 ? Lead(lines[0]) : 0;
        Assert.True(lead >= 8 && lines.Length > 1 && lines.Skip(1).All(l => Lead(l) == lead + TerminalRender.Indent) && string.Join(" ", lines.Select(l => l.Trim())) == words,
            "an indented line that wraps keeps its indentation, its wraps two further");
    }

    [Fact]
    public void A_wrapped_line_of_a_multi_line_text_continues_right_of_the_texts_lines_inside_the_width()
    {
        var sb = new StringBuilder();
        const string first = "javascript: var shown = callSomething(alpha, beta, gamma, delta, epsilon);";
        const string second = "if (wait) { first(); } else { second(); third(); fourth(); fifth(); }";
        TerminalRender.Line(sb, 0, first + "\n    " + second + "\n    done();", 40, 4);
        var lines = sb.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var real = lines.Where(l => l.TrimStart().StartsWith("if (wait)", StringComparison.Ordinal) || l.Trim() == "done();").ToArray();
        var wraps = lines.Skip(1).Except(real).ToArray();
        var words = string.Join(" ", lines.Select(l => l.Trim()));
        Assert.True(real.Length == 2 && real.All(l => Lead(l) == 8) && wraps.Length >= 2 && wraps.All(l => Lead(l) == 10)
            && lines.All(l => l.Length <= 40) && words == first + " " + second + " done();", "a wrapped line of a multi-line text continues right of the text's lines, inside the width");
    }

    [Fact]
    public void A_cell_with_a_line_break_makes_the_rows_blocks()
    {
        var text = Human("""{"comments":[{"id":"c1","text":"one\ntwo"}]}""");
        Assert.True(text.Split('\n').Any(l => l.Trim() == "two") && !text.Contains("one two"), "a cell with a line break makes the rows blocks");
    }

    [Fact]
    public void Table_header_and_rows()
    {
        var text = Human(ObjectJson);
        Assert.True(text.Contains("Attrs") && text.Contains("Id") && text.Contains("Long Integer"), "table header and rows");
    }

    [Fact]
    public void Special_fields_first()
    {
        var text = Human("""{"name":"x","error":"boom","hint":"fix it"}""");
        var error = text.IndexOf("error:", StringComparison.Ordinal);
        var hint = text.IndexOf("hint:", StringComparison.Ordinal);
        var name = text.IndexOf("name:", StringComparison.Ordinal);
        Assert.True(error >= 0 && hint > error && name > hint, "special fields first");
    }

    [Fact]
    public void A_table_that_would_cut_a_cell_becomes_stacked_blocks() =>
        Assert.Contains("C:\\a\\very\\long\\path\\that\\does\\not\\fit\\in\\any\\column\\of\\a\\console\\table\\at\\all\\because\\it\\is\\long\\really\\long.oml",
            Human("""{"items":[{"name":"a","path":"C:\\a\\very\\long\\path\\that\\does\\not\\fit\\in\\any\\column\\of\\a\\console\\table\\at\\all\\because\\it\\is\\long\\really\\long.oml"}]}"""));

    [Fact]
    public void Nested_samples_are_shown_not_counted() =>
        Assert.Contains("Order_Save", Human("""{"warnings":[{"id":"X","count":1,"samples":[{"owner":"Order_Save","message":"Unused"}]}]}"""));

    [Fact]
    public void A_long_list_is_shown_whole()
    {
        var items = string.Join(",", Enumerable.Range(0, 400).Select(i => $"{{\"name\":\"item{i}\"}}"));
        var text = Human("{\"items\":[" + items + "]}");
        Assert.True(text.Contains("item399") && !text.Contains("more"), "a long list is shown whole");
    }

    [Fact]
    public void A_long_table_cell_is_shown_whole()
    {
        var detail = string.Join(" ", Enumerable.Repeat("word", 60)) + " END";
        Assert.Contains(detail, TerminalRender.Flat(Human("{\"checks\":[{\"name\":\"a\",\"status\":\"ok\",\"detail\":\"" + detail + "\"}]}")));
    }

    [Fact]
    public void A_deeply_nested_value_is_shown() =>
        Assert.Contains("[3]", Human("{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":[[1,2],[3]]}}}}}}}}"));

    [Fact]
    public void No_color_gives_no_escapes() => WithColors(false, () => Assert.DoesNotContain('\x1b', Human(ObjectJson)));

    [Fact]
    public void Color_highlights_error() => WithColors(true, () => Assert.Contains('\x1b', Human("""{"error":"boom"}""")));

    [Fact]
    public void Bars_render() => Assert.True(TerminalRender.Bar.Length > 0 && TerminalRender.Bullet.Length > 0, "bars render");

    // A wrapped value continued at a fixed column 26 (28 inside a record) whatever its key, not under the value
    // (live: "detail:" and "next:" of oml studio check --human).
    [Fact]
    public void A_long_value_wraps_under_the_values_start()
    {
        var words = string.Join(" ", Enumerable.Range(0, 80).Select(i => $"w{i}"));
        var lines = Human("{\"next\":\"" + words + "\",\"a\":{\"detail\":\"" + words + "\",\"id\":\"x\"}}").Replace("\r\n", "\n").Split('\n');
        int[] After(string label)
        {
            var at = Array.FindIndex(lines, l => TerminalRender.StripAnsi(l).TrimStart().StartsWith(label, StringComparison.Ordinal));
            if (at < 0) return [];
            var start = TerminalRender.StripAnsi(lines[at]).IndexOf(label, StringComparison.Ordinal) + label.Length;
            return lines.Skip(at + 1).TakeWhile(l => TerminalRender.StripAnsi(l).TrimStart().StartsWith('w')).Select(l => Lead(TerminalRender.StripAnsi(l)) - start).ToArray();
        }
        var next = After("next: ");
        var detail = After("detail: ");
        Assert.True(next.Length > 0 && next.All(d => d == 0) && detail.Length > 0 && detail.All(d => d == 0), "a long value wraps under the value's start");
    }

    // The first line's wrap took the least indentation of the other lines (2, "javascript:") and landed on the column of
    // the code lines under it (4): it read as a line of code (live: describe of a JavaScript node).
    [Fact]
    public void A_wrapped_first_line_of_a_multi_line_text_continues_right_of_every_other_line()
    {
        var sb = new StringBuilder();
        const string first = "JavaScriptNode ShowToast(Message: Text, Kind: Text, ActionLabel: Text) -> Clicked: Boolean";
        TerminalRender.Line(sb, 0, first + "\n  javascript:\n    var wait = 1;\n    done();", 40, 4);
        var lines = sb.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var starts = new[] { "javascript:", "var wait = 1;", "done();" }.Select(t => lines.First(l => l.Trim() == t)).Select(Lead).ToArray();
        var wraps = lines.Skip(1).TakeWhile(l => l.Trim() != "javascript:").ToArray();
        Assert.True(wraps.Length > 0 && wraps.All(w => !starts.Contains(Lead(w)) && Lead(w) > starts.Max()), "a wrapped first line of a multi-line text continues right of every other line");
    }

    [Fact]
    public void Help_groups_areas()
    {
        var help = TerminalRender.Help(CliUsage.Text, null);
        Assert.True(CliUsage.Areas.Length == 11 && help.Contains("Project") && help.Contains("Read a module") && help.Contains("For people") && help.Contains("oml inspect")
            && !help.Contains("Project:"), "help groups areas");
    }
}
