using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using OmlCli.Core.Inspection;
using SkiaSharp;
using Svg.Skia;
namespace OmlCli.Core.Visuals;

// Transforms, shape boxes and merging of paths for SvgOptimizer.
static partial class SvgOptimizer
{
    static double[]? Matrix(string transform)
    {
        double[] m = [1, 0, 0, 1, 0, 0];
        var rest = transform.Trim();
        foreach (Match f in Regex.Matches(
            transform, @"(matrix|translate|scale|rotate|skewX|skewY)\s*\(([^)]*)\)\s*,?\s*"))
        {
            var v =
                Number.Matches(f.Groups[2].Value)
                    .Select(x => double.Parse(x.Value, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            double[] t;
            switch (f.Groups[1].Value)
            {
                case "matrix" when v.Length == 6: t = v; break;
                case "translate" when v.Length is 1 or 2: t = [1, 0, 0, 1, v[0], v.Length == 2 ? v[1] : 0]; break;
                case "scale" when v.Length is 1 or 2: t = [v[0], 0, 0, v.Length == 2 ? v[1] : v[0], 0, 0]; break;
                case "rotate" when v.Length is 1 or 3:
                    var r = v[0] * Math.PI / 180; double c = Math.Cos(r), s = Math.Sin(r);
                    t = [c, s, -s, c, 0, 0];
                    if (v.Length == 3) t = Multiply(Multiply([1, 0, 0, 1, v[1], v[2]], t), [1, 0, 0, 1, -v[1], -v[2]]);
                    break;
                case "skewX" when v.Length == 1: t = [1, 0, Math.Tan(v[0] * Math.PI / 180), 1, 0, 0]; break;
                case "skewY" when v.Length == 1: t = [1, Math.Tan(v[0] * Math.PI / 180), 0, 1, 0, 0]; break;
                default: return null;
            }
            m = Multiply(m, t);
            rest = rest.Replace(f.Value.Trim(), "");
        }
        return rest.Trim(' ', ',').Length == 0 && m.All(double.IsFinite) ? m : null;
    }
    static double[] Multiply(double[] a, double[] b) =>
        [a[0] * b[0] + a[2] * b[1], a[1] * b[0] + a[3] * b[1], a[0] * b[2] + a[2] * b[3], a[1] * b[2] + a[3] * b[3],
         a[0] * b[4] + a[2] * b[5] + a[4], a[1] * b[4] + a[3] * b[5] + a[5]];

    static bool HasOrigin(XElement e) =>
        e.Attribute("transform-origin") is not null || e.Attribute("transform-box") is not null
        || Attr(e, "style")?.Contains("transform-", StringComparison.OrdinalIgnoreCase) == true;

    static bool Stroked(XElement e) =>
        e.AncestorsAndSelf().Select(a => Prop(a, "stroke")).FirstOrDefault(s => s is not null) is { } s
        && s.Trim() != "none";

    // Moves a transform into the path data when nothing depends on the coordinate system: no paint servers, clips,
    // masks, filters or markers; a stroke only allows a translation, and arcs only a translation or uniform scale.
    // A <use> may give shown content its own stroke, so a shown path also takes a translation only. transform-origin
    // and transform-box change what the transform means, so such a path keeps it.
    static void ApplyTransform(XElement e, int decimals, bool shown)
    {
        if (Attr(e, "transform") is not { } transform || Attr(e, "d") is not { } d || e.Attribute("style") is not null
            || HasOrigin(e)) return;
        if (e.Attributes()
            .Any(
                a =>
                    a.Value.Contains("url(") || a.Name.LocalName is "clip-path" or "mask" or "filter"
                    || a.Name.LocalName.StartsWith("marker", StringComparison.Ordinal))) return;
        if (e.Ancestors()
            .Any(a => Prop(a, "fill")?.Contains("url(") == true || Prop(a, "stroke")?.Contains("url(") == true)) return;
        if (Matrix(transform) is not { } m || SvgPath.Parse(d) is not { } segs) return;
        var translateOnly = m[0] == 1 && m[1] == 0 && m[2] == 0 && m[3] == 1;
        var uniform = m[1] == 0 && m[2] == 0 && m[0] == m[3] && m[0] > 0;
        if ((Stroked(e) || shown) && !translateOnly) return;
        if (segs.Any(s => s.Kind == 'A') && !uniform) return;
        (double, double) P(double x, double y) => (m[0] * x + m[2] * y + m[4], m[1] * x + m[3] * y + m[5]);
        var moved = segs.Select(s =>
        {
            if (s.Kind == 'A')
            {
                var (x, y) = P(s.P[5], s.P[6]);
                return new SvgPath.Seg('A', [s.P[0] * m[0], s.P[1] * m[0], s.P[2], s.P[3], s.P[4], x, y]);
            }
            var p = new double[s.P.Length];
            for (var i = 0; i < p.Length; i += 2) (p[i], p[i + 1]) = P(s.P[i], s.P[i + 1]);
            return new SvgPath.Seg(s.Kind, p);
        }).ToList();
        var newD = SvgPath.Write(moved, decimals);
        if (newD.Length < SvgPath.Write(segs, decimals).Length + transform.Length + 12)
        {
            e.SetAttributeValue("d", newD);
            e.Attribute("transform")!.Remove();
        }
    }

    static (double X0, double Y0, double X1, double Y1) Box(List<SvgPath.Seg> segs)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, cx = 0, cy = 0;
        foreach (var s in segs)
        {
            if (s.Kind == 'A')
            {
                // Radii too small to reach the end point are scaled up by the renderer, so the chord bounds them too.
                var r =
                    Math.Max(
                        Math.Max(s.P[0], s.P[1]),
                        Math.Sqrt((s.P[5] - cx) * (s.P[5] - cx) + (s.P[6] - cy) * (s.P[6] - cy)));
                x0 = Math.Min(x0, Math.Min(cx, s.P[5]) - 2 * r); x1 = Math.Max(x1, Math.Max(cx, s.P[5]) + 2 * r);
                y0 = Math.Min(y0, Math.Min(cy, s.P[6]) - 2 * r); y1 = Math.Max(y1, Math.Max(cy, s.P[6]) + 2 * r);
                (cx, cy) = (s.X, s.Y);
                continue;
            }
            (cx, cy) = (s.X, s.Y);
            for (var i = 0; i < s.P.Length; i += 2)
            {
                x0 = Math.Min(x0, s.P[i]);
                x1 = Math.Max(x1, s.P[i]);
                y0 = Math.Min(y0, s.P[i + 1]);
                y1 = Math.Max(y1, s.P[i + 1]);
            }
        }
        return (x0, y0, x1, y1);
    }

    // Neighbouring paths with the same attributes become one path when their boxes do not touch, so neither the fill
    // rule nor transparency can see the difference. Stroked paths stay apart.
    static void MergePaths(XDocument doc)
    {
        foreach (var parent in doc.Descendants().Where(IsSvg).ToArray())
        {
            XElement? current = null;
            List<SvgPath.Seg>? merged = null;
            var boxes = new List<(double, double, double, double)>();
            foreach (var node in parent.Nodes().ToArray())
            {
                if (node is XText t && string.IsNullOrWhiteSpace(t.Value)) continue;
                if (node is not XElement e || e.Name != Ns + "path" || e.Attribute("id") is not null || Stroked(e)
                    || e.Attributes().Any(a => a.Value.Contains("url(")) || e.HasElements
                        || SvgPath.Parse(Attr(e, "d") ?? "") is not { Count: > 0 } segs)
                { current = null; continue; }
                var box = Box(segs);
                if (current is not null && Same(current, e)
                    && boxes.All(b => box.X0 > b.Item3 || box.X1 < b.Item1 || box.Y0 > b.Item4 || box.Y1 < b.Item2))
                {
                    merged!.AddRange(segs); boxes.Add(box);
                    current.SetAttributeValue("d", SvgPath.Write(merged, 12));
                    e.Remove();
                    continue;
                }
                current = e; merged = segs; boxes = [box];
            }
        }
        static bool Same(XElement a, XElement b)
        {
            var aa =
                a.Attributes().Where(x => x.Name.LocalName != "d").Select(x => (x.Name, x.Value))
                    .OrderBy(x => x.Name.ToString(), StringComparer.Ordinal).ToList();
            var bb =
                b.Attributes().Where(x => x.Name.LocalName != "d").Select(x => (x.Name, x.Value))
                    .OrderBy(x => x.Name.ToString(), StringComparer.Ordinal).ToList();
            return aa.SequenceEqual(bb);
        }
    }
}
