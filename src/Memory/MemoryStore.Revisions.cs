using OmlCli.Cli;

namespace OmlCli.Memory;

sealed partial class MemStore
{
    // OpenEngine and Dispose own the same lock. Hold it across the check and the
    // append or sidecar replacement, including when an old client edits the WAL.
    public T WithWriteLock<T>(Func<T> body)
    {
        _ = Wal;
        engineLock ??= TakeLock(EngineLockPath);
        Invalidate();
        RequireReadableHeader();
        return body();
    }

    public string Revision(MemRecord record) => record.Hash.Length != 0 ? record.Hash
        : ReadAt(record.Seq)?.Hash ?? throw new CommandException("Missing memory revision.", 1);

    public string LogicalId(MemRecord record)
    {
        while (record.Sup >= 0)
        {
            if (record.Sup >= record.Seq || ReadAt(record.Sup) is not { } previous
                || previous.Kind == MemoryFormat.Retract)
                throw new CommandException("Incomplete memory history. Run 'oml memory doctor'.", 1);
            record = previous;
        }
        return Revision(record);
    }

    public MemRecord RequireCurrent(int id, string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision))
            throw new CommandException($"Use --revision from 'oml memory show {id}'.", 2);
        var scan = Scan();
        if (scan.Problems.Count != 0 || scan.TailBytes != 0)
            throw new CommandException("The memory log is damaged or incomplete. Run 'oml memory doctor'.", 1);
        var now = DateTime.UtcNow;
        if (ReadAt(id) is not { } record || record.Kind == MemoryFormat.Retract || revision != Revision(record)
            || record.From > now || record.Until <= now || scan.Records.Any(r => r.Sup == id))
            throw new CommandException($"Record {id} is missing, inactive or changed. Check its history.", 1);
        _ = LogicalId(record);
        return record;
    }
}
