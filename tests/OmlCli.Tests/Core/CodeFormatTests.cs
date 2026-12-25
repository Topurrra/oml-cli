using OmlCli.Core.Authoring;

namespace OmlCli.Tests.Core;

public sealed class CodeFormatTests
{
    [Fact]
    public void Prettifies_minified_js_while_keeping_for_loops_and_os_globals()
    {
        var minified = "(function(){const GRID=18;const CELL=20;let snake=[{x:9,y:9},{x:8,y:9}];function draw(){for(let i=0;i<=GRID;i++){ctx.moveTo(i*CELL,0);ctx.stroke();}if($parameters.Ok){$actions.Done();}else{return;}}draw();})();";
        var pretty = CodeFormat.FormatJsIfMinified(minified);
        var lines = pretty.Split('\n');
        Assert.True(lines.Length > 15, $"Expected multi-line output, got {lines.Length} lines:\n{pretty}");
        Assert.All(lines, l => Assert.True(l.Length < 100, $"Line too long ({l.Length}): {l}"));
        Assert.Contains("for(let i=0; i<=GRID; i++)", pretty);
        Assert.Contains("const GRID=18;\n", pretty);
        Assert.Contains("$parameters.Ok", pretty);
        Assert.Contains("$actions.Done();", pretty);
        Assert.Contains("} else {", pretty);
        Assert.Contains("{x:9,y:9}", pretty);
    }

    [Fact]
    public void Preserves_strings_templates_and_regex_literals()
    {
        var minified = "function check(v){const s=\"a;b{c}\";const t=`x;y{z}`;const r=/a;b{1,2}/g;const longer='012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789';return r.test(v)?s+t+longer:'';}";
        var pretty = CodeFormat.FormatJsIfMinified(minified);
        Assert.Contains("\"a;b{c}\"", pretty);
        Assert.Contains("`x;y{z}`", pretty);
        Assert.Contains("/a;b{1,2}/g", pretty);
    }

    [Fact]
    public void Leaves_short_and_already_formatted_js_unchanged()
    {
        const string shortJs = "console.log('hi');";
        Assert.Equal(shortJs, CodeFormat.FormatJsIfMinified(shortJs));

        var multi = "function a() {\n  const x = 1;\n  return x;\n}\n" + new string(' ', 0) + "// end";
        Assert.Equal(multi, CodeFormat.FormatJsIfMinified(multi));
    }

    [Fact]
    public void Prettifies_minified_css_without_breaking_data_uris()
    {
        var css = ".a{display:grid;gap:8px;padding:12px;color:#fff;background:#111;}.b{background-image:url(\"data:image/svg+xml,%3Csvg%3E%3Cpath%20d='M0;0'/%3E%3C/svg%3E\");display:inline-block;width:24px;height:24px;}";
        var pretty = CodeFormat.FormatCssIfMinified(css);
        var lines = pretty.Split('\n');
        Assert.True(lines.Length >= 8);
        Assert.Contains("data:image/svg+xml,%3Csvg%3E%3Cpath%20d='M0;0'/%3E%3C/svg%3E", pretty);
        Assert.Contains("  display:grid;", pretty);
    }
}
