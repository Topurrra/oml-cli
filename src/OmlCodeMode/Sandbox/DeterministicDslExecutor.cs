using System.Globalization;
using System.Text;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Phase 0 zero-dependency deterministic guest script executor for fast offline contract testing and benchmarking.
/// Supports multi-line scripts: comments (# / //), 'print "..."', 'call ns.tool {json}',
/// 'var = call ns.tool {json}', 'loop N { ... }' (using $i), and 'return ...'.
/// </summary>
public sealed class DeterministicDslExecutor : ISandboxExecutor
{
    public async Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default)
    {
        var logs = new StringBuilder();
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        string? lastResult = null;
        var hasReturned = false;

        try
        {
            var lines = SplitLines(code);
            await ExecuteBlockAsync(
                lines,
                0,
                lines.Length,
                vars,
                gateway,
                logs,
                r => { lastResult = r; hasReturned = true; },
                r => lastResult = r,
                () => hasReturned,
                ct);
            return new SandboxRunResult(true, lastResult ?? "null", logs.ToString());
        }
        catch (OperationCanceledException)
        {
            return new SandboxRunResult(
                false, null, logs.ToString(), new ExecutionError("Cancelled", "Execution was cancelled."));
        }
        catch (ToolFailureException ex)
        {
            return new SandboxRunResult(false, null, logs.ToString(), new ExecutionError(ex.Kind, ex.Message, ex.Hint));
        }
        catch (PauseExecutionException)
        {
            throw;
        }
        catch (CodemodeException)
        {
            // CallLimitExceeded / ReplayDivergence propagate directly to runtime
            throw;
        }
        catch (Exception ex)
        {
            return new SandboxRunResult(
                false, null, logs.ToString(), new ExecutionError("SyntaxError", ex.Message, "Check script syntax."));
        }
    }

    private async Task<int> ExecuteBlockAsync(
        string[] lines,
        int start,
        int end,
        Dictionary<string, string> vars,
        IHostGateway gateway,
        StringBuilder logs,
        Action<string> setReturn,
        Action<string> setLast,
        Func<bool> isDone,
        CancellationToken ct)
    {
        var idx = start;
        while (idx < end && !isDone())
        {
            ct.ThrowIfCancellationRequested();
            var line = lines[idx].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                idx++;
                continue;
            }

            if (line == "}")
            {
                return idx + 1;
            }

            if (line.StartsWith("loop ", StringComparison.Ordinal) && line.EndsWith('{'))
            {
                var countToken = line[5..^1].Trim();
                if (!int.TryParse(countToken, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    || count < 0 || count > 100_000)
                {
                    throw new FormatException($"Invalid loop count '{countToken}'.");
                }

                var blockEnd = FindMatchingBrace(lines, idx + 1, end);
                for (var iter = 0; iter < count && !isDone(); iter++)
                {
                    vars["i"] = iter.ToString(CultureInfo.InvariantCulture);
                    await ExecuteBlockAsync(
                        lines, idx + 1, blockEnd, vars, gateway, logs, setReturn, setLast, isDone, ct);
                }

                idx = blockEnd + 1;
                continue;
            }

            if (line is "batch {" or "batch{")
            {
                var blockEnd = FindMatchingBrace(lines, idx + 1, end);
                var items = new List<(string? VarName, string Tool, string Args)>();

                for (var bi = idx + 1; bi < blockEnd; bi++)
                {
                    var bLine = lines[bi].Trim();
                    if (bLine.Length == 0 || bLine.StartsWith('#') || bLine.StartsWith("//", StringComparison.Ordinal))
                        continue;

                    var beq = bLine.IndexOf('=');
                    if (beq > 0 && bLine[(beq + 1)..].TrimStart().StartsWith("call ", StringComparison.Ordinal))
                    {
                        var varName = bLine[..beq].Trim();
                        var (tool, args) = ParseCallExpr(bLine[(beq + 1)..].TrimStart()[5..].Trim(), vars);
                        items.Add((varName, tool, args));
                    }
                    else if (bLine.StartsWith("call ", StringComparison.Ordinal))
                    {
                        var (tool, args) = ParseCallExpr(bLine[5..].Trim(), vars);
                        items.Add((null, tool, args));
                    }
                    else
                    {
                        throw new FormatException(
                            $"Unsupported statement inside batch block: '{bLine}'. Only 'call ...' and 'var = call ...' are allowed.");
                    }
                }

                if (items.Count > 0)
                {
                    var req = items.Select(static x => (x.Tool, x.Args)).ToList();
                    var outcomes = await gateway.CallBatchAsync(req, ct);
                    for (var ri = 0; ri < items.Count; ri++)
                    {
                        if (!outcomes[ri].Ok)
                        {
                            var err = outcomes[ri].Error!;
                            throw new ToolFailureException(err.Type, err.Message, err.Hint);
                        }
                        if (items[ri].VarName is { } vn)
                            vars[vn] = outcomes[ri].ResultJson ?? "null";
                    }
                    setLast(outcomes[^1].ResultJson ?? "null");
                }

                idx = blockEnd + 1;
                continue;
            }

            if (line.StartsWith("print ", StringComparison.Ordinal))
            {
                var msg = Interpolate(Unquote(line[6..].Trim()), vars);
                logs.AppendLine(msg);
                gateway.Log(msg);
                idx++;
                continue;
            }

            if (line.StartsWith("return ", StringComparison.Ordinal))
            {
                var raw = line[7..].Trim();
                if (raw.StartsWith("call ", StringComparison.Ordinal))
                {
                    var res = await RunCallAsync(raw[5..].Trim(), vars, gateway, ct);
                    setReturn(res);
                }
                else
                {
                    setReturn(Interpolate(raw, vars));
                }

                return end;
            }

            var eq = line.IndexOf('=');
            if (eq > 0 && line[(eq + 1)..].TrimStart().StartsWith("call ", StringComparison.Ordinal))
            {
                var varName = line[..eq].Trim();
                var callExpr = line[(eq + 1)..].TrimStart()[5..].Trim();
                var res = await RunCallAsync(callExpr, vars, gateway, ct);
                vars[varName] = res;
                setLast(res);
                idx++;
                continue;
            }

            if (line.StartsWith("call ", StringComparison.Ordinal))
            {
                var res = await RunCallAsync(line[5..].Trim(), vars, gateway, ct);
                setLast(res);
                idx++;
                continue;
            }

            throw new FormatException($"Unrecognized DSL statement: '{line}'.");
        }

        return idx;
    }

    private static (string Tool, string Args) ParseCallExpr(string expr, Dictionary<string, string> vars)
    {
        var space = expr.IndexOf(' ');
        var tool = space < 0 ? expr.Trim() : expr[..space].Trim();
        var args = space < 0 ? "{}" : Interpolate(expr[(space + 1)..].Trim(), vars);
        return (tool, args);
    }

    private static Task<string> RunCallAsync(
        string expr,
        Dictionary<string, string> vars,
        IHostGateway gateway,
        CancellationToken ct)
    {
        var (tool, args) = ParseCallExpr(expr, vars);
        return gateway.CallToolAsync(tool, args, ct);
    }

    private static int FindMatchingBrace(string[] lines, int start, int end)
    {
        var depth = 1;
        for (var i = start; i < end; i++)
        {
            var t = lines[i].Trim();
            if ((t.StartsWith("loop ", StringComparison.Ordinal) || t.StartsWith("batch", StringComparison.Ordinal))
                && t.EndsWith('{')) depth++;
            else if (t == "}")
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        throw new FormatException("Unclosed block missing '}'.");
    }

    private static string[] SplitLines(string code) =>
        code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static string Unquote(string s) =>
        s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))
            ? s[1..^1]
            : s;

    private static string Interpolate(string text, Dictionary<string, string> vars)
    {
        if (!text.Contains('$', StringComparison.Ordinal) || vars.Count == 0) return text;
        var res = text;
        foreach (var (k, v) in vars)
        {
            res = res.Replace("$" + k, v, StringComparison.Ordinal);
        }

        return res;
    }
}
