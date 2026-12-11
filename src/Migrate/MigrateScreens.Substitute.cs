using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // A query of the Preparation data action read on the screen: <Q>.List is the output <Q>List, whose records are
        // the entity itself (List.Current.<Entity>.X is List.Current.X); <Q>.Count is <Q>Count.
        bool PrepQuery(string text, string q, int after, out string replacement, out int end)
        {
            replacement = ""; end = after;
            var m = Regex.Match(text[after..], @"^\s*\.\s*(List|Count)(?!\w)");
            if (!m.Success || prepReads.GetValueOrDefault(q) is not { Kind: "query" } read) return false;
            if (m.Groups[1].Value.Equals("Count", StringComparison.OrdinalIgnoreCase))
            {
                replacement = $"{prepName}.{q}Count";
                end = after + m.Length;
                return true;
            }
            replacement = $"{prepName}.{q}List"; end = after + m.Length;
            var cur = Regex.Match(text[end..], @"^\s*\.\s*Current\s*\.\s*(\w+)(?!\w)");
            if (cur.Success && cur.Groups[1].Value.Equals(Leaf(read.Record), StringComparison.OrdinalIgnoreCase))
            {
                replacement += ".Current";
                end += cur.Length;
            }
            return true;
        }

        // One identifier that starts a path (not a member): the rewrite, and where the scan resumes.
        bool Substitute(string text, string id, int after, string at, out string replacement, out int end)
        {
            replacement = ""; end = after;
            if (InData) return SubstituteInData(text, id, after, at, out replacement);
            if (!serverSide
                && cx.ServerFunctions?.FirstOrDefault(f => f.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } fn
                && Regex.IsMatch(text[after..], @"^\s*\("))
            { usedFunctions.Add(fn); return false; }   // the browser calls the client copy of the same name
            if (prepReads.TryGetValue(id, out var pr))
            {
                if (pr.Kind == "query") return PrepQuery(text, id, after, out replacement, out end);
                var cm = Regex.Match(text[after..], @"^\s*\.\s*(\w+)");
                if (cm.Success)
                {
                    replacement = $"{prepName}.{id}_{cm.Groups[1].Value}";
                    end = after + cm.Length;
                    return true;
                }
                return false;
            }
            if (!serverSide && id.Equals("Site", StringComparison.OrdinalIgnoreCase) && after < text.Length
                && text[after] == '.' && cx.SiteProperties is { Count: > 0 } sites)
                return SubstituteSite(text, after, at, sites, out replacement);
            if (!serverSide && cx.Roles is { Count: > 0 } roles
                && Regex.Match(id, @"^Check(\w+)Role$") is { Success: true } rm
                && roles.FirstOrDefault(
                    r => r.Equals(rm.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) is { } role)
                return SubstituteRole(text, id, after, at, role, out replacement, out end);
            // Traditional-only built-ins: GetExceptionURL() and GetPersonalAreaName() have no Reactive counterpart and
            // become "" with a Todo. GetUser(GetUserId()).User.X calls an entity action, which runs on the server only:
            // it becomes ServerValues.UserX.
            if (Regex.IsMatch(
                id,
                "^(GetExceptionURL|GetPersonalAreaName)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    && Regex.Match(text[after..], @"^\s*\(\s*\)") is { Success: true } none)
            {
                Todo(
                    $"{at} calls {id}(), which Reactive does not have ({(id.StartsWith("GetE", StringComparison.OrdinalIgnoreCase) ? "the address that raised the exception is not known" : "there are no personal areas")}); it is \"\" now, so check what the logic does with it");
                replacement = "\"\""; end = after + none.Length; return true;
            }
            // A server function of a Traditional UI library (RichWidgets Date_PrettyFormat) that the map replaces:
            // Reactive cannot reference the library.
            if ((UiLibraryMap.Action("RichWidgets." + id)
                ?? UiLibraryMap.Action("OutSystemsUIWeb." + id)) is { Replace: { } template } lib
                && Regex.Match(text[after..], @"^\s*\(") is { Success: true } open
                    && OneArgument(text, after + open.Length) is { } close)
            {
                var arg = Rw(text[(after + open.Length)..close].Trim(), at);
                replacement = template.Replace("{0}", arg); end = close + 1;
                Todo(
                    $"{at} calls {lib.Traditional}, which Reactive cannot reference; it is {replacement} now, without the library's wording: write a function of your own for that, or use FormatDateTime");
                return true;
            }
            if (!serverSide && id.Equals("GetUser", StringComparison.OrdinalIgnoreCase)
                && Regex.Match(
                    text[after..],
                    @"^\s*\(\s*GetUserId\s*\(\s*\)\s*\)\s*\.\s*User\s*\.\s*(Name|Username|Email|MobilePhone|External_Id|Is_Active)(?!\w)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } user)
            {
                var attr = user.Groups[1].Value;
                ServerRead(
                    "User" + attr,
                    $"GetUser(GetUserId()).User.{attr}",
                    attr.Equals("Is_Active", StringComparison.OrdinalIgnoreCase) ? "Boolean" : "Text",
                    at);
                replacement = $"{ServerValuesName}.User{attr}"; end = after + user.Length; return true;
            }
            if (id.Equals("Session", StringComparison.OrdinalIgnoreCase) && after < text.Length && text[after] == '.')
                return SubstituteSession(text, after, at, out replacement);
            if (forms.TryGetValue(id, out var local)
                && text.AsSpan(after).StartsWith(".Record", StringComparison.OrdinalIgnoreCase)
                && (after + 7 >= text.Length || !(char.IsLetterOrDigit(text[after + 7]) || text[after + 7] == '_')))
            { replacement = local; end = after + 7; return true; }
            if (paging.TryGetValue(id, out var pg)
                && text.AsSpan(after).StartsWith(".LineCount", StringComparison.OrdinalIgnoreCase)
                && (after + 10 >= text.Length || !(char.IsLetterOrDigit(text[after + 10]) || text[after + 10] == '_')))
            { replacement = pg.Max; end = after + 10; return true; }
            if (tables.TryGetValue(id, out var source))
                return SubstituteTable(text, source, after, out replacement, out end);
            return false;
        }

        // In the Preparation data action: what the logic writes is the output that stands for it; the browser's names
        // are refused.
        bool SubstituteInData(string text, string id, int after, string at, out string replacement)
        {
            replacement = "";
            if (daRenames!.TryGetValue(id, out var renamed)) { replacement = renamed; return true; }
            if (id.Equals("Session", StringComparison.OrdinalIgnoreCase) && after < text.Length && text[after] == '.')
                daProblem ??= $"{at} reads a session variable, which a data action cannot";
            else if (forms.ContainsKey(id) || tables.ContainsKey(id) || widgetByName.ContainsKey(id))
                daProblem ??= $"{at} reads the widget {id}, which a data action cannot";
            return false;
        }

        bool SubstituteSite(
            string text, int after, string at, IReadOnlyDictionary<string, string> sites, out string replacement)
        {
            replacement = "";
            var m = Regex.Match(text[(after + 1)..], @"^[A-Za-z_]\w*");
            if (!m.Success
                || sites.Keys.FirstOrDefault(
                    k => k.Equals(m.Value, StringComparison.OrdinalIgnoreCase)) is not { } prop) return false;
            if (SecretName.IsMatch(prop))
            {
                Todo(
                    $"{at} reads the site property Site.{prop}, which only the server can read, and its name says it is secret, so it is not sent to the browser; read it in a server action and return only what the screen needs");
                return false;
            }
            ServerRead(prop, "Site." + prop, sites[prop], at);
            replacement = ServerValuesName; return true;   // ".X" follows as it is
        }

        bool SubstituteRole(
            string text, string id, int after, string at, string role, out string replacement, out int end)
        {
            replacement = ""; end = after;
            var call = Regex.Match(text[after..], @"^\s*\(\s*(?:GetUserId\s*\(\s*\)\s*)?\)");
            if (!call.Success)
            {
                Todo(
                    $"{at} calls {id} for a user that may not be the current one, which only the server can check; check it in a server action");
                return false;
            }
            ServerRead($"Has{role}Role", $"Check{role}Role()", "Boolean", at);
            replacement = $"{ServerValuesName}.Has{role}Role"; end = after + call.Length; return true;
        }

        bool SubstituteSession(string text, int after, string at, out string replacement)
        {
            replacement = "";
            var m = Regex.Match(text[(after + 1)..], @"^[A-Za-z_]\w*");
            if (!m.Success) return false;
            var variable = m.Value;
            if (!session.Contains(variable, StringComparer.OrdinalIgnoreCase)) session.Add(variable);
            if (cx.ClientVariables.Any(v => v.Equals(variable, StringComparison.OrdinalIgnoreCase)))
            {
                replacement = "Client";
                return true;
            }
            if (cx.StoreVariables?.Keys.FirstOrDefault(
                v => v.Equals(variable, StringComparison.OrdinalIgnoreCase)) is { } stored)
            { storeUsed.Add(stored); replacement = SessionValues; return true; }
            Todo(
                $"{at} uses the session variable Session.{variable}, which is not one of the client variables, so it is left as it is; keep it on the server (read it in a data action or server action) or add it to the client variables");
            return false;
        }

        bool SubstituteTable(string text, string source, int after, out string replacement, out int end)
        {
            replacement = ""; end = after;
            // A table on a query of the Preparation data action: <Table>.List is that query's list output.
            if (Regex.Match(source, @"^(\w+)\.List$") is { Success: true } tq
                && prepReads.GetValueOrDefault(tq.Groups[1].Value) is { Kind: "query" }
                && text.AsSpan(after).StartsWith(".List", StringComparison.OrdinalIgnoreCase))
                return PrepQuery(text, tq.Groups[1].Value, after, out replacement, out end);
            if (text.AsSpan(after).StartsWith(".List", StringComparison.OrdinalIgnoreCase)
                && (after + 5 >= text.Length || !(char.IsLetterOrDigit(text[after + 5]) || text[after + 5] == '_')))
            { replacement = source; end = after + 5; return true; }
            if (text.AsSpan(after).StartsWith(".LineCount", StringComparison.OrdinalIgnoreCase)
                && (after + 10 >= text.Length || !(char.IsLetterOrDigit(text[after + 10]) || text[after + 10] == '_')))
            { replacement = source + ".Length"; end = after + 10; return true; }
            return false;
        }
    }
}
