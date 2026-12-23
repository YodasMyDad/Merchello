using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Payments.Providers.TrueLayer.Models;

namespace Merchello.Core.Payments.Providers.TrueLayer;

/// <summary>
/// Verifies incoming TrueLayer v3 webhook detached ES512 JWS signatures (<c>Tl-Signature</c>)
/// against environment-pinned TrueLayer JWKS public keys with replay timestamp protection.
/// </summary>
internal static class TrueLayerWebhookVerifier
{
    public const string ProductionJwksUrl = "https://webhooks.truelayer.com/.well-known/jwks";
    public const string SandboxJwksUrl = "https://webhooks.truelayer-sandbox.com/.well-known/jwks";
    public const string SignatureHeaderName = "Tl-Signature";
    public const string LegacySignatureHeaderName = "X-Tl-Signature";
    public const string TimestampHeaderName = "X-TL-Webhook-Timestamp";

    private const int P521CoordinateByteLength = 66;
    private static readonly TimeSpan MaxTimestampSkew = TimeSpan.FromMinutes(5);

    // TrueLayer retries for up to 72 hours and doesn't document re-stamping retries. Rejecting them would lose paid
    // orders, while replays inside the window are harmless because events reconcile idempotently by transaction ID.
    private static readonly TimeSpan MaxTimestampAge = TimeSpan.FromHours(72) + MaxTimestampSkew;

    internal sealed class ParsedSignatureHeader
    {
        public required string EncodedHeader { get; init; }
        public required byte[] SignatureBytes { get; init; }
        public required string Algorithm { get; init; }
        public required string KeyId { get; init; }
        public required string Version { get; init; }
        public required string JwksUrl { get; init; }
        public required IReadOnlyList<string> SignedHeaders { get; init; }
    }

    private sealed class JoseHeaderDto
    {
        [JsonPropertyName("alg")]
        public string? Alg { get; set; }

        [JsonPropertyName("kid")]
        public string? Kid { get; set; }

        [JsonPropertyName("tl_version")]
        public string? TlVersion { get; set; }

        [JsonPropertyName("jku")]
        public string? Jku { get; set; }

        [JsonPropertyName("tl_headers")]
        public string? TlHeaders { get; set; }
    }

    public static string GetExpectedJwksUrl(bool isTestMode)
        => isTestMode ? SandboxJwksUrl : ProductionJwksUrl;

    public static bool TryExtractSignatureHeader(
        IDictionary<string, string> headers,
        out string signatureHeader)
    {
        if (TryGetHeaderIgnoreCase(headers, SignatureHeaderName, out signatureHeader) &&
            !string.IsNullOrWhiteSpace(signatureHeader))
        {
            return true;
        }

        if (TryGetHeaderIgnoreCase(headers, LegacySignatureHeaderName, out signatureHeader) &&
            !string.IsNullOrWhiteSpace(signatureHeader))
        {
            return true;
        }

        signatureHeader = string.Empty;
        return false;
    }

    /// <summary>
    /// Parses and validates the detached JWS header, strictly pinning <c>alg</c>, <c>tl_version</c>,
    /// and the environment-specific <c>jku</c> URL to prevent SSRF and sandbox/live spoofing.
    /// </summary>
    public static bool TryParseAndValidateHeader(
        string signatureHeader,
        bool isTestMode,
        out ParsedSignatureHeader? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        var parts = signatureHeader.Trim().Split('.');
        if (parts.Length != 3 ||
            string.IsNullOrWhiteSpace(parts[0]) ||
            parts[1].Length != 0 ||
            string.IsNullOrWhiteSpace(parts[2]))
        {
            return false;
        }

        if (!TrueLayerRequestSigner.TryBase64UrlDecode(parts[0], out var headerBytes) ||
            !TrueLayerRequestSigner.TryBase64UrlDecode(parts[2], out var signatureBytes))
        {
            return false;
        }

        JoseHeaderDto? jose;
        try
        {
            jose = JsonSerializer.Deserialize<JoseHeaderDto>(headerBytes, TrueLayerJsonOptions.Default);
        }
        catch (JsonException)
        {
            return false;
        }

        if (jose is null ||
            !string.Equals(jose.Alg, TrueLayerRequestSigner.Algorithm, StringComparison.Ordinal) ||
            !string.Equals(jose.TlVersion, TrueLayerRequestSigner.SigningVersion, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(jose.Kid) ||
            string.IsNullOrWhiteSpace(jose.Jku))
        {
            return false;
        }

        // Strict exact allowlist for the active environment (SSRF + sandbox-to-live isolation).
        var expectedJwksUrl = GetExpectedJwksUrl(isTestMode);
        if (!string.Equals(jose.Jku.Trim(), expectedJwksUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var signedHeaders = string.IsNullOrWhiteSpace(jose.TlHeaders)
            ? Array.Empty<string>()
            : jose.TlHeaders
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .ToArray();

        parsed = new ParsedSignatureHeader
        {
            EncodedHeader = parts[0],
            SignatureBytes = signatureBytes,
            Algorithm = jose.Alg!,
            KeyId = jose.Kid.Trim(),
            Version = jose.TlVersion!,
            JwksUrl = expectedJwksUrl,
            SignedHeaders = signedHeaders
        };
        return true;
    }

    /// <summary>
    /// Validates the <c>X-TL-Webhook-Timestamp</c> header, rejecting malformed or stale replays. Only a timestamp
    /// covered by the signature means anything: an unsigned one can be stripped or rewritten by whoever replays it.
    /// </summary>
    public static bool ValidateWebhookTimestamp(
        ParsedSignatureHeader parsed,
        IDictionary<string, string> headers,
        DateTimeOffset utcNow)
    {
        if (!parsed.SignedHeaders.Contains(TimestampHeaderName, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryGetHeaderIgnoreCase(headers, TimestampHeaderName, out var rawTimestamp) ||
            !DateTimeOffset.TryParse(
                rawTimestamp.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var timestamp))
        {
            return false;
        }

        var age = utcNow - timestamp;
        return age <= MaxTimestampAge && age >= -MaxTimestampSkew;
    }

    /// <summary>
    /// Verifies the parsed detached ES512 signature using the matched JWK against the server-observed
    /// webhook path, signed headers, and raw UTF-8 request body.
    /// </summary>
    public static bool VerifySignature(
        ParsedSignatureHeader parsed,
        TrueLayerJwkKey jwk,
        string requestPath,
        IDictionary<string, string> headers,
        string rawBody)
    {
        if (!TryCreatePublicEcdsa(jwk, out var ecdsa) || ecdsa is null)
        {
            return false;
        }

        using (ecdsa)
        {
            var signedHeaderValues = new List<(string Name, string Value)>(parsed.SignedHeaders.Count);
            foreach (var headerName in parsed.SignedHeaders)
            {
                if (!TryGetHeaderIgnoreCase(headers, headerName, out var headerValue))
                {
                    return false;
                }

                signedHeaderValues.Add((headerName, headerValue));
            }

            // Proxies may add or drop a trailing slash after TrueLayer signs, so accept either form of the
            // server-observed path, as TrueLayer's own verifiers do.
            var normalizedPath = TrueLayerRequestSigner.NormalizePath(requestPath);
            return VerifyForPath(ecdsa, parsed, normalizedPath, signedHeaderValues, rawBody) ||
                   (normalizedPath != "/" &&
                    VerifyForPath(ecdsa, parsed, normalizedPath + "/", signedHeaderValues, rawBody));
        }
    }

    private static bool VerifyForPath(
        ECDsa ecdsa,
        ParsedSignatureHeader parsed,
        string path,
        IReadOnlyList<(string Name, string Value)> signedHeaderValues,
        string rawBody)
    {
        var sb = new StringBuilder(path.Length + rawBody.Length + 64);
        sb.Append("POST ");
        sb.Append(path);
        sb.Append('\n');
        foreach (var (name, value) in signedHeaderValues)
        {
            sb.Append(name);
            sb.Append(": ");
            sb.Append(value);
            sb.Append('\n');
        }

        sb.Append(rawBody);

        var encodedPayload = TrueLayerRequestSigner.Base64UrlEncode(Encoding.UTF8.GetBytes(sb.ToString()));
        var signingInput = Encoding.ASCII.GetBytes($"{parsed.EncodedHeader}.{encodedPayload}");

        return ecdsa.VerifyData(
            signingInput,
            parsed.SignatureBytes,
            HashAlgorithmName.SHA512,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static bool TryCreatePublicEcdsa(TrueLayerJwkKey jwk, out ECDsa? ecdsa)
    {
        ecdsa = null;
        if (!string.Equals(jwk.Kty, "EC", StringComparison.Ordinal) ||
            !string.Equals(jwk.Crv, "P-521", StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(jwk.Alg) &&
             !string.Equals(jwk.Alg, TrueLayerRequestSigner.Algorithm, StringComparison.Ordinal)) ||
            string.IsNullOrWhiteSpace(jwk.X) ||
            string.IsNullOrWhiteSpace(jwk.Y))
        {
            return false;
        }

        if (!TrueLayerRequestSigner.TryBase64UrlDecode(jwk.X, out var rawX) ||
            !TrueLayerRequestSigner.TryBase64UrlDecode(jwk.Y, out var rawY))
        {
            return false;
        }

        if (!TryNormalizeCoordinate(rawX, P521CoordinateByteLength, out var x) ||
            !TryNormalizeCoordinate(rawY, P521CoordinateByteLength, out var y))
        {
            return false;
        }

        try
        {
            ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP521,
                Q = new ECPoint { X = x, Y = y }
            });
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TryNormalizeCoordinate(byte[] raw, int expectedLength, out byte[] normalized)
    {
        normalized = [];
        if (raw.Length == 0)
        {
            return false;
        }

        if (raw.Length == expectedLength)
        {
            normalized = raw;
            return true;
        }

        if (raw.Length < expectedLength)
        {
            normalized = new byte[expectedLength];
            Buffer.BlockCopy(raw, 0, normalized, expectedLength - raw.Length, raw.Length);
            return true;
        }

        // Trim leading zero padding bytes if present (some JWK encoders emit sign-bit 0x00 prefixes).
        var leadingZeros = 0;
        while (leadingZeros < raw.Length - expectedLength && raw[leadingZeros] == 0)
        {
            leadingZeros++;
        }

        if (raw.Length - leadingZeros != expectedLength)
        {
            return false;
        }

        normalized = new byte[expectedLength];
        Buffer.BlockCopy(raw, leadingZeros, normalized, 0, expectedLength);
        return true;
    }

    internal static bool TryGetHeaderIgnoreCase(
        IDictionary<string, string> headers,
        string headerName,
        out string value)
    {
        if (headers.TryGetValue(headerName, out var exact))
        {
            value = exact;
            return true;
        }

        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, headerName, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}
