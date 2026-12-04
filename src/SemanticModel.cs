using OmlSearch.Semantic;
using OmlSearch.Semantic.Model2Vec;

namespace OmlCli;

// The bundled Model2Vec model of the hybrid (semantic) search: models\potion-base-8M.omlv, next to oml.exe (OML_SEARCH_MODEL
// names another .omlv). Launcher only (find --text stays on words, see Core/ModuleSearch.cs). Offline: the file is read from disk, nothing
// is downloaded.
//
// search.semantic is absolute: when it is off (OML_SEARCH_SEMANTIC=off or search.semantic off in the profile), Embedder is null and the model file is never opened, by any route, and no note is made about it.
// A missing or broken model is not an error: Embedder is null (the old lexical search, exactly) and Note says why, once.
static class SemanticModel
{
    // Whether semantic search is on when nothing says otherwise (OML_SEARCH_SEMANTIC unset): the default of search.semantic.
    internal const bool DefaultOn = false;
    internal const string FileName = "potion-base-8M.omlv";

    static readonly object gate = new();
    static string? loadedFrom; // the model path tried last (a warm worker serves many runs: another path or a switch turned off is read again)
    static ITextEmbedder? embedder;
    static string? note;

    // What the setting says: true, false, or null when nothing set it. The project's profile (search.semantic) and the
    // variable OML_SEARCH_SEMANTIC both count, and off from either one wins: a caller cannot turn on what the profile turned off.
    static bool? Setting
    {
        get
        {
            bool? fromEnv = Environment.GetEnvironmentVariable("OML_SEARCH_SEMANTIC")?.Trim().ToLowerInvariant() switch
            {
                "0" or "off" or "false" or "no" => false, "1" or "on" or "true" or "yes" => true, _ => null,
            };
            bool? fromProfile = null;
            try { fromProfile = ProjectConfig.ConcernOf([]).Said("search.semantic"); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            return fromProfile == false || fromEnv == false ? false : fromProfile ?? fromEnv;
        }
    }

    // True when the setting allows the model (not whether the file is there).
    internal static bool Allowed => Setting ?? (forced || DefaultOn);

    // The maintainer bench (oml doc --search-bench --mode hybrid) asks for the model when nothing set the switch; a switch that
    // is off still wins.
    static bool forced;
    internal static ITextEmbedder? ForceEmbedder()
    {
        if (Setting == false) { forcedOffNote = "search.semantic is off: the model is not loaded."; return null; }
        forcedOffNote = null;
        forced = true;
        return Embedder;
    }

    // The model file: OML_SEARCH_MODEL, else the model next to oml.exe, else any .omlv there.
    internal static string? Path
    {
        get
        {
            if (Environment.GetEnvironmentVariable("OML_SEARCH_MODEL")?.Trim() is { Length: > 0 } own) return System.IO.Path.GetFullPath(own);
            var dir = AppContext.BaseDirectory;
            var named = System.IO.Path.Combine(dir, FileName);
            if (File.Exists(named)) return named;
            try { return Directory.EnumerateFiles(dir, "*.omlv").Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? named; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return named; }
        }
    }

    // The embedder for SearchOptions.Embedder, or null (off, missing, broken).
    internal static ITextEmbedder? Embedder
    {
        get
        {
            if (!Allowed) return null;
            lock (gate)
            {
                var path = Path;
                if (loadedFrom == path) return embedder;
                loadedFrom = path;
                embedder = null; note = null;
                try
                {
                    if (path is null || !File.Exists(path)) note = $"Semantic search is on but the model file is missing ({path}); searching by words only.";
                    else embedder = Model2VecEmbedder.LoadFromPath(path);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    note = $"Semantic search is on but the model file {path} cannot be read ({e.Message}); searching by words only.";
                }
                return embedder;
            }
        }
    }

    // The note of a failed load (null when it loaded, is off, or was not tried yet): searches that return notes add it.
    internal static string? Note { get { if (!Allowed) return forcedOffNote; _ = Embedder; return note; } }
    static string? forcedOffNote;

    // What a saved index's key holds: lexical and hybrid indexes never share a file. The model id and the file's size.
    internal static string KeyPart
    {
        get
        {
            var e = Embedder;
            if (e is null) return "lexical";
            long size = 0;
            try { size = new FileInfo(Path!).Length; } catch (Exception) { }
            return $"{e.ModelId}:{e.Dimensions}:{size}";
        }
    }
}
