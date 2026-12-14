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

/// <summary>What a hit needs to find its matched words in its snippet later (the engine's analysed query terms and
/// analyzer).</summary>
internal sealed class HighlightSource(
    HashSet<string> matchedTerms, bool normalize, AnalyzerMode mode, HighlightOptions options)
{
    public HighlightSpan[] Spans(string snippet) => PassageSnippet.Highlights(snippet, matchedTerms, normalize, mode);

    public string Mark(string snippet, IReadOnlyList<HighlightSpan> spans)
    {
        if (spans.Count == 0)
        {
            return snippet;
        }

        var sb = new StringBuilder(snippet.Length + spans.Count * (options.PreTag.Length + options.PostTag.Length));
        var at = 0;
        foreach (var s in spans)
        {
            sb.Append(snippet, at, s.Start - at).Append(options.PreTag).Append(snippet, s.Start, s.Length)
                .Append(options.PostTag);
            at = s.End;
        }

        return sb.Append(snippet, at, snippet.Length - at).ToString();
    }
}
