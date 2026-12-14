using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmlCodeMode.Records;

public enum LogDurability
{
    /// <summary>
    /// Writes to an open buffered FileStream and fsyncs on pass/checkpoint transitions (start, pause, approve, reject,
    /// error, finish, dispose). </summary>
    Buffered = 0,

    /// <summary>
    /// Calls OS flush-to-disk on every single appended entry.
    /// </summary>
    FsyncEveryEntry = 1,
}

public sealed class LogEntry
{
    public int Index { get; set; }
    public int? Seq { get; set; }
    public string Kind { get; set; } = "";
    public string TimestampUtc { get; set; } = "";
    public string? Code { get; set; }
    public string? Tool { get; set; }
    public string? ArgsJson { get; set; }
    public string? ResultJson { get; set; }
    public string? Text { get; set; }
    public string? ErrorType { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Actor { get; set; }
    public string? Rule { get; set; }
    public string[]? Tools { get; set; }
    public string? ExpiresUtc { get; set; }
    public string PrevHash { get; set; } = "0000000000000000";
    public string Hash { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy
    .CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LogEntry))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(OmlCodeMode.Skills.SkillInfo[]))]
[JsonSerializable(typeof(OmlCodeMode.Skills.SkillLoad))]
[JsonSerializable(typeof(OmlCodeMode.Skills.SkillRef))]
[JsonSerializable(typeof(OmlCodeMode.Skills.SkillDetail))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

/// <summary>
/// Tamper-evident SHA-256 hash-chained JSONL execution log stored under executions/&lt;executionId&gt;.jsonl.
/// Holds an open buffered write stream for high throughput and flushes cleanly at pass boundaries / Dispose.
/// </summary>
public sealed class ExecutionLog : IDisposable
{
    public const string GenesisHash = "0000000000000000";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public string ExecutionId { get; }
    public string FilePath { get; }

    private readonly LogDurability _durability;
    private readonly FileStream _stream;
    private string _prevHash;
    private int _nextIndex;
    private bool _disposed;

    private ExecutionLog(string executionId, string filePath, string prevHash, int nextIndex, LogDurability durability)
    {
        ExecutionId = executionId;
        FilePath = filePath;
        _prevHash = prevHash;
        _nextIndex = nextIndex;
        _durability = durability;
        _stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 16384);
    }

    public static string GenerateId()
    {
        Span<byte> rand = stackalloc byte[3];
        RandomNumberGenerator.Fill(rand);
        var ts = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        return $"ex_{ts}_{Convert.ToHexString(rand).ToLowerInvariant()}";
    }

    public static string ExecutionsDir(string dataDir) => Path.Combine(Path.GetFullPath(dataDir), "executions");

    public static ExecutionLog Create(
        string dataDir,
        string executionId,
        string code,
        string? agentName,
        LogDurability durability = LogDurability.Buffered,
        string? argsJson = null)
    {
        var dir = ExecutionsDir(dataDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, executionId + ".jsonl");
        var log = new ExecutionLog(executionId, path, GenesisHash, 0, durability);
        // The program's typed arguments ride in the start entry's ArgsJson (null when there are none), so they are
        // hash-chained.
        log.Append(new LogEntry
        {
            Kind = "start",
            Code = code,
            Actor = agentName,
            ArgsJson = argsJson,
        });
        return log;
    }

    public static ExecutionLog OpenExisting(string filePath, LogDurability durability = LogDurability.Buffered)
    {
        var id = Path.GetFileNameWithoutExtension(filePath);
        var entries = Load(filePath, out var problems);
        if (problems.Count > 0)
        {
            throw new InvalidDataException($"Execution log integrity failed: {problems[0]}");
        }

        var lastHash = entries.Count > 0 ? entries[^1].Hash : GenesisHash;
        return new ExecutionLog(id, filePath, lastHash, entries.Count, durability);
    }

    public LogEntry Append(LogEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        entry.Index = _nextIndex++;
        entry.TimestampUtc = string.IsNullOrEmpty(entry.TimestampUtc)
            ? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            : entry.TimestampUtc;
        entry.PrevHash = _prevHash;
        entry.Hash = ComputeHash(entry);
        _prevHash = entry.Hash;

        // One UTF-8 serialization straight to the stream: no intermediate string, the same bytes and hash.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, CoreJsonContext.Default.LogEntry);
        _stream.Write(bytes);
        _stream.WriteByte((byte)'\n');

        if (_durability == LogDurability.FsyncEveryEntry || IsCheckpointKind(entry.Kind))
        {
            _stream.Flush(flushToDisk: true);
        }

        return entry;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // Dispose must not throw

        _stream.Dispose();
    }

    private static bool IsCheckpointKind(string kind) =>
        kind is "start" or "pause" or "approve" or "pass" or "standing_approve" or "reject" or "error" or "finish";

    public static List<LogEntry> Load(string filePath, out List<string> problems)
    {
        problems = [];
        var list = new List<LogEntry>();
        if (!File.Exists(filePath))
        {
            problems.Add("Log file does not exist.");
            return list;
        }

        var prev = GenesisHash;
        var expectedIdx = 0;

        foreach (var rawLine in File.ReadLines(filePath, Utf8NoBom))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            LogEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize(rawLine, CoreJsonContext.Default.LogEntry);
            }
            catch (JsonException ex)
            {
                problems.Add($"Line {expectedIdx}: unreadable JSON ({ex.Message}).");
                break;
            }

            if (entry is null)
            {
                problems.Add($"Line {expectedIdx}: null entry.");
                break;
            }

            if (entry.Index != expectedIdx)
            {
                problems.Add($"Line {expectedIdx}: index mismatch (got {entry.Index}).");
                break;
            }

            if (!string.Equals(entry.PrevHash, prev, StringComparison.Ordinal))
            {
                problems.Add($"Line {expectedIdx}: prevHash mismatch.");
                break;
            }

            var want = ComputeHash(entry);
            if (!string.Equals(entry.Hash, want, StringComparison.Ordinal))
            {
                problems.Add($"Line {expectedIdx}: SHA-256 hash mismatch (tampered or corrupted externally).");
                break;
            }

            prev = entry.Hash;
            expectedIdx++;
            list.Add(entry);
        }

        return list;
    }

    public static string? ResolveId(string dataDir, string idOrPrefix)
    {
        var dir = ExecutionsDir(dataDir);
        if (!Directory.Exists(dir)) return null;

        if (string.Equals(idOrPrefix, "last", StringComparison.OrdinalIgnoreCase))
        {
            return ListExecutionIds(dataDir, 1).FirstOrDefault();
        }

        var direct =
            Path.Combine(
                dir,
                idOrPrefix.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? idOrPrefix : idOrPrefix + ".jsonl");
        if (File.Exists(direct))
        {
            return Path.GetFileNameWithoutExtension(direct);
        }

        var matches = Directory.GetFiles(dir, idOrPrefix + "*.jsonl")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .OrderDescending(StringComparer.Ordinal)
            .ToArray();

        return matches.Length == 1 ? matches[0] : null;
    }

    public static string[] ListExecutionIds(string dataDir, int limit = 20)
    {
        var dir = ExecutionsDir(dataDir);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "ex_*.jsonl")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .OrderDescending(StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    private static string ComputeHash(LogEntry e)
    {
        var sb = new StringBuilder(256);
        sb.Append(e.PrevHash).Append('|')
          .Append(e.Index).Append('|')
          .Append(e.Seq?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
          .Append(e.Kind).Append('|')
          .Append(e.TimestampUtc).Append('|')
          .Append(e.Code ?? "").Append('|')
          .Append(e.Tool ?? "").Append('|')
          .Append(e.ArgsJson ?? "").Append('|')
          .Append(e.ResultJson ?? "").Append('|')
          .Append(e.ErrorType ?? "").Append('|')
          .Append(e.ErrorMessage ?? "").Append('|')
          .Append(e.Actor ?? "").Append('|')
          .Append(e.Rule ?? "").Append('|')
          .Append(e.Tools is null ? "" : string.Join(',', e.Tools)).Append('|')
          .Append(e.ExpiresUtc ?? "");
        if (e.Text is not null)
            sb.Append('|').Append(e.Text);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Utf8NoBom.GetBytes(sb.ToString()), hash);
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }
}
