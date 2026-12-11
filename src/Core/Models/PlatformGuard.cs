using OmlCli.Core.Checks;
using OmlCli.Core.StudioLink;
using OmlCli.Shared;
namespace OmlCli.Core.Models;

// oml never changes a module of an OutSystems application (PlatformApps): every command that writes over a module
// file, or changes a module in Service Studio, asks here first and is refused with exit 2. A staged output of such a
// module is fine (the original does not change); installing it over the module is not.
// A file is protected when Service Studio's own predicates (StudioPredicates.Flags) say its module key (from the
// header, no model load) is OutSystems', or the key is in the list (the fallback), or the applications file
// oml studio pull wrote next to it marks it protected or names a protected application.
static class PlatformGuard
{
    // The refusal for a module file; null when oml may change it (or it is no readable module: the command says so).
    internal static string? WhyNot(string omlFile)
    {
        if (!File.Exists(omlFile)) return null;
        var header = ModuleHeader.Read(omlFile);
        var name = header?.Name is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(omlFile);
        // The header keeps the key as 22 characters of base64; the list has it as a Guid.
        if (PlatformApps.ModuleApplication(
            ModuleHeader.NormalizeKey(header?.Key) is { Length: > 0 } k ? k : null,
            studioFlags: StudioPredicates.Flags) is { } app) return PlatformApps.Refusal(name, app);
        var (hint, marked) = Architecture.ApplicationEntry(omlFile);
        if (hint is not null && PlatformApps.Application(null, hint, studioFlags: StudioPredicates.Flags) is { } named)
            return PlatformApps.Refusal(name, named);
        return marked ? PlatformApps.Refusal(name, hint ?? "its application") : null;
    }

    internal static void RefuseFile(string omlFile)
    {
        if (WhyNot(omlFile) is { } why) throw new CliError(why, 2);
    }

    // A module named by its name (publish, references act on the module open in Service Studio), or an .oml file.
    internal static void RefuseTarget(string target)
    {
        if (target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)) RefuseFile(Path.GetFullPath(target));
        else if (PlatformApps.ApplicationOfModuleName(target) is { } app)
            throw new CliError(PlatformApps.Refusal(target, app), 2);
    }
}
