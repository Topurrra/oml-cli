using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class ShellRewriter
{
    static readonly HashSet<string> SupportedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        // Git & VCS
        "git", "yadm", "gh", "glab",
        // System / inspection
        "ls", "dir", "tree", "find", "fd", "grep", "rg", "ripgrep", "ag",
        "cat", "head", "tail", "diff", "wc", "du", "df", "ps", "env", "printenv", "curl", "wget",
        // Build & test
        "dotnet", "cargo", "go", "pytest", "ruff", "mypy", "flake8", "pylint",
        "pip", "pip3", "uv", "poetry", "make", "cmake", "ctest", "gradle", "gradlew", "mvn", "swift", "xcodebuild",
        // JS / TS
        "npm", "pnpm", "yarn", "bun", "npx", "playwright", "jest", "vitest", "mocha",
        "tsc", "eslint", "biome", "oxlint", "prettier", "next", "ng", "prisma",
        // Cloud & infra
        "docker", "podman", "kubectl", "oc", "helm", "psql", "sqlcmd", "terraform", "tofu", "aws", "gcloud", "az",
    };

    static readonly HashSet<string> SkippedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "oml", "sudo", "ssh", "scp", "rsync", "vim", "vi", "nano", "emacs", "less", "more",
        "top", "htop", "man", "watch", "cd", "export", "set", "unset", "alias", "source",
        "for", "while", "until", "if", "case", "function", "echo", "printf", "true", "false"
    };

    static readonly Regex EnvAssignment = new(
        @"^[A-Za-z_][A-Za-z0-9_]*=\S*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex BigDocRead = new(
        @"^\s*(?:cat|type|get-content|gc)\s+.*reference[\\/](commands|spec)\.md\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex LineLimit = new(
        @"(\|\s*(?:head|tail|select-object|select|findstr|grep|rg)\b|-head\b|-tail\b|-totalcount\b|-n\s*\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed record RewriteResult(string Rewritten, string Kind, long EstimatedRawBytes = 0);

    public static RewriteResult? TryRewrite(string command, string omlExe, bool rewriteBigDocs = true, bool rewriteShell = true)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (command.Contains('\n') || command.Contains("<<", StringComparison.Ordinal)) return null;
        if (command.Contains("oml exec", StringComparison.OrdinalIgnoreCase)) return null;

        // 1. Check direct raw reads of huge skill reference docs before shell compression.
        if (rewriteBigDocs && !command.Contains("&&", StringComparison.Ordinal) && !command.Contains(';')
            && !LineLimit.IsMatch(command))
        {
            var docMatch = BigDocRead.Match(command);
            if (docMatch.Success)
            {
                var doc = docMatch.Groups[1].Value.ToLowerInvariant();
                var exe = QuoteExeIfNeeded(omlExe);
                return doc == "commands"
                    ? new RewriteResult($"{exe} doc commands", "bigdoc", 188_000)
                    : new RewriteResult($"{exe} spec", "bigdoc", 76_000);
            }
        }

        if (!rewriteShell) return null;

        // 2. Split on &&, ||, ; respecting quotes.
        var parts = SplitChain(command);
        if (parts.Count == 0) return null;

        var changed = false;
        var sb = new StringBuilder(command.Length + 32);
        var exeQuoted = QuoteExeIfNeeded(omlExe);

        foreach (var (segment, sep) in parts)
        {
            var rewritten = RewriteSegment(segment, exeQuoted);
            if (rewritten is not null)
            {
                sb.Append(rewritten);
                changed = true;
            }
            else
            {
                sb.Append(segment);
            }
            sb.Append(sep);
        }

        if (!changed) return null;
        return new RewriteResult(sb.ToString(), "shell");
    }

    static string? RewriteSegment(string rawSegment, string exeQuoted)
    {
        var leadingWs = rawSegment.Length - rawSegment.TrimStart().Length;
        var trimmed = rawSegment.Trim();
        if (trimmed.Length == 0) return null;
        // Skip pipes, subshells, command substitution, or backgrounding to keep shell semantics exact.
        if (HasUnsafeShellSyntax(trimmed)) return null;

        var tokens = SplitWhitespaceTopLevel(trimmed);
        if (tokens.Count == 0) return null;

        // Skip leading env assignments like `FOO=bar git status`.
        var idx = 0;
        while (idx < tokens.Count && (EnvAssignment.IsMatch(tokens[idx].Text) || tokens[idx].Text == "env"))
        {
            if (tokens[idx].Text == "env") { idx++; continue; }
            idx++;
        }
        if (idx >= tokens.Count) return null;

        var rawTool = tokens[idx].Text;
        var tool = AnsiAndText.BaseToolName(rawTool);
        if (tool.Length == 0 || SkippedTools.Contains(tool) || !SupportedTools.Contains(tool))
            return null;

        // Preserve trailing shell redirection (e.g. `> out.txt`, `2>&1`).
        var redirectStart = FindRedirectStart(trimmed, tokens[idx].End);
        var core = redirectStart >= 0 ? trimmed[..redirectStart].TrimEnd() : trimmed;
        var suffix = redirectStart >= 0 ? trimmed[redirectStart..] : "";

        // Never rewrite multi-file or globbed cat/head/tail (RTK safety rule).
        if (tool is "cat" or "head" or "tail")
        {
            var operands = tokens.Skip(idx + 1)
                .Where(t => redirectStart < 0 || t.Start < redirectStart)
                .Where(t => !t.Text.StartsWith('-'))
                .ToList();
            if (operands.Count != 1 || !IsSingleFileOperand(operands[0].Text))
                return null;
        }

        // Preserve leading VAR=val prefixes outside `oml exec --`.
        var prefix = idx > 0 ? core[..tokens[idx].Start] : "";
        var cmdPart = core[tokens[idx].Start..];
        var indent = rawSegment[..leadingWs];
        var trailingWs = rawSegment.Length - rawSegment.TrimEnd().Length;
        var tail = trailingWs > 0 ? rawSegment[^trailingWs..] : "";
        var redirectJoin = suffix.Length == 0 ? "" : char.IsWhiteSpace(suffix[0]) ? suffix : " " + suffix;
        return $"{indent}{prefix}{exeQuoted} exec -- {cmdPart}{redirectJoin}{tail}";
    }

    static bool IsSingleFileOperand(string operand)
    {
        if (operand.Length == 0 || operand.StartsWith('-')) return false;
        foreach (var c in operand)
        {
            if (char.IsLetterOrDigit(c) || c is '.' or '_' or '/' or '\\' or '-' or '~' or '+' or '@' or ':' or ',' or '=')
                continue;
            return false;
        }
        return true;
    }

    static bool HasUnsafeShellSyntax(string s)
    {
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; continue; }
            if (c == '\\' && i + 1 < s.Length) { i++; continue; }
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '`' || (c == '$' && i + 1 < s.Length && s[i + 1] == '(')) return true;
                continue;
            }
            if (c is '\'' or '"') { quote = c; continue; }
            if (c is '|' or '`' or '(' or ')' or '&') return true;
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '(') return true;
        }
        return false;
    }

    static List<(string Segment, string Separator)> SplitChain(string s)
    {
        var list = new List<(string, string)>();
        var start = 0;
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; continue; }
            if (c == '\\' && i + 1 < s.Length) { i++; continue; }
            if (quote == '"') { if (c == '"') quote = '\0'; continue; }
            if (c is '\'' or '"') { quote = c; continue; }
            if (c == ';')
            {
                list.Add((s[start..i], ";"));
                start = i + 1;
            }
            else if (i + 1 < s.Length && ((c == '&' && s[i + 1] == '&') || (c == '|' && s[i + 1] == '|')))
            {
                list.Add((s[start..i], s.Substring(i, 2)));
                i++;
                start = i + 1;
            }
        }
        if (start <= s.Length) list.Add((s[start..], ""));
        return list;
    }

    readonly record struct TokenSpan(string Text, int Start, int End);

    static List<TokenSpan> SplitWhitespaceTopLevel(string s)
    {
        var result = new List<TokenSpan>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var start = i;
            char quote = '\0';
            while (i < s.Length)
            {
                var c = s[i];
                if (quote == '\'') { if (c == '\'') quote = '\0'; i++; continue; }
                if (c == '\\' && i + 1 < s.Length) { i += 2; continue; }
                if (quote == '"') { if (c == '"') quote = '\0'; i++; continue; }
                if (c is '\'' or '"') { quote = c; i++; continue; }
                if (char.IsWhiteSpace(c)) break;
                i++;
            }
            result.Add(new TokenSpan(s[start..i], start, i));
        }
        return result;
    }

    static int FindRedirectStart(string s, int after)
    {
        char quote = '\0';
        for (var i = after; i < s.Length; i++)
        {
            var c = s[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; continue; }
            if (c == '\\' && i + 1 < s.Length) { i++; continue; }
            if (quote == '"') { if (c == '"') quote = '\0'; continue; }
            if (c is '\'' or '"') { quote = c; continue; }
            if (c is '>' or '<')
            {
                // Include fd prefix like `2>` or `1>`
                if (i > after && char.IsAsciiDigit(s[i - 1]) && (i - 1 == after || char.IsWhiteSpace(s[i - 2])))
                    return i - 1;
                return i;
            }
        }
        return -1;
    }

    static string QuoteExeIfNeeded(string exe)
    {
        var norm = exe.Replace('\\', '/');
        if (!norm.Contains(' ')) return norm;
        return OperatingSystem.IsWindows() ? $"& \"{norm}\"" : $"\"{norm}\"";
    }
}
