using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private const string ProgressModuleType = "ServiceStudio.WebViewImplementation.ProgressViewModule";

    /// <summary>A window's descendants in its logical and visual trees (call on the UI thread).</summary>
    private static List<object> Descendants(object window)
    {
        IEnumerable<object> Of(string extensions, string method, string parameter)
        {
            try
            {
                var type = Reflect.FindType(extensions, "Avalonia.Base");
                var parameterType = Reflect.FindType(parameter, "Avalonia.Base");
                return Reflect.Enumerate(type.GetMethod(method, [parameterType])?.Invoke(null, [window]));
            }
            catch (Exception ex)
            {
                Log.Info($"Couldn't walk a window's {method}: {Reflect.Unwrap(ex).Message}");
                return [];
            }
        }

        return Of("Avalonia.LogicalTree.LogicalExtensions", "GetLogicalDescendants", "Avalonia.LogicalTree.ILogical")
            .Concat(Of("Avalonia.VisualTree.VisualExtensions", "GetVisualDescendants", "Avalonia.Visual"))
            .Distinct(ReferenceEqualityComparer.Instance)
            .ToList();
    }

    /// <summary>
    /// The progress view modules a window shows. A progress window is a dialog view (DialogView)
    /// whose web-view render (ReactViewRender) hosts the ProgressViewModule as a child module, in
    /// its ChildViewModules (weak references) and Frames; a ProgressView control would hold it as
    /// its MainModule. All of them are looked through, in both trees.
    /// </summary>
    private static List<object> ProgressModules(object window) => HostedModules(window)
        .Where(o => o.GetType().FullName == ProgressModuleType)
        .ToList();

    /// <summary>Every view module a window's web views host: their main modules, child modules and frames'
    /// components.</summary>
    private static List<object> HostedModules(object window) => Descendants(window)
        .SelectMany(d => new[] { d, Reflect.TryGet(d, "MainModule") }.Concat(ChildModules(d)))
        .Where(o => o != null)
        .Select(o => o!)
        .Distinct(ReferenceEqualityComparer.Instance)
        .ToList();

    /// <summary>A web-view render's child modules and frame components (ReactViewRender keeps them in non-public
    /// properties).</summary>
    private static IEnumerable<object?> ChildModules(object render)
    {
        if (render.GetType().Name != "ReactViewRender")
        {
            yield break;
        }

        if (PrivateField(render, "<ChildViewModules>k__BackingField") is System.Collections.IDictionary children)
        {
            foreach (var reference in children.Values)
            {
                var arguments = new object?[] { null };
                if (reference?.GetType().GetMethod("TryGetTarget")?.Invoke(reference, arguments) is true)
                {
                    yield return arguments[0];
                }
            }
        }

        if (PrivateField(render, "<Frames>k__BackingField") is System.Collections.IDictionary frames)
        {
            foreach (var frame in frames.Values)
            {
                yield return frame == null ? null : Reflect.TryGet(frame, "Component")
                    ?? PrivateField(frame, "<Component>k__BackingField");
            }
        }
    }

    /// <summary>What a progress module shows: its main message, and whether Cancel is enabled.</summary>
    private static (string Message, bool CancelEnabled) ProgressState(object module)
    {
        var info = (PrivateField(module, "GetProgressInfo") as Delegate)?.DynamicInvoke();
        return (Reflect.TryGet(info, "mainMessage") as string ?? string.Empty,
            Reflect.TryGet(module, "IsCancelEnabled") is true && Reflect.TryGet(info, "isCancelEnabled") is not false);
    }

    /// <summary>The progress windows already described in the log, so each is described once.</summary>
    private static readonly ConditionalWeakTable<object, object> Described = new();

    /// <summary>A private field, by name, on the type or a base: the progress module keeps its event handlers in fields
    /// named after the events.</summary>
    private static object? PrivateField(object target, string name) =>
        PrivateFieldInfo(target.GetType(), name)?.GetValue(target);

    private static FieldInfo? PrivateFieldInfo(Type? type, string name)
    {
        for (; type != null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance) is { } field)
            {
                return field;
            }
        }

        return null;
    }
}
