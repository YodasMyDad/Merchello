using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

public class UcpSignatureVerificationTests
{
    [Fact]
    public async Task AuthenticateAsync_WithValidRfc9421SignatureAndContentDigest_Passes()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (profileKey, signer, profileUri) = CreateSigningMaterial(signingKey, "key-valid");
        const string payload = "{\"session\":\"abc\",\"amount\":1500}";

        var context = await CreateSignedTransactionalContextAsync(signer, "key-valid", profileUri, payload);

        var profileService = new Mock<IUcpAgentProfileService>();
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(profileKey)));

        var authenticator = new UcpAgentAuthenticator(
            profileService.Object,
            signer,
            Mock.Of<ILogger<UcpAgentAuthenticator>>());

        var result = await authenticator.AuthenticateAsync(context.Request);

        result.IsAuthenticated.ShouldBeTrue();
        result.Identity.ShouldNotBeNull();
        result.Identity.ProfileUri.ShouldBe(profileUri);
    }

    [Fact]
    public async Task AuthenticateAsync_WithTamperedPayload_FailsWithDigestMismatch400()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (profileKey, signer, profileUri) = CreateSigningMaterial(signingKey, "key-tamper");
        const string originalPayload = "{\"session\":\"abc\",\"amount\":1500}";
        const string tamperedPayload = "{\"session\":\"abc\",\"amount\":2500}";

        var context = await CreateSignedTransactionalContextAsync(signer, "key-tamper", profileUri, originalPayload);

        // Replace body after signing to simulate tampering
        var tamperedBytes = Encoding.UTF8.GetBytes(tamperedPayload);
        context.Request.Body = new MemoryStream(tamperedBytes);
        context.Request.ContentLength = tamperedBytes.Length;

        var profileService = new Mock<IUcpAgentProfileService>();
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(profileKey)));

        var authenticator = new UcpAgentAuthenticator(
            profileService.Object,
            signer,
            Mock.Of<ILogger<UcpAgentAuthenticator>>());

        var result = await authenticator.AuthenticateAsync(context.Request);

        result.IsAuthenticated.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.DigestMismatch);
        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
    }

    /// <summary>The whole body is read into memory and checked before anything is known about the agent.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthenticateAsync_WithAVeryLargeBody_IsRefused(bool saysItsLength)
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (profileKey, signer, profileUri) = CreateSigningMaterial(signingKey, "key-size");
        var context = await CreateSignedTransactionalContextAsync(
            signer, "key-size", profileUri, "{\"note\":\"" + new string('x', 300 * 1024) + "\"}");
        if (!saysItsLength)
        {
            context.Request.ContentLength = null;
        }

        var profileService = new Mock<IUcpAgentProfileService>();
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(profileKey)));

        var result = await new UcpAgentAuthenticator(profileService.Object, signer, Mock.Of<ILogger<UcpAgentAuthenticator>>())
            .AuthenticateAsync(context.Request);

        result.IsAuthenticated.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.RequestTooLarge);
        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task AuthenticateAsync_WithUnknownKeyIdInProfile_RetriesForceRefreshThenFails()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (_, signer, profileUri) = CreateSigningMaterial(signingKey, "key-signature");
        const string payload = "{\"session\":\"abc\",\"amount\":1500}";

        var context = await CreateSignedTransactionalContextAsync(signer, "key-signature", profileUri, payload);

        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var otherPublicKey = otherKey.ExportParameters(false);
        var mismatchedProfileKey = new UcpSigningKey
        {
            Kty = "EC",
            Kid = "key-other",
            Crv = "P-256",
            X = Base64UrlEncoder.Encode(otherPublicKey.Q.X!),
            Y = Base64UrlEncoder.Encode(otherPublicKey.Q.Y!),
            Use = "sig",
            Alg = "ES256"
        };

        var profileService = new Mock<IUcpAgentProfileService>();
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(mismatchedProfileKey)));

        var authenticator = new UcpAgentAuthenticator(
            profileService.Object,
            signer,
            Mock.Of<ILogger<UcpAgentAuthenticator>>());

        var result = await authenticator.AuthenticateAsync(context.Request);

        result.IsAuthenticated.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.KeyNotFound);
        result.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);

        // Should have tried forceRefresh=true once on unknown key id
        profileService.Verify(x => x.FetchProfileAsync(profileUri, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AuthenticateAsync_WithKeyRotation_ForceRefreshFindsNewKeyAndPasses()
    {
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (newProfileKey, signer, profileUri) = CreateSigningMaterial(newKey, "key-rotated");
        const string payload = "{\"session\":\"rot\"}";

        var context = await CreateSignedTransactionalContextAsync(signer, "key-rotated", profileUri, payload);

        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var oldParams = oldKey.ExportParameters(false);
        var staleProfileKey = new UcpSigningKey
        {
            Kty = "EC",
            Kid = "key-old",
            Crv = "P-256",
            X = Base64UrlEncoder.Encode(oldParams.Q.X!),
            Y = Base64UrlEncoder.Encode(oldParams.Q.Y!),
            Use = "sig",
            Alg = "ES256"
        };

        var profileService = new Mock<IUcpAgentProfileService>();
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(staleProfileKey)));
        profileService
            .Setup(x => x.FetchProfileAsync(profileUri, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UcpAgentProfileFetchResult.Ok(CreateAgentProfile(newProfileKey)));

        var authenticator = new UcpAgentAuthenticator(
            profileService.Object,
            signer,
            Mock.Of<ILogger<UcpAgentAuthenticator>>());

        var result = await authenticator.AuthenticateAsync(context.Request);

        result.IsAuthenticated.ShouldBeTrue();
        profileService.Verify(x => x.FetchProfileAsync(profileUri, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static UcpAgentProfile CreateAgentProfile(UcpSigningKey key) => new()
    {
        Name = "Test Agent",
        Ucp = new UcpAgentProfileMetadata
        {
            Version = ProtocolVersions.CurrentUcpVersion,
            Capabilities = new Dictionary<string, List<UcpAgentCapability>>
            {
                [UcpCapabilityNames.Checkout] = [new UcpAgentCapability { Version = ProtocolVersions.CurrentUcpVersion }]
            }
        },
        Keys = [key]
    };

    private static (UcpSigningKey Key, UcpHttpMessageSigner Signer, string ProfileUri) CreateSigningMaterial(
        ECDsa privateKey,
        string keyId)
    {
        var keyStore = new Mock<ISigningKeyStore>();
        keyStore.Setup(x => x.GetEcdsaPrivateKeyAsync(keyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var copy = ECDsa.Create();
                copy.ImportParameters(privateKey.ExportParameters(true));
                return copy;
            });

        var signer = new UcpHttpMessageSigner(keyStore.Object, Mock.Of<ILogger<UcpHttpMessageSigner>>());

        var parameters = privateKey.ExportParameters(false);
        var profileKey = new UcpSigningKey
        {
            Kty = "EC",
            Kid = keyId,
            Crv = "P-256",
            X = Base64UrlEncoder.Encode(parameters.Q.X!),
            Y = Base64UrlEncoder.Encode(parameters.Q.Y!),
            Use = "sig",
            Alg = "ES256"
        };

        return (profileKey, signer, "https://agent.example.com/profile");
    }

    private static async Task<DefaultHttpContext> CreateSignedTransactionalContextAsync(
        UcpHttpMessageSigner signer,
        string keyId,
        string profileUri,
        string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        outbound.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, $"profile=\"{profileUri}\", version=\"{ProtocolVersions.CurrentUcpVersion}\"");
        outbound.Content = new ByteArrayContent(bytes);
        outbound.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        var signed = await signer.SignRequestAsync(outbound, bytes, keyId);

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("shop.example.com");
        context.Request.Path = "/api/v1/checkout-sessions";
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.Headers[ProtocolHeaders.UcpAgent] = $"profile=\"{profileUri}\", version=\"{ProtocolVersions.CurrentUcpVersion}\"";
        context.Request.Headers[ProtocolHeaders.SignatureInput] = signed.SignatureInput;
        context.Request.Headers[ProtocolHeaders.Signature] = signed.Signature;
        if (!string.IsNullOrEmpty(signed.ContentDigest))
        {
            context.Request.Headers[ProtocolHeaders.ContentDigest] = signed.ContentDigest;
        }
        return context;
    }
}
