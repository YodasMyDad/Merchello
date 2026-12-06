using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Protocols.UCP.Models;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Helpers for RFC 7638 JWK SHA-256 thumbprints, strict Base64Url encoding/decoding,
/// and converting UCP public JWKs into verification primitives.
/// </summary>
public static class JwkThumbprintHelper
{
    /// <summary>
    /// Computes the RFC 7638 JWK SHA-256 thumbprint (base64url, unpadded) for EC and OKP public keys.
    /// Returns null for unrecognized or incomplete key types.
    /// </summary>
    public static string? ComputeSha256Thumbprint(UcpSigningKey key)
    {
        string? canonicalJson = key.Kty switch
        {
            "EC" when !string.IsNullOrEmpty(key.Crv) && !string.IsNullOrEmpty(key.X) && !string.IsNullOrEmpty(key.Y)
                => $"{{\"crv\":\"{EscapeJson(key.Crv)}\",\"kty\":\"EC\",\"x\":\"{EscapeJson(key.X)}\",\"y\":\"{EscapeJson(key.Y)}\"}}",
            "OKP" when !string.IsNullOrEmpty(key.Crv) && !string.IsNullOrEmpty(key.X)
                => $"{{\"crv\":\"{EscapeJson(key.Crv)}\",\"kty\":\"OKP\",\"x\":\"{EscapeJson(key.X)}\"}}",
            _ => null
        };

        if (canonicalJson == null)
        {
            return null;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson));
        return Base64UrlEncode(hash);
    }

    /// <summary>
    /// Attempts to import a supported EC public JWK (P-256 / P-384) into an <see cref="ECDsa"/> instance.
    /// </summary>
    public static bool TryCreateEcdsaPublicKey(
        UcpSigningKey key,
        out ECDsa? ecdsa,
        out HashAlgorithmName hashAlgorithm,
        out string? expectedJwaAlg,
        out string? expectedHttpSigAlg,
        out int expectedRawSignatureLength)
    {
        ecdsa = null;
        hashAlgorithm = default;
        expectedJwaAlg = null;
        expectedHttpSigAlg = null;
        expectedRawSignatureLength = 0;

        if (!string.Equals(key.Kty, "EC", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(key.Crv) ||
            string.IsNullOrEmpty(key.X) ||
            string.IsNullOrEmpty(key.Y))
        {
            return false;
        }

        ECCurve curve;
        int coordinateLength;
        switch (key.Crv)
        {
            case "P-256":
                curve = ECCurve.NamedCurves.nistP256;
                hashAlgorithm = HashAlgorithmName.SHA256;
                expectedJwaAlg = "ES256";
                expectedHttpSigAlg = "ecdsa-p256-sha256";
                coordinateLength = 32;
                expectedRawSignatureLength = 64;
                break;

            case "P-384":
                curve = ECCurve.NamedCurves.nistP384;
                hashAlgorithm = HashAlgorithmName.SHA384;
                expectedJwaAlg = "ES384";
                expectedHttpSigAlg = "ecdsa-p384-sha384";
                coordinateLength = 48;
                expectedRawSignatureLength = 96;
                break;

            default:
                return false;
        }

        // Per profile.json: when alg is present on a well-known curve it MUST match the curve.
        if (!string.IsNullOrEmpty(key.Alg) &&
            !string.Equals(key.Alg, expectedJwaAlg, StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryBase64UrlDecode(key.X, out var xBytes) ||
            !TryBase64UrlDecode(key.Y, out var yBytes) ||
            xBytes.Length != coordinateLength ||
            yBytes.Length != coordinateLength)
        {
            return false;
        }

        try
        {
            ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = curve,
                Q = new ECPoint { X = xBytes, Y = yBytes }
            });
            return true;
        }
        catch
        {
            ecdsa?.Dispose();
            ecdsa = null;
            return false;
        }
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> input)
    {
        var base64 = Convert.ToBase64String(input);
        return base64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        // Strict RFC 4648 §5: reject standard Base64 '+', '/', padding '=', or whitespace
        foreach (var ch in input)
        {
            var valid = (ch >= 'A' && ch <= 'Z') ||
                        (ch >= 'a' && ch <= 'z') ||
                        (ch >= '0' && ch <= '9') ||
                        ch == '-' ||
                        ch == '_';
            if (!valid)
            {
                return false;
            }
        }

        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0: break;
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            default: return false;
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string EscapeJson(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);
}
