using System.Text;
using OmlCodeMode.Records;
using OmlDoc;
using OmlMemory.Compression;
using OmlMemory.Models;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Tests.Engines;

public class EngineRegressionTests
{
    static MemoryRecord Fact(int seq, string text) => new() { Seq = seq, Text = text, Scope = "Orders" };

    static MemoryHit Hit(MemoryRecord record) => new(record, 1, [], "");

    static MemoryRecallResult Recall(params MemoryHit[] hits) => new("orders", hits, [], false, hits.Length, 0, "");

    [Fact]
    public void Similar_claims_with_different_limits_negation_or_sources_keep_their_own_citations()
    {
        const string claim = "SaveOrder must allow at most 12 open orders per customer per month";
        var otherSource = Fact(4, claim);
        otherSource.Source = "owner";
        var input = Recall(Hit(Fact(1, claim)), Hit(Fact(2, claim.Replace("12", "18"))),
            Hit(Fact(3, claim.Replace("must allow", "must not allow"))), Hit(otherSource), Hit(Fact(5, claim)));
        var packed = MemoryContextCompressor.Pack(input, new PackOptions(800));
        Assert.Equal(4, packed.IncludedHits);
        Assert.Equal(1, packed.DeduplicatedCount);
        Assert.Contains("F#1,5 ", packed.Context);
        Assert.Contains("F#2 SaveOrder must allow at most 18", packed.Context);
        Assert.Contains("F#3 SaveOrder must not allow", packed.Context);
        Assert.Contains("F#4 ", packed.Context);
    }

    [Fact]
    public void Only_current_records_are_packed()
    {
        var current = Fact(3, "New policy");
        current.Supersedes = 1;
        var input = Recall(Hit(Fact(1, "Old policy")), Hit(Fact(2, "Stale")) with { Stale = true }, Hit(current));
        var packed = MemoryContextCompressor.Pack(input);
        Assert.Equal(new[] { 3 }, packed.CitedSeqs);
        Assert.DoesNotContain("Old policy", packed.Context);
    }

    [Fact]
    public void A_long_first_hit_does_not_force_overflow_or_block_a_shorter_record()
    {
        var first = Fact(1, new string('a', 600));
        var shortHit = Fact(2, "SaveOrder limit 12");
        shortHit.Why = new string('b', 300);
        var input = Recall(Hit(first), Hit(shortHit));
        var packed = MemoryContextCompressor.Pack(input, new PackOptions(32));
        Assert.Equal(new[] { 2 }, packed.CitedSeqs);
        Assert.Contains("SaveOrder limit 12", packed.Context);
        Assert.DoesNotContain("|why:", packed.Context);
        Assert.InRange(packed.CompressedEstimatedTokens, 1, 32);
    }

    [Fact]
    public void Rendered_headings_scopes_traps_and_reasons_count_towards_the_budget()
    {
        var trap = Fact(3, "Never retry a settled charge");
        trap.Kind = MemoryKinds.Trap;
        var other = Fact(2, "Retry at most 3 times");
        other.Scope = "Billing";
        other.Why = "Avoid duplicates";
        var input = Recall(Hit(Fact(1, "SaveOrder totals")), Hit(other)) with { Traps = [trap] };
        foreach (var level in Enum.GetValues<CompressionLevel>())
        {
            var needed = MemoryContextCompressor.Pack(input, new PackOptions(800, level)).CompressedEstimatedTokens;
            for (var n = 0; n <= needed; n++)
            {
                var result = MemoryContextCompressor.Pack(input, new PackOptions(n, level));
                Assert.Equal(MemoryContextCompressor.EstimateTokens(result.Context), result.CompressedEstimatedTokens);
                Assert.InRange(result.CompressedEstimatedTokens, 0, n);
                if (n == needed) Assert.Equal(3, result.CitedSeqs.Length);
            }
        }
    }

    [Theory]
    [InlineData(Format.Csv)]
    [InlineData(Format.Tsv)]
    [InlineData(Format.Pdf)]
    public void Cancelled_conversion_is_distinct_from_a_malformed_document(Format format)
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var options = new ConvertOptions { Cancel = cancel.Token };
        var error = Assert.Throws<OperationCanceledException>(() => Converter.ToMarkdownBytes([], format, options));
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Throws<OperationCanceledException>(() => Converter.Convert([], format, options));
    }

    [Fact]
    public void Quoted_csv_and_tsv_agree_with_cancellation_enabled()
    {
        using var source = new CancellationTokenSource();
        var options = new ConvertOptions { Cancel = source.Token };
        var csv = Encoding.UTF8.GetBytes("Order,Note\n42,\"one,two\"\n");
        var tsv = Encoding.UTF8.GetBytes("Order\tNote\n42\tone,two\n");
        var text = Converter.ToMarkdownBytes(csv, Format.Csv);
        Assert.Contains("one,two", text);
        Assert.Equal(text, Converter.ToMarkdownBytes(tsv, Format.Tsv, options));
        Assert.Equal(text, Converter.ToMarkdownBytes(csv, Format.Csv, options));
    }

    [Theory]
    [InlineData(LogDurability.Buffered)]
    [InlineData(LogDurability.FsyncEveryEntry)]
    public void Closing_a_log_keeps_writes_after_the_last_checkpoint(LogDurability durability)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path;
            using (var log = ExecutionLog.Create(folder.FullName, "test", "return 1", null, durability))
            {
                path = log.FilePath;
                log.Append(new LogEntry { Kind = "finish" });
                log.Append(new LogEntry { Kind = "note", Text = "last" });
            }
            var entries = ExecutionLog.Load(path, out var problems);
            Assert.Empty(problems);
            Assert.Equal("last", entries[^1].Text);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Ranking_multi_field_matches_keeps_the_same_scores_across_result_limits()
    {
        var documents = Enumerable.Range(0, 240).Select(i => new SearchDocument
        {
            Id = $"Order{i}",
            Title = i % 3 == 0 ? "Save order total" : "Save order",
            Keys = i % 4 == 0 ? "tax total" : "tax",
            Body = string.Concat(Enumerable.Repeat("customer order tax ", 1 + i % 11))
        }).ToArray();
        using var index = SegmentSearchIndex.Build(documents);
        const string query = "save order total tax customer";
        var expected = index.Search(query, 240).Hits.Take(10).ToArray();
        var actual = index.Search(query, 10).Hits;
        Assert.Equal(10, actual.Count);
        Assert.Equal(expected.Select(h => (h.Document.Id, h.Score)), actual.Select(h => (h.Document.Id, h.Score)));
    }
}
