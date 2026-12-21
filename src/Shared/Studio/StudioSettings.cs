using System.Globalization;
using System.Xml;

namespace OmlCli.Shared.Studio;

// What Service Studio 11.55.95+ keeps in its AI agent configuration dialog ("MCP Configuration"), read from its
// Settings.xml under %LOCALAPPDATA%\OutSystems\ServiceStudio 11* (FromFile: at least one of them was found there). Only
// the five elements below are read: the file also holds sensitive fields, which are never read, logged or stored. The
// file is never written.
sealed record StudioSettings(
    int ReadSeconds, int WriteSeconds, bool? AutoMergeAndPublish, int? McpPort, bool? AutoStart, bool FromFile)
{
    public const int DefaultReadSeconds = 120;
    public const int DefaultWriteSeconds = 300;
    // oml waits this long beyond Service Studio's own timeout, so Studio's answer (OML_TOOL_TIMEOUT) arrives first.
    public const int GraceSeconds = 30;

    public static readonly StudioSettings Missing =
        new(DefaultReadSeconds, DefaultWriteSeconds, null, null, null, false);

    static StudioSettings? current;
    // Read once per process.
    public static StudioSettings Current => current ??= Read();

    // %LOCALAPPDATA% from the environment first (a test redirects it), else the Windows folder.
    static string LocalAppData => Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } env
        ? env : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static StudioSettings Read()
    {
        try
        {
            var root = Path.Combine(LocalAppData, "OutSystems");
            if (!Directory.Exists(root)) return Missing;
            var file = Directory.EnumerateDirectories(root, "ServiceStudio 11*")
                .Select(d => new FileInfo(Path.Combine(d, "Settings.xml"))).Where(f => f.Exists)
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            return file is null ? Missing : Parse(file.FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return Missing;
        }
    }

    // Streams the file and takes the text of the five elements only; every other element is skipped unread.
    static StudioSettings Parse(string path)
    {
        int? read = null, write = null, port = null;
        bool? merge = null, start = null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var xml =
            XmlReader.Create(
                stream,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true
                });
        xml.MoveToContent();
        while (!xml.EOF)
        {
            // ReadElementContentAsString moves past the element, so the reader is not advanced again after a match.
            if (xml.NodeType == XmlNodeType.Element
                && xml.LocalName is "McpOmlToolReadTimeoutInSeconds" or "McpOmlToolWriteTimeoutInSeconds"
                    or "McpServerPort" or "McpAutoMergeAndPublishAllowed" or "McpAutoStartEnabled"
                        && !xml.IsEmptyElement)
            {
                var name = xml.LocalName;
                var text = xml.ReadElementContentAsString();
                switch (name)
                {
                    case "McpOmlToolReadTimeoutInSeconds": read = Seconds(text); break;
                    case "McpOmlToolWriteTimeoutInSeconds": write = Seconds(text); break;
                    case "McpServerPort":
                        port =
                            int.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536
                            ? p : null;
                        break;
                    case "McpAutoMergeAndPublishAllowed": merge = Flag(text); break;
                    default: start = Flag(text); break;
                }
            }
            else xml.Read();
        }
        var any = read is not null || write is not null || merge is not null || port is not null || start is not null;
        return new StudioSettings(read ?? DefaultReadSeconds, write ?? DefaultWriteSeconds, merge, port, start, any);
    }

    static int? Seconds(string text) =>
        int.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    static bool? Flag(string text) => bool.TryParse(text.Trim(), out var b) ? b : null;

    // The tools that write: Service Studio gives them the write timeout; every other tool gets the read timeout.
    static readonly HashSet<string> WriteTools =
        [
            "omlMerge",
            "omlPublish",
            "omlRefreshReferences",
            "refreshReferences",
            "applyModelApiCode",
            "startOmlEditSession",
            "endOmlEditSession"];
    public static bool IsWrite(string tool) => WriteTools.Contains(tool);

    // Service Studio's own timeout for the tool, and how long oml waits for its answer (that plus the grace).
    public int TimeoutOf(string tool) => IsWrite(tool) ? WriteSeconds : ReadSeconds;
    public TimeSpan WaitFor(string tool) => TimeSpan.FromSeconds(TimeoutOf(tool) + GraceSeconds);
}
