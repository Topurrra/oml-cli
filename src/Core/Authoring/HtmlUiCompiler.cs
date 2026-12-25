using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OmlCli.Core.Authoring;

// Deterministic HTML/CSS/JS -> OutSystems Reactive widget compiler.
// Works identically offline on O11 Reactive and ODC apps with zero private Mentor DLL dependency.
// Handles:
//   - HTML5 void tags, comments, raw <style>/<script> extraction, HTML entities
//   - {{ expr }} mustache interpolation in text (Text + Expression widgets) and attributes
//   - CSS custom properties (--var: val) lifted out of inline style="..." into generated classes
//   - Inline <svg> converted safely into a <span> with background-image: url("data:image/svg+xml,...")
//   - <dialog> converted to <div popover="auto"> matching Builder.ReactiveChecks rules
//   - Directives: data-os-if, data-os-list, data-os-block, data-os-bind/data-os-variable,
//     data-os-onclick, data-os-onchange, data-os-visible, data-os-name, data-os-widget
static partial class HtmlUiCompiler
{
    public sealed record CompiledHtml(List<JsonElement> Widgets, string Css, string Js);

    sealed class Node
    {
        public string? Tag; // null for text node
        public string? Text;
        public string? RawOuter; // preserved raw markup for <svg>
        public Dictionary<string, string> Attrs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Node> Children { get; } = [];
    }

    static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr"
    };

    static readonly HashSet<string> ContainerTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "section", "header", "footer", "main", "nav", "article", "aside",
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "span", "ul", "ol", "li", "figure", "figcaption"
    };

    static readonly HashSet<string> SkipAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "class", "id", "for", "placeholder", "disabled", "type", "href", "src",
        "data-os-name", "data-os-visible", "data-os-onclick", "data-os-onchange",
        "data-os-bind", "data-os-variable", "data-os-if", "data-os-list",
        "data-os-block", "data-os-widget"
    };

    [GeneratedRegex(@"\{\{(.*?)\}\}", RegexOptions.Singleline)]
    private static partial Regex MustacheRegex();

    [GeneratedRegex(@"^--[A-Za-z][-A-Za-z0-9_]*$")]
    private static partial Regex CssVarNameRegex();

    public static CompiledHtml Compile(string? html, string? extraCss = null, string? extraJs = null)
    {
        var cssParts = new List<string>();
        var jsParts = new List<string>();
        var widgets = new List<JsonElement>();

        if (!string.IsNullOrWhiteSpace(html))
        {
            var roots = Parse(html);
            var ctx = new CompilerContext(cssParts, jsParts);
            foreach (var node in roots)
                foreach (var w in ctx.CompileNode(node))
                    widgets.Add(JsonSerializer.SerializeToElement(w));
        }

        if (!string.IsNullOrWhiteSpace(extraCss)) cssParts.Add(extraCss.Trim());
        if (!string.IsNullOrWhiteSpace(extraJs)) jsParts.Add(extraJs.Trim());

        return new CompiledHtml(
            widgets,
            CodeFormat.FormatCssIfMinified(string.Join("\n\n", cssParts.Where(p => p.Length > 0))),
            CodeFormat.FormatJsIfMinified(string.Join("\n\n", jsParts.Where(p => p.Length > 0))));
    }

    sealed class CompilerContext(List<string> cssParts, List<string> jsParts)
    {
        int varClassSeq;
        int svgClassSeq;

        public List<Dictionary<string, object?>> CompileNode(Node node)
        {
            if (node.Tag is null)
                return CompileText(node.Text ?? "");

            var tag = node.Tag.ToLowerInvariant();
            if (tag == "style")
            {
                var css = string.Concat(node.Children.Select(c => c.Text ?? "")).Trim();
                if (css.Length > 0) cssParts.Add(css);
                return [];
            }
            if (tag == "script")
            {
                var js = string.Concat(node.Children.Select(c => c.Text ?? "")).Trim();
                if (js.Length > 0) jsParts.Add(js);
                return [];
            }
            if (tag is "html" or "body" or "head")
            {
                var inner = new List<Dictionary<string, object?>>();
                foreach (var c in node.Children) inner.AddRange(CompileNode(c));
                return inner;
            }
            if (tag is "meta" or "title" or "link")
                return [];

            var widget = tag == "svg" ? CompileSvg(node) : CompileElement(node, tag);
            if (widget is null) return [];

            // Wrap with data-os-list first, then data-os-if so conditional lists behave as expected.
            if (node.Attrs.TryGetValue("data-os-list", out var listExpr) && !string.IsNullOrWhiteSpace(listExpr))
            {
                widget = new Dictionary<string, object?>
                {
                    ["type"] = "List",
                    ["source"] = listExpr.Trim(),
                    ["children"] = new List<Dictionary<string, object?>> { widget }
                };
            }
            if (node.Attrs.TryGetValue("data-os-if", out var ifCond) && !string.IsNullOrWhiteSpace(ifCond))
            {
                widget = new Dictionary<string, object?>
                {
                    ["type"] = "If",
                    ["condition"] = ifCond.Trim(),
                    ["trueBranch"] = new List<Dictionary<string, object?>> { widget }
                };
            }
            return [widget];
        }

        static List<Dictionary<string, object?>> CompileText(string raw)
        {
            var decoded = WebUtility.HtmlDecode(raw);
            if (string.IsNullOrWhiteSpace(decoded)) return [];
            var trimmed = CollapseWhitespace(decoded);
            if (trimmed.Length == 0) return [];

            var matches = MustacheRegex().Matches(trimmed);
            if (matches.Count == 0)
                return [new() { ["type"] = "Text", ["text"] = trimmed }];

            var list = new List<Dictionary<string, object?>>();
            var pos = 0;
            foreach (Match m in matches)
            {
                if (m.Index > pos)
                {
                    var before = trimmed[pos..m.Index];
                    if (before.Length > 0) list.Add(new() { ["type"] = "Text", ["text"] = before });
                }
                var expr = m.Groups[1].Value.Trim();
                if (expr.Length > 0) list.Add(new() { ["type"] = "Expression", ["value"] = expr });
                pos = m.Index + m.Length;
            }
            if (pos < trimmed.Length)
            {
                var after = trimmed[pos..];
                if (after.Length > 0) list.Add(new() { ["type"] = "Text", ["text"] = after });
            }
            return list;
        }

        Dictionary<string, object?>? CompileSvg(Node node)
        {
            var rawSvg = node.RawOuter ?? "";
            if (string.IsNullOrWhiteSpace(rawSvg)) return null;
            var cls = $"oml-svg-{++svgClassSeq}";
            var w = node.Attrs.TryGetValue("width", out var ws) ? CssDim(ws) : "24px";
            var h = node.Attrs.TryGetValue("height", out var hs) ? CssDim(hs) : "24px";
            var encoded = Uri.EscapeDataString(rawSvg.Replace('\n', ' ').Replace('\r', ' ').Trim());
            cssParts.Add(
                $".{cls} {{ display: inline-block; width: {w}; height: {h}; background-image: url(\"data:image/svg+xml,{encoded}\"); background-size: contain; background-repeat: no-repeat; background-position: center; }}");

            var classes = CombineClasses(node.Attrs.GetValueOrDefault("class"), cls);
            var obj = new Dictionary<string, object?>
            {
                ["type"] = "Container",
                ["style"] = ToOsExpr(classes)
            };
            SetCommon(obj, node, includeStyleClass: false);
            return obj;
        }

        Dictionary<string, object?>? CompileElement(Node node, string tag)
        {
            if (node.Attrs.TryGetValue("data-os-block", out var blockRef) && !string.IsNullOrWhiteSpace(blockRef))
            {
                var blk = new Dictionary<string, object?>
                {
                    ["type"] = "BlockInstance",
                    ["sourceBlock"] = blockRef.Trim()
                };
                if (NameOf(node) is { } bn) blk["name"] = bn;
                return blk;
            }

            if (tag == "dialog")
            {
                tag = "div";
                node.Attrs["popover"] = "auto";
            }

            var children = CompileChildren(node);
            var extraClasses = LiftCssVariables(node);

            if (tag == "button")
            {
                if (node.Attrs.TryGetValue("data-os-onclick", out var onClick) && !string.IsNullOrWhiteSpace(onClick))
                {
                    var btn = new Dictionary<string, object?> { ["type"] = "Button" };
                    ApplyClasses(btn, node, extraClasses, "style");
                    SetCommon(btn, node, includeStyleClass: false);
                    btn["onClick"] = onClick.Trim();
                    if (node.Attrs.ContainsKey("disabled")) btn["enabled"] = "False";
                    btn["children"] = children.Count > 0
                        ? children
                        : new List<Dictionary<string, object?>> { new() { ["type"] = "Expression", ["value"] = "\"\"" } };
                    return btn;
                }

                // JS-driven button without data-os-onclick: emit HTML element so Reactive never fails OnClick validation.
                var htmlBtn = new Dictionary<string, object?> { ["type"] = "AdvancedHtml", ["tag"] = "button" };
                ApplyClasses(htmlBtn, node, extraClasses, "style");
                SetCommon(htmlBtn, node, includeStyleClass: false);
                var btnType = node.Attrs.TryGetValue("type", out var bt) && !string.IsNullOrWhiteSpace(bt) ? bt.Trim() : "button";
                AddAttr(htmlBtn, "type", ToOsExpr(btnType));
                if (node.Attrs.ContainsKey("disabled")) AddAttr(htmlBtn, "disabled", "\"disabled\"");
                if (children.Count > 0) htmlBtn["children"] = children;
                return htmlBtn;
            }

            if (tag == "a")
            {
                if (node.Attrs.TryGetValue("data-os-onclick", out var onClick) && !string.IsNullOrWhiteSpace(onClick))
                {
                    var lnk = new Dictionary<string, object?> { ["type"] = "Link" };
                    ApplyClasses(lnk, node, extraClasses, "style");
                    SetCommon(lnk, node, includeStyleClass: false);
                    lnk["onClick"] = onClick.Trim();
                    lnk["children"] = children.Count > 0
                        ? children
                        : new List<Dictionary<string, object?>> { new() { ["type"] = "Expression", ["value"] = "\"\"" } };
                    return lnk;
                }

                // Plain link without data-os-onclick: emit HTML anchor so Reactive never fails OnClick validation.
                var htmlA = new Dictionary<string, object?> { ["type"] = "AdvancedHtml", ["tag"] = "a" };
                ApplyClasses(htmlA, node, extraClasses, "style");
                SetCommon(htmlA, node, includeStyleClass: false);
                if (node.Attrs.TryGetValue("href", out var href) && !string.IsNullOrWhiteSpace(href))
                    AddAttr(htmlA, "href", ToOsExpr(href));
                if (children.Count > 0) htmlA["children"] = children;
                return htmlA;
            }

            if (tag == "img")
            {
                var img = new Dictionary<string, object?> { ["type"] = "AdvancedHtml", ["tag"] = "img" };
                ApplyClasses(img, node, extraClasses, "style");
                SetCommon(img, node, includeStyleClass: false);
                if (node.Attrs.TryGetValue("src", out var src)) AddAttr(img, "src", ToOsExpr(src));
                return img;
            }

            if (tag == "form")
            {
                var form = new Dictionary<string, object?> { ["type"] = "Form" };
                ApplyClasses(form, node, extraClasses, "style");
                SetCommon(form, node, includeStyleClass: false);
                if (children.Count > 0) form["children"] = children;
                return form;
            }

            if (tag == "label")
            {
                var lbl = new Dictionary<string, object?> { ["type"] = "Label" };
                ApplyClasses(lbl, node, extraClasses, "style");
                SetCommon(lbl, node, includeStyleClass: false);
                if (node.Attrs.TryGetValue("for", out var target) && !string.IsNullOrWhiteSpace(target))
                    lbl["targetWidget"] = target.Trim();
                if (children.Count > 0) lbl["children"] = children;
                return lbl;
            }

            if (tag == "input")
            {
                var inputType = node.Attrs.GetValueOrDefault("type")?.Trim().ToLowerInvariant() ?? "text";
                var osWidget = node.Attrs.GetValueOrDefault("data-os-widget")?.Trim().ToLowerInvariant();
                var kind = osWidget == "switch" ? "Switch"
                    : inputType == "checkbox" ? "Checkbox"
                    : "Input";
                var inp = new Dictionary<string, object?> { ["type"] = kind };
                ApplyClasses(inp, node, extraClasses, "style");
                SetCommon(inp, node, includeStyleClass: false);
                if (BindVar(node) is { } v) inp["variable"] = v;
                if (node.Attrs.TryGetValue("data-os-onchange", out var oc) && !string.IsNullOrWhiteSpace(oc))
                    inp["onChange"] = oc.Trim();
                if (kind == "Input")
                {
                    if (node.Attrs.TryGetValue("placeholder", out var ph)) inp["prompt"] = ToOsExpr(ph);
                    inp["inputType"] = inputType switch
                    {
                        "number" => "Number",
                        "password" => "Password",
                        "email" => "Email",
                        "date" => "Date",
                        "datetime-local" => "DateTime",
                        "search" => "Search",
                        "tel" => "Phone",
                        _ => "Text"
                    };
                }
                if (node.Attrs.ContainsKey("disabled")) inp["enabled"] = "False";
                return inp;
            }

            if (tag == "textarea")
            {
                var ta = new Dictionary<string, object?> { ["type"] = "TextArea" };
                ApplyClasses(ta, node, extraClasses, "style");
                SetCommon(ta, node, includeStyleClass: false);
                if (BindVar(node) is { } v) ta["variable"] = v;
                if (node.Attrs.TryGetValue("placeholder", out var ph)) ta["prompt"] = ToOsExpr(ph);
                if (node.Attrs.ContainsKey("disabled")) ta["enabled"] = "False";
                return ta;
            }

            if (tag == "select")
            {
                var dd = new Dictionary<string, object?> { ["type"] = "Dropdown" };
                ApplyClasses(dd, node, extraClasses, "style");
                SetCommon(dd, node, includeStyleClass: false);
                if (BindVar(node) is { } v) dd["variable"] = v;
                return dd;
            }

            if (ContainerTags.Contains(tag))
            {
                var cont = new Dictionary<string, object?> { ["type"] = "Container" };
                ApplyClasses(cont, node, extraClasses, "style");
                SetCommon(cont, node, includeStyleClass: false);
                if (children.Count > 0) cont["children"] = children;
                return cont;
            }

            // Canvas, table, media, semantic inline tags -> AdvancedHtml.
            var adv = new Dictionary<string, object?>
            {
                ["type"] = "AdvancedHtml",
                ["tag"] = tag
            };
            ApplyClasses(adv, node, extraClasses, "style");
            SetCommon(adv, node, includeStyleClass: false);
            if (!VoidTags.Contains(tag) && children.Count > 0) adv["children"] = children;
            return adv;
        }

        List<Dictionary<string, object?>> CompileChildren(Node node)
        {
            var list = new List<Dictionary<string, object?>>();
            foreach (var c in node.Children) list.AddRange(CompileNode(c));
            return list;
        }

        string? LiftCssVariables(Node node)
        {
            if (!node.Attrs.TryGetValue("style", out var style) || string.IsNullOrWhiteSpace(style))
                return null;
            var vars = new List<string>();
            var plain = new List<string>();
            foreach (var decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = decl.IndexOf(':');
                if (colon <= 0) continue;
                var prop = decl[..colon].Trim();
                var val = decl[(colon + 1)..].Trim();
                if (CssVarNameRegex().IsMatch(prop)) vars.Add($"{prop}: {val}");
                else plain.Add($"{prop}: {val}");
            }
            if (vars.Count == 0) return null;
            if (plain.Count > 0) node.Attrs["style"] = string.Join("; ", plain);
            else node.Attrs.Remove("style");
            var cls = $"oml-var-{++varClassSeq}";
            cssParts.Add($".{cls} {{ {string.Join("; ", vars)}; }}");
            return cls;
        }

        static void ApplyClasses(
            Dictionary<string, object?> target, Node node, string? extraClass, string prop)
        {
            var combined = CombineClasses(node.Attrs.GetValueOrDefault("class"), extraClass);
            if (!string.IsNullOrWhiteSpace(combined))
                target[prop] = ToOsExpr(combined);
        }

        static void SetCommon(Dictionary<string, object?> target, Node node, bool includeStyleClass)
        {
            if (NameOf(node) is { } name) target["name"] = name;
            if (includeStyleClass && node.Attrs.TryGetValue("class", out var cls) && !string.IsNullOrWhiteSpace(cls))
                target["style"] = ToOsExpr(cls.Trim());
            if (node.Attrs.TryGetValue("data-os-visible", out var vis) && !string.IsNullOrWhiteSpace(vis))
                target["visible"] = vis.Trim();
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in node.Attrs)
            {
                if (SkipAttrs.Contains(kv.Key)) continue;
                if (!Regex.IsMatch(kv.Key, @"^[a-zA-Z_:][-a-zA-Z0-9_:.]*$")) continue;
                attrs[kv.Key] = ToOsExpr(kv.Value);
            }
            if (attrs.Count > 0) target["attributes"] = attrs;
        }

        static void AddAttr(Dictionary<string, object?> target, string key, string osExpr)
        {
            if (!target.TryGetValue("attributes", out var existing)
                || existing is not Dictionary<string, string> dict)
            {
                dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                target["attributes"] = dict;
            }
            dict[key] = osExpr;
        }

        static string? BindVar(Node node) =>
            node.Attrs.TryGetValue("data-os-bind", out var b) && !string.IsNullOrWhiteSpace(b) ? b.Trim()
            : node.Attrs.TryGetValue("data-os-variable", out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim()
            : null;

        static string? NameOf(Node node)
        {
            var raw = node.Attrs.TryGetValue("data-os-name", out var n) && !string.IsNullOrWhiteSpace(n) ? n.Trim()
                : node.Attrs.TryGetValue("id", out var id) && !string.IsNullOrWhiteSpace(id) ? id.Trim()
                : null;
            if (raw is null) return null;
            var cleaned = Regex.Replace(raw, @"[^A-Za-z0-9_]", "_");
            if (cleaned.Length == 0 || char.IsDigit(cleaned[0])) cleaned = "W_" + cleaned;
            return cleaned;
        }
    }

    static string CombineClasses(string? a, string? b)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(a)) list.Add(a.Trim());
        if (!string.IsNullOrWhiteSpace(b)) list.Add(b.Trim());
        return string.Join(" ", list);
    }

    static string CssDim(string raw)
    {
        var t = raw.Trim();
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? t + "px" : t;
    }

    static string ToOsExpr(string value)
    {
        var decoded = WebUtility.HtmlDecode(value);
        var matches = MustacheRegex().Matches(decoded);
        if (matches.Count == 0) return OsStringLiteral(decoded);
        if (matches.Count == 1 && matches[0].Index == 0 && matches[0].Length == decoded.Length)
            return matches[0].Groups[1].Value.Trim();

        var parts = new List<string>();
        var pos = 0;
        foreach (Match m in matches)
        {
            if (m.Index > pos) parts.Add(OsStringLiteral(decoded[pos..m.Index]));
            var expr = m.Groups[1].Value.Trim();
            if (expr.Length > 0) parts.Add($"({expr})");
            pos = m.Index + m.Length;
        }
        if (pos < decoded.Length) parts.Add(OsStringLiteral(decoded[pos..]));
        return string.Join(" + ", parts);
    }

    static string OsStringLiteral(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    static string CollapseWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        var ws = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!ws) { sb.Append(' '); ws = true; }
            }
            else { sb.Append(ch); ws = false; }
        }
        return sb.ToString();
    }

    // Minimal HTML5 parser supporting comments, raw <style>/<script>/<svg>, void elements, and quoted/unquoted/boolean attrs.
    static List<Node> Parse(string html)
    {
        var root = new Node { Tag = "__root__" };
        var stack = new Stack<Node>();
        stack.Push(root);
        var i = 0;
        var len = html.Length;

        while (i < len)
        {
            var lt = html.IndexOf('<', i);
            if (lt < 0)
            {
                stack.Peek().Children.Add(new Node { Text = html[i..] });
                break;
            }
            if (lt > i)
                stack.Peek().Children.Add(new Node { Text = html[i..lt] });

            if (html.AsSpan(lt).StartsWith("<!--"))
            {
                var end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = end < 0 ? len : end + 3;
                continue;
            }
            if (html.AsSpan(lt).StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || html.AsSpan(lt).StartsWith("<!doctype", StringComparison.Ordinal))
            {
                var end = html.IndexOf('>', lt + 2);
                i = end < 0 ? len : end + 1;
                continue;
            }
            if (lt + 1 < len && html[lt + 1] == '/')
            {
                var end = html.IndexOf('>', lt + 2);
                var closeName = (end < 0 ? html[(lt + 2)..] : html[(lt + 2)..end]).Trim();
                i = end < 0 ? len : end + 1;
                if (stack.Count > 1)
                {
                    var items = stack.ToArray();
                    var found = -1;
                    for (var k = 0; k < items.Length - 1; k++)
                        if (string.Equals(items[k].Tag, closeName, StringComparison.OrdinalIgnoreCase))
                        { found = k; break; }
                    if (found >= 0)
                        for (var k = 0; k <= found; k++) stack.Pop();
                }
                continue;
            }

            // Parse start tag.
            var j = lt + 1;
            while (j < len && !char.IsWhiteSpace(html[j]) && html[j] != '>' && html[j] != '/') j++;
            var tagName = html[(lt + 1)..j];
            if (tagName.Length == 0 || !char.IsLetter(tagName[0]))
            {
                stack.Peek().Children.Add(new Node { Text = "<" });
                i = lt + 1;
                continue;
            }

            var node = new Node { Tag = tagName };
            var selfClose = false;
            while (j < len)
            {
                while (j < len && char.IsWhiteSpace(html[j])) j++;
                if (j >= len) break;
                if (html[j] == '>') { j++; break; }
                if (html[j] == '/')
                {
                    selfClose = true;
                    j++;
                    if (j < len && html[j] == '>') j++;
                    break;
                }
                var aStart = j;
                while (j < len && html[j] != '=' && !char.IsWhiteSpace(html[j]) && html[j] != '>' && html[j] != '/') j++;
                var attrName = html[aStart..j];
                while (j < len && char.IsWhiteSpace(html[j])) j++;
                var attrVal = "";
                if (j < len && html[j] == '=')
                {
                    j++;
                    while (j < len && char.IsWhiteSpace(html[j])) j++;
                    if (j < len && (html[j] == '"' || html[j] == '\''))
                    {
                        var quote = html[j++];
                        var vStart = j;
                        while (j < len && html[j] != quote) j++;
                        attrVal = html[vStart..j];
                        if (j < len) j++;
                    }
                    else
                    {
                        var vStart = j;
                        while (j < len && !char.IsWhiteSpace(html[j]) && html[j] != '>') j++;
                        attrVal = html[vStart..j];
                    }
                }
                if (attrName.Length > 0) node.Attrs[attrName] = attrVal;
            }
            i = j;

            // Raw-text elements: <style>, <script>, and inline <svg> preserve full inner/outer markup verbatim.
            if (tagName.Equals("style", StringComparison.OrdinalIgnoreCase)
                || tagName.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                if (!selfClose)
                {
                    var closeTag = "</" + tagName;
                    var endIdx = html.IndexOf(closeTag, i, StringComparison.OrdinalIgnoreCase);
                    var content = endIdx < 0 ? html[i..] : html[i..endIdx];
                    node.Children.Add(new Node { Text = content });
                    if (endIdx < 0) i = len;
                    else
                    {
                        var gt = html.IndexOf('>', endIdx + closeTag.Length);
                        i = gt < 0 ? len : gt + 1;
                    }
                }
                stack.Peek().Children.Add(node);
                continue;
            }

            if (tagName.Equals("svg", StringComparison.OrdinalIgnoreCase))
            {
                if (selfClose)
                {
                    node.RawOuter = html[lt..i];
                }
                else
                {
                    var endIdx = html.IndexOf("</svg", i, StringComparison.OrdinalIgnoreCase);
                    if (endIdx < 0)
                    {
                        node.RawOuter = html[lt..];
                        i = len;
                    }
                    else
                    {
                        var gt = html.IndexOf('>', endIdx + 5);
                        var endPos = gt < 0 ? len : gt + 1;
                        node.RawOuter = html[lt..endPos];
                        i = endPos;
                    }
                }
                stack.Peek().Children.Add(node);
                continue;
            }

            stack.Peek().Children.Add(node);
            if (!selfClose && !VoidTags.Contains(tagName))
                stack.Push(node);
        }

        return root.Children;
    }
}
