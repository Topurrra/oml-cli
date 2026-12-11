using System.Diagnostics;
using System.Text.Json.Nodes;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OmlCli.Shared.Search;
using OutSystems.Model;

namespace OmlCli.Core.Inspection;

// Writes a module's read store (ReadStore) from the loaded module: the describe answer (depth 1) of every named element
// and widget ModuleSearch.Read lists, and find --text's documents with every element's path. Each answer is made by the
// live code itself (Describe.Run, ModuleSearch.Read, ElementPaths.PathTo) and kept as the JSON Emit would print.
static class ReadStoreBuild
{
    // The last build's time and size per element kind (store build prints it).
    [ThreadStatic] internal static List<object>? LastKinds;

    internal sealed record Report(
        string file,
        string module,
        int elements,
        int described,
        int aliases,
        int skipped,
        bool find,
        long bytes,
        long findMs,
        long describeMs);

    // find --text's documents and every element's path, as ModuleSearch.Read and ElementPaths.PathTo give them; null
    // when a part could not be read (the live answer lists it, so find --text stays live for this module). Inside its
    // own Unreadable collector, so a caller's collector (a live find) gets nothing from here.
    static (List<ReadStore.FindDoc>? find, List<OmlSearch.Models.SearchDocument> docs,
        Dictionary<string, IObjectSignature> elements, Dictionary<string, string?> paths) FindDocs(IESpace m)
    {
        // The module only is read here: children, paths and references are worked out once (store verify checks the
        // answers against reading without this memo).
        using var remember = ElementPaths.Remember();
        using var unreadable = new Unreadable();
        var (docs, elements) = ModuleSearch.Read(m);
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var doc in docs)
            paths[doc.Id] =
                Unreadable.Try(() => "path of " + doc.Title, () => ElementPaths.PathTo(m, elements[doc.Id]), null);
        var find = unreadable.Items() is null
            ? docs.Select(d => new ReadStore.FindDoc(d.Id, d.Kind, d.Title, d.Keys, d.Body, d.Names, paths[d.Id]))
                .ToList()
            : null;
        return (find, docs, elements, paths);
    }

    static string NameOf(IESpace m) => ((OutSystems.Model.Applications.IModule)m).Name;

    // `oml store build`: find --text's documents and the describe answer (depth 1) of every element they list, under
    // its path and its bare name when describe resolves that name to it. stamp: the bytes the module was loaded from.
    internal static Report Build(IESpace m, string file, ReadStore.Stamp stamp)
    {
        var full = Path.GetFullPath(file);
        using var remember = ElementPaths.Remember();
        {
            var watch = Stopwatch.StartNew();
            var (find, docs, elements, paths) = FindDocs(m);
            var findMs = watch.ElapsedMilliseconds;
            var producer = ReadStore.Producer(Model.ServiceStudioDir);
            var bytes = find is null ? 0 : ReadStore.Write(full, producer, stamp, NameOf(m), [], find);
            watch.Restart();
            var described = new List<ReadStore.Described>();
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var skipped = 0;
            var kinds = new Dictionary<string, (int count, long ms, long bytes)>(StringComparer.Ordinal);
            foreach (var doc in docs)
            {
                if (paths[doc.Id] is not { } path) { skipped++; continue; }
                var element = elements[doc.Id];
                string json;
                var one = Stopwatch.StartNew();
                try { json = JsonOutput.Whole(Describe.Run(m, path, 1, [])); }
                catch (Exception e) when (e is not OutOfMemoryException) { skipped++; continue; }
                finally
                {
                    var k = kinds.TryGetValue(doc.Kind, out var v) ? v : (count: 0, ms: 0L, bytes: 0L);
                    kinds[doc.Kind] = (k.count + 1, k.ms + one.ElapsedMilliseconds, k.bytes);
                }
                { var k = kinds[doc.Kind]; kinds[doc.Kind] = (k.count, k.ms, k.bytes + json.Length); }
                var aliases = new List<string>();
                if (taken.Add(path)) aliases.Add(path);
                // The bare name, when describe resolves it to this element (a name used once in the module).
                if (doc.Title is { Length: > 0 } name && name != path && !name.Contains('/') && !taken.Contains(name))
                {
                    try
                    {
                        if (ReferenceEquals(ElementPaths.Resolve(m, name), element) && taken.Add(name))
                            aliases.Add(name);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException) { } // bare alias skipped when Resolve throws on ambiguous element
                }
                if (aliases.Count > 0) described.Add(new ReadStore.Described(aliases, json));
            }
            var describeMs = watch.ElapsedMilliseconds;
            bytes += ReadStore.Write(full, producer, stamp, NameOf(m), described, null);
            LastKinds =
                kinds.OrderByDescending(k => k.Value.ms)
                    .Select(k => (object)new { kind = k.Key, k.Value.count, k.Value.ms, k.Value.bytes }).ToList();
            return new Report(
                full,
                NameOf(m),
                docs.Count,
                described.Count,
                described.Sum(d => d.Aliases.Count),
                skipped,
                find is not null,
                bytes,
                findMs,
                describeMs);
        }
    }

    // The bytes a store may be written for: the module file still holds the bytes this module was loaded from. Null
    // otherwise (the file changed since, a module changed in memory).
    static ReadStore.Stamp? Unchanged(IESpace m, string full)
    {
        if (Model.ShaOf(m) is not { } loaded || !File.Exists(full)) return null;
        var info = new FileInfo(full);
        var stamp = new ReadStore.Stamp(info.Length, info.LastWriteTimeUtc.Ticks, ReadStore.Sha256(full));
        return string.Equals(stamp.Sha256, loaded, StringComparison.OrdinalIgnoreCase) ? stamp : null;
    }

    // After describe read live (its plain form): each answer that is not an error is kept under the name it was asked
    // by, so the same describe is served from the store next time. The answers are the ones just printed: no more model
    // work.
    internal static void Learn(IESpace m, string file, IReadOnlyList<string> names, IReadOnlyList<object> answers)
    {
        try
        {
            var full = Path.GetFullPath(file);
            var kept =
                names.Zip(answers).Where(x => x.Second is not Describe.DescribeError)
                    .Select(x => new ReadStore.Described([x.First], JsonOutput.Whole(x.Second))).ToList();
            if (kept.Count == 0 || Unchanged(m, full) is not { } stamp) return;
            ReadStore.AddDescribed(full, Model.ServiceStudioDir, stamp, NameOf(m), kept);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { ReadStore.Remove(file); }
    }

    // After find --text read a module live while its find store is not fresh (none yet, the file changed, oml or
    // Service Studio changed, a damaged store): the store is written from the module already loaded, so the next find
    // is served from it. Quiet: a store that cannot be written leaves reading live.
    internal static void RefreshFind(IESpace m, string file)
    {
        try
        {
            var full = Path.GetFullPath(file);
            if (ReadStore.Open(full, Model.ServiceStudioDir, ReadStore.FindPart) is not null
                || Unchanged(m, full) is not { } stamp) return;
            if (FindDocs(m).find is { } find)
                ReadStore.Write(full, ReadStore.Producer(Model.ServiceStudioDir), stamp, NameOf(m), [], find);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { ReadStore.Remove(file); }
    }

    static List<string> Files(IEnumerable<string> places) => places.SelectMany<string, string>(p => Directory.Exists(p)
            ? Directory.EnumerateFiles(p, "*.oml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            : File.Exists(p) ? [p] : throw new CliError($"No folder or file {p}.", 2))
        .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // `oml store build <module.oml|folder>...`: writes the read store of each module now.
    // `oml store verify <module.oml|folder>... [--text <words>]...`: every stored describe answer against describe run
    // live now, and find --text from the stores against find --text run live (one module and all of them), byte for
    // byte (find's `ms`, a time, left out). Hidden maintainer commands (the experiment and the tests).
    internal static int Run(List<string> args)
    {
        if (args.Count < 3 || args[1] is not ("build" or "verify" or "status"))
            throw new CliError("Usage: oml store build|verify|status <module.oml|folder>... [--text <words>]...", 2);
        var queries = new List<string>();
        var places = new List<string>();
        for (var i = 2; i < args.Count; i++)
            if (args[i] == "--text" && i + 1 < args.Count) queries.Add(args[++i]); else places.Add(args[i]);
        var files = Files(places);
        var (storeFiles, storeBytes) = args[1] == "status" ? ReadStore.Size() : (0, 0L);
        if (args[1] == "status")
            return Cli.Emit(new
            {
                store = ReadStore.Root,
                storeFiles,
                storeBytes,
                maxBytes = ReadStore.MaxBytes,
                maxFiles = ReadStore.Keep,
                modules = files.Select(f => new
                {
                    file = f,
                    describe = ReadStore.Open(f, Model.ServiceStudioDir, ReadStore.DescribePart) is not null,
                    describeStore = ReadStore.FileFor(f, ReadStore.DescribePart),
                    find = ReadStore.Open(f, Model.ServiceStudioDir, ReadStore.FindPart) is not null,
                    findStore = ReadStore.FileFor(f, ReadStore.FindPart),
                }).ToList()
            });
        if (args[1] == "build")
        {
            var reports = new List<object>();
            foreach (var file in files)
            {
                var watch = Stopwatch.StartNew();
                var stamp =
                    new ReadStore.Stamp(
                        new FileInfo(file).Length, File.GetLastWriteTimeUtc(file).Ticks, ReadStore.Sha256(file));
                using var m = Model.Load(file);
                var loadMs = watch.ElapsedMilliseconds;
                var report = Build(m, file, stamp);
                reports.Add(new { report, loadMs, totalMs = watch.ElapsedMilliseconds, kinds = LastKinds });
            }
            return Cli.Emit(new { store = ReadStore.Root, modules = reports });
        }
        return Verify(files, queries);
    }

    static int Verify(List<string> files, List<string> queries)
    {
        var pretty = JsonOutput.Pretty;
        JsonOutput.Pretty = false;
        var modules = new List<object>();
        var allSame = true;
        static string NoMs(JsonNode node)
        {
            var copy = node.DeepClone();
            copy.AsObject().Remove("ms");
            return JsonOutput.Serialize(copy);
        }
        try
        {
            foreach (var file in files)
            {
                var store = ReadStore.Open(file, Model.ServiceStudioDir, ReadStore.DescribePart);
                var findStore = ReadStore.Open(file, Model.ServiceStudioDir, ReadStore.FindPart);
                if (store is null && findStore is null)
                {
                    modules.Add(new { file, error = "no fresh store" });
                    allSame = false;
                    continue;
                }
                using var m = Model.Load(file);
                var (same, differ) = (0, new List<object>());
                foreach (var alias in store?.Aliases() ?? [])
                {
                    // Compact and --pretty (which keeps the empty values the compact answer leaves out), one after the
                    // other.
                    static string Both(object o)
                    {
                        JsonOutput.Pretty = false;
                        var compact = JsonOutput.Serialize(o is JsonNode n ? n.DeepClone() : o);
                        JsonOutput.Pretty = true;
                        try { return compact + "\n" + JsonOutput.Serialize(o is JsonNode p ? p.DeepClone() : o); }
                        finally { JsonOutput.Pretty = false; }
                    }
                    var stored = Both(store!.Describe(alias)!);
                    string live;
                    try { live = Both(Describe.Run(m, alias, 1, [])); }
                    catch (Exception e) when (e is not OutOfMemoryException) { live = "live error: " + e.Message; }
                    if (live == stored) { same++; continue; }
                    // Live twice: a difference that live reading has with itself is the model's, not the store's.
                    string again;
                    try
                    {
                        again = Both(Describe.Run(m, alias, 1, []));
                    } catch (Exception e) when (e is not OutOfMemoryException) { again = "live error: " + e.Message; }
                    differ.Add(
                        new { alias, liveAgreesWithItself = again == live, at = FirstDifference(
                            live,
                            stored), live = Around(live, FirstDifference(live, stored)), stored = Around(
                                stored, FirstDifference(live, stored)) });
                }
                var finds = new List<object>();
                if (findStore?.Find() is { } data)
                    foreach (var q in queries)
                    {
                        var live =
                            NoMs(ModuleSearch.Find(m, q, 5) as JsonNode ?? throw new InvalidOperationException());
                        var fromStore =
                            NoMs(
                                ModuleSearchRank.One(
                                    data.Documents(""), d => data.PathOf(d.Id), q, 5, Stopwatch.StartNew()));
                        if (live != fromStore) finds.Add(new { query = q, live, store = fromStore });
                    }
                if (differ.Count > 0 || finds.Count > 0) allSame = false;
                modules.Add(
                    new { file, aliases = same + differ.Count, same, differ, findChecked = findStore?.HasFind == true
                        ? queries.Count : 0, findDiffer = finds });
            }
            // Several modules together: live (each module loaded) against the stores.
            var many = new List<object>();
            if (files.Count > 1)
                foreach (var q in queries)
                {
                    var live =
                        NoMs(
                            (JsonNode)ModuleSearch.FindMany(
                                files, f => { var o = Model.Borrow(f); return (o.Module, o); }, q, 10));
                    var stores =
                        files.Select(f => ReadStore.Open(f, Model.ServiceStudioDir, ReadStore.FindPart)?.Find())
                            .ToList();
                    if (stores.Any(s => s is null))
                    {
                        many.Add(new { query = q, skipped = "a module has no stored find" });
                        continue;
                    }
                    var fromStore =
                        NoMs(
                            ModuleSearchRank.Many(
                                files,
                                (i, prefix) =>
                                    new ModuleSearchRank.Source(stores[i]!.Module, stores[i]!.Documents(prefix)),
                                (i, hits) => stores[i]!.Paths(hits),
                                q,
                                10,
                                Stopwatch.StartNew()));
                    if (live != fromStore) { allSame = false; many.Add(new { query = q, live, store = fromStore }); }
                    else many.Add(new { query = q, same = true });
                }
            Cli.Emit(new { identical = allSame, modules, many });
            return allSame ? 0 : 1;
        }
        finally { JsonOutput.Pretty = pretty; }
    }

    static int FirstDifference(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++) if (a[i] != b[i]) return i;
        return n;
    }

    static string Around(string s, int at) =>
        s.Substring(Math.Max(0, at - 80), Math.Min(s.Length - Math.Max(0, at - 80), 240));
}
