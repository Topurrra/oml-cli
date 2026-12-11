using System.Globalization;
using System.Text;

namespace OmlCli.Memory;

// One memory record as oml's commands, hooks and the learn report see it. The store is the user's OmlMemory
// (src\OmlMemory): .oml/memory/memory.wal, a variable-length append-only SHA-256 hash chain; MemStore (MemoryStore.cs)
// turns its records into these. The fixed-width memory.log of 2.2.2 and earlier (850 bytes a record) is read once, on
// the first open, and kept untouched as a backup. The limits below are the limits of `oml memory add` (one fact per
// record, a record that fits a line of the old file): a record is refused over them, never cut.
sealed class MemRecord
{
    public int Seq;
    public string Ts = "", Kind = "", Src = "", Method = "", Module = "", Hash = "", Text = "", Why = "";
    public int Conf = 80;
    public int Sup = -1;                  // the record this one replaces or retracts; -1 = none
    public string[] Tags = [], Elements = [];
    public DateTime? From, Until;         // valid-time window [From, Until); null = open
    public string Id => Seq.ToString(CultureInfo.InvariantCulture);
}

static class MemoryFormat
{
    // Bytes (UTF-8) of each field of a new record.
    public const int TextMax = 300, WhyMax = 200, TagsMax = 48, ModuleMax = 40, ElementsMax = 120, SrcMax = 16;

    public static readonly string[] Kinds = ["fact", "decision", "pref", "trap", "log", "glossary", "answer"];
    public const string Retract = "retract";

    static readonly UTF8Encoding Strict = new(false, true);

    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    public static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // Text of a record: one line, no control characters, single spaces. The text is data, so it must not break the
    // line.
    public static string Sanitize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) sb.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static int Bytes(string s) => Strict.GetByteCount(s);
}
