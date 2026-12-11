using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Terminal;
using OmlCli.Specs;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

static partial class DocSearch
{
    // Sections of a markdown text: the text under the first heading, then one entry per heading of level 2 or more with
    // the text up to the next heading. With rows, each table row is an entry of its own (title: its first cell). With
    // numbered, each numbered line is one too (rules.md: "Rule 2: Never delete or rebuild entity data").
    internal static List<SearchDoc> Markdown(
        string text, string name, string kind, Func<string?, string> open, bool rows, bool numbered = false)
    {
        var docs = new List<SearchDoc>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        // YAML front matter (the OutSystems docs start with summary and tags): left out of the sections, so the first
        // heading is the page's title and its sections carry it; the one-line summary goes to the page entry's keys.
        string? summary = null;
        if (lines.Length > 2 && lines[0].Trim() == "---" && Array.FindIndex(lines, 1, l => l.Trim() == "---") is var end
            && end > 0)
        {
            summary =
                lines.Take(end).Select(l => Regex.Match(l, @"^summary:\s*(.+)$"))
                    .FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim().Trim('"');
            lines = lines[(end + 1)..];
        }
        var fence = false;
        string topTitle = name;
        SearchDoc? current = null;
        var body = new List<string>();
        string[]? header = null;
        void Close()
        {
            if (current is null) return;
            current.Body = string.Join("\n", body).Trim();
            docs.Add(current);
            body.Clear();
        }
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            var heading = fence ? Match.Empty : Regex.Match(line, @"^(#{1,6}) (.+?)\s*$");
            if (heading.Success)
            {
                Close();
                var title = Regex.Replace(heading.Groups[2].Value, @"\s*\{\s*#[^}]*\}\s*$", ""); // "Title { #anchor }" in the OutSystems docs
                if (heading.Groups[1].Length == 1 && current is null)
                {
                    topTitle = title;
                    current = new SearchDoc
                    {
                        Id = name,
                        Kind = kind,
                        Title = title,
                        Open = open(null),
                        Keys = summary is null ? name : name + "\n" + summary
                    };
                }
                else
                    current = new SearchDoc
                    {
                        Id = $"{name}#{SpecDocs.Slug(title)}",
                        Kind = kind,
                        Title = Plain(title),
                        Open = open(Clip(SpecDocs.Slug(title), 80)),
                        Keys = topTitle
                    };
                header = null;
                continue;
            }
            current ??= new SearchDoc { Id = name, Kind = kind, Title = topTitle, Open = open(null), Keys = name };
            // Without rows (warnings.md, whose rows are warning entries of their own), a table stays out of the
            // section's text, so the section does not outrank the row that answers.
            if (rows || fence || !line.StartsWith('|')) body.Add(line);
            if (numbered && !fence && Regex.Match(line, @"^(\d+)\. (.+)$") is { Success: true } item)
            {
                docs.Add(RuleEntry(current, kind, topTitle, item.Groups[1].Value, item.Groups[2].Value));
                continue;
            }
            if (!rows || fence || !line.StartsWith('|')) { if (!line.StartsWith('|')) header = null; continue; }
            var cells = line.Trim().Trim('|').Split(" | ").Select(c => c.Trim()).ToArray();
            if (header is null) { header = cells; continue; }
            if (Regex.IsMatch(line, @"^[\s|:-]+$")) continue; // the |---|---| line under the header
            var first = Plain(cells[0]);
            if (first.Length == 0) continue;
            docs.Add(RowEntry(current, kind, topTitle, cells, first));
        }
        Close();
        return docs;
    }

    static SearchDoc RuleEntry(SearchDoc section, string kind, string topTitle, string rule, string text)
    {
        var lead = Regex.Match(text, @"^\*\*(.+?)\*\*") is { Success: true } bold ? bold.Groups[1].Value : text;
        return new SearchDoc
        {
            Id = $"{section.Id}/rule-{rule}",
            Kind = kind,
            Title = $"Rule {rule}: {Plain(lead).TrimEnd('.', ':')}",
            Open = section.Open,
            Parent = section.Id,
            Keys = topTitle,
            Names = [$"rule {rule}"],
            Body = Plain(text),
        };
    }

    static SearchDoc RowEntry(SearchDoc section, string kind, string topTitle, string[] cells, string first) => new()
    {
        Id = $"{section.Id}/{Clip(SearchText.Norm(first), 40)}",
        Kind = kind,
        Title = first,
        Open = section.Open,
        Parent = section.Id,
        Keys = section.Title + "\n" + topTitle,
        Names = Regex.Matches(cells[0], "`([^`]+)`").Select(m => m.Groups[1].Value).Append(first).ToArray(),
        Body = string.Join("; ", cells.Skip(1).Select(Plain).Where(c => c.Length > 0)),
    };

    static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    // Markdown marks out of a table cell or title: backticks, bold, links.
    static string Plain(string s) =>
        Regex.Replace(s.Replace("`", "").Replace("**", ""), @"\[([^\]]+)\]\([^)]*\)", "$1").Trim();

    static IEnumerable<SearchDoc> Spec()
    {
        var aliases = SpecDocs.AliasTargets().ToLookup(a => a.Heading, a => a.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var s in SpecDocs.Sections.Where(s => s.Title != "Spec keys"))
        {
            var names = aliases[s.Title].ToArray();
            var section =
                Markdown(string.Join("\n", s.Body), "spec#" + s.Anchor, "spec", _ => SpecOpen(s.Title), rows: true);
            // The parser saw no heading: its one entry without a parent is the section itself, the others are its rows.
            var main = section.Single(d => d.Parent is null);
            main.Title = s.Title;
            main.Keys = string.Join(" ", names);
            main.Names = names;
            foreach (var row in section.Where(d => d.Parent is not null)) row.Keys = s.Title;
            foreach (var d in section) yield return d;
        }
        foreach (var (keys, description, sectionTitle) in SpecDocs.Index)
        {
            if (keys.Length == 0) continue;
            var shown = keys.Length > 1 ? keys.Where(k => k != "flow").ToArray() : keys; // as `oml spec` lists them
            yield return new SearchDoc
            {
                // The section of this row, not `oml spec <key>`: a key such as screens has one row per UI kind.
                Id = "key:" + shown[0],
                Kind = "key",
                Title = string.Join(", ", shown),
                Open = SpecOpen(Plain(sectionTitle)),
                Keys = sectionTitle,
                Names = keys,
                Body = Plain(description),
            };
        }
    }

    static string SpecOpen(string title) => title.Contains(' ') ? $"oml spec \"{title}\"" : $"oml spec {title}";

    // A recipe: its header comment (what it builds, the base, related keys) and the keys, node kinds, widget types and
    // edit operations it uses.
    static IEnumerable<SearchDoc> Recipes()
    {
        const string prefix = "OmlCli.recipes.";
        foreach (var resource in typeof(DocSearch).Assembly.GetManifestResourceNames()
            .Where(
                n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".jsonc", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal))
        {
            var name = resource[prefix.Length..^6];
            var text = SpecDocs.Resource(resource);
            yield return new SearchDoc
            {
                Id = "recipe:" + name,
                Kind = "recipe",
                Title = name,
                Open = $"skill/recipes/{name}.jsonc",
                Names = [name],
                Body = RecipeHeader(text),
                Keys =
                    string.Join(
                        " ",
                        Regex.Matches(text, @"""([A-Za-z][A-Za-z0-9]*)""\s*:").Select(m => m.Groups[1].Value)
                    .Concat(
                        Regex.Matches(text, @"""(?:kind|op|type)""\s*:\s*""([A-Za-z][A-Za-z0-9 ]*)""")
                            .Select(m => m.Groups[1].Value))
                    .Distinct(StringComparer.Ordinal)),
            };
        }
    }

    // One entry per usage line of `oml --help` (CliUsage): commands that no doc topic describes, such as `oml image`,
    // are found too ("convert png to svg"). The title is `oml <command>`, the text the line's description, then its
    // usage; `oml <command> --help` prints the command's lines. Lines of one command share that command, so only the
    // best one is shown. A usage title instead scored 0.008 MRR higher on tune but flagged 3 more answerable queries as
    // weak. The new form of a merged command is its own entry ("command:doc library", opened by `oml doc library
    // --help`).
    static IEnumerable<SearchDoc> Commands() =>
        CliUsage.Text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith("oml ", StringComparison.Ordinal)).Select(line =>
        {
            var command = FormOf(line) ?? line.Split(' ')[1];
            var described = Regex.Match(line, @"^(.+?)\s+\(([^()]+)\)$");
            // The dashboard opens `oml <one or two words> --help`; a longer form opens its command's help.
            var help = command.Split(' ').Length <= 2 ? command : command.Split(' ')[0];
            return new SearchDoc
            {
                Id = "command:" + command,
                Kind = "command",
                Title = "oml " + command,
                Open = $"oml {help} --help",
                TitleIsName = false,
                // Scored: the command name (title) and the curated CommandWords only. The usage line's description is
                // shown as the snippet but never scored: a word in it ("turns") made a command outrank the doc section
                // for unrelated queries.
                Body = CommandWords.GetValueOrDefault(command, ""),
                Shown = described.Success ? described.Groups[2].Value + "\n" + described.Groups[1].Value : line,
            };
        });

    static string? FormOf(string line)
    {
        if (!line.StartsWith("oml ", StringComparison.Ordinal)) return null;
        var words = line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeWhile(w => !w.StartsWith('(')).ToList();
        string[] forms =
        [
            "inspect --header", "inspect --stats", "doc library", "doc warning", "doc recipes",
            "spec model-types", "spec widget-types", "spec expr", "new --templates",
            "learn usage", "menu explorer", "doctor --selftest --show", "dashboard --change", "map mock",
        ];
        foreach (var form in forms)
        {
            var parts = form.Split(' ');
            if (words.Count > 0 && words[0] == parts[0] && parts.Skip(1).All(p =>
                p.StartsWith("--", StringComparison.Ordinal) ? words.Contains(p) : words.Count > 1 && words[1] == p))
                return form;
        }
        return null;
    }

    // The words a developer uses for what a command does, when the usage line does not hold them ("get a module into a
    // file" for pull). Tuned on the commands set of tests/search-bench.json; the usage text stays short for oml --help.
    static readonly Dictionary<string, string> CommandWords = new()
    {
        ["pull"] = "get save download open module from service studio into a file",
        ["publish"] = "publish 1-click deploy module to the server",
        ["references"] = "refresh update references dependencies producers",
        ["review"] = "what changed difference compare two versions before after code review diff",
        ["find"] =
            "which module defines owns where is defined producer consumer search elements by words text description logic all modules across folder",
        ["inspect"] = "overview list entities screens actions blocks contents summary of a module",
        ["describe"] = "what does an element server action screen entity do details explain",
        ["tree"] = "object tree nodes paths of an action or screen",
        ["doctor"] = "check setup working installed diagnose health problem",
        ["studio"] = "service studio reachable connected running open modules mcp",
        ["new"] = "create a new empty blank module",
        ["install"] = "copy staged module over the original target replace overwrite backup",
        ["spec expr"] = "expression valid parse syntax formula check",
        ["inspect --header"] = "module header version upgrade level key without loading",
        ["inspect --stats"] = "stats count elements kinds",
        ["query"] = "modelql graphql model graph query fields all elements of a type filter",
        ["doc library"] = "download outsystems documentation docs offline local copy",
        ["learn usage"] = "usage log slow slowest commands failures statistics",
        ["check"] = "code smells ai mentor quality lint technical debt",
        ["architecture"] = "layers violations dependencies graph cycles publish order of modules",
        ["memory"] = "remember decision notes next agent handoff brief project knowledge trap",
        ["batch"] = "many several commands one process batch steps",
        ["translations"] = "translations languages excel resx",
        ["openapi"] = "openapi swagger contract generate file rest api service",
        ["app"] = "unpack extract list oap osp package application",
        ["menu explorer"] = "explorer right click context menu entries",
        ["skills"] = "company team coding rules standards conventions skills",
        ["dashboard"] = "web dashboard developers browser",
        ["font"] = "font woff2 convert",
        ["image"] =
            "image resize convert optimize png jpeg webp svg ico favicon icon logo trace vector paths file size smaller compress",
        ["browser"] =
            "browser computer use manual qa e2e end to end test the running published app screen in a browser click buttons record clicking through what the screen shows",
    };

    // The comment lines before the JSON starts, without the slashes.
    internal static string RecipeHeader(string text) =>
        string.Join(
            "\n",
            text.Replace("\r\n", "\n").Split('\n')
                .TakeWhile(l => l.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Select(l => l.TrimStart()[2..].Trim()));
}
