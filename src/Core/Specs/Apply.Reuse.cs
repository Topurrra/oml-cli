using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Types;

namespace OmlCli.Core.Specs;

static partial class Apply
{
    // An existing attribute listed again: length, decimals and mandatory are set as the spec says (a shorter length,
    // fewer decimals or a new mandatory setting on an entity attribute then needs the user's yes, rule 5). An entity
    // attribute's type never changes (rule 2); a structure attribute's may. Default, delete rule and JSON name go
    // through edits set.
    public static void Attribute(
        IESpace m, IAttribute old, AttrSpec a, JsonObject? raw, string where, List<string> problems)
    {
        if (Reuse.Has(raw, "type") && Model.Resolve(m, a.Type, new List<string>(), where) is { } type
            && Model.Describe(m, type) != Model.Describe(m, old.DataType))
        {
            if (old is IEntityAttribute)
                problems.Add(
                    $"{where}: " + ProductionRules.Forbidden(
                        $"'{where}' is an existing attribute (a column with production data); changing its data type ({Model.Describe(m, old.DataType)} to {a.Type}) can lose that data."));
            else old.DataType = type;
        }
        if (a.Length is { } length && length != old.Length) old.Length = length;
        if (a.Decimals is { } decimals && decimals != old.Decimals) old.Decimals = decimals;
        if (Reuse.Has(raw, "mandatory") && a.Mandatory != old.IsMandatory) old.IsMandatory = a.Mandatory;
        var other = new List<string>();
        if (a.Default is not null && Reuse.Norm(a.Default) != Reuse.Norm(old.DefaultValue?.Text)) other.Add("default");
        if (a.DeleteRule is not null && old.DataType is IIdentifierType
            && !(Reflect.Get(old, "DeleteRule")?.ToString() ?? "")
                .Equals(a.DeleteRule, StringComparison.OrdinalIgnoreCase)) other.Add("deleteRule");
        if (a.JsonName is not null && Reflect.Property(old, "NameInJSON") is not null
            && (Reflect.Get(old, "NameInJSON") as string ?? "") != a.JsonName) other.Add("jsonName");
        if (other.Count > 0)
            problems.Add(
                Reuse.Changed(
                    $"{where}: attribute", other, "Change it with an edits \"set\" op, or by hand in Service Studio."));
        // A description is documentation only: it is applied, as for the entity itself.
        if (a.Description is not null) old.Description = a.Description;
    }
}
