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
            var key = await keyStore.GetEcdsaPrivateKeyAsync(keyId, ct);
            signatureBytes = key.SignData(signingInputBytes, HashAlgorithmName.SHA256);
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

            // Verify crit contains "b64" per RFC 7797 section 3
            if (!header.TryGetValue("crit", out var critObj) || !HasCritEntry(critObj, "b64"))
            {
                logger.LogWarning("JWS header missing 'crit' claim containing 'b64'");
                return false;
            }

            // Convert JWK to ECDSA public key (disposing native crypto handle)
            using var ecdsa = ConvertJwkToEcdsa(jwk);

            // Reconstruct signing input with raw payload (RFC 7797)
            var signingInput = $"{headerBase64}.{payload}";
            var signingInputBytes = Encoding.UTF8.GetBytes(signingInput);
            var signatureBytes = Base64UrlDecode(signatureBase64);

            return ecdsa.VerifyData(signingInputBytes, signatureBytes, HashAlgorithmName.SHA256);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to verify webhook signature");
            return false;
        }
    }

    private static bool HasCritEntry(object? critObj, string requiredEntry)
    {
        if (critObj is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    string.Equals(item.GetString(), requiredEntry, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        if (critObj is IEnumerable<string> entries)
        {
            return entries.Any(entry => string.Equals(entry, requiredEntry, StringComparison.Ordinal));
        }

        return false;
    }

    private static ECDsa ConvertJwkToEcdsa(JsonWebKey jwk)
    {
        if (jwk.Kty != "EC" || jwk.Crv != "P-256")
        {
            throw new ArgumentException($"Unsupported key type/curve: {jwk.Kty}/{jwk.Crv}");
        }

        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Base64UrlDecode(jwk.X!),
                Y = Base64UrlDecode(jwk.Y!)
            }
        });
    }

    private static string Base64UrlEncode(byte[] input)
    {
        var base64 = Convert.ToBase64String(input);
        return base64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
