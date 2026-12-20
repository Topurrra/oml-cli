using OmlCli.Cli;
using static OmlCli.Memory.MemoryLinks;

namespace OmlCli.Memory;

static partial class MemoryCommand
{
    static MemRecord CheckedSource(MemStore store, int id, string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision)) throw new CommandException("Supply each record's revision.", 2);
        var record = store.RequireCurrent(id, revision);
        if (MemoryRetention.Archived(store).Contains(id))
            throw new CommandException($"Record {id} is archived.", 1);
        return record;
    }

    static int Revise(string[] args)
    {
        var o = Parse(args, ["--dir", "--revision", "--why", "--src"], []);
        var text = MemoryFormat.Sanitize(string.Join(" ", o.Words.Skip(1)));
        var why = MemoryFormat.Sanitize(o.Get("--why") ?? "");
        var src = MemoryFormat.Sanitize(o.Get("--src") ?? "agent").Replace(" ", "-").Replace(",", "-");
        if (text.Length == 0 || why.Length == 0 || src.Length == 0)
            throw new CommandException("Usage: oml memory revise <id> <text> --revision <revision> --why <reason>", 2);
        var store = OpenStore(Where(o).Folder);
        return store.WithWriteLock(() =>
        {
            var r = CheckedSource(store, ParseId(o.Words[0]), o.Get("--revision"));
            CheckFields(text, why, Opt(r.Module), r.Elements, r.Tags, src);
            var result = store.Add(text, r.Kind, r.Module, r.Elements, r.Tags, why, r.Seq, r.Conf, src, r.From, r.Until);
            var next = MemStore.Of(result.Record);
            Print(new
            {
                id = next.Seq,
                superseded = r.Seq,
                logicalId = store.LogicalId(next),
                revision = store.Revision(next)
            });
            return 0;
        });
    }

    static int Link(string[] args)
    {
        var o = Parse(args, ["--dir", "--revision", "--target-revision", "--why"], ["--remove", "--confirm"]);
        var remove = o.Has("--remove");
        var confirm = o.Has("--confirm");
        var why = MemoryFormat.Sanitize(o.Get("--why") ?? "");
        if (o.Words.Count != 3 || !RelationKnown(o.Words[1]) || remove && confirm
            || string.IsNullOrWhiteSpace(o.Get("--revision")) || string.IsNullOrWhiteSpace(o.Get("--target-revision")))
            throw new CommandException("Use memory link <id> <relation> <target> --revision <ref> "
                + "--target-revision <ref> [--confirm --why <reason> | --remove]. Both records must share a module.", 2);
        if (confirm && why.Length == 0) throw new CommandException("--confirm requires --why with verification.", 2);
        CheckFields("", why, null, [], [], "");
        var from = ParseId(o.Words[0]);
        var to = ParseId(o.Words[2]);
        if (from == to) throw new CommandException("A record cannot be linked to itself.", 2);
        var relation = o.Words[1];
        var store = OpenStore(Where(o).Folder);
        return store.WithWriteLock(() =>
        {
            var links = ReadLinks(store);
            var matches = links.Where(e => e.From.Id == from && e.To.Id == to && e.Relation == relation
                && e.From.Revision == o.Get("--revision") && e.To.Revision == o.Get("--target-revision")).ToArray();
            if (matches.Length > 1) throw new CommandException("Ambiguous link revisions.", 1);
            var existing = matches.SingleOrDefault();
            if (remove)
            {
                // A superseded or expired endpoint must not prevent removal of the old edge.
                if (existing is null) throw new CommandException("No link matches both supplied revisions.", 1);
                links.Remove(existing);
            }
            else
            {
                var a = CheckedSource(store, from, o.Get("--revision"));
                var b = CheckedSource(store, to, o.Get("--target-revision"));
                if (!a.Module.Equals(b.Module, StringComparison.OrdinalIgnoreCase))
                    throw new CommandException("Memory links require both records in the same module or both global.", 2);
                var edge = new Edge(Reference(store, a), Reference(store, b), relation, confirm, why, MemoryFormat.Now());
                if (existing is not null && (existing with { At = edge.At }) != edge)
                    throw new CommandException("Remove the existing link before changing its confirmation or reason.", 1);
                if (Supports(edge) && Circular(links, edge))
                    throw new CommandException("Confirmed support cannot form a cycle.", 1);
                if (existing is null) links.Add(edge);
            }
            var changed = remove || existing is null;
            if (changed) SaveLinks(store, links);
            Print(new
            {
                from,
                to,
                relation,
                changed,
                removed = remove,
                confirmed = confirm,
                attestation = confirm ? "Caller confirmed this link. Verify the source before relying on it." : null
            });
            return 0;
        });
    }
}
