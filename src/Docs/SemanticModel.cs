using OmlCli.Project;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Semantic.Model2Vec;

namespace OmlCli.Docs;

// The bundled Model2Vec model of the hybrid (semantic) search: models\potion-base-8M.omlv, next to oml.exe.
// Launcher only (find --text stays on words, see Core/Inspection/ModuleSearch.cs). Offline: the file is read from disk,
// nothing is downloaded.
//
// search.semantic is off, on or gated, and absolute: when it is off (search.semantic off in the profile), no embedder
// is ever returned and the model file is never opened, by any route, and no note is made about it.
//   on:    every search of oml doc and oml spec ranks by words and meaning (Embedder).
//   gated: a search ranks by words; only when that result is weak does it run the hybrid search and return that result
//          (GatedEmbedder, used by DocSearch). Embedder stays null, so every other index is words only and the model
//          file is not opened until a search is weak.
// A missing or broken model is not an error: the embedder is null (the old lexical search, exactly) and Note says why,
// once.
static class SemanticModel
{
    internal enum Mode { Off, Gated, On }

    // How the hybrid search fuses the word and meaning rankings. Pinned to Rrf, the ranking oml measured and shipped
    // with; the engine's own default is now Linear.
    internal static HybridFusion Fusion => HybridFusion.Rrf;

    // What search.semantic is when nothing says otherwise: the default of the setting.
    internal const Mode DefaultMode = Mode.Gated;
    internal const string FileName = "potion-base-8M.omlv";

    static readonly object gate = new();
    static string? loadedFrom; // the model path tried last (a warm worker serves many runs: another path or a switch turned off is read again)
    static ITextEmbedder? embedder;
    static string? note;

    // What the setting says, or null when nothing set it: search.semantic of the project's profile.
    static Mode? Setting
    {
        get
        {
            try
            {
                return ProjectConfig.ConcernOf([]).SaidChoice("search.semantic") switch
                {
                    "off" => Mode.Off,
                    "gated" => Mode.Gated,
                    "on" => Mode.On,
                    _ => null
                };
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }
    }

    // The mode in force: the setting, else (a maintainer bench forced the model) on, else the default.
    internal static Mode Current => Setting ?? (forced ? Mode.On : DefaultMode);

    // True when the setting allows the model in every index (on); not whether the file is there.
    internal static bool Allowed => Current == Mode.On;

    // True in gated mode: DocSearch asks GatedEmbedder only for a weak result.
    internal static bool Gated => Current == Mode.Gated;

    // The maintainer bench (oml doc --search-bench --mode hybrid or gated) asks for the model when nothing set the
    // switch; a switch that is off still wins.
    static bool forced;
    internal static ITextEmbedder? ForceEmbedder()
    {
        if (Setting == Mode.Off) { forcedOffNote = "search.semantic is off: the model is not loaded."; return null; }
        forcedOffNote = null;
        forced = true;
        return Load();
    }

    // The model file: the model next to oml.exe, else any .omlv there.
    internal static string? Path
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            var named = System.IO.Path.Combine(dir, FileName);
            if (File.Exists(named)) return named;
            try
            {
                return Directory.EnumerateFiles(dir, "*.omlv").Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                    ?? named;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return named; }
        }
    }

    // The embedder for SearchOptions.Embedder in every index, or null (off, gated, missing, broken).
    internal static ITextEmbedder? Embedder => Allowed ? Load() : null;

    // The embedder of the gated search's second step, or null (not gated, missing, broken). The model is opened here,
    // on the first weak result, never before.
    internal static ITextEmbedder? GatedEmbedder => Gated ? Load() : null;

    static ITextEmbedder? Load()
    {
        lock (gate)
        {
            var path = Path;
            if (loadedFrom == path) return embedder;
            loadedFrom = path;
            embedder = null; note = null;
            try
            {
                if (path is null || !File.Exists(path))
                    note = $"Semantic search is on but the model file is missing ({path}); searching by words only.";
                else embedder = Model2VecEmbedder.LoadFromPath(path);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                note =
                    $"Semantic search is on but the model file {path} cannot be read ({e.Message}); searching by words only.";
            }
            return embedder;
        }
    }

    // The note of a failed load (null when it loaded, is off, or was not tried yet): searches that return notes add it.
    // Gated: only once a weak result tried the model.
    internal static string? Note
    {
        get
        {
            if (Current == Mode.Off) return forcedOffNote;
            if (Gated) { lock (gate) return loadedFrom is null ? null : note; }
            _ = Embedder;
            return note;
        }
    }
    static string? forcedOffNote;

    // What a saved index's key holds: lexical and hybrid indexes never share a file. The model id and the file's size.
    internal static string KeyPart => KeyPartOf(Embedder);

    internal static string KeyPartOf(ITextEmbedder? e)
    {
        if (e is null) return "lexical";
        long size = 0;
        try { size = new FileInfo(Path!).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { } // size 0 only changes the key
        return $"{e.ModelId}:{e.Dimensions}:{size}";
    }
}
