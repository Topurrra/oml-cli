using System.Text.Json;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class CodeFormatApplyTests(StudioFixture studio) : StudioTest(studio)
{
    const string MinifiedScreenCss =
        ".hero{display:flex;flex-direction:column;gap:12px;padding:16px;background:#111;color:#fff;}.hero:hover{background:#222;}@media (max-width:600px){.hero{padding:8px;}}";

    const string MinifiedThemeCss =
        ".app-shell{display:grid;grid-template-columns:240px 1fr;min-height:100vh;background:#f8fafc;color:#0f172a;}.app-title{font-size:20px;font-weight:600;margin:0;padding:16px;border-radius:8px;}";

    const string MinifiedEditCss =
        ".edited{display:inline-flex;align-items:center;gap:8px;padding:10px 14px;border-radius:8px;background:#0ea5e9;color:#fff;}.edited:focus{outline:2px solid #0284c7;}";

    [Fact]
    public void Minified_css_is_prettified_on_screen_theme_and_edit_set_and_is_idempotent()
    {
        var (blank, dir, failures) = Start();
        try
        {
            string Write(string name, object value)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllText(path, JsonSerializer.Serialize(value));
                return path;
            }

            var spec1 = Write("css-create.json", new
            {
                themes = new[] { new { name = "PrettyTheme", styleSheet = MinifiedThemeCss } },
                screens = new[] { new { name = "PrettyScreen", styleSheet = MinifiedScreenCss } },
            });
            var out1 = Path.Combine(dir, "css1.oml");
            var (code1, report1) = Apply.Execute(blank, spec1, out1);
            if (code1 != 0)
            {
                failures.Add("create apply failed: " + JsonSerializer.Serialize(report1));
                Done(failures);
                return;
            }

            using (var built1 = Model.Load(out1))
            {
                var theme = built1.MobileThemes.FirstOrDefault(t => Model.NameOf(t) == "PrettyTheme");
                if (theme is null) failures.Add("PrettyTheme missing");
                else
                {
                    var css = theme.StyleSheet;
                    if (!css.Contains(".app-shell {\n  display:grid;", StringComparison.Ordinal) || css.Split('\n').Length < 8)
                        failures.Add("theme CSS not prettified:\n" + css);
                }

                var screen = ElementPaths.Resolve(built1, "MainFlow/PrettyScreen");
                var screenCss = Reflect.Get(screen, "StyleSheet") as string ?? "";
                if (!screenCss.Contains(".hero {\n  display:flex;", StringComparison.Ordinal)
                    || !screenCss.Contains("@media (max-width:600px) {\n  .hero {", StringComparison.Ordinal))
                    failures.Add("screen CSS not prettified:\n" + screenCss);
            }

            // Re-applying the exact same minified spec must be idempotent (changed == 0).
            var out2 = Path.Combine(dir, "css2.oml");
            var (code2, report2) = Apply.Execute(out1, spec1, out2);
            if (code2 != 0)
            {
                failures.Add("reapply failed: " + JsonSerializer.Serialize(report2));
                Done(failures);
                return;
            }
            var json2 = JsonSerializer.SerializeToElement(report2);
            if (json2.TryGetProperty("changed", out var changedEl) && changedEl.ValueKind == JsonValueKind.Array && changedEl.GetArrayLength() != 0)
                failures.Add("reapply was not idempotent, changed: " + changedEl.GetRawText());

            // Edit set with minified styleSheet must also prettify.
            var specEdit = Write("css-edit.json", new
            {
                edits = new[]
                {
                    new
                    {
                        op = "set",
                        element = "MainFlow/PrettyScreen",
                        properties = new { styleSheet = MinifiedEditCss },
                    }
                }
            });
            var out3 = Path.Combine(dir, "css3.oml");
            var (code3, report3) = Apply.Execute(out2, specEdit, out3);
            if (code3 != 0)
            {
                failures.Add("edit apply failed: " + JsonSerializer.Serialize(report3));
                Done(failures);
                return;
            }
            using (var built3 = Model.Load(out3))
            {
                var screen = ElementPaths.Resolve(built3, "MainFlow/PrettyScreen");
                var editedCss = Reflect.Get(screen, "StyleSheet") as string ?? "";
                if (!editedCss.Contains(".edited {\n  display:inline-flex;", StringComparison.Ordinal)
                    || !editedCss.Contains("\n\n.edited:focus {", StringComparison.Ordinal))
                    failures.Add("edited screen CSS not prettified:\n" + editedCss);
            }
        }
        catch (Exception e)
        {
            failures.Add(e.ToString());
        }
        Done(failures);
    }
}
