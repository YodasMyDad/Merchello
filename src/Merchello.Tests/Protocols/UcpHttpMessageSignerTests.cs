using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Comprehensive cryptographic unit tests for RFC 9421 HTTP Message Signatures, RFC 9530 Content-Digest,
/// RFC 7638 WBA thumbprint binding, RFC 8785 JCS canonicalization, and AP2 Mandates.
/// </summary>
public class UcpHttpMessageSignerTests
{
    [Fact]
    public async Task SignAndVerifyRequest_ES256_RoundTripsCleanly()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "es256-k1", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"currency":"USD","line_items":[]}""");
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        outbound.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, "profile=\"https://agent.example.com/ucp\"");
        outbound.Content = new ByteArrayContent(body);
        outbound.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        var signed = await signer.SignRequestAsync(outbound, body, "es256-k1");
        var httpContext = ToHttpContext(outbound, body, signed);

        var verification = signer.VerifyRequest(httpContext.Request, body, [publicKey]);

        verification.IsValid.ShouldBeTrue(verification.ErrorMessage);
        verification.MatchedKeyId.ShouldBe("es256-k1");
    }

    [Fact]
    public void VerifyRequest_ES384_RawIeeeP1363_PassesAndRejectsDerEncoding()
    {
        using var ecdsa384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa384, "es384-k1", "P-384", "ES384");

        var body = Encoding.UTF8.GetBytes("""{"hello":"world"}""");
        var digestBase64 = Convert.ToBase64String(SHA256.HashData(body));
        var contentDigest = $"sha-256=:{digestBase64}:";
        const string ucpAgent = "profile=\"https://agent.example.com/ucp\"";
        const string contentType = "application/json";
        // alg is optional on default UCP signatures (key kty/crv determines ES384), while created is mandatory to prevent replay.
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sigParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};keyid=\"es384-k1\"";
        var signatureBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            $"\"content-type\": {contentType}\n" +
            $"\"@signature-params\": {sigParams}";

        var baseBytes = Encoding.UTF8.GetBytes(signatureBase);

        // 1. Valid IEEE P1363 raw r||s (96 bytes for P-384)
        var rawSig = ecdsa384.SignData(baseBytes, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        rawSig.Length.ShouldBe(96);

        var validCtx = BuildManualContext(body, contentDigest, $"sig1={sigParams}", $"sig1=:{Convert.ToBase64String(rawSig)}:", ucpAgent);
        var validResult = signer.VerifyRequest(validCtx.Request, body, [publicKey]);
        validResult.IsValid.ShouldBeTrue(validResult.ErrorMessage);

        // 2. ASN.1 DER signature MUST be rejected per RFC 9421
        var derSig = ecdsa384.SignData(baseBytes, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence);
        var derCtx = BuildManualContext(body, contentDigest, $"sig1={sigParams}", $"sig1=:{Convert.ToBase64String(derSig)}:", ucpAgent);
        var derResult = signer.VerifyRequest(derCtx.Request, body, [publicKey]);
        derResult.IsValid.ShouldBeFalse();
        derResult.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);
    }

    [Fact]
    public async Task VerifyRequest_WithTamperedPath_FailsWithSignatureInvalid()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "k1", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"a":1}""");
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        outbound.Content = new ByteArrayContent(body);
        var signed = await signer.SignRequestAsync(outbound, body, "k1");

        var ctx = ToHttpContext(outbound, body, signed);
        ctx.Request.Path = "/api/v1/orders/other"; // tampered path

        var result = signer.VerifyRequest(ctx.Request, body, [publicKey]);
        result.IsValid.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);
    }

    [Fact]
    public void VerifyRequest_MultiSignatureHeader_FallsBackToValidLabel()
    {
        using var validKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(validKey, "good-kid", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"ok":true}""");
        var contentDigest = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(body))}:";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        const string ucpAgent = "profile=\"https://agent.example.com/ucp\"";

        var badParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};keyid=\"unknown-kid\"";
        var goodParams = $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};keyid=\"good-kid\"";
        var sigBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            "\"content-type\": application/json\n" +
            $"\"@signature-params\": {goodParams}";

        var goodSig = validKey.SignData(Encoding.UTF8.GetBytes(sigBase), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var ctx = BuildManualContext(
            body,
            contentDigest,
            $"sig_bad={badParams}, sig_good={goodParams}",
            $"sig_bad=:AAAA:, sig_good=:{Convert.ToBase64String(goodSig)}:",
            ucpAgent);

        var result = signer.VerifyRequest(ctx.Request, body, [publicKey]);
        result.IsValid.ShouldBeTrue(result.ErrorMessage);
        result.MatchedKeyId.ShouldBe("good-kid");
    }

    [Fact]
    public void VerifyRequest_WebBotAuthTag_EnforcesRfc7638JwkThumbprintBinding()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "ignored-kid", "P-256", "ES256");
        var thumbprint = JwkThumbprintHelper.ComputeSha256Thumbprint(publicKey)!;

        // Publish key with kid == RFC 7638 thumbprint
        var wbaKey = publicKey with { Kid = thumbprint };

        var body = Encoding.UTF8.GetBytes("""{"bot":true}""");
        var contentDigest = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(body))}:";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expires = created + 300;
        const string ucpAgent = "profile=\"https://agent.example.com/ucp\"";
        const string sigAgentMemberValue = "\"https://agent.example.com/ucp\";type=jwks_uri";
        const string sigAgentHeader = $"sig1={sigAgentMemberValue}";
        var wbaParams = $"(\"@method\" \"@authority\" \"@path\" \"signature-agent\";key=\"sig1\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};expires={expires};keyid=\"{thumbprint}\";tag=\"web-bot-auth\"";
        var sigBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"signature-agent\";key=\"sig1\": {sigAgentMemberValue}\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            "\"content-type\": application/json\n" +
            $"\"@signature-params\": {wbaParams}";

        var sig = ecdsa.SignData(Encoding.UTF8.GetBytes(sigBase), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        // 1. Valid thumbprint keyid + Signature-Agent dictionary member + created/expires -> passes
        var validCtx = BuildManualContext(body, contentDigest, $"sig1={wbaParams}", $"sig1=:{Convert.ToBase64String(sig)}:", ucpAgent, sigAgentHeader);
        var validResult = signer.VerifyRequest(validCtx.Request, body, [wbaKey]);
        validResult.IsValid.ShouldBeTrue(validResult.ErrorMessage);

        // 2. Non-thumbprint keyid with tag="web-bot-auth" -> rejected
        var wrongKeyIdParams = $"(\"@method\" \"@authority\" \"@path\" \"signature-agent\";key=\"sig1\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};expires={expires};keyid=\"ignored-kid\";tag=\"web-bot-auth\"";
        var wrongSigBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"signature-agent\";key=\"sig1\": {sigAgentMemberValue}\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            "\"content-type\": application/json\n" +
            $"\"@signature-params\": {wrongKeyIdParams}";
        var wrongSig = ecdsa.SignData(Encoding.UTF8.GetBytes(wrongSigBase), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var invalidCtx = BuildManualContext(body, contentDigest, $"sig1={wrongKeyIdParams}", $"sig1=:{Convert.ToBase64String(wrongSig)}:", ucpAgent, sigAgentHeader);
        signer.VerifyRequest(invalidCtx.Request, body, [publicKey]).IsValid.ShouldBeFalse();

        // 3. WBA signature missing required expires parameter -> rejected
        var missingExpiresParams = $"(\"@method\" \"@authority\" \"@path\" \"signature-agent\";key=\"sig1\" \"ucp-agent\" \"content-digest\" \"content-type\");created={created};keyid=\"{thumbprint}\";tag=\"web-bot-auth\"";
        var missingExpiresBase =
            "\"@method\": POST\n" +
            "\"@authority\": shop.example.com\n" +
            "\"@path\": /api/v1/checkout-sessions\n" +
            $"\"signature-agent\";key=\"sig1\": {sigAgentMemberValue}\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            "\"content-type\": application/json\n" +
            $"\"@signature-params\": {missingExpiresParams}";
        var missingExpiresSig = ecdsa.SignData(Encoding.UTF8.GetBytes(missingExpiresBase), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var missingExpiresCtx = BuildManualContext(body, contentDigest, $"sig1={missingExpiresParams}", $"sig1=:{Convert.ToBase64String(missingExpiresSig)}:", ucpAgent, sigAgentHeader);
        signer.VerifyRequest(missingExpiresCtx.Request, body, [wbaKey]).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void VerifyRequest_UnsupportedAlgorithmKey_ReturnsAlgorithmUnsupported()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, _) = CreateSignerAndKey(ecdsa, "ed-key", "P-256", "ES256");

        var unsupportedKey = new UcpSigningKey
        {
            Kid = "ed-key",
            Kty = "OKP",
            Crv = "Ed25519",
            X = "11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo",
            Use = "sig",
            Alg = "EdDSA"
        };

        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ctx = BuildManualContext(
            [],
            null,
            $"sig1=(\"@method\" \"@authority\" \"@path\");created={created};keyid=\"ed-key\";alg=\"ed25519\"",
            "sig1=:AAAA:");

        var result = signer.VerifyRequest(ctx.Request, [], [unsupportedKey]);
        result.IsValid.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.AlgorithmUnsupported);
    }

    [Fact]
    public async Task SignAndVerifyResponse_RoundTripsCleanly()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "resp-k1", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"id":"sess-1","status":"incomplete"}""");
        var signed = await signer.SignResponseAsync(201, "application/json", body, "resp-k1");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["content-type"] = "application/json",
            [ProtocolHeaders.ContentDigest] = signed.ContentDigest!,
            [ProtocolHeaders.SignatureInput] = signed.SignatureInput,
            [ProtocolHeaders.Signature] = signed.Signature
        };

        var result = signer.VerifyResponse(201, headers, body, [publicKey]);
        result.IsValid.ShouldBeTrue(result.ErrorMessage);
    }

    [Fact]
    public void JcsCanonicalizer_SortsKeysLexicographicallyWithoutWhitespace()
    {
        var node = JsonNode.Parse("""{ "z": 1, "a": { "d": true, "b": "hi" }, "m": [3, 1, 2] }""")!;
        var canonical = JcsCanonicalizer.Canonicalize(node);
        canonical.ShouldBe("""{"a":{"b":"hi","d":true},"m":[3,1,2],"z":1}""");
    }

    [Fact]
    public async Task Ap2MerchantAuthorizationAndCheckoutMandate_VerifyValidAndRejectInvalid()
    {
        using var merchantEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agentEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (merchantSigner, merchantKey) = CreateSignerAndKey(merchantEcdsa, "merchant-k1", "P-256", "ES256");
        var (_, agentKey) = CreateSignerAndKey(agentEcdsa, "agent-k1", "P-256", "ES256");

        var checkoutNode = JsonNode.Parse("""
        {
            "id": "sess-ap2-1",
            "currency": "USD",
            "status": "ready_for_complete",
            "totals": [{ "type": "total", "amount": 2500 }]
        }
        """)!.AsObject();

        var merchantAuth = await merchantSigner.SignAp2MerchantAuthorizationAsync(checkoutNode, "merchant-k1");
        merchantSigner.VerifyAp2MerchantAuthorization(checkoutNode, merchantAuth, [merchantKey]).ShouldBeTrue();

        // Build valid SD-JWT checkout_mandate signed by agent key embedding checkout + merchant_authorization
        var validMandate = BuildSignedCheckoutMandate(
            agentEcdsa,
            "agent-k1",
            checkoutNode,
            merchantAuth,
            expUnix: DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds());

        var validResult = merchantSigner.VerifyAp2CheckoutMandate(
            validMandate,
            [agentKey],
            [merchantKey],
            expectedSessionId: "sess-ap2-1",
            expectedCurrency: "USD",
            expectedTotal: 2500);
        validResult.IsValid.ShouldBeTrue(validResult.ErrorMessage);

        // Wrong total -> mandate_scope_mismatch
        var mismatchTotal = merchantSigner.VerifyAp2CheckoutMandate(
            validMandate,
            [agentKey],
            [merchantKey],
            expectedSessionId: "sess-ap2-1",
            expectedCurrency: "USD",
            expectedTotal: 9999);
        mismatchTotal.IsValid.ShouldBeFalse();
        mismatchTotal.ErrorCode.ShouldBe(ProtocolMessageCodes.MandateScopeMismatch);

        // Expired mandate -> mandate_expired
        var expiredMandate = BuildSignedCheckoutMandate(
            agentEcdsa,
            "agent-k1",
            checkoutNode,
            merchantAuth,
            expUnix: DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        var expiredResult = merchantSigner.VerifyAp2CheckoutMandate(
            expiredMandate,
            [agentKey],
            [merchantKey],
            expectedSessionId: "sess-ap2-1",
            expectedCurrency: "USD",
            expectedTotal: 2500);
        expiredResult.IsValid.ShouldBeFalse();
        expiredResult.ErrorCode.ShouldBe(ProtocolMessageCodes.MandateExpired);
    }

    [Fact]
    public void S11_01_VerifyRequest_DuplicateSignatureInputLabel_WithExpiredFirstAndFreshSecond_FailsVerification()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "kid-dup-1", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"items":[{"id":"sku-1"}]}""");
        var contentDigest = UcpHttpMessageSigner.ComputeContentDigestHeader(body);
        var expiredCreated = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        var expiredExpires = expiredCreated + 300;
        var freshCreated = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var expiredParams =
            $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={expiredCreated};expires={expiredExpires};keyid=\"kid-dup-1\";tag=\"web-bot-auth\"";
        var forgedFreshParams =
            $"(\"@method\" \"@authority\" \"@path\" \"ucp-agent\" \"content-digest\" \"content-type\");created={freshCreated};keyid=\"kid-dup-1\"";

        var ucpAgent = "profile=\"https://agent.example.com/profile\"";
        var signatureBase =
            $"\"@method\": POST\n" +
            $"\"@authority\": shop.example.com\n" +
            $"\"@path\": /api/v1/checkout-sessions\n" +
            $"\"ucp-agent\": {ucpAgent}\n" +
            $"\"content-digest\": {contentDigest}\n" +
            $"\"content-type\": application/json\n" +
            $"\"@signature-params\": {expiredParams}";

        var sigBytes = ecdsa.SignData(
            Encoding.ASCII.GetBytes(signatureBase),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigHeader = $"sig1=:{Convert.ToBase64String(sigBytes)}:";
        var dupSigInput = $"sig1={expiredParams}, sig1={forgedFreshParams}";

        var ctx = BuildManualContext(body, contentDigest, dupSigInput, sigHeader, ucpAgent: ucpAgent);
        var result = signer.VerifyRequest(ctx.Request, body, [publicKey]);

        result.IsValid.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);
    }

    [Fact]
    public async Task S11_01_VerifyRequest_DuplicateSignatureHeaderLabel_FailsVerification()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "kid-dup-sig", "P-256", "ES256");

        var body = Encoding.UTF8.GetBytes("""{"ok":true}""");
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        req.Content = new ByteArrayContent(body);
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, "profile=\"https://agent.example.com/profile\"");

        var signed = await signer.SignRequestAsync(req, body, "kid-dup-sig");
        var ctx = ToHttpContext(req, body, signed);
        ctx.Request.Headers[ProtocolHeaders.Signature] = $"{signed.Signature}, {signed.Signature}";

        var result = signer.VerifyRequest(ctx.Request, body, [publicKey]);
        result.IsValid.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);
    }

    [Fact]
    public async Task S11_04_VerifyRequest_WhenXMerchelloStoreHeaderPresent_MustBeSignedAndRejectsTampering()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (signer, publicKey) = CreateSignerAndKey(ecdsa, "kid-store-1", "P-256", "ES256");
        var body = Encoding.UTF8.GetBytes("""{"items":[]}""");

        // Case 1: Request signed WITHOUT X-Merchello-Store, then replayed with X-Merchello-Store: store-b -> REJECT
        using var unsignedStoreReq = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        unsignedStoreReq.Content = new ByteArrayContent(body);
        unsignedStoreReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        unsignedStoreReq.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, "profile=\"https://agent.example.com/profile\"");

        var signedWithoutStore = await signer.SignRequestAsync(unsignedStoreReq, body, "kid-store-1");
        var replayedCtx = ToHttpContext(unsignedStoreReq, body, signedWithoutStore);
        replayedCtx.Request.Headers[Merchello.Core.Constants.MultiStore.StoreHeaderName] = "store-b";

        var replayResult = signer.VerifyRequest(replayedCtx.Request, body, [publicKey]);
        replayResult.IsValid.ShouldBeFalse();
        replayResult.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);

        // Case 2: Request signed WITH X-Merchello-Store: store-a -> passes for store-a, fails if tampered to store-b
        using var signedStoreReq = new HttpRequestMessage(HttpMethod.Post, "https://shop.example.com/api/v1/checkout-sessions");
        signedStoreReq.Content = new ByteArrayContent(body);
        signedStoreReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        signedStoreReq.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, "profile=\"https://agent.example.com/profile\"");
        signedStoreReq.Headers.TryAddWithoutValidation(Merchello.Core.Constants.MultiStore.StoreHeaderName, "store-a");

        var signedWithStore = await signer.SignRequestAsync(signedStoreReq, body, "kid-store-1");
        signedWithStore.SignatureInput.ShouldContain("\"x-merchello-store\"");

        var validCtx = ToHttpContext(signedStoreReq, body, signedWithStore);
        signer.VerifyRequest(validCtx.Request, body, [publicKey]).IsValid.ShouldBeTrue();

        var tamperedCtx = ToHttpContext(signedStoreReq, body, signedWithStore);
        tamperedCtx.Request.Headers[Merchello.Core.Constants.MultiStore.StoreHeaderName] = "store-b";
        var tamperedResult = signer.VerifyRequest(tamperedCtx.Request, body, [publicKey]);
        tamperedResult.IsValid.ShouldBeFalse();
        tamperedResult.ErrorCode.ShouldBe(ProtocolErrorCodes.SignatureInvalid);
    }

    private static string BuildSignedCheckoutMandate(
        ECDsa agentKey,
        string agentKid,
        JsonObject checkoutPayload,
        string merchantAuthorization,
        long expUnix)
    {
        var checkoutWithAp2 = checkoutPayload.DeepClone().AsObject();
        checkoutWithAp2["ap2"] = new JsonObject { ["merchant_authorization"] = merchantAuthorization };

        var headerJson = JsonSerializer.Serialize(new { alg = "ES256", typ = "vc+sd-jwt", kid = agentKid });
        var claimsNode = new JsonObject
        {
            ["iss"] = "https://agent.example.com/profile",
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["exp"] = expUnix,
            ["checkout"] = checkoutWithAp2
        };

        var headerB64 = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var payloadB64 = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(claimsNode.ToJsonString()));
        var signingInput = Encoding.UTF8.GetBytes($"{headerB64}.{payloadB64}");
        var sig = agentKey.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = JwkThumbprintHelper.Base64UrlEncode(sig);
        return $"{headerB64}.{payloadB64}.{sigB64}~";
    }

    private static (UcpHttpMessageSigner Signer, UcpSigningKey PublicKey) CreateSignerAndKey(
        ECDsa ecdsa,
        string keyId,
        string crv,
        string alg)
    {
        var keyStore = new Mock<ISigningKeyStore>();
        keyStore.Setup(x => x.GetCurrentKeyIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(keyId);
        keyStore.Setup(x => x.GetEcdsaPrivateKeyAsync(keyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var copy = ECDsa.Create();
                copy.ImportParameters(ecdsa.ExportParameters(true));
                return copy;
            });

        var p = ecdsa.ExportParameters(false);
        var publicKey = new UcpSigningKey
        {
            Kid = keyId,
            Kty = "EC",
            Crv = crv,
            X = JwkThumbprintHelper.Base64UrlEncode(p.Q.X!),
            Y = JwkThumbprintHelper.Base64UrlEncode(p.Q.Y!),
            Use = "sig",
            Alg = alg,
            KeyOps = ["verify"]
        };

        return (new UcpHttpMessageSigner(keyStore.Object, Mock.Of<ILogger<UcpHttpMessageSigner>>()), publicKey);
    }

    private static DefaultHttpContext ToHttpContext(HttpRequestMessage outbound, byte[] body, UcpSignedHttpHeaders signed)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = outbound.RequestUri!.Scheme;
        ctx.Request.Host = new HostString(outbound.RequestUri.Authority);
        ctx.Request.Path = outbound.RequestUri.AbsolutePath;
        ctx.Request.Method = outbound.Method.Method;
        ctx.Request.Body = new MemoryStream(body);
        ctx.Request.ContentLength = body.Length;
        if (outbound.Content?.Headers.ContentType != null)
        {
            ctx.Request.ContentType = outbound.Content.Headers.ContentType.ToString();
        }
        foreach (var h in outbound.Headers)
        {
            ctx.Request.Headers[h.Key] = string.Join(", ", h.Value);
        }
        ctx.Request.Headers[ProtocolHeaders.SignatureInput] = signed.SignatureInput;
        ctx.Request.Headers[ProtocolHeaders.Signature] = signed.Signature;
        if (!string.IsNullOrEmpty(signed.ContentDigest))
        {
            ctx.Request.Headers[ProtocolHeaders.ContentDigest] = signed.ContentDigest;
        }
        return ctx;
    }

    private static DefaultHttpContext BuildManualContext(
        byte[] body,
        string? contentDigest,
        string sigInput,
        string sig,
        string? ucpAgent = null,
        string? signatureAgent = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("shop.example.com");
        ctx.Request.Path = "/api/v1/checkout-sessions";
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Body = new MemoryStream(body);
        ctx.Request.ContentLength = body.Length;
        if (body.Length > 0)
        {
            ctx.Request.ContentType = "application/json";
        }
        ctx.Request.Headers[ProtocolHeaders.SignatureInput] = sigInput;
        ctx.Request.Headers[ProtocolHeaders.Signature] = sig;
        if (!string.IsNullOrEmpty(ucpAgent))
        {
            ctx.Request.Headers[ProtocolHeaders.UcpAgent] = ucpAgent;
        }
        if (!string.IsNullOrEmpty(signatureAgent))
        {
            ctx.Request.Headers[ProtocolHeaders.SignatureAgent] = signatureAgent;
        }
        if (!string.IsNullOrEmpty(contentDigest))
        {
            ctx.Request.Headers[ProtocolHeaders.ContentDigest] = contentDigest;
        }
        return ctx;
    }
}
