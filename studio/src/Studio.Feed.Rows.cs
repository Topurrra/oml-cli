using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private static Dictionary<string, object?> ModuleRow(object module)
    {
        var row = Reflect.Pick(module, ModuleRowFields);
        // The module's kind and the application's kind are enum values: say them as text.
        foreach (var name in new[] { "Kind", "ESpaceKind" })
        {
            if (row.TryGetValue(name, out var value) && value != null)
            {
                row[name] = value.ToString();
            }
        }

        return row;
    }

    /// <summary>
    /// What names the rows of an application's API: each module's name by its key (the module list's Key, which an API
    /// module's UID is), each element's kind, producer module and description by the element's key. The server's API
    /// answers carry none of them: an API module has only UID, Kind, PublicElements and ESpaceType, a consumed
    /// element's Kind holds its producer module's kind (eSpace, Extension), not the element's, and the SOAP converter
    /// never fills a public element's Description, ProducerName or ProducerKey.
    /// </summary>
    private sealed record ApiNames(
        IReadOnlyDictionary<string, string> Modules,
        IReadOnlyDictionary<string, string> ElementKinds,
        IReadOnlyDictionary<string, string> Producers,
        IReadOnlyDictionary<string, string> Descriptions)
    {
        public static readonly ApiNames None =
            new(
                new Dictionary<string, string>(),
                new Dictionary<string, string>(),
                new Dictionary<string, string>(),
                new Dictionary<string, string>());
    }

    /// <summary>A key as text to match keys across answers: a GUID (Guid, an ObjectKey's AsGuid or GUID text) as its
    /// "D" form, else KeyId; null for none.</summary>
    private static string? IdOf(object? key)
    {
        switch (key)
        {
            case null:
                return null;
            case Guid guid:
                return guid == Guid.Empty ? null : guid.ToString("D");
        }

        if (Reflect.TryGet(key, "AsGuid") is Guid asGuid)
        {
            return asGuid == Guid.Empty ? null : asGuid.ToString("D");
        }

        var text = key as string ?? KeyId(key);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return Guid.TryParse(text, out var parsed) ? (parsed == Guid.Empty ? null : parsed.ToString("D")) : text;
    }

    /// <summary>Module key to module name, from module lists (the environment's, an application's details).</summary>
    private static Dictionary<string, string> ModuleNamesByKey(IEnumerable<object> modules)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (IdOf(Reflect.TryGet(module, "Key")) is { } id
                && Reflect.TryGet(module, "Name") is string { Length: > 0 } name)
            {
                names.TryAdd(id, name);
            }
        }

        return names;
    }

    /// <summary>
    /// Element key to kind, producer module and description, from the environment's public elements (GetPublicElements,
    /// what searchPublicElements reads: Type is the kind, ApplicationName the producer module by its own name:
    /// ServiceCenter for the platform's own elements, which searchPublicElements and Manage Dependencies call (System);
    /// Description the only description any call gives) and, first, from an application's own API answer, whose Kind is
    /// the element kind in the same words as Exposes. The api answer names a module by its own name in every direction
    /// (ServiceCenter, with ShownAs (System): ApplicationApiRow), so a module reads the same whichever application is
    /// asked about. </summary>
    private static ApiNames ElementNames(
        IReadOnlyDictionary<string, string> modules, object? exposedApi, IEnumerable<object> publicElements)
    {
        var kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var producers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (exposedApi != null)
        {
            foreach (var module in Reflect.Enumerate(Reflect.TryGet(exposedApi, "Modules")))
            {
                var moduleName = IdOf(Reflect.TryGet(module, "UID")) is { } uid ? modules.GetValueOrDefault(uid) : null;
                foreach (var element in Reflect.Enumerate(Reflect.TryGet(module, "PublicElements")))
                {
                    if (IdOf(Reflect.TryGet(element, "Key")) is not { } id)
                    {
                        continue;
                    }

                    if (Reflect.TryGet(element, "Kind")?.ToString() is { Length: > 0 } kind)
                    {
                        kinds.TryAdd(id, kind);
                    }

                    if (moduleName != null)
                    {
                        producers.TryAdd(id, moduleName);
                    }

                    if (Reflect.TryGet(element, "Description") is string { Length: > 0 } description
                        && !string.IsNullOrWhiteSpace(description))
                    {
                        descriptions.TryAdd(id, description);
                    }
                }
            }
        }

        foreach (var element in publicElements)
        {
            if (IdOf(Reflect.TryGet(element, "Key")) is not { } id)
            {
                continue;
            }

            if (ElementKind(Reflect.TryGet(element, "Type")?.ToString()) is { Length: > 0 } kind && kind != "Unknown")
            {
                kinds.TryAdd(id, kind);
            }

            if (Reflect.TryGet(element, "ApplicationName") as string is { Length: > 0 } producer)
            {
                producers.TryAdd(id, producer);
            }

            if (Reflect.TryGet(element, "Description") is string { Length: > 0 } description
                && !string.IsNullOrWhiteSpace(description))
            {
                descriptions.TryAdd(id, description);
            }
        }

        return new ApiNames(modules, kinds, producers, descriptions);
    }

    /// <summary>
    /// A public element of an API answer. consumed: the answer is a consumed one (GetApplicationConsumedAPI), whose
    /// Kind is the producer module's kind: the element's kind comes from names instead, and is left out when names lack
    /// it (a module kind is never given as an element kind).
    /// </summary>
    private static Dictionary<string, object?> PublicElementRow(object element, ApiNames names, bool consumed)
    {
        var row =
            Reflect.Pick(
                element,
                "Name",
                "Kind",
                "ProducerName",
                "ProducerKind",
                "ESpaceKind",
                "Description",
                "CompatibilitySignatureHash",
                "PublishedProdVersionId");
        foreach (var name in new[] { "ProducerKind", "ESpaceKind" })
        {
            if (row.TryGetValue(name, out var value) && value != null)
            {
                row[name] = value.ToString();
            }
        }

        // A consumed answer fills nothing but the name, kind, key and hashes: the producer fields are defaults, not
        // facts.
        if (consumed)
        {
            row.Remove("ProducerKind");
            row.Remove("ESpaceKind");
            row.Remove("PublishedProdVersionId");
        }

        var id = IdOf(Reflect.TryGet(element, "Key"));
        var known = id != null ? names.ElementKinds.GetValueOrDefault(id) : null;
        if (consumed || row.GetValueOrDefault("Kind") is not string { Length: > 0 })
        {
            row["Kind"] = known;
        }

        if (row.GetValueOrDefault("ProducerName") is not string { Length: > 0 } && id != null
            && names.Producers.GetValueOrDefault(id) is { } producer)
        {
            row["ProducerName"] = producer;
        }

        // The API answers leave Description empty: the environment's public elements give it, by key.
        if (row.GetValueOrDefault("Description") is not string { Length: > 0 }
            || string.IsNullOrWhiteSpace(row["Description"] as string))
        {
            row["Description"] = id != null ? names.Descriptions.GetValueOrDefault(id) : null;
        }

        return row;
    }

    /// <summary>
    /// An application's API as the server describes it: its modules and, per module, the public elements, whole. Each
    /// module is named by its UID (the module's key) from names, else by its elements' producer; Key is the UID, so a
    /// module that can't be named can still be told apart. The platform's own module is ServiceCenter in every
    /// direction, with ShownAs (System), the name Manage Dependencies and searchPublicElements give it (it was (System)
    /// where the environment's module list, which lacks it, could not name it, and ServiceCenter where the
    /// application's details could). consumed: see PublicElementRow; a consumed answer (GetApplicationConsumedAPI:
    /// SolutionPack_ApplicationDependency.ReferencedModules) repeats a producer module once per module of the consumer
    /// that references it and names that consuming module nowhere (a referenced module has only UID, Kind,
    /// ReferencedAPI and ESpaceType), so its rows are merged by UID, in the order each first appears: the elements are
    /// the union (each once, by key, else name and kind), and ConsumingModules says how many of the server's rows were
    /// merged (how many of the consumer's modules reference it). </summary>
    private static Dictionary<string, object?> ApplicationApiRow(object api, ApiNames names, bool consumed)
    {
        var row =
            Reflect.Pick(
                api, "Name", "Key", "ApplicationKind", "ForgeBaseVersion", "HasLocalChanges", "APIHash", "ContentHash");
        var modules = new List<Dictionary<string, object?>>();
        var merged =
            new Dictionary<string, (Dictionary<string, object?> Row, List<Dictionary<string, object?>> Elements, HashSet<string> Seen)>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in Reflect.Enumerate(Reflect.TryGet(api, "Modules")))
        {
            var uid = IdOf(Reflect.TryGet(module, "UID"));
            var rawElements = Reflect.Enumerate(Reflect.TryGet(module, "PublicElements"));
            var elements = rawElements.Select(e => PublicElementRow(e, names, consumed)).ToList();
            var name = (uid != null ? names.Modules.GetValueOrDefault(uid) : null)
                ?? elements.Select(e => e.GetValueOrDefault("ProducerName") as string)
                    .FirstOrDefault(n => !string.IsNullOrEmpty(n));
            if (consumed && (uid ?? name) is { } group && merged.TryGetValue(group, out var known))
            {
                for (var i = 0; i < rawElements.Count; i++)
                {
                    if (known.Seen.Add(ElementIdentity(rawElements[i], elements[i])))
                    {
                        known.Elements.Add(elements[i]);
                    }
                }

                known.Row["ConsumingModules"] = (known.Row["ConsumingModules"] as int? ?? 1) + 1;
                continue;
            }

            var moduleRow = Reflect.Pick(module, "Kind", "ESpaceType");
            foreach (var field in new[] { "Kind", "ESpaceType" })
            {
                if (moduleRow.TryGetValue(field, out var value) && value != null)
                {
                    moduleRow[field] = value.ToString();
                }
            }

            moduleRow["Module"] = name;
            if (string.Equals(name, SystemModule, StringComparison.OrdinalIgnoreCase))
            {
                moduleRow["ShownAs"] = SystemProducer;
            }

            moduleRow["Key"] = uid;
            var kept = new List<Dictionary<string, object?>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rawElements.Count; i++)
            {
                if (!consumed || seen.Add(ElementIdentity(rawElements[i], elements[i])))
                {
                    kept.Add(elements[i]);
                }
            }

            moduleRow["PublicElements"] = kept;
            if (consumed)
            {
                moduleRow["ConsumingModules"] = 1;
                if ((uid ?? name) is { } first)
                {
                    merged[first] = (moduleRow, kept, seen);
                }
            }

            modules.Add(moduleRow);
        }

        row["Modules"] = modules;
        return row;
    }

    /// <summary>An element once in a merged module: its key, else its name and kind.</summary>
    private static string ElementIdentity(object raw, Dictionary<string, object?> row) =>
        IdOf(Reflect.TryGet(raw, "Key")) ?? $"{row.GetValueOrDefault("Name")}|{row.GetValueOrDefault("Kind")}";

    /// <summary>The keys of the modules in API rows that could not be named (null when every one is).</summary>
    private static string? UnnamedModules(IEnumerable<Dictionary<string, object?>?> apis)
    {
        var unnamed = apis.OfType<Dictionary<string, object?>>()
            .SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? [])
            .Where(m => m.GetValueOrDefault("Module") is not string { Length: > 0 })
            .Select(m => m.GetValueOrDefault("Key") as string ?? "(no key)")
            .Distinct()
            .ToList();
        return unnamed.Count == 0 ? null : string.Join(", ", unnamed);
    }

    /// <summary>
    /// The application's address as Service Studio's Open in Browser builds it (GetPageUri): GetApplicationUrl answers
    /// the application's own address prefix, empty when it has none (not "not deployed": empty is Service Studio's
    /// normal answer then); with a prefix the address is base/prefix/frontOffice, without one base/frontOffice/. An
    /// absolute answer is kept as it is. The details' ApplicationUrl stands in for an empty GetApplicationUrl. Null
    /// when there is no front-office module and no address of the application's own, or no base address to build on.
    /// </summary>
    private static (string? Url, string? Source) ApplicationAddress(
        string? answered, string? detailsUrl, string? frontOffice, string? baseUri)
    {
        var root = string.IsNullOrWhiteSpace(baseUri) ? null : baseUri.Trim().TrimEnd('/');
        var module = string.IsNullOrWhiteSpace(frontOffice) ? null : frontOffice.Trim();
        foreach (var (candidate, source) in new[]
        {
            (answered, "GetApplicationUrl"),
            (detailsUrl, "the details' ApplicationUrl")
        })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var text = candidate.Trim();
            if (Uri.TryCreate(text, UriKind.Absolute, out var absolute)
                && (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp))
            {
                return (text, source);
            }

            if (root != null)
            {
                var prefix = text.Trim('/');
                return (module != null ? $"{root}/{prefix}/{module}" : $"{root}/{prefix}/",
                    $"{source} (the application's address prefix \"{prefix}\") on the environment's address"
                        + (module != null
                        ? $", then the front-office module {module}, as Service Studio's Open in Browser builds it"
                        : ""));
            }
        }

        if (module != null && root != null)
        {
            return ($"{root}/{module}/",
                $"the front-office module's address ({root}/{module}/): GetApplicationUrl answered no address of the application's own, "
                + "and Service Studio's Open in Browser then builds the address from the module's name");
        }

        return (null, null);
    }

    /// <summary>The environment's address Service Studio builds page addresses on (the provider's BaseHostUri), else
    /// https://host.</summary>
    private static string? BaseAddress(Connection connection) =>
        Reflect.TryGet(connection.Provider, "BaseHostUri") is Uri { IsAbsoluteUri: true } uri ? uri.AbsoluteUri
        : string.IsNullOrEmpty(connection.Host) ? null : "https://" + connection.Host;
}
