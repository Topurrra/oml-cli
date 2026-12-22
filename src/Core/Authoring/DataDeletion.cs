using System.Text.Json;
using OmlCli.Core.Inspection;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Types;

namespace OmlCli.Core.Authoring;

partial class Builder
{
#if !OML_READONLY
    public List<string> Warnings { get; } = new();
    readonly List<(string label, Action apply)> dataDeletes = new();

    void DeleteData(IObjectSignature target, JsonElement edit)
    {
        // An existing entity or attribute is never deleted (rule 2); one this spec made holds no data yet.
        rules.Delete(target);
        var entity = target as IEntitySignature ?? target.Parent as IEntitySignature;
        if (entity is not null && ReferenceEquals(entity.IdentifierAttribute, target))
            throw new ModelError("the identifier attribute cannot be deleted alone");
        if (entity is not null && !m.Entities.Any(e => ReferenceEquals(e, entity)))
            throw new ModelError("cannot delete data owned by a referenced module");
        var usages = DataUsages(target);
        if (usages.Count > 0)
            throw new ModelError(
                $"cannot delete '{DataPath(target)}'; usages: {string.Join(", ", usages)}. Edit or remove these usages first");
        if (entity is not null && Reflect.Get(entity, "Public") is true)
            Warnings.Add(
                $"{DataPath(target)}: public entity; consumers in other modules cannot be checked and may lose access");
        if (entity is not null
            && (Reflect.Get(entity, "EntityKind")?.ToString() == "Static" || Reflect.Get(entity, "IsStatic") is true))
            Warnings.Add(
                $"{DataPath(target)}: static entity; deleting it or an attribute may break static-record consumers");
        Reflect.Call(target, "Delete");
    }

#endif
    static IEnumerable<object> Elements(object? value) => value is System.Collections.IEnumerable list
        ? list.Cast<object>() : Enumerable.Empty<object>();

    static IEnumerable<IObjectSignature> Ancestors(IObjectSignature o)
    {
        for (var p = o.Parent; p is not null; p = p.Parent) yield return p;
    }

    static string DataPath(IObjectSignature target)
    {
        // Each part is listed by the nearest ancestor that has it as a child: a field mapping's expression sits below
        // an internal part (the mapping's source) that the tree does not show.
        var parts = new List<string>();
        for (var o = target; o.Parent is { } parent;)
        {
            var holder = Ancestors(o).FirstOrDefault(a => ElementPaths.Children(a).Contains(o));
            if (holder is not null) parts.Insert(0, ElementPaths.Segment(o, holder));
            o = holder ?? parent;
        }
        return string.Join("/", parts);
    }

    internal static List<string> DataUsages(IObjectSignature target) => DataSites(target, false).Keys.ToList();

    // Every site that uses the entity, attribute or structure: path (as DataPath gives it) -> kind of the element
    // there. The same walk as the delete check (DataUsages). forUses: an entity's own entity-action calls and SQL
    // nodes count too (oml find --uses); the delete check leaves them out for an entity, which is never deleted.
    internal static SortedDictionary<string, string> DataSites(IObjectSignature target, bool forUses)
    {
        var owned = new HashSet<IObjectSignature>();
        void Own(IObjectSignature o)
        {
            if (!owned.Add(o)) return;
            foreach (var child in ElementPaths.Children(o)) Own(child);
        }
        Own(target);
        var pending = new Queue<object>(owned.Cast<object>());
        var seen = new HashSet<object>();
        var usages = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Site(IObjectSignature o)
        {
            // A use: the assignment, argument or property that holds the parsed expression, as Service Studio lists it.
            if (forUses && ElementPaths.Kind(o) == "ParsedExpression" && o.Parent is { } holder) o = holder;
            usages.TryAdd(DataPath(o), Describe.Shown(o));
        }
        // Whole-row queries can depend on a column without referencing its attribute object (SELECT *).
        if ((target is IAttributeSignature ? target.Parent : forUses ? target : null) is IEntitySignature entity)
        {
            foreach (var action in Elements(Reflect.Get(entity, "EntityActions")))
                foreach (var call in Elements(Reflect.Get(action, "Referers")).OfType<IObjectSignature>())
                    if (!call.WasDeleted && ReferenceEquals(Reflect.Get(call, "Action"), action))
                        Site(call);
            foreach (var referer in Elements(Reflect.Get(entity, "Referers")).OfType<IObjectSignature>())
            {
                if (referer.WasDeleted) continue;
                if (ReferenceEquals(Reflect.Get(referer, "EntityOrStructure"), entity)
                    || ReferenceEquals(Reflect.Get(referer, "Source"), entity))
                    Site(referer);
                for (var owner = referer; owner is not null && owner is not IESpace; owner = owner.Parent)
                    if (owner.GetType().GetInterfaces().Any(i => i.Name == "ISQLNode"))
                    {
                        Site(owner);
                        break;
                    }
            }
        }
        while (pending.TryDequeue(out var item))
        {
            if (!seen.Add(item)) continue;
            // The concrete reference graph includes parsed expressions, types and generated CRUD signatures.
            if (Reflect.Property(item, "Referers") is null)
                throw new ModelError($"cannot safely inspect usages of {item.GetType().Name} on this build");
            foreach (var referer in Elements(Reflect.Get(item, "Referers")))
            {
                if (referer is IObjectSignature { WasDeleted: true }) continue;
                if (referer is IObjectSignature sample
                    && sample.GetType().Name.StartsWith("SampleRecord", StringComparison.Ordinal)
                    && (ReferenceEquals(sample.Parent, target) || ReferenceEquals(sample.Parent?.Parent, target)
                        || ReferenceEquals(sample.Parent?.Parent, target.Parent))) continue;
                if (referer is IObjectSignature attribute && attribute.Parent is { } typeParent
                    && typeParent.GetType().GetInterfaces().Any(i => i.Name == "IAnonymousType"))
                {
                    pending.Enqueue(typeParent);
                    pending.Enqueue(attribute);
                    continue;
                }
                if (referer is not IObjectSignature o || owned.Contains(o) || o is ITypeSignature)
                {
                    pending.Enqueue(referer);
                    continue;
                }
                Site(o);
            }
        }
        return usages;
    }
}
