using OmlCli.Core.StudioLink;
using OmlCli.Shared;
namespace OmlCli.Tests.WithStudio;

// Service Studio's own ownership predicates (StudioPredicates), read with no server and no Studio running, on real OutSystems
// keys and on a key of nobody's; and with them unreadable, the list of OutSystems applications decides (PlatformApps).
[Collection(StudioCollection.Name)]
public sealed class PlatformPredicatesTests(StudioFixture studio) : StudioTest(studio)
{
    const string OutSystemsUiModule = "8be17f2a-431c-4958-b894-c77b988a7271";

    [Theory]
    [InlineData(OutSystemsUiModule, false, "IsProtectedModule", "the OutSystemsUI module is not IsProtectedModule")]
    [InlineData("992ce6c4-c3c4-4021-930a-ecd2a103cead", true, "IsReadonlyApplication", "the OutSystems UI application is not IsReadonlyApplication")]
    [InlineData("95af914d-681a-4adc-b2bd-f546de23e411", true, "IsSystemApplication", "System Components is not IsSystemApplication")]
    public void Studio_predicates_flag_real_OutSystems_keys(string key, bool application, string flag, string failure)
    {
        Start();
        Assert.True(StudioPredicates.Unavailable is null, "Studio's predicates cannot be read: " + StudioPredicates.Unavailable);
        Assert.True(StudioPredicates.Flags(key, application)?.Contains(flag) == true, failure);
    }

    [Fact]
    public void A_key_of_nobodys_has_no_flags_and_the_OutSystemsUI_module_is_protected()
    {
        Start();
        Assert.True(StudioPredicates.Unavailable is null, "Studio's predicates cannot be read: " + StudioPredicates.Unavailable);
        Assert.True(StudioPredicates.Flags(Guid.NewGuid().ToString(), false) is { Length: 0 }, "a key of nobody's has flags, or none could be read");
        Assert.True(PlatformApps.ModuleApplication(OutSystemsUiModule, studioFlags: StudioPredicates.Flags) is not null, "the OutSystemsUI module is not protected");
    }

    // With the predicates unreadable the list decides: the OutSystemsUI key by the list, Maps (which the predicates miss) too.
    [Fact]
    public void With_the_predicates_unreadable_the_list_decides()
    {
        Start();
        StudioPredicates.Off = true;
        try
        {
            Assert.True(StudioPredicates.Flags(OutSystemsUiModule, false) is null, "the predicates were read while switched off");
            Assert.True(PlatformApps.ModuleApplication(OutSystemsUiModule, studioFlags: StudioPredicates.Flags) == "OutSystems UI",
                "with the predicates unreadable, the list did not protect the OutSystemsUI module");
            Assert.True(PlatformApps.ModuleApplication("95bb31d1-f079-4fd6-ab2e-5c8326855aaa", studioFlags: StudioPredicates.Flags) == "OutSystems Maps",
                "with the predicates unreadable, the list did not protect the OutSystemsMaps module");
        }
        finally { StudioPredicates.Off = false; }
    }
}
