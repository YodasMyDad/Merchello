using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Signs and verifies webhook payloads using ES256 (ECDSA with P-256 and SHA-256).
/// Implements RFC 7797 detached JWT signatures.
/// </summary>
public class WebhookSigner(
    ISigningKeyStore keyStore,
    ILogger<WebhookSigner> logger) : IWebhookSigner
{
    /// <inheritdoc />
    public async Task<string> SignAsync(string payload, string keyId, CancellationToken ct = default)
    {
        // Create header with b64=false for RFC 7797 unencoded payload
        var header = new Dictionary<string, object>
        {
            ["alg"] = "ES256",
            ["typ"] = "JWT",
            ["kid"] = keyId,
            ["b64"] = false,
            ["crit"] = new[] { "b64" }
        };

        var headerJson = JsonSerializer.Serialize(header);
        var headerBase64 = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));

        // For RFC 7797 with b64=false, sign the raw payload bytes
        var signingInput = $"{headerBase64}.{payload}";
        var signingInputBytes = Encoding.UTF8.GetBytes(signingInput);

        byte[] signatureBytes;
        if (keyStore is SigningKeyStore concreteStore)
        {
            signatureBytes = await concreteStore.SignDataAsync(keyId, signingInputBytes, ct);
        }
        else
        {
            using var key = await keyStore.GetEcdsaPrivateKeyAsync(keyId, ct);
            signatureBytes = key.SignData(signingInputBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        var signatureBase64 = Base64UrlEncode(signatureBytes);

        // Detached JWS format: header..signature (empty payload section)
        return $"{headerBase64}..{signatureBase64}";
    }

    /// <inheritdoc />
    public bool Verify(string payload, string signature, IReadOnlyList<JsonWebKey> signingKeys)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(signature))
            {
                logger.LogWarning("Invalid JWS format: signature is empty");
                return false;
            }

            // Parse the detached JWS
            var parts = signature.Split('.');
            if (parts.Length != 3)
            {
                logger.LogWarning("Invalid JWS format: expected 3 parts, got {Count}", parts.Length);
                return false;
            }

            var headerBase64 = parts[0];
            var detachedPayload = parts[1];
            var signatureBase64 = parts[2];

            // Enforce RFC 7797 detached JWS: payload segment MUST be empty
            if (detachedPayload.Length != 0 ||
                string.IsNullOrEmpty(headerBase64) ||
                string.IsNullOrEmpty(signatureBase64))
            {
                logger.LogWarning("Invalid detached JWS format: expected non-empty header/signature and empty payload section");
                return false;
            }

            // Parse header
            var headerJson = Encoding.UTF8.GetString(Base64UrlDecode(headerBase64));
            var header = JsonSerializer.Deserialize<Dictionary<string, object>>(headerJson);

            if (header == null)
            {
                logger.LogWarning("JWS header could not be parsed");
                return false;
            }

            // Verify alg == "ES256"
            if (!header.TryGetValue("alg", out var algObj) ||
                !string.Equals(algObj.UnwrapJsonElement() as string, "ES256", StringComparison.Ordinal))
            {
                logger.LogWarning("JWS header missing or unsupported 'alg' claim (expected ES256)");
                return false;
            }

            // Extract kid with JsonElement unwrapping
            if (!header.TryGetValue("kid", out var kidObj))
            {
                logger.LogWarning("JWS header missing 'kid' claim");
                return false;
            }

            var keyId = kidObj.UnwrapJsonElement() as string;
            if (string.IsNullOrEmpty(keyId))
            {
                logger.LogWarning("JWS header has empty 'kid' claim");
                return false;
            }

            // Find the matching key
            var jwk = signingKeys.FirstOrDefault(k => k.Kid == keyId);
            if (jwk == null)
            {
                logger.LogWarning("No signing key found with kid '{KeyId}'", keyId);
                return false;
            }

            // Verify b64=false
            if (!header.TryGetValue("b64", out var b64Value))
            {
                logger.LogWarning("JWS header missing 'b64' claim");
                return false;
            }

            if (b64Value.UnwrapJsonElement() is not false)
            {
                logger.LogWarning("JWS header 'b64' claim is not false");
                return false;
            }

            // Verify crit contains ONLY recognized extensions ("b64") per RFC 7515 §4.1.11 and RFC 7797 §3
            if (!header.TryGetValue("crit", out var critObj) || !ValidateCritEntries(critObj, "b64"))
            {
                logger.LogWarning("JWS header missing or unsupported 'crit' claim (only 'b64' is supported)");
                return false;
            }

            // Convert JWK to ECDSA public key (disposing native crypto handle)
            using var ecdsa = ConvertJwkToEcdsa(jwk);

            // Reconstruct signing input with raw payload (RFC 7797)
            var signingInput = $"{headerBase64}.{payload}";
            var signingInputBytes = Encoding.UTF8.GetBytes(signingInput);
            var signatureBytes = Base64UrlDecode(signatureBase64);

            return ecdsa.VerifyData(signingInputBytes, signatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to verify webhook signature");
            return false;
        }
    }

    private static bool ValidateCritEntries(object? critObj, string requiredEntry)
    {
        var foundRequired = false;

        if (critObj is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
            {
                return false;
            }

            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var entry = item.GetString();
                if (!string.Equals(entry, requiredEntry, StringComparison.Ordinal))
                {
                    return false;
                }

                foundRequired = true;
            }

            return foundRequired;
        }

        if (critObj is IEnumerable<string> entries)
        {
            foreach (var entry in entries)
            {
                if (!string.Equals(entry, requiredEntry, StringComparison.Ordinal))
                {
                    return false;
                }

                foundRequired = true;
            }

            return foundRequired;
        }

        return false;
    }

    private static ECDsa ConvertJwkToEcdsa(JsonWebKey jwk)
    {
        if (!string.Equals(jwk.Kty, "EC", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(jwk.Crv, "P-256", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported key type/curve: {jwk.Kty}/{jwk.Crv}");
        }

        if (!JwkThumbprintHelper.TryBase64UrlDecode(jwk.X ?? string.Empty, out var xBytes) ||
            !JwkThumbprintHelper.TryBase64UrlDecode(jwk.Y ?? string.Empty, out var yBytes))
        {
            throw new ArgumentException("Invalid base64url JWK coordinates");
        }

        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = xBytes,
                Y = yBytes
            }
        });
    }

    private static string Base64UrlEncode(byte[] input)
        => JwkThumbprintHelper.Base64UrlEncode(input);

    private static byte[] Base64UrlDecode(string input)
    {
        if (!JwkThumbprintHelper.TryBase64UrlDecode(input, out var bytes))
        {
            throw new FormatException("Invalid Base64Url encoding.");
        }

        return bytes;
    }
}
