using System.Net;
using System.Net.Http.Json;
using Merchello.Core.Protocols;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// An agent follows the addresses that a shop announces, and sends its buyer to them. Each has to exist.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class UcpAnnouncedEndpointsHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    public Task InitializeAsync() => SetIdentityLinkingAsync(true);

    public Task DisposeAsync() => SetIdentityLinkingAsync(false);

    /// <summary>A shop can have switched on the sign-in for agents in an earlier version. Merchello has no pages for it.</summary>
    [Theory]
    [InlineData("/.well-known/oauth-authorization-server")]
    [InlineData("/.well-known/oauth-protected-resource")]
    public async Task ASignInForAgents_IsNotAnnounced(string url)
    {
        using var client = site.CreateClient();
        using var metadata = await client.GetAsync(url);

        metadata.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ASignInForAgents_IsNoCapabilityOfTheShop()
    {
        using var client = site.CreateClient();
        using var manifest = await client.GetAsync("/.well-known/ucp");

        manifest.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await manifest.Content.ReadAsStringAsync();
        body.ShouldContain(UcpCapabilityNames.Checkout);
        body.ShouldNotContain(UcpCapabilityNames.IdentityLinking);
    }

    private async Task SetIdentityLinkingAsync(bool isOn)
    {
        using var staff = await site.CreateAdministratorClientAsync();
        using var saved = await staff.PatchAsJsonAsync(
            "/umbraco/api/v1/settings/store-configuration",
            new { changes = new[] { new { field = "ucp.capabilityIdentityLinking", value = isOn } } });
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }
}
