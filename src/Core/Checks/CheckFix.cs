#if !OML_READONLY
using System.Diagnostics;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// Safe deterministic auto-fixes for `oml check --fix <out.oml>`.
// Never mutates the input file in place: writes a new staged .oml and runs validation on the result.
static class CheckFix
{
    static readonly Regex SecretName =
        new(@"password|passwd|secret|token|api_?key|private_?key|access_?key|client_?key|connection_?string|credential",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record FixEntry(string rule, string element, string detail);

    public static int Run(List<string> args, Stopwatch watch)
    {
        var files = new List<string>();
        string? outPath = null;
        var dryRun = false;
        var force = false;
        HashSet<string>? onlyRules = null;

        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--fix-dry-run") { dryRun = true; continue; }
            if (a == "--force") { force = true; continue; }
            if (a == "--fix" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                if (outPath is not null) throw new CliError("Duplicate --fix option.", 2);
                outPath = Path.GetFullPath(args[++i]);
                continue;
            }
            if (a == "--only-rules" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                onlyRules = args[++i]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            if (a == "--in" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                files.Add(args[++i]);
                continue;
            }
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                files.Add(a);
                continue;
            }
            throw new CliError(
                "check --fix accepts <module.oml> --fix <out.oml> [--fix-dry-run] [--only-rules r1,r2] [--force].", 2);
        }

        if (files.Count != 1)
            throw new CliError("check --fix expects exactly one .oml module file.", 2);
        var input = Path.GetFullPath(files[0]);
        if (!Model.IsModulePath(input) || !File.Exists(input))
            throw new CliError($"Module file not found: {input}", 2);

        if (!dryRun)
        {
            if (outPath is null)
                throw new CliError("check --fix requires --fix <out.oml> (or use --fix-dry-run).", 2);
            if (string.Equals(input, outPath, StringComparison.OrdinalIgnoreCase))
                throw new CliError("Refusing to overwrite input .oml in place. Choose a new output path.", 2);
            if (!force && (File.Exists(outPath) || Directory.Exists(outPath)))
                throw new CliError($"Output already exists: {outPath}. Use a new path or add --force.", 2);
        }

        bool Allow(string rule) => onlyRules is null || onlyRules.Contains(rule);
        var applied = new List<FixEntry>();
        var validationErrors = 0;

        using var m = Model.Load(input);
        var all = DbAudit.OwnObjects(m);

        // 1. aggregate-unlimited: set MaxRecords = 50 on screen/block aggregates with empty MaxRecords.
        if (Allow("aggregate-unlimited"))
        {
            foreach (var o in all.OfType<IAggregate>())
            {
                if (o.MaxRecords is not null && !string.IsNullOrWhiteSpace(o.MaxRecords.Text)) continue;
                var owner = o.Parent is IScreenSignature ? o.Parent : null;
                if (owner is null) continue;
                try
                {
                    if (!dryRun) Reflect.Call(o, "SetMaxRecords", "50");
                    applied.Add(new("aggregate-unlimited", $"{Model.NameOf(owner)}.{o.Name}", "Set MaxRecords to 50."));
                }
                catch { /* skip if read-only in this model */ }
            }
        }

        // 2. public-entity-writable: mark public non-static non-client entities ExposeReadOnly = true.
        if (Allow("public-entity-writable"))
        {
            foreach (var e in m.Entities.OfType<IEntity>())
            {
                if (!e.Public || e.ExposeReadOnly) continue;
                if (Reflect.Get(e, "EntityKind")?.ToString() is "Static" or "Client") continue;
                try
                {
                    if (!dryRun) e.ExposeReadOnly = true;
                    applied.Add(new("public-entity-writable", e.Name, "Set ExposeReadOnly = true."));
                }
                catch { /* skip if read-only */ }
            }
        }

        // 3. site-property-secret: mark secret-named Text site properties IsSecret = true.
        if (Allow("site-property-secret"))
        {
            foreach (var sp in m.SiteProperties.OfType<ISiteProperty>())
            {
                if (sp.IsSecret || !ReferenceEquals(sp.DataType, m.TextType) || !SecretName.IsMatch(sp.Name)) continue;
                try
                {
                    if (!dryRun) sp.IsSecret = true;
                    applied.Add(new("site-property-secret", sp.Name, "Set IsSecret = true."));
                }
                catch { /* skip if read-only */ }
            }
        }

        // 4. escape-content-off: set EscapeContent = true on HTMLInjection-flagged Traditional expressions.
        if (Allow("escape-content-off"))
        {
            var seen = new HashSet<object>();
            foreach (var msg in Model.All(m).Where(v => v.Id == "HTMLInjection" && v.Owner is not null))
            {
                var owner = msg.Owner!;
                if (!seen.Add(owner)) continue;
                if (Reflect.Get(owner, "EscapeContent") is not false) continue;
                try
                {
                    if (!dryRun) Reflect.Property(owner, "EscapeContent")?.SetValue(owner, true);
                    applied.Add(new("escape-content-off", Model.NameOf(owner) ?? "(expression)", "Set EscapeContent = true."));
                }
                catch { /* skip if read-only */ }
            }
        }

        // 5. missing-description: add a clean factual description on empty public elements, timers, and site properties.
        if (Allow("missing-description"))
        {
            void DescribeIfEmpty(object target, string kind, string name)
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                if (Reflect.Get(target, "Description") is string cur && !string.IsNullOrWhiteSpace(cur)) return;
                var prop = Reflect.Property(target, "Description");
                if (prop is null || !prop.CanWrite) return;
                try
                {
                    var text = $"{kind} {name}.";
                    if (!dryRun) prop.SetValue(target, text);
                    applied.Add(new("missing-description", name, $"Set description to \"{text}\"."));
                }
                catch { /* skip if read-only */ }
            }

            foreach (var e in ModuleReferences.Elements(m).Where(e => Reflect.Get(e, "Public") is true).Distinct())
                DescribeIfEmpty(e, Architecture.ElementKind(e), Model.NameOf(e) ?? "");
            foreach (var t in m.Timers)
                DescribeIfEmpty(t, "Timer", Model.NameOf(t) ?? "");
            foreach (var sp in m.SiteProperties)
                DescribeIfEmpty(sp, "SiteProperty", Model.NameOf(sp) ?? "");
        }

        if (!dryRun && outPath is not null)
        {
            Model.Save(m, outPath);
            using var saved = Model.Load(outPath);
            validationErrors = Model.All(saved).Count(v => v.Type == ValidationMessageType.Error);
        }

        return Cli.Emit(new
        {
            input,
            output = dryRun ? null : outPath,
            dryRun,
            appliedCount = applied.Count,
            applied,
            validationErrors,
            elapsedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 3),
        });
    }
}
#endif
