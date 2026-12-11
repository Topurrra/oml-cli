using OmlCli.Core.Inspection;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// Mobile module rules: Code Quality's "Client and server-side Entities and logic aren't isolated" and "Monolithic
// mobile UI module", and the heuristic behind "Non-optimized local storage". All are off by default
// (CheckCatalog.Classic). Thresholds are oml's own: Code Quality gives none. Not built: a local entity that copies a
// server entity (a module cannot hold both under one name, so it would need the referenced modules' entities), and, for
// lack of a signal that a module's own file can answer: offline sync method (whether a local entity is written
// "outside" the sync needs the whole app), network handling and unused local storage (the check usually sits in a
// shared layout module of the app, so a module on its own would be reported wrongly).
static partial class CheckRules
{
    static string EntityKindOf(object entity) => Reflect.Get(entity, "EntityKind")?.ToString() ?? "";

    static void MobileRules(Scope s)
    {
        var m = s.M;
        if (m.Kind.ToString() != "Mobile") return;
        var entities = new Lazy<List<IObjectSignature>>(() => m.Entities.OfType<IObjectSignature>().ToList());
        IEnumerable<IObjectSignature> Of(string kind) => entities.Value.Where(e => EntityKindOf(e) == kind);
        s.Try("mobile-mixed-local-server", () =>
        {
            var local = Of("Client").OrderBy(Name, StringComparer.Ordinal).ToList();
            var server = Of("Server").OrderBy(Name, StringComparer.Ordinal).ToList();
            if (local.Count > 0 && server.Count > 0)
                s.Add(
                    "mobile-mixed-local-server",
                    local[0],
                    $"{s.Module} has {local.Count} local storage entities ({string.Join(", ", local.Take(3).Select(Name))}) and {server.Count} server entities ({string.Join(", ", server.Take(3).Select(Name))}).");
        });
        s.Try("mobile-monolithic-ui", () =>
        {
            var screens = s.All.OfType<IScreenSignature>().Count(x => !Inspect.IsBlock(x));
            var blocks = s.All.Count(Inspect.IsBlock);
            var (maxScreens, percent) =
                (s.Option("mobile-monolithic-ui", "maxScreens"), s.Option("mobile-monolithic-ui", "minBlockPercent"));
            if (screens > maxScreens && blocks * 100 < screens * percent)
                s.Add(
                    "mobile-monolithic-ui",
                    m,
                    $"{s.Module} has {screens} screens (limit {maxScreens}) and {blocks} blocks (fewer than {percent} percent of the screens).");
        });
        s.Try("mobile-local-entity-wide", () =>
        {
            var limit = s.Option("mobile-local-entity-wide", "maxAttributes");
            foreach (var e in Of("Client").OrderBy(Name, StringComparer.Ordinal))
                if (List(e, "Attributes").Count() is var count && count > limit)
                    s.Add("mobile-local-entity-wide", e, $"{Name(e)} has {count} attributes (limit {limit}).");
        });
    }
}
