using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Core.Inspection;

static partial class ModelCoverage
{
    // A name oml uses as a string (Reflect.Call, CallGeneric, Reflect.Property), with the static type of the object it
    // is used on when the IL shows it (the value loaded just before the string), and the keys of the calling code.
    sealed record NameUse(Type? receiver, string keys, bool writesProperty);

    // oml's own code: every Model API member that the apply path calls, with the spec keys of the calling code; and
    // the names it uses as strings.
    static (Dictionary<MemberInfo, HashSet<string>> calls, Dictionary<string, List<NameUse>> names) OmlCalls()
    {
        var core = typeof(ModelCoverage).Assembly;
        var calls = new Dictionary<MemberInfo, HashSet<string>>();
        var names = new Dictionary<string, List<NameUse>>(StringComparer.Ordinal);
        var start = core.GetTypes().Where(t => Outer(t).Name == "Apply").SelectMany(MethodsOf).ToList();
        var files = SourceFiles(core);
        var seen = new HashSet<MethodBase>();
        var pending = new Stack<MethodBase>(start);
        while (pending.TryPop(out var method))
        {
            if (!seen.Add(method)) continue;
            var owner =
                method.Module.Assembly == core && files.TryGetValue(method.MetadataToken, out var file) ? file
                : Outer(method.DeclaringType!).Name;
            var keys = FileKeys.FirstOrDefault(c => c.file == owner).keys ?? $"apply ({owner}.cs)";
            var used = new List<(string name, Type? receiver)>();
            var setsProperty = false;
            var code = Instructions(method).ToList();
            for (var i = 0; i < code.Count; i++)
            {
                var (op, operand) = code[i];
                if (op.OperandType == OperandType.InlineString)
                {
                    try
                    {
                        var s = method.Module.ResolveString((int)operand);
                        if (s.Length is > 2 and < 60 && s.All(char.IsLetterOrDigit) && char.IsUpper(s[0]))
                            used.Add((s, i > 0 ? Receiver(method, code[i - 1]) : null));
                    }
                    catch (Exception) { } // a string token that does not resolve: not a name oml uses
                    continue;
                }
                if (op.OperandType != OperandType.InlineMethod) continue;
                var target = ResolveMethod(method, (int)operand);
                if (target is null) continue;
                if (target is MethodInfo { IsGenericMethod: true } g && !g.IsGenericMethodDefinition)
                    target = g.GetGenericMethodDefinition();
                var declaring = target.DeclaringType;
                if (declaring is null) continue;
                if (declaring == typeof(PropertyInfo) && target.Name == "SetValue") setsProperty = true;
                if (declaring.Assembly == core)
                {
                    // A helper that writes a property it is given by name (Content.Set(element, "Folder", value)).
                    if (WritesProperty(target)) setsProperty = true;
                    if (declaring.IsGenericType && !declaring.IsGenericTypeDefinition) continue; // reached through the definition
                    pending.Push(target);
                    continue;
                }
                if (!IsApi(declaring)) continue;
                MemberInfo member = target;
                if (target.IsSpecialName && target.Name.Length > 4 && target.Name[3] == '_')
                    member = (MemberInfo?)declaring.GetProperty(target.Name[4..], Declared) ?? target;
                (calls.TryGetValue(member, out var users) ? users : calls[member] = new()).Add(keys);
            }
            // A name built from two strings of the same method ("Create" + "OnSessionStart") counts too, on the
            // prefix's receiver.
            foreach (var prefix in used.Where(u => u.name is "Create" or "Set" or "Add").ToList())
                used.AddRange(
                    used.Where(u => !u.name.StartsWith(prefix.name, StringComparison.Ordinal))
                        .Select(u => (prefix.name + u.name, prefix.receiver)).ToList());
            foreach (var (name, receiver) in used)
                (names.TryGetValue(name, out var list) ? list : names[name] = new())
                    .Add(new(receiver, keys, setsProperty));
        }
        return (calls, names);
    }

    static readonly Dictionary<MethodBase, bool> writers = new();
    // Whether a method of oml calls PropertyInfo.SetValue itself.
    static bool WritesProperty(MethodBase method)
    {
        if (writers.TryGetValue(method, out var known)) return known;
        var writes = false;
        foreach (var (op, operand) in Instructions(method))
            if (op.OperandType == OperandType.InlineMethod
                && ResolveMethod(method, (int)operand) is { Name: "SetValue" } m
                && m.DeclaringType == typeof(PropertyInfo))
            { writes = true; break; }
        return writers[method] = writes;
    }

    static bool IsApi(Type t) =>
        t.Namespace?.StartsWith("OutSystems.Model", StringComparison.Ordinal) == true
        || t.Namespace?.StartsWith("ServiceStudio.Plugin", StringComparison.Ordinal) == true;

    static MethodBase? ResolveMethod(MethodBase method, int token)
    {
        try
        {
            return method.Module.ResolveMethod(
                token,
                method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null,
                method.IsGenericMethod ? method.GetGenericArguments() : null);
        }
        catch (Exception) { return null; } // a token into a module or type that does not load: the call is unknown
    }

    // The static type of the value an instruction loads, when it is a Model API interface.
    static Type? Receiver(MethodBase method, (OpCode op, long operand) load)
    {
        Type? type = null;
        try
        {
            var name = load.op.Name ?? "";
            int? arg = name switch
            {
                "ldarg.0" => 0,
                "ldarg.1" => 1,
                "ldarg.2" => 2,
                "ldarg.3" => 3,
                "ldarg.s" or "ldarg" => (int)load.operand,
                _ => null
            };
            int? local = name switch
            {
                "ldloc.0" => 0,
                "ldloc.1" => 1,
                "ldloc.2" => 2,
                "ldloc.3" => 3,
                "ldloc.s" or "ldloc" => (int)load.operand,
                _ => null
            };
            if (arg is { } a)
            {
                var ps = method.GetParameters();
                type =
                    method.IsStatic ? ps.ElementAtOrDefault(a)?.ParameterType : a == 0 ? method.DeclaringType
                    : ps.ElementAtOrDefault(a - 1)?.ParameterType;
            }
            else if (local is { } l) type = method.GetMethodBody()?.LocalVariables.ElementAtOrDefault(l)?.LocalType;
            else if (name is "ldfld" or "ldsfld") type = method.Module.ResolveField((int)load.operand)?.FieldType;
            else if (name is "call" or "callvirt")
                type = (ResolveMethod(method, (int)load.operand) as MethodInfo)?.ReturnType;
            else if (name is "castclass" or "isinst" or "unbox.any")
                type = method.Module.ResolveType((int)load.operand);
        }
        catch (Exception) { return null; } // an unresolvable token: no static receiver type
        return type is not null && type.IsInterface && IsApi(type) ? type : null;
    }

    // Whether a name used on `receiver` can mean the member of `t`: the same type, a base or a derived one.
    // A method name used on an object of unknown type counts for every type that has it; a property name needs the
    // type. A property name used on an object of unknown type counts for elements (a path reaches them), not for other
    // types.
    static bool Means(NameUse use, Type t, bool property, bool element) =>
        use.receiver is { } r ? r.IsAssignableFrom(t) || t.IsAssignableFrom(r) : !property || element;

    static Type Outer(Type t) { while (t.DeclaringType is not null) t = t.DeclaringType; return t; }

    static IEnumerable<MethodBase> MethodsOf(Type t) =>
        t.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                | BindingFlags.DeclaredOnly).Cast<MethodBase>()
            .Concat(
                t.GetConstructors(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                        | BindingFlags.DeclaredOnly));

    static readonly Dictionary<short, OpCode> OpCodesByValue =
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    // The instructions of a method body with their operand (a token, a local or argument index, or 0).
    static IEnumerable<(OpCode op, long operand)> Instructions(MethodBase method)
    {
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); } catch (Exception) { yield break; } // a body that cannot be read counts as no instructions
        if (il is null) yield break;
        for (var i = 0; i < il.Length;)
        {
            short value = il[i++];
            if (value == 0xFE && i < il.Length) value = (short)(0xFE00 | il[i++]);
            if (!OpCodesByValue.TryGetValue(value, out var op)) yield break;
            long operand = 0;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineVar: operand = il[i]; i += 1; break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI: i += 1; break;
                case OperandType.InlineVar: operand = BitConverter.ToUInt16(il, i); i += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: var n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break;
                default: operand = BitConverter.ToInt32(il, i); i += 4; break;
            }
            yield return (op, operand);
        }
    }

    static string Markdown(JsonObject report)
    {
        var b = new StringBuilder();
        b.AppendLine("# Model API coverage");
        b.AppendLine();
        b.AppendLine(
            CultureInfo.InvariantCulture,
            $"Service Studio {report["build"]}. Generated by `oml model-coverage --out tests/model-api`; do not edit by hand. The full list is coverage.json.");
        b.AppendLine();
        b.AppendLine(
            "Every public Model API interface reachable from `IESpace`, and each of its members. A member that changes the model is");
        b.AppendLine(
            "**covered** when a spec key changes it, **rule** when only a production rule (skill/rules.md) stands in the way, and");
        b.AppendLine(
            "**not covered** otherwise. Getter-only properties and query methods are **read-only**. **Out of scope** members change");
        b.AppendLine(
            "the model but are not a change a spec should make (history stamps, session and file operations, reference refresh).");
        b.AppendLine(
            "*With rule* counts covered members that a production rule refuses or holds for the user's yes on elements that existed before");
        b.AppendLine(
            "the spec (entity and attribute deletes, attribute renames and types, other deletes, data risks). *Covered %* is covered / (changes - out of scope).");
        b.AppendLine();
        b.AppendLine(
            "How a member counts as covered: oml's apply code calls it (read from oml's own IL, starting at `Apply`; *by name* means");
        b.AppendLine(
            "through `Reflect.Call` or a property written by name), or the generic `set` of `edits` and of widget and node");
        b.AppendLine(
            "properties reaches it (a writable property of a type `set` converts, or a `Set*(string)` / `Set*(bool)` method, on any");
        b.AppendLine(
            "element an element path reaches). A covered member is reachable from a spec; it is not a promise that every value works.");
        b.AppendLine();
        b.AppendLine(
            "| Area | Types | Members | Read-only | Changes | Out of scope | Covered | With rule | Rule | Not covered | Covered % |");
        b.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        void Row(string name, JsonNode c) =>
            b.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {name} | {c["types"]} | {c["members"]} | {c["read-only"]} | {c["changes"]} | {c["out-of-scope"]} | {c["covered"]} | {c["coveredWithRule"]} | {c["rule"]} | {c["not-covered"]} | {c["coveredPercent"]} |");
        foreach (var (area, c) in report["areas"]!.AsObject()) Row(area, c!);
        Row("**total**", report["total"]!);
        b.AppendLine();
        var types = report["types"]!.AsArray().Select(t => t!.AsObject()).ToList();
        var gaps =
            types.SelectMany(
                t =>
                    t["members"]!.AsArray()
                        .Select(
                            m =>
                                (
                                    type: t["type"]!.GetValue<string>(),
                                    area: t["area"]!.GetValue<string>(),
                                    m: m!.AsObject())))
            .Where(x => x.m["status"]!.GetValue<string>() is "not-covered" or "out-of-scope").ToList();
        b.AppendLine("## Why members are not covered");
        b.AppendLine();
        b.AppendLine("| Status | Reason | Members |");
        b.AppendLine("|---|---|---:|");
        foreach (var g in gaps.GroupBy(
            x => (status: x.m["status"]!.GetValue<string>(), reason: x.m["reason"]!.GetValue<string>()))
                     .OrderBy(g => g.Key.status, StringComparer.Ordinal).ThenByDescending(g => g.Count())
                         .ThenBy(g => g.Key.reason, StringComparer.Ordinal))
            b.AppendLine(CultureInfo.InvariantCulture, $"| {g.Key.status} | {g.Key.reason} | {g.Count()} |");
        gaps = gaps.Where(x => x.m["status"]!.GetValue<string>() == "not-covered").ToList();
        b.AppendLine();
        b.AppendLine("## Forbidden by a production rule");
        b.AppendLine();
        b.AppendLine("| Rule | Not covered at all | Covered on new elements only |");
        b.AppendLine("|---|---:|---:|");
        var ruled = types.SelectMany(t => t["members"]!.AsArray().Select(m => m!.AsObject()))
            .Select(
                m =>
                    (
                        text: (m["rule"] ?? m["existingRule"])?.GetValue<string>(),
                        covered: m["existingRule"] is not null)).Where(x => x.text is not null).ToList();
        foreach (var g in ruled.GroupBy(x => x.text!).OrderBy(g => g.Key, StringComparer.Ordinal))
            b.AppendLine(
                CultureInfo.InvariantCulture, $"| {g.Key} | {g.Count(x => !x.covered)} | {g.Count(x => x.covered)} |");
        b.AppendLine();
        b.AppendLine("## Types with the most members not covered");
        b.AppendLine();
        b.AppendLine("| Type | Area | Not covered | Examples |");
        b.AppendLine("|---|---|---:|---|");
        foreach (var g in gaps.GroupBy(x => (x.type, x.area)).OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.type, StringComparer.Ordinal))
            b.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {g.Key.type} | {g.Key.area} | {g.Count()} | {string.Join(", ", g.Select(x => x.m["member"]!.GetValue<string>()).Distinct())} |");
        b.AppendLine();
        return b.ToString();
    }
}
