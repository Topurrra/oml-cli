using System.Reflection;
using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

/// <summary>
/// Service Studio's own verdict, read only. getTrueChange returns the TrueChange (Verify) messages of a module open in
/// Service Studio, whole: ESpace.Verify(aggregator) is the call the TrueChange tab's list comes from (it brings the
/// module's verify caches up to date and returns every message, the model feature ones included); cachedOnly reads the
/// caches as they are (ESpace.GetOwnMessagesInVerifyCache), without bringing them up to date. Neither changes the
/// module: the caches are Service Studio's own bookkeeping. checkJavaScript sends texts to the checker Service Studio's
/// editors use (JavaScriptValidator and JsonValidator, which ask Studio's node process through NodeHub.NodeAPI), and
/// returns the error's line, column and message the node process reports. Every member is looked up by name at call
/// time: a Service Studio build that lacks one fails the tool with a message naming it.
/// </summary>
internal static partial class Studio
{
    private sealed record VerifyApi(
        Type ESpace,
            MethodInfo? VerifyWithTab,
            MethodInfo? Verify,
            MethodInfo Cached,
            Type Message,
            Type? Textual,
            PropertyInfo Signature,
            PropertyInfo Parent);

    private static VerifyApi? verifyApi;

    /// <summary>ESpace's verify calls and VerifyMessage, resolved once (status, Capabilities.TrueChange).</summary>
    private static VerifyApi VerifyMembers()
    {
        if (verifyApi != null)
        {
            return verifyApi;
        }

        var eSpace = Reflect.FindType("ServiceStudio.Model.ESpace", "ServiceStudio.Framework");
        var verifies =
            eSpace.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == "Verify").ToList();
        var withTab =
            verifies.FirstOrDefault(
                m => m.GetParameters() is { Length: 1 } p && p[0].ParameterType.Name == "IBaseAggregatorPresenter");
        var plain = verifies.FirstOrDefault(m => m.GetParameters().Length == 0);
        if (withTab == null && plain == null)
        {
            throw new BridgeException("ESpace.Verify() and ESpace.Verify(IBaseAggregatorPresenter) are missing");
        }

        var cached =
            eSpace.GetMethod(
                "GetOwnMessagesInVerifyCache", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
            ?? throw new BridgeException("ESpace.GetOwnMessagesInVerifyCache() is missing");
        var message = Reflect.FindType("ServiceStudio.Verify.VerifyMessage", "ServiceStudio.Framework");
        foreach (var name in new[] { "Id", "Type", "IsError", "ObjectIdentifier" })
        {
            if (message.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) == null)
            {
                throw new BridgeException($"VerifyMessage.{name} is missing");
            }
        }

        var signature = Reflect.FindType("OutSystems.Model.IObjectSignature", "OutSystems.Model.V1");
        return verifyApi = new VerifyApi(eSpace, withTab, plain, cached, message,
            message.Assembly.GetType("ServiceStudio.Verify.TextualVerifyMessage"),
            signature.GetProperty("GlobalKey") ?? throw new BridgeException("IObjectSignature.GlobalKey is missing"),
            signature.GetProperty("Parent") ?? throw new BridgeException("IObjectSignature.Parent is missing"));
    }

    /// <summary>One TrueChange message, read in Service Studio's context.</summary>
    private sealed record VerifyRow(
        string? Id,
            string? Type,
            bool IsError,
            bool Hidden,
            string? Message,
            string? Detail,
            string? ExtraInfo,
            int? HelpRef,
            string? HelpUrl,
        string? ElementKey,
            string? Element,
            string? ElementKind,
            string? Path,
            string[]? Properties,
            string[]? Parameters,
            int? Start,
            int? Length,
        string[] Keys);

    /// <summary>
    /// The TrueChange messages of a module open in Service Studio. keys (GlobalKey texts, comma-separated) keeps the
    /// messages on those elements or on anything inside them, and says which of the keys the open module has.
    /// </summary>
    public static object GetTrueChange(string? host, string module, string? keys, bool cachedOnly)
    {
        var api = VerifyMembers();
        var (connection, tab, name) = ResolveOpenModule(host, module);
        if (tab == null)
        {
            throw NotOpen(module, connection);
        }

        module = name;
        var eSpace =
            Reflect.Get(tab, "OwnerESpace")
            ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
        if (!api.ESpace.IsInstanceOfType(eSpace))
        {
            throw new BridgeException(
                $"Service Studio's module object for {module} is a {eSpace.GetType().FullName}, not a ServiceStudio.Model.ESpace: this Service Studio build changed it.");
        }

        var wanted =
            (keys ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
        var rows = new List<VerifyRow>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        string how = string.Empty;
        InContext(tab, $"Reading the TrueChange messages of {module}", () =>
        {
            object? messages = null;
            if (!cachedOnly)
            {
                try
                {
                    if (api.VerifyWithTab != null
                        && api.VerifyWithTab.GetParameters()[0].ParameterType.IsInstanceOfType(tab))
                    {
                        messages = Reflect.Enumerate(api.VerifyWithTab.Invoke(eSpace, [tab]));
                        how = "verified";
                    }
                    else if (api.Verify != null)
                    {
                        messages = Reflect.Enumerate(api.Verify.Invoke(eSpace, null));
                        how =
                            "verified (without the model feature messages: ESpace.Verify(IBaseAggregatorPresenter) does not take this tab)";
                    }
                }
                catch (Exception ex)
                {
                    // Service Studio verifies on its own schedule and can refuse now (caches it cannot refresh yet).
                    how =
                        $"cached: Service Studio could not verify now ({Reflect.Unwrap(ex).Message}); ask again shortly for a fresh list";
                    messages = null;
                }
            }

            if (messages == null)
            {
                messages = Reflect.Enumerate(api.Cached.Invoke(eSpace, null));
                if (how.Length == 0)
                {
                    how =
                        cachedOnly ? "cached"
                        : "cached: this Service Studio build has no ESpace.Verify that takes this tab";
                }
            }

            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var message in Reflect.Enumerate(messages))
            {
                if (seen.Add(message))
                {
                    rows.Add(ReadVerifyMessage(api, message));
                }
            }

            if (wanted.Count > 0)
            {
                FindKeys(api, eSpace, wanted, present, FreshRows(how, rows));
            }
        }, wait: true, timeoutSeconds: 55);

        var kept = wanted.Count == 0 ? rows : rows.Where(r => r.Keys.Any(wanted.Contains)).ToList();
        var visible = kept.Where(r => !r.Hidden).ToList();
        var missing = wanted.Where(k => !present.Contains(k)).ToList();
        return Scoped(connection, new
        {
            Module = module,
            Source = how,
            Total = rows.Count,
            Returned = kept.Count,
            Errors = visible.Count(r => r.IsError),
            Warnings = visible.Count(
                r => !r.IsError && string.Equals(r.Type, "Warning", StringComparison.OrdinalIgnoreCase)),
            Hidden = kept.Count(r => r.Hidden),
            KeysAsked = wanted.Count > 0 ? wanted.Count : (int?)null,
            KeysFound = wanted.Count > 0 ? wanted.Count - missing.Count : (int?)null,
            KeysMissing = missing.Count > 0 ? missing : null,
            Note = missing.Count > 0
                ? $"{missing.Count} of the elements asked for are not in the copy open in Service Studio: it is not the version they were made in (open the changed module in Service Studio, then ask again)."
                : null,
            Messages = kept.Select(r => new
            {
                r.Id,
                r.Type,
                r.IsError,
                r.Hidden,
                r.Message,
                r.Detail,
                r.ExtraInfo,
                r.HelpRef,
                r.HelpUrl,
                r.ElementKey,
                r.Element,
                r.ElementKind,
                r.Path,
                r.Properties,
                r.Parameters,
                r.Start,
                r.Length,
            }).ToList(),
        });
    }

    private static VerifyRow ReadVerifyMessage(VerifyApi api, object message)
    {
        // Message, Detail, ExtraInfo and HelpRef are IMessageObject's, implemented explicitly: Reflect.Get finds them
        // through the interface.
        string? Text(string member) => Reflect.TryGet(message, member)?.ToString();
        var helpRef = Reflect.TryGet(message, "HelpRef") is int h && h != 0 ? h : (int?)null;
        object? element = null;
        if (Reflect.TryGet(message, "ObjectIdentifier") is { } id)
        {
            element =
                Reflect.TryCall(id, "TryGetAbstractObjectIfLoaded") ?? Reflect.TryCall(id, "TryGetAbstractObject");
        }

        var keys = new List<string>();
        var names = new List<string>();
        string? kind = null, elementName = null, elementKey = null;
        for (var e = element; e != null && !api.ESpace.IsInstanceOfType(e); e = ParentOf(api, e))
        {
            var key = KeyOf(api, e);
            if (key != null)
            {
                keys.Add(key);
            }

            var n = Reflect.TryGet(e, "Name") as string;
            if (e == element)
            {
                kind = e.GetType().Name;
                elementName = n;
                elementKey = key;
            }

            if (!string.IsNullOrEmpty(n))
            {
                names.Insert(0, n);
            }

            if (keys.Count > 64)
            {
                break; // a parent chain that loops: the model never nests this deep
            }
        }

        var textual = api.Textual != null && api.Textual.IsInstanceOfType(message);
        return new VerifyRow(
            Text("Id") ?? Text("MessageId"),
            Text("Type"),
            Reflect.TryGet(message, "IsError") is true,
            Reflect.TryGet(message, "IsHidden") is true,
            Text("Message"),
            Text("Detail") is { Length: > 0 } d ? d : null,
            Text("ExtraInfo") is { Length: > 0 } x ? x : null,
            helpRef,
            Text("HelpUrl") is { Length: > 0 } u ? u : null,
            elementKey,
            elementName,
            kind,
            names.Count > 0 ? "/" + string.Join("/", names) : null,
            Reflect.TryGet(message, "PropertyNames") is string[] { Length: > 0 } p ? p : null,
            Reflect.TryGet(message, "MessageParameters") is string[] { Length: > 0 } a ? a : null,
            textual ? Reflect.TryGet(message, "StartPosition") as int? : null,
            textual ? Reflect.TryGet(message, "Length") as int? : null,
            keys.ToArray());
    }

    /// <summary>The element that holds this one (IObjectSignature.Parent); null at the top or when it can't be
    /// read.</summary>
    private static object? ParentOf(VerifyApi api, object element)
    {
        if (!api.Parent.DeclaringType!.IsInstanceOfType(element))
        {
            return null;
        }

        try
        {
            return api.Parent.GetValue(element);
        }
        catch
        {
            return null;
        }
    }

    private static string? KeyOf(VerifyApi api, object element)
    {
        if (!api.Signature.DeclaringType!.IsInstanceOfType(element))
        {
            return null;
        }

        try
        {
            return api.Signature.GetValue(element)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Which of the keys the open module has: every element is read once (IObjectSignature.GetAllDescendantsOfType),
    /// and every key of the messages read when they are fresh (rows: the element of each message and the ones holding
    /// it, all live in the module; the caller passes none for a cached list).
    /// </summary>
    private static void FindKeys(
        VerifyApi api, object eSpace, HashSet<string> wanted, HashSet<string> present, IEnumerable<VerifyRow> rows)
    {
        foreach (var row in rows)
        {
            foreach (var key in row.Keys)
            {
                MarkPresent(wanted, key, present);
            }
        }

        if (present.Count == wanted.Count)
        {
            return;
        }

        var signature = api.Signature.DeclaringType!;
        var all = signature.GetMethod("GetAllDescendantsOfType")?.MakeGenericMethod(signature)
            ?? throw new BridgeException("IObjectSignature.GetAllDescendantsOfType is missing");
        if (KeyOf(api, eSpace) is { } own)
        {
            MarkPresent(wanted, own, present);
        }

        foreach (var element in Reflect.Enumerate(all.Invoke(eSpace, null)))
        {
            if (KeyOf(api, element) is { } key)
            {
                MarkPresent(wanted, key, present);
                if (present.Count == wanted.Count)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// The messages that vouch for a key: only a fresh list (how starts with "verified"). A cached list can name
    /// elements the open copy no longer has, and keysMissing is there to catch such a stale copy.
    /// </summary>
    private static IEnumerable<VerifyRow> FreshRows(string how, IEnumerable<VerifyRow> rows) =>
        how.StartsWith("verified", StringComparison.Ordinal) ? rows : [];

    /// <summary>
    /// A key the module has: the one asked for, and a part of it asked for ("&lt;key&gt;.#StyleSheet", a theme's style
    /// sheet, as a message's element key gives it): the descendants list leaves such parts out, so check's own key was
    /// called missing. </summary>
    private static void MarkPresent(HashSet<string> wanted, string key, HashSet<string> present)
    {
        if (wanted.Contains(key))
        {
            present.Add(key);
        }

        foreach (var asked in wanted)
        {
            if (asked.Length > key.Length + 2 && asked.StartsWith(key, StringComparison.Ordinal)
                && string.CompareOrdinal(asked, key.Length, ".#", 0, 2) == 0)
            {
                present.Add(asked);
            }
        }
    }

    private sealed record ScriptApi(
        PropertyInfo Hub, MethodInfo? Send, Type? Message, int? EsVersion, MethodInfo Es, MethodInfo Json);

    private static ScriptApi? scriptApi;

    /// <summary>
    /// Studio's node checker: NodeHub.NodeAPI (the one JavaScriptValidator and JsonValidator call). Send, Message and
    /// EsVersion are what NodeAPI.SyntaxCheckES itself does, with the reply read whole for the error's position;
    /// without them (a later build) the public SyntaxCheckES and SyntaxCheckJSON still say valid or not.
    /// </summary>
    private static ScriptApi ScriptMembers()
    {
        if (scriptApi != null)
        {
            return scriptApi;
        }

        // The validators the editors use: their presence says this build checks JavaScript this way.
        Reflect.FindType("ServiceStudio.Presenter.LanguageValidators.JavaScriptValidator", "ServiceStudio.Presenter");
        // Types only: NodeHub.NodeAPI starts Studio's node process when first read, so status never reads it.
        var hub = Reflect.FindType("ServiceStudio.NodeServices.NodeHub", "ServiceStudio.NodeServices")
            .GetProperty("NodeAPI", BindingFlags.Public | BindingFlags.Static)
                ?? throw new BridgeException("NodeHub.NodeAPI is missing");
        var type = hub.PropertyType.Assembly.GetType("ServiceStudio.NodeServices.API.NodeAPI") ?? hub.PropertyType;
        var es =
            type.GetMethod("SyntaxCheckES", [typeof(string)])
            ?? throw new BridgeException("NodeAPI.SyntaxCheckES(string) is missing");
        var json =
            type.GetMethod("SyntaxCheckJSON", [typeof(string)])
            ?? throw new BridgeException("NodeAPI.SyntaxCheckJSON(string) is missing");
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        MethodInfo? send = null;
        for (var t = type; t != null && send == null; t = t.BaseType)
        {
            send =
                t.GetMethods(Any | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(
                        m =>
                            m.Name == "SendMessageBlocking" && m.GetParameters().Length == 1
                            && m.ReturnType == typeof(string));
        }

        var message = type.Assembly.GetType("ServiceStudio.NodeServices.Messages.SyntaxCheckMessage");
        var version =
            type.GetField("EsVersion", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(
                null) as int?;
        string[] writable = ["Code", "Type", "Version"];
        var full = send != null && message != null && version != null && message.GetConstructor(Type.EmptyTypes) != null
            && writable.All(p => message.GetProperty(p)?.CanWrite == true);
        return scriptApi = new ScriptApi(hub, full ? send : null, full ? message : null, version, es, json);
    }

    private sealed record ScriptResult(int Index, string Kind, bool Valid, int? Line, int? Column, string? Error);

    /// <summary>Checks each text with Service Studio's own checker. items: strings (JavaScript) or {code,
    /// json}.</summary>
    public static object CheckJavaScript(JsonArray items)
    {
        var api = ScriptMembers();
        var node =
            OnUiThread(() => api.Hub.GetValue(null), timeoutMilliseconds: 30000)
            ?? throw new BridgeException("NodeHub.NodeAPI gave nothing.");
        var send = api.Send != null && api.Send.DeclaringType!.IsInstanceOfType(node) ? api.Send : null;
        var results = new List<ScriptResult>();
        for (var i = 0; i < items.Count; i++)
        {
            var (code, isJson) = items[i] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => (s, false),
                JsonObject o => (o["code"]?.GetValue<string>()
                    ?? throw new ArgumentException($"items[{i}] has no code."),
                    o["json"] is JsonValue j && j.TryGetValue<bool>(out var b) && b),
                _ => throw new ArgumentException(
                    $"items[{i}] must be a text or {{\"code\": \"...\", \"json\": true|false}}."),
            };
            var index = i;
            // Studio's node process answers one message at a time on one socket, and its editors ask it from the UI
            // thread: asking from there too keeps two questions from crossing.
            results.Add(OnUiThread(() => CheckOne(api, node, send, index, code, isJson), timeoutMilliseconds: 30000));
        }

        return new
        {
            Checker = "Service Studio's own JavaScript checker (JavaScriptValidator / JsonValidator: its node process)",
            // The ECMAScript edition the checker parses JavaScript as (NodeAPI.EsVersion: 8 is ES2017), so a text it
            // refuses can be told apart from one a newer edition allows; null when this build does not say.
            EsVersion = api.EsVersion,
            EsEdition = EsEdition(api.EsVersion),
            Positions = send != null,
            Total = results.Count,
            Invalid = results.Count(r => !r.Valid),
            Results = results,
        };
    }

    /// <summary>An ECMAScript version number as its edition's name: 6 to 2014 are numbers of a year (8 is ES2017),
    /// earlier ones ES3, ES5, and a build that reports the year itself (2017) keeps it.</summary>
    private static string? EsEdition(int? version) =>
        version is not int v ? null : v >= 6 && v < 2015 ? $"ES{2009 + v}" : $"ES{v}";

    private static ScriptResult CheckOne(
        ScriptApi api, object node, MethodInfo? send, int index, string code, bool json)
    {
        var kind = json ? "json" : "javascript";
        if (send == null)
        {
            var valid = (bool)(json ? api.Json : api.Es).Invoke(node, [code])!;
            return new ScriptResult(
                index, kind, valid, null, null, valid ? null : "invalid (this Service Studio build gives no position)");
        }

        var message = Activator.CreateInstance(api.Message!)!;
        api.Message!.GetProperty("Code")!.SetValue(message, code);
        api.Message.GetProperty("Type")!.SetValue(message, json ? "json" : "es");
        if (!json)
        {
            api.Message.GetProperty("Version")!.SetValue(message, api.EsVersion!.Value);
        }

        var reply =
            send.Invoke(node, [message]) as string
            ?? throw new BridgeException("Service Studio's node process gave no answer.");
        return SyntaxReply(index, kind, reply);
    }

    /// <summary>
    /// The node process's answer to a syntax check, read: {"Reply": {"isValid": ..., "syntaxError": {"lineNumber",
    /// "column", "message"}}} (Service Studio's node bundle; its C# reply type calls the error ErrorDetails, read too).
    /// The bundle sends -1 for a line or column the parser did not give, and "" for no message: those come back null.
    /// </summary>
    private static ScriptResult SyntaxReply(int index, string kind, string reply)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(reply);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new BridgeException($"Service Studio's node process answered something that is not JSON: {reply}");
        }

        var report =
            Member(parsed, "Reply")
            ?? throw new BridgeException($"Service Studio's node process answered without a reply: {reply}");
        var isValid = Member(report, "IsValid") is JsonValue ok && ok.TryGetValue<bool>(out var flag) && flag;
        if (isValid)
        {
            return new ScriptResult(index, kind, true, null, null, null);
        }

        var details = Member(report, "SyntaxError") ?? Member(report, "ErrorDetails");
        int? Number(string name) =>
            Member(details, name) is JsonValue n && n.TryGetValue<int>(out var x) && x >= 0 ? x : null;
        return new ScriptResult(index, kind, false, Number("LineNumber"), Number("Column"),
            Member(details, "Message") is JsonValue m && m.TryGetValue<string>(out var text) && text.Length > 0 ? text
                : null);
    }

    /// <summary>A member of a JSON object by name, ignoring case (Newtonsoft, which Studio reads it with,
    /// does).</summary>
    private static JsonNode? Member(JsonNode? node, string name) =>
        node is JsonObject o
            ? o.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;
}
