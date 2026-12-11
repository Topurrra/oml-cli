using System.Globalization;
using System.Security.Cryptography;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Core.StudioLink;
using OmlCli.Shared;
using OutSystems.Model.Enumerations;

namespace OmlCli.Core.Commands;

// Commands that create or change a module file: new, apply, install.
public static partial class Cli
{
    static int? CmdNew(List<string> args)
    {
        if (args.Count < 2) return null;
        if (args.Contains("--templates")) return CmdTemplates(args);
        if (args.Contains("--from-template"))
        {
            if (Opt(args, "--from-template") is not { } from || from.StartsWith("--", StringComparison.Ordinal)
                || args.Contains("--template"))
                throw new CliError("--from-template requires a .oml path and cannot be combined with --template", 2);
            return TemplateCreation.Run(args[1], from, Opt(args, "--name"), Opt(args, "--kind"));
        }
        if (args.Contains("--template") && Opt(args, "--template") is null)
            throw new CliError("--template requires a template name or exported .oml path.", 2);
        return Opt(args, "--template") is { } template ? Templates.New(args[1], template, Opt(args, "--name"))
            : New(args[1], Opt(args, "--name"), Opt(args, "--kind"));
    }

    static int? CmdApply(List<string> args)
    {
        if (args.Contains("--batch")) return CmdApplyBatch(args);
        if (args.Count < 3) return null;
        var positional = new List<string>();
        var describe = new List<string>();
        var describeCreated = false;
        var userApproved = false;
        string? report = null;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--describe" && i + 1 < args.Count)
                describe.AddRange(
                    args[++i].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            else if (args[i] == "--describe-created") describeCreated = true;
            else if (args[i] == "--user-approved") userApproved = true;
            else if (args[i] == "--report" && i + 1 < args.Count
                && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) report = args[++i];
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
                throw new CliError(
                    $"apply accepts --describe <A,B,...>, --describe-created, --report <report.json> and --user-approved, not '{args[i]}'.",
                    2);
            else positional.Add(args[i]);
        }
        // The last path is a spec (.json, .jsonc): no staged path, so apply changes the module itself
        // (Apply.InPlaceAllowed).
        var inPlace =
            positional.Count >= 2
            && (positional[^1].EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || positional[^1].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase));
        if (inPlace)
            return Apply.Run(
                positional[0],
                positional.Skip(1).ToList(),
                null,
                new ApplyOptions(describe, describeCreated, userApproved),
                report);
        if (positional.Count < 3)
            throw new CliError(
                "apply needs <source.oml> <spec.json>... <staged-out.oml>"
                    + (Apply.InPlaceAllowed ? ", or <module.oml> <spec.json>... to change the module itself." : "."),
                2);
        return Apply.Run(
            positional[0],
            positional.Skip(1).SkipLast(1).ToList(),
            positional[^1],
            new ApplyOptions(describe, describeCreated, userApproved),
            report);
    }

    static int? CmdInstall(List<string> args)
    {
        var allow = args.Contains("--allow-existing-errors");
        var rest = args.Where(a => a != "--allow-existing-errors").ToList();
        if (rest.Contains("--batch"))
            return rest.Count == 3 && rest[1] == "--batch" ? InstallBatch(rest[2], allow) : null;
        return rest.Count == 3 ? Install(rest[1], rest[2], allow) : null;
    }

    // `oml spec check <spec.json> --module <source.oml>`: the launcher calls this. It runs the whole apply build on
    // the loaded module, in memory and without a save, so every name resolves exactly as in apply. Returns the
    // problems as a JSON array of {path, message}.
    public static string SpecCheckNames(string serviceStudioDir, string source, string[] specs)
    {
        Model.ServiceStudioDir = serviceStudioDir;
        var problems = new System.Text.Json.Nodes.JsonArray();
        void Add(string path, string message) =>
            problems.Add(new System.Text.Json.Nodes.JsonObject { ["path"] = path, ["message"] = message });
        try
        {
            Timings.Measure("selfTestCheck", SelfTest.EnsurePassed);
            var (_, report) =
                Apply.Execute(
                    source,
                    specs,
                    Path.Combine(Path.GetTempPath(), $"oml-check-{Guid.NewGuid():N}.oml"),
                    null,
                    dryRun: true);
            var node = System.Text.Json.JsonSerializer.SerializeToNode(report)!;
            foreach (var p in node["problems"]?.AsArray() ?? [])
            {
                // "edit[0]: no element ..." or "entity Order: ...": the text before the first ": " is the path.
                var text = p?.GetValue<string>() ?? "";
                var colon = text.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0) Add(text[..colon], text[(colon + 2)..]); else Add("", text);
            }
            foreach (var group in node["newErrors"]?.AsArray() ?? [])
                foreach (var sample in group!["samples"]!.AsArray())
                    Add(
                        sample!["owner"]?.GetValue<string>() ?? "",
                        sample["message"]!.GetValue<string>(
                            ) + (sample["detail"]?.GetValue<string>() is { Length: > 0 } detail ? " " + detail : ""));
            // New warnings as apply reports them (a Long Integer into an Integer, ...), with apply's hint: apply's
            // report counts each one as a defect too.
            foreach (var group in node["newWarnings"]?.AsArray() ?? [])
                foreach (var sample in group!["samples"]?.AsArray() ?? [])
                    Add(
                        sample!["owner"]?.GetValue<string>() ?? "",
                        "warning " + group["id"] + ": " + sample["message"]!.GetValue<string>()
                        + (sample["detail"]?.GetValue<string>() is { Length: > 0 } wd ? " " + wd : "")
                            + (group["hint"]?.GetValue<string>() is { Length: > 0 } hint ? " Hint: " + hint : ""));
        }
        catch (Exception e) when (e is CliError { ExitCode: not 2 } or ModelError) { Add("", e.Message); } // exit 2 (bad module, failed self-test) is not a spec problem
        return problems.ToJsonString();
    }

    internal static int New(string outPath, string? name, string? kind)
    {
        outPath = Path.GetFullPath(outPath);
        if (File.Exists(outPath))
            throw new CliError(
                $"Output already exists: {outPath}. Use a new output path, or delete that file first.", 2);
        if (Path.GetDirectoryName(outPath) is { Length: > 0 } folder && !Directory.Exists(folder))
            throw new CliError(
                $"The folder does not exist: {folder}. Create it first, or give an output path in an existing folder.",
                2);
        var services = Model.Services();
        var segmentation = Enum.Parse<SegmentationKind>(kind ?? "WebResponsive", ignoreCase: true);
        name ??= Path.GetFileNameWithoutExtension(outPath);
        using var module = services.CreateESpace(segmentation, name, "", false, services.NewKey());
        // Everything in a new module is created by this run: the author goes on what keeps history (see Authorship).
        var author = Authorship.Name;
        if (author is not null)
        {
            var (made, held) = Authorship.Touched(Authorship.Nothing(), ReviewModel.Read(module));
            Authorship.Stamp(module, author, made, held);
        }
        Model.Save(module, outPath);
        return Emit(new { created = outPath, name, kind = segmentation.ToString(), author });
    }

    // Validate, backup, copy, verify, restore on failure (skill section 16). The installed file is verified by its
    // SHA-256 against the exact bytes that were validated, so loading those same bytes again would add nothing.
    internal static int Install(string staged, string target, bool allowExisting = false)
    {
        var plan = InstallCheck(staged, target, allowExisting);
        var result = System.Text.Json.JsonSerializer.SerializeToNode(InstallWrite(plan, plan.Bytes))!.AsObject();
        // The publish, when the project profile says to run it without asking or leaves it to the user (ProfileSteps).
        if (ProfileSteps.Publish(plan.Target.Contains(' ') ? $"\"{plan.Target}\"" : plan.Target) is { } next)
            result["next"] = next;
        return Emit(result);
    }

    // The checks of an install, up to the point where it would write. Throws the refusal the single install gives.
    internal record InstallPlan(string Staged, string Target, byte[] Bytes, string Hash, object[]? ExistingErrors);

    internal static InstallPlan InstallCheck(string staged, string target, bool allowExisting)
    {
        staged = Path.GetFullPath(staged);
        target = Path.GetFullPath(target);
        if (!File.Exists(staged) || !File.Exists(target)) throw new CliError("Both staged and target must exist.", 2);
        if (string.Equals(staged, target, StringComparison.OrdinalIgnoreCase))
            throw new CliError("Staged and target are the same file.", 2);
        // The order is staged first, then target. A target in a staged folder, from a file outside one, is the swapped
        // order: it would copy the real module over the staged change.
        static bool InStaged(string path) =>
            Path.GetDirectoryName(path)!.Split(Path.DirectorySeparatorChar)
                .Any(p => p.Equals("staged", StringComparison.OrdinalIgnoreCase));
        if (InStaged(target) && !InStaged(staged))
            throw new CliError(
                $"The arguments look swapped: the target {target} is in a staged folder and the file to install is not. The order is oml install <staged.oml> <target.oml>. Nothing installed.",
                2);
        if (Model.IsModulePath(target) && !target.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new CliError(
                $"The target {target} is a backup. Install over the module itself; to go back to a backup, install the backup as the staged file. Nothing installed.",
                2);
        // An OutSystems application's module is never changed: the staged file stays a staged file.
        PlatformGuard.RefuseFile(target);

        var bytes = File.ReadAllBytes(staged);
        var validatedHash = Convert.ToHexString(SHA256.HashData(bytes));
        object[]? existingErrors = null;
        using (var module = Model.Load(bytes, "load staged", staged))
        {
            var stagedErrors = Model.Errors(module, "validate staged");
            if (stagedErrors.Length > 0)
            {
                // Which staged errors does the target already have (same id and owner path)?
                StudioGuards.ErrorKey Key(OutSystems.Model.IValidationMessage e) =>
                    new(e.Id, Model.OwnerName(e.Owner) ?? "");
                var keys = stagedErrors.Select(Key).ToList();
                var added = keys.Count;
                try
                {
                    using var old = Model.Load(target);
                    added =
                        StudioGuards.SplitErrors(keys, Model.Errors(old, "validate target").Select(Key)).added.Count;
                }
                catch (Exception e) when (e is CliError or ModelError or IOException or UnauthorizedAccessException) { } // an unreadable target: every staged error counts as new
                if (StudioGuards.InstallRefusal(stagedErrors.Length, added, allowExisting) is { } refusal)
                    throw new CliError(refusal);
                existingErrors = Model.Grouped(stagedErrors);
            }
        }

        if (new FileInfo(target).IsReadOnly)
            throw new CliError($"Target is read-only: {target}. Nothing installed.", 2);
        return new InstallPlan(staged, target, bytes, validatedHash, existingErrors);
    }

    // `bytes` are the validated bytes; a batch passes them again from disk after it checked their hash.
    static object InstallWrite(InstallPlan plan, byte[] bytes)
    {
        var (target, validatedHash, existingErrors) = (plan.Target, plan.Hash, plan.ExistingErrors);
        var backup = WriteWithBackup(target, bytes, validatedHash);
        if (existingErrors is not null)
            return new
            {
                installed = target,
                backup,
                sha256 = validatedHash,
                existingErrors,
                note = "The staged file has errors, and the target already had every one of them (--allow-existing-errors). No new error was added."
            };
        return new { installed = target, backup, sha256 = validatedHash };
    }

    // The write of an install, also used by an apply in place: a backup next to the target (checked by hash), the new
    // bytes over it (checked against validatedHash), the target restored from the backup on failure. Returns the
    // backup.
    internal static string WriteWithBackup(string target, byte[] bytes, string validatedHash)
    {
        PlatformGuard.RefuseFile(target);   // every write over a module comes here: the last check
        // Two changes of one module in the same second (applies in place in one oml batch) each keep their own backup.
        var stamp = string.Create(CultureInfo.InvariantCulture, $"{target}.{DateTime.Now:yyyyMMdd-HHmmss}");
        var backup = stamp + ".bak";
        for (var n = 1; File.Exists(backup); n++) backup = $"{stamp}-{n}.bak";
        var targetHash = Timings.Measure("backup", () =>
        {
            var hash = Hash(target);
            File.Copy(target, backup);
            if (Hash(backup) != hash) throw new CliError("Backup hash mismatch; nothing installed.", 2);
            return hash;
        });

        Timings.Measure("copy", () =>
        {
            string? failure = null;
            try
            {
                File.WriteAllBytes(target, bytes);
                if (Hash(target) != validatedHash)
                    failure = "the installed hash differs from the validated staged file";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failure = e.Message; }
            if (failure is null) return;
            // A write that failed before it changed anything (a locked file) leaves the target as it was: say so.
            if (TryHash(target) == targetHash)
                throw new CliError(
                    $"Nothing installed: {failure} The target is unchanged; backup kept at {backup}.", 2);
            try { File.Copy(backup, target, overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliError(
                    $"Install failed ({failure}), and restoring the backup failed too ({e.Message}). Copy {backup} over {target} by hand.",
                    2);
            }
            throw new CliError($"Install failed ({failure}). The target was restored from {backup}.");
        });
        return backup;
    }

    static string? TryHash(string path)
    {
        try { return Hash(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
