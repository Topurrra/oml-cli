// The flows the layout check runs FlowLayout.Arrange on: hand-made flows for the rules studio/LAYOUT.md describes, then
// flows generated from a fixed seed the way real flows are built (sequences, Ifs, Switches, For Each and If loops,
// checks that raise one exception, exception handlers, strays, notes). Same seed, same corpus: change nothing here
// without writing positions.txt again from the unchanged layout.
using ServiceStudioBridge.Layout;

namespace LayoutCheck;

internal static class Corpus
{
    public const int GeneratedCount = 700;

    /// <summary>The corpus, and extra generated flows after it (for a wider comparison with --dump).</summary>
    public static List<Flow> Build(int extra = 0)
    {
        var flows = HandMade();
        for (var i = 0; i < GeneratedCount + extra; i++)
            flows.Add(new Generator((ulong)i * 7919 + 17, $"/Generated{i:D3}", i).Flow);
        return flows;
    }

    private static List<Flow> HandMade()
    {
        var flows = new List<Flow>();
        Flow Make(string path, Action<Builder> build)
        {
            var b = new Builder(path);
            build(b);
            flows.Add(b.Flow);
            return b.Flow;
        }

        Make("/Chain", b => b.Start(b.Do(b.Do(b.Do(b.End())))));
        Make("/IfEarlyExit", b => b.Start(b.If(b.End(), b.Do(b.Do(b.End())))));
        Make("/IfRaise", b => b.Start(b.If(b.Raise(), b.Do(b.End()))));
        Make("/IfBothRaise", b => b.Start(b.If(b.Raise(), b.Raise())));
        Make("/Detour", b =>
        {
            var join = b.Do(b.End());
            b.Start(b.If(b.Do(join), join));
        });
        Make("/RejoinChain", b =>
        {
            var join = b.Do(b.End());
            var guarded = b.Do(b.If(b.Raise(), b.Loop(body => b.Do(body), join)));
            b.Start(b.If(guarded, b.Do(join)));
        });
        Make("/Diamond", b =>
        {
            var meet = b.Do(b.End());
            b.Start(b.If(b.Do(meet), b.Do(meet)));
        });
        Make("/DiamondLong", b =>
        {
            var meet = b.Do(b.End());
            b.Start(b.Do(b.If(b.Do(b.Do(meet)), b.Do(b.Do(meet)))));
        });
        Make("/SideAlongRow", b => b.Start(b.If(b.Do(b.Do(b.End())), b.Do(b.Do(b.End())))));
        Make("/ChecksRaiseOne", b =>
        {
            var raise = b.Raise();
            var checkB = b.If(b.Do(b.End()), raise);
            b.Start(b.If(b.Do(checkB), raise));
        });
        Make("/ChecksRaiseThree", b =>
        {
            var raise = b.Raise();
            var c3 = b.If(b.Do(b.End()), raise);
            var c2 = b.If(b.Do(c3), raise);
            b.Start(b.Do(b.If(b.Do(c2), raise)));
        });
        Make("/SwitchFan", b =>
        {
            var join = b.Do(b.End());
            b.Start(b.Switch(b.Do(join), b.Do(b.Do(join)), b.Do(b.End()), b.Raise()));
        });
        Make("/SwitchAside", b =>
        {
            var join = b.Do(b.End());
            b.Start(b.Switch(b.Do(b.Do(join)), b.End(), join));
        });
        Make("/SwitchNested", b =>
        {
            var join = b.Do(b.End());
            b.Start(b.Switch(b.Switch(b.Do(join), join, b.Raise()), b.If(b.Do(join), join), b.Do(join)));
        });
        for (var ring = 1; ring <= 7; ring++)
        {
            var size = ring;
            Make($"/ForEachRing{size}", b => b.Start(b.Loop(head => b.Chain(size, head), b.End())));
        }
        Make("/ForEachIf", b => b.Start(b.Loop(head =>
        {
            var c = b.Do(b.Do(head));
            return b.Do(b.If(b.Do(c), c));
        }, b.Do(b.End()))));
        Make("/ForEachNested", b => b.Start(b.Loop(outer => b.Do(b.Loop(inner => b.Do(inner), b.Do(outer))), b.End())));
        Make("/ForEachExit", b => b.Start(b.Loop(head => b.Do(b.If(b.Raise(), b.Do(head))), b.End())));
        Make("/ForEachNoCycle", b =>
        {
            var each = b.Add(NodeKind.ForEach);
            each.Targets.Add(null!);
            each.Targets.Add(b.End());
            b.Start(each);
        });
        Make("/IfLoop", b =>
        {
            var head = b.Do();
            var check = b.If(b.Do(head), b.End());
            head.Targets.Add(check);
            b.Start(head);
        });
        Make("/IfLoopLong", b =>
        {
            var head = b.Do();
            var check = b.If(b.Do(b.Do(b.Do(head))), b.Do(b.End()));
            head.Targets.Add(b.Do(check));
            b.Start(b.Do(head));
        });
        Make("/Handlers", b =>
        {
            b.Start(b.Do(b.Do(b.End())));
            b.Handler(b.Do(b.End())).X = 20000;
            b.Handler(b.Raise()).X = 9000;
            b.Handler(b.If(b.End(), b.Do(b.End()))).X = 9000;
        });
        Make("/Strays", b =>
        {
            var last = b.End();
            var mid = b.Do(last);
            b.Start(b.Do(mid));
            b.Do(mid).X = 5000;
            b.Do().Y = 100;
            b.Do(b.Do()).Y = 50;
        });
        Make("/NoStart", b => b.Do(b.If(b.Do(b.End()), b.End())));
        Make("/NullBranch", b => b.Start(b.If(null, b.Do(b.End()))));
        Make("/Notes", b =>
        {
            var end = b.End();
            var assign = b.Do(end);
            var check = b.If(b.Raise(), assign);
            var start = b.Start(b.Do(check));
            b.Note("Validate", check);
            b.Note("Short label").Y = 3000;
            b.Note(Text.Long, assign);
            b.Note(Text.Paragraphs, assign, check);
            b.Note(Text.Bullets, end);
            b.Note(Text.Quoted, start);
            b.Note(Text.Paragraphs.Replace("\n", "\r\n", StringComparison.Ordinal), check);
            b.Note(Text.LongWord);
            var stacked = b.Note("Stacked one, a note linked to nothing that is longer than a label");
            stacked.X = 3000;
            stacked.Y = 2000;
            var second = b.Note("Stacked two, a second note linked to nothing on the same spot");
            second.X = 3000;
            second.Y = 2000;
            var linked = b.Note("A note linked to another note");
            linked.Targets.Add(stacked);
            b.Note("");
            var none = b.Note("x");
            none.Text = null!;
        });
        Make("/NotesCrowded", b =>
        {
            var nodes = new List<FlowNode>();
            var next = b.End();
            for (var i = 0; i < 8; i++) { next = b.Do(next); nodes.Add(next); }
            b.Start(next);
            for (var i = 0; i < 8; i++) b.Note($"{Text.Long} ({i})", nodes[i], nodes[(i + 3) % 8]);
            for (var i = 0; i < 4; i++) b.Note($"Label {i}", nodes[i]);
        });
        Make("/OnlyNotes", b => b.Note(Text.Long));
        Make("/LongChain", b =>
        {
            var next = b.End();
            var nodes = new List<FlowNode>();
            for (var i = 0; i < 60; i++) { next = b.Do(next); nodes.Add(next); }
            b.Start(next);
            b.Note(Text.Long, nodes[10]);
            b.Note("Mid", nodes[30]);
        });
        Make("/SplitBlocked", b =>
        {
            var meet = b.Do(b.End());
            var pending = b.If(b.Do(meet), b.Do(meet));
            b.Start(b.If(b.Do(b.Do(b.Do(pending))), b.Do(b.Do(b.End()))));
        });
        return flows;
    }

    /// <summary>Note texts that exercise each wrapping rule.</summary>
    internal static class Text
    {
        public const string Long =
            "This note is a single long line that the layout must wrap at one hundred characters, "
            + "breaking at spaces only, so that Service Studio does not cut it off with an ellipsis "
            + "at the end of the line.";
        public const string Paragraphs =
            "\n\nFirst paragraph, written on\nseveral short lines that the layout\n"
            + "joins with spaces.\n\nSecond paragraph\twith a tab   and runs of spaces, "
            + "trailing spaces too.   \n\n\n";
        public const string Bullets =
            "- a first point that goes on for long enough to need a second line when it is "
            + "wrapped at the line length\n* a second point\n1. a numbered point that also goes on for long enough to "
            + "need a second line when it is wrapped there\n  2) an indented numbered point that is long enough "
            + "to wrap onto a second line, indented like its own text";
        public const string Quoted =
            "Set the property to \"a quoted suggestion that should stay together on one line if "
            + "it can\" and then run the action again, \"another quoted part\" at the end.";
        public const string LongWord = "Before averyveryveryveryveryveryveryveryveryveryveryveryveryveryveryvery"
            + "veryveryveryveryveryveryverylongwordthatneverbreaks after.";
    }
}

/// <summary>Builds a flow by hand: nodes are added in the order the calls run.</summary>
internal sealed class Builder(string path)
{
    public Flow Flow { get; } = new() { Path = path };

    public FlowNode Add(NodeKind kind, params FlowNode?[] targets)
    {
        var node = new FlowNode { Kind = kind };
        node.Targets.AddRange(targets!);
        Flow.Nodes.Add(node);
        return node;
    }

    public FlowNode Start(FlowNode next) => Add(NodeKind.Start, next);
    public FlowNode End() => Add(NodeKind.End);
    public FlowNode Raise() => Add(NodeKind.Raise);
    public FlowNode Do(params FlowNode[] next) => Add(NodeKind.Other, next);
    public FlowNode If(FlowNode? whenTrue, FlowNode whenFalse) => Add(NodeKind.If, whenTrue, whenFalse);
    public FlowNode Switch(params FlowNode[] branches) => Add(NodeKind.Switch, branches);
    public FlowNode Handler(FlowNode next) => Add(NodeKind.ExceptionHandler, next);

    /// <summary>A chain of count nodes ending at next.</summary>
    public FlowNode Chain(int count, FlowNode next)
    {
        for (var i = 0; i < count; i++) next = Do(next);
        return next;
    }

    /// <summary>A For Each whose cycle is what body builds back to it.</summary>
    public FlowNode Loop(Func<FlowNode, FlowNode> body, FlowNode next)
    {
        var each = Add(NodeKind.ForEach);
        each.Targets.Add(body(each));
        each.Targets.Add(next);
        return each;
    }

    public FlowNode Note(string text, params FlowNode[] links)
    {
        var note = Add(NodeKind.Comment, links);
        note.Text = text;
        return note;
    }
}

/// <summary>A flow generated from a seed, built backwards from its end so that branches can rejoin.</summary>
internal sealed class Generator
{
    private static readonly string[] Words =
    [
        "the", "customer", "order", "is", "validated", "before", "it", "goes", "to", "payment", "and", "a", "record",
        "of", "each", "step", "kept", "for", "audit", "when", "check", "fails", "raise", "exception", "list", "loop",
        "over", "items", "aggregate", "returns", "rows", "\"quoted\"", "value", "-", "1.", "Service", "Studio",
    ];

    private ulong state;
    private int budget;

    public Flow Flow { get; }

    public Generator(ulong seed, string path, int index)
    {
        state = seed;
        Flow = new Flow { Path = path };
        // Every tenth flow is a long chain; the rest are 3 to about 40 nodes.
        budget = index % 10 == 9 ? 30 + Next(50) : 2 + Next(index % 3 == 0 ? 30 : 12);
        var longChain = index % 10 == 9 && Chance(50);
        var end = Add(NodeKind.End);
        var main = end;
        for (var guard = 0; budget > 0 && guard < 200; guard++)
            main = longChain ? Add(NodeKind.Other, main) : Statement(main, 0);
        if (longChain) budget = 0;
        if (!Chance(5)) Add(NodeKind.Start, main);
        for (var handlers = Next(4) == 0 ? 1 + Next(2) : 0; handlers > 0; handlers--)
        {
            budget = 1 + Next(5);
            Add(NodeKind.ExceptionHandler, Sequence(Exit(), 1));
        }
        var code = Flow.Nodes.ToList();
        if (Chance(10)) Add(NodeKind.Other, code[Next(code.Count)]);
        if (Chance(5)) Add(NodeKind.Other);
        if (Chance(8))
        {
            // An extra connector out of a plain node: not a real flow's shape, but the layout must still place it.
            var from = code[Next(code.Count)];
            if (from.Kind == NodeKind.Other) from.Targets.Add(code[Next(code.Count)]);
        }
        code = Flow.Nodes.ToList();
        for (var notes = Next(5); notes > 0; notes--)
        {
            var note = Add(NodeKind.Comment);
            note.Text = NoteText();
            for (var links = Next(3); links > 0; links--) note.Targets.Add(code[Next(code.Count)]);
            if (Chance(5)) note.Targets.Add(null!);
            var others = Flow.Nodes.Where(n => n.Kind == NodeKind.Comment && n != note).ToList();
            if (others.Count > 0 && Chance(10)) note.Targets.Add(others[Next(others.Count)]);
        }
        foreach (var node in Flow.Nodes)
        {
            node.X = Chance(30) ? 0 : Next(40000);
            node.Y = Chance(30) ? 0 : Next(40000);
        }
        // The model's order is not the flow's: shuffle it.
        for (var i = Flow.Nodes.Count - 1; i > 0; i--)
        {
            var j = Next(i + 1);
            (Flow.Nodes[i], Flow.Nodes[j]) = (Flow.Nodes[j], Flow.Nodes[i]);
        }
    }

    // splitmix64: fixed across runtimes, unlike System.Random's algorithm choice.
    private int Next(int below)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (int)(z % (ulong)below);
    }

    private bool Chance(int percent) => Next(100) < percent;

    private FlowNode Add(NodeKind kind, params FlowNode?[] targets)
    {
        var node = new FlowNode { Kind = kind };
        node.Targets.AddRange(targets!);
        Flow.Nodes.Add(node);
        return node;
    }

    private FlowNode Exit() => Add(Chance(50) ? NodeKind.End : NodeKind.Raise);

    private FlowNode Sequence(FlowNode next, int depth)
    {
        var count = 1 + Next(depth > 2 ? 2 : 4);
        for (var i = 0; i < count && budget > 0; i++) next = Statement(next, depth);
        return next;
    }

    private FlowNode Statement(FlowNode next, int depth)
    {
        budget--;
        var pick = depth > 3 ? 0 : Next(100);
        if (pick < 42) return Add(NodeKind.Other, next);
        if (pick < 57)
        {
            FlowNode? whenTrue = Chance(25) ? next
                : Chance(25) ? Sequence(Exit(), depth + 1)
                : Sequence(next, depth + 1);
            var whenFalse = Chance(30) ? next : Sequence(next, depth + 1);
            if (Chance(4)) whenTrue = null;
            return Add(NodeKind.If, whenTrue, whenFalse);
        }
        if (pick < 65) return Add(NodeKind.If, Chance(50) ? Exit() : Sequence(Exit(), depth + 1), next);
        if (pick < 73)
        {
            var branches = new List<FlowNode?>();
            for (var k = 2 + Next(3); k > 0; k--)
                branches.Add(Chance(30) ? next : Chance(30) ? Sequence(Exit(), depth + 1) : Sequence(next, depth + 1));
            return Add(NodeKind.Switch, [.. branches]);
        }
        if (pick < 86)
        {
            var each = Add(NodeKind.ForEach);
            each.Targets.Add(Chance(4) ? null! : Sequence(each, depth + 1));
            each.Targets.Add(next);
            return each;
        }
        if (pick < 93)
        {
            var head = Add(NodeKind.Other);
            var check = Add(NodeKind.If, Sequence(head, depth + 1), next);
            head.Targets.Add(check);
            return head;
        }
        var raise = Add(NodeKind.Raise);
        var current = next;
        for (var k = 2 + Next(3); k > 0; k--)
        {
            current = Add(NodeKind.If, current, raise);
            if (Chance(50)) current = Add(NodeKind.Other, current);
        }
        return current;
    }

    private string NoteText()
    {
        string Words(int count) =>
            string.Join(" ", Enumerable.Range(0, count).Select(_ => Generator.Words[Next(Generator.Words.Length)]));
        return Next(9) switch
        {
            0 => Words(1 + Next(3)),
            1 => Words(20 + Next(40)),
            2 => string.Join("\n", Enumerable.Range(0, 2 + Next(4)).Select(_ => Words(3 + Next(10)))),
            3 => "\n" + Words(10 + Next(20)) + "  \n\n\t" + Words(5 + Next(30)) + "\n\n",
            4 => string.Join(
                "\n",
                Enumerable.Range(0, 2 + Next(3)).Select(i => (i % 2 == 0 ? "- " : "1. ") + Words(10 + Next(20)))),
            5 => Words(5) + " \"" + Words(8 + Next(10)) + "\" " + Words(10 + Next(10)),
            6 => string.Join("\r\n", Enumerable.Range(0, 2 + Next(3)).Select(_ => Words(5 + Next(15)))),
            7 => "",
            _ => Words(3) + " " + new string('w', 101 + Next(30)) + " " + Words(3),
        };
    }
}
