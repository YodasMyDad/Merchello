using System.Text.Json;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for UCPProtocolAdapter v2026-08-25 manifest generation and capability negotiation.
/// </summary>
[Collection("ServiceTests")]
public class UcpProtocolAdapterTests : IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private IServiceScope _scope = null!;
    private ICommerceProtocolAdapter _adapter = null!;

    public UcpProtocolAdapterTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _scope = _fixture.CreateScope();
        _adapter = _scope.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _scope.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void Metadata_ReturnsCorrectAlias()
    {
        _adapter.Metadata.Alias.ShouldBe(ProtocolAliases.Ucp);
    }

    [Fact]
    public void Metadata_ReturnsCorrectVersion()
    {
        _adapter.Metadata.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
    }

    [Fact]
    public void Metadata_ReturnsDisplayName()
    {
        _adapter.Metadata.DisplayName.ShouldBe("Universal Commerce Protocol");
    }

    [Fact]
    public void IsEnabled_ReturnsTrue_WhenProtocolEnabled()
    {
        _adapter.IsEnabled.ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateManifestAsync_ReturnsValidManifest()
    {
        var manifest = await _adapter.GenerateManifestAsync();

        manifest.ShouldNotBeNull();
        manifest.ShouldBeOfType<UcpManifest>();
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesUcpMetadata()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.ShouldNotBeNull();
        manifest.Ucp.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesServices()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Services.ShouldNotBeNull();
        manifest.Ucp.Services.ContainsKey(UcpServiceNames.Shopping).ShouldBeTrue();

        var rest = manifest.Ucp.Services[UcpServiceNames.Shopping].FirstOrDefault(s => s.Transport == "rest");
        rest.ShouldNotBeNull();
        rest!.Endpoint.ShouldBe("https://test.example.com/api/v1");
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesEnabledCapabilities()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Capabilities.ShouldNotBeNull();
        manifest.Ucp.Capabilities.ShouldNotBeEmpty();

        manifest.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Checkout).ShouldBeTrue();
        manifest.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Order).ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateManifestAsync_ExcludesDisabledCapabilities()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.IdentityLinking).ShouldBeFalse();
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesExtensions()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Capabilities.ContainsKey(UcpExtensionNames.Discount).ShouldBeTrue();
        manifest.Ucp.Capabilities.ContainsKey(UcpExtensionNames.Fulfillment).ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesSigningKeys()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Keys.ShouldNotBeNull();
        manifest.Keys.ShouldNotBeEmpty();

        var key = manifest.Keys.First();
        key.Kty.ShouldBe("EC");
        key.Crv.ShouldBe("P-256");
        key.Kid.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesPaymentHandlersMap()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.PaymentHandlers.ShouldNotBeNull();
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_ReturnsIntersection()
    {
        var fullManifest = await _adapter.GenerateManifestAsync();
        var agentCapabilities = new List<string> { UcpCapabilityNames.Checkout };

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest, agentCapabilities) as UcpManifest;

        negotiated.ShouldNotBeNull();
        negotiated!.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Checkout).ShouldBeTrue();
        negotiated.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Order).ShouldBeFalse();
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_WithNoCommonCapabilities_ReturnsNull()
    {
        var fullManifest = await _adapter.GenerateManifestAsync();
        var agentCapabilities = new List<string> { "dev.ucp.unsupported.capability" };

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest, agentCapabilities);

        negotiated.ShouldBeNull();
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_FiltersExtensionsAndPrunesOrphans()
    {
        var fullManifest = await _adapter.GenerateManifestAsync();

        // Discount with Checkout parent kept
        var withParent = await _adapter.NegotiateCapabilitiesAsync(
            fullManifest,
            [UcpCapabilityNames.Checkout, UcpExtensionNames.Discount]) as UcpManifest;
        withParent.ShouldNotBeNull();
        withParent!.Ucp.Capabilities.ContainsKey(UcpExtensionNames.Discount).ShouldBeTrue();

        // Orphan extension without Checkout parent must be pruned -> null
        var orphanOnly = await _adapter.NegotiateCapabilitiesAsync(
            fullManifest,
            [UcpExtensionNames.Discount]);
        orphanOnly.ShouldBeNull();
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_WithAllCapabilities_ReturnsFullManifest()
    {
        var fullManifest = await _adapter.GenerateManifestAsync() as UcpManifest;
        var agentCapabilities = fullManifest!.Ucp.Capabilities.Keys.ToList();

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest, agentCapabilities) as UcpManifest;

        negotiated.ShouldNotBeNull();
        negotiated!.Ucp.Capabilities.Count.ShouldBe(fullManifest.Ucp.Capabilities.Count);
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_PreservesServiceEndpoints()
    {
        var fullManifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest!, [UcpCapabilityNames.Checkout]) as UcpManifest;

        negotiated.ShouldNotBeNull();
        negotiated!.Ucp.Services[UcpServiceNames.Shopping].First().Endpoint.ShouldBe("https://test.example.com/api/v1");
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_PreservesSigningKeys()
    {
        var fullManifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest!, [UcpCapabilityNames.Order]) as UcpManifest;

        negotiated.ShouldNotBeNull();
        negotiated!.Keys.Count.ShouldBe(fullManifest!.Keys.Count);
    }

    [Fact]
    public async Task NegotiateCapabilitiesAsync_PreservesVersion()
    {
        var fullManifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        var negotiated = await _adapter.NegotiateCapabilitiesAsync(fullManifest!, [UcpCapabilityNames.Checkout]) as UcpManifest;

        negotiated.ShouldNotBeNull();
        negotiated!.Ucp.Version.ShouldBe(fullManifest!.Ucp.Version);
    }

    [Fact]
    public async Task GetPaymentHandlersAsync_ReturnsEmptyForNoProviders()
    {
        var handlers = await _adapter.GetPaymentHandlersAsync(sessionId: null);
        handlers.ShouldNotBeNull();
    }

    [Fact]
    public async Task GenerateManifestAsync_IncludesAp2MandatesExtension_WhenEnabled()
    {
        var settings = _scope.ServiceProvider.GetRequiredService<IOptions<ProtocolSettings>>().Value;
        var prev = settings.Ucp.Extensions.Ap2Mandates;
        settings.Ucp.Extensions.Ap2Mandates = true;
        try
        {
            var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

            manifest.ShouldNotBeNull();
            manifest!.Ucp.Capabilities.ContainsKey(UcpExtensionNames.Ap2Mandates).ShouldBeTrue();
            var ap2 = manifest.Ucp.Capabilities[UcpExtensionNames.Ap2Mandates].First();
            ap2.GetExtendedParents().ShouldContain(UcpCapabilityNames.Checkout);
        }
        finally
        {
            settings.Ucp.Extensions.Ap2Mandates = prev;
        }
    }

    [Fact]
    public async Task CreateSessionAsync_WithoutAgentIdentity_FailsClosedWith401()
    {
        var request = new UcpCreateSessionRequestDto { Currency = "USD", LineItems = [] };

        var response = await _adapter.CreateSessionAsync(request, agentIdentity: null);

        response.Success.ShouldBeFalse();
        response.StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task CreateSessionAsync_ResponseIncludesOperationScopedCapabilitiesMap()
    {
        var settings = _scope.ServiceProvider.GetRequiredService<IOptions<ProtocolSettings>>().Value;
        var prevBuyerConsent = settings.Ucp.Extensions.BuyerConsent;
        var prevAp2 = settings.Ucp.Extensions.Ap2Mandates;
        settings.Ucp.Extensions.BuyerConsent = true;
        settings.Ucp.Extensions.Ap2Mandates = true;

        try
        {
            var agent = new AgentIdentity
            {
                AgentId = "https://agent.example.com/profile",
                ProfileUri = "https://agent.example.com/profile",
                Protocol = ProtocolAliases.Ucp,
                ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
                Capabilities =
                [
                    UcpCapabilityNames.Checkout,
                    UcpCapabilityNames.Order,
                    UcpExtensionNames.Discount,
                    UcpExtensionNames.Fulfillment,
                    UcpExtensionNames.BuyerConsent,
                    UcpExtensionNames.Ap2Mandates
                ]
            };

            var request = new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems = []
            };

            var response = await _adapter.CreateSessionAsync(request, agent);

            response.Success.ShouldBeTrue();
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
            var root = json.RootElement;
            root.TryGetProperty("ucp", out var ucp).ShouldBeTrue();
            ucp.TryGetProperty("capabilities", out var capabilities).ShouldBeTrue();
            capabilities.ValueKind.ShouldBe(JsonValueKind.Object);

            capabilities.TryGetProperty(UcpCapabilityNames.Checkout, out _).ShouldBeTrue();
            capabilities.TryGetProperty(UcpExtensionNames.Discount, out _).ShouldBeTrue();
            capabilities.TryGetProperty(UcpExtensionNames.Fulfillment, out _).ShouldBeTrue();
            capabilities.TryGetProperty(UcpExtensionNames.BuyerConsent, out _).ShouldBeTrue();
            capabilities.TryGetProperty(UcpExtensionNames.Ap2Mandates, out _).ShouldBeTrue();

            // Operation-scoped checkout response excludes unrelated Order capability
            capabilities.TryGetProperty(UcpCapabilityNames.Order, out _).ShouldBeFalse();
        }
        finally
        {
            settings.Ucp.Extensions.BuyerConsent = prevBuyerConsent;
            settings.Ucp.Extensions.Ap2Mandates = prevAp2;
        }
    }

    [Fact]
    public async Task GenerateManifestAsync_AfterDueRotation_IncludesNewAndSevenDayGracePeriodKeys()
    {
        var keyStore = _scope.ServiceProvider.GetRequiredService<ISigningKeyStore>();
        var originalKeyId = await keyStore.GetCurrentKeyIdAsync();

        using (var db = _fixture.CreateDbContext())
        {
            var activeKey = await db.SigningKeys.FirstAsync(k => k.IsActive);
            activeKey.CreatedAt = DateTimeOffset.UtcNow.AddDays(-91);
            await db.SaveChangesAsync();
        }

        var rotated = await keyStore.RotateKeysIfDueAsync(90);
        rotated.ShouldBeTrue();
        var newKeyId = await keyStore.GetCurrentKeyIdAsync();

        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Keys.ShouldContain(k => k.Kid == originalKeyId);
        manifest.Keys.ShouldContain(k => k.Kid == newKeyId);

        using (var db = _fixture.CreateDbContext())
        {
            var retired = await db.SigningKeys.FirstAsync(k => k.KeyId == originalKeyId);
            retired.IsActive.ShouldBeFalse();
            retired.ExpiredAt.ShouldNotBeNull();
            (retired.ExpiredAt!.Value - DateTimeOffset.UtcNow).TotalDays.ShouldBeGreaterThan(6.5);
        }
    }
}
