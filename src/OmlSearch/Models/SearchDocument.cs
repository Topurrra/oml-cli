using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>
/// A searchable document or section with weighted fields (Title, Keys, Body).
/// </summary>
public sealed class SearchDocument
{
    public required string Id { get; init; }
    public string Kind { get; init; } = "doc";
    public required string Title { get; init; }
    public string Open { get; init; } = "";
    public string Keys { get; init; } = "";

    private string _body = "";
    private Func<string>? _pendingBody;

    public string Body
    {
        get => Volatile.Read(ref _pendingBody) is { } pending ? ResolveBody(pending) : _body;
        init => _body = value;
    }

    /// <summary>
    /// A stored body decoded on first read of <see cref="Body"/> (search hits: most callers never read it). The
    /// function must not depend on the index staying open; two threads may both run it and get the same text.
    /// </summary>
    internal Func<string>? PendingBody
    {
        init => _pendingBody = value;
    }

    private string ResolveBody(Func<string> pending)
    {
        var s = pending();
        _body = s;
        Volatile.Write(ref _pendingBody, null);
        return s;
    }

    /// <summary>
    /// Extra terms indexed for lexical (BM25) matching in the same field as <see cref="Keys"/>, but never put into the
    /// text that is embedded for the vector index. Empty by default (index bytes and results are then unchanged).
    /// </summary>
    public string LexicalKeys { get; init; } = "";

    public string Shown { get; init; } = "";
    public string[] Names { get; init; } = [];
    public string? Parent { get; init; }
    public bool TitleIsName { get; init; } = true;
    public string[] Tags { get; init; } = [];

    /// <summary>
    /// An embedding computed outside the engine (any model, any dimension, the same for every document of an index). It
    /// is
    /// L2-normalised, quantised to Int8 and stored with the document; <c>SearchByVector</c> and <c>SearchSimilar</c>
    /// rank by cosine
    /// against it, and it takes the place of the embedder's vector for this document. An index built from external
    /// vectors
    /// alone needs no embedder (its model id is "external"); documents without a vector then have none and never match
    /// a vector
    /// search. When a store rebuilds a segment (compaction), the stored vector (Int8, so quantised once) is handed back
    /// here.
    /// Null by default.
    /// </summary>
    public float[]? Vector { get; init; }

    /// <summary>The <see cref="Vector"/> was read back from an index (already unit length and quantised once): a
    /// rebuild stores it as it is instead of normalising it again, so segments can be rebuilt without their cosines
    /// drifting.</summary>
    internal bool VectorIsStored { get; init; }
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>
    /// Free-form metadata (for example "lang", "year", "price", "published"), stored with the document. Values are
    /// strings; filters compare them as numbers or ISO dates when both sides parse as such. Not searched as text.
    /// Keys are matched case-insensitively. Empty by default (the index bytes are then unchanged).
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyMetadata;

    /// <summary>Keys plus lexical-only keys: what the lexical index tokenizes in the keys field.</summary>
    internal string IndexedKeys => LexicalKeys.Length == 0
        ? Keys
        : Keys.Length == 0 ? LexicalKeys : Keys + " " + LexicalKeys;

    internal static readonly IReadOnlyDictionary<string, string> EmptyMetadata = new Dictionary<string, string>(0);
}
