namespace OmlCli.CodeHost;

// search, describe, prompt, instructions, config (see Host.Ported.cs). Not yet ported: null sends them to the Python host.
internal sealed partial class Host
{
    int? CmdSearch(List<string> rest, bool json) => null;
    int? CmdDescribe(List<string> rest, bool json) => null;
    int? CmdPrompt(List<string> rest, bool json) => null;
    int? CmdInstructions(List<string> rest, bool json) => null;
    int? CmdConfig(List<string> rest, bool json) => null;
}
