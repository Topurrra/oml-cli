using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes.Nodes;
using L = OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Visuals;

static partial class FlowLayout
{
    static string Key(IObjectSignature o) => o.GlobalKey.ToString()!;
    internal static bool IsComment(IFlowNode n) => n is OutSystems.Model.Logic.Nodes.ICommentNode
        or OutSystems.Model.Processes.Nodes.ICommentNode;
    static bool IsStart(IFlowNode n) => n is L.IStartNode or OutSystems.Model.Processes.Nodes.IStartNode;
    internal static List<IFlowNode> Nodes(IObjectSignature owner) => owner.Children
        .OfType<IFlowNode>().Where(n => n is IActionNode or IProcessNode).Distinct().ToList();
    internal static IEnumerable<(IFlowNode target, string kind)> Edges(IFlowNode n)
    {
        // Node.Target getters can return null in this build; connectors retain the real endpoints.
        var links = n switch
        {
            IActionNode a => a.Connectors.Cast<IConnector>(),
            IProcessNode p => p.Connectors.Cast<IConnector>(),
            _ => Enumerable.Empty<IConnector>()
        };
        foreach (var link in links.OrderBy(l => l.GetType().Name == "Otherwise" ? 1 : 0)
                     // SwitchCondition is a wrapper; its Link child owns the case priority.
                     .ThenBy(l => Reflect.Get(Reflect.Get(l, "Link") ?? l, "Index") as int? ?? 0)
                     .ThenBy(l => Model.NameOf(l) ?? "", StringComparer.Ordinal)
                     .ThenBy(l => l.Target is { } t ? Model.NameOf(t) ?? "" : "", StringComparer.Ordinal)
                     .ThenBy(Key, StringComparer.Ordinal))
            if (link.Target is { } target && !IsComment(target))
                yield return (target, link.GetType().Name);
    }
}
