using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

// The Impact page: `oml map impact ... --html` for the report (the map itself comes from ImpactMap in
// DashboardAgents.cs). It only reads the stored application map (no module, no Service Studio); the report is a new
// file in the work folder.
static partial class Dashboard
{
    static readonly Regex ProjectName = new("^[a-z0-9][a-z0-9-]{0,63}$");

    static async Task<Reply> ImpactReport(JsonObject body)
    {
        var temps = new List<string>();
        try
        {
            var args = new List<string> { "map", "impact" };
            var elements =
                (body["elements"] as JsonArray ?? []).Select(
                    v => v is JsonValue x && x.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0)
                        .ToList();
            if (elements.Count > 500) throw new BadInput("Give at most 500 elements, or a change file.");
            args.AddRange(elements.Select(ElementPath));

            // The change: a path, or one dropped file (what oml review or oml check --diff printed, or a list of
            // names).
            string? change = null;
            if (body["changeFiles"] is JsonArray { Count: > 0 } dropped)
            {
                if (dropped.Count > 1) throw new BadInput("Drop one change file.");
                var (folder, names) =
                    SaveUploads(new JsonObject { ["files"] = dropped.DeepClone() }, [".json", ".txt"]);
                temps.Add(folder);
                change = Path.Combine(folder, "in", names[0]);
            }
            else if (Str(body, "change") is not null)
                change = ExistingFile(body, "change", [".json", ".txt"], "a change file (.json or .txt)");
            if (change is not null) args.AddRange(["--change", change]);
            if (elements.Count == 0 && change is null)
                throw new BadInput("Type an element name, or give a change file.");

            // Versions: saved oml studio versions output, picked paths or dropped files.
            foreach (var item in body["versions"] as JsonArray ?? [])
                if (item is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim().Length > 0)
                    args.AddRange(
                        [
                            "--versions",
                            ExistingFile(
                                new JsonObject { ["path"] = text }, "path", [".json"], "a versions file (.json)")]);
            if (body["versionFiles"] is JsonArray { Count: > 0 } versionFiles)
            {
                var (folder, names) = SaveUploads(new JsonObject { ["files"] = versionFiles.DeepClone() }, [".json"]);
                temps.Add(folder);
                foreach (var name in names) args.AddRange(["--versions", Path.Combine(folder, "in", name)]);
            }

            if (Str(body, "project") is { } project)
            {
                if (!ProjectName.IsMatch(project))
                    throw new BadInput(
                        $"'{project}' is not a map name. Map names are lower-case letters, digits and hyphens.");
                args.AddRange(["--project", project]);
            }
            var html = Path.Combine(NewWorkFolder("impact"), "impact.html");
            args.AddRange(["--html", html]);
            var r = await Oml([.. args]);
            // Dropped files are named in words, not as the temporary path they had for one run.
            if (temps.Count > 0)
                r = r with
                {
                    Cli =
                        temps.Aggregate(
                            r.Cli, (cli, t) => cli.Replace(Path.Combine(t, "in") + Path.DirectorySeparatorChar, ""))
                };
            var extra = Report(html, null);
            extra["report"] = ImpactData(html); // the same report as data, for the page's plain-words summary
            return Wrap(r, extra);
        }
        finally { foreach (var t in temps) BestEffort.DeleteFolder(t); }
    }
}
