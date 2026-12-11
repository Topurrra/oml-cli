using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

using SharedNumbering = OmlDoc.Shared.Numbering;

/// numId -> w:num (with level overrides) -> abstractNum (with numStyleLink
/// indirection) -> level, plus the document-order counters that produce each
/// paragraph's effective number.
public sealed record LevelDef
{
    /// Null = suppressed numbering (numFmt of none).
    public MarkerKind? Marker { get; init; } = MarkerKind.Bullet;

    public ulong Start { get; init; } = 1;

    /// w:lvlRestart: null = restart when any shallower level appears,
    /// 0 = never restart, n = restart when a level with ilvl &lt; n appears.
    public uint? Restart { get; init; }

    /// w:lvlText (with w:isLgl) as the shared pattern IR.
    public NumberPattern Pattern { get; init; } = new();
}

internal sealed class AbstractNum
{
    public LevelDef[] Levels = NewLevels();
    public string?[] Pstyles = new string?[Numbering.Levels];
    public string? NumStyleLink;

    public static LevelDef[] NewLevels()
    {
        var levels = new LevelDef[Numbering.Levels];
        for (int i = 0; i < levels.Length; i++) levels[i] = new LevelDef();
        return levels;
    }
}

public sealed class Instance
{
    public LevelDef[] Levels { get; }
    private readonly string?[] _pstyles;

    internal Instance(LevelDef[] levels, string?[] pstyles)
    {
        Levels = levels;
        _pstyles = pstyles;
    }

    /// The level bound to a paragraph style through the abstract levels'
    /// w:pStyle references.
    public int? StyleLevel(string styleId)
    {
        for (int i = 0; i < _pstyles.Length; i++)
            if (_pstyles[i] == styleId) return i;
        return null;
    }
}

public sealed class Numbering
{
    public const int Levels = 9;

    private readonly Dictionary<ulong, Instance> _instances = [];

    public Instance? GetInstance(ulong numId) => _instances.GetValueOrDefault(numId);

    internal bool HasOrderedLevels()
    {
        foreach (var inst in _instances.Values)
        {
            for (int i = 0; i < inst.Levels.Length; i++)
                if (inst.Levels[i].Marker is { } m && m.Ordered())
                    return true;
        }
        return false;
    }

    /// styleNumId maps a numbering style id to the numId its own numPr
    /// references (the numStyleLink/styleLink indirection contract).
    public static Numbering Parse(XmlElement root, Func<string, ulong?> styleNumId)
    {
        var abstracts = new Dictionary<string, AbstractNum>(StringComparer.Ordinal);
        foreach (var abs in root.FindAll(Ns.W, "abstractNum"))
        {
            if (abs.Attr(Ns.W, "abstractNumId") is not { } id) continue;
            var def = new AbstractNum();
            foreach (var lvl in abs.FindAll(Ns.W, "lvl"))
            {
                int ilvl = lvl.Attr(Ns.W, "ilvl") is { } v && uint.TryParse(v, CultureInfo.InvariantCulture, out var n)
                    ? (int)Math.Min(n, int.MaxValue)
                    : 0;
                if (ilvl >= Levels) continue;
                def.Levels[ilvl] = ParseLevel(lvl);
                def.Pstyles[ilvl] = LevelPstyle(lvl);
            }
            def.NumStyleLink = abs.Find(Ns.W, "numStyleLink")?.Attr(Ns.W, "val");
            abstracts[id] = def;
        }

        // First pass: direct abstract references per numId.
        var direct = new Dictionary<ulong, (string AbsId, XmlElement Num)>();
        foreach (var num in root.FindAll(Ns.W, "num"))
        {
            if (num.Attr(Ns.W, "numId") is not { } raw
                || !ulong.TryParse(raw, CultureInfo.InvariantCulture, out var numId)) continue;
            if (num.Find(Ns.W, "abstractNumId")?.Attr(Ns.W, "val") is not { } absId) continue;
            direct[numId] = (absId, num);
        }

        var numbering = new Numbering();
        foreach (var (numId, (absId, numElem)) in direct)
        {
            if (ResolveAbstract(absId, abstracts, direct, styleNumId) is not { } abs)
            {
                Log.Warn($"numbering instance {numId} references unknown abstract {PathResolver.DebugQuote(absId)}");
                continue;
            }
            var levels = (LevelDef[])abs.Levels.Clone();
            var pstyles = (string?[])abs.Pstyles.Clone();
            foreach (var over in numElem.FindAll(Ns.W, "lvlOverride"))
            {
                int ilvl = over.Attr(Ns.W, "ilvl") is { } v && uint.TryParse(v, CultureInfo.InvariantCulture, out var n)
                    ? (int)Math.Min(n, int.MaxValue)
                    : 0;
                if (ilvl >= Levels) continue;
                // A nested w:lvl replaces the level wholesale; startOverride is
                // applied last so it survives the replacement.
                if (over.Find(Ns.W, "lvl") is { } lvl)
                {
                    levels[ilvl] = ParseLevel(lvl);
                    pstyles[ilvl] = LevelPstyle(lvl);
                }
                if (ParseStart(over.Find(Ns.W, "startOverride")?.Attr(Ns.W, "val")) is { } start)
                    levels[ilvl] = levels[ilvl] with { Start = start };
            }
            numbering._instances[numId] = new Instance(levels, pstyles);
        }
        return numbering;
    }

    /// Resolve an abstract definition, following numStyleLink indirection:
    /// abstract -> numbering style -> that style's numId -> its abstract.
    private static AbstractNum? ResolveAbstract(
        string absId,
        Dictionary<string, AbstractNum> abstracts,
        Dictionary<ulong, (string AbsId, XmlElement Num)> direct,
        Func<string, ulong?> styleNumId)
    {
        var seen = new List<string>();
        string current = absId;
        while (true)
        {
            if (seen.Contains(current))
                throw ConvertException.Malformed(
                    $"numbering indirection cycle at abstract {PathResolver.DebugQuote(current)}");
            seen.Add(current);
            if (!abstracts.TryGetValue(current, out var abs)) return null;
            if (abs.NumStyleLink is not { } styleId) return abs;
            if (styleNumId(styleId) is { } numId && direct.TryGetValue(numId, out var next))
                current = next.AbsId;
            else
                return abs;
        }
    }

    private static string? LevelPstyle(XmlElement lvl) => lvl.Find(Ns.W, "pStyle")?.Attr(Ns.W, "val");

    /// ST_DecimalNumber is xsd:int; values are clamped to the non-negative
    /// range so untrusted starting values can never overflow counters.
    private static ulong? ParseStart(string? v) =>
        v is not null && long.TryParse(v, CultureInfo.InvariantCulture, out var n)
            ? (ulong)Math.Clamp(n, 0, int.MaxValue)
            : null;

    private static LevelDef ParseLevel(XmlElement lvl)
    {
        var fmt = lvl.Find(Ns.W, "numFmt")?.Attr(Ns.W, "val") ?? "bullet";
        MarkerKind? marker = fmt switch
        {
            "none" => null,
            "bullet" => MarkerKind.Bullet,
            "lowerLetter" => MarkerKind.LowerAlpha,
            "upperLetter" => MarkerKind.UpperAlpha,
            "lowerRoman" => MarkerKind.LowerRoman,
            "upperRoman" => MarkerKind.UpperRoman,
            _ => MarkerKind.Decimal,
        };
        var start = ParseStart(lvl.Find(Ns.W, "start")?.Attr(Ns.W, "val")) ?? 1;
        uint? restart = lvl.Find(Ns.W, "lvlRestart")?.Attr(Ns.W, "val") is { } r
            && uint.TryParse(r, CultureInfo.InvariantCulture, out var rn)
            ? rn
            : null;
        // The number text pattern applies to ordered levels; bullet lvlText is
        // the glyph itself, not a pattern.
        List<NumberText> text = [];
        if (marker is { } m && m.Ordered() && lvl.Find(Ns.W, "lvlText")?.Attr(Ns.W, "val") is { } lvlText)
            text = SharedNumbering.ParsePercentPattern(lvlText);
        return new LevelDef
        {
            Marker = marker,
            Start = start,
            Restart = restart,
            Pattern = new NumberPattern { Text = text, Legal = Styles.OnOff(lvl, "isLgl") == true },
        };
    }
}

/// Document-order numbering state: one counter array per instance, shared
/// across interruptions so continuation works, with lvlRestart semantics.
public sealed class Counters
{
    private readonly Dictionary<ulong, InstanceState> _state = [];

    private sealed class InstanceState
    {
        public readonly ulong[] Value = new ulong[Numbering.Levels];
        public readonly bool[] Initialized = new bool[Numbering.Levels];
        public readonly bool[] RestartPending = new bool[Numbering.Levels];
    }

    /// Advance the counter for a paragraph at (numId, ilvl) and return its
    /// effective number plus, when the level's number text is not reproducible
    /// from the marker kind alone, the composite label.
    public (ulong Value, string? Label) Next(ulong numId, int ilvl, Instance instance)
    {
        ilvl = Math.Min(ilvl, Numbering.Levels - 1);
        if (!_state.TryGetValue(numId, out var state))
        {
            state = new InstanceState();
            _state[numId] = state;
        }
        var def = instance.Levels[ilvl];
        if (!state.Initialized[ilvl] || state.RestartPending[ilvl])
        {
            state.Value[ilvl] = def.Start;
            state.Initialized[ilvl] = true;
            state.RestartPending[ilvl] = false;
        }
        else if (state.Value[ilvl] < ulong.MaxValue)
        {
            state.Value[ilvl]++;
        }
        // Using level ilvl schedules restarts for deeper levels according to
        // their lvlRestart settings.
        for (int deeper = ilvl + 1; deeper < Numbering.Levels; deeper++)
        {
            var restart = instance.Levels[deeper].Restart;
            if (restart is null || (restart.Value != 0 && ilvl < restart.Value))
                state.RestartPending[deeper] = true;
        }
        var value = state.Value[ilvl];
        string? label = null;
        if (def.Marker is { } marker)
        {
            label = SharedNumbering.CompositeLabel(
                def.Pattern,
                marker,
                value,
                l => instance.Levels[Math.Min(l, Numbering.Levels - 1)].Marker ?? MarkerKind.Decimal,
                l =>
                {
                    l = Math.Min(l, Numbering.Levels - 1);
                    return state.Initialized[l] && !state.RestartPending[l] ? state.Value[l] : instance.Levels[l].Start;
                });
        }
        return (value, label);
    }
}
