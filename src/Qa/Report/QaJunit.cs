using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;

namespace OmlCli.Qa.Report;

// --junit <file>: the run as JUnit XML for a pipeline. One <testsuite> for the script, one <testcase> per step (name
// "N. <step>", classname the script's file name): a failed step has <failure>, a step that did not run <skipped>, a
// step that stops for an agent
// <failure type="agent">; the soft checks that failed are one more testcase at the end. A run that passed after a
// failed attempt (--retries) has the suite property flaky=true and a <flakyFailure> on the step that failed. Secrets
// typed by the script never show.
static class QaJunit
{
    public sealed record Earlier(int Attempt, JsonArray Steps);

    public static string Build(string script, JsonArray steps, long ms, IReadOnlyList<Earlier> earlier, bool flaky,
        IReadOnlyCollection<string> secrets)
    {
        var cls = Path.GetFileNameWithoutExtension(script);
        var settings =
            new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false), OmitXmlDeclaration = false };
        var sb = new StringBuilder();
        var tests = steps.Count;
        var failures = steps.OfType<JsonObject>().Count(s => s["ok"]?.GetValue<bool>() == false);
        var skipped = steps.OfType<JsonObject>().Count(s => s["skipped"] is not null);
        using (var w = XmlWriter.Create(sb, settings))
        {
            w.WriteStartDocument();
            w.WriteStartElement("testsuites");
            w.WriteStartElement("testsuite");
            w.WriteAttributeString("name", Path.GetFileName(script));
            w.WriteAttributeString("tests", tests.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("failures", failures.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("errors", "0");
            w.WriteAttributeString("skipped", skipped.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("time", Seconds(ms));
            w.WriteAttributeString("timestamp", DateTime.Now.ToString("s"));
            if (flaky || earlier.Count > 0)
            {
                w.WriteStartElement("properties");
                w.WriteStartElement("property"); w.WriteAttributeString("name", "flaky");
                w.WriteAttributeString("value", flaky ? "true" : "false"); w.WriteEndElement();
                w.WriteStartElement("property"); w.WriteAttributeString("name", "attempts");
                w.WriteAttributeString("value", (earlier.Count + 1).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }
            foreach (var s in steps.OfType<JsonObject>())
            {
                var n = s["n"]!.GetValue<int>();
                w.WriteStartElement("testcase");
                w.WriteAttributeString("classname", cls);
                w.WriteAttributeString("name",
                    $"{n}. {Clean(s["do"]?.GetValue<string>() ?? (s["skipped"] is not null ? "skipped" : "step"))}");
                w.WriteAttributeString("time", Seconds(s["ms"]?.GetValue<long>() ?? 0));
                if (s["skipped"] is not null)
                {
                    w.WriteStartElement("skipped");
                    w.WriteAttributeString("message", "an earlier step failed");
                    w.WriteEndElement();
                }
                else if (s["ok"]?.GetValue<bool>() == false)
                {
                    var agent = s["agent"] is JsonObject;
                    var message = agent ? "waiting for an agent" : s["error"]?.GetValue<string>() ?? "failed";
                    w.WriteStartElement("failure");
                    w.WriteAttributeString("message", Clean(First(message)));
                    w.WriteAttributeString("type", agent ? "agent" : "step");
                    w.WriteString(Clean(agent ? s["agent"]!.ToJsonString() : message));
                    w.WriteEndElement();
                }
                foreach (var e in earlier)
                    if (e.Steps.OfType<JsonObject>()
                        .FirstOrDefault(x => x["n"]?.GetValue<int>() == n && x["ok"]?.GetValue<bool>() == false)
                        is { } was)
                    {
                        w.WriteStartElement("flakyFailure");
                        w.WriteAttributeString("message", Clean(First(was["error"]?.GetValue<string>() ?? "failed")));
                        w.WriteAttributeString("type", "step");
                        w.WriteString(Clean($"attempt {e.Attempt}: " + (was["error"]?.GetValue<string>() ?? "failed")));
                        w.WriteEndElement();
                    }
                if (s["notes"] is JsonArray notes && notes.Count > 0)
                {
                    w.WriteStartElement("system-out");
                    w.WriteString(Clean(string.Join("\n", notes.Select(x => x!.GetValue<string>()))));
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }
        return QaTrace.Scrub(sb.ToString(), secrets);
    }

    static string Seconds(long ms) => (ms / 1000.0)
        .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    static string First(string s) => s.Split('\n')[0];
    // XML 1.0 has no control characters other than tab, line feed and carriage return.
    static string Clean(string s) => Regex.Replace(s, @"[\x00-\x08\x0B\x0C\x0E-\x1F￾￿]", "?");
}
