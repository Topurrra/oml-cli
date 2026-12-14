using OmlCli.Core.StudioLink;
using OmlCli.Shared;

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
        var oldToken = Studio.token;
        try
        {
            InternalEnv.Set(InternalEnv.StudioUrl, null);
            InternalEnv.Set(InternalEnv.StudioPort, "41001");
            Studio.ForgetOtherServer();
            Studio.token = "first";
            Assert.Equal("http://127.0.0.1:41001/mcp", Studio.Url);
            Assert.EndsWith("studio-token-41001", Studio.TokenFile);
            Studio.ForgetOtherServer();
            Assert.Equal("first", Studio.token);

            InternalEnv.Set(InternalEnv.StudioPort, "41002");
            Assert.Equal("http://127.0.0.1:41002/mcp", Studio.Url);
            Assert.EndsWith("studio-token-41002", Studio.TokenFile);
            Studio.ForgetOtherServer();
            Assert.Null(Studio.token);
        }
        finally
        {
            InternalEnv.Set(InternalEnv.StudioUrl, oldUrl);
            InternalEnv.Set(InternalEnv.StudioPort, oldPort);
            Studio.token = oldToken;
        }
    }
}
