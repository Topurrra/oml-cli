using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using OmlCli.Core.Inspection;
using SkiaSharp;
using Svg.Skia;

namespace OmlCli.Core.Visuals;

// Lossless-looking SVG optimization in the spirit of SVGO, written for oml (no SVGO code). Every result is drawn with
// Svg.Skia at 1x and 4x and compared with the original; if the pixels differ, the original is kept.
static partial class SvgOptimizer
{
    internal sealed record Result(byte[] Bytes, bool Kept, string? Reason, int? Decimals, double Mismatch);

    static readonly XNamespace Ns = "http://www.w3.org/2000/svg";
    static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    static readonly HashSet<string> Presentation =
        new(
            ("alignment-baseline baseline-shift clip clip-path clip-rule color color-interpolation color-interpolation-filters " +
        "color-profile color-rendering cursor direction display dominant-baseline fill fill-opacity fill-rule filter flood-color flood-opacity font-family " +
        "font-size font-size-adjust font-stretch font-style font-variant font-weight glyph-orientation-horizontal glyph-orientation-vertical image-rendering " +
        "kerning letter-spacing lighting-color marker-end marker-mid marker-start mask opacity overflow pointer-events shape-rendering stop-color stop-opacity " +
        "stroke stroke-dasharray stroke-dashoffset stroke-linecap stroke-linejoin stroke-miterlimit stroke-opacity stroke-width text-anchor text-decoration " +
        "text-rendering unicode-bidi visibility word-spacing writing-mode").Split(' '));
    static readonly HashSet<string> Inherited =
        new(("clip-rule color color-interpolation color-interpolation-filters color-rendering cursor direction fill " +
        "fill-opacity fill-rule font-family font-size font-size-adjust font-stretch font-style font-variant font-weight glyph-orientation-horizontal " +
        "glyph-orientation-vertical image-rendering kerning letter-spacing marker-end marker-mid marker-start pointer-events shape-rendering stroke " +
        "stroke-dasharray stroke-dashoffset stroke-linecap stroke-linejoin stroke-miterlimit stroke-opacity stroke-width text-anchor text-rendering " +
        "visibility word-spacing writing-mode").Split(' '));
    static readonly HashSet<string> ColorProps =
        ["fill", "stroke", "stop-color", "flood-color", "lighting-color", "color"];
    // Inherited properties at their initial value: removable when no ancestor sets the property.
    static readonly Dictionary<string, string[]> InheritedDefaults = new()
    {
        ["fill"] = ["#000", "black"],
        ["fill-opacity"] = ["1"],
        ["fill-rule"] = ["nonzero"],
        ["clip-rule"] = ["nonzero"],
        ["stroke"] = ["none"],
        ["stroke-width"] = ["1"],
        ["stroke-opacity"] = ["1"],
        ["stroke-linecap"] = ["butt"],
        ["stroke-linejoin"] = ["miter"],
        ["stroke-miterlimit"] = ["4"],
        ["stroke-dasharray"] = ["none"],
        ["stroke-dashoffset"] = ["0"],
        ["visibility"] = ["visible"],
    };
    // Lengths take the decimals chosen from the viewBox size; ratios (0..1 and similar) always keep 3 decimals.
    static readonly HashSet<string> LengthAttributes =
        new(
            "x y x1 y1 x2 y2 cx cy r rx ry fx fy width height dx dy points stroke-width stroke-dasharray stroke-dashoffset font-size letter-spacing word-spacing markerWidth markerHeight refX refY startOffset".Split(' '));
    static readonly HashSet<string> RatioAttributes =
        new("fill-opacity stroke-opacity opacity stop-opacity flood-opacity offset stroke-miterlimit".Split(' '));
    static readonly HashSet<string> Animation = ["animate", "set", "animateTransform", "animateMotion", "animateColor"];
    static readonly HashSet<string> Paint =
        ["linearGradient", "radialGradient", "pattern", "clipPath", "mask", "marker", "filter"];
    static readonly Regex Number = new(@"[-+]?(?:\d+\.\d*|\.\d+|\d+)(?:[eE][-+]?\d+)?", RegexOptions.CultureInvariant);
    static readonly Regex UrlRef = new(@"url\(\s*['""]?#([^)'""\s]+)", RegexOptions.CultureInvariant);

    static bool Editor(string ns) =>
        ns.Contains("inkscape", StringComparison.OrdinalIgnoreCase)
        || ns.Contains("sodipodi", StringComparison.OrdinalIgnoreCase)
        || ns.StartsWith("http://ns.adobe.com/", StringComparison.OrdinalIgnoreCase)
            || ns.Contains("sketch", StringComparison.OrdinalIgnoreCase)
        || ns.StartsWith("http://www.figma.com", StringComparison.OrdinalIgnoreCase);

    // Default decimals: 3 significant digits of the viewBox size. The quality gate then tries 1 and 2 more if needed.
    internal static int AutoDecimals(XDocument doc)
    {
        var root = doc.Root!;
        double size = 0;
        if ((string?)root.Attribute("viewBox") is { } vb
            && vb.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries) is { Length: 4 } parts
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var vw)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var vh))
            size = Math.Max(Math.Abs(vw), Math.Abs(vh));
        else if (double.TryParse(
            (string?)root.Attribute("width"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(
                (string?)root.Attribute("height"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            size = Math.Max(w, h);
        return size > 0 && double.IsFinite(size) ? Math.Clamp((int)Math.Ceiling(3 - Math.Log10(size)), 0, 6) : 3;
    }

    internal static Result Run(byte[] original, int? precision, bool stripTitle, bool aggressive, bool removeIds)
    {
        var source = ImageAssets.ReadSvg(original);
        var before = Draw(source);
        if (before is null)
            return new(
                original,
                true,
                "Svg.Skia draws nothing for this SVG, so a result could not be checked. Kept the original.",
                null,
                0);
        var auto = AutoDecimals(source);
        var tries = precision is { } p ? [p] : new[]
        {
            auto,
            auto + 1,
            auto + 2
        }.Select(d => Math.Min(d, 10)).Distinct().ToArray();
        string? reason = null; double mismatch = 0;
        foreach (var decimals in tries)
        {
            var doc = new XDocument(source);
            Optimize(doc, decimals, stripTitle, aggressive, removeIds);
            var bytes = Encoding.UTF8.GetBytes(Serialize(doc));
            var (same, percent) = Compare(before, Draw(doc));
            mismatch = percent;
            if (same)
                return bytes.Length < original.Length ? new(bytes, false, null, decimals, mismatch)
                    : new(
                        original,
                        true,
                        bytes.Length == original.Length ? "Nothing to remove. Kept the original."
                            : "The optimized SVG is not smaller. Kept the original.",
                        decimals,
                        mismatch);
            reason =
                FormattableString.Invariant(
                    $"Optimizing with {decimals} decimals changes {mismatch:0.###}% of the pixels");
        }
        return new(
            original,
            true,
            reason + (precision is null ? "" : "; try a higher --precision") + ". Kept the original.",
            null,
            mismatch);
    }

    // LINQ to XML writes "<path ... />"; the space before "/>" is never needed.
    internal static string Serialize(XDocument doc)
    {
        var text = doc.ToString(SaveOptions.DisableFormatting);
        return doc.DescendantNodes().OfType<XText>().Any(t => t.Value.Contains("\" />")) ? text
            : text.Replace("\" />", "\"/>");
    }

    // Two drawings of the SVG: `Fine` at up to 4x (2048 pixels at most on the long side), `Coarse` the same averaged
    // down to 1x. Averaging cancels the sub-pixel steps of Skia's anti-aliasing, which a tiny coordinate change can
    // flip.
    internal sealed record Drawing(byte[] Fine, int FineCount, byte[] Coarse, int CoarseCount);

    internal static Drawing? Draw(XDocument doc)
    {
        SKPicture? picture;
        using var svg = new SKSvg();
        try { using var reader = doc.CreateReader(); picture = svg.Load(reader); }
        // Svg.Skia throws many types on an SVG it cannot draw; none means the optimizer keeps the original.
        catch (Exception) { return null; }
        var bounds = picture?.CullRect ?? SKRect.Empty;
        if (picture is null
            || !(bounds.Width > 0 && bounds.Height > 0 && float.IsFinite(bounds.Width)
            && float.IsFinite(bounds.Height))) return null;
        // The 1x drawing has a long side of 256 to 1024 pixels: browsers often show an SVG larger than its own size (an
        // SVG with only a viewBox is 300 pixels wide by default), and the result must look the same there too.
        var longSide = Math.Max(bounds.Width, bounds.Height);
        var baseScale = Math.Clamp(longSide, 256f, 1024f) / longSide;
        int w = Math.Max(1, (int)Math.Ceiling(bounds.Width * baseScale)), h =
            Math.Max(1, (int)Math.Ceiling(bounds.Height * baseScale));
        var s = Math.Clamp(2048 / Math.Max(w, h), 1, 4);
        using var bitmap = new SKBitmap(w * s, h * s, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(baseScale * s); canvas.Translate(-bounds.Left, -bounds.Top);
            canvas.DrawPicture(picture);
        }
        var fine = bitmap.Bytes;
        if (!fine.Where((_, i) => i % 4 == 3).Any(a => a != 0)) return null;
        var coarse = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 4; c++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < s; dy++) for (var dx = 0; dx < s; dx++)
                        sum += fine[(((y * s + dy) * w * s) + x * s + dx) * 4 + c];
                    coarse[(y * w + x) * 4 + c] = (byte)((sum + s * s / 2) / (s * s));
                }
        return new(fine, w * s * h * s, coarse, w * h);
    }

    // Same when at most 0.05% of the 1x pixels differ by more than 24 of 255 in a channel, and at most 0.1% of the
    // fine pixels by more than 64 (at least one pixel each). The percent is the 1x share.
    internal static (bool Same, double Percent) Compare(Drawing a, Drawing? b)
    {
        if (b is null || a.Fine.Length != b.Fine.Length) return (false, 100);
        static long Count(byte[] x, byte[] y, int limit)
        {
            long bad = 0;
            for (var i = 0; i < x.Length; i += 4)
                if (Math.Abs(x[i] - y[i]) > limit || Math.Abs(x[i + 1] - y[i + 1]) > limit
                    || Math.Abs(x[i + 2] - y[i + 2]) > limit || Math.Abs(x[i + 3] - y[i + 3]) > limit) bad++;
            return bad;
        }
        long coarse = Count(a.Coarse, b.Coarse, 24), fine = Count(a.Fine, b.Fine, 64);
        var same = coarse <= Math.Max(1, a.CoarseCount * 0.0005) && fine <= Math.Max(1, a.FineCount * 0.001);
        return (same, 100.0 * coarse / a.CoarseCount);
    }

    static bool IsSvg(XElement e) => e.Name.Namespace == Ns && !e.Ancestors().Any(a => a.Name == Ns + "foreignObject");
    static string? Attr(XElement e, string name) => (string?)e.Attribute(name);

    // The default keeps what other files and page CSS can use: ids and the definitions that carry them (sprites,
    // `file.svg#icon`), style attributes (they beat page CSS), explicit inherited values such as fill="#000" (page CSS
    // on the svg would reach them otherwise) and element names other than g. `aggressive` drops those too and turns
    // shapes into paths; it is for SVGs used as <img> or a CSS background. `removeIds` drops ids nothing in the file
    // uses.
    internal static void Optimize(
        XDocument doc, int decimals, bool stripTitle, bool aggressive = false, bool removeIds = false)
    {
        StripMetadataAndEditor(doc, stripTitle);

        // Scripts and animation can reach any element or attribute: then only text-level changes are made. A stylesheet
        // can select elements by name, structure or class, so it also keeps the structure and the style attributes,
        // but unused definitions and ids can still go (its #id references count as references).
        var scripted = doc.Descendants().Any(e => e.Name == Ns + "script" || Animation.Contains(e.Name.LocalName))
            || doc.Descendants().Attributes()
                .Any(a => a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    && a.Name.Namespace == XNamespace.None);
        var structural = !scripted && !doc.Descendants(Ns + "style").Any();
        var markers = doc.Descendants(Ns + "marker").Any()
            || doc.Descendants().Attributes()
                .Any(a => a.Name.LocalName.StartsWith("marker", StringComparison.Ordinal));

        OptimizeStructure(doc, decimals, aggressive, removeIds, structural, scripted, markers);
        RoundNumericAttributes(doc, decimals, scripted);
        CleanupNamespacesAndWhitespace(doc);
    }

    static void StripMetadataAndEditor(XDocument doc, bool stripTitle)
    {
        var root = doc.Root!;
        doc.Declaration = null;
        // Comments go, except "<!--!" legal notices.
        doc.DescendantNodes().OfType<XComment>().Where(c => !c.Value.StartsWith('!')).Remove();
        foreach (var e in doc.Descendants().Where(e => e != root && (Editor(e.Name.NamespaceName)
                     || e.Name == Ns + "metadata"
                     || (stripTitle && (e.Name == Ns + "title" || e.Name == Ns + "desc")))).ToArray()) e.Remove();
        foreach (var e in doc.Descendants())
            foreach (var a in e.Attributes().ToArray())
                if (Editor(a.Name.NamespaceName) || (a.IsNamespaceDeclaration && Editor(a.Value))
                    || (a.Name.LocalName == "enable-background" && a.Name.Namespace == XNamespace.None)
                    || (a.Value.Trim().Length == 0 && a.Name.Namespace == XNamespace.None
                        && (a.Name.LocalName is "style" or "class" || Presentation.Contains(a.Name.LocalName))))
                    a.Remove();
        foreach (var style in doc.Descendants(Ns + "style"))
            foreach (var t in style.Nodes().OfType<XText>())
                t.Value = Minify.Css(t.Value);
    }

    static void OptimizeStructure(
        XDocument doc,
        int decimals,
        bool aggressive,
        bool removeIds,
        bool structural,
        bool scripted,
        bool markers)
    {
        // Content that a <use> shows inherits the <use>'s own properties, so an explicit initial value there matters.
        var shown = doc.Descendants(Ns + "use")
            .Select(u => u.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value)
            .Where(h => h?.StartsWith('#') == true)
            .Select(h => h![1..])
            .ToHashSet();
        bool Shown(XElement e) => e.AncestorsAndSelf().Any(a => Attr(a, "id") is { } id && shown.Contains(id));
        foreach (var e in doc.Descendants().Where(IsSvg).ToArray())
        {
            if (scripted) break;
            foreach (var a in e.Attributes()
                .Where(a => a.Name.Namespace == XNamespace.None && ColorProps.Contains(a.Name.LocalName)).ToArray())
                a.Value = Color(a.Value);
            RemoveDefaults(e, inherited: aggressive && structural && !Shown(e), styles: aggressive && structural);
            if (aggressive && structural) StyleToAttributes(e);
        }
        if (structural)
        {
            if (aggressive)
                foreach (var e in doc.Descendants().Where(IsSvg).ToArray())
                    ShapeToPath(e, decimals, markers);
            for (var changed = true; changed;)
            {
                changed = CollapseGroups(doc, removeIds);
                changed |= RemoveUnused(doc, removeIds);
            }
            // Group attributes moved down can now be initial values with nothing above them.
            foreach (var e in doc.Descendants().Where(IsSvg).ToArray())
                RemoveDefaults(e, inherited: aggressive && !Shown(e), styles: aggressive);
            // Markers take their size and angle from the path's coordinate system and its vertices.
            if (!markers)
            {
                foreach (var e in doc.Descendants(Ns + "path").Where(IsSvg).ToArray())
                    ApplyTransform(e, decimals, Shown(e));
                MergePaths(doc);
            }
        }
        else if (!scripted)
            while (RemoveUnused(doc, removeIds)) { }
    }

    static void RoundNumericAttributes(XDocument doc, int decimals, bool scripted)
    {
        if (scripted) return;
        var root = doc.Root!;
        // A path morph animation or a script may depend on the exact numbers and commands: then they stay as written.
        foreach (var e in doc.Descendants().Where(IsSvg))
        {
            // Filters, masks, patterns, gradients, clips and markers often use fractions of a bounding box.
            var local = e.AncestorsAndSelf().Any(a => Paint.Contains(a.Name.LocalName))
                ? Math.Max(decimals, 3) : decimals;
            foreach (var a in e.Attributes().Where(a => a.Name.Namespace == XNamespace.None).ToArray())
            {
                var name = a.Name.LocalName;
                if (name == "d")
                {
                    if (SvgPath.Parse(a.Value) is { } segs && SvgPath.Write(segs, local) is var d
                        && d.Length <= a.Value.Length) a.Value = d;
                }
                // Scale and rotation entries multiply coordinates, so transforms keep at least 5 decimals.
                else if (name is "transform" or "gradientTransform" or "patternTransform")
                    a.Value = Round(a.Value, Math.Max(local + 2, 5));
                else if (RatioAttributes.Contains(name))
                    a.Value = Round(a.Value, Math.Max(local, 3));
                else if (LengthAttributes.Contains(name) && !(e == root && name is "width" or "height" or "x" or "y"))
                    a.Value = Round(a.Value, local);
            }
        }
    }

    static void CleanupNamespacesAndWhitespace(XDocument doc)
    {
        // Namespace declarations nothing uses any more (xlink after hrefs went, editor prefixes).
        var used = doc.Descendants().Select(e => e.Name.Namespace)
            .Concat(doc.Descendants().Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Name.Namespace))
            .ToHashSet();
        foreach (var a in doc.Descendants().Attributes()
            .Where(a => a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.Xmlns && !used.Contains(a.Value))
            .ToArray()) a.Remove();
        // Whitespace in text/tspan/style is meaningful. Remove only inter-element indentation outside these trees.
        foreach (var t in doc.DescendantNodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)
                     && !t.Ancestors().Any(
                         a => a.Name.LocalName is "text" or "tspan" or "style" or "script" or "title" or "desc"
                             or "foreignObject"
                             || (string?)a.Attribute(XNamespace.Xml + "space") == "preserve"))
                     .ToArray()) t.Remove();
    }

}
