namespace OmlCli.Tests;

// The self-tests this project took over report every broken expectation, not only the first: a case collects its failures
// with Check and ends with Done, which fails the xUnit test with all of them.
internal sealed class Failures
{
    readonly List<string> list = [];

    public void Check(bool ok, string what) { if (!ok) list.Add(what); }

    public void Add(string what) => list.Add(what);

    public void AddRange(IEnumerable<string> what) => list.AddRange(what);

    // A step that may throw: the exception is a failure of that step, and the case goes on.
    public void Try(string what, Action step)
    {
        try { step(); }
        catch (Exception e) { list.Add($"{what}: {e.GetType().Name} {e.Message}"); }
    }

    public void Done() => Assert.True(list.Count == 0, string.Join(Environment.NewLine, list.Select(f => "FAIL " + f)));
}
