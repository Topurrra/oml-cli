using System.Globalization;
using OmlCli.Core.Authoring;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Enumerations;
using OutSystems.Model.Types;

namespace OmlCli.Core.Specs;

record StaticEntitySpec(string Name, List<AttrSpec>? Attributes = null, List<StaticRecordSpec>? Records = null,
    bool? Public = null, string? Description = null);
record StaticRecordSpec(string Identifier, string? Label = null, int? Order = null, bool IsActive = true,
    Dictionary<string, string>? Values = null);

static class StaticEntities
{
    static void Attempt(string label, List<string> problems, Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ModelError or InvalidOperationException or ArgumentException
            or NotSupportedException
            or System.Reflection.TargetInvocationException)
        { problems.Add($"{label}: {(e.InnerException ?? e).Message}"); }
    }

    public static List<(StaticEntitySpec spec, IStaticEntity entity)> Create(IESpace m, List<StaticEntitySpec>? specs,
        List<string> created, List<string> existing, List<string> problems)
    {
        var result = new List<(StaticEntitySpec, IStaticEntity)>();
        foreach (var s in specs ?? new()) Attempt($"static entity {s.Name}", problems, () =>
        {
            var found = m.Entities.SingleOrDefault(e => e.Name == s.Name);
            // Concrete entities implement several contracts; EntityKind distinguishes storage kinds.
            if (found is not null && Reflect.Get(found, "EntityKind")?.ToString() != "Static")
                throw new ModelError("existing entity is not static; retyping refused");
            var e =
                (IStaticEntity?)found
                ?? (IStaticEntity)Reflect.Call(m, "CreateStaticEntity", s.Name, Model.Services().NewKey())!;
            if (e.Name != s.Name)
            {
                var clash =
                    ProductionRules.ConsumedClash(e, s.Name)
                    ?? $"{NameClash.Taken(e, s.Name)}; model renamed it {e.Name}";
                if (found is null) e.Delete();
                throw new ModelError(clash);
            }
            (found is null ? created : existing).Add($"static entity {s.Name}");
            if (found is null)
            {
                // Adapted from OutSystems/outsystems11-mcp examples/AddStaticEntity.cs (MIT).
                var id =
                    e.Attributes.SingleOrDefault(a => a.Name == "Id")
                    ?? e.CreateAttribute("Id", Model.Services().NewKey());
                id.DataType = m.IntegerType; // as OutSystems examples/AddStaticEntity.cs; record Ids are Integer literals
                id.IsMandatory = true;
                e.IdentifierAttribute = id;
            }
            result.Add((s, e));
        });
        return result;
    }

    // An existing record is not updated: a value the spec sets that differs from the module is a problem.
    static void Record(
        IStaticEntity e,
        IRecord old,
        StaticRecordSpec r,
        System.Text.Json.Nodes.JsonObject? raw,
        string where,
        List<string> problems)
    {
        string? Value(object? attribute) => attribute is null ? null
            : old.AttributeValues.SingleOrDefault(v => Equals(v.Attribute, attribute))?.Value?.Text?.Trim();
        var wanted = new List<(string key, object? attribute, string value)>();
        if (r.Label is not null) wanted.Add(("label", e.LabelAttribute, "\"" + r.Label.Replace("\"", "\"\"") + "\""));
        if (r.Order is { } order)
            wanted.Add(("order", e.OrderByAttribute, order.ToString(CultureInfo.InvariantCulture)));
        if (Reuse.Has(raw, "isActive")) wanted.Add(("isActive", e.IsActiveAttribute, r.IsActive ? "True" : "False"));
        foreach (var v in r.Values ?? new())
            wanted.Add(($"values.{v.Key}", (object?)e.Attributes.FirstOrDefault(a => a.Name == v.Key), v.Value.Trim()));
        var changed =
            wanted.Where(
                w =>
                    w.attribute is not null
                    && !string.Equals(Value(w.attribute), w.value, StringComparison.OrdinalIgnoreCase))
                        .Select(w => w.key).ToList();
        if (changed.Count > 0)
            problems.Add(
                Reuse.Changed(
                    $"{where}: static record",
                    changed,
                    "Existing records are not updated: change the value with an edits \"set\" op, or by hand in Service Studio."));
    }

    public static void Populate(IESpace m, List<(StaticEntitySpec spec, IStaticEntity entity)> entities,
        List<string> created, List<string> existing, List<string> problems,
        System.Text.Json.Nodes.JsonNode? raw = null, ProductionRules? rules = null)
    {
        foreach (var (s, e) in entities) Attempt(
            $"static entity {s.Name}", problems, () => PopulateOne(m, s, e, created, existing, problems, raw, rules));
    }

    static void PopulateOne(
        IESpace m,
        StaticEntitySpec s,
        IStaticEntity e,
        List<string> created,
        List<string> existing,
        List<string> problems,
        System.Text.Json.Nodes.JsonNode? raw, ProductionRules? rules)
    {
        var was = rules?.Existed(e) == true;
        var rawEntity = Reuse.Item(raw, "staticEntities", s.Name);
        if (s.Public is { } isPublic) e.Public = isPublic;
        if (s.Description is not null) e.Description = s.Description;
        // A new static entity gets the default Label, Order and Is_Active attributes and their roles. An existing one
        // keeps its own: a Traditional MenuItem has Id, Order and Caption (its label) and no Is_Active, and adding the
        // defaults there would add mandatory attributes without values and change its roles (refused for an existing
        // entity).
        var defaults = was ? [] : new[] { new AttrSpec("Label", Length: 50, Mandatory: true),
            new AttrSpec("Order", "Integer", Mandatory: true), new AttrSpec("Is_Active", "Boolean", Mandatory: true) };
        foreach (var a in defaults.Where(d => !(s.Attributes ?? new()).Any(a => a.Name == d.Name))
            .Concat(s.Attributes ?? new()))
        {
            if (e.Attributes.FirstOrDefault(x => x.Name == a.Name) is { } old)
            {
                // The Id of a new static entity takes the spec's shape: nothing is published yet.
                if (!was && a.Name == "Id" && ReferenceEquals(old, e.IdentifierAttribute)
                    && (s.Attributes ?? new()).Contains(a))
                {
                    if (Model.Resolve(m, a.Type, problems, $"{s.Name}.Id") is not { } idType) continue;
                    if (!ReferenceEquals(idType, m.IntegerType) && !ReferenceEquals(idType, m.LongIntegerType)
                        && !ReferenceEquals(idType, m.TextType))
                    {
                        problems.Add(
                            $"{s.Name}.Id: a static entity's identifier must be Integer, Long Integer or Text, not '{a.Type}'");
                        continue;
                    }
                    old.DataType = (IBasicType)idType;
                    Apply.SetCommon(old, a);
                    old.IsMandatory = true;
                }
                // The default Label, Order and Is_Active rows are not in the spec: nothing to compare.
                if (was && (s.Attributes ?? new()).Contains(a))
                    Reuse.Attribute(
                        m, old, a, Reuse.Item(rawEntity, "attributes", a.Name), $"{s.Name}.{a.Name}", problems);
                existing.Add($"attribute {s.Name}.{a.Name}");
                continue;
            }
            var resolved = Model.Resolve(m, a.Type, problems, $"{s.Name}.{a.Name}");
            if (resolved is null) continue;
            if (resolved is not IBasicType type)
            {
                problems.Add($"{s.Name}.{a.Name}: entity attributes need a basic or Identifier type");
                continue;
            }
            var attr = e.CreateAttribute(a.Name, Model.Services().NewKey());
            if (attr.Name != a.Name)
                throw new ModelError(
                    $"attribute {a.Name}: {NameClash.Taken(attr, a.Name)}; the model renamed it {attr.Name}");
            attr.DataType = type;
            if (!Apply.SetDeleteRule(attr, type, a, $"{s.Name}.{a.Name}", problems)) continue;
            Apply.SetCommon(attr, a);
            if (a.Label is not null) attr.Label = a.Label;
            created.Add($"attribute {s.Name}.{a.Name}");
        }
        if (!was)
        {
            e.LabelAttribute ??= e.Attributes.Single(a => a.Name == "Label");
            e.OrderByAttribute ??= e.Attributes.Single(a => a.Name == "Order");
            e.IsActiveAttribute ??= e.Attributes.Single(a => a.Name == "Is_Active");
        }
        if (e.IdentifierAttribute is null || !was
            && (e.LabelAttribute is null || e.OrderByAttribute is null || e.IsActiveAttribute is null))
            throw new ModelError(
                $"incomplete static attribute roles: Id={e.IdentifierAttribute?.Name}, Label={e.LabelAttribute?.Name}, Order={e.OrderByAttribute?.Name}, Active={e.IsActiveAttribute?.Name}");
        foreach (var r in s.Records ?? new())
            Attempt(
                $"record {s.Name}.{r.Identifier}",
                problems,
                () => AddRecord(m, s, e, r, was, rawEntity, created, existing, problems));
    }

    static void AddRecord(
        IESpace m,
        StaticEntitySpec s,
        IStaticEntity e,
        StaticRecordSpec r,
        bool was,
        System.Text.Json.Nodes.JsonNode? rawEntity,
        List<string> created, List<string> existing, List<string> problems)
    {
        if (e.Records.FirstOrDefault(x => x.Identifier == r.Identifier) is { } old)
        {
            if (was)
                Record(
                    e,
                    old,
                    r,
                    Reuse.Item(rawEntity, "records", r.Identifier, "identifier"),
                    $"{s.Name}.{r.Identifier}",
                    problems);
            existing.Add($"record {s.Name}.{r.Identifier}");
            return;
        }
        var used = e.Records.SelectMany(x => x.AttributeValues).Where(v => v.Attribute == e.IdentifierAttribute)
            .Select(v => int.TryParse(v.Value?.Text, CultureInfo.InvariantCulture, out var n) ? n : 0).ToHashSet();
        var id = 1;
        while (used.Contains(id)) id++;
        var record = (IRecord)Reflect.Call(e, "CreateRecord", r.Identifier, Model.Services().NewKey())!;
        record.Identifier = r.Identifier;
        if (record.Identifier != r.Identifier) throw new ModelError($"identifier renamed {record.Identifier}");
        // The roles an existing entity has (one without Is_Active gets no active value).
        var values = new Dictionary<string, string>
        {
            [e.IdentifierAttribute!.Name] =
                ReferenceEquals(e.IdentifierAttribute.DataType, m.TextType)
                ? "\"" + r.Identifier.Replace("\"", "\"\"") + "\"" : id.ToString(CultureInfo.InvariantCulture)
        };
        if (e.LabelAttribute is { } labelAttr)
            values[labelAttr.Name] = "\"" + (r.Label ?? r.Identifier).Replace("\"", "\"\"") + "\"";
        if (e.OrderByAttribute is { } orderAttr)
            values[orderAttr.Name] = (r.Order ?? id).ToString(CultureInfo.InvariantCulture);
        if (e.IsActiveAttribute is { } activeAttr) values[activeAttr.Name] = r.IsActive ? "True" : "False";
        foreach (var v in r.Values ?? new())
        {
            if (v.Key == e.IdentifierAttribute.Name) throw new ModelError("values cannot override the generated Id");
            values[v.Key] = v.Value;
        }
        foreach (var v in values)
        {
            var slot = record.AttributeValues.SingleOrDefault(a => a.Attribute.Name == v.Key)
                ?? throw new ModelError($"unknown attribute '{v.Key}'");
            Reflect.Call(slot, "SetValue", v.Value);
        }
        created.Add($"record {s.Name}.{r.Identifier}");
    }
}
