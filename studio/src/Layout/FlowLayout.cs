// Ported from a team's Model API layout lambda, then maintained here. The layout of
// OutSystems-style logic flows: nodes on Service Studio's grid, comment notes wrapped and placed.
// It knows nothing of Service Studio: it reads and writes the Flow model (Flow.cs).
// How it works and how to change it: oml studio/LAYOUT.md. Its steps, by file:
//   FlowLayout.Graph.cs      1, 2   the graph, its roots and the walk from them (FlowGraph)
//   FlowLayout.Placement.cs  3, 3b  nodes on the grid, one at a time (Placement, PlaceStep)
//   FlowLayout.Loop.cs       3a     a loop's block, by energy (LoopBlock)
//   FlowLayout.Notes.cs      4      comment notes: text, labels, the rest (NoteLayout)
//   FlowLayout.NoteText.cs, .NoteSpace.cs, .Geometry.cs: the integer maths they share.
using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        // The grid is Service Studio's own snap grid: 12800/7 (about 1828.57) per column and per row.
        // Rows are counted in half rows: every node of the flow sits on a whole row (an even
        // half row), except the nodes of a loop's ring drawn at half height or centred (3a).
        // Columns stay whole: a split If's branches (3b) are drawn half a column left of theirs.
        private const int X0 = 3200, PITCH_N = 12800, PITCH_D = 7;
        private const int START_X = 3196, START_Y = 800;   // Start stays where Service Studio creates it
        private const int ROOT_GAP = 2;      // columns between the main flow and each exception handler flow
        private const int OWN_PUSH = 6;      // rows a node's own connectors may push it down, at most

        // Comment notes. Service Studio shows a note with exactly the line breaks its
        // text has and cuts a longer line off with "...". A note's position is its
        // top-left corner: it grows right by CHAR_W per character of its longest line
        // and down by LINE_H per line. A node's position is its icon's top-left
        // corner, and a note's link is drawn from the note's centre to the icon's. A
        // short label goes in its flow's left margin, centred on the nodes it is
        // linked to; every other note settles like a body in a physical simulation:
        // pulled towards the nodes it is linked to, kept MARGIN away from every node,
        // with its links clear of every other node, and pushed apart from other notes.
        private const int LINE_MAX = 100;    // longest line of a note, in characters: its text is unwrapped, then
                                             // wrapped at this length
        private const int CHAR_W = 68, LINE_H = 175;          // size of a note: NOTE_PAD_X + CHAR_W per character
        private const int NOTE_PAD_X = 320, NOTE_PAD_Y = 320; // of its longest line, by NOTE_PAD_Y + LINE_H per line
        private const int ICON = 430;        // a node's icon, from its position (its top-left corner) right and down
        // A node's footprint around its icon's centre: the icon and its label above it.
        private const int NODE_L = 800, NODE_R = 800, NODE_T = 750, NODE_B = 250;
        private const int MARGIN = 400;      // no node within this distance of a note
        private const int CLEAR = 150;       // a note's link keeps this far from every node but its own (icon and
                                             // label), and a note this far from every connector
        private const long BIG = 1L << 40;   // an open end
        private const int NOTE_SPACE = 250;  // between two notes
        private const int TIGHT = 16;        // pull of a link towards the note's nearest edge, against 1 towards its
                                             // centre
        private const int PULL = 8;          // each step a note moves 1/PULL of the way back to where its links pull it
        private const int SIM_STEPS = 400, CONTACT_PASSES = 16;   // steps of the simulation; contact passes per step
        // One-line notes of up to LABEL_MAX characters go LABEL_GAP left of their flow's first column.
        private const int LABEL_GAP = 2500, LABEL_MAX = 20;

        // Energy of a For Each loop's shape (lower is better), per connector unless said otherwise.
        private const int LATERAL = 100;     // per column it spans
        private const int LONG = 300, STRAIGHT = 100;   // per cell beyond the next one: slanted; straight along a row
                                                        // or column
        private const int OFFAXIS = 150;     // when it is neither straight nor an exact diagonal
        private const int LONGBACK = 100, BACKCAP = 4;  // per cell beyond the next one for the connector back to a
                                                        // For Each, up to BACKCAP cells
        private const int UP = 300, CLIMB = 150;        // per row it goes up: when leaving the loop; inside the loop
        private const int DIVE = 150;        // when the For Each's Cycle connector goes down: a loop starts upwards
        private const int FORKDIAG = 300;    // when it leaves or enters an If or Switch diagonally
        private const int LEAF = 300;        // to an end node, or along a chain that ends separately, when not one
                                             // cell to the right
        private const int BEND = 25;         // per pair of consecutive loop connectors, times the square of the turn
                                             // (in 45 degree steps)
        private const int CROSS = 400;       // per pair of connectors that cross
        private const int PRESSURE = 40, AREACAP = 6;   // reward per half cell of area a cycle encloses, up to
                                                        // AREACAP: inflates the loop
        private const int FAR = 300, BEAM = 80;         // search: penalty per cell a node strays beyond reach;
                                                        // candidates kept per step
        private const int SQUAT = 200;       // most a ring in two half-height rows may cost over one three rows or
                                             // more tall

        // Cells tried for a node, relative to a placed neighbour: the 8 around it and 2 away along its row or column.
        private static readonly List<int[]> STEPS = StepsAround();

        private static List<int[]> StepsAround()
        {
            int[] around = [-1, 0, 1];
            int[][] twoAway = [[-2, 0], [2, 0], [0, -2], [0, 2]];
            return around.SelectMany(dy => around.Select(dx => new[] { dx, dy })).Concat(twoAway).ToList();
        }

        /// <summary>
        /// Lays out the flows (those that only names, by path or name, or all of them when it is
        /// empty), changing the nodes' X, Y and the notes' Text in place, and says what changed.
        /// </summary>
        public static LayoutReport Arrange(IList<Flow> flows, string[] only)
        {
            var paths = flows.Select(flow => flow.Path).ToList();
            var unmatched = only.Where(name => !paths.Any(path => Names(path, name))).ToList();
            if (unmatched.Count > 0)
            {
                throw new ArgumentException("no logic flow matches " + string.Join(", ", unmatched)
                    + ". Flows in the module: " + string.Join(", ", paths));
            }

            var report = new LayoutReport();
            for (var fi = 0; fi < flows.Count; fi++)
            {
                var flowPath = paths[fi];
                if (only.Length > 0 && !only.Any(name => Names(flowPath, name))) continue;
                report.Scanned++;
                ArrangeFlow(flows[fi], flowPath, report);
            }
            return report;
        }

        // A flows entry names a flow by its path, or by the name its path ends in.
        private static bool Names(string path, string name)
        {
            return path == name || path.EndsWith("/" + name, StringComparison.Ordinal);
        }

        // One flow: its nodes placed (steps 1 to 3), then its notes (step 4); the report counts what changed.
        private static void ArrangeFlow(Flow flow, string flowPath, LayoutReport report)
        {
            var all = flow.Nodes.ToList();
            var code = all.Where(n => n.Kind != NodeKind.Comment).ToList();
            var notes = all.Where(n => n.Kind == NodeKind.Comment).ToList();
            if (code.Count == 0) return;
            var graph = new FlowGraph(code);
            var grid = new Placement(graph);
            grid.PlaceAll();
            var (newX, newY) = grid.Positions();
            var moved = grid.Move(newX, newY);
            var wrapped = NoteLayout.WrapTexts(notes);
            moved += new NoteLayout(graph, notes, newX, newY, grid.Columns, grid.HalfLeft).Place();
            if (moved == 0 && wrapped == 0) return;
            report.Changing++;
            report.Moving += moved;
            report.Wrapping += wrapped;
            report.Lines.Add(
                flowPath + ": " + moved + " of " + all.Count + (wrapped > 0 ? ", " + wrapped + " wrapped" : ""));
        }
    }
}
