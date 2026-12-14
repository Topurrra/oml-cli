using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

/// <summary>
/// Fixed-width 850-byte SHA-256 hash-chained log record layout (100% compatible with legacy memory.log files).
/// </summary>
public static class LegacyLogFormat
{
    public const int TextMax = 300;
    public const int WhyMax = 200;

    private const int WSeq = 8;
    private const int WTs = 20;
    private const int WKind = 8;
    private const int WConf = 3;
    private const int WSup = 8;
    private const int WSrc = 16;
    private const int WMethod = 8;
    private const int WTags = 48;
    private const int WDate = 20;
    private const int WScope = 40;
    private const int WEntities = 120;
    private const int WHash = 16;

    public const int TagsMax = WTags;
    public const int ScopeMax = WScope;
    public const int EntitiesMax = WEntities;
    public const int SrcMax = WSrc;

    private const int OSeq = 0;
    private const int OTs = OSeq + WSeq + 1;
    private const int OKind = OTs + WTs + 1;
    private const int OConf = OKind + WKind + 1;
    private const int OSup = OConf + WConf + 1;
    private const int OSrc = OSup + WSup + 1;
    private const int OMethod = OSrc + WSrc + 1;
    private const int OTags = OMethod + WMethod + 1;
    private const int OFrom = OTags + WTags + 1;
    private const int OUntil = OFrom + WDate + 1;
    private const int OScope = OUntil + WDate + 1;
    private const int OEntities = OScope + WScope + 1;
    private const int BodyLen = OEntities + WEntities;
    private const int OHash = BodyLen + 1;
    private const int OText = OHash + WHash + 1;

    public const int RecordBytes = OText + TextMax + 1 + WhyMax + 1; // 850 bytes
    public const string NoHash = "0000000000000000";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string NowIso() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    public static string FormatIso(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // Fast path: when no character needs replacing and the spacing is already canonical (no leading, trailing
        // or double spaces), the rebuild below returns an equal string, so the input can be returned as is: one
        // scan, zero allocations, on the overwhelmingly common clean text.
        var canonical = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsSurrogate(c) || c is >= '\ufdd0' and <= '\ufdef' || c is '\ufffe' or '\uffff' ||
                char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                canonical = false;
                break;
            }

            if (c == ' ' && (i == 0 || i == text.Length - 1 || text[i - 1] == ' '))
            {
                canonical = false;
                break;
            }
        }

        if (canonical) return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var cp = char.ConvertToUtf32(c, text[i + 1]);
                if ((cp & 0xFFFE) == 0xFFFE) sb.Append('\ufffd'); else sb.Append(c).Append(text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(c) || c is >= '\ufdd0' and <= '\ufdef' || c is '\ufffe' or '\uffff')
            {
                // Lone surrogates and noncharacters are not valid text: they crash strict UTF-8 and the embedder's ICU
                // normalizer.
                sb.Append('\ufffd');
            }
            else
            {
                sb.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
            }
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static int ByteCount(string s) => StrictUtf8.GetByteCount(s);

    private static void Put(byte[] buf, int offset, int width, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        var n = Math.Min(bytes.Length, width);
        while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80) n--;
        Array.Fill(buf, (byte)' ', offset, width);
        Array.Copy(bytes, 0, buf, offset, n);
    }

    public static string ChainHash(string previous, ReadOnlySpan<byte> body, ReadOnlySpan<byte> textRegion)
    {
        var all = new byte[previous.Length + body.Length + textRegion.Length];
        Encoding.ASCII.GetBytes(previous, all);
        body.CopyTo(all.AsSpan(previous.Length));
        textRegion.CopyTo(all.AsSpan(previous.Length + body.Length));
        return Convert.ToHexString(SHA256.HashData(all).AsSpan(0, 8)).ToLowerInvariant();
    }

    public static byte[] Pack(MemoryRecord r, string previousHash)
    {
        if (ByteCount(r.Text) > TextMax || ByteCount(r.Why) > WhyMax)
        {
            throw new InvalidOperationException($"Text or why exceeds legacy log limits ({TextMax} / {WhyMax} bytes).");
        }

        var buf = new byte[RecordBytes];
        Array.Fill(buf, (byte)' ');
        Put(buf, OSeq, WSeq, r.Seq.ToString("D8", CultureInfo.InvariantCulture));
        Put(buf, OTs, WTs, r.TimestampUtc);
        Put(buf, OKind, WKind, r.Kind);
        Put(buf, OConf, WConf, Math.Clamp(r.Confidence, 0, 100).ToString("D3", CultureInfo.InvariantCulture));
        Put(buf, OSup, WSup, r.Supersedes < 0 ? "-" : r.Supersedes.ToString(CultureInfo.InvariantCulture));
        Put(buf, OSrc, WSrc, r.Source);
        Put(buf, OMethod, WMethod, r.Method);
        Put(buf, OTags, WTags, string.Join(',', r.Tags));
        Put(buf, OFrom, WDate, r.ValidFrom is { } f ? FormatIso(f) : "-");
        Put(buf, OUntil, WDate, r.ValidUntil is { } u ? FormatIso(u) : "-");
        Put(buf, OScope, WScope, r.Scope);
        Put(buf, OEntities, WEntities, string.Join(',', r.Entities));

        var region = StrictUtf8.GetBytes(r.Text + "\t" + r.Why);
        var hash = ChainHash(previousHash, buf.AsSpan(0, BodyLen), region);
        r.Hash = hash;
        Put(buf, OHash, WHash, hash);
        Array.Copy(region, 0, buf, OText, region.Length);
        buf[RecordBytes - 1] = (byte)'\n';
        return buf;
    }

    public static MemoryRecord? Unpack(byte[] buf, int start, out string error)
    {
        error = "";
        if (start + RecordBytes > buf.Length)
        {
            error = "incomplete line";
            return null;
        }

        var line = buf.AsSpan(start, RecordBytes);
        if (line[^1] != (byte)'\n')
        {
            error = "the line does not end where a record ends (a record was cut or its length changed)";
            return null;
        }

        ReadOnlySpan<int> gaps =
            [OTs, OKind, OConf, OSup, OSrc, OMethod, OTags, OFrom, OUntil, OScope, OEntities, OHash, OText];
        foreach (var gap in gaps)
        {
            if (line[gap - 1] != (byte)' ')
            {
                error = "the fields are not where a record has them (a record was edited or its length changed)";
                return null;
            }
        }

        try
        {
            string F(int o, int w) => StrictUtf8.GetString(buf, start + o, w).TrimEnd(' ');

            if (!int.TryParse(F(OSeq, WSeq), NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
            {
                error = "the record number is not a number";
                return null;
            }

            if (!int.TryParse(F(OConf, WConf), NumberStyles.None, CultureInfo.InvariantCulture, out var conf))
            {
                error = "conf is not a number";
                return null;
            }

            var supText = F(OSup, WSup);
            var sup = -1;
            if (supText != "-" && !int.TryParse(supText, NumberStyles.None, CultureInfo.InvariantCulture, out sup))
            {
                error = "sup is not a record number";
                return null;
            }

            DateTime? ParseDate(string text) => text == "-"
                ? null
                : DateTime.TryParseExact(
                    text,
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var d)
                    ? d
                    : throw new FormatException();

            var region = StrictUtf8.GetString(line.Slice(OText, TextMax + 1 + WhyMax)).TrimEnd(' ');
            var tab = region.IndexOf('\t');
            if (tab < 0)
            {
                error = "the text and why are not separated";
                return null;
            }

            return new MemoryRecord
            {
                Seq = seq,
                TimestampUtc = F(OTs, WTs),
                Kind = F(OKind, WKind),
                Confidence = conf,
                Supersedes = sup,
                Source = F(OSrc, WSrc),
                Method = F(OMethod, WMethod),
                Tags = SplitCsv(F(OTags, WTags)),
                ValidFrom = ParseDate(F(OFrom, WDate)),
                ValidUntil = ParseDate(F(OUntil, WDate)),
                Scope = F(OScope, WScope),
                ScopeTier = MemoryScopeTier.Project,
                Entities = SplitCsv(F(OEntities, WEntities)),
                Hash = F(OHash, WHash),
                Text = region[..tab],
                Why = region[(tab + 1)..],
            };
        }
        catch (Exception e) when (e is DecoderFallbackException or FormatException)
        {
            error = "a field holds bytes that are not valid text or a valid date";
            return null;
        }
    }

    private static string[] SplitCsv(string s) =>
        s.Length == 0 ? [] : s.Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static string? RawHash(byte[] buf, int start)
    {
        if (start + RecordBytes > buf.Length) return null;
        var field = Encoding.ASCII.GetString(buf, start + OHash, WHash);
        return field.All(Uri.IsHexDigit) ? field : null;
    }

    public static string Recompute(string previous, byte[] buf, int start)
    {
        var line = buf.AsSpan(start, RecordBytes);
        var region = line.Slice(OText, TextMax + 1 + WhyMax);
        var end = region.Length;
        while (end > 0 && region[end - 1] == (byte)' ') end--;
        return ChainHash(previous, line[..BodyLen], region[..end]);
    }
}
