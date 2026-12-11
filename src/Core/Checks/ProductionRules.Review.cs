using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Types;

namespace OmlCli.Core.Checks;

sealed partial class ProductionRules
{
    // The data-changing keyword in a statement (rule 6), or null. SQL strings, quoted identifiers, parameters and
    // comments are not keywords; nested block comments are supported.
    public static string? DataChangingKeyword(string statement)
    {
        var tokens = new System.Text.StringBuilder();
        for (var i = 0; i < statement.Length;)
        {
            var c = statement[i];
            if (c == '-' && i + 1 < statement.Length && statement[i + 1] == '-')
            { while (i < statement.Length && statement[i] is not ('\n' or '\r')) i++; tokens.Append(' '); }
            else if (c == '/' && i + 1 < statement.Length && statement[i + 1] == '*')
            {
                i += 2; var depth = 1;
                while (i < statement.Length && depth > 0)
                    if (i + 1 < statement.Length && statement[i] == '/' && statement[i + 1] == '*') { depth++; i += 2; }
                    else if (i + 1 < statement.Length && statement[i] == '*' && statement[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else i++;
                tokens.Append(' ');
            }
            else if (c is '\'' or '"' or '[' or '{')
            {
                var end = c == '[' ? ']' : c == '{' ? '}' : c; i++;
                while (i < statement.Length)
                    if (statement[i++] == end) { if (i < statement.Length && statement[i] == end) i++; else break; }
                tokens.Append(' ');
            }
            else if (c == '@')
            {
                i++;
                while (i < statement.Length
                    && (char.IsLetterOrDigit(statement[i]) || statement[i] is '_' or '@' or '$' or '#')) i++;
                tokens.Append(' ');
            }
            else { tokens.Append(c); i++; }
        }
        var match =
            Regex.Match(
                tokens.ToString(),
                @"\b(DELETE|UPDATE|TRUNCATE|DROP|ALTER|MERGE)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    // `oml review`: one risk of a change. Info: worth a look, not a broken rule.
    internal sealed record Risk(int Rule, string Element, string Text, bool Info = false);

    // `oml review`: what the production rules say about the change from this module (the one before) to `after`, a
    // second module file of the same module. Keys are GlobalKeys, which stay the same across saves. Each entry names
    // its rule (rules.md) and says what changed; nothing is refused here.
    internal List<Risk> Risks(IESpace after)
    {
        var all = Walk(after).Where(o => !o.WasDeleted).ToList();
        var risks = Compare(after, all).Select(f => new Risk(f.Rule, f.Element, f.Text)).ToList();
        foreach (var name in NewPublicServerActions(after))
            risks.Add(
                new(
                    7,
                    name,
                    $"server action '{name}' is public now: other modules (and their users) can call it. Make sure that is wanted."));
        Access(after, all, risks);
        foreach (var entity in all.OfType<IEntitySignature>()
            .Where(e => source.Contains(Key(e)) && !referenced.Contains(Key(e))))
        {
            foreach (var index in EntityOptions.Indexes(entity).Where(i => Reflect.Get(i, "Unique") is true))
                if (!uniqueIndexes.Contains(Key(entity) + "/" + EntityOptions.IndexName(index)))
                    risks.Add(
                        new(
                            5,
                            Name(entity),
                            $"unique index {EntityOptions.IndexName(index)} ({string.Join(", ", EntityOptions.Columns(index))}) on the existing entity '{Name(entity)}': publish fails if production has duplicate values."));
            // Rule 1: existing rows are production data. With Delete, deleting a referenced record deletes these rows
            // too.
            foreach (var attribute in entity.Attributes.Where(
                a => deleteRules.TryGetValue(Key(a), out var rule) && rule != "Delete"
                && Reflect.Get(a, "DeleteRule")?.ToString() == "Delete"))
                risks.Add(
                    new(
                        1,
                        Name(entity) + "/" + Name(attribute),
                        $"attribute '{Name(entity)}/{Name(attribute)}': delete rule {deleteRules[Key(attribute)]} -> Delete: it can cascade deletes in production.",
                        Info: true));
        }
        return risks;
    }

    // Owner/Name for attributes and parameters, so the line says whose they are.
    static string PathOf(IObjectSignature o, string name) =>
        o is IAttributeSignature or IParameterSignature && o.Parent is { } owner ? Name(owner) + "/" + name : name;

    // Rule 7: who may open a screen. Anonymous lets everyone in; Registered lets every logged-in user in.
    void Access(IESpace after, List<IObjectSignature> all, List<Risk> risks)
    {
        var anonymous = Reflect.Get(after, "AnonymousRole") is { } a ? Model.NameOf(a) : null;
        var registered = Reflect.Get(after, "RegisteredRole") is { } r ? Model.NameOf(r) : null;
        foreach (var screen in all.OfType<OutSystems.Model.UI.IScreenSignature>())
        {
            var roles = Roles(screen);
            var key = Key(screen);
            var where = Model.OwnerName(screen) ?? Name(screen);
            var open = anonymous is not null && roles.Contains(anonymous);
            screenRoles.TryGetValue(key, out var old);
            if (open)
            {
                if (!anonymousScreens.Contains(key))
                    risks.Add(
                        new(
                            7,
                            where,
                            $"screen '{Name(screen)}' allows Anonymous now: anyone can open it without logging in."));
                continue; // Anonymous lets everyone in: other role changes do not matter then.
            }
            if (old is null) continue; // a new screen
            if (old.Except(roles).ToList() is { Count: > 0 } removed)
                risks.Add(
                    new(
                        7,
                        where,
                        $"screen '{Name(screen)}' lost the role{(removed.Count > 1 ? "s" : "")} {string.Join(", ", removed)}."));
            if (registered is not null && roles.Contains(registered) && !old.Contains(registered))
                risks.Add(
                    new(
                        7,
                        where,
                        $"screen '{Name(screen)}' allows Registered now: every logged-in user can open it, not only its roles."));
            else if (roles.Except(old).ToList() is { Count: > 0 } added)
                risks.Add(
                    new(
                        7,
                        where,
                        $"screen '{Name(screen)}' can now be opened by the role{(added.Count > 1 ? "s" : "")} {string.Join(", ", added)}.",
                        Info: true));
        }
    }

    static string Words(string property) =>
        Regex.Replace(
            property.StartsWith("Is", StringComparison.Ordinal) ? property[2..] : property,
            "(?<=[a-z])(?=[A-Z])",
            " ").ToLowerInvariant();
    // One property of a shape string. A type is stored by key; `module` turns it back into its name.
    static string Value(string? shape, string property, (string property, string what)[] names, IESpace? module = null)
    {
        var value = shape?.Split('|').ElementAtOrDefault(Array.FindIndex(names, x => x.property == property)) ?? "";
        if (module is null || value.Length == 0) return value.Length == 0 ? "(none)" : value;
        // Types (basic, identifier and list types included) and attributes are elements of the module.
        return Walk(module).FirstOrDefault(o => Key(o) == value) is not { } element ? value
            : element is ITypeSignature type ? Model.Describe(module, type) : Name(element);
    }
    static List<string> Roles(object screen) =>
        (Reflect.Get(screen, "Roles") as System.Collections.IEnumerable)?.Cast<object>()
            .Select(r => Model.NameOf(r) ?? "").ToList() ?? new();
    // Review only, from the module before: screens that allowed Anonymous, the roles of each screen, the unique
    // indexes and each entity attribute's delete rule.
    readonly HashSet<string> anonymousScreens = new(), uniqueIndexes = new();
    readonly Dictionary<string, List<string>> screenRoles = new();
    readonly Dictionary<string, string> deleteRules = new();
    public static ProductionRules ForReview(IESpace before)
    {
        var rules = new ProductionRules(before);
        var anonymous = Reflect.Get(before, "AnonymousRole") is { } a ? Model.NameOf(a) : null;
        var elements = Walk(before).ToList();
        foreach (var screen in elements.OfType<OutSystems.Model.UI.IScreenSignature>())
        {
            rules.screenRoles[Key(screen)] = Roles(screen);
            if (anonymous is not null && rules.screenRoles[Key(screen)].Contains(anonymous))
                rules.anonymousScreens.Add(Key(screen));
        }
        foreach (var entity in elements.OfType<IEntitySignature>())
        {
            foreach (var index in EntityOptions.Indexes(entity).Where(i => Reflect.Get(i, "Unique") is true))
                rules.uniqueIndexes.Add(Key(entity) + "/" + EntityOptions.IndexName(index));
            foreach (var attribute in entity.Attributes)
                if (Reflect.Get(attribute, "DeleteRule")?.ToString() is { } rule)
                    rules.deleteRules[Key(attribute)] = rule;
        }
        return rules;
    }
}
