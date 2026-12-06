using Merchello.Controllers;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

public class WellKnownControllerTests
{
    [Fact]
    public async Task GetUcpTestAgentProfile_ReturnsV20260825ProfileWithKeysAndMapCapabilities()
    {
        var protocolManagerMock = new Mock<ICommerceProtocolManager>();
        var signingKeyStoreMock = new Mock<ISigningKeyStore>();
        signingKeyStoreMock
            .Setup(x => x.GetPublicKeysAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new JsonWebKey
                {
                    Kty = "EC",
                    Kid = "key-1",
                    Crv = "P-256",
                    X = "x-value",
                    Y = "y-value",
                    Use = "sig",
                    Alg = "ES256"
                }
            ]);

        var settings = Options.Create(new ProtocolSettings
        {
            ManifestCacheDurationMinutes = 60,
            Ucp = new UcpSettings
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                Capabilities = new UcpCapabilitySettings
                {
                    Checkout = true,
                    Order = true
                },
                Extensions = new UcpExtensionSettings
                {
                    Discount = true,
                    Fulfillment = true
                }
            }
        });

        var envMock = new Mock<IHostEnvironment>();
        envMock.SetupGet(x => x.EnvironmentName).Returns(Environments.Development);

        var controller = new WellKnownController(
            protocolManagerMock.Object,
            signingKeyStoreMock.Object,
            settings,
            envMock.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        var result = await controller.GetUcpTestAgentProfile("agent-test", CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var profile = ok.Value.ShouldBeOfType<UcpAgentProfile>();

        profile.Name.ShouldNotBeNull();
        profile.Name.ShouldContain("agent-test");
        profile.Ucp.ShouldNotBeNull();
        profile.Ucp.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
        profile.Ucp.Capabilities.ShouldNotBeNull();
        profile.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Checkout).ShouldBeTrue();
        profile.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Order).ShouldBeTrue();
        profile.Keys.ShouldNotBeNull();
        profile.Keys.Count.ShouldBe(1);
        profile.Keys[0].Kid.ShouldBe("key-1");

        controller.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
    }

    [Fact]
    public async Task GetUcpTestAgentProfile_InProduction_ReturnsNotFound()
    {
        var envMock = new Mock<IHostEnvironment>();
        envMock.SetupGet(x => x.EnvironmentName).Returns(Environments.Production);

        var controller = new WellKnownController(
            Mock.Of<ICommerceProtocolManager>(),
            Mock.Of<ISigningKeyStore>(),
            Options.Create(new ProtocolSettings()),
            envMock.Object);

        var result = await controller.GetUcpTestAgentProfile("agent-test", CancellationToken.None);

        result.ShouldBeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task GetUcpTestAgentProfile_WithBlankAgentId_ReturnsBadRequest()
    {
        var envMock = new Mock<IHostEnvironment>();
        envMock.SetupGet(x => x.EnvironmentName).Returns(Environments.Development);

        var controller = new WellKnownController(
            Mock.Of<ICommerceProtocolManager>(),
            Mock.Of<ISigningKeyStore>(),
            Options.Create(new ProtocolSettings()),
            envMock.Object);

        var result = await controller.GetUcpTestAgentProfile(" ", CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
    }
}
