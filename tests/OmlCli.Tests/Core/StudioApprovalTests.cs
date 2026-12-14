using StudioClient = OmlCli.Core.StudioLink.Studio;

namespace OmlCli.Tests.Core;

// The approval wording and state of the oml-cli session token: strings and a flag, no Service Studio call.
public class StudioApprovalTests
{
    [Fact]
    public void Needed_line_names_the_dialog_the_click_and_the_wait()
    {
        var line = StudioClient.ApprovalNeededLine(TimeSpan.FromMinutes(5));
        Assert.Contains("Approve dialog for 'oml-cli'", line);
        Assert.Contains("person must click Approve", line);
        Assert.Contains("5 minutes", line);
    }

    [Fact]
    public void Failure_says_click_approve_and_run_again()
    {
        var text = StudioClient.ApprovalFailure("The user did not approve a session token for this agent.");
        Assert.StartsWith("Service Studio did not approve oml-cli: The user did not approve", text);
        Assert.Contains("Click Approve on the 'oml-cli' dialog in Service Studio, then run the same command again.", text);
        Assert.Contains("approve a session token for this agent. Click", text);
        Assert.Contains("boom. Click", StudioClient.ApprovalFailure("boom"));
    }

    [Fact]
    public void Publish_approval_follows_the_cached_token()
    {
        Assert.Equal("approved", StudioClient.PublishApproval(true));
        Assert.Equal("needed", StudioClient.PublishApproval(false));
    }
}
