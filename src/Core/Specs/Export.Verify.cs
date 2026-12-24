using System.Text.Json.Nodes;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OutSystems.Model;
using OutSystems.Model.Expressions;
using OutSystems.Model.Types;

namespace OmlCli.Core.Specs;

// Verification metadata added by `oml export --verify` (oml-export-verify-1).
// All keys start with `_` so default spec consumers keep working unchanged.
static partial class Export
{
    internal const string VerifyFormat = "oml-export-verify-1";

    sealed partial class Reader
    {
        readonly JsonObject types = new();
        readonly HashSet<string> seenTypes = new(StringComparer.Ordinal);

        public void FinishVerify(JsonObject element, IObjectSignature root)
        {
            element["_format"] = VerifyFormat;
            element["_moduleName"] = own;
            element["_moduleKey"] = ((OutSystems.Model.Applications.IModule)m).Key.ToString();
            element["_key"] = KeyOf(root);
            element["_types"] = types;
        }

        static string? KeyOf(object? value) =>
            value is IObjectSignature sig ? sig.GlobalKey.ToString() : null;

        string? TypeKeyOf(ITypeSignature? type)
        {
            if (type is null) return null;
            var display = Unreadable.Try(() => "type of " + Unreadable.Where(type), () => Model.Describe(m, type), "?");
            if (type is IIdentifierType idType)
            {
                var key = KeyOf(type) ?? display;
                if (seenTypes.Add(key))
                    types[key] = new JsonObject
                    {
                        ["name"] = display,
                        ["kind"] = "identifier",
                        ["entity"] = idType.Entity is null ? null : RefName(idType.Entity),
                        ["entityKey"] = KeyOf(idType.Entity),
                    };
                return key;
            }
            if (type is IListType listType)
            {
                var key = KeyOf(type) ?? display;
                if (seenTypes.Add(key))
                {
                    var elemKey = TypeKeyOf(listType.ElementType);
                    types[key] = new JsonObject
                    {
                        ["name"] = display,
                        ["kind"] = "list",
                        ["elementType"] = listType.ElementType is null ? null : Model.Describe(m, listType.ElementType),
                        ["elementTypeKey"] = elemKey,
                    };
                }
                return key;
            }
            if (type is IRecordType recType)
            {
                var key = KeyOf(type) ?? display;
                if (seenTypes.Add(key))
                    types[key] = RecordTypeEntry(display, "record", Describe.List(recType, "Attributes"));
                return key;
            }
            var kind = Describe.Kind(type);
            if (kind is "Entity" or "StaticEntity" or "Structure" or "SystemStructure")
            {
                var key = KeyOf(type) ?? display;
                if (seenTypes.Add(key))
                    types[key] = RecordTypeEntry(display, kind is "Structure" or "SystemStructure" ? "structure" : "entity",
                        Describe.List(type, "Attributes"));
                return key;
            }
            return KeyOf(type) is { Length: > 0 } k && !IsPrimitiveType(display) ? k : display;
        }

        JsonObject RecordTypeEntry(string name, string kind, IEnumerable<object> attributes)
        {
            var fields = new JsonArray();
            var entry = new JsonObject { ["name"] = name, ["kind"] = kind, ["fields"] = fields };
            foreach (var attr in attributes)
            {
                var typeKey = TypeKeyOf(Reflect.Get(attr, "DataType") as ITypeSignature);
                var field = new JsonObject
                {
                    ["name"] = Describe.Name(attr),
                    ["_key"] = KeyOf(attr),
                    ["type"] = Describe.TypeOf(m, attr),
                    ["_typeKey"] = typeKey,
                };
                if (Reflect.Get(attr, "Length") is int len && len > 0)
                    field["length"] = len;
                if (typeKey is "Decimal" or "Currency" && Reflect.Get(attr, "Decimals") is int dec)
                    field["decimals"] = dec;
                fields.Add(field);
            }
            return entry;
        }

        static bool IsPrimitiveType(string name) => name is
            "Text" or "Integer" or "Long Integer" or "Decimal" or "Boolean" or
            "Date" or "Time" or "Date Time" or "Binary Data" or "Currency" or
            "Phone Number" or "Email" or "Object";

        void AttachVarVerify(JsonObject target, object variable)
        {
            target["_key"] = KeyOf(variable);
            target["_typeKey"] = TypeKeyOf(Reflect.Get(variable, "DataType") as ITypeSignature);
        }

        static void AttachNodeVerify(JsonObject target, object node)
        {
            target["_key"] = KeyOf(node);
            if (Reflect.Get(node, "HorizontalPosition") is int x) target["_x"] = x;
            if (Reflect.Get(node, "VerticalPosition") is int y) target["_y"] = y;
        }

        static void AttachFlowVerify(JsonObject flow, object[] nodes, Func<object, string> nodeName)
        {
            var starts = nodes.Where(n => Describe.Kind(n) == "StartNode").ToArray();
            var ends = nodes.Where(n => Describe.Kind(n) == "EndNode").ToArray();
            if (starts.Length == 1)
            {
                flow["_entryKey"] = KeyOf(starts[0]);
                if (Describe.Target(starts[0], "Sequence") is { } first)
                    flow["_entryTargetKey"] = KeyOf(first);
            }
            flow["_endKeys"] = Strings(ends.Select(KeyOf).OfType<string>().Order(StringComparer.Ordinal));

            var connectors = new JsonArray();
            foreach (var node in nodes)
            {
                var fromKey = KeyOf(node);
                var fromName = nodeName(node);
                var kind = Describe.Kind(node);
                void AddEdge(string port, object? to)
                {
                    if (to is null) return;
                    connectors.Add(new JsonObject
                    {
                        ["from"] = fromName,
                        ["fromKey"] = fromKey,
                        ["port"] = port,
                        ["to"] = nodeName(to),
                        ["toKey"] = KeyOf(to),
                    });
                }
                if (kind == "IfNode")
                {
                    AddEdge("True", Describe.Target(node, "True"));
                    AddEdge("False", Describe.Target(node, "False"));
                }
                else if (kind == "SwitchNode")
                {
                    var index = 0;
                    foreach (var item in Describe.List(node, "Conditions"))
                        AddEdge($"Case[{index++}]", Describe.CaseTarget(item));
                    AddEdge("Otherwise", Describe.Target(node, "Otherwise"));
                }
                else if (kind == "ForEachNode")
                {
                    AddEdge("Cycle", Describe.Target(node, "Cycle"));
                    AddEdge("Sequence", Describe.Target(node, "Sequence"));
                }
                else AddEdge("Sequence", Describe.Target(node, "Sequence"));
            }
            flow["_connectors"] = connectors;
        }

        void AttachCallVerify(JsonObject target, object action)
        {
            target["_refKey"] = KeyOf(action);
            JsonArray Slots(string prop)
            {
                var list = new JsonArray();
                foreach (var p in Describe.List(action, prop))
                    list.Add(new JsonObject
                    {
                        ["name"] = Describe.Name(p),
                        ["_key"] = KeyOf(p),
                        ["type"] = Describe.TypeOf(m, p),
                        ["_typeKey"] = TypeKeyOf(Reflect.Get(p, "DataType") as ITypeSignature),
                    });
                return list;
            }
            target["_targetInputs"] = Slots("InputParameters");
            target["_targetOutputs"] = Slots("OutputParameters");
        }

        void AttachArgsVerify(JsonObject target, object owner)
        {
            var items = Describe.ArgItems(owner).ToArray();
            if (items.Length == 0) return;
            var list = new JsonArray();
            foreach (var arg in items)
            {
                var param = Reflect.Get(arg, "Parameter");
                var valueObj = Reflect.Get(arg, "Value");
                list.Add(new JsonObject
                {
                    ["name"] = Describe.ArgName(arg),
                    ["_paramKey"] = KeyOf(param),
                    ["value"] = Describe.Text(valueObj),
                    ["_expr"] = ExprMeta(valueObj),
                });
            }
            target["_args"] = list;
        }

        JsonObject ExprMeta(object? value)
        {
            if (value is not IExpression expr)
                return new JsonObject
                {
                    ["text"] = value as string ?? "",
                    ["resolved"] = false,
                    ["bindings"] = new JsonArray(),
                    ["calls"] = new JsonArray(),
                    ["conversions"] = new JsonArray(),
                };
            var bindings = new JsonArray();
            var calls = new JsonArray();
            var conversions = new JsonArray();
            var root = Unreadable.Try(() => "expression root", () => expr.Root, null);
            var exprType = Unreadable.Try(() => "expression type", () => expr.Type, null);
            var result = new JsonObject
            {
                ["text"] = expr.Text ?? "",
                ["resolved"] = root is not null,
                ["astKind"] = root?.GetType().Name,
                ["type"] = exprType is null ? null : Model.Describe(m, exprType),
                ["typeKey"] = TypeKeyOf(exprType),
                ["bindings"] = bindings,
                ["calls"] = calls,
                ["conversions"] = conversions,
            };
            if (root is null) return result;

            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<IExpressionElement>();
            stack.Push(root);
            while (stack.TryPop(out var node))
            {
                if (!seen.Add(node)) continue;
                var typeName = node.GetType().Name;
                if (typeName.Contains("Conversion", StringComparison.Ordinal))
                {
                    var children = node.Children?.ToArray() ?? [];
                    var fromType = children.Length > 0 ? children[0].Type : null;
                    conversions.Add(new JsonObject
                    {
                        ["kind"] = typeName,
                        ["fromType"] = fromType is null ? null : Model.Describe(m, fromType),
                        ["fromTypeKey"] = TypeKeyOf(fromType),
                        ["toType"] = node.Type is null ? null : Model.Describe(m, node.Type),
                        ["toTypeKey"] = TypeKeyOf(node.Type),
                    });
                }
                if (typeName == "CallFunction")
                {
                    var target = Reflect.Get(node, "ReferedObject");
                    var reference = Reflect.Get(node, "Reference");
                    var targetName = target is not null ? RefName(target)
                        : (reference is not null ? Reflect.Get(reference, "Name") as string : null)
                        ?? Reflect.Get(node, "Name") as string
                        ?? "?";
                    var targetKey = KeyOf(target)
                        ?? (target is not null ? Reflect.Get(target, "GlobalKey")?.ToString() : null)
                        ?? (reference is not null ? Reflect.Get(reference, "ObjectKey")?.ToString() : null);
                    var nodeType = node.Type;
                    calls.Add(new JsonObject
                    {
                        ["name"] = targetName,
                        ["key"] = targetKey,
                        ["kind"] = target is IObjectSignature ? Describe.Kind(target) : target?.GetType().Name ?? "Function",
                        ["type"] = nodeType is null ? null : Model.Describe(m, nodeType),
                        ["typeKey"] = TypeKeyOf(nodeType),
                    });
                }
                if (node is IIdentifier identifier)
                {
                    var binding = identifier.Binding;
                    var nodeType = identifier.Type;
                    if (binding is IObjectBinding objBinding && objBinding.Object is { } obj)
                        bindings.Add(new JsonObject
                        {
                            ["name"] = RefName(obj),
                            ["kind"] = Describe.Kind(obj),
                            ["key"] = KeyOf(obj),
                            ["type"] = nodeType is null ? null : Model.Describe(m, nodeType),
                            ["typeKey"] = TypeKeyOf(nodeType),
                        });
                    else if (binding is IRuntimePropertyBinding propBinding)
                        bindings.Add(new JsonObject
                        {
                            ["name"] = propBinding.Name,
                            ["kind"] = "RuntimeProperty",
                            ["key"] = null,
                            ["type"] = nodeType is null ? null : Model.Describe(m, nodeType),
                            ["typeKey"] = TypeKeyOf(nodeType),
                        });
                    else if (binding is IUnknownObjectBinding unknownBinding)
                        bindings.Add(new JsonObject
                        {
                            ["name"] = unknownBinding.Name,
                            ["kind"] = "UnknownObject",
                            ["key"] = null,
                            ["type"] = nodeType is null ? null : Model.Describe(m, nodeType),
                            ["typeKey"] = TypeKeyOf(nodeType),
                        });
                }
                if (node.Children is { } kids)
                {
                    var list = kids.ToArray();
                    for (var i = list.Length - 1; i >= 0; i--) stack.Push(list[i]);
                }
            }
            return result;
        }
    }
}
