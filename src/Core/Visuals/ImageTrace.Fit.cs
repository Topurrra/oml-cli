namespace OmlCli.Core.Visuals;

static partial class ImageTrace
{
    // Splits a closed outline at its corners and fits each part; appends M ... Z.
    static void Fit(List<(double X, double Y)> raw, double tolerance, int smoothing, List<SvgPath.Seg> segs)
    {
        var outline = new Outline(raw);
        if (outline.Count < 3) return;
        outline.FindCorners();
        outline.SharpenCorners();
        outline.SmoothPoints(smoothing);
        outline.Emit(tolerance, segs);
    }

    // One closed outline: where its corners are, and the lines and curves between them.
    sealed class Outline
    {
        readonly List<(double X, double Y)> p;
        readonly int n;
        readonly double[] arc;
        readonly double total, reach;
        readonly List<int> corners = [];

        public Outline(List<(double X, double Y)> raw)
        {
            p = new List<(double X, double Y)>(raw.Count);
            foreach (var q in raw) if (p.Count == 0 || Math.Abs(q.X - p[^1].X) + Math.Abs(q.Y - p[^1].Y) > 1e-6)
                p.Add(q);
            while (p.Count > 1 && Math.Abs(p[0].X - p[^1].X) + Math.Abs(p[0].Y - p[^1].Y) <= 1e-6)
                p.RemoveAt(p.Count - 1);
            n = p.Count;
            arc = new double[n + 1];
            if (n < 3) return;
            for (var i = 1; i <= n; i++) arc[i] = arc[i - 1] + Len(p[i % n], p[i - 1]);
            total = arc[n];
            reach = Math.Clamp(total / 8, 0.75, 2.0);
        }

        public int Count => n;

        // The point `distance` along the outline from point i, going `step` (+1 or -1) points at a time.
        int Walk(int i, double distance, int step)
        {
            double gone = 0; var j = i;
            for (var guard = 0; guard < n && gone < distance; guard++)
            {
                var k = (j + step + n) % n;
                gone += Len(p[k], p[j]);
                j = k;
            }
            return j;
        }

        public void FindCorners()
        {
            var turn = new double[n];
            for (var i = 0; i < n; i++)
            {
                var (b, a) = (p[Walk(i, reach, -1)], p[Walk(i, reach, 1)]);
                double ux = p[i].X - b.X, uy = p[i].Y - b.Y, vx = a.X - p[i].X, vy = a.Y - p[i].Y;
                var lu = Math.Sqrt(ux * ux + uy * uy); var lv = Math.Sqrt(vx * vx + vy * vy);
                turn[i] =
                    lu == 0 || lv == 0 ? 0
                    : Math.Acos(Math.Clamp((ux * vx + uy * vy) / (lu * lv), -1, 1)) * 180 / Math.PI;
            }
            for (var i = 0; i < n; i++)
            {
                if (turn[i] < CornerDegrees) continue;
                // Keep only the strongest point of each bend (ties go to the first), looking 1 pixel each way: the two
                // corners of a narrow line end are about 2 pixels apart and must both stay.
                var strongest = true;
                var suppress = Math.Min(reach, 1.0);
                for (int j = Walk(i, suppress, -1); j != i && strongest; j = (j + 1) % n) strongest = turn[j] < turn[i];
                for (int j = (i + 1) % n, end = Walk(i, suppress, 1); strongest && end != i; j = (j + 1) % n)
                {
                    strongest = turn[j] <= turn[i];
                    if (j == end) break;
                }
                if (strongest) corners.Add(i);
            }
        }

        // Arc length forward from corner a to corner b (the whole outline when they are the same). The windows around a
        // corner stop halfway to the next corner, so two corners close together (a small step) do not bend each other.
        double Gap(int a, int b) { var g = (arc[b] - arc[a] + total) % total; return g <= 0 ? total : g; }
        double Before(int c) => Gap(corners[(c - 1 + corners.Count) % corners.Count], corners[c]) / 2;
        double After(int c) => Gap(corners[c], corners[(c + 1) % corners.Count]) / 2;

        // Marching squares cuts a sharp corner by up to half a pixel. Put the corner back where the two edges meet.
        public void SharpenCorners()
        {
            for (var c = 0; c < corners.Count; c++)
            {
                var i = corners[c];
                double back = Math.Min(Math.Min(4, reach * 2), Before(c)), ahead =
                    Math.Min(Math.Min(4, reach * 2), After(c));
                var (b1, b2, f1, f2) =
                    (
                        p[Walk(i, Math.Min(1, back / 2), -1)],
                        p[Walk(i, back, -1)],
                        p[Walk(i, Math.Min(1, ahead / 2), 1)],
                        p[Walk(i, ahead, 1)]);
                double ax = b1.X - b2.X, ay = b1.Y - b2.Y, bx = f1.X - f2.X, by = f1.Y - f2.Y;
                var cross = ax * by - ay * bx;
                var la = Math.Sqrt(ax * ax + ay * ay);
                var lb = Math.Sqrt(bx * bx + by * by);
                if (la == 0 || lb == 0 || Math.Abs(cross) < 0.3 * la * lb) continue;
                var t = ((f2.X - b2.X) * by - (f2.Y - b2.Y) * bx) / cross;
                (double X, double Y) meet = (b2.X + ax * t, b2.Y + ay * t);
                if (Len(meet, p[i]) <= 1.5) p[i] = meet;
            }
        }

        // Light smoothing (weights 1 2 3 2 1, wider for hard edges) removes the small wave that interpolated
        // anti-aliasing leaves in the outline. It never reaches across a corner, and corners stay where they are.
        public void SmoothPoints(int smoothing)
        {
            var unsmoothed = p.ToArray();
            if (corners.Count == 0)
                for (var i = 0; i < n; i++)
                {
                    double x = 0, y = 0;
                    for (var o = -smoothing; o <= smoothing; o++)
                    {
                        var wgt = smoothing + 1 - Math.Abs(o);
                        x += unsmoothed[(i + o + n) % n].X * wgt;
                        y += unsmoothed[(i + o + n) % n].Y * wgt;
                    }
                    p[i] = (x / ((smoothing + 1) * (smoothing + 1)), y / ((smoothing + 1) * (smoothing + 1)));
                }
            else
                for (var c = 0; c < corners.Count; c++)
                {
                    int from = corners[c], length = (corners[(c + 1) % corners.Count] - from + n - 1) % n + 1;
                    for (var d = 1; d < length; d++)
                    {
                        var half = Math.Min(smoothing, Math.Min(d, length - d));
                        double x = 0, y = 0, sum = 0;
                        for (var o = -half; o <= half; o++)
                        {
                            var wgt = half + 1 - Math.Abs(o);
                            var q = unsmoothed[(from + d + o) % n];
                            x += q.X * wgt;
                            y += q.Y * wgt;
                            sum += wgt;
                        }
                        p[(from + d) % n] = (x / sum, y / sum);
                    }
                }
        }

        IEnumerable<(double X, double Y)> Window(int from, int to)
        {
            for (var j = from; ; j = (j + 1) % n)
            {
                yield return p[j];
                if (j == to) yield break;
            }
        }

        // Tangents come from a least-squares line through about 3 pixels of outline, which averages out the
        // sub-pixel noise of single points.
        double TangentWindow => Math.Max(reach, Math.Min(3, total / 8));

        // Unit direction from corner p[i] along the outline `step` (+1 or -1). It skips the first pixel: at the end of
        // a thin line the corner is the tip, and the outline turns around the line end there before it runs along a
        // side.
        (double X, double Y) Tangent(int i, int step, double limit)
        {
            int start = Walk(i, Math.Min(1, limit / 2), step), end = Walk(i, Math.Min(TangentWindow + 1, limit), step);
            return Direction(
                step > 0 ? Window(start, end) : Window(end, start), (p[end].X - p[i].X, p[end].Y - p[i].Y));
        }

        (double X, double Y) Centre(int i)
        {
            int back = Walk(i, TangentWindow, -1), ahead = Walk(i, TangentWindow, 1);
            return Direction(Window(back, ahead), (p[ahead].X - p[back].X, p[ahead].Y - p[back].Y));
        }

        public void Emit(double tolerance, List<SvgPath.Seg> segs)
        {
            var starts = corners.Count > 0 ? corners : [0];
            segs.Add(new('M', [p[starts[0]].X, p[starts[0]].Y]));
            for (var c = 0; c < starts.Count; c++)
            {
                int from = starts[c], to = starts[(c + 1) % starts.Count];
                var run = new List<(double X, double Y)>();
                for (var i = from; ; i = (i + 1) % n) { run.Add(p[i]); if (run.Count > 1 && i == to) break; }
                (double, double) t1, t2;
                if (corners.Count > 0)
                {
                    t1 = Tangent(from, 1, After(c));
                    t2 = Tangent(to, -1, Before((c + 1) % starts.Count));
                }
                else { var t = Centre(from); t1 = t; t2 = (-t.X, -t.Y); }
                var before = segs.Count;
                FitCubic(run, 0, run.Count - 1, t1, t2, tolerance, segs, 0);
                for (var j = before + 1; j < segs.Count; j++) Smooth(segs, j - 1, j);
                if (corners.Count == 0 && segs.Count - before > 1) Smooth(segs, segs.Count - 1, before);
            }
            segs.Add(new('Z', [p[starts[0]].X, p[starts[0]].Y]));
        }
    }

    // At a join inside a smooth run, a curve's handle follows the line next to it, so the outline has no kink there.
    static void Smooth(List<SvgPath.Seg> segs, int i, int j)
    {
        SvgPath.Seg a = segs[i], b = segs[j];
        var start = i == 0 ? null : segs[i - 1];
        (double X, double Y) from = start is null ? (double.NaN, double.NaN) : (start.X, start.Y);
        if (a.Kind == 'L' && b.Kind == 'C' && start is not null)
        {
            double dx = a.X - from.X, dy = a.Y - from.Y, l = Math.Sqrt(dx * dx + dy * dy), h =
                Math.Sqrt(Sq(b.P[0] - a.X) + Sq(b.P[1] - a.Y));
            if (l > 0) { b.P[0] = a.X + dx / l * h; b.P[1] = a.Y + dy / l * h; }
        }
        else if (a.Kind == 'C' && b.Kind == 'L')
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy), h =
                Math.Sqrt(Sq(a.P[2] - a.X) + Sq(a.P[3] - a.Y));
            if (l > 0) { a.P[2] = a.X - dx / l * h; a.P[3] = a.Y - dy / l * h; }
        }
        static double Sq(double v) => v * v;
    }

    // Principal direction of the points (a least-squares line that also works for vertical runs), signed like
    // `towards`.
    static (double X, double Y) Direction(IEnumerable<(double X, double Y)> points, (double X, double Y) towards)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0; var count = 0;
        foreach (var (x, y) in points) { sx += x; sy += y; sxx += x * x; sxy += x * y; syy += y * y; count++; }
        var tl = Math.Sqrt(towards.X * towards.X + towards.Y * towards.Y);
        if (count < 3) return tl == 0 ? (0, 0) : (towards.X / tl, towards.Y / tl);
        double mx = sx / count, my = sy / count, cxx = sxx / count - mx * mx, cxy = sxy / count - mx * my, cyy =
            syy / count - my * my;
        var angle = 0.5 * Math.Atan2(2 * cxy, cxx - cyy);
        (double X, double Y) d = (Math.Cos(angle), Math.Sin(angle));
        return d.X * towards.X + d.Y * towards.Y < 0 ? (-d.X, -d.Y) : d;
    }

    static double Len((double X, double Y) a, (double X, double Y) b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // Least-squares cubic through points first..last with the given end tangents; splits at the worst point until every
    // point is within the tolerance. Straight runs become lines. (After Schneider's curve-fitting method, our own
    // code.)
    static void FitCubic(
        List<(double X, double Y)> q,
        int first,
        int last,
        (double X, double Y) t1,
        (double X, double Y) t2,
        double tolerance,
        List<SvgPath.Seg> segs, int depth)
    {
        var a = q[first]; var b = q[last];
        // A line only where the run is straight and both end tangents run along it; otherwise a gentle curve would meet
        // its neighbours at a visible kink.
        if (last - first < 2
            || (Straight(q, first, last, Math.Min(tolerance, 0.08)) && Along(t1, a, b) && Along((-t2.X, -t2.Y), a, b)))
        {
            segs.Add(new('L', [b.X, b.Y]));
            return;
        }
        var u = Parameterize(q, first, last);
        var bez = Generate(q, first, last, u, t1, t2);
        var (error, split) = MaxError(q, first, last, bez, u);
        var limit = tolerance * tolerance;
        if (error > limit && error < limit * 16)
            for (var i = 0; i < 6 && error > limit; i++)
            {
                u = Reparameterize(q, first, last, u, bez);
                bez = Generate(q, first, last, u, t1, t2);
                (error, split) = MaxError(q, first, last, bez, u);
            }
        if (error <= limit || depth > 40)
        {
            segs.Add(new('C', [bez[1].X, bez[1].Y, bez[2].X, bez[2].Y, bez[3].X, bez[3].Y]));
            return;
        }
        split = Math.Clamp(split, first + 1, last - 1);
        // The tangent at the split comes from about 3 pixels of outline on each side, so joins stay smooth.
        int lo = split, hi = split;
        for (double gone = 0; lo > first && gone < 3; lo--) gone += Len(q[lo], q[lo - 1]);
        for (double gone = 0; hi < last && gone < 3; hi++) gone += Len(q[hi], q[hi + 1]);
        var centre = Direction(q.Skip(lo).Take(hi - lo + 1), (q[hi].X - q[lo].X, q[hi].Y - q[lo].Y));
        FitCubic(q, first, split, t1, (-centre.Item1, -centre.Item2), tolerance, segs, depth + 1);
        FitCubic(q, split, last, centre, t2, tolerance, segs, depth + 1);
    }

    static bool Along((double X, double Y) t, (double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy);
        return l > 0 && (t.X * dx + t.Y * dy) / l > Math.Cos(1.5 * Math.PI / 180);
    }

    static bool Straight(List<(double X, double Y)> q, int first, int last, double tolerance)
    {
        var a = q[first]; var b = q[last];
        double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy);
        if (l == 0) return false;
        for (var i = first + 1; i < last; i++)
        {
            var d = Math.Abs((q[i].X - a.X) * dy - (q[i].Y - a.Y) * dx) / l;
            var along = ((q[i].X - a.X) * dx + (q[i].Y - a.Y) * dy) / (l * l);
            if (d > tolerance || along < -0.01 || along > 1.01) return false;
        }
        return true;
    }

    static double[] Parameterize(List<(double X, double Y)> q, int first, int last)
    {
        var u = new double[last - first + 1];
        for (var i = first + 1; i <= last; i++) u[i - first] = u[i - first - 1] + Len(q[i], q[i - 1]);
        for (var i = 1; i < u.Length; i++) u[i] /= u[^1];
        return u;
    }

    static (double X, double Y) Bez((double X, double Y)[] c, double t)
    {
        double s = 1 - t, b0 = s * s * s, b1 = 3 * s * s * t, b2 = 3 * s * t * t, b3 = t * t * t;
        return (
            b0 * c[0].X + b1 * c[1].X + b2 * c[2].X + b3 * c[3].X,
            b0 * c[0].Y + b1 * c[1].Y + b2 * c[2].Y + b3 * c[3].Y);
    }

    static (double X, double Y)[] Generate(
        List<(double X, double Y)> q, int first, int last, double[] u, (double X, double Y) t1, (double X, double Y) t2)
    {
        double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
        var a = q[first]; var b = q[last];
        for (var i = 0; i < u.Length; i++)
        {
            double t = u[i], s = 1 - t, b0 = s * s * s, b1 = 3 * s * s * t, b2 = 3 * s * t * t, b3 = t * t * t;
            (double X, double Y) A1 = (t1.X * b1, t1.Y * b1), A2 = (t2.X * b2, t2.Y * b2);
            c00 += A1.X * A1.X + A1.Y * A1.Y; c01 += A1.X * A2.X + A1.Y * A2.Y; c11 += A2.X * A2.X + A2.Y * A2.Y;
            double tx = q[first + i].X - (a.X * (b0 + b1) + b.X * (b2 + b3)), ty =
                q[first + i].Y - (a.Y * (b0 + b1) + b.Y * (b2 + b3));
            x0 += A1.X * tx + A1.Y * ty; x1 += A2.X * tx + A2.Y * ty;
        }
        var det = c00 * c11 - c01 * c01;
        double alpha1 = det == 0 ? 0 : (x0 * c11 - x1 * c01) / det, alpha2 = det == 0 ? 0 : (c00 * x1 - c01 * x0) / det;
        var chord = Len(a, b);
        // Degenerate or wild solutions fall back to the usual third-of-the-chord handles.
        if (alpha1 < chord * 1e-3 || alpha2 < chord * 1e-3 || alpha1 > chord * 2 || alpha2 > chord * 2)
            alpha1 = alpha2 = chord / 3;
        return [a, (a.X + t1.X * alpha1, a.Y + t1.Y * alpha1), (b.X + t2.X * alpha2, b.Y + t2.Y * alpha2), b];
    }

    static (double error, int split) MaxError(
        List<(double X, double Y)> q, int first, int last, (double X, double Y)[] bez, double[] u)
    {
        double max = 0; var split = (first + last) / 2;
        for (var i = first + 1; i < last; i++)
        {
            var p = Bez(bez, u[i - first]);
            var d = (p.X - q[i].X) * (p.X - q[i].X) + (p.Y - q[i].Y) * (p.Y - q[i].Y);
            if (d > max) { max = d; split = i; }
        }
        return (max, split);
    }

    static double[] Reparameterize(
        List<(double X, double Y)> q, int first, int last, double[] u, (double X, double Y)[] c)
    {
        var result = new double[u.Length];
        for (var i = 0; i < u.Length; i++)
        {
            double t = u[i], s = 1 - t;
            var p = Bez(c, t);
            (double X, double Y) d1 =
                (3 * (s * s * (c[1].X - c[0].X) + 2 * s * t * (c[2].X - c[1].X) + t * t * (c[3].X - c[2].X)),
                                       3
                                           * (s * s * (c[1].Y - c[0].Y) + 2 * s * t * (c[2].Y - c[1].Y) + t * t
                                           * (c[3].Y - c[2].Y)));
            (double X, double Y) d2 = (6 * (s * (c[2].X - 2 * c[1].X + c[0].X) + t * (c[3].X - 2 * c[2].X + c[1].X)),
                                       6 * (s * (c[2].Y - 2 * c[1].Y + c[0].Y) + t * (c[3].Y - 2 * c[2].Y + c[1].Y)));
            double dx = p.X - q[first + i].X, dy = p.Y - q[first + i].Y;
            var num = dx * d1.X + dy * d1.Y; var den = d1.X * d1.X + d1.Y * d1.Y + dx * d2.X + dy * d2.Y;
            result[i] = den == 0 ? t : Math.Clamp(t - num / den, 0, 1);
        }
        return result;
    }
}
