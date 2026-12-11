using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OmlCli.Core.Visuals;

static partial class SvgOptimizer
{
    static string Round(string value, int decimals)
    {
        var result = Number.Replace(value, m =>
        {
            if (!double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                || !double.IsFinite(n)) return m.Value;
            var shortened = SvgPath.Num(n, decimals);
            // Rounding a negative near zero removes its minus, which may have separated two numbers.
            return m.Index > 0 && (char.IsDigit(value[m.Index - 1]) || value[m.Index - 1] == '.')
                && !shortened.StartsWith('-') ? " " + shortened : shortened;
        });
        return Regex.Replace(result, @"\s+", " ").Trim();
    }

    // Declarations split on ';' outside quotes and parentheses; null when the text is not plain declarations.
    static List<(string Name, string Value)>? Declarations(string style)
    {
        var parts = new List<string>(); var depth = 0; char quote = '\0'; var start = 0;
        for (var i = 0; i < style.Length; i++)
        {
            var c = style[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ';' && depth == 0) { parts.Add(style[start..i]); start = i + 1; }
            else if (c == '/' && i + 1 < style.Length && style[i + 1] == '*') return null;
        }
        parts.Add(style[start..]);
        var result = new List<(string, string)>();
        foreach (var part in parts.Where(p => p.Trim().Length > 0))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) return null;
            result.Add((part[..colon].Trim().ToLowerInvariant(), part[(colon + 1)..].Trim()));
        }
        return result;
    }

    // style="fill:red" becomes fill="red" when that is shorter. A style beats presentation attributes, so it replaces
    // them.
    static void StyleToAttributes(XElement e)
    {
        if (e.Attribute("style") is not { } style || Declarations(style.Value) is not { } decls) return;
        if (decls.Count == 0) { style.Remove(); return; }
        var movable =
            decls.Where(d => Presentation.Contains(d.Name) && !d.Value.Contains("!important") && d.Value.Length > 0)
                .ToList();
        var rest = decls.Except(movable).ToList();
        var restText = string.Join(";", rest.Select(d => d.Name + ":" + d.Value));
        var asStyle = 9 + string.Join(";", decls.Select(d => d.Name + ":" + d.Value)).Length;
        var asAttributes =
            movable.Sum(d => d.Name.Length + d.Value.Length + 4) + (rest.Count > 0 ? 9 + restText.Length : 0);
        if (movable.Count == 0 || asAttributes >= asStyle)
        {
            style.Value = string.Join(";", decls.Select(d => d.Name + ":" + Normalize(d)));
            return;
        }
        foreach (var d in movable) e.SetAttributeValue(d.Name, Normalize(d));
        if (rest.Count > 0) style.Value = restText; else style.Remove();
        static string Normalize((string Name, string Value) d) =>
            ColorProps.Contains(d.Name) ? Color(d.Value) : d.Value;
    }

    static readonly (Dictionary<string, string> NameToHex, Dictionary<string, string> HexToName) Names = BuildNames();
    static (Dictionary<string, string>, Dictionary<string, string>) BuildNames()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hexToName = new Dictionary<string, string>();
        foreach (var known in Enum.GetValues<System.Drawing.KnownColor>())
        {
            var c = System.Drawing.Color.FromKnownColor(known);
            if (c.IsSystemColor || c.A != 255) continue;
            var hex = ShortHex($"#{c.R:x2}{c.G:x2}{c.B:x2}"); var name = c.Name.ToLowerInvariant();
            names[name] = hex;
            if (name.Length < hex.Length && (!hexToName.TryGetValue(hex, out var other) || other.Length > name.Length))
                hexToName[hex] = name;
        }
        return (names, hexToName);
    }
    static string ShortHex(string hex) =>
        hex.Length == 7 && hex[1] == hex[2] && hex[3] == hex[4] && hex[5] == hex[6] ? $"#{hex[1]}{hex[3]}{hex[5]}"
        : hex;
    static readonly Regex Rgb =
        new(
            @"^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // #ffffff -> #fff, rgb(255,0,0) -> red, white -> #fff. Anything else (currentColor, url(), none) is kept.
    internal static string Color(string value)
    {
        var v = value.Trim(); string? hex = null;
        if (Regex.IsMatch(v, "^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")) hex = v.ToLowerInvariant();
        else if (Rgb.Match(v) is { Success: true } m
            && m.Groups.Values.Skip(1).All(g => int.Parse(g.Value, CultureInfo.InvariantCulture) <= 255))
            hex =
                "#" + string.Concat(
                    m.Groups.Values.Skip(1)
                        .Select(
                            g =>
                                int.Parse(g.Value, CultureInfo.InvariantCulture)
                                    .ToString("x2", CultureInfo.InvariantCulture)));
        else if (Names.NameToHex.TryGetValue(v, out var named)) hex = named;
        if (hex is null) return value;
        hex = ShortHex(hex);
        return Names.HexToName.TryGetValue(hex, out var name) ? name : hex;
    }

    // The element's own value of a property: its style declaration beats its attribute.
    static string? Prop(XElement e, string name)
    {
        if (Attr(e, "style") is { } style)
        {
            // A style we cannot read counts as setting the property, which keeps every check on the safe side.
            if (Declarations(style) is not { } decls)
                return style.Contains(name, StringComparison.OrdinalIgnoreCase) ? "?" : Attr(e, name);
            if (decls.LastOrDefault(d => d.Name == name) is { Name: not null } d) return d.Value;
        }
        return Attr(e, name);
    }

    static bool SetAbove(XElement e, string name) => e.Ancestors().Any(a => Prop(a, name) is not null);

    static bool Zero(string? v) =>
        v is not null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n == 0;

    // Initial values: non-inherited ones always go (a stylesheet rule would beat the attribute anyway); inherited ones
    // only when `inherited` is set and nothing above sets the property. Declarations in a style attribute only when
    // `styles` is set: a style attribute beats a stylesheet rule, so with a stylesheet even "opacity:1" matters.
    static void RemoveDefaults(XElement e, bool inherited, bool styles)
    {
        var local = e.Name.LocalName;
        bool Initial(string name, string value) =>
            (InheritedDefaults.TryGetValue(name, out var defaults)
                && defaults.Contains(ColorProps.Contains(name) ? Color(value) : value) && inherited
                && !SetAbove(e, name))
            || (name is "opacity" or "stop-opacity" or "flood-opacity" && value == "1")
                || (name == "display" && value == "inline");
        if (styles && e.Attribute("style") is { } style && Declarations(style.Value) is { } decls
            && decls.All(d => !d.Value.Contains("!important")))
        {
            var kept = decls.Where(d => !Initial(d.Name, d.Value)).ToList();
            if (kept.Count == 0) style.Remove();
            else if (kept.Count < decls.Count) style.Value = string.Join(";", kept.Select(d => d.Name + ":" + d.Value));
        }
        foreach (var a in e.Attributes().Where(a => a.Name.Namespace == XNamespace.None).ToArray())
        {
            var name = a.Name.LocalName; var value = a.Value.Trim();
            // A style declaration of the same property beats the attribute, so the attribute alone decides nothing
            // then.
            if (Initial(name, value) && Prop(e, name) == a.Value) a.Remove();
            else if (Zero(value)
                && ((local is "rect" or "use" && name is "x" or "y")
                || (local is "circle" or "ellipse" && name is "cx" or "cy")
                || (local == "line" && name is "x1" or "y1" or "x2" or "y2"))) a.Remove();
            else if (e.Parent is null
                && (name is "x" or "y" && Zero(value) || name == "preserveAspectRatio" && value == "xMidYMid meet"
                || name == "version")) a.Remove();
        }
    }

    static bool Plain(string? v, out double n)
    {
        n = 0;
        return v is null
            || (double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out n)
            && double.IsFinite(n));
    }

    static void ShapeToPath(XElement e, int decimals, bool markers)
    {
        // Markers apply to paths but not to rectangles.
        if (markers && e.Name.LocalName == "rect") return;
        List<SvgPath.Seg>? segs = null; string[] remove;
        switch (e.Name.LocalName)
        {
            case "rect":
                remove = ["x", "y", "width", "height"];
                if (e.Attribute("rx") is not null || e.Attribute("ry") is not null) return;
                if (!Plain(Attr(e, "x"), out var x) || !Plain(Attr(e, "y"), out var y)
                    || !Plain(Attr(e, "width"), out var w) || !Plain(Attr(e, "height"), out var h)
                    || Attr(e, "width") is null || Attr(e, "height") is null || w <= 0 || h <= 0) return;
                segs =
                    [
                        new('M', [x, y]),
                        new('L', [x + w, y]),
                        new('L', [x + w, y + h]),
                        new('L', [x, y + h]),
                        new('Z', [x, y])];
                break;
            case "line":
                remove = ["x1", "y1", "x2", "y2"];
                if (!Plain(Attr(e, "x1"), out var x1) || !Plain(Attr(e, "y1"), out var y1)
                    || !Plain(Attr(e, "x2"), out var x2) || !Plain(Attr(e, "y2"), out var y2)) return;
                segs = [new('M', [x1, y1]), new('L', [x2, y2])];
                break;
            case "polyline" or "polygon":
                remove = ["points"];
                var nums =
                    Number.Matches(Attr(e, "points") ?? "")
                        .Select(m => double.Parse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
                if (nums.Length < 4 || nums.Length % 2 != 0 || Regex.IsMatch(Attr(e, "points")!, @"[^\d\s,.eE+-]"))
                    return;
                segs = [new('M', [nums[0], nums[1]])];
                for (var i = 2; i < nums.Length; i += 2) segs.Add(new('L', [nums[i], nums[i + 1]]));
                if (e.Name.LocalName == "polygon") segs.Add(new('Z', [nums[0], nums[1]]));
                break;
            default: return;
        }
        var d = SvgPath.Write(segs, decimals);
        var tags = e.Nodes().Any() ? 2 : 1;
        var before =
            remove.Sum(
                n => e.Attribute(n) is { } a ? n.Length + Round(a.Value, decimals).Length + 4 : 0)
                    + e.Name.LocalName.Length * tags;
        if (d.Length + 5 + 4 * tags >= before) return;
        foreach (var n in remove) e.Attribute(n)?.Remove();
        e.Name = Ns + "path";
        e.SetAttributeValue("d", d);
    }

    static bool HasTitle(XElement e) => e.Elements().Any(c => c.Name == Ns + "title" || c.Name == Ns + "desc");

    static bool CollapseGroups(XDocument doc, bool removeIds)
    {
        var changed = false; var refs = Referenced(doc);
        foreach (var g in doc.Descendants(Ns + "g").Where(IsSvg).Reverse().ToArray())
        {
            // A switch picks one child; a clipPath may not hold groups at all, so renderers skip them: both stay as
            // they are.
            if (g.Parent is null || g.Parent.Name == Ns + "switch" || g.Ancestors(Ns + "clipPath").Any() || HasTitle(g))
                continue;
            var attrs = g.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
            var children = g.Elements().ToList();
            if (children.Count == 0 && g.Nodes().All(n => n is XText t && string.IsNullOrWhiteSpace(t.Value))
                && g.Attribute("filter") is null
                && (Attr(g, "id") is null || (removeIds && !refs.Contains(Attr(g, "id")!))))
            { g.Remove(); changed = true; continue; }
            if (g.Nodes().Any(n => n is XText t && !string.IsNullOrWhiteSpace(t.Value))) continue;
            if (attrs.Count == 0) { g.ReplaceWith(g.Nodes()); changed = true; continue; }
            if (children.Count != 1 || !IsSvg(children[0]) || children[0].Name == Ns + "title"
                || children[0].Name == Ns + "desc") continue;
            if (!attrs.All(
                a =>
                    a.Name.Namespace == XNamespace.None
                    && (a.Name.LocalName == "transform" || Inherited.Contains(a.Name.LocalName)))) continue;
            var child = children[0];
            // A nested <svg> takes no transform in SVG 1.1; a transform-origin or transform-box on the child would
            // apply to the group's transform as well once it moves down.
            if (g.Attribute("transform") is not null && (child.Name == Ns + "svg" || HasOrigin(child))) continue;
            // The child's own style attribute would beat a pushed-down attribute only for the same property; check both
            // forms.
            if (Attr(child, "style") is { } childStyle
                && attrs.Any(a => childStyle.Contains(a.Name.LocalName, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var a in attrs)
            {
                if (a.Name.LocalName == "transform")
                    child.SetAttributeValue(
                        "transform", (a.Value.Trim() + " " + (Attr(child, "transform") ?? "")).Trim());
                else if (child.Attribute(a.Name) is null) child.SetAttributeValue(a.Name, a.Value);
            }
            g.ReplaceWith(child);
            changed = true;
        }
        return changed;
    }

    internal static HashSet<string> Referenced(XDocument doc)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in doc.Descendants().Attributes())
        {
            foreach (Match m in UrlRef.Matches(a.Value)) ids.Add(m.Groups[1].Value);
            var name = a.Name.LocalName;
            if (name == "href" && a.Value.StartsWith('#')) ids.Add(a.Value[1..]);
            if (name is "aria-labelledby" or "aria-describedby" or "aria-controls" or "aria-owns"
                or "aria-activedescendant" or "aria-flowto" or "begin" or "end" or "for")
                foreach (var token in a.Value.Split(
                    [' ', ';', '\t', '\n', '\r', '+', '-'],
                    StringSplitOptions.RemoveEmptyEntries)) ids.Add(token.Split('.')[0]);
        }
        foreach (var t in doc.DescendantNodes().OfType<XText>()
            .Where(t => t.Parent?.Name.LocalName is "style" or "script"))
            foreach (Match m in Regex.Matches(t.Value, @"#([A-Za-z_][\w-]*)")) ids.Add(m.Groups[1].Value);
        return ids;
    }

    // Definitions nothing can reach. By default anything with an id stays, because another file or page may use it
    // (`file.svg#icon`, <use href="sprite.svg#icon">, a :target stack). With `removeIds`, unreferenced definitions and
    // ids go too, except symbol and view ids.
    static bool RemoveUnused(XDocument doc, bool removeIds)
    {
        var changed = false;
        var refs = Referenced(doc);
        bool Used(XElement e) =>
            e.DescendantsAndSelf().Any(d => Attr(d, "id") is { } id && (!removeIds || refs.Contains(id)));
        foreach (var e in doc.Descendants().Where(IsSvg).ToArray())
        {
            if (e.Parent is null) continue;
            var inDefs = e.Parent.Name == Ns + "defs";
            // Fonts and colour profiles are found by name, not by id.
            if ((inDefs
                && e.Name.LocalName is not ("style" or "script" or "symbol" or "font" or "font-face" or "color-profile")
                || Paint.Contains(e.Name.LocalName)) && !Used(e))
            { e.Remove(); changed = true; }
        }
        foreach (var defs in doc.Descendants(Ns + "defs").Where(d => !d.HasElements && d.Attribute("id") is null)
            .ToArray()) { defs.Remove(); changed = true; }
        if (!removeIds) return changed;
        refs = Referenced(doc);
        foreach (var e in doc.Descendants().Where(IsSvg))
            if (e.Attribute("id") is { } id && !refs.Contains(id.Value) && e.Parent is not null
                && e.Name.LocalName is not ("symbol" or "view"))
            { id.Remove(); changed = true; }
        return changed;
    }
}
