using System.Text.Json.Nodes;

namespace OmlCli.Core.Checks;

// Layout of the module view, the same algorithm as the layout() function in architecture-template.html, so the page
// and the JSON agree on `layout.crossings` and `layout.ranks`. Keep both in step: tests/architecture-page-check.ps1
// compares the numbers on parity cases and on shuffled input.
//
// Layers are columns (End-user 0, Core 1, Foundation 2, Platform 3; an unknown layer is Foundation) and applications
// are lanes. A cell is one lane in one column; the Platform column is one cell beside all lanes. Modules start in a
// cell in name order. Each pass sorts every cell by the barycenter of its neighbours outside the cell (the mean of
// their row numbers), columns left to right on even passes and right to left on odd passes; ties go by name, then by
// node number, never by input order. The pass with the fewest crossings wins.
//
// Rows: a module's row is the top row of its lane plus its place in the cell. A lane is as tall as its fullest cell,
// and one empty row separates two lanes. The Platform cell starts at row 0. `ranks` is the number of module rows the
// drawing needs: the larger of the lane rows added up and the number of Platform modules.
//
// Crossings: take every pair of linked modules once (a link both ways counts once) in two different columns. Two such
// links cross when they join the same two columns and their ends are in strictly opposite row order on both sides.
// Links inside one column, and links between different pairs of columns, never count as crossing.
static class ArchitectureLayout
{
    internal const int Passes = 8, PlatformColumn = 3;
    static readonly string[] Layers = ["EndUser", "Core", "Foundation"];

    internal sealed class Structure
    {
        public int N;
        public int[] Column = [], Lane = [], Row = [];
        // Cells ordered by column, then lane; each lists its nodes from top to bottom.
        public List<List<int>> Cells = new();
        public int Crossings, Ranks;
    }

    // Adds the layout object for the module view: every module is a node, and external modules sit in the Platform
    // column.
    internal static JsonObject Compute(JsonObject document)
    {
        var listed = (document["applications"] as JsonArray ?? []).OfType<JsonObject>().Select(a => Str(a, "name"))
            .ToList();
        var raw = (document["modules"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(m => (name: Str(m, "name"), app: AppOf(m), column: Column(m))).ToList();
        int Listed(string a) { var i = listed.IndexOf(a); return i < 0 ? int.MaxValue : i; }
        var lanes = raw.Where(m => m.app is not null).Select(m => m.app!).Distinct()
            .OrderBy(Listed).ThenBy(a => a, StringComparer.Ordinal).ToList();
        if (raw.Any(m => m.column != PlatformColumn && m.app is null)) lanes.Add("");
        int LaneOf((string name, string? app, int column) m) =>
            m.column == PlatformColumn ? 0 : lanes.IndexOf(m.app ?? "");
        var nodes = raw.Select(m => (m.name, m.column, lane: LaneOf(m))).OrderBy(m => m.column).ThenBy(m => m.lane)
            .ThenBy(m => m.name, StringComparer.Ordinal).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++) index.TryAdd(nodes[i].name, i);
        var pairs = new List<(int, int)>();
        foreach (var e in (document["edges"] as JsonArray ?? []).OfType<JsonObject>())
            if (index.TryGetValue(Str(e, "from"), out var a) && index.TryGetValue(Str(e, "to"), out var b)) pairs.Add((a, b));
        var s = Run(nodes.Select(n => n.column).ToArray(), nodes.Select(n => n.lane).ToArray(),
            nodes.Select(n => n.name).ToArray(), pairs);
        return new JsonObject { ["crossings"] = s.Crossings, ["ranks"] = s.Ranks };
    }

    static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    static bool External(JsonObject m) => m["external"] is JsonValue v && v.TryGetValue<bool>(out var x) && x;

    static string? AppOf(JsonObject m)
    {
        var app = Str(m, "application");
        return External(m) || app.Length == 0 || app == "(no application)" ? null : app;
    }

    static int Column(JsonObject m)
    {
        if (External(m)) return PlatformColumn;
        var i = Array.IndexOf(Layers, Str(m, "layer"));
        return i < 0 ? 2 : i;
    }

    // Nodes must come sorted by column, lane and name: that order is the starting order inside each cell. Pairs may
    // repeat, point both ways or join a node to itself; each pair of different nodes counts once.
    internal static Structure Run(int[] column, int[] lane, string[] name, List<(int a, int b)> pairs)
    {
        var n = column.Length;
        var s = new Structure { N = n, Column = column, Lane = lane, Row = new int[n] };
        var cellOf = new int[n];
        for (var v = 0; v < n; v++)
        {
            if (v == 0 || column[v] != column[v - 1] || lane[v] != lane[v - 1]) s.Cells.Add(new());
            s.Cells[^1].Add(v);
            cellOf[v] = s.Cells.Count - 1;
        }
        var laneCount = 0;
        for (var v = 0; v < n; v++) if (column[v] != PlatformColumn) laneCount = Math.Max(laneCount, lane[v] + 1);
        var laneRows = new int[laneCount];
        foreach (var cell in s.Cells)
            if (column[cell[0]] != PlatformColumn) laneRows[lane[cell[0]]] = Math.Max(laneRows[lane[cell[0]]], cell.Count);
        var laneTop = new int[laneCount];
        for (var l = 1; l < laneCount; l++) laneTop[l] = laneTop[l - 1] + laneRows[l - 1] + 1;
        var platform = s.Cells.Where(c => column[c[0]] == PlatformColumn).Sum(c => c.Count);
        s.Ranks = Math.Max(laneRows.Sum(), platform);
        int Top(List<int> cell) => column[cell[0]] == PlatformColumn ? 0 : laneTop[lane[cell[0]]];
        void Place(List<int> cell) { var t = Top(cell); for (var i = 0; i < cell.Count; i++) s.Row[cell[i]] = t + i; }
        foreach (var cell in s.Cells) Place(cell);

        var links = new SortedSet<(int, int)>();
        foreach (var (a, b) in pairs) if (a != b) links.Add((Math.Min(a, b), Math.Max(a, b)));
        var adjacent = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
        foreach (var (a, b) in links) { adjacent[a].Add(b); adjacent[b].Add(a); }
        var crossLinks = links.Where(l => column[l.Item1] != column[l.Item2]).ToList();

        var best = Count(s, crossLinks);
        var bestCells = s.Cells.Select(c => c.ToList()).ToList();
        var score = new double[n];
        for (var pass = 0; pass < Passes && best > 0; pass++)
        {
            for (var k = 0; k < 4; k++)
            {
                var col = pass % 2 == 0 ? k : 3 - k;
                foreach (var cell in s.Cells)
                {
                    if (column[cell[0]] != col) continue;
                    foreach (var v in cell)
                    {
                        long sum = 0;
                        var count = 0;
                        foreach (var w in adjacent[v])
                            if (cellOf[w] != cellOf[v]) { sum += s.Row[w]; count++; }
                        score[v] = count > 0 ? (double)sum / count : s.Row[v];
                    }
                    cell.Sort((x, y) =>
                    {
                        var c = score[x].CompareTo(score[y]);
                        if (c == 0) c = string.CompareOrdinal(name[x], name[y]);
                        return c != 0 ? c : x.CompareTo(y);
                    });
                    Place(cell);
                }
            }
            var now = Count(s, crossLinks);
            if (now < best) { best = now; bestCells = s.Cells.Select(c => c.ToList()).ToList(); }
        }
        s.Cells = bestCells;
        foreach (var cell in s.Cells) Place(cell);
        s.Crossings = best;
        return s;
    }

    // See the definition at the top of this file.
    internal static int Count(Structure s, List<(int a, int b)> crossLinks)
    {
        var groups = new Dictionary<int, List<(int left, int right)>>();
        foreach (var (a, b) in crossLinks)
        {
            var (l, r) = s.Column[a] < s.Column[b] ? (a, b) : (b, a);
            var key = s.Column[l] * 4 + s.Column[r];
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new();
            list.Add((s.Row[l], s.Row[r]));
        }
        var total = 0;
        foreach (var list in groups.Values)
            for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                    if ((long)(list[i].left - list[j].left) * (list[i].right - list[j].right) < 0) total++;
        return total;
    }
}
