using System.Security.Cryptography;
using System.Text.Json;
using OmlCli.Cli;
using OmlCli.Shared;

namespace OmlCli.Memory;

// A missing sidecar means no entries. A damaged one must never be mistaken for
// an empty collection on the next write. Callers hold the project writer lock.
static class MemorySidecar
{
    const int MaxBytes = 4 * 1024 * 1024;
    static readonly JsonSerializerOptions Options = new() { RespectRequiredConstructorParameters = true };

    public static CommandException Damaged(string path) => new($"Cannot verify {Path.GetFileName(path)}.", 1,
        "Check file access and restore a matching backup of the project memory folder.");

    public static T Read<T>(string path) where T : class, new()
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= SHA256.HashSizeInBytes or > MaxBytes) throw Damaged(path);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var body = bytes.AsSpan(SHA256.HashSizeInBytes);
            if (!bytes.AsSpan(0, SHA256.HashSizeInBytes).SequenceEqual(SHA256.HashData(body))) throw Damaged(path);
            return JsonSerializer.Deserialize<T>(body, Options) ?? throw Damaged(path);
        }
        catch (FileNotFoundException) { return new(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw Damaged(path);
        }
    }

    public static void Save<T>(string path, T data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Options);
        if (bytes.Length + SHA256.HashSizeInBytes > MaxBytes)
            throw new CommandException($"{Path.GetFileName(path)} reached its 4 MiB limit. Nothing changed.", 1);
        AtomicFile.Write(path, [.. SHA256.HashData(bytes), .. bytes]);
    }
}
