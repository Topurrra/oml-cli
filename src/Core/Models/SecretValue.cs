using System.Text.Json.Nodes;
using OutSystems.Model;
using OutSystems.Model.Data;

namespace OmlCli.Core.Models;

// A secret site property's default value is never printed, stored or carried by oml: Service Studio's own MCP never
// merges it either (it is set per environment in Service Center). Wherever a default would leave the model, it is
// this fixed text instead.
static class SecretValue
{
    public const string Mask = "[redacted]";

    // The Secret flag of a site property (IsSecret is false for every other element).
    public static bool IsSecret(object? element) => element is ISiteProperty { IsSecret: true };

    // A site property's default as text, masked when the property is Secret.
    public static string? Default(ISiteProperty p) =>
        p.IsSecret ? p.DefaultValue?.Text is { Length: > 0 } ? Mask : null : p.DefaultValue?.Text;

    // The answer of a ModelQL query: every DefaultValue of a site property is masked unless the query also asked for
    // IsSecret and the property is not secret (without it, secret or not cannot be told). True when one was masked
    // for want of IsSecret.
    public static bool MaskQuery(JsonNode? node)
    {
        var unknown = false;
        void Walk(JsonNode? n, bool inSiteProperties)
        {
            switch (n)
            {
                case JsonArray list:
                    foreach (var item in list) Walk(item, inSiteProperties);
                    break;
                case JsonObject o:
                    if (inSiteProperties && o.ContainsKey("DefaultValue"))
                    {
                        var known = o["IsSecret"] is JsonValue v && v.TryGetValue<bool>(out var secret) && !secret;
                        if (!known && o["DefaultValue"] is not null)
                        {
                            o["DefaultValue"] = Mask;
                            unknown |= !o.ContainsKey("IsSecret");
                        }
                    }
                    foreach (var (key, child) in o.ToList())
                        Walk(child, key == "SiteProperties");
                    break;
            }
        }
        Walk(node, false);
        return unknown;
    }
}
