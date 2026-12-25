using System.Text.Json;
using OmlCli.Core.Authoring;

namespace OmlCli.Tests.Core;

public sealed class HtmlUiCompilerTests
{
    [Fact]
    public void Compiles_mustache_text_and_attributes()
    {
        var res = HtmlUiCompiler.Compile("<div class=\"card\" title=\"Score: {{ Score }}\">Points: {{ Score }}!</div>");
        var root = Assert.Single(res.Widgets);
        Assert.Equal("Container", root.GetProperty("type").GetString());
        Assert.Equal("\"card\"", root.GetProperty("style").GetString());
        Assert.Equal("\"Score: \" + (Score)", root.GetProperty("attributes").GetProperty("title").GetString());

        var children = root.GetProperty("children").EnumerateArray().ToList();
        Assert.Equal(3, children.Count);
        Assert.Equal("Text", children[0].GetProperty("type").GetString());
        Assert.Equal("Points: ", children[0].GetProperty("text").GetString());
        Assert.Equal("Expression", children[1].GetProperty("type").GetString());
        Assert.Equal("Score", children[1].GetProperty("value").GetString());
        Assert.Equal("!", children[2].GetProperty("text").GetString());
    }

    [Fact]
    public void Extracts_style_script_and_lifts_css_custom_properties()
    {
        var html = """
            <style>.board { background: #111; }</style>
            <div style="--accent: #3cb37a; width: 320px;" class="board"><canvas id="game" width="320" height="320"></canvas></div>
            <script>console.log('ready');</script>
            """;
        var res = HtmlUiCompiler.Compile(html);
        Assert.Contains(".board { background: #111; }", res.Css);
        Assert.Contains("--accent: #3cb37a", res.Css);
        Assert.Contains("console.log('ready');", res.Js);

        var div = Assert.Single(res.Widgets);
        Assert.Contains("oml-var-1", div.GetProperty("style").GetString());
        Assert.Equal("\"width: 320px\"", div.GetProperty("attributes").GetProperty("style").GetString());

        var canvas = Assert.Single(div.GetProperty("children").EnumerateArray());
        Assert.Equal("AdvancedHtml", canvas.GetProperty("type").GetString());
        Assert.Equal("canvas", canvas.GetProperty("tag").GetString());
        Assert.Equal("game", canvas.GetProperty("name").GetString());
    }

    [Fact]
    public void Converts_inline_svg_and_dialog_safely()
    {
        var html = """
            <svg width="20" height="20" viewBox="0 0 24 24"><path d="M0 0h24v24H0z"/></svg>
            <dialog id="dlg"><p>Hi</p></dialog>
            """;
        var res = HtmlUiCompiler.Compile(html);
        Assert.Equal(2, res.Widgets.Count);

        var svg = res.Widgets[0];
        Assert.Equal("Container", svg.GetProperty("type").GetString());
        Assert.Contains("oml-svg-1", svg.GetProperty("style").GetString());
        Assert.Contains("data:image/svg+xml,", res.Css);

        var dlg = res.Widgets[1];
        Assert.Equal("Container", dlg.GetProperty("type").GetString());
        Assert.Equal("\"auto\"", dlg.GetProperty("attributes").GetProperty("popover").GetString());
    }

    [Fact]
    public void Maps_controls_void_tags_and_directives()
    {
        var html = """
            <label for="NameInput">Name</label>
            <input id="NameInput" type="text" data-os-bind="UserName" placeholder="Your name">
            <button data-os-onclick="Save"></button>
            <div data-os-if="IsAdmin" data-os-list="Items.List" data-os-block="UI/ItemCard"></div>
            <img src="https://example.com/a.png">
            """;
        var res = HtmlUiCompiler.Compile(html);
        Assert.Equal(5, res.Widgets.Count);

        Assert.Equal("Label", res.Widgets[0].GetProperty("type").GetString());
        Assert.Equal("NameInput", res.Widgets[0].GetProperty("targetWidget").GetString());

        Assert.Equal("Input", res.Widgets[1].GetProperty("type").GetString());
        Assert.Equal("UserName", res.Widgets[1].GetProperty("variable").GetString());

        var btn = res.Widgets[2];
        Assert.Equal("Button", btn.GetProperty("type").GetString());
        Assert.Equal("Save", btn.GetProperty("onClick").GetString());
        Assert.Single(btn.GetProperty("children").EnumerateArray());

        var wrapped = res.Widgets[3];
        Assert.Equal("If", wrapped.GetProperty("type").GetString());
        var listNode = Assert.Single(wrapped.GetProperty("trueBranch").EnumerateArray());
        Assert.Equal("List", listNode.GetProperty("type").GetString());
        var blockNode = Assert.Single(listNode.GetProperty("children").EnumerateArray());
        Assert.Equal("BlockInstance", blockNode.GetProperty("type").GetString());
        Assert.Equal("UI/ItemCard", blockNode.GetProperty("sourceBlock").GetString());

        Assert.Equal("AdvancedHtml", res.Widgets[4].GetProperty("type").GetString());
        Assert.Equal("img", res.Widgets[4].GetProperty("tag").GetString());
    }

    [Fact]
    public void Buttons_and_links_without_onclick_emit_advanced_html()
    {
        var html = """
            <button data-js-act="start">Start</button>
            <button type="submit" disabled>Send</button>
            <a href="https://example.com">Docs</a>
            """;
        var res = HtmlUiCompiler.Compile(html);
        Assert.Equal(3, res.Widgets.Count);

        var b1 = res.Widgets[0];
        Assert.Equal("AdvancedHtml", b1.GetProperty("type").GetString());
        Assert.Equal("button", b1.GetProperty("tag").GetString());
        Assert.Equal("\"button\"", b1.GetProperty("attributes").GetProperty("type").GetString());

        var b2 = res.Widgets[1];
        Assert.Equal("AdvancedHtml", b2.GetProperty("type").GetString());
        Assert.Equal("\"submit\"", b2.GetProperty("attributes").GetProperty("type").GetString());
        Assert.Equal("\"disabled\"", b2.GetProperty("attributes").GetProperty("disabled").GetString());

        var a = res.Widgets[2];
        Assert.Equal("AdvancedHtml", a.GetProperty("type").GetString());
        Assert.Equal("a", a.GetProperty("tag").GetString());
        Assert.Equal("\"https://example.com\"", a.GetProperty("attributes").GetProperty("href").GetString());
    }
}
