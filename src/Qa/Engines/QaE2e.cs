using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Qa.Engines;

// The page side of the new locators: e2e's reader (src/Qa/E2e/read-semantics.js, generated from the vendored .ts, see
// src/Qa/E2e/VENDORED.md) and oml's resolver over it (src/Qa/E2e/locate.js), both embedded resources. They are sent
// into a page once, on its first new-form locate (about 130 KB); a page that uses only the old forms never gets them.
// The one thing that cannot wait is the closed-shadow-root record: it must exist before the page's own scripts run, so
// a small script (under 0.5 KB) is registered for every new document.
static class QaE2e
{
    public const string ClosedShadowHook = """
        (() => {
          const key = Symbol.for('e2e.closedShadowRoots');
          if (Object.prototype.hasOwnProperty.call(globalThis, key)) return;
          const roots = new WeakMap();
          Object.defineProperty(globalThis, key, { value: roots, enumerable: false, configurable: false, writable: false });
          const attachShadow = Element.prototype.attachShadow;
          Element.prototype.attachShadow = function (init) {
            const root = attachShadow.call(this, init);
            if (root.mode === 'closed') roots.set(this, root);
            return root;
          };
        })();
        """;

    internal static string Resource(string name)
    {
        using var stream = typeof(QaE2e).Assembly.GetManifestResourceStream("OmlCli.e2e." + name)
            ?? throw new InvalidOperationException("missing resource " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static readonly Lazy<string> Library =
        new(() => $"window.__omlE2e = ({Resource("locate.js")})({Resource("read-semantics.js")})");

    public const string Missing = "__omlE2e_missing__";

    // Installs the library in the page when it is not there.
    public static string Install => Library.Value;

    // The call: the library's answer, or Missing when the page has no library yet (a new page).
    public static string Call(JsonArray steps, bool field, string testIdAttribute) =>
        $"(window.__omlE2e ? window.__omlE2e.locate({steps.ToJsonString()}, {(field ? "true" : "false")}, {JsonSerializer.Serialize(testIdAttribute)}) : {JsonSerializer.Serialize(Missing)})";

    // The words of a failed locate for the person reading the report.
    public static string Explain(string target, JsonElement at)
    {
        var counts = at.TryGetProperty("counts", out var c) && c.GetString() is { Length: > 0 } s
            ? $" (matches by step: {s})" : "";
        if (at.TryGetProperty("error", out var e)) return $"{target}: {e.GetString()}{counts}";
        if (at.TryGetProperty("ambiguous", out var many))
            return $"{target}: {at.GetProperty("found")} elements match, and a step must find exactly one{counts}. Candidates: {string.Join("; ", many.EnumerateArray().Select(x => x.ToString()))}. Narrow the locator (a name, [checked], has-text:, nth:N, first, last).";
        return $"no element matches {target}{counts}";
    }
}
