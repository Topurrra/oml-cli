using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OmlCli.Core.Packaging;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OmlCli.Shared.Search;

namespace OmlCli.Core.Commands;

public static partial class Cli
{
    // export <module.oml> <Element>... [--verify]: screens, blocks, emails and server actions as structured JSON.
    // One name prints one object, several an array in the order asked; a name that fails gives { element, error } in
    // its place and exit code 1. --verify adds GlobalKeys, ordered writes and resolved expression bindings.
    static int? CmdExport(List<string> args)
    {
        if (args.Count < 3) return null;
        var verify = false;
        var names = new List<string>();
        foreach (var arg in args.Skip(2))
        {
            if (arg == "--verify") { verify = true; continue; }
            if (arg.StartsWith("--", StringComparison.Ordinal))
                throw new CliError(
                    $"export takes a module, element names and optionally --verify; it has no option {arg}.", 2);
            names.Add(arg);
        }
        if (names.Count == 0) return null;
        using var open = Open(args[1]); var module = open.Module;
        var results = Timings.Measure("export", () => Export.Many(module, names, verify));
        Emit(results.Count == 1 ? results[0] : results);
        return results.Any(r => r is Export.ExportError) ? 1 : 0;
    }

    static int? CmdTree(List<string> args)
    {
        if (args.Count is not (3 or 5)) return null;
        ModuleFirst(args);
        var depth = int.MaxValue;
        if (args.Count == 5
            && !(args[3] == "--depth"
            && int.TryParse(args[4], System.Globalization.CultureInfo.InvariantCulture, out depth) && depth >= 1))
            throw new CliError("tree takes --depth N (1 or more): the levels of parts printed under the element.", 2);
        using var open = Open(args[1]);
        return Emit(Inspect.Tree(open.Module, args[2], depth));
    }

    static int? CmdFlow(List<string> args)
    {
        if (args.Count != 3) return null;
        ModuleFirst(args);
        using var open = Open(args[1]);
        return Emit(FlowGraph.Read(open.Module, args[2], args[1]));
    }

    // Only `map build` loads modules; the other map commands run in the launcher.
    static int? CmdMap(List<string> args) => args.Count >= 3 && args[1] == "build" ? MapBuild.Run(args) : null;

    static int? CmdCensus(List<string> args)
    {
        // --own (as agents give it to inspect): only the module's own elements, not what its references bring in.
        if (args.Count is not (2 or 3) || args.Count == 3 && args[2] != "--own") return null;
        using var open = Open(args[1]);
        return Emit(Inspect.Census(open.Module, own: args.Count == 3));
    }

    static int? CmdValidate(List<string> args)
    {
        if (args.Count is not (2 or 3)) return null;
        using var open = Open(args[1]); var module = open.Module;
        var all = Model.All(module);
        // Service Studio's editor flags broken JavaScript; headless validation does not, so oml compiles it with
        // node.exe.
        var scripts = Timings.Measure("javascript collect", () => JavaScriptSyntax.Collect(module));
        var (scriptErrors, scriptNote) = Timings.Measure("javascript check", () => JavaScriptSyntax.Check(scripts));
        var errors =
            all.Where(m => m.Type == OutSystems.Model.ValidationMessageType.Error).Concat(scriptErrors).ToArray();
        var allWarnings = all.Where(m => m.Type == OutSystems.Model.ValidationMessageType.Warning).ToArray();
        var warnings = args.Contains("--warnings") ? allWarnings : null;
        var name = ((OutSystems.Model.Applications.IModule)module).Name;
        // `summary` comes first, so output cut short still shows the totals.
        Emit(new
        {
            summary = new { module = name, errors = errors.Length, warnings = allWarnings.Length },
            note = scriptNote,
            errorCount = errors.Length,
            errors = Model.Grouped(errors, module: name),
            warningCount = warnings?.Length,
            warnings = warnings is null ? null : Model.Grouped(warnings, module: name)
        });
        return errors.Length == 0 ? 0 : 1;
    }

    // `oml inspect --header <file.oml>...` and `oml inspect --header --diff <a> <b>`: the module header, read without
    // loading the model (name, version, upgrade level, key, hashes, signature, type). Fast and never touches the module
    // content.
    static int? CmdMeta(List<string> args)
    {
        if (args.Count < 2) return null;
        if (args[1] == "--diff")
        {
            if (args.Count != 4) return null;
            var diff = MetaDiff(args[2], args[3]);
            Emit(diff);
            return diff.GetType().GetProperty("error") is null ? 0 : 1;
        }
        var results = new List<object>();
        var failed = false;
        // --in <folder>: the header of every module file in it (packages get the package note).
        var files = args[1] == "--in" ? args.Count == 3 && Directory.Exists(args[2])
                ? Directory.EnumerateFiles(args[2])
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oml" or ".oap" or ".osp")
                    .Order(StringComparer.OrdinalIgnoreCase).ToList()
                : throw new CliError(
                    args.Count == 3 ? $"Folder not found: {args[2]}" : "inspect --header --in takes one folder.", 2)
            : args.Skip(1).ToList();
        if (files.FirstOrDefault(f => f.StartsWith("--", StringComparison.Ordinal)) is { } option)
            throw new CliError(
                $"inspect --header does not take {option}; it takes module files, --in <folder>, or --diff <a> <b>.",
                2);
        foreach (var file in files)
        {
            // A package is not a module: its zip would read as an "older ZIP module" with an empty header.
            if (Model.IsPackage(file))
            {
                failed = true;
                results.Add(
                    new
                    {
                        path = Path.GetFullPath(
                        file),
                        error = $"{Model.PackageKind(file)}, not a module. {Model.PackageNext(file)}"
                    });
                continue;
            }
            var info = ModuleHeader.Read(file);
            if (info is null)
            {
                failed = true;
                results.Add(
                    new
                    {
                        path = Path.GetFullPath(
                        file),
                        error = "not a readable module (old ZIP modules are not decoded)"
                    });
            }
            else
                results.Add(
                    new
                    {
                        path = Path.GetFullPath(file),
                        info,
                        ui = info.ESpaceType is { Length: > 0 } t
                        ? WebUi.UiType(t) : null
                    });
        }
        Emit(results.Count == 1 ? results[0] : results);
        return failed ? 1 : 0;
    }

    static object MetaDiff(string a, string b)
    {
        var left = ModuleHeader.Read(a);
        var right = ModuleHeader.Read(b);
        if (left is null || right is null)
            return new { error = left is null ? $"cannot read {a}" : $"cannot read {b}" };
        var differing = new List<object>();
        void Compare(string field, object? l, object? r)
        {
            if (!Equals(l, r)) differing.Add(new { field, left = l, right = r });
        }
        Compare("name", left.Name, right.Name);
        Compare("version", left.Version, right.Version);
        Compare("lastUpgradeVersion", left.LastUpgradeVersion, right.LastUpgradeVersion);
        Compare("key", left.Key, right.Key);
        Compare("contentHash", left.ContentHash, right.ContentHash);
        Compare("generalHash", left.GeneralHash, right.GeneralHash);
        Compare("signature", left.Signature, right.Signature);
        Compare("elementsOrderVersion", left.ElementsOrderVersion, right.ElementsOrderVersion);
        Compare("compilationUnitsListVersion", left.CompilationUnitsListVersion, right.CompilationUnitsListVersion);
        Compare("eSpaceType", left.ESpaceType, right.ESpaceType);
        Compare("valid", left.Valid, right.Valid);
        Compare("needsRecover", left.NeedsRecover, right.NeedsRecover);
        Compare("productId", left.ProductId, right.ProductId);
        Compare("lastChangedBy", left.LastChangedBy, right.LastChangedBy);
        Compare("lastModifiedUtc", left.LastModifiedUtc, right.LastModifiedUtc);
        Compare("isTemplatesBundle", left.IsTemplatesBundle, right.IsTemplatesBundle);
        Compare("hasLuvUpgrade", left.HasLuvUpgrade, right.HasLuvUpgrade);
        return new { a = Path.GetFullPath(a), b = Path.GetFullPath(b), same = differing.Count == 0, differing };
    }

    // `oml expression "<text>"`: parse an expression; ok when it parses, error otherwise (exit 1).
    static int? CmdExpr(List<string> args)
    {
        if (args is [_, "--corpus", var corpus]) return ExprCorpus(corpus);
        if (args.Count != 2) return null;
        var result = Expressions.TryParse(args[1]);
        if (result.Ok) return Emit(new { ok = true, canonical = result.Text });
        Emit(new { ok = false, error = result.Error });
        return 1;
    }

    // Maintainer check (`oml expression --corpus <module.oml>`, not in --help): parse every expression a valid module
    // holds. The module was saved by Service Studio, so each failure is a gap in the parser, not a bad expression.
    static int ExprCorpus(string path)
    {
        using var open = Model.Borrow(path);
        var m = open.Module;
        var failures = new List<object>(); // the first 50 only; `failed` counts all
        var (count, failed) = (0, 0);
        foreach (var o in ModuleReferences.Descendants((OutSystems.Model.IObjectSignature)m))
            foreach (var prop in o.GetType().GetProperties()
                .Where(
                    p =>
                        typeof(OutSystems.Model.IExpression).IsAssignableFrom(p.PropertyType)
                        && p.GetIndexParameters().Length == 0))
            {
                string? text; // an expression without Root is a literal (style classes, attribute text), not an expression
                try
                {
                    text = prop.GetValue(o) is OutSystems.Model.IExpression { Root: not null } e ? e.Text : null;
                }
                catch (Exception e) when (e is System.Reflection.TargetInvocationException or InvalidOperationException
                    or NotSupportedException)
                { continue; }
                if (string.IsNullOrWhiteSpace(text)) continue;
                count++;
                var parsed = Expressions.TryParse(text);
                if (parsed.Ok) continue;
                failed++;
                if (failures.Count < 50)
                    failures.Add(
                        new
                        {
                            owner = Model.OwnerName(o),
                            property = prop.Name,
                            text = SecretValue.IsSecret(o) ? SecretValue.Mask : text,
                            error = SecretValue.IsSecret(o) ? "not an expression (secret: details not shown)" : parsed.Error?.Message
                        });
            }
        return Emit(
            new { module = Path.GetFullPath(path), expressions = count, failed, failures = failures.ToArray() });
    }
    static int? CmdOpenApi(List<string> args) => args.Count >= 2 ? OpenApi.Run(args) : null;

    // Writes a spec file; reads the two modules and never saves them.
    static int? CmdTest(List<string> args) => args.Count >= 4 && args[1] == "bdd" ? TestScaffold.Run(args)
        : args.Count >= 4 && args[1] == "scenarios" ? Scenarios.Run(args)
        : args.Count >= 4 && args[1] == "data" && args[2] == "module" ? TestDataModule.Run(args) : null;

    static int? CmdArchitecture(List<string> args) => Architecture.Run(args);

    static int? CmdCheck(List<string> args) => Check.Run(args);

    static int? CmdDbAudit(List<string> args) => DbAudit.Run(args);

    static int? CmdDocsSite(List<string> args) => DocsSite.Run(args);

    static int? CmdReview(List<string> args) => Review.Run(args);

    static int? CmdArchitectureRender(List<string> args)
    {
        if (args.Count != 3) return null;
        var output = Path.GetFullPath(args[2]);
        if (File.Exists(output))
            throw new CliError(
                $"Output already exists: {output}. Use a new output path, or delete that file first.", 2);
        try
        {
            var html = ArchitecturePage.Render(File.ReadAllText(args[1]));
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
            writer.Write(html);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new CliError(e.Message, 2); }
        return Emit(new { output });
    }
}
