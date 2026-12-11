using System.Collections;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private sealed record ConvertModuleApi(
        List<(object Command, string Target)> Commands,
        Type Runtime,
        PropertyInfo AutoClose,
        HashSet<string> Questions);

    private static ConvertModuleApi? convertModuleApi;

    /// <summary>
    /// The public Service Studio members convertModule uses: the Module › Convert commands (every
    /// AbstractConvertModuleCommand but Phone→Reactive), with the kind each converts to; the one-shot
    /// switch that answers the next message (Runtime.ShouldAutoCloseNextDialog); and the ids of the
    /// "publish now?" questions that follow, whose Cancel answer must be No.
    /// </summary>
    private static ConvertModuleApi ConvertModuleMembers()
    {
        if (convertModuleApi != null)
        {
            return convertModuleApi;
        }

        var assembly =
            Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter").Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Select(t => t!).ToArray();
        }

        static bool IsConversion(Type? type)
        {
            for (; type != null; type = type.BaseType)
            {
                if (type.IsGenericType
                    && type.GetGenericTypeDefinition()
                        .FullName == "ServiceStudio.Presenter.Commands.AbstractConvertModuleCommand`1")
                {
                    return true;
                }
            }

            return false;
        }

        var commands = types
            .Where(
                t =>
                    !t.IsAbstract && (t.IsPublic || t.IsNestedPublic) && t.Name != "ConvertToReactive"
                    && IsConversion(t))
            .Select(t => (Command: CommandInstance(t), Type: t))
            .Select(c => (c.Command, Target: KindName(PrivateField(c.Command, "TargetModuleKind"))))
            .ToList();
        if (commands.Count == 0)
        {
            throw new BridgeException("Service Studio's Module › Convert commands are missing");
        }

        foreach (var (command, _) in commands)
        {
            _ = CommandMethod(command.GetType(), "AppliesTo");
            _ = CommandMethod(command.GetType(), "CanExecute");
            _ = CommandMethod(command.GetType(), "Execute");
            _ =
                command.GetType().GetMethod("GetElementsNotAllowedForModuleKind")
                ?? throw new BridgeException("GetElementsNotAllowedForModuleKind is missing");
        }

        var runtimeType = Reflect.FindType("ServiceStudio.Runtime", "ServiceStudio.Framework");
        _ =
            runtimeType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
            ?? throw new BridgeException("Runtime.Instance is missing");
        var autoClose =
            runtimeType.GetProperty("ShouldAutoCloseNextDialog") is { CanRead: true, CanWrite: true } property
            ? property
            : throw new BridgeException("Runtime.ShouldAutoCloseNextDialog is missing");
        // The switch answers a message with Close if it has that button, else Yes: the confirmation
        // must offer Yes and no Close, or the conversion would be declined.
        var confirm =
            Reflect.Enumerate(Reflect.TryGet(MessageDefinitionOf(PresenterMessage("ConvertModule_Valid")), "Buttons"))
            .Select(b => Reflect.TryGet(b, "Type")?.ToString())
            .ToList();
        if (!confirm.Contains("Yes") || confirm.Contains("Close"))
        {
            throw new BridgeException(
                "Service Studio's conversion confirmation has buttons oml studio can't answer with Yes in this build");
        }

        var question = PresenterMessage("ConvertModule_Converted");
        if (Reflect.TryGet(MessageDefinitionOf(question), "CancelButton")?.ToString() != "No")
        {
            throw new BridgeException(
                "Service Studio's \"publish now?\" question after a conversion doesn't answer No when closed in this build");
        }

        var questions =
            new HashSet<string>(
                MessageIdTexts(question).Concat(MessageIdTexts(PresenterMessage("ConvertModule_Converted_WithErrors"))),
                StringComparer.Ordinal);
        return convertModuleApi = new ConvertModuleApi(commands, runtimeType, autoClose, questions);
    }

    public static object ConvertModule(string? host, string module, string to)
    {
        var target = KindArgument(to, "to", ConversionTargets);
        if (target == "Reactive")
        {
            throw new BridgeException(
                "convertModule doesn't convert to Reactive: Service Studio's Phone→Reactive conversion also changes the application's kind on the "
                + "server and publishes the module, so it's left to the user (Module › Convert › Convert to Reactive in Service Studio). Traditional→Reactive "
                + "isn't a Service Studio conversion: it's OutSystems' separate migration tool.");
        }

        var (connection, tab, name) = ResolveOpenModule(host, module);
        if (tab == null)
        {
            throw NotOpen(module, connection);
        }

        module = name;
        var eSpace =
            Reflect.Get(tab, "OwnerESpace")
            ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
        var from = KindName(Reflect.TryGet(eSpace, "ESpaceType"));
        if (from == target)
        {
            throw new BridgeException($"{module} is a {target} module already.");
        }

        string? warning = null;
        switch (EditSessionOn(eSpace, out var sessionProblem))
        {
            case true:
                throw new BridgeException(
                    $"Service Studio's MCP server has an edit session (or unmerged changes) on {module}. Converting closes the module's tab "
                    + "and reopens it converted, so merge what the session holds (omlMerge), end it (endOmlEditSession), then convert.");
            case null:
                warning =
                    $"oml studio couldn't check for an edit session on {module} ({sessionProblem}). If one was open, end it: the module's tab was replaced.";
                break;
        }

        var api = ConvertModuleMembers();
        (object Command, string Target)? chosen = null;
        var available = new List<string>();
        string? refusal = null;
        InContext(tab, $"Checking {module}'s conversions", () =>
        {
            foreach (var conversion in api.Commands)
            {
                if (RunCommand(conversion.Command, "AppliesTo", tab) is true
                    && RunCommand(conversion.Command, "CanExecute", tab) is true)
                {
                    available.Add(conversion.Target);
                    if (chosen == null && conversion.Target == target)
                    {
                        chosen = conversion;
                    }
                }
            }

            if (chosen == null)
            {
                return;
            }

            if (Reflect.TryGet(eSpace, "IsValid") is not true)
            {
                refusal =
                    $"{module} has errors, and Service Studio converts only a valid module: fix them first (getValidationMessages lists them).";
                return;
            }

            // The elements the target kind can't hold, as Service Studio reports them, with their count.
            if (Reflect.Call(
                chosen.Value.Command,
                "GetElementsNotAllowedForModuleKind",
                eSpace) is IDictionary { Count: > 0 } forbidden)
            {
                // A generic Dictionary enumerates KeyValuePairs: read it through IDictionary's keys and indexer.
                var lines = forbidden.Keys.Cast<object>()
                    .Select(
                        key =>
                            Reflect.TryCall(key, "GetReportText", forbidden[key]) as string
                            ?? $"{forbidden[key]} {key}");
                refusal =
                    $"{module} has elements a {target} module can't hold: {string.Join("; ", lines)}. Remove or move them, then convert.";
            }
        }, wait: true);
        if (chosen == null)
        {
            throw new BridgeException($"Service Studio doesn't convert this {from} module to {target}."
                + (available.Count > 0 ? $" It converts it to: {string.Join(", ", available.Distinct())}."
                    : " It offers no conversion for it."));
        }

        if (refusal != null)
        {
            throw new BridgeException(refusal);
        }

        // The command asks to confirm, then closes the tab and reopens the module converted, whose tab
        // asks whether to publish now: the switch answers the confirmation with Yes, the watch the
        // publish question with No (its Cancel answer).
        var runtime =
            Reflect.Static(api.Runtime, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");
        WatchConversion(module, connection.Host, api.Questions);
        // Service Studio reopens the converted module from a file, which runs its reference check
        // again: handle that as after openModule (cancel it, close its messages).
        WatchForMissingDependencies(module, connection.Host, Reflect.TryGet(eSpace, "Key")?.ToString());
        var unanswered = false;
        using var lease = TabChange($"Converting {module}");
        InContext(tab, $"Converting {module} to {target}", () =>
        {
            api.AutoClose.SetValue(runtime, true);
            try
            {
                RunCommand(chosen.Value.Command, "Execute", tab);
            }
            finally
            {
                // Reading it clears it: true here means no message took it.
                unanswered = api.AutoClose.GetValue(runtime) is true;
            }
        }, wait: true);
        lease.Dispose();
        if (unanswered)
        {
            throw new BridgeException(
                $"Service Studio didn't ask to confirm converting {module}, so it didn't convert it: look in Service Studio for a message.");
        }

        _ = WaitForTab(connection, module, target);
        return Scoped(connection, new
        {
            Module = module,
            From = from,
            To = target,
            Status = "converted",
            Note = "Unsaved, in a new Service Studio tab (Service Studio closed the old one). oml studio answers Service Studio's \"publish now?\" with No; "
                + "status lists it under AnsweredPrompts. Publish with omlPublish when the user asks, then refresh its consumers' references.",
            Warning = warning,
        });
    }
}
