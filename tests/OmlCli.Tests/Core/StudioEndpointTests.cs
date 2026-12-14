using OmlCli.Shared;
using StudioClient = OmlCli.Core.StudioLink.Studio;

namespace OmlCli.Tests.Core;

// The Studio address follows the project profile: a process that runs several commands (mcp, dashboard, warm worker)
// must not keep the endpoint, the token file or the token of the first one.
[Collection(ProcessStateCollection.Name)]
public class StudioEndpointTests
{
    [Fact]
    public void Url_token_file_and_token_follow_a_changed_profile()
    {
        var oldUrl = InternalEnv.Get(InternalEnv.StudioUrl);
        var oldPort = InternalEnv.Get(InternalEnv.StudioPort);
        var oldToken = StudioClient.token;
        try
        {
            InternalEnv.Set(InternalEnv.StudioUrl, null);
            InternalEnv.Set(InternalEnv.StudioPort, "41001");
            StudioClient.ForgetOtherServer();
            StudioClient.token = "first";
            Assert.Equal("http://127.0.0.1:41001/mcp", StudioClient.Url);
            Assert.EndsWith("studio-token-41001", StudioClient.TokenFile);
            StudioClient.ForgetOtherServer();
            Assert.Equal("first", StudioClient.token);

            InternalEnv.Set(InternalEnv.StudioPort, "41002");
            Assert.Equal("http://127.0.0.1:41002/mcp", StudioClient.Url);
            Assert.EndsWith("studio-token-41002", StudioClient.TokenFile);
            StudioClient.ForgetOtherServer();
            Assert.Null(StudioClient.token);
        }
        finally
        {
            InternalEnv.Set(InternalEnv.StudioUrl, oldUrl);
            InternalEnv.Set(InternalEnv.StudioPort, oldPort);
            StudioClient.token = oldToken;
        }
    }
}
