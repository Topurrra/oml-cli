using System.Text.RegularExpressions;
using OmlCli.Core.Inspection;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// oml's own best-practice rules (skill/reference/best-practices.md): structure with a clear yes or no that neither
// Service Studio nor Code Quality reports. All are off by default (CheckCatalog.Classic). A new rule: one entry in
// CheckCatalog.cs, one Try(...) below.
static partial class CheckRules
{
    // DOM and class changes in JavaScript: platform-rendered markup should change through widget properties and Style
    // Classes instead.
    static readonly Regex DomChange = new(
        @"\.classList\.(?:add|remove|toggle|replace)\s*\(|\.className\s*=(?!=)|\.innerHTML\s*=(?!=)|\.outerHTML\s*=(?!=)|\.(?:appendChild|insertBefore|insertAdjacentHTML|insertAdjacentElement|replaceWith|removeChild|setAttribute|removeAttribute)\s*\(|\.remove\s*\(\s*\)|\.style\s*\.\s*\w+\s*=(?!=)|\.style\s*\.\s*setProperty\s*\(|\.(?:addClass|removeClass|toggleClass)\s*\(",
        RegexOptions.CultureInvariant);
    static readonly string[] ImageSizes = ["width", "height"];
    static readonly Regex ScriptComments = new(@"/\*[\s\S]*?\*/|(?m:^[ \t]*//[^\r\n]*)", RegexOptions.CultureInvariant);

    static void PracticeRules(Scope s)
    {
        DataPracticeRules(s);
        LogicPracticeRules(s);
        ScreenPracticeRules(s);
    }

    // The predecessors of each node of a flow, for the rules that look at what leads to a node.
    static Dictionary<IObjectSignature, List<IObjectSignature>> Predecessors(Flow f)
    {
        var p = f.Nodes.ToDictionary(n => n, _ => new List<IObjectSignature>());
        foreach (var (node, targets) in f.Next) foreach (var t in targets) p[t.target].Add(node);
        return p;
    }

    // The action of an entity action call and the entity it belongs to, when the action is called "<prefix><Entity>".
    static (IObjectSignature action, IObjectSignature entity)? EntityCall(
        IObjectSignature node, string prefix, bool exact)
    {
        if (EntityActionCall(node) is not { } action || action.Parent is not { } entity) return null;
        var name = Name(action);
        return (exact ? name == prefix + Name(entity) : name.StartsWith(prefix, StringComparison.Ordinal)
            && name.Length > prefix.Length) ? (action, entity) : null;
    }

    static void DataPracticeRules(Scope s)
    {
        s.Try("get-entity-few-attributes", () =>
        {
            var (max, minColumns) =
                (
                    s.Option("get-entity-few-attributes", "maxAttributes"),
                    s.Option("get-entity-few-attributes", "minEntityAttributes"));
            foreach (var f in s.Flows.Where(f => !f.Client))
            {
                List<string>? texts = null;
                foreach (var n in f.Nodes)
                {
                    if (EntityCall(n, "Get", true) is not { } call || call.entity is not IEntity entity
                        || Name(n).Length == 0) continue;
                    if (entity.Attributes.Count() < minColumns) continue;
                    texts ??= [.. Texts(f)];
                    // The output is read as <Node>.Record.<Entity>.<Attribute>; the record itself, or the entity
                    // without an attribute, is the whole row.
                    var read =
                        new Regex(
                            @"(?<![\w.])" + Regex.Escape(Name(n)) + @"\.Record(?:\.(\w+)(?:\.(\w+))?)?",
                            RegexOptions.CultureInvariant);
                    var uses = texts.SelectMany(t => read.Matches(t)).ToList();
                    if (uses.Count == 0 || uses.Any(u => u.Groups[1].Value != Name(entity) || !u.Groups[2].Success))
                        continue;
                    var attributes =
                        uses.Select(u => u.Groups[2].Value).Distinct().Order(StringComparer.Ordinal).ToList();
                    if (attributes.Count <= max)
                        s.Add(
                            "get-entity-few-attributes",
                            n,
                            $"{Name(n)} reads {entity.Attributes.Count()} columns of {Name(entity)} and the flow uses only {string.Join(", ", attributes)}.");
                }
            }
        });
        s.Try("delete-then-create", () =>
        {
            foreach (var f in s.Flows.Where(f => !f.Client))
            {
                // Deleting the old rows of a list in a loop and creating the new ones is a reload, not a replaced
                // record: loops are left out.
                var looped = InLoops(f).Select(x => x.node).ToHashSet();
                foreach (var del in f.Nodes.Where(
                    n => !looped.Contains(n) && EntityCall(n, "Delete", true) is not null))
                {
                    var entity = EntityCall(del, "Delete", true)!.Value.entity;
                    var seen = new HashSet<IObjectSignature>();
                    var pending = new Stack<IObjectSignature>(f.Successors(del));
                    IObjectSignature? create = null;
                    while (create is null && pending.TryPop(out var n))
                        if (seen.Add(n))
                        {
                            if (!ReferenceEquals(n, del) && !looped.Contains(n)
                                && EntityCall(n, "Create", false) is { } c && ReferenceEquals(c.entity, entity))
                                    create = n;
                            else foreach (var next in f.Successors(n)) pending.Push(next);
                        }
                    if (create is not null)
                        s.Add(
                            "delete-then-create",
                            del,
                            $"{Name(del)} deletes a record and {Name(create)} creates one of {Name(entity)} afterwards.");
                }
            }
        });
        s.Try("output-entity-records", () =>
        {
            foreach (var action in s.All.Where(o => Implements(o, "ServerAction") || Implements(o, "ServiceAction")))
                foreach (var output in List(action, "OutputParameters").OfType<IObjectSignature>())
                {
                    var type = Reflect.Get(output, "DataType");
                    if (type is IListType list) type = list.ElementType;
                    if (type is IEntitySignature entity
                        && Reflect.Get(entity, "EntityKind")?.ToString() is not ("Static" or "Client"))
                    {
                        s.Add(
                            "output-entity-records",
                            output,
                            $"{Name(action)} returns the output {Name(output)} of {Name(entity)} records.");
                        break;
                    }
                }
        });
        s.Try("reference-attribute-name", () =>
        {
            foreach (var entity in s.All.OfType<IEntity>())
                foreach (var a in entity.Attributes)
                    // CreatedBy and UpdatedBy are the usual names of the audit attributes that reference User.
                    if (a.DataType is IIdentifierType { Entity: not null }
                        && !ReferenceEquals(a, entity.IdentifierAttribute)
                        && !a.Name.EndsWith("Id", StringComparison.Ordinal)
                            && !a.Name.EndsWith("By", StringComparison.Ordinal))
                        s.Add(
                            "reference-attribute-name",
                            a,
                            $"{Name(entity)}.{a.Name} references {((IIdentifierType)a.DataType).Entity!.Name} and its name does not end with Id.");
        });
    }

    static void LogicPracticeRules(Scope s)
    {
        s.Try("timer-action-name", () =>
        {
            foreach (var timer in s.M.Timers.OfType<IObjectSignature>())
                if (Reflect.Get(timer, "Action") is IObjectSignature action
                    && !Name(action).StartsWith("Timer_", StringComparison.Ordinal))
                    s.Add("timer-action-name", timer, $"The action of {Name(timer)} is {Name(action)}.");
        });
        s.Try("preparation-query-in-if", () =>
        {
            foreach (var f in s.Flows.Where(f => Implements(f.Owner, "Preparation")))
            {
                var before = Predecessors(f);
                foreach (var q in f.Nodes.Where(IsQuery))
                    if (before[q] is [{ } branch] && (branch is IIfNode || branch is ISwitchNode))
                        s.Add(
                            "preparation-query-in-if",
                            q,
                            $"{Name(q)} runs only inside a branch of {Name(branch)} in the preparation of {Name(f.Screen ?? f.Owner)}.");
            }
        });
    }

    // Reactive and Mobile screens, and JavaScript.
    static void ScreenPracticeRules(Scope s)
    {
        s.Try("screen-input-sensitive-name", () =>
        {
            foreach (var screen in s.All.OfType<IScreenSignature>().Where(x => !Inspect.IsBlock(x)))
                foreach (var input in List(screen, "InputParameters").OfType<IObjectSignature>()
                    .Where(p => SecretName.IsMatch(Name(p))))
                    s.Add(
                        "screen-input-sensitive-name",
                        input,
                        $"{Name(screen)} takes the input {Name(input)}, which can show in the URL.");
        });
        s.Try("image-without-size", () =>
        {
            foreach (var image in s.All.Where(o => ElementPaths.Kind(o) == "Image" && o.Parent is not IESpace)) // the widget, not the module's image resource
            {
                var attributes =
                    List(image, "ExtendedProperties")
                        .Select(
                            a =>
                                (
                                    name: (Reflect.Get(a, "Property") as string ?? "").ToLowerInvariant(),
                                    value: Text(Reflect.Get(a, "Value")))).ToList();
                bool Has(string size) =>
                    Text(Reflect.Get(image, char.ToUpperInvariant(size[0]) + size[1..])).Trim().Length > 0
                    || attributes.Any(a => a.name == size && a.value.Trim().Length > 0)
                    || attributes.Any(
                        a => a.name == "style" && a.value.Contains(size, StringComparison.OrdinalIgnoreCase));
                // A style class (an avatar, a logo class) usually sets the size: it cannot be checked here, so the
                // image is left out.
                if (Text(Reflect.Get(image, "Style")).Trim() is not ("" or "\"\"")) continue;
                var missing = ImageSizes.Where(x => !Has(x)).ToList();
                if (missing.Count > 0)
                    s.Add("image-without-size", image, $"{Name(image)} has no {string.Join(" or ", missing)}.");
            }
        });
        s.Try("positive-tabindex", () =>
        {
            foreach (var o in s.All.Where(o => HasProperty(o, "ExtendedProperties")))
                foreach (var a in List(o, "ExtendedProperties"))
                    if (Reflect.Get(a, "Property") is string p
                        && p.Equals("tabindex", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(
                            Text(Reflect.Get(a, "Value")).Trim().Trim('"'),
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var index) && index > 0)
                    { s.Add("positive-tabindex", o, $"{Name(o)} sets tabindex = {index}."); break; }
        });
        s.Try("js-dom-change", () =>
        {
            foreach (var node in s.All.Where(o => Implements(o, "JavaScriptNode")))
                if (Reflect.Get(node, "JavaScript") is string code
                    && DomChange.Match(ScriptComments.Replace(code, "")) is { Success: true } hit)
                    s.Add(
                        "js-dom-change",
                        node,
                        $"{Name(node)} changes the page in JavaScript: {Regex.Replace(hit.Value, @"\s+", " ")}.");
        });
    }
}
