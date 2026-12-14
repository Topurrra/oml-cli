using System.Globalization;
using System.Text;
using OmlCli.Core.Authoring;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OutSystems.Model;

namespace OmlCli.Core.StudioLink;

// `oml publish <file>` while a module of the same name is open in Service Studio. Service Studio's MCP cannot load a
// file into an open module (omlMerge takes only files of its own edit sessions, by hash). When the file differs from
// the open module only in plain texts (theme style sheets, script JavaScript), oml sets those texts in the open module
// through an edit session (applyModelApiCode, then omlMerge) and publishes it. The decisions are here; Studio.cs calls.
static class StudioPush
{
    // One text to set: eSpace.<Collection>.Named(<Name>).<Property> = <Text>.
    internal sealed record TextEdit(string Collection, string Kind, string Name, string Property, string Text);

    static readonly (string kind, string collection, string property)[] Texts =
    [
        ("theme", "MobileThemes", "StyleSheet"),
        ("script", "Scripts", "JavaScript"),
    ];

    // The texts to set in the open module, and every other difference (any one of them means the file cannot be
    // pushed).
    internal static (List<TextEdit> edits, List<string> other) Differences(IESpace open, IESpace file)
    {
        var (a, b) = (ReviewModel.Read(open), ReviewModel.Read(file));
        if (a.Key != b.Key) return ([], [$"the file is another module ({b.Module}) than the open one ({a.Module})"]);
        var changes = Review.Compare(a, b, new Dictionary<string, int>());
        var other = new List<string>();
        foreach (var c in changes)
        {
            var pushable = c.What == "changed" && Texts.Any(t => t.kind == c.Kind);
            if (!pushable)
            {
                other.Add(
                    c.What == "changed" ? $"{c.Kind} {c.Name}: {string.Join("; ", c.Details)}"
                        : $"{c.Kind} {c.Name} {c.What}");
                continue;
            }
            foreach (var d in c.Details.Where(d => !IsTextDetail(d))) other.Add($"{c.Kind} {c.Name}: {d}");
        }
        var edits = new List<TextEdit>();
        if (WebUi.IsTraditional(file))
        {
            if (changes.Count > 0)
                other.Add("a Traditional Web module: only Reactive and Mobile modules are changed this way");
            return (edits, other);
        }
        foreach (var (kind, collection, property) in Texts)
            foreach (var now in Content.Items(file, collection))
            {
                if (Model.NameOf(now) is not { } name) continue; // nothing to address an edit by
                if (Content.Items(open, collection).FirstOrDefault(x => Model.NameOf(x) == name) is not { } was)
                    continue; // an added one is in `other`
                var text = Reflect.Get(now, property) as string ?? "";
                if ((Reflect.Get(was, property) as string ?? "") != text)
                    edits.Add(new(collection, kind, name, property, text));
            }
        return (edits, other);
    }

    // Review's detail lines for a text property: "style sheet changed (...)", "JavaScript added (...)".
    static bool IsTextDetail(string detail) =>
        detail.StartsWith("style sheet ", StringComparison.Ordinal)
            || detail.StartsWith("JavaScript ", StringComparison.Ordinal);

    // Model API code that sets each whole text. Whole texts, not Replace anchors: an anchor with a line ending that
    // differs in the open module silently matches nothing. Service Studio refuses code that names `System`, so the
    // code uses no namespaces beyond OutSystems.Model and the `.Named` lookup.
    internal static string Code(IEnumerable<TextEdit> edits)
    {
        var code = new StringBuilder("eSpace => {\n");
        foreach (var e in edits)
            code.Append(
                CultureInfo.InvariantCulture,
                $"    eSpace.{e.Collection}.Named({Literal(e.Name)}).{e.Property} = {Literal(e.Text)};\n");
        return code.Append('}').ToString();
    }

    static string Literal(string text) => "@\"" + text.Replace("\"", "\"\"") + "\"";

    // After the edit: the edit-session file must hold exactly the file's texts; returns the ones that differ.
    internal static List<string> Mismatches(IESpace edited, IEnumerable<TextEdit> edits) =>
        edits.Where(
            e => Content.Items(edited, e.Collection).FirstOrDefault(x => Model.NameOf(x) == e.Name) is not { } item
                         || (Reflect.Get(item, e.Property) as string ?? "") != e.Text)
             .Select(e => $"{e.Kind} {e.Name}").ToList();

    // The refusal when the file differs in more than texts.
    internal static string Refusal(string module, List<string> other) =>
        $"'{module}' is open in Service Studio and this file differs from the open copy in more than theme style sheets and scripts " +
        $"({other.Count} difference{(other.Count == 1 ? "" : "s")}: {string.Join("; ", other)}). " +
        $"Service Studio's MCP cannot load a file into an open module. Close '{module}' in Service Studio and run again (oml then opens the file), " +
        $"or run 'oml publish {module}' to publish the open copy as it is.";

    // The hashes of the module's saved versions, newest first. Service Studio compares the server's hash with this
    // list: a file whose list lacks it is older than the server ("A concurrent publication was detected").
    internal static List<string> History(IESpace module)
    {
        var oml = module.GetType().GetProperty("Oml")?.GetValue(module);
        var versions =
            oml?.GetType().GetMethod("GetVersions", Type.EmptyTypes)?.Invoke(oml, null) as System.Xml.Linq.XElement;
        return versions?.Elements().Select(v => v.Attribute("GeneralHash")?.Value).OfType<string>().ToList() ?? [];
    }

    // Null when the file holds the open module's last saved version, or when that cannot be told. An edit-session
    // copy's own save is the newest entry of its list and was never on the server, so it does not count.
    internal static string? StaleBase(
        string module,
        string? openHash,
        IReadOnlyList<string> openHistory,
        string? fileHash,
        IReadOnlyList<string> fileHistory)
    {
        if (fileHistory.Count == 0) return null;
        var last = openHistory.FirstOrDefault(h => h != openHash);
        if (last is null || last == fileHash || fileHistory.Contains(last)) return null;
        return $"This file was built from an older version of '{module}' than the one open in Service Studio: it does not contain the open module's last saved version. " +
               $"Service Studio would answer 'A concurrent publication was detected'. Run: oml pull {module} --out <new.oml>, apply the spec to that file, and publish it. Nothing was changed.";
    }

    // After a push the open copy is the file plus the pushed texts, so nothing in the file may differ from it. Any
    // difference (the file changed since it was compared, or the comparison missed something) means the file holds work
    // the server does not have: it is never overwritten. Null when the copy may replace the file.
    internal static string? WriteBackRefusal(string module, IESpace copy, IESpace file)
    {
        var (edits, other) = Differences(copy, file);
        var found = edits.Select(e => $"{e.Kind} {e.Name}: {e.Property}").Concat(other).ToList();
        return found.Count == 0 ? null
            : $"the file differs from the open copy of '{module}' in {found.Count} place{(found.Count == 1 ? "" : "s")} ({string.Join("; ", found.Take(5))}{(found.Count > 5 ? "; ..." : "")}), " +
              "so it was kept as it is and those changes are not published";
    }

    // True when Service Studio's edit-session save is the file itself: then it says nothing about the open module.
    internal static bool IsTheFile(string saved, string file) =>
        string.Equals(Path.GetFullPath(saved), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);

    // Puts a new copy over a file, after a backup next to it (as oml install names them). Returns the backup's path.
    internal static string ReplaceWithBackup(string target, string copy)
    {
        var backup = string.Create(CultureInfo.InvariantCulture, $"{target}.{DateTime.Now:yyyyMMdd-HHmmss}.bak");
        for (var n = 1; File.Exists(backup); n++)
            backup = string.Create(CultureInfo.InvariantCulture, $"{target}.{DateTime.Now:yyyyMMdd-HHmmss}-{n}.bak");
        File.Copy(target, backup);
        File.Copy(copy, target, overwrite: true);
        return backup;
    }

    // Modules in the file's folder that reference this one (.oml files only). Unreadable files are skipped.
    internal static List<string> ConsumersInFolder(string file, string module)
    {
        var found = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.oml")
            .Where(p => !string.Equals(p, file, StringComparison.OrdinalIgnoreCase)))
            try
            {
                using var m = Model.Load(path);
                if (m.References.Any(r => r.Name == module)) found.Add(((OutSystems.Model.Applications.IModule)m).Name);
            }
            catch (Exception e) when (e is CliError or InvalidOperationException or InvalidDataException
                or IOException)
            { }   // an unreadable module cannot be a consumer
        return found;
    }

    // Service Studio's publish messages say "Upload Skipped" when the server already has this version: nothing new
    // deployed.
    internal static bool UploadSkipped(System.Text.Json.Nodes.JsonNode? result) =>
        result?["messages"] is System.Text.Json.Nodes.JsonArray messages
        && messages.Any(
            m =>
                m is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)
                && s.Contains("skipped", StringComparison.OrdinalIgnoreCase));
}
