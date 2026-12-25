using OmlCli.ShellFilter;

namespace OmlCli.Tests.ShellFilter;

public sealed class ShellFilterTests
{
    [Fact]
    public void Strips_ansi_and_progress_bar_frames()
    {
        var raw = "\u001b[32mBuilding\u001b[0m\n10%\r50%\r100% done\nline1\nline1\nline1\nline1\n";
        var cleaned = AnsiAndText.StripAnsiAndProgress(raw);
        Assert.DoesNotContain("\u001b[", cleaned);
        Assert.Contains("100% done", cleaned);
        Assert.DoesNotContain("10%", cleaned);

        var dedup = AnsiAndText.DeduplicateLines(cleaned, maxRepeat: 1);
        Assert.Contains("repeated 3 more times", dedup);
    }

    [Fact]
    public void Git_status_and_push_strip_advice_and_progress_noise()
    {
        var status = """
            On branch main
            Changes not staged for commit:
              (use "git add <file>..." to update what will be committed)
              (use "git restore <file>..." to discard changes in working directory)
                modified:   src/Program.cs
            no changes added to commit (use "git add" and/or "git commit -a")
            """;
        var res = ShellFilterEngine.Compress("git", ["status"], status);
        Assert.Contains("src/Program.cs", res.Output);
        Assert.DoesNotContain("(use \"git add", res.Output);
        Assert.True(res.Output.Length < status.Length);

        var push = """
            Enumerating objects: 28, done.
            Counting objects: 100% (28/28), done.
            Compressing objects: 100% (15/15), done.
            Writing objects: 100% (15/15), 3.90 KiB, done.
            remote: Resolving deltas: 100% (13/13), done.
            To https://github.com/org/repo.git
               abc..def  main -> main
            """;
        var pushRes = ShellFilterEngine.Compress("git", ["push"], push);
        Assert.Contains("abc..def  main -> main", pushRes.Output);
        Assert.DoesNotContain("Enumerating objects", pushRes.Output);
    }

    [Fact]
    public void Git_log_compacts_multiline_commits_to_oneline()
    {
        var log = """
            commit 985533e1abcdef1234567890
            Author: Dev Name <dev@example.com>
            Date:   Fri Dec 25 15:52:00 2026 +0400

                Auto-prettify minified CSS across all authoring paths

            commit e47fc0afabcdef1234567890
            Author: Dev Name <dev@example.com>
            Date:   Fri Dec 25 14:10:00 2026 +0400

                Auto-prettify minified JavaScript and CSS
            """;
        var res = ShellFilterEngine.Compress("git", ["log"], log);
        Assert.Contains("985533e1", res.Output);
        Assert.Contains("Auto-prettify minified CSS", res.Output);
        Assert.DoesNotContain("dev@example.com", res.Output);
        Assert.True(res.Output.Length < log.Length);
    }

    [Fact]
    public void Git_diff_skips_lockfile_bodies_and_keeps_stats()
    {
        var lines = new List<string>
        {
            "diff --git a/src/app.cs b/src/app.cs",
            "--- a/src/app.cs",
            "+++ b/src/app.cs",
            "@@ -1 +1 @@",
            "-old",
            "+new",
            "diff --git a/package-lock.json b/package-lock.json",
            "--- a/package-lock.json",
            "+++ b/package-lock.json",
            "@@ -1,80 +1,80 @@",
        };
        for (var i = 0; i < 80; i++) lines.Add($"+  \"dep-{i}\": \"1.0.{i}\",");
        var raw = string.Join('\n', lines);
        var res = ShellFilterEngine.Compress("git", ["diff"], raw);
        Assert.Contains("+new", res.Output);
        Assert.Contains("skipped lock/min files: package-lock.json (+80/-0)", res.Output);
        Assert.DoesNotContain("dep-42", res.Output);
    }

    [Fact]
    public void Dotnet_build_strips_restore_noise_and_groups_warnings()
    {
        var raw = """
              Determining projects to restore...
              All projects are up-to-date for restore.
              OmlCli.Shared -> /tmp/bin/OmlCli.Shared.dll
              OmlCli.Core -> /tmp/bin/OmlCli.Core.dll
            /src/A.cs(10,5): warning CS8600: Converting null literal to non-nullable type.
            /src/B.cs(20,5): warning CS8600: Converting null literal to non-nullable type.
            /src/C.cs(30,5): error CS0103: The name 'foo' does not exist in the current context.
            Build FAILED.
                2 Warning(s)
                1 Error(s)
            """;
        var res = ShellFilterEngine.Compress("dotnet", ["build"], raw);
        Assert.DoesNotContain("Determining projects to restore", res.Output);
        Assert.Contains("error CS0103", res.Output);
        Assert.Contains("[CS8600 ×2]", res.Output);
        Assert.Contains("Build FAILED.", res.Output);
    }

    [Fact]
    public void Env_masks_secret_values()
    {
        var raw = "PATH=/usr/bin\nAPI_KEY=supersecretvalue123\nDB_PASSWORD=topsecret\nHOME=/Users/dev\n";
        var res = ShellFilterEngine.Compress("env", [], raw);
        Assert.DoesNotContain("supersecretvalue123", res.Output);
        Assert.DoesNotContain("topsecret", res.Output);
        Assert.Contains("API_KEY=***", res.Output);
        Assert.Contains("DB_PASSWORD=***", res.Output);
        Assert.Contains("HOME=/Users/dev", res.Output);
    }

    [Fact]
    public void Never_worse_contract_returns_cleaned_when_filter_cannot_shrink()
    {
        var tiny = "hello world";
        var res = ShellFilterEngine.Compress("ls", [], tiny);
        Assert.Equal(tiny, res.Output);
        Assert.False(res.UsedFallback);
    }

    [Fact]
    public void Find_grep_js_and_docker_filters_compress_and_keep_signal()
    {
        var findRaw = string.Join('\n', Enumerable.Range(0, 40).Select(i => $"src/Core/File{i}.cs"));
        var findRes = ShellFilterEngine.Compress("find", [], findRaw);
        Assert.Contains("src/Core/ (40):", findRes.Output);

        var grepRaw = string.Join('\n', Enumerable.Range(0, 30).Select(i => $"src/a.cs:{i}:match text here with value {i}"));
        var grepRes = ShellFilterEngine.Compress("rg", [], grepRaw);
        Assert.Contains("src/a.cs (30):", grepRes.Output);
        Assert.Contains("30 matches in 1 files", grepRes.Output);

        var tscRaw = string.Join('\n', Enumerable.Range(0, 30).Select(i => $"src/f{i}.ts(1,1): error TS2322: Type mismatch {i}"));
        var tscRes = ShellFilterEngine.Compress("tsc", [], tscRaw);
        Assert.Contains("[TS2322 ×30]", tscRes.Output);

        var dockerRaw = string.Join('\n', Enumerable.Range(0, 20).Select(_ => "INFO healthcheck ok")) + "\nERROR database unreachable\n";
        var dockerRes = ShellFilterEngine.Compress("docker", ["logs"], dockerRaw);
        Assert.Contains("ERROR database unreachable", dockerRes.Output);
        Assert.Contains("repeated", dockerRes.Output);
    }
}
