namespace OmlCli.CodeHost;

// demo, bench, agent (see Host.Ported.cs). Not yet ported: null sends them to the Python host.
internal sealed partial class Host
{
    static int? CmdDemo(List<string> rest, bool json, Func<string?> python) => null;
    static int? CmdBench(List<string> rest, bool json) => null;
    static int? CmdAgent(List<string> rest, bool json) => null;
}
