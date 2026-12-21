using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using StructuredFieldValues;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Full RFC 9421 HTTP Message Signatures + RFC 9530 Content-Digest + RFC 8785 JCS AP2 Mandate
/// implementation compliant with UCP v2026-08-25 signatures.md and ap2-mandates.md.
/// </summary>
public class UcpHttpMessageSigner(
    ISigningKeyStore keyStore,
    ILogger<UcpHttpMessageSigner> logger) : IUcpHttpMessageSigner
{
    private const string DefaultSignatureLabel = "sig1";
    private const string WebBotAuthTag = "web-bot-auth";
    private static readonly TimeSpan MaxSignatureAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxSignatureLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxMandateLifetime = TimeSpan.FromHours(24);

    public async Task<UcpSignedHttpHeaders> SignRequestAsync(
        HttpRequestMessage request,
        byte[] bodyBytes,
        string? keyId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri == null || !request.RequestUri.IsAbsoluteUri)
        {
            throw new ArgumentException("HttpRequestMessage.RequestUri must be an absolute URI.", nameof(request));
        }

        var effectiveKeyId = string.IsNullOrWhiteSpace(keyId)
            ? await keyStore.GetCurrentKeyIdAsync(ct)
            : keyId;

        string? contentDigest = null;
        if (bodyBytes.Length > 0)
        {
            contentDigest = ComputeContentDigestHeader(bodyBytes);
            request.Headers.Remove(ProtocolHeaders.ContentDigest);
            request.Headers.TryAddWithoutValidation(ProtocolHeaders.ContentDigest, contentDigest);
        }

        var coveredComponents = new List<string> { "@method", "@authority", "@path" };
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["@method"] = request.Method.Method.ToUpperInvariant(),
            ["@authority"] = FormatAuthority(request.RequestUri),
            ["@path"] = NormalizePath(request.RequestUri.AbsolutePath)
        };

        if (!string.IsNullOrEmpty(request.RequestUri.Query))
        {
            coveredComponents.Add("@query");
            values["@query"] = request.RequestUri.Query;
        }

        AddOptionalHeaderComponent(request, ProtocolHeaders.UcpAgent, "ucp-agent", coveredComponents, values);
        AddOptionalHeaderComponent(request, ProtocolHeaders.SignatureAgent, "signature-agent", coveredComponents, values);
        AddOptionalHeaderComponent(request, ProtocolHeaders.IdempotencyKey, "idempotency-key", coveredComponents, values);
        AddOptionalHeaderComponent(request, ProtocolHeaders.WebhookId, "webhook-id", coveredComponents, values);
        AddOptionalHeaderComponent(request, ProtocolHeaders.WebhookTimestamp, "webhook-timestamp", coveredComponents, values);
        AddOptionalHeaderComponent(request, Constants.MultiStore.StoreHeaderName, Constants.MultiStore.StoreHeaderName.ToLowerInvariant(), coveredComponents, values);

        if (bodyBytes.Length > 0)
        {
            coveredComponents.Add("content-digest");
            values["content-digest"] = contentDigest!;

            var contentType = request.Content?.Headers.ContentType?.ToString()
                              ?? GetHeaderValue(request, ProtocolHeaders.ContentType)
                              ?? "application/json";
            coveredComponents.Add("content-type");
            values["content-type"] = contentType;
        }

        var signed = await CreateSignatureAsync(coveredComponents, values, effectiveKeyId, contentDigest, ct);

        request.Headers.Remove(ProtocolHeaders.SignatureInput);
        request.Headers.Remove(ProtocolHeaders.Signature);
        request.Headers.TryAddWithoutValidation(ProtocolHeaders.SignatureInput, signed.SignatureInput);
        request.Headers.TryAddWithoutValidation(ProtocolHeaders.Signature, signed.Signature);

        return signed;
    }

    public async Task<UcpSignedHttpHeaders> SignResponseAsync(
        int statusCode,
        string? contentType,
        byte[] bodyBytes,
        string? keyId = null,
        CancellationToken ct = default)
    {
        var effectiveKeyId = string.IsNullOrWhiteSpace(keyId)
            ? await keyStore.GetCurrentKeyIdAsync(ct)
            : keyId;

        string? contentDigest = null;
        var coveredComponents = new List<string> { "@status" };
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["@status"] = statusCode.ToString(CultureInfo.InvariantCulture)
        };

        if (bodyBytes.Length > 0)
        {
            contentDigest = ComputeContentDigestHeader(bodyBytes);
            coveredComponents.Add("content-digest");
            values["content-digest"] = contentDigest;

            coveredComponents.Add("content-type");
            values["content-type"] = string.IsNullOrWhiteSpace(contentType)
                ? "application/json"
                : contentType.Trim();
        }

        return await CreateSignatureAsync(coveredComponents, values, effectiveKeyId, contentDigest, ct);
    }

    public UcpHttpSignatureVerificationResult VerifyRequest(
        HttpRequest request,
        byte[] rawBodyBytes,
        IReadOnlyList<UcpSigningKey> signingKeys)
    {
        if (!TryGetCombinedHeader(request.Headers, ProtocolHeaders.SignatureInput, out var signatureInputHeader) ||
            !TryGetCombinedHeader(request.Headers, ProtocolHeaders.Signature, out var signatureHeader))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureMissing,
                $"Missing required {ProtocolHeaders.SignatureInput} or {ProtocolHeaders.Signature} header.",
                StatusCodes.Status401Unauthorized);
        }

        var hasBody = rawBodyBytes.Length > 0;
        if (hasBody)
        {
            if (!TryGetCombinedHeader(request.Headers, ProtocolHeaders.ContentDigest, out var contentDigestHeader) ||
                !VerifyContentDigest(contentDigestHeader, rawBodyBytes))
            {
                return UcpHttpSignatureVerificationResult.Failed(
                    ProtocolErrorCodes.DigestMismatch,
                    "Missing or mismatched Content-Digest header for request body.",
                    StatusCodes.Status400BadRequest);
            }
        }
        else if (TryGetCombinedHeader(request.Headers, ProtocolHeaders.ContentDigest, out var emptyDigestHeader) &&
                 !VerifyContentDigest(emptyDigestHeader, rawBodyBytes))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.DigestMismatch,
                "Content-Digest header does not match empty request body.",
                StatusCodes.Status400BadRequest);
        }

        var requiredComponents = new HashSet<string>(StringComparer.Ordinal)
        {
            "@method",
            "@authority",
            "@path"
        };

        if (request.QueryString.HasValue && !string.IsNullOrEmpty(request.QueryString.Value))
        {
            requiredComponents.Add("@query");
        }

        if (TryGetCombinedHeader(request.Headers, ProtocolHeaders.UcpAgent, out _))
        {
            requiredComponents.Add("ucp-agent");
        }

        var requireSignatureAgent = TryGetCombinedHeader(request.Headers, ProtocolHeaders.SignatureAgent, out _);

        if (TryGetCombinedHeader(request.Headers, ProtocolHeaders.IdempotencyKey, out _))
        {
            requiredComponents.Add("idempotency-key");
        }

        if (TryGetCombinedHeader(request.Headers, Constants.MultiStore.StoreHeaderName, out _))
        {
            requiredComponents.Add(Constants.MultiStore.StoreHeaderName.ToLowerInvariant());
        }

        if (hasBody)
        {
            requiredComponents.Add("content-digest");
            requiredComponents.Add("content-type");
        }

        return VerifySignatureSet(
            signatureInputHeader,
            signatureHeader,
            signingKeys,
            requiredComponents,
            requireSignatureAgent,
            component => ResolveRequestComponentValue(request, component));
    }

    public UcpHttpSignatureVerificationResult VerifyResponse(
        int statusCode,
        IReadOnlyDictionary<string, string> headers,
        byte[] rawBodyBytes,
        IReadOnlyList<UcpSigningKey> signingKeys)
    {
        var headerLookup = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);

        if (!headerLookup.TryGetValue(ProtocolHeaders.SignatureInput, out var signatureInputHeader) ||
            string.IsNullOrWhiteSpace(signatureInputHeader) ||
            !headerLookup.TryGetValue(ProtocolHeaders.Signature, out var signatureHeader) ||
            string.IsNullOrWhiteSpace(signatureHeader))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureMissing,
                $"Missing required {ProtocolHeaders.SignatureInput} or {ProtocolHeaders.Signature} header.",
                StatusCodes.Status401Unauthorized);
        }

        var hasBody = rawBodyBytes.Length > 0;
        if (hasBody &&
            (!headerLookup.TryGetValue(ProtocolHeaders.ContentDigest, out var contentDigestHeader) ||
             !VerifyContentDigest(contentDigestHeader, rawBodyBytes)))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.DigestMismatch,
                "Missing or mismatched Content-Digest header for response body.",
                StatusCodes.Status400BadRequest);
        }

        var requiredComponents = new HashSet<string>(StringComparer.Ordinal) { "@status" };
        if (hasBody)
        {
            requiredComponents.Add("content-digest");
            requiredComponents.Add("content-type");
        }

        return VerifySignatureSet(
            signatureInputHeader,
            signatureHeader,
            signingKeys,
            requiredComponents,
            requireSignatureAgent: false,
            component => ResolveResponseComponentValue(statusCode, headerLookup, component));
    }

    public async Task<string> SignAp2MerchantAuthorizationAsync(
        JsonObject checkoutPayloadWithoutAp2,
        string? keyId = null,
        CancellationToken ct = default)
    {
        var effectiveKeyId = string.IsNullOrWhiteSpace(keyId)
            ? await keyStore.GetCurrentKeyIdAsync(ct)
            : keyId;

        var headerJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["alg"] = "ES256",
            ["kid"] = effectiveKeyId
        });
        var encodedHeader = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));

        var canonicalPayload = JcsCanonicalizer.CanonicalizeToUtf8Bytes(checkoutPayloadWithoutAp2);
        var encodedPayload = JwkThumbprintHelper.Base64UrlEncode(canonicalPayload);

        var signingInput = Encoding.ASCII.GetBytes($"{encodedHeader}.{encodedPayload}");
        var signatureBytes = await SignRawBytesAsync(effectiveKeyId, signingInput, ct);
        var encodedSignature = JwkThumbprintHelper.Base64UrlEncode(signatureBytes);

        return $"{encodedHeader}..{encodedSignature}";
    }

    public bool VerifyAp2MerchantAuthorization(
        JsonObject checkoutPayloadWithoutAp2,
        string detachedJws,
        IReadOnlyList<UcpSigningKey> signingKeys)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(detachedJws))
            {
                return false;
            }

            var parts = detachedJws.Split('.');
            if (parts.Length != 3 || parts[1].Length != 0 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[2]))
            {
                return false;
            }

            if (!JwkThumbprintHelper.TryBase64UrlDecode(parts[0], out var headerBytes) ||
                !JwkThumbprintHelper.TryBase64UrlDecode(parts[2], out var signatureBytes))
            {
                return false;
            }

            using var headerDoc = JsonDocument.Parse(headerBytes);
            var header = headerDoc.RootElement;
            var alg = header.TryGetProperty("alg", out var algProp) ? algProp.GetString() : null;
            var kid = header.TryGetProperty("kid", out var kidProp) ? kidProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(alg) || string.IsNullOrWhiteSpace(kid))
            {
                return false;
            }

            var key = signingKeys.FirstOrDefault(k => string.Equals(k.Kid, kid, StringComparison.Ordinal));
            if (key == null || !key.IsVerificationCapable())
            {
                return false;
            }

            if (!JwkThumbprintHelper.TryCreateEcdsaPublicKey(
                    key,
                    out var ecdsa,
                    out var hashAlg,
                    out var expectedJwaAlg,
                    out _,
                    out var expectedRawLen) ||
                ecdsa == null)
            {
                return false;
            }

            using (ecdsa)
            {
                if (!string.Equals(alg, expectedJwaAlg, StringComparison.Ordinal) ||
                    signatureBytes.Length != expectedRawLen)
                {
                    return false;
                }

                var canonicalPayload = JcsCanonicalizer.CanonicalizeToUtf8Bytes(checkoutPayloadWithoutAp2);
                var encodedPayload = JwkThumbprintHelper.Base64UrlEncode(canonicalPayload);
                var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{encodedPayload}");

                return ecdsa.VerifyData(
                    signingInput,
                    signatureBytes,
                    hashAlg,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to verify AP2 merchant_authorization detached JWS");
            return false;
        }
    }

    public (bool IsValid, string? ErrorCode, string? ErrorMessage) VerifyAp2CheckoutMandate(
        string checkoutMandateSdJwt,
        IReadOnlyList<UcpSigningKey> agentKeys,
        IReadOnlyList<UcpSigningKey> merchantKeys,
        string expectedSessionId,
        string expectedCurrency,
        long expectedTotal)
    {
        if (string.IsNullOrWhiteSpace(checkoutMandateSdJwt))
        {
            return (false, ProtocolMessageCodes.MandateRequired, "AP2 checkout_mandate is required to complete this checkout.");
        }

        // SD-JWT+kb format: <issuer-jwt>[~<disclosure>...][~<kb-jwt>]
        // Split without removing empty entries so trailing '~' distinguishes absent kb-jwt from a present kb-jwt.
        var rawSdParts = checkoutMandateSdJwt.Split('~');
        if (rawSdParts.Length == 0 || string.IsNullOrWhiteSpace(rawSdParts[0]))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "Malformed AP2 checkout_mandate format.");
        }

        string? kbJwt = null;
        string? sdJwtPrefixForHash = null;
        if (rawSdParts.Length >= 2)
        {
            var trailingPart = rawSdParts[^1];
            if (!string.IsNullOrEmpty(trailingPart))
            {
                // Per RFC 9901 (SD-JWT), any non-empty final segment after the last '~' MUST be a 3-part kb-jwt.
                if (trailingPart.Split('.').Length != 3)
                {
                    return (false, ProtocolMessageCodes.MandateInvalidSignature, "Malformed AP2 checkout_mandate SD-JWT key-binding segment.");
                }

                kbJwt = trailingPart;
                var lastTildeIndex = checkoutMandateSdJwt.LastIndexOf('~');
                sdJwtPrefixForHash = checkoutMandateSdJwt[..(lastTildeIndex + 1)];
            }
        }

        var jwtParts = rawSdParts[0].Split('.');
        if (jwtParts.Length != 3 ||
            !JwkThumbprintHelper.TryBase64UrlDecode(jwtParts[0], out var headerBytes) ||
            !JwkThumbprintHelper.TryBase64UrlDecode(jwtParts[1], out var payloadBytes) ||
            !JwkThumbprintHelper.TryBase64UrlDecode(jwtParts[2], out var signatureBytes))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate is not a valid JWS/SD-JWT.");
        }

        try
        {
            using var headerDoc = JsonDocument.Parse(headerBytes);
            var alg = headerDoc.RootElement.TryGetProperty("alg", out var algProp) ? algProp.GetString() : null;
            var kid = headerDoc.RootElement.TryGetProperty("kid", out var kidProp) ? kidProp.GetString() : null;

            if (string.IsNullOrWhiteSpace(alg) || string.IsNullOrWhiteSpace(kid))
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate header must contain 'alg' and 'kid'.");
            }

            var signingKey = agentKeys.FirstOrDefault(k => string.Equals(k.Kid, kid, StringComparison.Ordinal));
            if (signingKey == null || !signingKey.IsVerificationCapable())
            {
                return (false, ProtocolMessageCodes.AgentMissingKey, $"No verification-capable agent key found for kid '{kid}'.");
            }

            if (!JwkThumbprintHelper.TryCreateEcdsaPublicKey(
                    signingKey,
                    out var ecdsa,
                    out var hashAlg,
                    out var expectedJwaAlg,
                    out _,
                    out var expectedRawLen) ||
                ecdsa == null)
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, $"Unsupported key algorithm for AP2 mandate kid '{kid}'.");
            }

            using (ecdsa)
            {
                if (!string.Equals(alg, expectedJwaAlg, StringComparison.Ordinal) ||
                    signatureBytes.Length != expectedRawLen)
                {
                    return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate algorithm or signature encoding is invalid.");
                }

                var signingInput = Encoding.ASCII.GetBytes($"{jwtParts[0]}.{jwtParts[1]}");
                if (!ecdsa.VerifyData(signingInput, signatureBytes, hashAlg, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate cryptographic signature verification failed.");
                }
            }

            var payloadNode = JsonNode.Parse(payloadBytes) as JsonObject;
            if (payloadNode == null)
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate payload is not a JSON object.");
            }

            // Require a valid bounded expiration claim (fail closed when exp is absent or unreasonably distant)
            if (payloadNode["exp"] is not JsonValue expVal || !expVal.TryGetValue<long>(out var expUnix))
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate must contain a numeric 'exp' claim.");
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (nowUnix > expUnix)
            {
                return (false, ProtocolMessageCodes.MandateExpired, "AP2 checkout_mandate has expired.");
            }

            if (expUnix > nowUnix + (long)MaxMandateLifetime.TotalSeconds)
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate 'exp' exceeds the maximum allowed lifetime.");
            }

            // Verify SD-JWT+kb holder Key Binding JWT when cnf.jwk or a trailing kb-jwt is present
            var cnfJwkNode = payloadNode["cnf"]?["jwk"] as JsonObject;
            if (cnfJwkNode != null || kbJwt != null)
            {
                var kbResult = VerifySdJwtKeyBinding(kbJwt, sdJwtPrefixForHash, cnfJwkNode, nowUnix);
                if (!kbResult.IsValid)
                {
                    return kbResult;
                }
            }

            // Extract embedded checkout object (either under "checkout" claim or at payload root)
            var checkoutObj = payloadNode["checkout"] as JsonObject ?? payloadNode;
            var mandateSessionId = checkoutObj["id"]?.GetValue<string>();
            if (!string.Equals(mandateSessionId, expectedSessionId, StringComparison.OrdinalIgnoreCase))
            {
                return (false, ProtocolMessageCodes.MandateScopeMismatch, "AP2 checkout_mandate checkout id does not match this session.");
            }

            // Require matching currency (fail closed when absent)
            var mandateCurrency = checkoutObj["currency"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(mandateCurrency) ||
                !string.Equals(mandateCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                return (false, ProtocolMessageCodes.MandateScopeMismatch, "AP2 checkout_mandate currency is missing or does not match current checkout.");
            }

            // Require embedded total matching current checkout total (fail closed when absent)
            long? mandateTotal = null;
            if (checkoutObj["totals"] is JsonArray totalsArray)
            {
                foreach (var entry in totalsArray)
                {
                    if (entry is JsonObject totalObj &&
                        string.Equals(totalObj["type"]?.GetValue<string>(), "total", StringComparison.OrdinalIgnoreCase) &&
                        totalObj["amount"] is JsonValue amountVal &&
                        amountVal.TryGetValue<long>(out var amt))
                    {
                        mandateTotal = amt;
                        break;
                    }
                }
            }

            if (!mandateTotal.HasValue || mandateTotal.Value != expectedTotal)
            {
                return (false, ProtocolMessageCodes.MandateScopeMismatch, "AP2 checkout_mandate total is missing or does not match current checkout total.");
            }

            // Verify embedded ap2.merchant_authorization against our own merchant public keys
            var merchantAuth = checkoutObj["ap2"]?["merchant_authorization"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(merchantAuth))
            {
                return (false, ProtocolMessageCodes.MerchantAuthorizationMissing, "AP2 checkout_mandate is missing ap2.merchant_authorization.");
            }

            var checkoutCopy = JsonNode.Parse(checkoutObj.ToJsonString()) as JsonObject;
            checkoutCopy?.Remove("ap2");
            if (checkoutCopy == null || !VerifyAp2MerchantAuthorization(checkoutCopy, merchantAuth, merchantKeys))
            {
                return (false, ProtocolMessageCodes.MerchantAuthorizationInvalid, "AP2 embedded merchant_authorization signature is invalid.");
            }

            return (true, null, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error verifying AP2 checkout_mandate");
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "Failed to verify AP2 checkout_mandate.");
        }
    }

    private static (bool IsValid, string? ErrorCode, string? ErrorMessage) VerifySdJwtKeyBinding(
        string? kbJwt,
        string? sdJwtPrefixForHash,
        JsonObject? cnfJwkNode,
        long nowUnix)
    {
        if (string.IsNullOrWhiteSpace(kbJwt) || string.IsNullOrEmpty(sdJwtPrefixForHash))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate with holder confirmation ('cnf.jwk') requires a valid Key Binding JWT.");
        }

        if (cnfJwkNode == null)
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate includes a Key Binding JWT but is missing the 'cnf.jwk' holder key claim.");
        }

        var kbParts = kbJwt.Split('.');
        if (kbParts.Length != 3 ||
            !JwkThumbprintHelper.TryBase64UrlDecode(kbParts[0], out var kbHeaderBytes) ||
            !JwkThumbprintHelper.TryBase64UrlDecode(kbParts[1], out var kbPayloadBytes) ||
            !JwkThumbprintHelper.TryBase64UrlDecode(kbParts[2], out var kbSigBytes))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate Key Binding JWT is malformed.");
        }

        using var kbHeaderDoc = JsonDocument.Parse(kbHeaderBytes);
        var kbTyp = kbHeaderDoc.RootElement.TryGetProperty("typ", out var typProp) ? typProp.GetString() : null;
        var kbAlg = kbHeaderDoc.RootElement.TryGetProperty("alg", out var algProp) ? algProp.GetString() : null;
        if (!string.Equals(kbTyp, "kb+jwt", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(kbAlg))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT header must specify typ='kb+jwt' and 'alg'.");
        }

        var holderKey = new UcpSigningKey
        {
            Kid = cnfJwkNode["kid"]?.GetValue<string>() ?? "cnf",
            Kty = cnfJwkNode["kty"]?.GetValue<string>() ?? string.Empty,
            Crv = cnfJwkNode["crv"]?.GetValue<string>(),
            X = cnfJwkNode["x"]?.GetValue<string>(),
            Y = cnfJwkNode["y"]?.GetValue<string>(),
            Use = cnfJwkNode["use"]?.GetValue<string>() ?? "sig",
            Alg = cnfJwkNode["alg"]?.GetValue<string>()
        };

        if (!JwkThumbprintHelper.TryCreateEcdsaPublicKey(
                holderKey,
                out var holderEcdsa,
                out var holderHashAlg,
                out var expectedHolderJwaAlg,
                out _,
                out var expectedHolderRawLen) ||
            holderEcdsa == null)
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 checkout_mandate 'cnf.jwk' holder key is invalid or unsupported.");
        }

        using (holderEcdsa)
        {
            if (!string.Equals(kbAlg, expectedHolderJwaAlg, StringComparison.Ordinal) ||
                kbSigBytes.Length != expectedHolderRawLen)
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT algorithm or signature length does not match 'cnf.jwk'.");
            }

            var kbSigningInput = Encoding.ASCII.GetBytes($"{kbParts[0]}.{kbParts[1]}");
            if (!holderEcdsa.VerifyData(kbSigningInput, kbSigBytes, holderHashAlg, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT signature verification failed.");
            }
        }

        var kbPayload = JsonNode.Parse(kbPayloadBytes) as JsonObject;
        if (kbPayload == null)
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT payload is not a JSON object.");
        }

        // Validate sd_hash against SHA-256 of the preceding SD-JWT (including trailing '~')
        var sdHashClaim = kbPayload["sd_hash"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(sdHashClaim))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT is missing required 'sd_hash' claim.");
        }

        var expectedSdHash = JwkThumbprintHelper.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(sdJwtPrefixForHash)));
        var actualSdHashBytes = Encoding.ASCII.GetBytes(sdHashClaim);
        var expectedSdHashBytes = Encoding.ASCII.GetBytes(expectedSdHash);
        if (actualSdHashBytes.Length != expectedSdHashBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualSdHashBytes, expectedSdHashBytes))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT 'sd_hash' does not match the presented SD-JWT.");
        }

        // Validate iat freshness
        if (kbPayload["iat"] is not JsonValue iatVal || !iatVal.TryGetValue<long>(out var iatUnix))
        {
            return (false, ProtocolMessageCodes.MandateInvalidSignature, "AP2 Key Binding JWT must contain a numeric 'iat' claim.");
        }

        if (iatUnix < nowUnix - (long)MaxSignatureAge.TotalSeconds ||
            iatUnix > nowUnix + (long)MaxFutureSkew.TotalSeconds)
        {
            return (false, ProtocolMessageCodes.MandateExpired, "AP2 Key Binding JWT 'iat' is outside the acceptable freshness window.");
        }

        if (kbPayload["exp"] is JsonValue kbExpVal &&
            kbExpVal.TryGetValue<long>(out var kbExpUnix) &&
            nowUnix > kbExpUnix)
        {
            return (false, ProtocolMessageCodes.MandateExpired, "AP2 Key Binding JWT has expired.");
        }

        // Require non-empty audience binding
        var aud = kbPayload["aud"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(aud))
        {
            return (false, ProtocolMessageCodes.MandateScopeMismatch, "AP2 Key Binding JWT must contain a non-empty 'aud' claim.");
        }

        return (true, null, null);
    }

    public static string ComputeContentDigestHeader(ReadOnlySpan<byte> bodyBytes)
    {
        var hash = SHA256.HashData(bodyBytes);
        return $"sha-256=:{Convert.ToBase64String(hash)}:";
    }

    public static bool VerifyContentDigest(string contentDigestHeader, ReadOnlySpan<byte> rawBodyBytes)
    {
        if (string.IsNullOrWhiteSpace(contentDigestHeader))
        {
            return false;
        }

        var error = SfvParser.ParseDictionary(contentDigestHeader, out var dict);
        if (error != null || dict == null)
        {
            return false;
        }

        foreach (var (key, item) in dict)
        {
            if (!string.Equals(key, "sha-256", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (item.Value is ReadOnlyMemory<byte> expectedBytes)
            {
                var actualHash = SHA256.HashData(rawBodyBytes);
                return expectedBytes.Length == actualHash.Length &&
                       CryptographicOperations.FixedTimeEquals(expectedBytes.Span, actualHash);
            }
        }

        return false;
    }

    private async Task<UcpSignedHttpHeaders> CreateSignatureAsync(
        IReadOnlyList<string> coveredComponents,
        IReadOnlyDictionary<string, string> componentValues,
        string keyId,
        string? contentDigest,
        CancellationToken ct)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var innerList = string.Join(" ", coveredComponents.Select(c => $"\"{c}\""));
        // Per UCP v2026-08-25 signatures.md, algorithm is derived from JWK kty/crv and alg is omitted from Signature-Input.
        var signatureParams = $"({innerList});created={created};keyid=\"{EscapeSfvString(keyId)}\"";

        var sb = new StringBuilder(256);
        foreach (var component in coveredComponents)
        {
            sb.Append('"').Append(component).Append("\": ").Append(componentValues[component]).Append('\n');
        }
        sb.Append("\"@signature-params\": ").Append(signatureParams);

        var baseBytes = Encoding.ASCII.GetBytes(sb.ToString());
        var rawSig = await SignRawBytesAsync(keyId, baseBytes, ct);
        var encodedSig = Convert.ToBase64String(rawSig);

        return new UcpSignedHttpHeaders
        {
            SignatureInput = $"{DefaultSignatureLabel}={signatureParams}",
            Signature = $"{DefaultSignatureLabel}=:{encodedSig}:",
            ContentDigest = contentDigest,
            KeyId = keyId
        };
    }

    private async Task<byte[]> SignRawBytesAsync(string keyId, byte[] data, CancellationToken ct)
    {
        if (keyStore is SigningKeyStore concreteStore)
        {
            return await concreteStore.SignDataAsync(keyId, data, ct);
        }

        using var key = await keyStore.GetEcdsaPrivateKeyAsync(keyId, ct);
        return key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private UcpHttpSignatureVerificationResult VerifySignatureSet(
        string signatureInputHeader,
        string signatureHeader,
        IReadOnlyList<UcpSigningKey> signingKeys,
        HashSet<string> requiredComponents,
        bool requireSignatureAgent,
        Func<ParsedComponentRef, string?> resolveComponentValue)
    {
        // Validate RFC 8941 syntax of both headers first
        var sigParseError = SfvParser.ParseDictionary(signatureHeader, out var signatureDict);
        if (sigParseError != null || signatureDict == null || signatureDict.Count == 0)
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureInvalid,
                "Malformed RFC 9421 Signature header.",
                StatusCodes.Status401Unauthorized);
        }

        var inputParseError = SfvParser.ParseDictionary(signatureInputHeader, out var parsedInputDict);
        if (inputParseError != null || parsedInputDict == null || parsedInputDict.Count == 0)
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureInvalid,
                "Malformed RFC 9421 Signature-Input header.",
                StatusCodes.Status401Unauthorized);
        }

        var rawSignatureMembers = SplitRawDictionaryMembers(signatureHeader);
        if (rawSignatureMembers.Count == 0 || HasDuplicateDictionaryLabels(rawSignatureMembers))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureInvalid,
                "Duplicate or malformed signature label in RFC 9421 Signature header.",
                StatusCodes.Status401Unauthorized);
        }

        var rawInputMembers = SplitRawDictionaryMembers(signatureInputHeader);
        if (rawInputMembers.Count == 0 || HasDuplicateDictionaryLabels(rawInputMembers))
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureInvalid,
                "Duplicate or malformed signature label in RFC 9421 Signature-Input header.",
                StatusCodes.Status401Unauthorized);
        }

        if (rawInputMembers.Count != parsedInputDict.Count || rawSignatureMembers.Count != signatureDict.Count)
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.SignatureInvalid,
                "Inconsistent RFC 9421 signature dictionary member count.",
                StatusCodes.Status401Unauthorized);
        }

        var sawKeyNotFound = false;
        var sawAlgorithmUnsupported = false;
        string? lastErrorMessage = null;

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Evaluate all candidate signatures per RFC 9421 §4.3 (succeed if ANY candidate validates)
        foreach (var (label, rawParamsValue) in rawInputMembers)
        {
            // Re-parse the exact raw member individually so parameter validation and @signature-params hashing
            // are guaranteed to operate on the identical member with zero parser differential.
            var memberParseError = SfvParser.ParseDictionary($"{label}={rawParamsValue}", out var memberDict);
            if (memberParseError != null ||
                memberDict == null ||
                memberDict.Count != 1 ||
                !memberDict.TryGetValue(label, out var inputEntry) ||
                !parsedInputDict.ContainsKey(label) ||
                !signatureDict.TryGetValue(label, out var sigEntry) ||
                sigEntry.Value is not ReadOnlyMemory<byte> rawSigBytes)
            {
                lastErrorMessage = $"Signature label '{label}' missing matching byte sequence in Signature header.";
                continue;
            }

            if (inputEntry.Value is not IReadOnlyList<ParsedItem> componentItems)
            {
                lastErrorMessage = $"Signature-Input entry '{label}' is not an inner list.";
                continue;
            }

            // Validate signature parameters: created, expires, keyid, alg, tag
            var parameters = inputEntry.Parameters;
            var algParam = GetStringParameter(parameters, "alg");
            var tagParam = GetStringParameter(parameters, "tag");
            var isWebBotAuth = string.Equals(tagParam, WebBotAuthTag, StringComparison.Ordinal);

            // Require a valid fresh integer 'created' parameter for ALL RFC 9421 signatures to prevent indefinite replay.
            var hasCreated = TryGetLongParameter(parameters, "created", out var createdUnix);
            if (!hasCreated)
            {
                lastErrorMessage = isWebBotAuth
                    ? $"Web Bot Auth signature '{label}' is missing required integer 'created' parameter."
                    : $"Signature '{label}' is missing required integer 'created' parameter.";
                continue;
            }

            if (createdUnix < nowUnix - (long)MaxSignatureAge.TotalSeconds ||
                createdUnix > nowUnix + (long)MaxFutureSkew.TotalSeconds)
            {
                lastErrorMessage = $"Signature '{label}' timestamp is outside the acceptable freshness window.";
                continue;
            }

            var hasExpires = TryGetLongParameter(parameters, "expires", out var expiresUnix);
            if (hasExpires)
            {
                if (expiresUnix <= createdUnix)
                {
                    lastErrorMessage = $"Signature '{label}' has an invalid 'expires' timestamp (must be greater than 'created').";
                    continue;
                }

                if (expiresUnix - createdUnix > (long)MaxSignatureLifetime.TotalSeconds)
                {
                    lastErrorMessage = $"Signature '{label}' lifetime exceeds the maximum allowed window.";
                    continue;
                }

                if (nowUnix > expiresUnix)
                {
                    lastErrorMessage = $"Signature '{label}' has expired.";
                    continue;
                }
            }
            else if (isWebBotAuth)
            {
                lastErrorMessage = $"Web Bot Auth signature '{label}' is missing required integer 'expires' parameter.";
                continue;
            }

            var keyId = GetStringParameter(parameters, "keyid");
            if (string.IsNullOrWhiteSpace(keyId))
            {
                lastErrorMessage = $"Signature '{label}' is missing required 'keyid' parameter.";
                continue;
            }

            // Parse covered components & check for duplicates and mandatory coverage
            var parsedComponents = new List<ParsedComponentRef>(componentItems.Count);
            var seenSerializedIds = new HashSet<string>(StringComparer.Ordinal);
            var coveredBareNames = new HashSet<string>(StringComparer.Ordinal);
            var coveredSignatureAgent = false;
            var componentsMalformed = false;

            foreach (var item in componentItems)
            {
                if (item.Value is not string compName || string.IsNullOrEmpty(compName))
                {
                    componentsMalformed = true;
                    break;
                }

                var dictKeyParam = GetStringParameter(item.Parameters, "key");
                var serializedId = BuildSerializedComponentId(compName, dictKeyParam);
                if (!seenSerializedIds.Add(serializedId))
                {
                    componentsMalformed = true;
                    break;
                }

                parsedComponents.Add(new ParsedComponentRef(compName, dictKeyParam, serializedId));

                if (dictKeyParam == null)
                {
                    coveredBareNames.Add(compName);
                }

                if (string.Equals(compName, "signature-agent", StringComparison.Ordinal))
                {
                    coveredSignatureAgent = true;
                }
            }

            if (componentsMalformed)
            {
                lastErrorMessage = $"Signature '{label}' contains malformed or duplicate covered components.";
                continue;
            }

            if (!requiredComponents.IsSubsetOf(coveredBareNames) ||
                (requireSignatureAgent && !coveredSignatureAgent))
            {
                lastErrorMessage = $"Signature '{label}' does not cover all required HTTP message components.";
                continue;
            }

            // Build exact RFC 9421 signature base
            var baseBuilder = new StringBuilder(256);
            var missingComponentValue = false;
            foreach (var comp in parsedComponents)
            {
                var value = resolveComponentValue(comp);
                if (value == null)
                {
                    missingComponentValue = true;
                    break;
                }

                baseBuilder.Append(comp.SerializedId).Append(": ").Append(value).Append('\n');
            }

            if (missingComponentValue)
            {
                lastErrorMessage = $"Signature '{label}' references a component that is absent from the HTTP message.";
                continue;
            }

            baseBuilder.Append("\"@signature-params\": ").Append(rawParamsValue);
            var signatureBaseBytes = Encoding.ASCII.GetBytes(baseBuilder.ToString());

            // Resolve verification key by kid
            var matchedKey = signingKeys.FirstOrDefault(k => string.Equals(k.Kid, keyId, StringComparison.Ordinal));
            if (matchedKey == null)
            {
                // For WBA interop, also check if any key's RFC 7638 thumbprint equals keyId
                if (string.Equals(tagParam, WebBotAuthTag, StringComparison.Ordinal))
                {
                    matchedKey = signingKeys.FirstOrDefault(k =>
                        string.Equals(JwkThumbprintHelper.ComputeSha256Thumbprint(k), keyId, StringComparison.Ordinal));
                }

                if (matchedKey == null)
                {
                    sawKeyNotFound = true;
                    lastErrorMessage = $"No signing key found with kid '{keyId}'.";
                    continue;
                }
            }

            if (!matchedKey.IsVerificationCapable())
            {
                lastErrorMessage = $"Key '{keyId}' is not permitted for signature verification (use/key_ops restriction).";
                continue;
            }

            // For WBA dual-audience signatures, keyid MUST match RFC 7638 JWK SHA-256 thumbprint
            if (string.Equals(tagParam, WebBotAuthTag, StringComparison.Ordinal))
            {
                var thumbprint = JwkThumbprintHelper.ComputeSha256Thumbprint(matchedKey);
                if (!string.Equals(thumbprint, keyId, StringComparison.Ordinal))
                {
                    lastErrorMessage = $"Web Bot Auth signature keyid '{keyId}' does not match key's RFC 7638 JWK thumbprint.";
                    continue;
                }
            }

            if (!JwkThumbprintHelper.TryCreateEcdsaPublicKey(
                    matchedKey,
                    out var ecdsa,
                    out var hashAlg,
                    out _,
                    out var expectedHttpSigAlg,
                    out var expectedRawLen) ||
                ecdsa == null)
            {
                sawAlgorithmUnsupported = true;
                lastErrorMessage = $"Unsupported signing key type/curve '{matchedKey.Kty}/{matchedKey.Crv}' for key '{keyId}'.";
                continue;
            }

            using (ecdsa)
            {
                if (!string.IsNullOrWhiteSpace(algParam) &&
                    !string.Equals(algParam, expectedHttpSigAlg, StringComparison.Ordinal))
                {
                    sawAlgorithmUnsupported = true;
                    lastErrorMessage = $"Signature algorithm '{algParam}' does not match key algorithm '{expectedHttpSigAlg}'.";
                    continue;
                }

                if (rawSigBytes.Length != expectedRawLen)
                {
                    lastErrorMessage = $"Signature '{label}' has invalid raw ECDSA length ({rawSigBytes.Length}, expected {expectedRawLen}).";
                    continue;
                }

                if (ecdsa.VerifyData(
                        signatureBaseBytes,
                        rawSigBytes.Span,
                        hashAlg,
                        DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return UcpHttpSignatureVerificationResult.Valid(keyId, label);
                }

                lastErrorMessage = $"Cryptographic verification failed for signature '{label}' (kid '{keyId}').";
            }
        }

        if (sawKeyNotFound)
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.KeyNotFound,
                lastErrorMessage ?? "Signing key not found in sender profile.",
                StatusCodes.Status401Unauthorized);
        }

        if (sawAlgorithmUnsupported)
        {
            return UcpHttpSignatureVerificationResult.Failed(
                ProtocolErrorCodes.AlgorithmUnsupported,
                lastErrorMessage ?? "Signing key algorithm is not supported.",
                StatusCodes.Status400BadRequest);
        }

        return UcpHttpSignatureVerificationResult.Failed(
            ProtocolErrorCodes.SignatureInvalid,
            lastErrorMessage ?? "HTTP Message Signature verification failed.",
            StatusCodes.Status401Unauthorized);
    }

    private static string? ResolveRequestComponentValue(HttpRequest request, ParsedComponentRef component)
    {
        if (component.DictionaryKey == null)
        {
            return component.Name switch
            {
                "@method" => request.Method.ToUpperInvariant(),
                "@authority" => FormatAuthority(request),
                "@path" => NormalizePath(request.Path.Value),
                "@query" => request.QueryString.HasValue ? request.QueryString.Value : "?",
                "@scheme" => request.Scheme.ToLowerInvariant(),
                "@target-uri" => $"{request.Scheme}://{FormatAuthority(request)}{NormalizePath(request.Path.Value)}{request.QueryString.Value}",
                _ => TryGetCombinedHeader(request.Headers, component.Name, out var val) ? val : null
            };
        }

        // RFC 9421 §2.1.2 dictionary member lookup (e.g., "signature-agent";key="sig1")
        if (!TryGetCombinedHeader(request.Headers, component.Name, out var rawHeader))
        {
            return null;
        }

        var members = SplitRawDictionaryMembers(rawHeader);
        string? matchedValue = null;
        foreach (var (memberKey, memberRawVal) in members)
        {
            // RFC 8941 §4.2.2 dictionary duplicate-key semantics: last-key-wins
            if (string.Equals(memberKey, component.DictionaryKey, StringComparison.Ordinal))
            {
                matchedValue = memberRawVal;
            }
        }

        return matchedValue;
    }

    private static string? ResolveResponseComponentValue(
        int statusCode,
        IReadOnlyDictionary<string, string> headers,
        ParsedComponentRef component)
    {
        if (component.DictionaryKey == null)
        {
            if (string.Equals(component.Name, "@status", StringComparison.Ordinal))
            {
                return statusCode.ToString(CultureInfo.InvariantCulture);
            }

            return headers.TryGetValue(component.Name, out var val) ? NormalizeHeaderValue(val) : null;
        }

        if (!headers.TryGetValue(component.Name, out var rawHeader))
        {
            return null;
        }

        var members = SplitRawDictionaryMembers(rawHeader);
        string? matchedValue = null;
        foreach (var (memberKey, memberRawVal) in members)
        {
            // RFC 8941 §4.2.2 dictionary duplicate-key semantics: last-key-wins
            if (string.Equals(memberKey, component.DictionaryKey, StringComparison.Ordinal))
            {
                matchedValue = memberRawVal;
            }
        }

        return matchedValue;
    }

    private static bool HasDuplicateDictionaryLabels(List<(string Label, string RawValue)> members)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (label, _) in members)
        {
            if (!seen.Add(label))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddOptionalHeaderComponent(
        HttpRequestMessage request,
        string headerName,
        string componentName,
        List<string> coveredComponents,
        Dictionary<string, string> values)
    {
        var value = GetHeaderValue(request, headerName);
        if (!string.IsNullOrWhiteSpace(value))
        {
            coveredComponents.Add(componentName);
            values[componentName] = value;
        }
    }

    private static string? GetHeaderValue(HttpRequestMessage request, string headerName)
    {
        if (request.Headers.TryGetValues(headerName, out var headerValues))
        {
            return NormalizeHeaderValues(headerValues);
        }

        if (request.Content?.Headers.TryGetValues(headerName, out var contentValues) == true)
        {
            return NormalizeHeaderValues(contentValues);
        }

        return null;
    }

    private static bool TryGetCombinedHeader(IHeaderDictionary headers, string headerName, out string combined)
    {
        combined = string.Empty;
        if (!headers.TryGetValue(headerName, out var values) || values.Count == 0)
        {
            return false;
        }

        var parts = values
            .Where(v => v != null)
            .Select(v => v!.Trim())
            .ToList();

        if (parts.Count == 0)
        {
            return false;
        }

        combined = string.Join(", ", parts);
        return true;
    }

    private static string NormalizeHeaderValues(IEnumerable<string> values)
        => string.Join(", ", values.Select(v => v.Trim()));

    private static string NormalizeHeaderValue(string value)
        => value.Trim();

    private static string FormatAuthority(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (uri.IsDefaultPort)
        {
            return host;
        }

        return $"{host}:{uri.Port}";
    }

    private static string FormatAuthority(HttpRequest request)
    {
        if (!request.Host.HasValue)
        {
            return string.Empty;
        }

        var host = request.Host.Host.ToLowerInvariant();
        var port = request.Host.Port;
        if (!port.HasValue ||
            (string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase) && port == 443) ||
            (string.Equals(request.Scheme, "http", StringComparison.OrdinalIgnoreCase) && port == 80))
        {
            return host;
        }

        return $"{host}:{port.Value}";
    }

    private static string NormalizePath(string? path)
        => string.IsNullOrEmpty(path) ? "/" : path;

    private static string BuildSerializedComponentId(string name, string? dictKey)
        => dictKey == null
            ? $"\"{EscapeSfvString(name)}\""
            : $"\"{EscapeSfvString(name)}\";key=\"{EscapeSfvString(dictKey)}\"";

    private static string EscapeSfvString(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static bool TryGetLongParameter(
        IReadOnlyDictionary<string, object>? parameters,
        string name,
        out long value)
    {
        value = 0;
        if (parameters == null)
        {
            return false;
        }

        foreach (var (k, v) in parameters)
        {
            if (string.Equals(k, name, StringComparison.Ordinal) && v is long l)
            {
                value = l;
                return true;
            }
        }

        return false;
    }

    private static string? GetStringParameter(
        IReadOnlyDictionary<string, object>? parameters,
        string name)
    {
        if (parameters == null)
        {
            return null;
        }

        foreach (var (k, v) in parameters)
        {
            if (string.Equals(k, name, StringComparison.Ordinal))
            {
                return v switch
                {
                    string s => s,
                    Token t => t.ToString(),
                    _ => null
                };
            }
        }

        return null;
    }

    /// <summary>
    /// Splits an RFC 8941 dictionary header into (label, exact raw value) pairs without altering
    /// inner-list formatting or parameter ordering, preserving byte-exact @signature-params.
    /// </summary>
    private static List<(string Label, string RawValue)> SplitRawDictionaryMembers(string header)
    {
        var results = new List<(string Label, string RawValue)>();
        var inQuotes = false;
        var inParens = 0;
        var escape = false;
        var memberStart = 0;

        for (var i = 0; i <= header.Length; i++)
        {
            var isEnd = i == header.Length;
            var ch = isEnd ? ',' : header[i];

            if (!isEnd)
            {
                if (escape)
                {
                    escape = false;
                    continue;
                }

                if (inQuotes)
                {
                    if (ch == '\\')
                    {
                        escape = true;
                    }
                    else if (ch == '"')
                    {
                        inQuotes = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inQuotes = true;
                    continue;
                }

                if (ch == '(')
                {
                    inParens++;
                    continue;
                }

                if (ch == ')' && inParens > 0)
                {
                    inParens--;
                    continue;
                }
            }

            if ((isEnd || ch == ',') && !inQuotes && inParens == 0)
            {
                var segment = header[memberStart..i].Trim();
                memberStart = i + 1;

                if (segment.Length == 0)
                {
                    continue;
                }

                var eqIdx = segment.IndexOf('=');
                if (eqIdx <= 0)
                {
                    // Boolean true dictionary member (e.g. key;param)
                    var semiIdx = segment.IndexOf(';');
                    var label = semiIdx >= 0 ? segment[..semiIdx].Trim() : segment;
                    var rawVal = semiIdx >= 0 ? "?1" + segment[semiIdx..] : "?1";
                    results.Add((label, rawVal));
                }
                else
                {
                    var label = segment[..eqIdx].Trim();
                    var rawVal = segment[(eqIdx + 1)..].Trim();
                    results.Add((label, rawVal));
                }
            }
        }

        return results;
    }

    private readonly record struct ParsedComponentRef(string Name, string? DictionaryKey, string SerializedId);
}
