using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>The environment Service Studio is signed in to; when it's signed in to several, the one named by
    /// host.</summary>
    private static Connection Pick(string? host)
    {
        // Ready ones first: a window that dropped its login, or has no services yet, fails the call.
        var signedIn =
            Connections().Where(c => !string.IsNullOrEmpty(c.Host) && !string.IsNullOrEmpty(c.User))
                .OrderByDescending(c => c.Ready).ToList();
        if (signedIn.Count == 0)
        {
            throw new BridgeException("Service Studio isn't signed in to any environment: sign in there first.");
        }

        var hosts = signedIn.Select(c => c.Host!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (host != null)
        {
            return signedIn.FirstOrDefault(c => string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase))
                ?? throw new BridgeException(
                    $"Service Studio isn't signed in to {host}; it's signed in to {string.Join(", ", hosts)}.");
        }

        if (hosts.Count > 1)
        {
            throw new BridgeException(
                $"Service Studio is signed in to several environments ({string.Join(", ", hosts)}): pass host to pick one.");
        }

        return signedIn[0];
    }

    /// <summary>Every result says which environment it came from.</summary>
    private static object Scoped(Connection connection, object result) => new
    {
        Environment = new { connection.Host, connection.DisplayName, connection.User },
        Result = result,
    };

    private static object ApplicationService(Connection connection) =>
        Reflect.Get(connection.Provider, "ApplicationManagementService")
        ?? throw new BridgeException("Service Studio has no application service for this connection.");

    private static object FindModule(Connection connection, string name, List<object>? modules = null)
    {
        modules ??= Modules(connection);
        var exact =
            modules.Where(
                m => string.Equals(Reflect.TryGet(m, "Name") as string, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        if (exact.Count > 1)
        {
            var which = exact.Select(m => $"{Reflect.TryGet(m, "Kind")} in {Reflect.TryGet(m, "ApplicationName")}");
            throw new BridgeException(
                $"More than one module is named {name} ({string.Join("; ", which)}); oml studio can't tell them apart yet.");
        }

        var close = modules
            .Select(m => Reflect.TryGet(m, "Name") as string)
            .Where(n => n != null && n.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        throw new BridgeException(
            $"No module named {name}."
                + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : string.Empty));
    }

    /// <summary>A module of a bulk selection, by name or by key (the form the download manifest records).</summary>
    private static object FindModuleOrKey(string name, List<object> modules)
    {
        var byKey =
            Guid.TryParse(name, out var key) ? modules.Where(m => KeyGuid(Reflect.TryGet(m, "Key")) == key).ToList()
            : [];
        var found =
            byKey.Count > 0 ? byKey
            : modules.Where(
                m => string.Equals(Reflect.TryGet(m, "Name") as string, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        if (found.Count == 1)
        {
            return found[0];
        }

        if (found.Count > 1)
        {
            var which = found.Select(m => $"{Reflect.TryGet(m, "Kind")} in {Reflect.TryGet(m, "ApplicationName")}");
            throw new BridgeException(
                $"More than one module is named {name} ({string.Join("; ", which)}); pass its key instead.");
        }

        var close = modules
            .Select(m => Reflect.TryGet(m, "Name") as string)
            .Where(n => n != null && n.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        throw new BridgeException(
            $"No module named {name}."
                + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : " listModules lists them."));
    }

    /// <summary>
    /// The published version: the one entry flagged active (Service Studio sets it from the module's
    /// published version id). None when the module has never been published. The module list's own
    /// VersionId isn't a substitute: on servers still on the SOAP API it's the latest upload.
    /// </summary>
    private static VersionEntry? Published(List<VersionEntry> versions)
    {
        var active = versions.Where(v => Reflect.TryGet(v.Raw, "IsActive") is true).ToList();
        return active.Count == 1 ? active[0] : null;
    }

    /// <summary>
    /// Resolves "published", "latest" or a version number. Choices such as "someone's last upload
    /// after the published version" are the agent's to make from getModuleVersions' list.
    /// </summary>
    private static (VersionEntry? Entry, int VersionId, List<VersionEntry> Versions) Select(
        Connection connection, object module, string? selector, bool refresh = false)
    {
        var choice = string.IsNullOrWhiteSpace(selector) ? "published" : selector.Trim().ToLowerInvariant();
        var versions = Versions(connection, module, refresh);
        switch (choice)
        {
            case "published":
                // 0 lets the server pick the published version itself. With nothing published it
                // would quietly send the latest upload instead, so refuse.
                var published = Published(versions)
                    ?? throw new BridgeException(
                        $"{Reflect.TryGet(module, "Name")} has no published version: pass version \"latest\" or a number from getModuleVersions.");
                return (published, 0, versions);

            case "latest":
                var latest = versions.FirstOrDefault() ?? throw new BridgeException("The module has no versions.");
                return (latest, latest.VersionId, versions);

            default:
                if (!int.TryParse(choice, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ArgumentException(
                        "version must be \"published\", \"latest\" or a version number from getModuleVersions.");
                }

                var entry = versions.FirstOrDefault(v => v.Version == number)
                    ?? throw new BridgeException($"The module has no version {number}; getModuleVersions lists them.");
                return (entry, entry.VersionId, versions);
        }
    }

    /// <summary>
    /// Runs one server call at a time, with a timeout, and surfaces the real exception. What is
    /// recorded is the call's whole cost, the wait for the gate included, for status to show.
    /// </summary>
    private static T Run<T>(Func<T> body, int timeoutSeconds = 120, string? what = null) =>
        Timing.Measure(what ?? "server call", () =>
    {
        if (!Monitor.TryEnter(CallGate, TimeSpan.FromSeconds(timeoutSeconds)))
        {
            throw new BridgeException("Another oml studio call is still running; try again.");
        }

        try
        {
            var task = Task.Run(body);
            if (!task.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                throw new BridgeException($"Service Studio didn't answer within {timeoutSeconds} s.");
            }

            return task.Result;
        }
        catch (AggregateException ex)
        {
            throw Reflect.Unwrap(ex);
        }
        finally
        {
            Monitor.Exit(CallGate);
        }
    });

    /// <summary>
    /// The first items of a long list, with the total and how to get the rest: narrow, when the tool
    /// takes filters, says how ("narrow it with filter"); newest says the list runs newest first.
    /// CacheAgeSeconds is how old the kept list this page came from is, null when this call fetched it.
    /// </summary>
    private static object Page<T>(List<T> items, int? limit, string? narrow, bool newest = false, int? cacheAge = null)
    {
        var max = limit is { } asked ? Math.Clamp(asked, 1, MaxLimit) : Math.Max(items.Count, 1);
        var shown = newest ? $"The {max} newest of {items.Count}" : $"The first {max} of {items.Count}";
        var more =
            narrow == null ? $"raise limit (up to {MaxLimit}) for more"
            : $"{narrow}, or raise limit (up to {MaxLimit}) for more";
        return new
        {
            Total = items.Count,
            Returned = Math.Min(items.Count, max),
            Note = items.Count > max ? $"{shown}; {more}." : null,
            CacheAgeSeconds = cacheAge,
            Items = items.Take(max).ToList(),
        };
    }

    /// <summary>A key as the text results show for it (a global key's GUID), to match keys across services.</summary>
    private static string? KeyId(object? key) => key == null ? null : Json.ToNode(key)?.ToString();

    /// <summary>
    /// The public-elements service names the producer of the platform's own elements (ListAppend,
    /// Site_Property, User…) after the module that implements them, ServiceCenter. Manage
    /// Dependencies, listReferenceable and a module's references call that producer (System), and
    /// list no ServiceCenter: oml studio shows (System) too, and takes either name as a producer.
    /// </summary>
    private const string SystemProducer = "(System)";
    private const string SystemModule = "ServiceCenter";

    /// <summary>The environment's public elements with this exact name, of the kind and producer asked for (any, when
    /// null).</summary>
    private static List<object> PublicElementsNamed(
        Connection connection, string element, string? producer, string? kind, bool refresh = false)
    {
        var wantedKind = kind == null ? null : ElementKind(kind);
        return PublicElements(connection, refresh)
            .Where(e => string.Equals(Reflect.TryGet(e, "Name") as string, element, StringComparison.OrdinalIgnoreCase))
            .Where(
                e =>
                    wantedKind == null
                    || string.Equals(
                        ElementKind(Reflect.TryGet(e, "Type")?.ToString()),
                        wantedKind,
                        StringComparison.OrdinalIgnoreCase))
            .Where(e => FromProducer(e, producer))
            .ToList();
    }

    /// <summary>A public element as results name it: "Name (Kind) in Producer".</summary>
    private static string DescribeElement(object e) =>
        $"{Reflect.TryGet(e, "Name")} ({ElementKind(Reflect.TryGet(e, "Type")?.ToString())}) in {ProducerName(e)}";

    /// <summary>A public element's producer as Manage Dependencies names it: (System) for ServiceCenter's
    /// elements.</summary>
    private static string? ProducerName(object element)
    {
        var name = Reflect.TryGet(element, "ApplicationName") as string;
        return string.Equals(name, SystemModule, StringComparison.OrdinalIgnoreCase) ? SystemProducer : name;
    }

    /// <summary>Whether a public element comes from the producer asked for (any, when null); (System) and ServiceCenter
    /// name the same one.</summary>
    private static bool FromProducer(object element, string? producer) =>
        producer == null
        || string.Equals(ProducerName(element), producer, StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            Reflect.TryGet(element, "ApplicationName") as string, producer, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sets a public field or property, on a class or a boxed struct.</summary>
    private static void SetMember(object target, string name, object? value, bool required = true)
    {
        var type = target.GetType();
        if (type.GetField(name, BindingFlags.Public | BindingFlags.Instance) is { } field)
        {
            field.SetValue(target, value);
        }
        else if (type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { CanWrite: true } property)
        {
            property.SetValue(target, value);
        }
        else if (required)
        {
            throw new BridgeException($"Service Studio's {type.Name} has no {name} in this build.");
        }
    }

    /// <summary>"ReferenceAction" and "Action" are the same kind; results use the short form.</summary>
    private static string? ElementKind(string? kind) =>
        kind != null && kind.StartsWith("Reference", StringComparison.Ordinal) && kind.Length > "Reference".Length
            ? kind["Reference".Length..] : kind;

    private static bool Matches(string? value, string? filter) =>
        filter == null || (value != null && value.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private static int ToInt(object? value)
    {
        try
        {
            return value is IConvertible ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static readonly string[] MessageTextProperties = ["Text", "Message", "Description"];

    private static string MessageText(object? message) =>
        MessageTextProperties.Select(n => Reflect.TryGet(message, n) as string)
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
        ?? message?.ToString()
        ?? "no reason given";

    /// <summary>
    /// A name as a folder or file name, the same every run and the same as oml studio pull's (oml-cli
    /// src/StudioBridge.cs, Safe): characters Windows refuses become _, a trailing dot or space becomes _, a reserved
    /// device name (CON, NUL, COM1, ...) gets a _ after it, and an empty name is _.
    /// </summary>
    private static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var s = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            s.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var text = s.ToString();
        var end = text.Length;
        while (end > 0 && text[end - 1] is '.' or ' ')
        {
            end--;
        }

        text = text[..end] + new string('_', text.Length - end);
        if (text.Length == 0)
        {
            return "_";
        }

        var stem = text.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] is >= '0' and <= '9'))
        {
            text = text.Insert(text.Split('.')[0].Length, "_");
        }

        return text;
    }
}
