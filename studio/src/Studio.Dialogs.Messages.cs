using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// Closes the messages of the reference check Service Studio runs once a module has loaded
    /// (ServerOperations.CheckForIncompatibleOrMissingReferences), in the tab of a module oml studio
    /// is opening, as their close button does. The check shows one of three: the missing-dependencies
    /// prompt when references are incompatible or missing; the server error its server call failed
    /// with (a communication error, as when a cancel cuts the call short); or "not logged in". Like
    /// every message, each is a modal dialog window for the tab, hosting Service Studio's Messages
    /// view (MessagesProvider.ShowMessage), that stops the tab's queue and the opens queued after it.
    /// Closing the window, rather than pressing a button, gives the message's own Cancel answer, which
    /// Service Studio takes as "not now". They're told apart by id, which no translation changes;
    /// every other message is left for the user.
    /// </summary>
    private static void AnswerReferenceCheckMessages()
    {
        var ids = ReferenceCheckMessageIds();
        var prompt = MissingDependenciesIds();
        var tabs = OnUiThread(() => LoadedPendingTabs().Select(t => (t.Module, t.Tab)).ToList());
        CloseMessages(
            tabs,
            module => Opening.TryGetValue(module, out var pending) && pending.PromptOnly ? prompt : ids,
            "opening",
            "it isn't the reference check's");
    }

    private static HashSet<string>? missingDependenciesIds;

    /// <summary>The ids the missing-dependencies prompt carries.</summary>
    private static HashSet<string> MissingDependenciesIds() =>
        missingDependenciesIds ??=
            new HashSet<string>(
                MessageIdTexts(PresenterMessage("Reference_IncompatibleOrMissingDetected")), StringComparer.Ordinal);

    /// <summary>
    /// Closes the messages convertModule registered for the converted module's tab (Service Studio's
    /// "publish now?" question after a conversion), as their close button does: No, not now.
    /// </summary>
    private static void AnswerConversionMessages()
    {
        var tabs = OnUiThread(() =>
        {
            var runtimeType =
                Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
            return Reflect.Enumerate(Reflect.TryGet(Reflect.Static(runtimeType, "Instance"), "Aggregators"))
                .Select(a => (Module: Reflect.TryGet(Reflect.TryGet(a, "OwnerESpace"), "Name") as string, Tab: a))
                .Where(t => t.Module != null && Converting.ContainsKey(t.Module))
                .Select(t => (t.Module!, t.Tab))
                .ToList();
        });
        CloseMessages(
            tabs,
            module => Converting.TryGetValue(module, out var pending) ? pending.Ids : new HashSet<string>(),
            "converting",
            "it isn't the conversion's");
    }

    /// <summary>
    /// Closes, as their close button does, the messages in these tabs whose id the module's set has,
    /// and records each under AnsweredPrompts. Closing the window, rather than pressing a button, gives
    /// the message's own Cancel answer. Every other message is left for the user.
    /// </summary>
    private static void CloseMessages(
        List<(string Module, object Tab)> tabs,
        Func<string, IReadOnlySet<string>> ids,
        string doing,
        string leftBecause)
    {
        if (tabs.Count == 0)
        {
            return;
        }

        var closed = OnUiThread(() =>
        {
            var done = new List<(string Module, string Title, Message Message)>();
            foreach (var (module, tab) in tabs)
            {
                var ours = ids(module);
                foreach (var window in TabDialogs(tab, modal: true))
                {
                    if (MessageOf(window) is not { } message)
                    {
                        continue;
                    }

                    var title = WindowTitle(window);
                    if (message.Id == null || !ours.Contains(message.Id))
                    {
                        Describe(
                            window,
                            $"Message \"{title}\" ({message.Id}, {message.Type}) in {module}'s tab left for the user: {leftBecause}");
                        continue;
                    }

                    Reflect.Call(window, "Close");
                    done.Add((module, title, message));
                }
            }

            return done;
        });
        foreach (var (module, title, message) in closed)
        {
            Log.Info(
                $"Closed Service Studio's \"{title}\" message ({message.Id}, {message.Type}) while {doing} {module}: {message.Text}");
            var text = message.Text;
            Remember(
                title,
                [module],
                $"Closed as its close button does, which gives the message's own Cancel answer. {message.Type}: {text}");
        }
    }

    /// <summary>
    /// The ids the reference check's messages carry (MessageDefinition.Id, the first field of each
    /// catalogue entry): the missing-dependencies prompt's, and every server-communication message's,
    /// which its server errors and "not logged in" come from (as do the debugger data's, also fetched
    /// while a module opens). Each is read from Service Studio's own
    /// catalogue, with the catalogue key too in case an entry's id differs from it.
    /// </summary>
    private static HashSet<string> ReferenceCheckMessageIds()
    {
        if (referenceCheckMessages != null)
        {
            return referenceCheckMessages;
        }

        var messageId = MessageIdType();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(object? id)
        {
            if (id != null)
            {
                ids.UnionWith(MessageIdTexts(id));
            }
        }

        Add(PresenterMessage("Reference_IncompatibleOrMissingDetected"));
        // Every message catalogue of Service Studio's server communications: ServerCommunicationsMessageId,
        // and DebuggerCommunicationsMessageId for the debugger data an open also fetches.
        var server =
            Reflect.FindType(
                "ServiceStudio.ServerCommunications.API.ServerCommunicationsMessageId",
                "ServiceStudio.ServerCommunications.API");
        Type[] types;
        try
        {
            types = server.Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Select(t => t!).ToArray();
        }

        foreach (var catalogue in types.Where(t => t.IsClass && messageId.IsAssignableFrom(t)))
        {
            foreach (var field in catalogue.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.FieldType == catalogue))
            {
                Add(field.GetValue(null));
            }
        }

        return ids.Count > 1 ? referenceCheckMessages =
            ids
            : throw new BridgeException("Service Studio's catalogue gave no ids for the reference check's messages");
    }

    private static Type MessageIdType() =>
        Reflect.FindType("OutSystems.RuntimeCommon.MessageId", "OutSystems.RuntimeCommon");

    /// <summary>A message of Service Studio's own catalogue (a PresenterMessageId), by name.</summary>
    private static object PresenterMessage(string name) =>
        Reflect.FindType("ServiceStudio.Presenter.PresenterMessageId", "ServiceStudio.Presenter")
            .GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
        ?? throw new BridgeException($"PresenterMessageId.{name} is missing");

    /// <summary>A message's definition as Service Studio builds it from its catalogue: id, type, texts,
    /// buttons.</summary>
    private static object MessageDefinitionOf(object messageId)
    {
        var getMessage = Reflect.FindType("OutSystems.RuntimeCommon.MessageDefinition", "OutSystems.RuntimeCommon")
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(
                    m =>
                        m.Name == "GetMessage" && m.GetParameters() is [{ } first, { ParameterType.IsArray: true }]
                        && first.ParameterType == MessageIdType())
            ?? throw new BridgeException("MessageDefinition.GetMessage(MessageId, params string[]) is missing");
        return getMessage.Invoke(null, [messageId, Array.Empty<string>()])
            ?? throw new BridgeException("Service Studio's catalogue has no such message");
    }

    /// <summary>
    /// The ids a shown message can carry for this catalogue entry (MessageDefinition.Id, the entry's
    /// first field), with the catalogue key too in case an entry's id differs from it.
    /// </summary>
    private static IEnumerable<string> MessageIdTexts(object messageId) =>
        new[]
        {
            Reflect.TryGet(MessageDefinitionOf(messageId), "Id"),
            Reflect.TryGet(messageId, "IdInResourceBaseName")
        }
            .OfType<string>()
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal);

    private static readonly string[] MessageInfoFields = ["message", "description"];

    /// <summary>The message a dialog window shows, when it's one of Service Studio's messages (call on the UI
    /// thread).</summary>
    private static Message? MessageOf(object window)
    {
        var module = HostedModules(window).FirstOrDefault(m => m.GetType().FullName == MessagesModuleType);
        if (module == null)
        {
            return null;
        }

        // The view asks for what it shows through an event; MessagesProvider answers with the message.
        var info = (PrivateField(module, "GetInitialMessagesInfo") as Delegate)?.DynamicInvoke();
        var text =
            MessageInfoFields.Select(n => Reflect.TryGet(info, n) as string).Where(s => !string.IsNullOrWhiteSpace(s));
        return new Message(
            Reflect.TryGet(Reflect.TryGet(module, "TelemetryData"), "area") as string,
            Reflect.TryGet(info, "messageType")?.ToString() ?? "Unknown",
            Squash(string.Join(" ", text)));
    }

    /// <summary>
    /// The dialog windows Service Studio has open for a tab (call on the UI thread): DialogWindow
    /// keeps them per tab view, modal and not. A dialog held until its tab comes to the front isn't
    /// among them until then.
    /// </summary>
    private static List<object> TabDialogs(object tab, bool modal)
    {
        var view = Reflect.TryGet(tab, "View");
        var method = DialogsOfView(modal);
        return view != null && method.GetParameters()[0].ParameterType.IsInstanceOfType(view)
            ? Reflect.Enumerate(method.Invoke(null, [view]))
            : [];
    }

    private static MethodInfo DialogsOfView(bool modal)
    {
        var name = modal ? "GetModalDialogsOpened" : "GetNonModalDialogsOpened";
        return Reflect.FindType(
            "ServiceStudio.WebViewImplementation.DialogWindow", "ServiceStudio.WebViewImplementation")
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == 1)
            ?? throw new BridgeException($"DialogWindow.{name} is missing");
    }

    /// <summary>Which module's tab each dialog window belongs to, for status (call on the UI thread); empty when oml
    /// studio can't tell.</summary>
    private static Dictionary<object, string> TryDialogOwners()
    {
        var owners = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        try
        {
            var runtimeType =
                Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
            foreach (var tab in Reflect.Enumerate(
                Reflect.TryGet(Reflect.Static(runtimeType, "Instance"), "Aggregators")))
            {
                var name = Reflect.TryGet(Reflect.TryGet(tab, "OwnerESpace"), "Name") as string ?? "(loading)";
                foreach (var window in TabDialogs(tab, modal: true).Concat(TabDialogs(tab, modal: false)))
                {
                    owners.TryAdd(window, name);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't tell which tab each dialog belongs to: {Reflect.Unwrap(ex).Message}");
        }

        return owners;
    }

    private static void Remember(string what, List<string> modules, string note)
    {
        Answered.Enqueue(new
        {
            At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            Prompt = what,
            WhileOpening = modules,
            Note = note,
        });
        while (Answered.Count > 20 && Answered.TryDequeue(out _))
        {
        }
    }

    /// <summary>Closes the prompt as its close button does: Service Studio takes that as not now, and Manage
    /// Dependencies doesn't open.</summary>
    private static void AnswerMissingDependencies()
    {
        var closed = OnUiThread(() =>
        {
            var (title, text) = MissingDependenciesPrompt();
            var firstLine = Squash(text.Split('\n')[0]);
            // The title is the prompt's own, from the catalogue. The native message dialog also shows
            // its text, which must match; the web-view dialogs keep theirs in the page.
            var found = Windows()
                .Where(
                    w =>
                        IsDialog(w) && Reflect.TryGet(w, "IsVisible") is true
                        && Squash(WindowTitle(w)) == Squash(title))
                .Where(w => !IsMessageDialog(w)
                    || Squash(Reflect.TryGet(Reflect.TryGet(w, "DataContext"), "MessageText") as string)
                        .Contains(firstLine, StringComparison.Ordinal))
                .ToList();
            foreach (var window in found)
            {
                Reflect.Call(window, "Close");
            }

            return found.Count > 0 ? title : null;
        });
        if (closed == null)
        {
            return;
        }

        var modules = Opening.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
        Log.Info($"Answered Service Studio's \"{closed}\" prompt while opening {string.Join(", ", modules)}");
        Remember(
            closed,
            modules,
            "Closed as its close button does, so Manage Dependencies didn't open: the module has incompatible or missing dependencies to fix.");
    }

    /// <summary>Closes the visible dialogs with this exact title, as their close button does; returns how many (call
    /// off the UI thread).</summary>
    private static int CloseDialogsTitled(string title) => OnUiThread(() =>
    {
        var found = Windows()
            .Where(
                w => IsDialog(w) && Reflect.TryGet(w, "IsVisible") is true && Squash(WindowTitle(w)) == Squash(title))
            .ToList();
        foreach (var window in found)
        {
            Reflect.Call(window, "Close");
        }

        return found.Count;
    });

    private static string Squash(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
