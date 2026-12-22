using System.Text;
using OmlCodeMode.Records;
using OmlDoc;
using OmlMemory.Compression;
using OmlMemory.Engine;
using OmlMemory.Models;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Semantic;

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
    public void Diversity_remembers_earlier_picks_and_breaks_ties_in_input_order()
    {
        var input = Recall(Hit(Fact(1, "amber copper")), Hit(Fact(2, "amber copper red")),
            Hit(Fact(3, "bronze gold")), Hit(Fact(4, "amber silver")), Hit(Fact(5, "amber copper")),
            Hit(Fact(6, "amber iron")));
        var packed = MemoryContextCompressor.Pack(input);
        Assert.Equal(new[] { 1, 5, 3, 4, 6, 2 }, packed.CitedSeqs);
    }

    [Fact]
    public void Filtered_count_respects_kind_scope_exclusions_and_time_before_limiting_hits()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var engine = OmlMemoryEngine.Init(folder.FullName, new MemoryOptions());
            var now = DateTime.UtcNow;
            engine.Add("Shipment timing policy", kind: MemoryKinds.Decision);
            engine.Add("Shipment queue", scope: "Orders", kind: MemoryKinds.Decision);
            engine.Add("Shipment warehouse", scope: "Billing", kind: MemoryKinds.Decision);
            engine.Add("Shipment invoice", scope: "Orders");
            var excluded = engine.Add("Shipment route", scope: "Orders", kind: MemoryKinds.Decision).Record;
            engine.Add("Shipment migration", scope: "Orders", kind: MemoryKinds.Decision, validFrom: now.AddDays(1));
            MemoryRecallResult Query(string? scope, bool exact, DateTime at) =>
                engine.RecallFiltered("shipment", scope, MemoryKinds.Decision, 1, exact, new HashSet<int> { excluded.Seq }, at);
            var all = Query(null, false, now);
            Assert.Single(all.Hits);
            Assert.Equal(3, all.TotalSearched);
            Assert.Equal(2, Query("Orders", false, now).TotalSearched);
            Assert.Equal(1, Query("Orders", true, now).TotalSearched);
            Assert.Equal(0, Query("Returns", true, now).TotalSearched);
            Assert.Equal(4, Query(null, false, now.AddDays(2)).TotalSearched);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scoped_recall_includes_global_records_and_reflects_writes(bool indexed)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var options = new MemoryOptions();
            if (indexed) options = options with { SearchOptions = new SearchOptions { Embedder = new TiedEmbedder() } };
            using var engine = OmlMemoryEngine.Init(folder.FullName, options);
            var global = engine.Add("Shipment timing policy").Record;
            engine.Add("Shipment warehouse", scope: "Billing");
            Assert.Equal(global.Seq, Assert.Single(engine.Recall("shipment", "Orders").Hits).Record.Seq);
            var local = engine.Add("Shipment queue", scope: "Orders", kind: MemoryKinds.Decision).Record;
            var result = engine.Recall("shipment", "Orders", MemoryKinds.Decision);
            Assert.Equal(2, result.TotalSearched);
            Assert.Equal(local.Seq, Assert.Single(result.Hits).Record.Seq);
            engine.Retract(local.Seq, "Queue retired");
            Assert.Equal(global.Seq, Assert.Single(engine.Recall("shipment", "Orders").Hits).Record.Seq);
        }
        finally { folder.Delete(recursive: true); }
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
    public void Filtered_parallel_search_preserves_serial_scores_and_order()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var docs = Enumerable.Range(0, 10000).Select(i => new SearchDocument
            {
                Id = i.ToString(), Title = $"Order {i}",
                Body = "customer account policy billing shipment status " +
                    (i % 3 == 0 ? "approval" : "refund") + (i % 5 == 0 ? " pending" : "")
            }).ToArray();
            var opts = new SearchOptions { Fusion = HybridFusion.Rrf, Embedder = new TiedEmbedder() };
            using var one = IncrementalSearchStore.OpenOrCreate(Path.Combine(root.FullName, "serial"),
                opts with { SingleThreadSearch = true });
            using var many = IncrementalSearchStore.OpenOrCreate(Path.Combine(root.FullName, "parallel"), opts);
            foreach (var store in new[] { one, many })
            {
                store.BulkUpsert(docs);
                store.Flush();
                store.Upsert(new SearchDocument { Id = "10001", Title = "Pending edit" });
            }
            foreach (int limit in new[] { 0, 1, 30, 31, 100 })
            {
                var scope = new SearchScope { IdFilter = id => int.Parse(id) % 100 < limit };
                const string query = "policy approval refund pending shipment customer billing order account";
                var expected = one.Search(query, scope, 100);
                var actual = many.Search(query, scope, 100);
                Assert.Equal(expected.Hits.Select(h => (h.Document.Id, h.Score)),
                    actual.Hits.Select(h => (h.Document.Id, h.Score)));
                Assert.All(actual.Hits, h => Assert.True(scope.IdFilter(h.Document.Id)));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Embedded_scope_cache_survives_reopen_and_rejects_stale_results()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var options = new MemoryOptions { SearchOptions = new SearchOptions { Embedder = new TiedEmbedder() } };
            int first;
            using (var engine = OmlMemoryEngine.Init(root.FullName, options))
            {
                for (var i = 0; i < 132; i++) engine.Add($"Warehouse {i} shipping policy", scope: "Orders");
                first = engine.Recall("Warehouse shipping", "Orders").Hits[0].Record.Seq;
            }
            Assert.Contains(root.GetFiles("*.seg", SearchOption.AllDirectories),
                f => f.Directory?.Name == "scoped");
            using var reopened = OmlMemoryEngine.Open(root.FullName, options);
            Assert.Equal(first, reopened.Recall("Warehouse shipping", "Orders").Hits[0].Record.Seq);
            reopened.Retract(first, "Warehouse closed");
            Assert.DoesNotContain(reopened.Recall("Warehouse shipping", "Orders").Hits, h => h.Record.Seq == first);
        }
        finally { root.Delete(true); }
    }

    sealed class TiedEmbedder : ITextEmbedder
    {
        public string ModelId => "tied";
        public int Dimensions => 16;
        public void Dispose() { }
        public void Embed(ReadOnlySpan<char> text, Span<float> destination) => destination.Fill(0.25f);
        public void EmbedBatch(IReadOnlyList<string> texts, float[] destinationFlat, int maxDegreeOfParallelism)
            => destinationFlat.AsSpan().Fill(0.25f);
    }

    [Fact]
    public void Filtered_linear_fusion_keeps_semantic_only_hits_and_resolves_ties()
    {
        var docs = new[] { "b", "a", "d", "c" }.Select(id => new SearchDocument
        {
            Id = id,
            Title = id is "a" or "b" ? "Shipment queue" : "Order history"
        }).ToArray();
        using var index = SegmentSearchIndex.Build(docs, new SearchOptions
        {
            Hybrid = true,
            Fusion = HybridFusion.Linear,
            Embedder = new TiedEmbedder()
        });
        var filter = new SearchScope { IdFilter = id => id != "d" };
        var hits = index.Search("shipment", filter, 10).Hits;
        Assert.Equal(new[] { "a", "b", "c" }, hits.Select(h => h.Document.Id));
        Assert.Equal(hits[0].Score, hits[1].Score);
        Assert.Equal(new[] { "a", "b", "c" },
            index.Search("unmatched", filter, 10).Hits.Select(h => h.Document.Id));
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
