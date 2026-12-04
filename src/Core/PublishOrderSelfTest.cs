using System.Text.Json.Nodes;

namespace OmlCli;

// Publish order and batch publish: pure functions and a fake publisher, so nothing here talks to Service Studio.
static class PublishOrderSelfTest
{
    public static void Run(List<string> failures)
    {
        void Expect(bool ok, string what) { if (!ok) failures.Add("PublishOrder: " + what); }
        string Join(IEnumerable<(string module, int level)> o) => string.Join(",", o.Select(x => $"{x.module}:{x.level}"));

        // Consumer to producer: App uses Core, Core uses Lib; Shared is used by App and Lib; Alone has no edge.
        string[] all = ["App", "Core", "Lib", "Shared", "Alone"];
        (string, string)[] edges = [("App", "Core"), ("Core", "Lib"), ("App", "Shared"), ("Lib", "Shared"), ("Core", "Missing"), ("App", "App")];
        var chain = PublishOrder.Compute(all, edges);
        Expect(Join(chain.order) == "Alone:0,Shared:0,Lib:1,Core:2,App:3" && chain.cycles.Count == 0, "chain: producers first, same level by name: " + Join(chain.order));
        Expect(Join(PublishOrder.Compute(all.Reverse(), edges.Reverse()).order) == Join(chain.order), "the input order does not change the result");

        // Changed set: only those modules, ordered by the full graph (App and Lib depend through the unchanged Core); levels start at 0.
        var some = PublishOrder.Compute(all, edges, new HashSet<string>(["app", "Lib"], StringComparer.OrdinalIgnoreCase));
        Expect(Join(some.order) == "Lib:0,App:1", "changed set keeps order and renumbers levels: " + Join(some.order));

        // Cycle: B and C use each other; A uses B; D is used by C. Cycle members share a level and sort by name.
        var cyclic = PublishOrder.Compute(["A", "B", "C", "D"], [("A", "B"), ("B", "C"), ("C", "B"), ("C", "D")]);
        Expect(Join(cyclic.order) == "D:0,B:1,C:1,A:2" && cyclic.cycles.Count == 1 && string.Join(",", cyclic.cycles[0]) == "B,C", "cycle: " + Join(cyclic.order));
        var oneInCycle = PublishOrder.Compute(["A", "B", "C", "D"], [("A", "B"), ("B", "C"), ("C", "B"), ("C", "D")], new HashSet<string>(["B", "A"]));
        Expect(oneInCycle.cycles.Count == 0 && Join(oneInCycle.order) == "B:0,A:1", "a cycle with one changed member is not reported");
        var twoCycles = PublishOrder.Compute(["Z1", "Z2", "A1", "A2"], [("Z1", "Z2"), ("Z2", "Z1"), ("A1", "A2"), ("A2", "A1")]);
        Expect(twoCycles.cycles.Count == 2 && twoCycles.cycles[0][0] == "A1" && Join(twoCycles.order) == "A1:0,A2:0,Z1:0,Z2:0", "cycles are sorted by name");

        // Batch publish with a fake publisher.
        var order = PublishBatch.ReadOrder("""{ "order": [ { "module": "Lib", "file": "C:/other/Lib.oml", "level": 0 }, { "module": "Core" }, { "module": "App", "file": "App.oml" } ], "cycles": [] }""");
        Expect(order.Select(i => i.module).SequenceEqual(["Lib", "Core", "App"]), "order file is read");
        foreach (var bad in new[] { "", "[]", """{ "order": [] }""", """{ "order": [ { "name": "A" } ] }""", """{ "order": [ { "module": "A" }, { "module": "a" } ] }""", "{ not json" })
            try { PublishBatch.ReadOrder(bad); failures.Add("PublishOrder: a bad order file was accepted: " + bad); } catch (CliError e) when (e.ExitCode == 2) { }

        string[] folder = [@"C:\w\Lib.oml", @"C:\w\sub\Core.oml", @"C:\w\App.oml"];
        string NameOf(string path) => Path.GetFileNameWithoutExtension(path);
        var plan = PublishBatch.Plan(order, folder, NameOf);
        Expect(plan.Select(i => i.file).SequenceEqual([folder[0], folder[1], folder[2]]) && plan[1].module == "Core", "plan: files found by name, in order, also in a subfolder");
        string Refusal(List<PublishBatch.Item> o, string[] files, Func<string, string>? nameOf = null)
        {
            try { PublishBatch.Plan(o, files, nameOf ?? NameOf); return "none"; }
            catch (CliError e) when (e.ExitCode == 2) { return e.Message; }
        }
        Expect(Refusal(order, [folder[0], folder[2]]) is { } missing && missing.Contains("Core") && missing.Contains("Nothing was published"), "plan: a module missing from the folder gives exit 2");
        Expect(Refusal(order, [.. folder, @"C:\w\x\App.oml"]).Contains("2 files named App.oml"), "plan: two files with one name are refused");
        Expect(Refusal(order, folder, p => NameOf(p) == "Core" ? "Other" : NameOf(p)).Contains("holds module Other"), "plan: the module name in the file must match");

        Expect(Refusal([new("Pkg", @"C:\wpp.oap!Pkg.oml")], folder).Contains("inside a package"), "plan: a module from a package is refused with a clear reason");
        try { PublishBatch.RefuseOpen(plan, ["Other", "Core"]); failures.Add("PublishOrder: an already open module was accepted"); }
        catch (CliError e) when (e.ExitCode == 2) { Expect(e.Message.Contains("Core") && !e.Message.Contains("Other") && e.Message.Contains("Nothing was published"), "open modules named: " + e.Message); }
        PublishBatch.RefuseOpen(plan, ["Other"]);

        var published = new List<string>();
        PublishBatch.PublishResult Fake(string file, string? failOn, bool throwOnFail = false)
        {
            published.Add(NameOf(file));
            if (NameOf(file) == failOn) return throwOnFail ? throw new CliError("Service Studio is not reachable", 2) : new(NameOf(file), false, null, JsonNode.Parse("""{ "published": false }"""));
            // A publish that succeeded can still warn (an upload Service Studio skipped; never the version-0 note, StudioGuards.VersionZeroAfter).
            return new(NameOf(file), true, NameOf(file) == "Core" ? "Service Studio skipped the upload" : null, null);
        }
        string Show(object o) => System.Text.Json.JsonSerializer.Serialize(o);

        var (okCode, okReport) = PublishBatch.Run(plan, f => Fake(f, null));
        Expect(okCode == 0 && string.Join(",", published) == "Lib,Core,App" && Show(okReport).Contains("\"published\":3") && Show(okReport).Contains("\"stoppedAt\":null") && Show(okReport).Contains("\"notRun\":[]") && Show(okReport).Contains("skipped the upload"), "batch: all succeed, in order, warnings kept: " + Show(okReport));

        published.Clear();
        var (failCode, failReport) = PublishBatch.Run(plan, f => Fake(f, "Core"));
        var failText = Show(failReport);
        Expect(failCode == 1 && string.Join(",", published) == "Lib,Core" && failText.Contains("\"stoppedAt\":\"Core\"") && failText.Contains("\"notRun\":[\"App\"]") && failText.Contains("\"published\":1") && failText.Contains("1-Click Publish"), "batch: the second fails, the third is never called: " + failText);

        // A CliError keeps its own code (2: a refusal such as the launch guard's; it read as 1, "stopped on a failure").
        published.Clear();
        var (throwCode, throwReport) = PublishBatch.Run(plan, f => Fake(f, "Lib", throwOnFail: true));
        Expect(throwCode == 2 && string.Join(",", published) == "Lib" && Show(throwReport).Contains("not reachable") && !Show(throwReport).Contains("bug in oml") && Show(throwReport).Contains("\"notRun\":[\"Core\",\"App\"]"), "batch: a publisher refusal stops the batch with its own exit code 2: " + throwCode + " " + Show(throwReport));
        var (ownCode, _) = PublishBatch.Run(plan, f => throw new CliError("refused with 3", 3));
        Expect(ownCode == 3, "batch: a CliError passes its own exit code through: " + ownCode);

        // Any other exception is an oml bug: exit 4 (CrashExit) with the type and the bug hint, the report kept (it was 1).
        published.Clear();
        var (crashCode, crashReport) = PublishBatch.Run(plan, f => NameOf(f) == "Core" ? throw new InvalidOperationException("boom") : Fake(f, null));
        Expect(crashCode == Cli.CrashExit && Show(crashReport).Contains("\"stoppedAt\":\"Core\"") && Show(crashReport).Contains("InvalidOperationException: boom") && Show(crashReport).Contains("bug in oml")
            && Show(crashReport).Contains("\"published\":1") && Show(crashReport).Contains("\"notRun\":[\"App\"]"), "batch: a crash stops the batch with exit 4 and the bug hint, and keeps the report: " + crashCode + " " + Show(crashReport));
        foreach (var (thrown, expected) in new (Exception, int)[] { (new NullReferenceException("null"), Cli.CrashExit), (new ArgumentOutOfRangeException("index"), Cli.CrashExit),
                     (new System.Reflection.TargetInvocationException(new NullReferenceException("inner")), Cli.CrashExit), (new ModelError("refused"), 2),
                     (new FileNotFoundException("gone"), 2), (new UnauthorizedAccessException("denied"), 2), (new ArgumentException("bad path"), 2),
                     (new InvalidOperationException("System modules cannot be loaded"), 2) })
        {
            var (c, report) = PublishBatch.Run(plan, f => throw thrown);
            var text = Show(report);
            Expect(c == expected && text.Contains("bug in oml") == (expected == Cli.CrashExit) && text.Contains("\"notRun\":[\"Core\",\"App\"]"), $"batch: {thrown.GetType().Name} gives exit {c}, expected {expected}: {text}");
        }

        // The same rule in oml image's catch-alls (ImageAssets.ExitCode): 2 for a path, an argument or a bad image (the
        // person fixes it), 4 with the bug hint for anything else (they were all 2).
        foreach (var (thrown, expected) in new (Exception, int)[] { (new FileNotFoundException("gone"), 2), (new IOException("exists"), 2), (new ArgumentException("--to"), 2),
                     (new InvalidDataException("cannot decode"), 2), (new System.Xml.XmlException("DTD"), 2), (new DllNotFoundException("libSkiaSharp"), 2),
                     (new NullReferenceException("null"), Cli.CrashExit), (new ArgumentOutOfRangeException("index"), Cli.CrashExit), (new InvalidOperationException("boom"), Cli.CrashExit) })
            if (ImageAssets.ExitCode(thrown) != expected) failures.Add($"ImageExit: {thrown.GetType().Name} gives exit {ImageAssets.ExitCode(thrown)}, expected {expected}");

        var wrapped = ImageAssets.Crash(new System.Reflection.TargetInvocationException(new NullReferenceException("inner text")));
        Expect(wrapped == "NullReferenceException: inner text", "ImageCrash: a wrapped crash names the inner exception: " + wrapped);

        // The launch guard's texts (StudioLaunch): a call that came through oml mcp's gated tool, whose client oml could not
        // confirm, names that reason and is never sent back to the tool; the limit's text differs for studio start and a file
        // open, and a file open never claims that a running Service Studio would take the file.
        const string gatedOffer = "through oml mcp's gated tool (the person approves it)";
        var doubt = StudioLaunch.DepthDoubt;
        foreach (var (what, text) in new[] { ("file", StudioLaunch.FileRefusalText("A.oml", null, doubt)), ("start", StudioLaunch.StartRefusalText(null, doubt)) })
            Expect(text.Contains("came through oml mcp's gated tool, but oml could not confirm") && text.Contains("more than 8 wrappers") && !text.Contains(gatedOffer), $"launch: a {what} refusal with an unconfirmed client: {text}");
        // A process read that fails once the parent is confirmed as oml mcp (fromMcp) is a doubt with the exception named, not the
        // gated offer. The fromMcp switch itself needs a real oml mcp parent and a failing Windows call, so only its text is checked.
        var caught = StudioLaunch.CaughtDoubt(new IOException("Access is denied"));
        foreach (var (what, text) in new[] { ("file", StudioLaunch.FileRefusalText("A.oml", null, caught)), ("start", StudioLaunch.StartRefusalText(null, caught)) })
            Expect(text.Contains("came through oml mcp's gated tool, but oml could not finish checking the MCP client") && text.Contains("(IOException: Access is denied)") && !text.Contains(gatedOffer), $"launch: a {what} refusal after a failed process read: {text}");
        Expect(StudioLaunch.FileRefusalText("A.oml", null, null).Contains(gatedOffer) && StudioLaunch.StartRefusalText(null, null).Contains(gatedOffer), "launch: a plain agent refusal offers oml mcp's gated tool");
        var shellText = StudioLaunch.FileRefusalText("A.oml", StudioLaunch.ShellWording("bash.exe", ["env.exe"]), null);
        Expect(shellText.Contains("started by bash.exe, a shell, not by an MCP client (through env.exe)") && !shellText.Contains(gatedOffer), "launch: a shell's refusal: " + shellText);
        var free = new DateTime(2026, 12, 4, 21, 5, 0);
        var openText = StudioLaunch.LimitText(3, free, fileOpen: true, opener: @"C:\Studio");
        var startText = StudioLaunch.LimitText(3, free, fileOpen: false, opener: null);
        Expect(openText.StartsWith("Service Studio was launched 3 times on this machine in the last 10 minutes") && openText.Contains("oml starts it again after 21:05")
            && openText.Contains(@"(C:\Studio)") && openText.Contains("open the file in Service Studio yourself") && !openText.Contains("without counting"), "launch: the limit's text for a file open: " + openText);
        var uncheckedText = StudioLaunch.LimitText(3, free, fileOpen: true, opener: null);
        Expect(uncheckedText.Contains("oml could not check which Service Studio runs") && !uncheckedText.Contains("none of the install") && !uncheckedText.Contains("unknown"), "launch: the limit's text for a file open with no install found: " + uncheckedText);
        Expect(startText.Contains("oml starts it again after 21:05") && startText.Contains("Start-menu shortcut") && !startText.Contains("open the file") && !startText.Contains("module name"), "launch: the limit's text for studio start: " + startText);

        // The person's permit (StudioPermit): every agent refusal ends with how the person allows it; a permit lasts at most 24
        // hours; HH:mm is the next time the clock shows it; a time in the past, a bad time and a far one are refused.
        var ending = StudioLaunch.PermitHint;
        Expect(ending.Contains("oml studio permit --until <HH:mm | date-time> --environment <host>") && ending.Contains("in their own terminal"), "permit: the hint: " + ending);
        foreach (var (what, text) in new[] { ("file", StudioLaunch.FileRefusalText("A.oml", null, null)), ("file after a shell", shellText), ("file with a doubt", StudioLaunch.FileRefusalText("A.oml", null, doubt)),
                     ("start", StudioLaunch.StartRefusalText(null, null)), ("start after a doubt", StudioLaunch.StartRefusalText(null, caught)), ("start with a note", StudioLaunch.StartRefusalText(null, null, "A permit for a.example.com does not cover this launch.")) })
            Expect(text.EndsWith(ending), $"permit: a {what} refusal ends with the hint: {text}");
        Expect(StudioLaunch.StartRefusalText(null, null, "NOTE-X").Contains(" NOTE-X " + ending), "permit: the note stands before the hint");
        var nowUtc = new DateTime(2026, 12, 4, 20, 0, 0, DateTimeKind.Utc);
        Expect(StudioLaunch.TryParseUntil("06:30", nowUtc, out var at, out _) && at > nowUtc && at <= nowUtc + StudioLaunch.PermitMaximum && at.ToLocalTime().ToString("HH:mm") == "06:30", "permit: HH:mm is the next 06:30");
        Expect(StudioLaunch.TryParseUntil(nowUtc.AddHours(23).ToString("o"), nowUtc, out _, out _), "permit: 23 hours ahead is allowed");
        Expect(!StudioLaunch.TryParseUntil(nowUtc.AddHours(25).ToString("o"), nowUtc, out _, out var far) && far.Contains("at most 24 hours") && far.Contains("latest --until"), "permit: 25 hours ahead is refused with the limit: " + far);
        Expect(!StudioLaunch.TryParseUntil(nowUtc.AddMinutes(-5).ToString("o"), nowUtc, out _, out var past) && past.Contains("in the past"), "permit: a past time is refused: " + past);
        foreach (var bad in new[] { "tomorrow", "25:00", "7", "12:5", "" })
            Expect(!StudioLaunch.TryParseUntil(bad, nowUtc, out _, out var why) && why.Contains("HH:mm"), $"permit: '{bad}' is refused: {why}");
        Expect(StudioLaunch.NormalizeHost(" HTTPS://Env.Example.com/path ") == "env.example.com" && StudioLaunch.NormalizeHost("a.b.c") == "a.b.c", "permit: hosts are compared without scheme, path and case");
    }
}
