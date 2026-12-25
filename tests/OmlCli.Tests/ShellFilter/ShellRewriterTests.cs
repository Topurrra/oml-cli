using OmlCli.ShellFilter;

namespace OmlCli.Tests.ShellFilter;

public sealed class ShellRewriterTests
{
    const string Oml = "/usr/local/bin/oml";

    [Theory]
    [InlineData("git status", "/usr/local/bin/oml exec -- git status")]
    [InlineData("ls -la", "/usr/local/bin/oml exec -- ls -la")]
    [InlineData("dotnet build src/App.csproj -c Release", "/usr/local/bin/oml exec -- dotnet build src/App.csproj -c Release")]
    [InlineData("npm test", "/usr/local/bin/oml exec -- npm test")]
    [InlineData("docker ps", "/usr/local/bin/oml exec -- docker ps")]
    [InlineData("/usr/bin/grep -rn foo src/", "/usr/local/bin/oml exec -- /usr/bin/grep -rn foo src/")]
    [InlineData("FOO=1 git log -10", "FOO=1 /usr/local/bin/oml exec -- git log -10")]
    [InlineData("git status > out.txt", "/usr/local/bin/oml exec -- git status > out.txt")]
    [InlineData("git status && npm test", "/usr/local/bin/oml exec -- git status && /usr/local/bin/oml exec -- npm test")]
    [InlineData("cat README.md", "/usr/local/bin/oml exec -- cat README.md")]
    public void Rewrites_supported_shell_commands(string input, string expected)
    {
        var r = ShellRewriter.TryRewrite(input, Oml);
        Assert.NotNull(r);
        Assert.Equal("shell", r!.Kind);
        Assert.Equal(expected, r.Rewritten);
    }

    [Theory]
    [InlineData("oml inspect App.oml")]
    [InlineData("oml exec -- git status")]
    [InlineData("sudo git status")]
    [InlineData("git status | head -5")]
    [InlineData("cat *.cs")]
    [InlineData("cat a.txt b.txt")]
    [InlineData("cat <<EOF\nhello\nEOF")]
    [InlineData("vim README.md")]
    [InlineData("echo hello")]
    public void Skips_unsafe_or_already_wrapped_commands(string input)
    {
        Assert.Null(ShellRewriter.TryRewrite(input, Oml));
    }

    [Fact]
    public void Rewrites_raw_big_doc_reads_to_indexed_oml_commands()
    {
        var cmd = ShellRewriter.TryRewrite("cat skill/reference/commands.md", Oml);
        Assert.NotNull(cmd);
        Assert.Equal("bigdoc", cmd!.Kind);
        Assert.Equal($"{Oml} doc commands", cmd.Rewritten);
        Assert.True(cmd.EstimatedRawBytes > 100_000);

        var spec = ShellRewriter.TryRewrite("Get-Content C:\\proj\\skill\\reference\\spec.md", Oml);
        Assert.NotNull(spec);
        Assert.Equal($"{Oml} spec", spec!.Rewritten);

        // With line limit, don't rewrite as bigdoc.
        var limited = ShellRewriter.TryRewrite("cat skill/reference/commands.md | head -40", Oml);
        Assert.Null(limited);
    }
}
