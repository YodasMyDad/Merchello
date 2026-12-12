using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos.Testing;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

[Collection("Integration Tests")]
public class AuditBatchB29bUcpCryptoAp2RbacAndAsyncLocksTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB29bUcpCryptoAp2RbacAndAsyncLocksTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void S11_01_VerifyRequest_StandardUcpWithoutCreatedOrWithUnboundedExpires_ReturnsUnauthorized()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "std-k1");

        var body = Encoding.UTF8.GetBytes("""{"hello":"world"}""");
        var contentDigest = UcpHttpMessageSigner.ComputeContentDigestHeader(body);
        const string ucpAgent = "profile=\"https://agent.example.com/ucp\"";

        // 1. Standard UCP signature omitting `created` MUST fail
        const string noCreatedParams = "(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");keyid=\"std-k1\"";
        var noCreatedCtx = BuildSignedContext(ecdsa, body, contentDigest, ucpAgent, noCreatedParams);
        var noCreatedResult = signer.VerifyRequest(noCreatedCtx.Request, body, [publicKey]);
        noCreatedResult.IsValid.ShouldBeFalse();
        noCreatedResult.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        noCreatedResult.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);

        // 2. Standard UCP signature with `expires` far beyond max lifetime (e.g. +2 hours) MUST fail
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tooLongParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={now};expires={now + 7200};keyid=\"std-k1\"";
        var tooLongCtx = BuildSignedContext(ecdsa, body, contentDigest, ucpAgent, tooLongParams);
        var tooLongResult = signer.VerifyRequest(tooLongCtx.Request, body, [publicKey]);
        tooLongResult.IsValid.ShouldBeFalse();
        tooLongResult.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);

        // 3. Standard UCP signature with `expires <= created` MUST fail
        var invertedParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={now};expires={now};keyid=\"std-k1\"";
        var invertedCtx = BuildSignedContext(ecdsa, body, contentDigest, ucpAgent, invertedParams);
        signer.VerifyRequest(invertedCtx.Request, body, [publicKey]).IsValid.ShouldBeFalse();

        // 4. Valid `created` + bounded `expires` (+5m) MUST pass
        var validParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={now};expires={now + 300};keyid=\"std-k1\"";
        var validCtx = BuildSignedContext(ecdsa, body, contentDigest, ucpAgent, validParams);
        signer.VerifyRequest(validCtx.Request, body, [publicKey]).IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task S11_13_VerifyAp2CheckoutMandate_MissingExpCurrencyOrTotal_FailsClosed()
    {
        using var merchantEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agentEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (merchantSigner, merchantKey) = CreateSignerAndKey(merchantEcdsa, "merchant-k1");
        var (_, agentKey) = CreateSignerAndKey(agentEcdsa, "agent-k1");

        var checkoutNode = JsonNode.Parse("""
        {
            "id": "sess-ap2-b29b",
            "currency": "USD",
            "status": "ready_for_complete",
            "totals": [{ "type": "total", "amount": 2500 }]
        }
        """)!.AsObject();
        var merchantAuth = await merchantSigner.SignAp2MerchantAuthorizationAsync(checkoutNode, "merchant-k1");

        // 1. Missing `exp` claim MUST fail closed
        var noExpMandate = BuildMandateJwt(agentEcdsa, "agent-k1", checkoutNode, merchantAuth, expUnix: null);
        var noExpRes = merchantSigner.VerifyAp2CheckoutMandate(noExpMandate, [agentKey], [merchantKey], "sess-ap2-b29b", "USD", 2500);
        noExpRes.IsValid.ShouldBeFalse();
        noExpRes.ErrorCode.ShouldBe(ProtocolMessageCodes.MandateInvalidSignature);

        // 2. Missing `currency` MUST fail closed
        var noCurrencyCheckout = JsonNode.Parse("""
        {
            "id": "sess-ap2-b29b",
            "status": "ready_for_complete",
            "totals": [{ "type": "total", "amount": 2500 }]
        }
        """)!.AsObject();
        var noCurrencyAuth = await merchantSigner.SignAp2MerchantAuthorizationAsync(noCurrencyCheckout, "merchant-k1");
        var noCurrencyMandate = BuildMandateJwt(agentEcdsa, "agent-k1", noCurrencyCheckout, noCurrencyAuth, DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds());
        var noCurrencyRes = merchantSigner.VerifyAp2CheckoutMandate(noCurrencyMandate, [agentKey], [merchantKey], "sess-ap2-b29b", "USD", 2500);
        noCurrencyRes.IsValid.ShouldBeFalse();
        noCurrencyRes.ErrorCode.ShouldBe(ProtocolMessageCodes.MandateScopeMismatch);

        // 3. Missing `totals` MUST fail closed
        var noTotalsCheckout = JsonNode.Parse("""
        {
            "id": "sess-ap2-b29b",
            "currency": "USD",
            "status": "ready_for_complete"
        }
        """)!.AsObject();
        var noTotalsAuth = await merchantSigner.SignAp2MerchantAuthorizationAsync(noTotalsCheckout, "merchant-k1");
        var noTotalsMandate = BuildMandateJwt(agentEcdsa, "agent-k1", noTotalsCheckout, noTotalsAuth, DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds());
        var noTotalsRes = merchantSigner.VerifyAp2CheckoutMandate(noTotalsMandate, [agentKey], [merchantKey], "sess-ap2-b29b", "USD", 2500);
        noTotalsRes.IsValid.ShouldBeFalse();
        noTotalsRes.ErrorCode.ShouldBe(ProtocolMessageCodes.MandateScopeMismatch);
    }

    [Fact]
    public async Task S11_13_VerifyAp2CheckoutMandate_SdJwtKeyBinding_VerifiesValidAndRejectsMissingOrTamperedKbJwt()
    {
        using var merchantEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agentEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var holderEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var attackerEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var (merchantSigner, merchantKey) = CreateSignerAndKey(merchantEcdsa, "merchant-kb1");
        var (_, agentKey) = CreateSignerAndKey(agentEcdsa, "agent-kb1");
        var (_, holderKey) = CreateSignerAndKey(holderEcdsa, "holder-kb1");

        var checkoutNode = JsonNode.Parse("""
        {
            "id": "sess-kb-1",
            "currency": "USD",
            "status": "ready_for_complete",
            "totals": [{ "type": "total", "amount": 4200 }]
        }
        """)!.AsObject();
        var merchantAuth = await merchantSigner.SignAp2MerchantAuthorizationAsync(checkoutNode, "merchant-kb1");

        var issuerJwt = BuildMandateJwt(
            agentEcdsa,
            "agent-kb1",
            checkoutNode,
            merchantAuth,
            DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
            cnfHolderKey: holderKey);

        // 1. Issuer JWT with `cnf.jwk` but NO `~kb-jwt` MUST fail closed
        var missingKbResult = merchantSigner.VerifyAp2CheckoutMandate(issuerJwt, [agentKey], [merchantKey], "sess-kb-1", "USD", 4200);
        missingKbResult.IsValid.ShouldBeFalse();

        // 2. Valid SD-JWT+kb signed by holder key with matching sd_hash, iat, aud MUST pass
        var sdPrefix = $"{issuerJwt}~";
        var validSdHash = JwkThumbprintHelper.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(sdPrefix)));
        var validKbJwt = BuildKbJwt(holderEcdsa, validSdHash, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "https://shop.example.com");
        var validResult = merchantSigner.VerifyAp2CheckoutMandate($"{sdPrefix}{validKbJwt}", [agentKey], [merchantKey], "sess-kb-1", "USD", 4200);
        validResult.IsValid.ShouldBeTrue(validResult.ErrorMessage);

        // 3. Tampered kb-jwt signed by wrong key MUST be rejected
        var attackerKbJwt = BuildKbJwt(attackerEcdsa, validSdHash, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "https://shop.example.com");
        var attackerResult = merchantSigner.VerifyAp2CheckoutMandate($"{sdPrefix}{attackerKbJwt}", [agentKey], [merchantKey], "sess-kb-1", "USD", 4200);
        attackerResult.IsValid.ShouldBeFalse();

        // 4. Wrong sd_hash MUST be rejected
        var wrongHashKbJwt = BuildKbJwt(holderEcdsa, "wrong-sd-hash", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "https://shop.example.com");
        var wrongHashResult = merchantSigner.VerifyAp2CheckoutMandate($"{sdPrefix}{wrongHashKbJwt}", [agentKey], [merchantKey], "sess-kb-1", "USD", 4200);
        wrongHashResult.IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("/.well-known/ucp")]
    [InlineData("/api/v1/checkout-sessions")]
    public async Task S11_14_AgentAuthenticationMiddleware_OversizedRequestId_Returns400WithoutEchoingHeader(string path)
    {
        var nextCalled = false;
        var middleware = new AgentAuthenticationMiddleware(
            next: _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            logger: NullLogger<AgentAuthenticationMiddleware>.Instance,
            settings: Options.Create(new ProtocolSettings { RequireHttps = false }));

        var onStartingCallbacks = new List<Func<Task>>();
        var responseFeature = new Mock<IHttpResponseFeature>();
        var responseHeaders = new HeaderDictionary();
        responseFeature.SetupGet(f => f.Headers).Returns(responseHeaders);
        responseFeature.SetupProperty(f => f.StatusCode, StatusCodes.Status200OK);
        responseFeature
            .Setup(f => f.OnStarting(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
            .Callback<Func<object, Task>, object>((cb, state) => onStartingCallbacks.Add(() => cb(state)));

        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set(responseFeature.Object);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = path;
        httpContext.Request.Headers[ProtocolHeaders.RequestId] = new string('x', 200);
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(
            httpContext,
            Mock.Of<IMerchelloNotificationPublisher>(),
            Array.Empty<IAgentAuthenticator>());

        foreach (var cb in onStartingCallbacks)
        {
            await cb();
        }

        nextCalled.ShouldBeFalse();
        httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        responseHeaders.ContainsKey(ProtocolHeaders.RequestId).ShouldBeFalse();
    }

    [Fact]
    public async Task S11_15_UcpTestApiController_NonDryRunCompleteSession_RequiresOrdersWriteAndTestModeInProduction()
    {
        var flowServiceMock = new Mock<IUcpFlowTestService>();
        flowServiceMock
            .Setup(s => s.ExecuteCompleteSessionAsync(It.IsAny<UcpTestCompleteSessionRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UcpFlowStepResultDto { Step = "complete_session", Success = true });

        var prodEnv = new Mock<IHostEnvironment>();
        prodEnv.SetupGet(e => e.EnvironmentName).Returns(Environments.Production);

        // 1. User WITHOUT Orders.Write calling DryRun=false MUST get Forbid (403)
        var noOrdersWritePerms = new Mock<IMerchelloCurrentUserPermissionService>();
        noOrdersWritePerms
            .Setup(p => p.HasPermission(MerchelloPermissions.Orders.Write))
            .Returns(false);

        var controllerNoOrders = new UcpTestApiController(
            flowServiceMock.Object,
            noOrdersWritePerms.Object,
            prodEnv.Object,
            Mock.Of<IPaymentProviderManager>());

        var forbidResult = await controllerNoOrders.CompleteSession(new UcpTestCompleteSessionRequestDto
        {
            SessionId = "sess-1",
            DryRun = false,
            Request = new UcpFlowTestCompleteSessionPayloadDto { PaymentHandlerId = "stripe:cards" }
        }, CancellationToken.None);

        forbidResult.ShouldBeOfType<ForbidResult>();
        flowServiceMock.Verify(s => s.ExecuteCompleteSessionAsync(It.IsAny<UcpTestCompleteSessionRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);

        // DryRun=true is STILL allowed without Orders.Write
        var dryRunResult = await controllerNoOrders.CompleteSession(new UcpTestCompleteSessionRequestDto
        {
            SessionId = "sess-1",
            DryRun = true,
            Request = new UcpFlowTestCompleteSessionPayloadDto()
        }, CancellationToken.None);
        dryRunResult.ShouldBeOfType<OkObjectResult>();

        // 2. User WITH Orders.Write in Production using a LIVE (IsTestMode=false) payment provider MUST be rejected
        var withOrdersWritePerms = new Mock<IMerchelloCurrentUserPermissionService>();
        withOrdersWritePerms
            .Setup(p => p.HasPermission(MerchelloPermissions.Orders.Write))
            .Returns(true);

        var liveProvider = new RegisteredPaymentProvider(
            Mock.Of<IPaymentProvider>(),
            new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, IsTestMode = false });
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(liveProvider);

        var controllerProdLive = new UcpTestApiController(
            flowServiceMock.Object,
            withOrdersWritePerms.Object,
            prodEnv.Object,
            providerManagerMock.Object);

        var liveRejected = await controllerProdLive.CompleteSession(new UcpTestCompleteSessionRequestDto
        {
            SessionId = "sess-1",
            DryRun = false,
            Request = new UcpFlowTestCompleteSessionPayloadDto { PaymentHandlerId = "stripe:cards" }
        }, CancellationToken.None);
        liveRejected.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task S11_16_SigningKeyStoreAndCommerceProtocolManager_ClearCacheAsyncAndDisposeAsync_WorkWithoutBlocking()
    {
        var keyStore = _fixture.GetService<ISigningKeyStore>();
        var keyIdBefore = await keyStore.GetCurrentKeyIdAsync();
        keyIdBefore.ShouldNotBeNullOrWhiteSpace();

        await keyStore.ClearCacheAsync();
        var keyIdAfter = await keyStore.GetCurrentKeyIdAsync();
        keyIdAfter.ShouldBe(keyIdBefore);

        var adapterMock = new Mock<ICommerceProtocolAdapter>();
        adapterMock.SetupGet(a => a.Metadata).Returns(new CommerceProtocolAdapterMetadata(
            Alias: "ucp",
            DisplayName: "UCP",
            Version: ProtocolVersions.CurrentUcpVersion,
            Icon: "icon-globe",
            Description: "Test",
            SupportsIdentityLinking: false,
            SupportsOrderWebhooks: false));
        adapterMock.SetupGet(a => a.IsEnabled).Returns(true);

        await using var manager = new CommerceProtocolManager(
            [adapterMock.Object],
            Mock.Of<ICacheService>(),
            NullLogger<CommerceProtocolManager>.Instance);

        (await manager.GetAdaptersAsync()).Count.ShouldBe(1);
        await manager.ClearCacheAsync();
    }

    private static (UcpHttpMessageSigner Signer, UcpSigningKey PublicKey) CreateSignerAndKey(ECDsa ecdsa, string kid)
    {
        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
        var pubKey = new UcpSigningKey
        {
            Kid = kid,
            Kty = "EC",
            Crv = "P-256",
            X = JwkThumbprintHelper.Base64UrlEncode(parameters.Q.X!),
            Y = JwkThumbprintHelper.Base64UrlEncode(parameters.Q.Y!),
            Use = "sig",
            Alg = "ES256"
        };

        var storeMock = new Mock<ISigningKeyStore>();
        storeMock.Setup(s => s.GetCurrentKeyIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(kid);
        storeMock.Setup(s => s.GetEcdsaPrivateKeyAsync(kid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ECDsa.Create(ecdsa.ExportParameters(includePrivateParameters: true)));

        var signer = new UcpHttpMessageSigner(storeMock.Object, NullLogger<UcpHttpMessageSigner>.Instance);
        return (signer, pubKey);
    }

    private static DefaultHttpContext BuildSignedContext(
        ECDsa ecdsa,
        byte[] body,
        string contentDigest,
        string ucpAgent,
        string sigParams)
    {
        var sigBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            "\"content-type\": application/json\n" +
            $"\"@signature-params\": {sigParams}";

        var rawSig = ecdsa.SignData(
            Encoding.UTF8.GetBytes(sigBase),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("shop.example.com");
        ctx.Request.Path = "/api/v1/checkout-sessions";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Headers[ProtocolHeaders.UcpAgent] = ucpAgent;
        ctx.Request.Headers[ProtocolHeaders.ContentDigest] = contentDigest;
        ctx.Request.Headers[ProtocolHeaders.SignatureInput] = $"sig1={sigParams}";
        ctx.Request.Headers[ProtocolHeaders.Signature] = $"sig1=:{Convert.ToBase64String(rawSig)}:";
        ctx.Request.Body = new MemoryStream(body);
        return ctx;
    }

    private static string BuildMandateJwt(
        ECDsa agentEcdsa,
        string kid,
        JsonObject checkoutNode,
        string merchantAuth,
        long? expUnix,
        UcpSigningKey? cnfHolderKey = null)
    {
        var headerJson = $$"""{"alg":"ES256","kid":"{{kid}}","typ":"vc+sd-jwt"}""";
        var checkoutClone = checkoutNode.DeepClone().AsObject();
        checkoutClone["ap2"] = new JsonObject { ["merchant_authorization"] = merchantAuth };

        var payload = new JsonObject
        {
            ["iss"] = "https://agent.example.com",
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["checkout"] = checkoutClone
        };
        if (expUnix.HasValue)
        {
            payload["exp"] = expUnix.Value;
        }

        if (cnfHolderKey != null)
        {
            payload["cnf"] = new JsonObject
            {
                ["jwk"] = new JsonObject
                {
                    ["kty"] = cnfHolderKey.Kty,
                    ["crv"] = cnfHolderKey.Crv,
                    ["x"] = cnfHolderKey.X,
                    ["y"] = cnfHolderKey.Y
                }
            };
        }

        var h = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var p = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var sig = agentEcdsa.SignData(Encoding.ASCII.GetBytes($"{h}.{p}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{h}.{p}.{JwkThumbprintHelper.Base64UrlEncode(sig)}";
    }

    private static string BuildKbJwt(ECDsa holderEcdsa, string sdHash, long iatUnix, string aud)
    {
        const string headerJson = """{"alg":"ES256","typ":"kb+jwt"}""";
        var payload = new JsonObject
        {
            ["iat"] = iatUnix,
            ["aud"] = aud,
            ["sd_hash"] = sdHash,
            ["nonce"] = "nonce-123"
        };
        var h = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var p = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var sig = holderEcdsa.SignData(Encoding.ASCII.GetBytes($"{h}.{p}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{h}.{p}.{JwkThumbprintHelper.Base64UrlEncode(sig)}";
    }
}
