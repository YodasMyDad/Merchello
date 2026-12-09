using System.Net;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Tests for UcpAgentProfileService - fetching v2026-08-25 platform profiles, validation, caching, and webhook URL extraction.
/// </summary>
public class UcpAgentProfileServiceTests
{
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<ICacheService> _cacheServiceMock;
    private readonly Mock<ILogger<UcpAgentProfileService>> _loggerMock;
    private readonly UcpAgentProfileService _service;
    private readonly MockHttpMessageHandler _mockHandler;

    public UcpAgentProfileServiceTests()
    {
        UcpAgentProfileService.ClearCachesForTesting();

        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _cacheServiceMock = new Mock<ICacheService>();
        _loggerMock = new Mock<ILogger<UcpAgentProfileService>>();

        _mockHandler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(_mockHandler);
        _httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);

        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<UcpAgentProfile?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<UcpAgentProfile?>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) =>
                factory(ct));

        _service = new UcpAgentProfileService(
            _httpClientFactoryMock.Object,
            _cacheServiceMock.Object,
            _loggerMock.Object);
    }

    [Fact]
    public async Task GetProfileAsync_WithValidV20260825Profile_ReturnsProfile()
    {
        var profileJson = """
        {
            "name": "Test Agent",
            "ucp": {
                "version": "2026-08-25",
                "capabilities": {
                    "dev.ucp.shopping.order": [
                        {
                            "version": "2026-08-25",
                            "config": {
                                "webhook_url": "https://agent.example.com/webhooks/orders"
                            }
                        }
                    ]
                }
            }
        }
        """;
        _mockHandler.ResponseContent = profileJson;
        _mockHandler.ResponseStatusCode = HttpStatusCode.OK;

        var profile = await _service.GetProfileAsync("https://agent.example.com/profile");

        profile.ShouldNotBeNull();
        profile.Name.ShouldBe("Test Agent");
        profile.Ucp.ShouldNotBeNull();
        profile.Ucp.Version.ShouldBe("2026-08-25");
        profile.Ucp.Capabilities.ShouldNotBeNull();
        profile.Ucp.Capabilities.ContainsKey("dev.ucp.shopping.order").ShouldBeTrue();
    }

    [Fact]
    public async Task FetchProfileAsync_WithPrivateKeyMaterialInKeys_RejectsWithInvalidProfile()
    {
        var profileJson = """
        {
            "name": "Unsafe Agent",
            "ucp": {
                "version": "2026-08-25",
                "capabilities": {}
            },
            "keys": [
                {
                    "kty": "EC",
                    "kid": "k1",
                    "crv": "P-256",
                    "x": "abc",
                    "y": "def",
                    "d": "private-key-material-must-be-rejected"
                }
            ]
        }
        """;
        _mockHandler.ResponseContent = profileJson;
        _mockHandler.ResponseStatusCode = HttpStatusCode.OK;

        var result = await _service.FetchProfileAsync("https://unsafe.example.com/profile");

        result.Success.ShouldBeFalse();
        result.FailureReason.ShouldBe(UcpProfileFetchFailureReason.ProfileMalformed);
    }

    [Fact]
    public async Task GetProfileAsync_WithNullUri_ReturnsNull()
    {
        var profile = await _service.GetProfileAsync(null!);
        profile.ShouldBeNull();
    }

    [Fact]
    public async Task GetProfileAsync_WithEmptyUri_ReturnsNull()
    {
        var profile = await _service.GetProfileAsync("");
        profile.ShouldBeNull();
    }

    [Fact]
    public async Task GetProfileAsync_WithInvalidUri_ReturnsNull()
    {
        var profile = await _service.GetProfileAsync("not-a-valid-uri");
        profile.ShouldBeNull();
    }

    [Fact]
    public async Task GetProfileAsync_WithHttpError_ReturnsNull()
    {
        _mockHandler.ResponseStatusCode = HttpStatusCode.NotFound;

        var profile = await _service.GetProfileAsync("https://notfound.example.com/profile");

        profile.ShouldBeNull();
    }

    [Fact]
    public async Task GetProfileAsync_WithInvalidJson_ReturnsNull()
    {
        _mockHandler.ResponseContent = "not valid json";
        _mockHandler.ResponseStatusCode = HttpStatusCode.OK;

        var profile = await _service.GetProfileAsync("https://badjson.example.com/profile");

        profile.ShouldBeNull();
    }

    [Fact]
    public async Task GetProfileAsync_WithHttpException_ReturnsNull()
    {
        _mockHandler.ExceptionToThrow = new HttpRequestException("Connection failed");

        var profile = await _service.GetProfileAsync("https://error.example.com/profile");

        profile.ShouldBeNull();
    }

    [Fact]
    public void GetOrderWebhookUrl_WithOrderCapability_ReturnsWebhookUrl()
    {
        var profile = new UcpAgentProfile
        {
            Name = "Test Agent",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = new Dictionary<string, List<UcpAgentCapability>>
                {
                    [UcpCapabilityNames.Order] =
                    [
                        new UcpAgentCapability
                        {
                            Version = ProtocolVersions.CurrentUcpVersion,
                            Config = new UcpAgentCapabilityConfig
                            {
                                WebhookUrl = "https://agent.example.com/webhooks/orders"
                            }
                        }
                    ]
                }
            }
        };

        var webhookUrl = _service.GetOrderWebhookUrl(profile);

        webhookUrl.ShouldBe("https://agent.example.com/webhooks/orders");
    }

    [Fact]
    public void GetOrderWebhookUrl_WithNoOrderCapability_ReturnsNull()
    {
        var profile = new UcpAgentProfile
        {
            Name = "Test Agent",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = new Dictionary<string, List<UcpAgentCapability>>
                {
                    [UcpCapabilityNames.Checkout] =
                    [
                        new UcpAgentCapability { Version = ProtocolVersions.CurrentUcpVersion }
                    ]
                }
            }
        };

        var webhookUrl = _service.GetOrderWebhookUrl(profile);

        webhookUrl.ShouldBeNull();
    }

    [Fact]
    public void GetOrderWebhookUrl_WithNullProfile_ReturnsNull()
    {
        _service.GetOrderWebhookUrl(null).ShouldBeNull();
    }

    [Fact]
    public void GetOrderWebhookUrl_WithNullCapabilities_ReturnsNull()
    {
        var profile = new UcpAgentProfile
        {
            Name = "Test Agent",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = null
            }
        };

        _service.GetOrderWebhookUrl(profile).ShouldBeNull();
    }

    [Fact]
    public void GetOrderWebhookUrl_WithNullConfig_ReturnsNull()
    {
        var profile = new UcpAgentProfile
        {
            Name = "Test Agent",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = new Dictionary<string, List<UcpAgentCapability>>
                {
                    [UcpCapabilityNames.Order] =
                    [
                        new UcpAgentCapability
                        {
                            Version = ProtocolVersions.CurrentUcpVersion,
                            Config = null
                        }
                    ]
                }
            }
        };

        _service.GetOrderWebhookUrl(profile).ShouldBeNull();
    }

    [Fact]
    public void GetOrderWebhookUrl_CaseInsensitiveCapabilityName()
    {
        var profile = new UcpAgentProfile
        {
            Name = "Test Agent",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = new Dictionary<string, List<UcpAgentCapability>>
                {
                    ["DEV.UCP.SHOPPING.ORDER"] =
                    [
                        new UcpAgentCapability
                        {
                            Version = ProtocolVersions.CurrentUcpVersion,
                            Config = new UcpAgentCapabilityConfig
                            {
                                WebhookUrl = "https://agent.example.com/webhooks/orders"
                            }
                        }
                    ]
                }
            }
        };

        var webhookUrl = _service.GetOrderWebhookUrl(profile);

        webhookUrl.ShouldBe("https://agent.example.com/webhooks/orders");
    }

    [Fact]
    public async Task GetProfileAsync_UsesCaching()
    {
        var profileJson = """
        {
            "name": "Cached Agent",
            "ucp": {
                "version": "2026-08-25",
                "capabilities": {}
            }
        }
        """;
        _mockHandler.ResponseContent = profileJson;
        _mockHandler.ResponseStatusCode = HttpStatusCode.OK;

        await _service.GetProfileAsync("https://cached.example.com/profile");

        _cacheServiceMock.Verify(x => x.GetOrCreateAsync(
            It.Is<string>(k => k.StartsWith(ProtocolCacheKeys.AgentProfilePrefix)),
            It.IsAny<Func<CancellationToken, Task<UcpAgentProfile?>>>(),
            It.Is<TimeSpan?>(ttl => ttl == ProtocolCacheDurations.AgentProfileCache),
            It.Is<IEnumerable<string>?>(tags => tags == null),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FetchProfileAsync_ForceRefresh_PrunesExpiredOriginsAndEnforcesHardCap()
    {
        UcpAgentProfileService.ClearCachesForTesting();

        var profileJson = """
        {
            "name": "Bounded Agent",
            "ucp": {
                "version": "2026-08-25",
                "capabilities": {}
            }
        }
        """;
        _mockHandler.ResponseContent = profileJson;
        _mockHandler.ResponseStatusCode = HttpStatusCode.OK;

        // Seed an expired origin entry (> ForceRefreshCooldown ago) and verify a write prunes it
        UcpAgentProfileService.SeedForceRefreshEntryForTesting(
            "https://93.184.216.34:9000",
            DateTimeOffset.UtcNow.AddMinutes(-5));
        UcpAgentProfileService.ForceRefreshEntryCount.ShouldBe(1);

        var first = await _service.FetchProfileAsync("https://93.184.216.34:9001/profile", forceRefresh: true);
        first.Success.ShouldBeTrue();
        UcpAgentProfileService.ForceRefreshEntryCount.ShouldBe(1);

        // Flood with more distinct origins than MaxForceRefreshEntries using literal public IPv4 + ports (no DNS calls)
        var totalDistinctOrigins = UcpAgentProfileService.MaxForceRefreshEntries + 250;
        for (var i = 1; i <= totalDistinctOrigins; i++)
        {
            var result = await _service.FetchProfileAsync($"https://93.184.216.34:{10000 + i}/profile", forceRefresh: true);
            result.Success.ShouldBeTrue();
        }

        UcpAgentProfileService.ForceRefreshEntryCount.ShouldBeGreaterThan(0);
        UcpAgentProfileService.ForceRefreshEntryCount.ShouldBeLessThanOrEqualTo(UcpAgentProfileService.MaxForceRefreshEntries);
    }
}
