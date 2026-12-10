namespace OmlDoc.Formats.Pdf;

internal sealed partial class PdfContentInterpreter
{
    private void ApplyStrikeLines()
    {
        // A strike line lies on text: most of its length is covered by runs it crosses at strike height.
        // Chart grid lines and table rules that merely pass through a short label are not strikes.
        _strikes.RemoveAll(s =>
        {
            double len = s.X1 - s.X0;
            double covered = 0;
            foreach (var r in _output.Runs)
            {
                if (r.Dir != 0 || s.Y < r.Y || s.Y > r.Y + r.FontSize * 0.75) continue;
                double ov = Math.Min(s.X1, r.EndX) - Math.Max(s.X0, r.X);
                if (ov > 0) covered += ov;
            }
            return covered < len * 0.8;
        });
        if (_strikes.Count == 0) return;

        var updated = new List<PdfTextRun>(_output.Runs.Count + 8);
        for (int i = 0; i < _output.Runs.Count; i++)
        {
            var r = _output.Runs[i];
            if (r.Struck || string.IsNullOrWhiteSpace(r.Text))
            {
                updated.Add(r);
                continue;
            }

            double loY = r.Y;
            double hiY = r.Y + r.FontSize * 0.75;

            if (r.CharXs is { } cxs && cxs.Length == r.Text.Length + 1)
            {
                bool[] mask = new bool[r.Text.Length];
                bool any = false;
                for (int ci = 0; ci < r.Text.Length; ci++)
                {
                    double c0 = cxs[ci];
                    double c1 = cxs[ci + 1];
                    double mid = (c0 + c1) * 0.5;
                    foreach (var s in _strikes)
                    {
                        if (s.Y >= loY && s.Y <= hiY && mid >= s.X0 - 0.1 && mid <= s.X1 + 0.1)
                        {
                            mask[ci] = true;
                            any = true;
                            break;
                        }
                    }
                }

                if (!any)
                {
                    updated.Add(r);
                    continue;
                }

                // Keep surrogate pairs inseparable
                for (int ci = 0; ci + 1 < r.Text.Length; ci++)
                {
                    if (char.IsHighSurrogate(r.Text[ci]))
                    {
                        bool combinedFlag = mask[ci] || mask[ci + 1];
                        mask[ci] = combinedFlag;
                        mask[ci + 1] = combinedFlag;
                        ci++;
                    }
                }

                int start = 0;
                while (start < r.Text.Length)
                {
                    bool st = mask[start];
                    int end = start + 1;
                    while (end < r.Text.Length && mask[end] == st) end++;
                    var subXs = cxs[start..(end + 1)];
                    updated.Add(r with
                    {
                        X = subXs[0],
                        EndX = subXs[^1],
                        Struck = st,
                        Text = r.Text[start..end],
                        CharXs = subXs,
                    });
                    start = end;
                }
                continue;
            }

            bool hit = false;
            foreach (var s in _strikes)
            {
                if (s.Y >= loY && s.Y <= hiY)
                {
                    double overlap = Math.Min(s.X1, r.EndX) - Math.Max(s.X0, r.X);
                    double minNeed = Math.Min((r.EndX - r.X) * 0.4, 2.0);
                    if (overlap > Math.Max(0.25, minNeed))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            updated.Add(hit ? r with { Struck = true } : r);
        }

        _output.Runs.Clear();
        _output.Runs.AddRange(updated);
    }
}
