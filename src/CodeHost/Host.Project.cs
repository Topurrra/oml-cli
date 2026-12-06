namespace OmlCli.CodeHost;

// doctor, init, prune, snippet (see Host.Ported.cs). Not yet ported: null sends them to the Python host.
internal sealed partial class Host
{
    static int? CmdInit(List<string> rest, bool json, string home, string codemode, string configPath) => null;
    int? CmdDoctor(List<string> rest, bool json) => null;
    int? CmdPrune(List<string> rest, bool json) => null;
    int? CmdSnippet(List<string> rest, bool json) => null;
}
