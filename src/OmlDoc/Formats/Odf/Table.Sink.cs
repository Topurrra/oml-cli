using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfTable
{
    /// Builds each sheet's grid from rows as the XML parser hands them off, in document order,
    /// with the same rules as the tree walk: the sheet's rows never exist as one tree, so memory
    /// follows the grid, not the XML.
    internal sealed class SheetRowSink(OdfCtx ctx, Action<XmlElement> collectStyles) : XmlSubtreeSink
    {
        private readonly Dictionary<XmlElement, TableState?> _tables = new(ReferenceEqualityComparer.Instance);
        private bool _stylesCollected;

        public override bool Detach(List<XmlElement> open, XmlElement elem)
        {
            if (!elem.Is(Ns.Table, "table-row")) return false;
            int t = TableIndex(open);
            return t >= 1 && open[t - 1].Is(Ns.Office, "spreadsheet");
        }

        public override void Closed(List<XmlElement> open, XmlElement row)
        {
            int t = TableIndex(open);
            for (int i = t + 1; i < open.Count; i++)
            {
                // The tree walk only descends through row containers.
                if (open[i].Ns != Ns.Table
                    || open[i].Local is not ("table-header-rows" or "table-rows" or "table-row-group"))
                    return;
            }
            var table = open[t];
            if (!_tables.TryGetValue(table, out var state))
            {
                state = Begin(open, table);
                _tables[table] = state;
            }
            if (state is null) return;

            // Rows under a table-header-rows that is a direct child of the table set the header
            // count once that container ends, as the tree walk does.
            XmlElement? region =
                t + 1 < open.Count && open[t + 1].Is(Ns.Table, "table-header-rows") ? open[t + 1] : null;
            if (state.HeaderRegion is not null && !ReferenceEquals(region, state.HeaderRegion)) EndHeaderRegion(state);
            if (region is not null && state.HeaderRegion is null)
            {
                state.HeaderRegion = region;
                state.HeaderRegionStart = state.RowsEmitted;
            }
            WalkRow(row, ctx, state);
        }

        /// The finished rows of a sheet table, or null when no row of it was handed off.
        public TableState? Take(XmlElement table) =>
            _tables.Remove(table, out var state) ? state : null;

        private TableState? Begin(List<XmlElement> open, XmlElement table)
        {
            if (!_stylesCollected)
            {
                // Automatic styles precede the body, so the open document root already holds them.
                collectStyles(open[0]);
                _stylesCollected = true;
            }
            // A sheet the tree walk would leave out is not read at all.
            bool checkHidden = ctx.Options.IncludeHidden || ctx.Options.EmitHiddenNotice;
            if (checkHidden && !ctx.Options.IncludeHidden
                && ctx.Styles.IsTableHidden(table.Attr(Ns.Table, "style-name")))
                return null;
            var state = new TableState { Checkboxes = ReadCheckboxes(table), Sheet = true };
            CollectHiddenCols(table, state);
            return state;
        }

        private static int TableIndex(List<XmlElement> open)
        {
            for (int i = open.Count - 1; i >= 0; i--)
                if (open[i].Is(Ns.Table, "table")) return i;
            return -1;
        }
    }
}
