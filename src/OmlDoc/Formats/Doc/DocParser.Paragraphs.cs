using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

internal static partial class DocParser
{
    internal sealed class Counters
    {
        /// Numbering state keyed by list identity (`lsid`): every LFO
        /// referencing the same list continues its sequence.
        private readonly Dictionary<uint, (ulong[] Values, bool[] Started)> _state = [];
        /// (ilfo, level) pairs whose first-use start-at override has fired.
        private readonly HashSet<(ushort Ilfo, int Level)> _overridden = [];

        /// Advance the sequence for a paragraph numbered by (ilfo, level) and
        /// return its effective number plus, when the level's number text is
        /// not reproducible from the marker kind alone, the composite label.
        public (ulong Number, string? Label) Next(ushort ilfo, ListDef list, int level)
        {
            level = Math.Min(level, Lists.Levels - 1);
            var def = list.Levels[level];
            bool firstUse = _overridden.Add((ilfo, level));
            if (!_state.TryGetValue(list.Lsid, out var state))
            {
                state = (new ulong[Lists.Levels], new bool[Lists.Levels]);
                _state[list.Lsid] = state;
            }
            var (values, started) = state;
            ulong value;
            // An LFO start-at override restarts the shared sequence at its
            // value the first time that LFO numbers this level.
            if (list.StartOverride[level] is { } s && firstUse) value = s;
            else if (started[level]) value = values[level] == ulong.MaxValue ? ulong.MaxValue : values[level] + 1;
            else value = def.Start;
            values[level] = value;
            started[level] = true;
            // Using this level restarts deeper levels according to their own
            // restart rules (fNoRestart/ilvlRestartLim).
            for (int deeper = level + 1; deeper < list.Levels.Length; deeper++)
            {
                bool triggered = list.Levels[deeper].Restart is not { } lim || (uint)level < lim;
                if (triggered) started[deeper] = false;
            }
            return (value, CompositeLabel(list, values, started, level));
        }
    }

    /// Render a level's number text against the current sequence values; null
    /// when it matches the default label the renderer produces anyway.
    private static string? CompositeLabel(ListDef list, ulong[] values, bool[] started, int level)
    {
        var def = list.Levels[level];
        if (def.Marker is not { } marker) return null;
        return Numbering.CompositeLabel(
            def.Pattern,
            marker,
            values[level],
            l => list.Levels[Math.Min(l, Lists.Levels - 1)].Marker ?? MarkerKind.Decimal,
            l =>
            {
                int k = Math.Min(l, Lists.Levels - 1);
                return started[k] ? values[k] : list.Levels[k].Start;
            });
    }

    /// A paragraph's resolved properties: the style chain's contribution
    /// merged with the PAPX and any piece `Prm`.
    private sealed class EffectivePap
    {
        public ushort Istd;
        public PapDelta Effective = new();
    }

    private sealed class ParaBuilder
    {
        private readonly List<Inline> _inlines = [];
        private readonly List<FieldFrame> _fields = [];
        private readonly StringBuilder _text = new();
        private Style _style = Style.Plain;

        private void FlushText()
        {
            if (_text.Length == 0) return;
            string text = _text.ToString();
            _text.Clear();
            var inline = new Inline.Text(text, _style);
            PushToTarget(inline);
        }

        private void PushToTarget(Inline inline)
        {
            if (_fields.Count > 0)
            {
                var f = _fields[^1];
                if (!f.InResult) f.Instr += Inline.ToPlainText([inline]);
                else f.Inlines.Add(inline);
            }
            else
            {
                _inlines.Add(inline);
            }
        }

        public void PushChar(Rune c, Style style)
        {
            if (style != _style)
            {
                FlushText();
                _style = style;
            }
            if (c.Value <= 0xFFFF) _text.Append((char)c.Value);
            else _text.Append(c);
        }

        public void PushInline(Inline inline)
        {
            FlushText();
            if (_fields.Count > 0)
            {
                var f = _fields[^1];
                if (f.InResult) f.Inlines.Add(inline);
            }
            else
            {
                _inlines.Add(inline);
            }
        }

        public void FieldBegin()
        {
            FlushText();
            _fields.Add(new FieldFrame());
        }

        public void FieldSeparate()
        {
            FlushText();
            if (_fields.Count > 0) _fields[^1].InResult = true;
        }

        public void FieldEnd()
        {
            FlushText();
            if (_fields.Count == 0) return;
            var frame = _fields[^1];
            _fields.RemoveAt(_fields.Count - 1);
            foreach (var inline in Fields.FieldResult(frame.Instr, frame.Inlines))
            {
                if (_fields.Count > 0)
                {
                    var f = _fields[^1];
                    if (f.InResult) f.Inlines.Add(inline);
                }
                else
                {
                    _inlines.Add(inline);
                }
            }
        }

        public List<Inline> Finish()
        {
            FlushText();
            while (_fields.Count > 0) FieldEnd();
            return _inlines;
        }
    }
}
