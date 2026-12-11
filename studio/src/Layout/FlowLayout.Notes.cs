using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        /// <summary>
        /// Step 4: a flow's comment notes, once its nodes are placed. First the text: unwrapped (single line breaks
        /// joined, paragraphs kept) and wrapped at LINE_MAX (<see cref="WrapTexts"/>). Then the place
        /// (<see cref="Place"/>): labels (4a), notes linked to no node (4b), linked notes (4c).
        /// </summary>
        private sealed class NoteLayout : FlowGraph
        {
            private readonly List<FlowNode> notes;
            private readonly int[] newX, newY, col;         // the nodes as placed: model units, and columns
            private readonly bool[] half;                   // nodes drawn half a column left of their column
            private readonly int[] noteW, noteH;
            private readonly int[][] noteLinks;             // per note, the nodes it is linked to
            private readonly bool[] noteIsLabel;
            private readonly int[] noteX0, noteY0;          // where the notes were
            private readonly int[] noteX, noteY;            // where they go
            private readonly int[] midX, midY;              // each node's icon centre
            // What a note's link keeps clear of, doubled: each node's icon, and its
            // label above it, CLEAR around both.
            private readonly long[][][] nodeBoxes;
            // Every connector, doubled, from icon centre to icon centre.
            private readonly long[][] connectors;

            public NoteLayout(FlowGraph graph, List<FlowNode> notes, int[] newX, int[] newY, int[] col, bool[] half)
                : base(graph)
            {
                this.notes = notes;
                this.newX = newX;
                this.newY = newY;
                this.col = col;
                this.half = half;
                var known = ix;
                noteW = notes.Select(m => NOTE_PAD_X + CHAR_W * (m.Text ?? "").Split((char)10)
                    .Max(l => l.TrimEnd((char)13).Length)).ToArray();
                noteH = notes.Select(m => NOTE_PAD_Y + LINE_H * (m.Text ?? "").Split((char)10).Length).ToArray();
                noteLinks = notes.Select(m => m.Targets.Where(t => t != null && known.ContainsKey(t))
                    .Select(t => known[t]).Distinct().OrderBy(n => n).ToArray()).ToArray();
                noteIsLabel = notes.Select(m =>
                {
                    var t = m.Text ?? "";
                    return t.Split((char)10).Length == 1 && t.Length <= LABEL_MAX;
                }).ToArray();
                noteX0 = notes.Select(m => m.X).ToArray();
                noteY0 = notes.Select(m => m.Y).ToArray();
                noteX = noteX0.ToArray();
                noteY = noteY0.ToArray();
                midX = order.Select(n => newX[n] + ICON / 2).ToArray();
                midY = order.Select(n => newY[n] + ICON / 2).ToArray();
                var x = midX;
                var y = midY;
                nodeBoxes = order.Select(n => new[]
                {
                    new[]
                    {
                        2L * (x[n] - ICON / 2 - CLEAR), 2L * (y[n] - ICON / 2 - CLEAR),
                        2L * (x[n] + ICON / 2 + CLEAR), 2L * (y[n] + ICON / 2 + CLEAR),
                    },
                    new[]
                    {
                        2L * (x[n] - NODE_L - CLEAR), 2L * (y[n] - NODE_T - CLEAR),
                        2L * (x[n] + NODE_R + CLEAR), 2L * (y[n] - ICON / 2 + CLEAR),
                    },
                }).ToArray();
                connectors = order
                    .SelectMany(n => outs[n].Select(t => new[] { 2L * x[n], 2L * y[n], 2L * x[t], 2L * y[t] }))
                    .ToArray();
            }

            /// <summary>Unwraps and wraps every note's text; says how many changed.</summary>
            public static int WrapTexts(List<FlowNode> notes)
            {
                var wrapped = 0;
                foreach (var m in notes)
                {
                    var text = m.Text ?? "";
                    var neat = WrapText(text);
                    if (neat != text) { wrapped++; m.Text = neat; }
                }
                return wrapped;
            }

            /// <summary>Places every note; says how many moved.</summary>
            public int Place()
            {
                var labels = PlaceLabels();
                var settled = labels.Select(q => new[] { noteX[q.J], noteY[q.J], noteW[q.J], noteH[q.J] }).ToList();
                PlaceUnlinked(settled);
                PlaceLinked(settled);
                var moved = 0;
                for (var j = 0; j < notes.Count; j++)
                    if (noteX[j] != noteX0[j] || noteY[j] != noteY0[j])
                    {
                        moved++;
                        notes[j].X = noteX[j];
                        notes[j].Y = noteY[j];
                    }
                return moved;
            }

            private readonly record struct LabelSlot(int J, int BaseY, bool IsLinked, int LabelX);

            // 4a. Labels: a linked label is centred on the nodes it links to, as their
            //     pull balances it, in the left margin of the highest one's flow (the
            //     main flow's, or an exception handler's own, so its connector never
            //     runs across another flow); an unlinked one starts on the row of the
            //     nearest node at or above where it was, in the main flow's margin.
            //     Each takes the first free slot from there downwards.
            private List<LabelSlot> PlaceLabels()
            {
                var labelInfo = notes.Select((m, j) =>
                {
                    var anchor = noteLinks[j].OrderBy(n => newY[n]).ThenBy(n => newX[n]).ThenBy(n => n)
                        .DefaultIfEmpty(-1).First();
                    var baseY = anchor >= 0 ? AxisBest(PullY(j), 1, noteH[j])
                        : order.Where(n => oldY[n] <= m.Y).OrderByDescending(n => oldY[n]).ThenBy(n => n)
                            .Select(n => newY[n]).DefaultIfEmpty(START_Y).First();
                    var flowCol = anchor >= 0 ? col[owner[anchor]] : 0;
                    // Half a column further left when a split's branch is drawn left of that column.
                    var flowRoot = anchor >= 0 ? owner[anchor] : roots.Count > 0 ? roots[0] : -1;
                    var aside = order.Any(n => half[n] && col[n] == flowCol && owner[n] == flowRoot) ? PITCH_N : 0;
                    var labelX = X0 + (int)FloorDiv(2L * PITCH_N * flowCol - aside + PITCH_D, 2 * PITCH_D) - LABEL_GAP;
                    return new LabelSlot(j, baseY, anchor >= 0, labelX);
                }).Where(q => noteIsLabel[q.J]).ToList();
                var stacked = Array.Empty<int>().Select(q => new int[3]).ToList();
                foreach (var label in labelInfo.OrderBy(q => q.IsLinked ? 0 : 1)
                    .ThenBy(q => q.IsLinked ? q.BaseY : noteY0[q.J])
                    .ThenBy(q => noteY0[q.J]).ThenBy(q => noteX0[q.J]).ThenBy(q => q.J))
                {
                    var lx = label.LabelX;
                    var ly = label.BaseY;
                    var lh = noteH[label.J];
                    while (stacked.Any(o => o[0] == lx && o[1] < ly + lh && ly < o[1] + o[2]))
                        ly = stacked.Where(o => o[0] == lx && o[1] < ly + lh && ly < o[1] + o[2]).Max(o => o[1] + o[2]);
                    stacked.Add(new[] { lx, ly, lh });
                    noteX[label.J] = lx;
                    noteY[label.J] = ly;
                }
                return labelInfo;
            }

            // 4b. Notes linked to no node (to nothing, or only to other notes) stay
            //     where they are, unless a node is within their margin: then they move
            //     the shortest way out. A note that lies on, or closer than half the
            //     space between notes to, a label or a note settled before it slides
            //     away from the one it overlaps most, along the axis it is further off
            //     that one by, for its size: right when it is mostly right of it, down
            //     when mostly below it, and down when exactly on it. It stops at the
            //     first place outside every node's margin and NOTE_SPACE clear of those
            //     notes; with none that way, it moves the shortest way out. Notes are
            //     taken top to bottom, then left to right, then by their text, so of
            //     notes stacked on one spot the first stays and the others go below
            //     it, one under the other. They don't move again after that.
            private void PlaceUnlinked(List<int[]> settled)
            {
                var unlinked = notes.Select((m, j) => j).Where(j => !noteIsLabel[j] && noteLinks[j].Length == 0)
                    .OrderBy(j => noteY0[j]).ThenBy(j => noteX0[j])
                    .ThenBy(j => notes[j].Text ?? "", StringComparer.Ordinal)
                    .ThenBy(j => j);
                foreach (var j in unlinked)
                {
                    int x = noteX[j], y = noteY[j], w = noteW[j], h = noteH[j];
                    var nodeBlocks = NodeBlocks(w, h);
                    var near = settled.Where(o =>
                    {
                        var b = NoteBlock(w, h, o, NOTE_SPACE / 2);
                        return b[0] < x && x < b[1] && b[2] < y && y < b[3];
                    }).ToList();
                    var clear = Free(x, y, nodeBlocks);
                    if (clear && near.Count == 0) { settled.Add(new[] { x, y, w, h }); continue; }
                    var blocked = nodeBlocks.Concat(settled.Select(o => NoteBlock(w, h, o, NOTE_SPACE))).ToArray();
                    int[]? spot = null;
                    if (clear)
                    {
                        var o = near.OrderByDescending(p =>
                            (long)(Min(x + w, p[0] + p[2]) - Max(x, p[0]))
                            * (Min(y + h, p[1] + p[3]) - Max(y, p[1]))).First();
                        // How far off it the note is along each axis, as a share of the move that would clear it
                        // that way.
                        long offX = x - o[0], offY = y - o[1];
                        long spanX = (offX >= 0 ? o[2] : w) + NOTE_SPACE, spanY = (offY >= 0 ? o[3] : h) + NOTE_SPACE;
                        var across = (offX < 0 ? -offX : offX) * spanY > (offY < 0 ? -offY : offY) * spanX;
                        spot = Slide(
                            x, y, across ? (offX >= 0 ? 1 : -1) : 0, across ? 0 : (offY >= 0 ? 1 : -1), blocked);
                    }
                    // Pulled from half a unit below and right of its centre, so a tie goes down, then right.
                    if (spot == null)
                    {
                        spot = Settle(w, h, new[] { 2 * x + w + 1 }, new[] { 2 * y + h + 1 }, 0, blocked,
                            Array.Empty<long[]>(), Array.Empty<long[][]>(), Array.Empty<long[]>());
                    }
                    noteX[j] = spot[0];
                    noteY[j] = spot[1];
                    settled.Add(new[] { noteX[j], noteY[j], w, h });
                }
            }

            // 4c. Linked notes, top to bottom (by their nodes, then by their text, which
            //     a second run sees unchanged, so it takes them in the same order; never
            //     by the order the model lists them in). Each has a rest point: where the pull of
            //     its links is least, outside every node's margin, clear of the notes
            //     settled above, and with every link clear of the other nodes.
            //     Starting from there, each step every note moves part of the way back
            //     to its rest point, then contacts are resolved pair by pair: two notes
            //     too close push each other apart along the axis where they overlap
            //     least, half each, and a note pushed into a node's margin, or to where
            //     a link of it would cross a node, moves the shortest way out. The
            //     simulation stops when a step moves nothing.
            private void PlaceLinked(List<int[]> settled)
            {
                var bodies = notes.Select((m, j) => j).Where(j => !noteIsLabel[j] && noteLinks[j].Length > 0)
                    .OrderBy(j => noteLinks[j].Min(n => newY[n])).ThenBy(j => noteLinks[j].Min(n => newX[n]))
                    .ThenBy(j => notes[j].Text ?? "", StringComparer.Ordinal)
                    .ThenBy(j => noteY0[j]).ThenBy(j => noteX0[j]).ThenBy(j => j).ToList();
                var bodyBlocks = bodies.Select(j => NodeBlocks(noteW[j], noteH[j])
                    .Concat(settled.Select(o => NoteBlock(noteW[j], noteH[j], o, NOTE_SPACE))).ToArray()).ToList();
                var linkEnds = bodies.Select(j => Ends(j)).ToList();
                var linkAvoid = bodies.Select(j => Avoid(j)).ToList();
                var restX = new int[bodies.Count];
                var restY = new int[bodies.Count];
                var tiers = new int[bodies.Count];
                for (var bi = 0; bi < bodies.Count; bi++)
                {
                    var j = bodies[bi];
                    var rest = Settle(
                        noteW[j], noteH[j], PullX(j), PullY(j), 1, bodyBlocks[bi], linkEnds[bi], linkAvoid[bi],
                        connectors);
                    restX[bi] = rest[0];
                    restY[bi] = rest[1];
                    tiers[bi] = rest[2];
                    noteX[j] = rest[0];
                    noteY[j] = rest[1];
                }
                for (var simStep = 0; simStep < SIM_STEPS; simStep++)
                {
                    var before = bodies.Select(j => noteX[j] * 1L * (1 << 21) + noteY[j]).ToArray();
                    for (var bi = 0; bi < bodies.Count; bi++)
                    {
                        var j = bodies[bi];
                        noteX[j] += (restX[bi] - noteX[j]) / PULL;
                        noteY[j] += (restY[bi] - noteY[j]) / PULL;
                    }
                    for (var pass = 0; pass < CONTACT_PASSES; pass++)
                    {
                        var touching = PushApart(bodies);
                        for (var bi = 0; bi < bodies.Count; bi++)
                        {
                            var j = bodies[bi];
                            if (Free(noteX[j], noteY[j], bodyBlocks[bi]) && Clear(j, noteX[j], noteY[j], tiers[bi]))
                                continue;
                            touching = true;
                            var spot = Settle(noteW[j], noteH[j], new[] { 2 * noteX[j] + noteW[j] },
                                new[] { 2 * noteY[j] + noteH[j] }, 0, bodyBlocks[bi],
                                tiers[bi] < 1 ? linkEnds[bi] : Array.Empty<long[]>(), linkAvoid[bi],
                                tiers[bi] < 2 ? connectors : Array.Empty<long[]>());
                            noteX[j] = spot[0];
                            noteY[j] = spot[1];
                        }
                        if (!touching) break;
                    }
                    if (bodies.Select(j => noteX[j] * 1L * (1 << 21) + noteY[j]).SequenceEqual(before)) break;
                }
                // A note the simulation left overlapping one above it (closer than half
                // the space between notes) takes the best free place left.
                for (var bi = 0; bi < bodies.Count; bi++)
                {
                    var j = bodies[bi];
                    var others = settled.Select(o => NoteBlock(noteW[j], noteH[j], o, NOTE_SPACE / 2)).ToArray();
                    if (!Free(noteX[j], noteY[j], others))
                    {
                        var spot = Settle(
                            noteW[j], noteH[j], PullX(j), PullY(j), 1, bodyBlocks[bi].Concat(others).ToArray(),
                            linkEnds[bi], linkAvoid[bi], connectors);
                        noteX[j] = spot[0];
                        noteY[j] = spot[1];
                    }
                    settled.Add(new[] { noteX[j], noteY[j], noteW[j], noteH[j] });
                }
            }

            // Two notes too close push each other apart along the axis where they overlap least, half each.
            // True when any two touched.
            private bool PushApart(List<int> bodies)
            {
                var touching = false;
                for (var ba = 0; ba < bodies.Count; ba++)
                {
                    for (var bb = ba + 1; bb < bodies.Count; bb++)
                    {
                        var ja = bodies[ba];
                        var jb = bodies[bb];
                        var ox = Min(
                            noteX[ja] + noteW[ja] + NOTE_SPACE - noteX[jb],
                            noteX[jb] + noteW[jb] + NOTE_SPACE - noteX[ja]);
                        var oy = Min(
                            noteY[ja] + noteH[ja] + NOTE_SPACE - noteY[jb],
                            noteY[jb] + noteH[jb] + NOTE_SPACE - noteY[ja]);
                        if (ox <= 0 || oy <= 0) continue;
                        touching = true;
                        if (ox < oy)
                        {
                            var away = 2 * noteX[ja] + noteW[ja] <= 2 * noteX[jb] + noteW[jb] ? -1 : 1;
                            noteX[ja] += away * (ox / 2);
                            noteX[jb] -= away * (ox - ox / 2);
                        }
                        else
                        {
                            var away = 2 * noteY[ja] + noteH[ja] <= 2 * noteY[jb] + noteH[jb] ? -1 : 1;
                            noteY[ja] += away * (oy / 2);
                            noteY[jb] -= away * (oy - oy / 2);
                        }
                    }
                }
                return touching;
            }

            private int[][] NodeBlocks(int w, int h)
            {
                return order.Select(n => new[]
                {
                    midX[n] - NODE_L - MARGIN - w, midX[n] + NODE_R + MARGIN,
                    midY[n] - NODE_T - MARGIN - h, midY[n] + NODE_B + MARGIN,
                }).ToArray();
            }

            // A note's links: the icon centres that pull it (doubled), and for each
            // link the boxes its line must miss: every other node's.
            private int[] PullX(int j) { return noteLinks[j].Select(n => 2 * midX[n]).ToArray(); }
            private int[] PullY(int j) { return noteLinks[j].Select(n => 2 * midY[n]).ToArray(); }
            private long[][] Ends(int j)
            {
                return noteLinks[j].Select(n => new[] { 2L * midX[n], 2L * midY[n] }).ToArray();
            }

            private long[][][] Avoid(int j)
            {
                return noteLinks[j].Select(n => order.Where(o => o != n).SelectMany(o => nodeBoxes[o]).ToArray())
                    .ToArray();
            }

            // True when a note at (x, y) keeps to what Settle's tier asks: up to tier 1,
            // it lies on no connector; at tier 0, its links also keep clear of the other nodes.
            private bool Clear(int j, int x, int y, int tier)
            {
                long px = 2L * x + noteW[j], py = 2L * y + noteH[j];
                var area = new[]
                {
                    2L * (x - CLEAR), 2L * (y - CLEAR), 2L * (x + noteW[j] + CLEAR), 2L * (y + noteH[j] + CLEAR)
                };
                return (tier > 1 || connectors.All(line => Misses(line[0], line[1], line[2], line[3], area)))
                    && (tier > 0 || noteLinks[j].All(n => order.All(o => o == n
                        || nodeBoxes[o].All(box => Misses(px, py, 2L * midX[n], 2L * midY[n], box)))));
            }
        }
    }
}
