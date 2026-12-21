using OmlCli.Cli;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Tests.Terminal;

// Running a command in process with its output collected (src/Shared/Terminal/ConsoleCapture.cs): everything a command may
// change on its way comes back, also when it throws. And the dashboard's executor (src/Cli/InProcessCommand.cs), which left
// JsonOutput.Pretty off after every launcher command, so a --pretty caller (oml menu explorer run --no-ui --pretty) printed
// its own answer compact.
[Collection(ProcessStateCollection.Name)]
public class ConsoleCaptureTests
{
    [Fact]
    public void Collects_both_streams_and_runs_as_json()
    {
        var (inRun, stdout, stderr) = ConsoleCapture.Run(() =>
        {
            Console.Out.Write("out");
            Console.Error.Write("err");
            return TerminalOutput.InRun;
        });
        Assert.True(inRun);
        Assert.Equal("out", stdout);
        Assert.Equal("err", stderr);
    }

    [Fact]
    public void Puts_back_what_a_command_changed_also_when_it_throws()
    {
        var (output, error, folder) = (Console.Out, Console.Error, Environment.CurrentDirectory);
        var (pretty, inRun) = (JsonOutput.Pretty, TerminalOutput.InRun);
        var scratch = Directory.CreateTempSubdirectory("oml-capture-").FullName;
        try
        {
            // macOS resolves the /var symlink when reporting the current directory.
            Directory.SetCurrentDirectory(scratch);
            var resolved = Environment.CurrentDirectory;
            Directory.SetCurrentDirectory(folder);
            JsonOutput.Pretty = true;
            TerminalOutput.InRun = false;
            Assert.Throws<InvalidOperationException>(() => ConsoleCapture.Run<int>(() =>
            {
                JsonOutput.Pretty = false;
                Assert.Equal(resolved, Environment.CurrentDirectory);
                throw new InvalidOperationException("boom");
            }, folder: scratch));
            Assert.Same(output, Console.Out);
            Assert.Same(error, Console.Error);
            Assert.Equal(folder, Environment.CurrentDirectory);
            Assert.True(JsonOutput.Pretty);
            Assert.False(TerminalOutput.InRun);
        }
        finally
        {
            (JsonOutput.Pretty, TerminalOutput.InRun) = (pretty, inRun);
            Directory.SetCurrentDirectory(folder);
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void Without_error_stderr_goes_where_it_went()
    {
        var previous = Console.Error;
        var seen = new StringWriter();
        Console.SetError(seen);
        try
        {
            var (_, _, stderr) = ConsoleCapture.Run(() => { Console.Error.Write("note"); return 0; }, error: false);
            Assert.Equal("", stderr);
            Assert.Equal("note", seen.ToString());
        }
        finally { Console.SetError(previous); }
    }

    [Fact]
    public void A_launcher_command_in_process_leaves_pretty_as_it_was()
    {
        var pretty = JsonOutput.Pretty;
        try
        {
            JsonOutput.Pretty = true;
            var result = InProcessCommand.Execute(["font"]);
            Assert.Equal(2, result.Code);
            Assert.True(JsonOutput.Pretty);
        }
        finally { JsonOutput.Pretty = pretty; }
    }
}
