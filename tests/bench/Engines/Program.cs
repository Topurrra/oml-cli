using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OmlDoc;
using OmlMemory.Adapters.OutSystems;
using OmlMemory.Engine;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Semantic;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var root = Directory.CreateTempSubdirectory();
try
{
    using var vectors = new FixtureVectors();
    var opts = new SearchOptions { Embedder = vectors, Fusion = HybridFusion.Rrf };
    using (var store = IncrementalSearchStore.OpenOrCreate(Path.Combine(root.FullName, "search"), opts))
    {
        var docs = Enumerable.Range(0, 50000).Select(i => new SearchDocument
        {
            Id = i.ToString(), Title = "Order processing " + i,
            Body = "approval customer status billing account payment review invoice process workflow " +
                "merchant request amount refund tax reason form required order shipment product " + i % 17
        }).ToArray();
        store.BulkUpsert(docs);
        store.Flush();
        // A pending edit exercises the merged store path used after incremental changes.
        store.Upsert(new SearchDocument { Id = "50001", Title = "Pending edit" });
        const string query = "customer order shipment invoice processing request billing status account " +
            "reason refund form payment approval amount workflow merchant required review product";
        foreach (var keyed in new[] { false, true })
        {
            var scope = new SearchScope { IdFilter = id => int.Parse(id) % 10 == 0, IdFilterKey = keyed ? "orders" : null };
            Measure(keyed ? "search-keyed" : "search", () => string.Join(",",
                store.Search(query, scope).Hits.Select(h => h.Document.Id + "=" + h.Score.ToString("R"))));
        }
    }

    foreach (var embedded in new[] { false, true })
    {
        var name = embedded ? "embedded" : "domain";
        var options = embedded ? new MemoryOptions { SearchOptions = opts } : OutSystemsMemoryOptions.Create();
        using var memory = OmlMemoryEngine.Init(root.CreateSubdirectory(name).FullName, options with { EnableGraphRecall = false });
        for (int i = 0; i < 360; i++)
            memory.Add($"Order policy {i} needs review by group {i % 17}", scope: "M" + i % 12);
        Measure(name, () => string.Join(",", Enumerable.Range(0, 12)
            .Select(i => memory.Recall("order review", "M" + i).Hits[0].Record.Seq)));
    }

    var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Invoice,Order,Customer,Amount,Refund,Total\n", 16000)));
    foreach (var format in new[] { Format.Markdown, Format.Csv })
        Measure(format.ToString(), () => Converter.ToMarkdownBytes(input, format));
}
finally { root.Delete(true); }

static void Measure(string name, Func<string> run)
{
    var expected = run();
    var elapsed = new double[31];
    for (int i = 0; i < elapsed.Length; i++)
    {
        long start = Stopwatch.GetTimestamp();
        var actual = run();
        elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (actual != expected) throw new InvalidOperationException($"Unstable output for {name}");
    }
    Array.Sort(elapsed);
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    Console.WriteLine($"{name} {elapsed[elapsed.Length / 2]:F4} {hash}");
}

// Deterministic vectors isolate indexing and ranking from model inference.
sealed class FixtureVectors : ITextEmbedder
{
    public string ModelId => "fixture";
    public int Dimensions => 32;
    public void Embed(ReadOnlySpan<char> text, Span<float> destination)
    {
        destination.Clear();
        destination[text.Length % Dimensions] = 1;
    }
    public void EmbedBatch(IReadOnlyList<string> texts, float[] destinationFlat, int maxDegreeOfParallelism = -1)
    {
        for (int i = 0; i < texts.Count; i++)
            Embed(texts[i], destinationFlat.AsSpan(i * Dimensions, Dimensions));
    }
    public void Dispose() { }
}
