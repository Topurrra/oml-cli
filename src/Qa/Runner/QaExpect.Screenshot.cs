using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Qa.Engines;

namespace OmlCli.Qa.Runner;

// {"expect": {"screenshot": {"name": "login", ...}}}: the page, or one element of it, compared with a stored PNG (after
// e2e's and Playwright's toHaveScreenshot). Options: name the baseline's name (required): <script folder>/<script
// name>-snapshots/<name>-<engine>-<platform>.png target a locator: only that element's box (exactly one match); with
// clip, the clip is relative to the box mask a locator or a list of them: every shown match is painted over in
// maskColor before the compare, in both images maskColor "#rrggbb" or "#rgb" (default #ff00ff) clip {"x", "y", "width",
// "height"} in CSS pixels from the page's top left corner fullPage the whole scrollable page, not the window threshold
// 0 to 1 (default 0.2): how different two pixels may look (pixelmatch's YIQ distance) and still be the same
// maxDiffPixels how many pixels may differ (default 0), maxDiffPixelRatio: the share of the image (the smaller of the
// two counts) One image pixel is one CSS pixel (the engine sets the device scale factor to 1, also in an attached
// browser that runs at 2), and animations are stopped for each capture (a finite one jumps to its end, an endless one
// to its start), as e2e does. It polls like every expect: the page is captured again until it matches the baseline or
// the step's timeout passes. With no baseline (or with --update-snapshots) it waits for two captures in a row that are
// the same and writes that one: the run says so in the step's notes, and the file is for a person to look at and
// commit. With --strict-cache (CI) a missing baseline fails and writes nothing. A failure writes <name>-actual.png and
// <name>-diff.png in the run's folder (--out, else the temp folder) and names them.
static partial class QaExpect
{
    public static QaShotCheck Screenshot(QaSnapshots? snapshots, IQaEngine browser, JsonElement v)
    {
        if (snapshots is null)
            throw new QaUsage(
                "expect screenshot: only a script run by browser run has baselines; use the screenshot step here.");
        if (browser is not CdpEngine cdp)
            throw new QaUsage(
                "expect screenshot: needs the DevTools engine (pixels of the page, element boxes); this run uses UI Automation. Run with --engine cdp.");
        return new QaShotCheck(snapshots, cdp, v);
    }
}

// Where a script's baselines live and what the run was asked to do with them.
sealed class QaSnapshots(string script, string outDir, bool update, bool strict)
{
    public bool Update { get; } = update;
    public bool Strict { get; } = strict;
    public string OutDir { get; } = outDir;
    public string Folder { get; } =
        Path.Combine(Path.GetDirectoryName(script)!, Path.GetFileNameWithoutExtension(script) + "-snapshots");
    public static string Platform => OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "mac" : "linux";
}

sealed class QaShotCheck
{
    readonly QaSnapshots snaps;
    readonly CdpEngine b;
    readonly string name, file, shown, stem, targetText;
    readonly JsonObject? target;
    readonly List<(string Text, JsonObject Spec)> masks = [];
    readonly (byte R, byte G, byte B) maskColor = (255, 0, 255);
    readonly (double X, double Y, double W, double H)? clip;
    readonly bool fullPage;
    readonly double threshold = 0.2;
    readonly int? maxPixels;
    readonly double? maxRatio;

    QaImage? expected, previous, prior, latest;
    bool loaded;
    int captures, latestDiff;
    string? latestSize;
    public bool Passed { get; private set; }
    // What the step's report says about this check (see QaRunner: "snapshots").
    public JsonObject Entry { get; } = new();

    static readonly string[] Known =
        ["name", "target", "mask", "maskColor", "clip", "fullPage", "threshold", "maxDiffPixels", "maxDiffPixelRatio"];
    const string Example = "{\"name\": \"home\", \"mask\": [\"css:.clock\"], \"threshold\": 0.2}";

    public QaShotCheck(QaSnapshots snapshots, CdpEngine browser, JsonElement v)
    {
        snaps = snapshots;
        b = browser;
        if (v.ValueKind != JsonValueKind.Object)
            throw new QaUsage($"expect screenshot: give an object such as {Example}.");
        foreach (var p in v.EnumerateObject())
            if (!Known.Contains(p.Name))
                throw new QaUsage(
                    $"expect screenshot: unknown option {p.Name}. Options: {string.Join(", ", Known)}. For example {Example}.");
        name = v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            && n.GetString()!.Trim().Length > 0 ? n.GetString()!.Trim()
            : throw new QaUsage($"expect screenshot: \"name\" is the baseline's name. For example {Example}.");
        stem = Regex.Replace(
            Regex.Replace(name, @"\.png$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), @"[^\w\-. ]+",
            "_");
        if (stem.Length == 0)
            throw new QaUsage("expect screenshot: \"name\" has no letters or digits for a file name.");
        file = Path.Combine(snaps.Folder, $"{stem}-{b.Mode}-{QaSnapshots.Platform}.png");
        shown = Path.GetFileName(snaps.Folder) + "/" + Path.GetFileName(file);
        if (v.TryGetProperty("target", out var t)) { targetText = Text(t, "target"); target = Spec(targetText); }
        else targetText = "";
        if (v.TryGetProperty("mask", out var m))
            foreach (var one in m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().ToList() : [m])
            {
                var text = Text(one, "mask");
                masks.Add((text, Spec(text)));
            }
        if (v.TryGetProperty("maskColor", out var c))
        {
            var hex = c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            var match = Regex.Match(hex, @"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$");
            if (!match.Success)
                throw new QaUsage("expect screenshot: \"maskColor\" is a colour such as \"#ff00ff\" or \"#f0f\".");
            var digits = match.Groups[1].Value.Length == 3 ? string.Concat(match.Groups[1].Value.Select(d => $"{d}{d}"))
                : match.Groups[1].Value;
            maskColor = (Convert.ToByte(digits[..2], 16), Convert.ToByte(digits[2..4], 16),
                Convert.ToByte(digits[4..], 16));
        }
        if (v.TryGetProperty("clip", out var cl))
        {
            double Num(string key) => cl.ValueKind == JsonValueKind.Object && cl.TryGetProperty(key, out var x)
                && x.ValueKind == JsonValueKind.Number ? x.GetDouble()
                : throw new QaUsage(
                    "expect screenshot: \"clip\" is {\"x\": 0, \"y\": 0, \"width\": 200, \"height\": 100} in CSS pixels.");
            clip = (Num("x"), Num("y"), Num("width"), Num("height"));
            if (clip.Value.W <= 0 || clip.Value.H <= 0)
                throw new QaUsage("expect screenshot: \"clip\" needs a width and a height over 0.");
        }
        if (v.TryGetProperty("fullPage", out var fp))
            fullPage = fp.ValueKind is JsonValueKind.True or JsonValueKind.False ? fp.GetBoolean()
                : throw new QaUsage("expect screenshot: \"fullPage\" is true or false.");
        if (fullPage && target is not null)
            throw new QaUsage(
                "expect screenshot: \"fullPage\" and \"target\" together mean nothing: a target is its own box.");
        if (v.TryGetProperty("threshold", out var th))
            threshold = th.ValueKind == JsonValueKind.Number && th.GetDouble() is >= 0 and <= 1 ? th.GetDouble()
                : throw new QaUsage("expect screenshot: \"threshold\" is a number from 0 to 1.");
        if (v.TryGetProperty("maxDiffPixels", out var mp))
            maxPixels = mp.ValueKind == JsonValueKind.Number && mp.TryGetInt32(out var mpn) && mpn >= 0 ? mpn
                : throw new QaUsage("expect screenshot: \"maxDiffPixels\" is a whole number of pixels, 0 or more.");
        if (v.TryGetProperty("maxDiffPixelRatio", out var mr))
            maxRatio = mr.ValueKind == JsonValueKind.Number && mr.GetDouble() is >= 0 and <= 1 ? mr.GetDouble()
                : throw new QaUsage("expect screenshot: \"maxDiffPixelRatio\" is a number from 0 to 1.");
        Entry["name"] = name;
        Entry["baseline"] = file;
    }

    static string Text(JsonElement t, string what) => t.ValueKind == JsonValueKind.String ? t.GetString()!
        : t.ValueKind == JsonValueKind.Object ? t.GetRawText()
        : throw new QaUsage(
            $"expect screenshot: \"{what}\" is a locator such as \"role:button[name=Save]\" or \"css:.clock\".");

    static JsonObject Spec(string locator)
    {
        var (steps, attr) = QaLocator.Compile(locator);
        return new JsonObject { ["steps"] = steps, ["attr"] = attr };
    }

    string Label => $"screenshot {QaRunner.Quote(name)}";

    // One capture and judgement: null when the check holds (it matched, or it settled and was written), else what is
    // wrong now.
    public async Task<string?> Poll()
    {
        if (Passed) return null; // a capture is dear: once it held, it holds (the other checks of the step are polled
        // on)
        if (!loaded) Load();
        var settles = expected is null || snaps.Update;
        var g = await b.Regions(target, [.. masks.Select(m => m.Spec)]);
        double Num(string key) => g.GetProperty(key).GetDouble();
        double scrollX = Num("scrollX"), scrollY = Num("scrollY");
        // The region the image shows: its corner in viewport pixels and its size in CSS pixels; area: what to ask the
        // browser for.
        double rx, ry, rw, rh;
        (double X, double Y, double W, double H)? area;
        if (target is not null)
        {
            var t = g.GetProperty("target");
            if (t.TryGetProperty("error", out var bad))
                throw new QaFailure($"{Label}: target {targetText}: {bad.GetString()}");
            var found = t.GetProperty("found").GetInt32();
            if (found > 1)
                throw new QaFailure(
                    $"{Label}: target {targetText} matches {found} elements, and a screenshot of an element needs exactly one. Narrow the locator.");
            var boxes = t.GetProperty("boxes");
            if (found == 0) return $"{Label}: no element matches {targetText}";
            if (boxes.GetArrayLength() == 0) return $"{Label}: {targetText} is not visible";
            var box = boxes[0];
            double bx = Math.Floor(box.GetProperty("x").GetDouble()), by = Math.Floor(box.GetProperty("y").GetDouble());
            double bw = Math.Ceiling(box.GetProperty("x").GetDouble() + box.GetProperty("w").GetDouble()) - bx,
                bh = Math.Ceiling(box.GetProperty("y").GetDouble() + box.GetProperty("h").GetDouble()) - by;
            (rx, ry, rw, rh) = clip is { } c ? (bx + c.X, by + c.Y, c.W, c.H) : (bx, by, bw, bh);
            area = (rx + scrollX, ry + scrollY, rw, rh);
        }
        else if (clip is { } cl) { (rx, ry, rw, rh) = (cl.X - scrollX, cl.Y - scrollY, cl.W, cl.H); area = cl; }
        else if (fullPage)
        {
            (rx, ry, rw, rh) = (-scrollX, -scrollY, Num("pageWidth"), Num("pageHeight"));
            area = (0, 0, rw, rh);
        }
        else { (rx, ry, rw, rh) = (0, 0, Num("width"), Num("height")); area = null; }
        if (rw < 1 || rh < 1) return $"{Label}: the area to capture has no size";
        QaImage image;
        try { image = QaPng.Decode(await b.CapturePng(area, freeze: true)); }
        catch (InvalidDataException e)
        {
            throw new QaFailure($"{Label}: the browser's screenshot could not be read: {e.Message}.");
        }
        if (masks.Count > 0)
        {
            var scale = image.Width / rw;
            var painted = new List<(double, double, double, double)>();
            var all = g.GetProperty("masks");
            for (var i = 0; i < masks.Count; i++)
            {
                var m = all[i];
                if (m.TryGetProperty("error", out var bad))
                    throw new QaFailure($"{Label}: mask {masks[i].Text}: {bad.GetString()}");
                foreach (var box in m.GetProperty("boxes").EnumerateArray())
                    painted.Add(
                        ((box.GetProperty("x").GetDouble() - rx) * scale,
                            (box.GetProperty("y").GetDouble() - ry) * scale, box.GetProperty("w").GetDouble() * scale,
                            box.GetProperty("h").GetDouble() * scale));
            }
            image = QaPng.Fill(image, painted, maskColor);
        }
        captures++;
        latest = image;
        if (expected is not null)
        {
            if (expected.Width == image.Width && expected.Height == image.Height)
            {
                latestSize = null;
                latestDiff = QaPixelMatch.Count(expected, image, threshold);
                if (latestDiff <= Allowed(image))
                {
                    Passed = true;
                    Entry["status"] = "matched";
                    return null;
                }
            }
            else
            {
                latestSize =
                    $"a {image.Width}x{image.Height} capture where {shown} is {expected.Width}x{expected.Height}";
                latestDiff = -1;
            }
            if (!settles) return Mismatch();
        }
        if (previous is not null && previous.Width == image.Width && previous.Height == image.Height
            && QaPixelMatch.Count(previous, image, threshold) <= Allowed(image))
        {
            Write(image);
            Passed = true;
            return null;
        }
        prior = previous;
        previous = image;
        return captures < 2
            ? $"{Label}: took 1 capture and needs two the same before it can {(expected is null ? "write the baseline" : "update it")}"
            : $"{Label}: the screen never held still: no two of {captures} captures in a row were the same";
    }

    // The baseline is read once, at the first poll. One that is not a readable PNG fails the check (--update-snapshots
    // replaces it).
    void Load()
    {
        loaded = true;
        if (File.Exists(file))
        {
            try { expected = QaPng.Decode(File.ReadAllBytes(file)); }
            catch (InvalidDataException e)
            {
                if (!snaps.Update)
                    throw new QaFailure(
                        $"{Label}: the baseline {shown} cannot be read: {e.Message}. Delete it, or run with --update-snapshots.");
            }
        }
        else if (!snaps.Update && snaps.Strict)
            throw new QaFailure(
                $"{Label}: no baseline at {shown}, and --strict-cache writes none. Run once without --strict-cache (it writes the baseline after two identical captures), look at it, and commit it.");
    }

    int Allowed(QaImage image)
    {
        var byRatio = maxRatio is { } r ? (int)Math.Floor(image.Width * image.Height * r) : (int?)null;
        return maxPixels is { } p ? Math.Min(p, byRatio ?? int.MaxValue) : byRatio ?? 0;
    }

    string Mismatch() => latestSize is { } size ? $"{Label}: {size}"
        : $"{Label}: {latestDiff} pixels ({Math.Round(100.0 * latestDiff / (latest!.Width * latest.Height), 3)}% of the image) differ from {shown}";

    void Write(QaImage image)
    {
        Directory.CreateDirectory(snaps.Folder);
        var temp = file + ".tmp";
        File.WriteAllBytes(temp, QaPng.Encode(image));
        File.Move(temp, file, overwrite: true);
        var updated = expected is not null;
        Entry["status"] = updated ? "updated" : "written";
        Note =
            $"{Label}: {(updated ? "updated" : "no baseline; wrote")} {shown} after two identical captures. Look at it and commit it.";
    }

    // Said in the step's notes when the check wrote a baseline.
    public string? Note { get; private set; }

    // After a failure: the files that show what was seen (the last capture, and where it differs), and the text that
    // names them. They are written next to the run's other files, never over a baseline.
    public async Task<string> Report()
    {
        Entry["status"] = "failed";
        if (latest is null) return "";
        var lines = new List<string>();
        Directory.CreateDirectory(snaps.OutDir);
        var actual = Path.Combine(snaps.OutDir, stem + "-actual.png");
        await File.WriteAllBytesAsync(actual, QaPng.Encode(latest));
        Entry["actual"] = actual;
        lines.Add($"actual: {actual}");
        // Against the baseline; with none (or an update, which waits for a screen that holds still), against the
        // capture before.
        var against = expected is null || snaps.Update ? prior : expected;
        if (against is not null && against.Width == latest.Width && against.Height == latest.Height)
        {
            var diff = Path.Combine(snaps.OutDir, stem + "-diff.png");
            await File.WriteAllBytesAsync(diff, QaPng.Encode(QaPixelMatch.Diff(against, latest, threshold)));
            Entry["diff"] = diff;
            lines.Add($"diff: {diff}");
        }
        if (expected is not null)
            lines.Add($"baseline: {file}; run with --update-snapshots to keep this run's capture");
        return "\n" + string.Join("\n", lines);
    }
}
