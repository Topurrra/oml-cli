using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Email;

/// Pure managed Outlook .msg (OLE2 CFB + MAPI property streams) parser.
internal static class MsgParser
{
    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        OpenMcdf.RootStorage ole;
        try
        {
            ole = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
        }
        catch (Exception e)
        {
            throw ConvertException.Malformed($"not a readable MSG container: {Binary.CfbFatError(bytes) ?? e.Message}");
        }

        using (ole)
        {
            string? subject = ReadMapiString(ole, "0037");
            string? senderName = ReadMapiString(ole, "0C1A");
            string? senderEmail = ReadMapiString(ole, "0C1F") ?? ReadMapiString(ole, "5D01");
            string? from = FormatSender(senderName, senderEmail);
            string? to = ReadMapiString(ole, "0E04") ?? ReadRecipients(ole);
            string? cc = ReadMapiString(ole, "0E03");

            string? htmlBody = ReadHtmlBody(ole);
            string? plainBody = ReadMapiString(ole, "1000");

            var assets = new AssetSink();
            var attachments = new List<(string Name, string MimeType, int Size)>();
            ReadAttachments(ole, assets, attachments);

            if (subject is null && from is null && htmlBody is null && plainBody is null && attachments.Count == 0)
            {
                throw ConvertException.Malformed("MSG container has no readable MAPI properties");
            }

            var htmlList = string.IsNullOrWhiteSpace(htmlBody) ? new List<string>() : [htmlBody];
            var plainList = string.IsNullOrWhiteSpace(plainBody) ? new List<string>() : [plainBody];
            var blocks = EmlParser.BuildEmailHeaderBlocks(subject, from, to, cc, null);
            EmlParser.AppendBodyAndAttachments(blocks, htmlList, plainList, attachments, opts);

            return new Document
            {
                Metadata = Metadata.FromFields(subject, from, null, null, null),
                Blocks = blocks,
                Assets = assets.Assets,
            };
        }
    }

    private static string? FormatSender(string? name, string? email)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Equals(name, StringComparison.OrdinalIgnoreCase))
            return name.Trim();
        return $"{name.Trim()} <{email.Trim()}>";
    }

    private static string? ReadMapiString(OpenMcdf.Storage storage, string propIdHex)
    {
        if (ReadStream(storage, $"__substg1.0_{propIdHex}001F") is { } uBytes)
        {
            string s = Text.CleanText(Encoding.Unicode.GetString(uBytes)).TrimEnd('\0').Trim();
            if (s.Length > 0) return s;
        }
        if (ReadStream(storage, $"__substg1.0_{propIdHex}001E") is { } aBytes)
        {
            string s = Text.CleanText(Csv.CsvParser.Decode(aBytes)).TrimEnd('\0').Trim();
            if (s.Length > 0) return s;
        }
        return null;
    }

    private static string? ReadHtmlBody(OpenMcdf.Storage root)
    {
        if (ReadStream(root, "__substg1.0_10130102") is { } bin)
        {
            string s = Text.CleanText(Csv.CsvParser.Decode(bin)).TrimEnd('\0').Trim();
            if (s.Length > 0) return s;
        }
        return ReadMapiString(root, "1013");
    }

    private static string? ReadRecipients(OpenMcdf.Storage root)
    {
        var list = new List<string>();
        foreach (var entry in root.EnumerateEntries())
        {
            if (entry.Type != OpenMcdf.EntryType.Storage) continue;
            if (!entry.Name.StartsWith("__recip_version1.0_", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var sub = root.OpenStorage(entry.Name);
                string? name = ReadMapiString(sub, "3001");
                string? addr = ReadMapiString(sub, "3003") ?? ReadMapiString(sub, "39FE");
                string? disp = FormatSender(name, addr);
                if (!string.IsNullOrEmpty(disp)) list.Add(disp);
            }
            catch (Exception) { } // a damaged recipient storage must not hide the others
        }
        return list.Count == 0 ? null : string.Join(", ", list);
    }

    private static void ReadAttachments(
        OpenMcdf.Storage root, AssetSink assets, List<(string Name, string MimeType, int Size)> attachments)
    {
        foreach (var entry in root.EnumerateEntries())
        {
            if (entry.Type != OpenMcdf.EntryType.Storage) continue;
            if (!entry.Name.StartsWith("__attach_version1.0_", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var sub = root.OpenStorage(entry.Name);
                byte[]? data = ReadStream(sub, "__substg1.0_37010102");
                if (data is null || data.Length == 0) continue;
                string name = ReadMapiString(sub, "3707")
                    ?? ReadMapiString(sub, "3704")
                    ?? $"attachment_{attachments.Count + 1}.bin";
                string mime = ReadMapiString(sub, "370E") ?? Assets.MediaTypeFor(name);
                assets.Add(mime, name, data);
                attachments.Add((name, mime, data.Length));
            }
            catch (Exception) { } // a damaged attachment storage must not hide the others
        }
    }

    private static byte[]? ReadStream(OpenMcdf.Storage storage, string streamName)
    {
        try
        {
            if (!storage.TryGetEntryInfo(streamName, out var info) || info.Type != OpenMcdf.EntryType.Stream)
                return null;
            using var s = storage.OpenStream(streamName);
            ulong len = (ulong)s.Length;
            if (len > Limits.MaxTotalBytes)
                throw ConvertException.ResourceLimit("max_total_bytes", $"{streamName} exceeds budget");
            // The declared length is only an upper bound: a few-KB container can declare a stream of hundreds of MB,
            // so memory grows with the bytes the sector chain really yields.
            var output = new MemoryStream((int)Math.Min(len, 81920));
            var chunk = new byte[(int)Math.Min(len, 81920)];
            ulong read = 0;
            while (read < len)
            {
                int n = s.Read(chunk, 0, (int)Math.Min((ulong)chunk.Length, len - read));
                if (n == 0) break;
                output.Write(chunk, 0, n);
                read += (ulong)n;
            }
            return output.ToArray();
        }
        catch (Exception e) when (e is not ConvertException)
        {
            // A damaged stream reads as absent; the resource-limit error above still propagates.
            return null;
        }
    }
}
