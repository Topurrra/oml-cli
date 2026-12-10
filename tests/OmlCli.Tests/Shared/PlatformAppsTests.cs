using System.Text.Json.Nodes;
using OmlCli.Shared;

namespace OmlCli.Tests.Shared;

// PlatformApps.Flagged on a bridge row's StudioFlags: [] / [a predicate that counts] / [one that does not] / null / missing.
// Service Studio's own predicates on real keys: WithStudio/PlatformPredicatesTests.
public class PlatformAppsTests
{
    static bool Of(string json) => PlatformApps.Flagged(JsonNode.Parse(json));

    [Fact]
    public void An_empty_list_is_not_protected() => Assert.False(Of("{\"StudioFlags\":[]}"), "[] was protected");

    [Theory]
    [InlineData("[\"IsProtectedModule\"]", "IsProtectedModule was not protected")]
    [InlineData("[\"IsReadonlyApplication\"]", "IsReadonlyApplication was not protected")]
    [InlineData("[\"IsContentESpace\",\"IsSystemApplication\"]", "a list with one that counts was not protected")]
    public void A_predicate_that_counts_is_protected(string flags, string message) => Assert.True(Of("{\"StudioFlags\":" + flags + "}"), message);

    [Fact]
    public void Ownership_neutral_predicates_are_not_protected() => Assert.False(Of("{\"StudioFlags\":[\"IsContentESpace\",\"IsCloudComponent\"]}"), "ownership-neutral predicates were protected");

    [Fact]
    public void Null_flags_are_not_protected_by_themselves() => Assert.False(Of("{\"StudioFlags\":null}"), "null was protected by itself (unknown falls back to the list)");

    [Fact]
    public void A_row_without_StudioFlags_is_not_protected_by_guessed_field_names() =>
        Assert.False(Of("{\"Name\":\"x\"}") || Of("{\"IsSystem\":true,\"Owner\":\"OutSystems\"}"), "a row without StudioFlags was protected by guessed field names");

    [Fact]
    public void A_non_row_is_not_protected() => Assert.False(Of("[]") || PlatformApps.Flagged(null), "a non-row was protected");

    // The list still decides when the row cannot say: null flags and a key of the list.
    [Fact]
    public void A_listed_key_with_null_flags_is_protected() =>
        Assert.True(PlatformApps.Application("992ce6c4-c3c4-4021-930a-ecd2a103cead", "OutSystems UI", JsonNode.Parse("{\"StudioFlags\":null}")) is not null, "a listed key with null flags was not protected");

    [Fact]
    public void An_unlisted_key_with_an_empty_list_is_not_protected() =>
        Assert.True(PlatformApps.Application(Guid.NewGuid().ToString(), "Mine", JsonNode.Parse("{\"StudioFlags\":[]}")) is null, "an unlisted key with [] was protected");

    [Fact]
    public void An_unlisted_key_with_IsSystemApplication_is_protected() =>
        Assert.True(PlatformApps.Application(Guid.NewGuid().ToString(), "Mine", JsonNode.Parse("{\"StudioFlags\":[\"IsSystemApplication\"]}")) == "Mine", "an unlisted key with IsSystemApplication was not protected");
}
