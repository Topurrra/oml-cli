using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared;
using OmlCli.Shared.Search;

namespace OmlCli.Tests.ReadStoreTests;

// The read store (src/Shared/Search/ReadStore.cs): the file format, the keys, and when a stored answer is fresh. It is plain
// files, so it runs here with a stand-in module file and a stand-in Service Studio folder; `oml store build` and the
// writers in Core (ReadStoreBuild) need a loaded module and are checked by tests/store-check.ps1.
[Collection("ProjectConfigState")]
public class ReadStoreTests
{
    // LOCALAPPDATA points at a scratch folder (Locations.Store is under it), with a module file and a Service Studio folder.
    sealed class StoreFixture : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "oml-tests-store-" + Guid.NewGuid().ToString("N")[..12]);
        readonly string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        readonly TextWriter console = Console.Out;
        public string Module { get; }
        public string StudioDir { get; }

        public StoreFixture(string content = "module bytes")
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", root);
            StudioDir = Path.Combine(root, "studio");
            Directory.CreateDirectory(StudioDir);
            Module = Path.Combine(root, "modules", "Orders.oml");
            Directory.CreateDirectory(Path.GetDirectoryName(Module)!);
            File.WriteAllText(Module, content);
        }

        public string AddModule(string name, string content = "other bytes")
        {
            var path = Path.Combine(root, "modules", name);
            File.WriteAllText(path, content);
            return path;
        }

        public ReadStore.Stamp StampOf(string? module = null) =>
            new(new FileInfo(module ?? Module).Length, new FileInfo(module ?? Module).LastWriteTimeUtc.Ticks, ReadStore.Sha256(module ?? Module));

        public void WriteDescribed(string? module = null, params ReadStore.Described[] answers)
        {
            module ??= Module;
            ReadStore.Write(module, ReadStore.Producer(StudioDir), StampOf(module), Path.GetFileNameWithoutExtension(module), answers, null);
        }

        public void WriteFind(string? module = null, params ReadStore.FindDoc[] docs)
        {
            module ??= Module;
            ReadStore.Write(module, ReadStore.Producer(StudioDir), StampOf(module), Path.GetFileNameWithoutExtension(module), [], docs);
        }

        public (int? Code, string Text) Serve(params string[] args)
        {
            var writer = new StringWriter();
            Console.SetOut(writer);
            try { return (ReadStore.Serve(args, StudioDir), writer.ToString().Trim()); }
            finally { Console.SetOut(console); }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", localAppData);
            Console.SetOut(console);
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static ReadStore.Described Answer(string json, params string[] aliases) => new(aliases, json);

    static ReadStore.FindDoc Doc(string key, string title, string body = "", string[]? names = null, string? path = null) =>
        new(key, "Entity", title, "", body, names ?? [title], path);

    // ---- keys and the producer stamp

    [Fact]
    public void A_stores_file_name_is_16_hex_characters_and_the_part()
    {
        using var s = new StoreFixture();
        var d = ReadStore.FileFor(s.Module, ReadStore.DescribePart);
        var f = ReadStore.FileFor(s.Module, ReadStore.FindPart);
        Assert.Matches("^[0-9a-f]{16}\\.d\\.oms$", Path.GetFileName(d));
        Assert.Matches("^[0-9a-f]{16}\\.f\\.oms$", Path.GetFileName(f));
        Assert.Equal(Path.GetFileName(d)[..16], Path.GetFileName(f)[..16]);
        Assert.Equal(ReadStore.Root, Path.GetDirectoryName(d));
    }

    [Fact]
    public void The_key_is_the_full_path_ignoring_case_and_differs_between_modules()
    {
        using var s = new StoreFixture();
        var same = ReadStore.FileFor(s.Module.ToUpperInvariant(), ReadStore.DescribePart);
        Assert.Equal(ReadStore.FileFor(s.Module, ReadStore.DescribePart), same);
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, s.Module);
        Assert.Equal(ReadStore.FileFor(s.Module, ReadStore.DescribePart), ReadStore.FileFor(relative, ReadStore.DescribePart));
        Assert.NotEqual(ReadStore.FileFor(s.Module, ReadStore.DescribePart), ReadStore.FileFor(s.AddModule("Other.oml"), ReadStore.DescribePart));
    }

    [Fact]
    public void The_producer_stamp_names_the_format_and_changes_when_the_model_assembly_does()
    {
        using var s = new StoreFixture();
        var before = ReadStore.Producer(s.StudioDir);
        Assert.StartsWith(ReadStore.Format + "|", before);
        Assert.EndsWith("|none", before);
        File.WriteAllText(Path.Combine(s.StudioDir, "OutSystems.Model.V1.dll"), "a model");
        var after = ReadStore.Producer(s.StudioDir);
        Assert.NotEqual(before, after);
        Assert.DoesNotContain("none", after.Split('|')[^1]);
        File.WriteAllText(Path.Combine(s.StudioDir, "OutSystems.Model.V1.dll"), "another model, longer");
        Assert.NotEqual(after, ReadStore.Producer(s.StudioDir));
    }

    [Fact]
    public void Sha256_is_the_lower_case_hex_of_the_bytes()
    {
        using var s = new StoreFixture("abc");
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ReadStore.Sha256(s.Module));
    }

    // ---- write, open, read

    [Fact]
    public void A_describe_store_gives_back_each_answer_under_each_of_its_names()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer","kind":"Entity"}""", "Customer", "customer"), Answer("""{"name":"Order"}""", "Order"));
        var entry = ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart);
        var f = new Failures();
        f.Check(entry is not null, "a fresh store opens");
        f.Check(entry?.Module == "Orders", "module name");
        f.Check(entry?.Describe("Customer")?["kind"]?.ToString() == "Entity", "answer by name");
        f.Check(entry?.Describe("customer")?["name"]?.ToString() == "Customer", "answer by its other name");
        f.Check(entry?.Describe("Order")?["name"]?.ToString() == "Order", "second answer");
        f.Check(entry?.Describe("Nope") is null, "a name that is not stored is read live");
        f.Check(entry?.Aliases().Order(StringComparer.Ordinal).SequenceEqual(["Customer", "Order", "customer"]) == true, "aliases: " + string.Join(",", entry?.Aliases() ?? []));
        f.Check(entry?.AllDescribed().Count == 2, "all answers");
        f.Check(entry?.HasFind == false, "no find part in a describe store");
        f.Done();
    }

    [Fact]
    public void A_store_for_a_module_with_no_store_does_not_open()
    {
        using var s = new StoreFixture();
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
        Assert.Null(ReadStore.Open(Path.Combine(Path.GetDirectoryName(s.Module)!, "Missing.oml"), s.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_is_stale_when_the_module_bytes_change()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("{}", "X"));
        Assert.NotNull(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
        File.WriteAllText(s.Module, "module bytes, longer now");
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_is_stale_when_only_the_write_time_changes()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("{}", "X"));
        File.SetLastWriteTimeUtc(s.Module, File.GetLastWriteTimeUtc(s.Module).AddMinutes(5));
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_is_stale_when_other_bytes_of_the_same_size_have_the_old_write_time_put_back()
    {
        using var s = new StoreFixture("aaaa");
        s.WriteDescribed(null, Answer("{}", "X"));
        var time = File.GetLastWriteTimeUtc(s.Module);
        File.WriteAllText(s.Module, "bbbb");
        File.SetLastWriteTimeUtc(s.Module, time);
        Assert.Equal(4, new FileInfo(s.Module).Length);
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_is_stale_when_the_model_assembly_or_the_format_stamp_differs()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("{}", "X"));
        File.WriteAllText(Path.Combine(s.StudioDir, "OutSystems.Model.V1.dll"), "a model");
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
        using var other = new StoreFixture();
        other.WriteDescribed(null, Answer("{}", "X"));
        Assert.NotNull(ReadStore.Open(other.Module, other.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_written_for_another_file_is_not_used_for_this_one()
    {
        using var s = new StoreFixture();
        var other = s.AddModule("Other.oml");
        s.WriteDescribed(other, Answer("{}", "X"));
        File.Copy(ReadStore.FileFor(other, ReadStore.DescribePart), ReadStore.FileFor(s.Module, ReadStore.DescribePart));
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart));
    }

    [Fact]
    public void A_store_that_is_cut_short_garbled_or_empty_is_not_used()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer"}""", "Customer"));
        var path = ReadStore.FileFor(s.Module, ReadStore.DescribePart);
        var whole = File.ReadAllBytes(path);
        var f = new Failures();

        File.WriteAllBytes(path, whole[..^5]);
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "answers cut short");
        File.WriteAllBytes(path, whole[..20]);
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "header cut short");
        File.WriteAllBytes(path, []);
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "empty file");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("NOTASTORE\n0000000010\n{}"));
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "wrong magic");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("OMLSTORE\nnotanumber\n{}"));
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "length that is not a number");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("OMLSTORE\n0000000007\nnotjson"));
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "header that is not JSON");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("OMLSTORE\n0000000002\n[]"));
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is null, "header that is not an object");
        File.WriteAllBytes(path, whole);
        f.Check(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart) is not null, "the whole file opens again");
        f.Done();
    }

    [Fact]
    public void A_store_with_a_blob_that_runs_past_the_end_reads_that_answer_as_not_stored()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"a":1}""", "A"), Answer("""{"b":2}""", "B"));
        var path = ReadStore.FileFor(s.Module, ReadStore.DescribePart);
        var entry = ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart)!;
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^3]);
        Assert.Null(entry.Describe("B"));
        Assert.Equal(1, (int)entry.Describe("A")!["a"]!);
    }

    [Fact]
    public void Writing_replaces_the_old_store_whole_and_leaves_no_temporary_file()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"v":1}""", "X"));
        s.WriteDescribed(null, Answer("""{"v":2}""", "X"));
        Assert.Equal(2, (int)ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart)!.Describe("X")!["v"]!);
        Assert.Empty(Directory.GetFiles(ReadStore.Root, "*.tmp"));
    }

    [Fact]
    public void Write_returns_the_size_of_the_file_it_wrote()
    {
        using var s = new StoreFixture();
        var size = ReadStore.Write(s.Module, ReadStore.Producer(s.StudioDir), s.StampOf(), "Orders", [Answer("{}", "X")], null);
        Assert.Equal(new FileInfo(ReadStore.FileFor(s.Module, ReadStore.DescribePart)).Length, size);
    }

    // ---- adding answers one by one

    [Fact]
    public void Added_answers_join_the_stored_ones_and_a_name_already_stored_keeps_its_answer()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"v":"old"}""", "X"));
        ReadStore.AddDescribed(s.Module, s.StudioDir, s.StampOf(), "Orders", [Answer("""{"v":"new"}""", "X"), Answer("""{"v":"y"}""", "Y", "X")]);
        var entry = ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart)!;
        Assert.Equal("old", entry.Describe("X")!["v"]!.ToString());
        Assert.Equal("y", entry.Describe("Y")!["v"]!.ToString());
    }

    [Fact]
    public void Added_answers_for_other_module_bytes_start_a_new_store()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"v":"old"}""", "X"));
        File.WriteAllText(s.Module, "changed bytes");
        ReadStore.AddDescribed(s.Module, s.StudioDir, s.StampOf(), "Orders", [Answer("""{"v":"fresh"}""", "Z")]);
        var entry = ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart)!;
        Assert.Null(entry.Describe("X"));
        Assert.Equal("fresh", entry.Describe("Z")!["v"]!.ToString());
    }

    [Fact]
    public void Adding_nothing_writes_nothing()
    {
        using var s = new StoreFixture();
        ReadStore.AddDescribed(s.Module, s.StudioDir, s.StampOf(), "Orders", []);
        Assert.False(File.Exists(ReadStore.FileFor(s.Module, ReadStore.DescribePart)));
    }

    // ---- find --text documents

    [Fact]
    public void A_find_store_gives_back_the_documents_with_their_paths()
    {
        using var s = new StoreFixture();
        s.WriteFind(null, Doc("e1", "Customer", "the customer entity", ["Customer", "Cust"], "Data/Entities/Customer"), Doc("e2", "Order"));
        var entry = ReadStore.Open(s.Module, s.StudioDir, ReadStore.FindPart)!;
        Assert.True(entry.HasFind);
        var find = entry.Find()!;
        var f = new Failures();
        f.Check(find.Module == "Orders", "module");
        f.Check(find.PathOf("e1") == "Data/Entities/Customer" && find.PathOf("e2") is null && find.PathOf("zz") is null, "paths");
        var docs = find.Documents("m:");
        f.Check(docs.Select(d => d.Id).SequenceEqual(["m:e1", "m:e2"]), "ids are prefixed");
        f.Check(docs[0].Title == "Customer" && docs[0].Body == "the customer entity" && docs[0].Names.SequenceEqual(["Customer", "Cust"]) && docs[0].Kind == "Entity", "fields");
        var paths = find.Paths([("e1", "Customer"), ("zz", "Nothing")]);
        f.Check(paths.Count == 1 && paths["e1"] == "Data/Entities/Customer", "paths of hits: only the stored ones are found");
        f.Done();
    }

    [Fact]
    public void A_describe_store_has_no_find_part_and_the_other_way_round()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("{}", "X"));
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.DescribePart)!.Find());
        s.WriteFind(null, Doc("e1", "Customer"));
        Assert.Null(ReadStore.Open(s.Module, s.StudioDir, ReadStore.FindPart)!.Describe("X"));
    }

    // ---- serving

    [Fact]
    public void Describe_is_answered_from_the_store_for_one_name_or_several()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer"}""", "Customer"), Answer("""{"name":"Order"}""", "Order"));
        var f = new Failures();
        f.Check(ReadStore.DescribeAnswer(["describe", s.Module, "Customer"], s.StudioDir)?["name"]?.ToString() == "Customer", "one name is the answer itself");
        f.Check(ReadStore.DescribeAnswer(["describe", s.Module, "Customer", "Order"], s.StudioDir) is JsonArray { Count: 2 }, "several names are an array");
        f.Check(ReadStore.DescribeAnswer(["describe", s.Module, "Customer", "--depth", "1"], s.StudioDir) is not null, "depth 1 is what the store holds");
        f.Done();
    }

    [Theory]
    [InlineData("describe", "MODULE", "Customer", "Missing")]
    [InlineData("describe", "MODULE", "Customer", "--depth", "2")]
    [InlineData("describe", "MODULE", "Customer", "--css")]
    [InlineData("describe", "MODULE", "--depth", "1")]
    [InlineData("describe", "notamodule.txt", "Customer")]
    public void Describe_is_read_live_when_the_store_cannot_answer_it(params string[] line)
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer"}""", "Customer"));
        Assert.Null(ReadStore.DescribeAnswer(line.Select(a => a == "MODULE" ? s.Module : a).ToArray(), s.StudioDir));
    }

    [Fact]
    public void Serve_prints_the_stored_answer_as_the_live_command_would()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer","kind":"Entity"}""", "Customer"));
        var (code, text) = s.Serve("describe", s.Module, "Customer");
        Assert.Equal(0, code);
        Assert.Equal(JsonOutput.Serialize(JsonNode.Parse("""{"name":"Customer","kind":"Entity"}""")!), text);
    }

    [Fact]
    public void Serve_does_nothing_for_other_commands_missing_stores_and_timings()
    {
        using var s = new StoreFixture();
        s.WriteDescribed(null, Answer("""{"name":"Customer"}""", "Customer"));
        var f = new Failures();
        f.Check(s.Serve("stats", s.Module, "x").Code is null, "another command");
        f.Check(s.Serve("describe", s.Module).Code is null, "too few arguments");
        f.Check(s.Serve("describe", s.Module, "Customer", "--timings").Code is null, "--timings is not held");
        f.Check(s.Serve("describe", s.AddModule("NoStore.oml"), "Customer").Code is null, "a module with no store");
        f.Check(s.Serve("find", s.Module, "x").Code is null, "find without --text");
        f.Done();
    }

    [Fact]
    public void Holds_looks_only_for_the_store_file()
    {
        using var s = new StoreFixture();
        var f = new Failures();
        f.Check(!ReadStore.Holds(["describe", s.Module, "X"]), "no store yet");
        s.WriteDescribed(null, Answer("{}", "X"));
        f.Check(ReadStore.Holds(["describe", s.Module, "X"]), "describe store there");
        f.Check(!ReadStore.Holds(["describe", s.Module, "X", "--timings"]), "--timings");
        f.Check(!ReadStore.Holds(["describe", "x.txt", "X"]), "not an .oml");
        f.Check(!ReadStore.Holds(["find", s.Module, "--text", "x"]), "the find part is not there yet");
        s.WriteFind(null, Doc("e1", "Customer"));
        f.Check(ReadStore.Holds(["find", s.Module, "--text", "x"]), "find store there");
        f.Check(!ReadStore.Holds(["find", s.Module, s.AddModule("Other.oml"), "--text", "x"]), "one of two modules has none");
        f.Check(!ReadStore.Holds(["find", s.Module, "x"]), "find without --text");
        f.Check(!ReadStore.Holds(["find", "--text"]), "too few arguments");
        f.Done();
    }

    [Theory]
    [InlineData("--top", "0")]
    [InlineData("--top", "51")]
    [InlineData("--top", "many")]
    [InlineData("--unknown", "x")]
    public void Find_is_read_live_for_a_call_the_store_does_not_answer(string option, string value)
    {
        using var s = new StoreFixture();
        s.WriteFind(null, Doc("e1", "Customer"));
        Assert.Null(ReadStore.FindAnswer(["find", s.Module, "--text", "customer", option, value], s.StudioDir));
    }

    [Fact]
    public void Find_is_read_live_without_a_query_a_module_a_store_or_with_a_missing_place()
    {
        using var s = new StoreFixture();
        s.WriteFind(null, Doc("e1", "Customer"));
        var f = new Failures();
        f.Check(ReadStore.FindAnswer(["find", s.Module, "--text", "  "], s.StudioDir) is null, "blank query");
        f.Check(ReadStore.FindAnswer(["find", "--text", "customer"], s.StudioDir) is null, "no module");
        f.Check(ReadStore.FindAnswer(["find", s.AddModule("NoStore.oml"), "--text", "customer"], s.StudioDir) is null, "a module with no store");
        f.Check(ReadStore.FindAnswer(["find", "--in", Path.Combine(Path.GetDirectoryName(s.Module)!, "nowhere"), "--text", "customer"], s.StudioDir) is null, "an --in that is not there");
        f.Done();
    }

    [Fact]
    public void Find_ranks_the_stored_documents_for_one_module()
    {
        using var s = new StoreFixture();
        s.WriteFind(null, Doc("e1", "Customer", "people who buy", ["Customer"], "Data/Customer"), Doc("e2", "Invoice", "a bill", ["Invoice"], "Data/Invoice"));
        var answer = ReadStore.FindAnswer(["find", s.Module, "--text", "customer"], s.StudioDir);
        Assert.NotNull(answer);
        var json = answer.ToJsonString();
        Assert.Contains("Customer", json);
        Assert.Contains("Data/Customer", json);
    }

    // ---- the size cap

    [Fact]
    public void Size_counts_the_store_files_and_Remove_deletes_both_parts()
    {
        using var s = new StoreFixture();
        Assert.Equal((0, 0L), ReadStore.Size());
        s.WriteDescribed(null, Answer("{}", "X"));
        s.WriteFind(null, Doc("e1", "Customer"));
        var (files, bytes) = ReadStore.Size();
        Assert.Equal(2, files);
        Assert.True(bytes > 0);
        ReadStore.Remove(s.Module);
        Assert.Equal(0, ReadStore.Size().files);
        ReadStore.Remove(s.Module);   // nothing left: quiet
    }

    [Fact]
    public void Past_the_most_files_the_oldest_stores_leave_and_the_one_just_written_stays()
    {
        using var s = new StoreFixture();
        var stamp = s.StampOf();
        var producer = ReadStore.Producer(s.StudioDir);
        var first = s.AddModule("first.oml", "first");
        s.WriteDescribed(first, Answer("{}", "X"));
        var firstStore = ReadStore.FileFor(first, ReadStore.DescribePart);
        File.SetLastWriteTimeUtc(firstStore, DateTime.UtcNow.AddDays(-1));
        for (var i = 0; i < ReadStore.Keep; i++)
        {
            var path = Path.Combine(ReadStore.Root, $"{i:D16}.d.oms");
            Directory.CreateDirectory(ReadStore.Root);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2).AddSeconds(i));
        }
        var last = s.AddModule("last.oml", "last");
        ReadStore.Write(last, producer, stamp, "last", [Answer("{}", "X")], null);
        Assert.True(ReadStore.Size().files <= ReadStore.Keep);
        Assert.True(File.Exists(ReadStore.FileFor(last, ReadStore.DescribePart)), "the store just written stays");
        Assert.False(File.Exists(firstStore), "the oldest store goes first");
    }
}
