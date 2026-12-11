using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;
using OmlSearch.Models;

namespace OmlCli.Shared.Search;

// The read store: per module file, the answers of the read commands that need nothing but that module, written once
// while the module is loaded (ReadStoreBuild, in Core) and served later without loading it. A store is used only when
// it is fresh: the same format, the same oml Core and Service Studio model (the producer stamp), and the same module
// bytes (size and write time first, then the SHA-256 of the file). Anything else (stale, missing, damaged, an option
// the store does not hold) is read live, exactly as before. The answer is the same text byte for byte: the stored JSON
// is the live answer, given to the same Emit pipeline (JsonOutput.Serialize, TerminalOutput.Render).
//
// Held, in two files per module file: describe <module> <name>... (depth 1, no other option), each answer under the
// name it was asked by, added after describe read it live (ReadStoreBuild.Learn: the answer already printed, no more
// model work), or for every element at once by `oml store build`; find --text over the module's own elements (the
// documents and every element's path), written after a live find read the module (ReadStoreBuild.RefreshFind). Not
// held: an error,
// --in, --history, --css, --js, --sql, --depth other than 1, --timings.
//
// The stores are in _store under the map folder (%LOCALAPPDATA%\oml-cli\maps), which map commands never list.
// No model types: the launcher serves fresh stores with it before any worker or model.
static class ReadStore
{
    // 1: describe (depth 1) and find --text.
    internal const string Format = "1";
    const string Magic = "OMLSTORE";

    internal static string Root => Locations.Store;

    // Two files per module file: <key>.d.oms (describe answers, added one by one as they are read live, or all at once
    // by oml store build) and <key>.f.oms (find --text's documents and paths, written whole after a live find).
    internal const string DescribePart = "d", FindPart = "f";
    internal static string FileFor(string module, string part) =>
        Path.Combine(
            Root,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(module).ToLowerInvariant())))
                .ToLowerInvariant()[..16] + "." + part + ".oms");

    // What wrote the answers: this format, oml's Core assembly and Service Studio's model assembly (size and write time
    // of each). A rebuilt oml or another Service Studio makes every store stale.
    internal static string Producer(string serviceStudioDir)
    {
        static string Stamp(string file)
        {
            var f = new FileInfo(file);
            return f.Exists ? f.Length + "-" + f.LastWriteTimeUtc.Ticks : "none";
        }
        return Format + "|" + Stamp(Path.Combine(AppContext.BaseDirectory, "OmlCli.Core.dll")) + "|" + Stamp(
            Path.Combine(serviceStudioDir, "OutSystems.Model.V1.dll"));
    }

    internal static string Sha256(string file)
    {
        using var stream =
            new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // One element's describe answer and the names it is served under.
    internal sealed record Described(IReadOnlyList<string> Aliases, string Json);

    // One find --text document (the fields ModuleSearch.Read gives) and the element's path (null: none, or not stored).
    internal sealed record FindDoc(
        string Key, string Kind, string Title, string Keys, string Body, string[] Names, string? Path);

    // The module file's bytes a store was written for.
    internal sealed record Stamp(long Size, long Mtime, string Sha256);

    // Writes one part of a module file's store atomically (a temporary file moved over the old one): the describe
    // answers (find null) or find --text's documents (described empty).
    internal static long Write(
        string module,
        string producer,
        Stamp stamp,
        string moduleName,
        IReadOnlyList<Described> described,
        IReadOnlyList<FindDoc>? find)
    {
        var (size, mtime, sha256) = (stamp.Size, stamp.Mtime, stamp.Sha256);
        var target = FileFor(module, find is null ? DescribePart : FindPart);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var blobs = new MemoryStream();
        var aliases = new JsonObject();
        var offsets = new JsonArray();
        foreach (var d in described)
        {
            var bytes = Encoding.UTF8.GetBytes(d.Json);
            var index = offsets.Count;
            offsets.Add(new JsonArray(blobs.Position, bytes.Length));
            blobs.Write(bytes);
            foreach (var alias in d.Aliases) aliases[alias] = index;
        }
        JsonArray? findAt = null;
        if (find is not null)
        {
            var docs = new JsonArray(find.Select(f => (JsonNode)new JsonArray(f.Key, f.Kind, f.Title, f.Keys, f.Body,
                new JsonArray(f.Names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()), f.Path)).ToArray());
            var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["docs"] = docs }.ToJsonString());
            findAt = new JsonArray(blobs.Position, bytes.Length);
            blobs.Write(bytes);
        }
        var header = new JsonObject
        {
            ["format"] = Format,
            ["producer"] = producer,
            ["file"] = Path.GetFullPath(module),
            ["size"] = size,
            ["mtime"] = mtime,
            ["sha256"] = sha256,
            ["module"] = moduleName,
            ["builtAt"] = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["describe"] = new JsonObject { ["aliases"] = aliases, ["blobs"] = offsets },
            ["find"] = findAt,
        };
        var head = Encoding.UTF8.GetBytes(header.ToJsonString());
        var temp = target + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write(
                Encoding.ASCII.GetBytes(
                    Magic + "\n" + head.Length.ToString(
                        "D10", System.Globalization.CultureInfo.InvariantCulture) + "\n"));
            file.Write(head);
            blobs.Position = 0;
            blobs.CopyTo(file);
        }
        File.Move(temp, target, overwrite: true);
        Trim(Path.GetDirectoryName(target)!, target);
        return new FileInfo(target).Length;
    }

    // At most Keep store files and MaxBytes in all: the files written longest ago leave first, never the one just
    // written (a module read again gets its store back on that read). Measured only when a store is written (one
    // directory listing, at most Keep files), so nothing runs while oml is idle. performance.storeMaxKb sets the size
    // cap.
    internal const int Keep = 512;
    internal static long MaxBytes =>
        (long.TryParse(
            InternalEnv.Get(InternalEnv.StoreMaxKb),
            System.Globalization.CultureInfo.InvariantCulture,
            out var kb) && kb > 0 ? kb : 256 * 1024) * 1024;
    static void Trim(string folder, string written)
    {
        try
        {
            var stores =
                new DirectoryInfo(folder).GetFiles("*.oms").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var (count, total, max) = (stores.Count, stores.Sum(f => f.Length), MaxBytes);
            if (count <= Keep && total <= max) return;
            for (var i = stores.Count - 1; i >= 0 && (count > Keep || total > max); i--)
            {
                if (string.Equals(stores[i].FullName, Path.GetFullPath(written), StringComparison.OrdinalIgnoreCase))
                    continue;
                var length = stores[i].Length;
                try { stores[i].Delete(); count--; total -= length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // in use: it stays and the next write retries
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // pruning is best effort; the store folder is a cache
    }

    // The store folder's files and bytes, for oml store status.
    internal static (int files, long bytes) Size()
    {
        try { var f = new DirectoryInfo(Root).GetFiles("*.oms"); return (f.Length, f.Sum(x => x.Length)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, 0); }
    }

    // Removes the store of a module file (a damaged one), quietly.
    internal static void Remove(string module)
    {
        foreach (var part in new[] { DescribePart, FindPart })
            BestEffort.DeleteFile(FileFor(module, part));
    }

    // Adds describe answers to the module file's describe store: kept with the answers already there when that store
    // was written for the same bytes and producer, else a new store with these alone. A name already stored keeps its
    // answer (the same text: both are the live answer for those bytes).
    internal static void AddDescribed(
        string module, string serviceStudioDir, Stamp stamp, string moduleName, IReadOnlyList<Described> more)
    {
        if (more.Count == 0) return;
        var all = new List<Described>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        if (Open(module, serviceStudioDir, DescribePart) is { } old && old.Sha256 == stamp.Sha256)
            foreach (var d in old.AllDescribed()) { all.Add(d); taken.UnionWith(d.Aliases); }
        var added = false;
        foreach (var d in more)
            if (d.Aliases.Where(taken.Add).ToList() is { Count: > 0 } fresh)
            {
                all.Add(new Described(fresh, d.Json));
                added = true;
            }
        if (added) Write(module, Producer(serviceStudioDir), stamp, moduleName, all, null);
    }

    // A fresh store part, opened. Null when there is none, or it is stale or damaged.
    internal static Entry? Open(string module, string serviceStudioDir, string part)
    {
        try
        {
            var full = Path.GetFullPath(module);
            var path = FileFor(full, part);
            var info = new FileInfo(full);
            if (!info.Exists || !File.Exists(path)) return null;
            using var stream =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 12);
            var start = new byte[Magic.Length + 12];
            if (stream.Read(start, 0, start.Length) != start.Length
                || Encoding.ASCII.GetString(start, 0, Magic.Length + 1) != Magic + "\n") return null;
            if (!int.TryParse(
                Encoding.ASCII.GetString(start, Magic.Length + 1, 10),
                System.Globalization.CultureInfo.InvariantCulture,
                out var length) || length <= 0) return null;
            var head = new byte[length];
            stream.ReadExactly(head);
            if (JsonNode.Parse(head) is not JsonObject header) return null;
            if (header["format"]?.GetValue<string>() != Format
                || header["producer"]?.GetValue<string>() != Producer(serviceStudioDir)
                || header["size"]?.GetValue<long>() != info.Length
                    || header["mtime"]?.GetValue<long>() != info.LastWriteTimeUtc.Ticks
                || !string.Equals(header["file"]?.GetValue<string>(), full, StringComparison.OrdinalIgnoreCase))
                    return null;
            // A store cut short (a write that did not finish, a damaged disk): every answer it lists must be there.
            var end = (header["describe"]?["blobs"] as JsonArray ?? []).Append(header["find"]).OfType<JsonArray>()
                .Select(at => at[0]!.GetValue<long>() + at[1]!.GetValue<long>()).DefaultIfEmpty(0).Max();
            if (start.Length + length + end > stream.Length) return null;
            // Same size and write time is not enough (a file replaced with other bytes and its old time put back): the
            // bytes decide.
            if (header["sha256"]?.GetValue<string>() != Sha256(full)) return null;
            return new Entry(path, start.Length + length, header);
        }
        catch (Exception e) when (Damaged(e)) { return null; }
    }

    internal sealed class Entry(string path, long blobStart, JsonObject header)
    {
        public string Module => header["module"]!.GetValue<string>();
        public string Sha256 => header["sha256"]!.GetValue<string>();

        // Every stored describe answer with its names.
        public List<Described> AllDescribed()
        {
            var names = new Dictionary<int, List<string>>();
            foreach (var (alias, index) in header["describe"]?["aliases"] as JsonObject ?? [])
            {
                var i = index!.GetValue<int>();
                if (!names.TryGetValue(i, out var list)) names[i] = list = [];
                list.Add(alias);
            }
            var blobs = header["describe"]?["blobs"] as JsonArray ?? [];
            var file = File.ReadAllBytes(path); // once, not once per answer
            string Text(JsonArray at)
            {
                var (offset, length) = (at[0]!.GetValue<long>(), at[1]!.GetValue<int>());
                if (blobStart + offset + length > file.Length) throw new InvalidDataException("store too short");
                return Encoding.UTF8.GetString(file, (int)(blobStart + offset), length);
            }
            return names.OrderBy(n => n.Key).Select(n => new Described(n.Value, Text((JsonArray)blobs[n.Key]!)))
                .ToList();
        }

        byte[]? Blob(JsonArray? at)
        {
            if (at is null) return null;
            var (offset, length) = (at[0]!.GetValue<long>(), at[1]!.GetValue<int>());
            using var stream =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 12);
            if (blobStart + offset + length > stream.Length) throw new InvalidDataException("store too short");
            stream.Position = blobStart + offset;
            var bytes = new byte[length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        // The stored describe answer for this name, or null (not stored: read live).
        public JsonNode? Describe(string name)
        {
            try
            {
                if (header["describe"]?["aliases"]?[name] is not JsonValue v || !v.TryGetValue<int>(out var index))
                    return null;
                return Blob(header["describe"]!["blobs"]![index] as JsonArray) is { } bytes ? JsonNode.Parse(bytes)
                    : null;
            }
            catch (Exception e) when (Damaged(e)) { return null; }
        }

        // Every name a describe answer is stored under.
        public IEnumerable<string> Aliases() =>
            (header["describe"]?["aliases"] as JsonObject)?.Select(p => p.Key) ?? [];

        FindData? find;
        public bool HasFind => header["find"] is JsonArray;

        // The stored find --text documents and paths, or null (find --text is read live for this module).
        public FindData? Find()
        {
            try
            {
                if (find is not null || Blob(header["find"] as JsonArray) is not { } bytes) return find;
                var docs = new List<FindDoc>();
                foreach (var d in JsonNode.Parse(bytes)!["docs"]!.AsArray())
                {
                    var a = d!.AsArray();
                    docs.Add(
                        new FindDoc(
                            a[0]!.GetValue<string>(),
                            a[1]!.GetValue<string>(),
                            a[2]!.GetValue<string>(),
                            a[3]!.GetValue<string>(),
                            a[4]!.GetValue<string>(),
                        a[5]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(), a[6]?.GetValue<string>()));
                }
                return find = new FindData(Module, docs);
            }
            catch (Exception e) when (Damaged(e)) { return null; }
        }
    }

    // What reading a damaged store throws: the answer is then read live.
    static bool Damaged(Exception e) =>
        e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
        or InvalidDataException
        or FormatException or ArgumentException or NullReferenceException or IndexOutOfRangeException
            or KeyNotFoundException;

    internal sealed class FindData(string module, List<FindDoc> docs)
    {
        public string Module => module;
        readonly Dictionary<string, FindDoc> byKey =
            docs.GroupBy(d => d.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // The documents as ModuleSearch.Read gives them, ids prefixed.
        public List<SearchDocument> Documents(string prefix) => docs.Select(d => new SearchDocument
        {
            Id = prefix + d.Key,
            Kind = d.Kind,
            Title = d.Title,
            Open = "",
            Keys = d.Keys,
            Body = d.Body,
            Shown = "",
            Names = d.Names,
            Parent = null,
            TitleIsName = true,
        }).ToList();

        public string? PathOf(string key) => byKey.TryGetValue(key, out var d) ? d.Path : null;

        // For several-module search: every hit's element is found (it is a stored document), with its stored path.
        public Dictionary<string, string?> Paths(List<(string key, string title)> hits)
        {
            var found = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (key, _) in hits) if (byKey.TryGetValue(key, out var d)) found[key] = d.Path;
            return found;
        }
    }

    // The launcher's fast path, before a warm worker or Core: describe and find --text answered from fresh stores, the
    // output printed as Core's Emit prints it. Null: not this command, an option the store does not hold, or a module
    // without a fresh store; the command then runs as before (and Core refreshes the store).
    internal static int? Serve(string[] args, string serviceStudioDir)
    {
        if (args.Length < 3 || args.Contains("--timings")) return null;
        try
        {
            JsonNode? answer = args[0] switch
            {
                "describe" => DescribeAnswer(args, serviceStudioDir),
                "find" when args.Contains("--text") => FindAnswer(args, serviceStudioDir),
                _ => null,
            };
            if (answer is null) return null;
            Console.WriteLine(TerminalOutput.Render(JsonOutput.Serialize(answer)));
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or InvalidDataException or FormatException or ArgumentException
            or KeyNotFoundException or NullReferenceException)
        { return null; }
    }

    // Whether this read may be answered from a store (a cheap look: the module's store file exists). oml mcp then runs
    // it on its command thread, where Serve checks the store fully, instead of handing it to a warm worker.
    internal static bool Holds(string[] args)
    {
        if (args.Length < 3 || args.Contains("--timings")) return false;
        try
        {
            if (args[0] == "describe")
                return args[1].EndsWith(".oml", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(FileFor(args[1], DescribePart));
            if (args[0] != "find" || !args.Contains("--text")) return false;
            var modules = args.Skip(1).Where(a => a.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)).ToList();
            for (var i = 1; i + 1 < args.Length; i++)
                if (args[i] == "--in" && Directory.Exists(args[i + 1]))
                    modules.AddRange(Directory.EnumerateFiles(args[i + 1], "*.oml"));
            return modules.Count > 0 && modules.All(m => File.Exists(FileFor(m, FindPart)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    // describe <module.oml> <name>... [--depth 1]: every name stored, else null.
    internal static JsonNode? DescribeAnswer(string[] args, string serviceStudioDir)
    {
        var names = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--depth" && i + 1 < args.Length && args[i + 1] == "1") { i++; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal)) return null;
            names.Add(args[i]);
        }
        if (names.Count == 0 || !args[1].EndsWith(".oml", StringComparison.OrdinalIgnoreCase)
            || Open(args[1], serviceStudioDir, DescribePart) is not { } store) return null;
        var answers = new List<JsonNode>();
        foreach (var name in names)
            if (store.Describe(name) is { } one) answers.Add(one); else return null;
        return answers.Count == 1 ? answers[0] : new JsonArray(answers.ToArray());
    }

    // find <module.oml>... [--in <folder|file.oml>]... --text "<words>" [--top N], as Cli.FindText reads it; null when
    // a module has no fresh store with find, or the call is one the store does not answer (no module: the project's
    // folder).
    internal static JsonNode? FindAnswer(string[] args, string serviceStudioDir)
    {
        string? query = null;
        var modules = new List<string>();
        var top = 5;
        var folders = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--text" && i + 1 < args.Length) query = args[++i];
            else if (args[i] == "--top" && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out top)
                    || top is < 1 or > 50) return null;
            }
            else if (args[i] == "--in" && i + 1 < args.Length)
            {
                var place = args[++i];
                if (Directory.Exists(place))
                {
                    folders = true;
                    modules.AddRange(
                        Directory.EnumerateFiles(place, "*.oml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                else if (File.Exists(place)) modules.Add(place);
                else return null;
            }
            else if (args[i] == "--module" && i + 1 < args.Length) modules.Add(args[++i]);
            else if (!args[i].StartsWith("--", StringComparison.Ordinal)) modules.Add(args[i]);
            else return null;
        }
        if (string.IsNullOrWhiteSpace(query)) return null;
        modules = modules.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (modules.Count == 0) return null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var data = new List<FindData>();
        foreach (var module in modules)
            if (Open(module, serviceStudioDir, FindPart)?.Find() is { } found) data.Add(found); else return null;
        if (modules.Count == 1 && !folders)
            return ModuleSearchRank.One(data[0].Documents(""), d => data[0].PathOf(d.Id), query.Trim(), top, watch);
        return ModuleSearchRank.Many(
            modules,
            (i, prefix) => new ModuleSearchRank.Source(data[i].Module, data[i].Documents(prefix)),
            (i, hits) => data[i].Paths(hits),
            query.Trim(),
            top,
            watch);
    }
}
