using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

[Collection("Integration Tests")]
public class UcpManifestContractTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;

    public UcpManifestContractTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
    }

    [Fact]
    public async Task Manifest_UsesV20260825VersionAndMapServicesWithAbsoluteHttpsEndpoint()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
        manifest.Ucp.Services.ContainsKey(UcpServiceNames.Shopping).ShouldBeTrue();

        var restBinding = manifest.Ucp.Services[UcpServiceNames.Shopping]
            .FirstOrDefault(s => s.Transport == "rest");
        restBinding.ShouldNotBeNull();
        restBinding!.Endpoint.ShouldNotBeNullOrWhiteSpace();

        Uri.TryCreate(restBinding.Endpoint, UriKind.Absolute, out var endpointUri).ShouldBeTrue();
        endpointUri!.Scheme.ShouldBe(Uri.UriSchemeHttps);
    }

    [Fact]
    public async Task Manifest_UsesCanonicalCapabilityMapWithSpecAndSchemaUrls()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Capabilities.ShouldNotBeEmpty();

        foreach (var (_, declarations) in manifest.Ucp.Capabilities)
        {
            declarations.ShouldNotBeEmpty();
            foreach (var capability in declarations)
            {
                capability.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
                capability.Spec.ShouldNotBeNullOrWhiteSpace();
                capability.Schema.ShouldNotBeNullOrWhiteSpace();
                capability.Spec.ShouldStartWith("https://ucp.dev/");
                capability.Schema.ShouldStartWith("https://ucp.dev/");
                capability.Schema.ShouldContain("/schemas/");
            }
        }
    }

    [Fact]
    public async Task Manifest_Keys_IncludeUseAlgAndVerifyKeyOps()
    {
        var keyStore = _fixture.GetService<ISigningKeyStore>();
        await keyStore.RotateKeysAsync();

        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Keys.ShouldNotBeEmpty();

        foreach (var key in manifest.Keys)
        {
            key.Use.ShouldBe("sig");
            key.Alg.ShouldBe("ES256");
            key.KeyOps.ShouldNotBeNull();
            key.KeyOps!.ShouldContain("verify");
            key.HasPrivateKeyMaterial().ShouldBeFalse();
        }
    }
}
