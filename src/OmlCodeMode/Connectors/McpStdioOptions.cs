namespace OmlCodeMode.Connectors;

/// <summary>
/// Optional behaviour of <see cref="McpStdioConnector"/>. Every member defaults to the connector's
/// original behaviour, so a caller that passes no options (or a default instance) sees no change.
/// </summary>
public sealed record McpStdioOptions
{
    /// <summary>
    /// Glob patterns (<c>*</c> and <c>?</c>, case-insensitive on Windows) naming parent environment variables the
    /// server inherits, in addition to the exact names of the <c>inheritEnv</c> parameter. A pattern starting with
    /// <c>!</c> leaves matching variables out, and an exclusion beats every inclusion. When this list or
    /// <c>inheritEnv</c> is given, the server starts with only the variables they select; when neither is, it
    /// inherits the whole parent environment as before. Variables set through <c>env</c> are never filtered.
    /// </summary>
    public IReadOnlyList<string>? InheritEnvPatterns { get; init; }

    /// <summary>
    /// Replace secret values with <see cref="MaskReplacement"/> in tool results, tool errors and the stderr tail
    /// before they leave the connector. Secrets are the resolved <c>${NAME}</c> values of <c>env</c> entries whose
    /// key or reference name looks like a credential (token, secret, password, key and similar), the values of
    /// <c>env</c> keys listed in <see cref="SecretEnvNames"/>, and inherited variables with such names that an
    /// <see cref="InheritEnvPatterns"/> entry selected. Values shorter than <see cref="MinSecretLength"/> are not
    /// masked. Off by default; with it off the reply text is returned untouched.
    /// </summary>
    public bool MaskSecrets { get; init; }

    /// <summary>Keys of <c>env</c> whose values are secrets whatever their names look like.</summary>
    public IReadOnlyCollection<string>? SecretEnvNames { get; init; }

    /// <summary>What a masked secret becomes. Default <c>[REDACTED]</c>, as in logs written by the runtime.</summary>
    public string MaskReplacement { get; init; } = "[REDACTED]";

    /// <summary>Shortest secret that is masked; shorter values would blank out ordinary text. Default 6.</summary>
    public int MinSecretLength { get; init; } = 6;

    /// <summary>
    /// When a result's content is exactly one text item (and it is not an error), return that text: parsed as JSON
    /// when it is JSON, otherwise as a JSON string. Any other result is returned as before. Off by default,
    /// because callers that read <c>content[0].text</c> would break.
    /// </summary>
    public bool UnwrapSingleText { get; init; }

    /// <summary>
    /// Time the server gets for initialize plus tools/list. When it runs out, the process is stopped and the start
    /// fails with a <c>ConnectorUnavailable</c> error that carries the server's stderr tail. Null or not positive:
    /// no limit besides the caller's token, as before.
    /// </summary>
    public int? StartupTimeoutMs { get; init; }

    /// <summary>
    /// Return the data of a reply instead of the protocol envelope, so nested results arrive as nested JSON:
    /// <c>structuredContent</c> when present; otherwise one text as <see cref="UnwrapSingleText"/> does (implied),
    /// several texts as a JSON array, and non-text items as <c>{"text":[...],"other":[{"type","mimeType","chars"}]}</c>
    /// without their bulk data. An <c>isError</c> result whose one text is a JSON object with <c>exit</c> and
    /// <c>output</c> is returned as that data, not as a failure; other <c>isError</c> results behave as before.
    /// Off by default. (Replies nested up to 1024 levels already parse without this option.)
    /// </summary>
    public bool StructuredReplies { get; init; }

    /// <summary>
    /// With <see cref="StructuredReplies"/>: parse a single text reply as JSON when it is JSON (default, as before). False keeps
    /// it a JSON string, for servers whose text is a document that may happen to be JSON. No effect without StructuredReplies.
    /// </summary>
    public bool ParseJsonText { get; init; } = true;

    /// <summary>
    /// Most tools/call requests in flight at once; further calls wait for a free slot (the wait ends with the
    /// caller's token). Null or not positive: unlimited, as before.
    /// </summary>
    public int? MaxConcurrency { get; init; }
}
