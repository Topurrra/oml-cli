using System.Reflection;

namespace ServiceStudioBridge;

/// <summary>
/// Closing a dialog that blocks a tab, as its close button does. A Service Studio message closed
/// that way gives the message's own Cancel answer (MessageDefinition.CancelButton), so oml studio
/// reads that answer from Service Studio's catalogue first and closes only messages where it commits
/// nothing: information (only OK, Close, Help or Submit Feedback buttons), or a question whose Cancel
/// answer is Cancel or Close. Every other window is left for the user.
/// </summary>
internal static partial class Studio
{
    private sealed record DialogCandidate(object Window, string Title, string? Module, Message? Message, string? Left);

    private sealed record CloseVerdict(string? Answer, string Type, string? Left);

    private static Dictionary<string, object>? messageCatalogue;
    private static Dictionary<string, object>? messageCatalogueById;

    /// <summary>The MessageDefinition fields closeDialog reads, and the message catalogues, for status to check without
    /// a dialog.</summary>
    private static void CloseDialogMembers()
    {
        DialogMembers();
        var definition = Reflect.FindType("OutSystems.RuntimeCommon.MessageDefinition", "OutSystems.RuntimeCommon");
        _ =
            (
                definition.GetField("Buttons"),
                definition.GetField("CancelButton"),
                definition.GetField("Type")) is ({ }, { }, { })
            ? 0 : throw new BridgeException("MessageDefinition.Buttons, CancelButton or Type is missing");
        _ = MessageCatalogue();
    }

    /// <summary>
    /// Every entry of the message catalogues loaded in Service Studio (the MessageId subclasses of its
    /// assemblies: PresenterMessageId, ServerCommunicationsMessageId, …), by catalogue key.
    /// </summary>
    private static Dictionary<string, object> MessageCatalogue()
    {
        if (messageCatalogue != null)
        {
            return messageCatalogue;
        }

        var messageId = MessageIdType();
        var entries = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic
                     && (a.GetName().Name ?? string.Empty) is var name
                     && (name.StartsWith("ServiceStudio", StringComparison.Ordinal)
                         || name.StartsWith("OutSystems", StringComparison.Ordinal))))
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).Select(t => t!).ToArray();
            }

            foreach (var catalogue in types.Where(t => t.IsClass && messageId.IsAssignableFrom(t)))
            {
                foreach (var field in catalogue.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Where(f => messageId.IsAssignableFrom(f.FieldType)))
                {
                    try
                    {
                        if (field.GetValue(null) is { } id
                            && Reflect.TryGet(id, "IdInResourceBaseName") is string { Length: > 0 } key)
                        {
                            entries.TryAdd(key, id);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Info($"Couldn't read message {catalogue.Name}.{field.Name}: {Reflect.Unwrap(ex).Message}");
                    }
                }
            }
        }

        return entries.Count > 0 ? messageCatalogue =
            entries : throw new BridgeException("Service Studio's message catalogues gave no entries");
    }

    /// <summary>
    /// The catalogue definition of a shown message, by the id it carries (as MessageIdTexts reads
    /// them): the entry with that key, or else the entry whose definition has that id, which the first
    /// such lookup indexes. Null when no catalogue has it.
    /// </summary>
    private static object? MessageDefinitionById(string id)
    {
        var catalogue = MessageCatalogue();
        if (catalogue.TryGetValue(id, out var entry))
        {
            return MessageDefinitionOf(entry);
        }

        if (messageCatalogueById == null)
        {
            var byId = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var other in catalogue.Values)
            {
                try
                {
                    if (Reflect.TryGet(MessageDefinitionOf(other), "Id") is string { Length: > 0 } otherId)
                    {
                        byId.TryAdd(otherId, other);
                    }
                }
                catch (Exception) { } // An entry Service Studio can't build is one no dialog shows.
            }

            messageCatalogueById = byId;
        }

        return messageCatalogueById.TryGetValue(id, out var found) ? MessageDefinitionOf(found) : null;
    }

    /// <summary>What closing a message answers, from its definition, and whether that commits nothing.</summary>
    private static CloseVerdict Verdict(object definition)
    {
        var type = definition.GetType();
        var buttons = Reflect.Enumerate(type.GetField("Buttons")?.GetValue(definition))
            .Select(
                b =>
                    (
                        Type: Reflect.TryGet(b, "Type")?.ToString() ?? "None",
                        Caption: (Reflect.TryGet(b, "Caption") as string)?.Replace("_", string.Empty)))
            .ToList();
        var cancel = type.GetField("CancelButton")?.GetValue(definition)?.ToString() ?? "None";
        var kind = type.GetField("Type")?.GetValue(definition)?.ToString() ?? "Unknown";
        string Caption(string button) =>
            buttons.FirstOrDefault(b => b.Type == button).Caption is { Length: > 0 } caption ? caption : button;
        string[] information = ["Ok", "Close", "Help", "SubmitFeedback"];
        if (buttons.All(b => information.Contains(b.Type)))
        {
            return new CloseVerdict(
                cancel == "None" ? "its close button (information only)" : $"{Caption(cancel)} (information only)",
                kind,
                null);
        }

        return cancel is "Cancel" or "Close"
            ? new CloseVerdict(Caption(cancel), kind, null)
            : new CloseVerdict(null, kind,
                $"a question ({string.Join(", ", buttons.Select(b => b.Caption ?? b.Type))}) whose close button answers {(cancel == "None" ? "nothing defined" : Caption(cancel))}, "
                + "which may go ahead with something: ask the user to answer it");
    }

    /// <summary>
    /// Closes the dialogs that match, as their close button does: the modal dialogs of module's tab,
    /// the visible dialogs titled title, or those of that tab with that title. It closes
    /// Service Studio messages whose close answer commits nothing, records each under AnsweredPrompts,
    /// and lists every other match with why it was left; it fails when none closed.
    /// </summary>
    public static object CloseDialog(string? host, string? module, string? title)
    {
        if (string.IsNullOrWhiteSpace(module) && string.IsNullOrWhiteSpace(title))
        {
            throw new BridgeException(
                "Name the module whose tab has the dialog, or the dialog's title, as status lists them (Tabs, Windows).");
        }

        Connection? connection = null;
        object? tab = null;
        if (!string.IsNullOrWhiteSpace(module))
        {
            (connection, tab, var name) = ResolveOpenModule(host, module);
            if (tab == null)
            {
                throw NotOpen(module, connection);
            }

            module = name;
        }

        var candidates = OnUiThread(() =>
        {
            var owners = TryDialogOwners();
            // A tab's modal dialogs are the ones that block it, and the ones status lists under Tabs.
            var windows = tab != null ? TabDialogs(tab, modal: true) : Windows().Where(IsDialog);
            return windows
                .Where(w => Reflect.TryGet(w, "IsVisible") is true)
                .Select(w => (Window: w, Title: WindowTitle(w)))
                .Where(
                    w =>
                        string.IsNullOrWhiteSpace(title)
                        || string.Equals(Squash(w.Title), Squash(title), StringComparison.OrdinalIgnoreCase))
                .Select(w =>
                {
                    var owner = tab != null ? module : owners.GetValueOrDefault(w.Window);
                    if (IsMessageDialog(w.Window))
                    {
                        return new DialogCandidate(w.Window, w.Title, owner, null,
                            "Service Studio's native message window, whose close answer oml studio can't read: ask the user to answer it");
                    }

                    if (ProgressModules(w.Window).Count > 0)
                    {
                        return new DialogCandidate(w.Window, w.Title, owner, null,
                            "a progress window: an operation is running; wait for it, or ask the user to cancel it");
                    }

                    return MessageOf(w.Window) is { } message
                        ? new DialogCandidate(w.Window, w.Title, owner, message, null)
                        : new DialogCandidate(w.Window, w.Title, owner, null,
                            "not one of Service Studio's messages (a window such as Manage Dependencies): ask the user to close it");
                })
                .ToList();
        });

        if (candidates.Count == 0)
        {
            var where = tab != null ? $"in {module}'s tab" : "in Service Studio";
            throw new BridgeException(
                $"No dialog {(string.IsNullOrWhiteSpace(title) ? string.Empty : $"titled \"{title}\" ")}is open {where}: status lists the open ones (Tabs, Windows). "
                + "A tab busy with no dialog listed is one Service Studio holds a prompt for until it's in front: openModule on its module brings it forward.");
        }

        // The definitions come from Service Studio's catalogues, off the UI thread: the first lookup reads them all.
        var verdicts = candidates.Select(c =>
        {
            if (c.Left != null || c.Message == null)
            {
                return new CloseVerdict(null, "Unknown", c.Left);
            }

            if (string.IsNullOrEmpty(c.Message.Id) || MessageDefinitionById(c.Message.Id) is not { } definition)
            {
                return new CloseVerdict(null, c.Message.Type,
                    $"a message ({c.Message.Id ?? "no id"}) none of Service Studio's catalogues has, so oml studio can't tell what closing it answers: ask the user to answer it");
            }

            return Verdict(definition);
        }).ToList();

        var closed = OnUiThread(() => candidates.Select((c, i) =>
        {
            if (verdicts[i].Answer == null || Reflect.TryGet(c.Window, "IsVisible") is not true)
            {
                return false;
            }

            Reflect.Call(c.Window, "Close");
            return true;
        }).ToList());

        var results = candidates.Select((c, i) =>
        {
            var text = c.Message?.Text;
            var left =
                closed[i] ? null : verdicts[i].Left ?? (verdicts[i].Answer != null ? "it had closed already" : null);
            if (closed[i])
            {
                Log.Info(
                    $"closeDialog closed \"{c.Title}\" ({c.Message?.Id}, {verdicts[i].Type}) in {c.Module ?? "no tab"}'s tab, answering {verdicts[i].Answer}: {c.Message?.Text}");
                Remember(c.Title, c.Module != null ? [c.Module] : [],
                    $"Closed by closeDialog as its close button does, answering {verdicts[i].Answer}. {verdicts[i].Type}: {text}");
            }

            return (object)new
            {
                c.Title,
                Module = c.Module,
                MessageId = c.Message?.Id,
                Type = c.Message != null ? verdicts[i].Type : null,
                Text = text,
                Status = closed[i] ? "closed" : "left",
                Answer = closed[i] ? verdicts[i].Answer : null,
                Reason = left,
            };
        }).ToList();

        if (!closed.Any(c => c))
        {
            throw new BridgeException(
                "No dialog closed: " + string.Join(
                    "; ",
                    candidates.Select((c, i) => $"\"{c.Title}\" is {verdicts[i].Left ?? "already closed"}")) + ".");
        }

        var result = new
        {
            Dialogs = results,
            Note = "Another message can follow the one closed: call status again before retrying what the dialog stopped.",
        };
        return connection != null ? Scoped(connection, result) : result;
    }
}
