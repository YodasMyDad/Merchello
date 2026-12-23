using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Merchello.Core.Payments.Providers.TrueLayer;

/// <summary>
/// Implements TrueLayer Request Signing v2 (ES512 detached JWS via the <c>Tl-Signature</c> header).
/// </summary>
internal static class TrueLayerRequestSigner
{
    public const string Algorithm = "ES512";
    public const string SigningVersion = "2";
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// Creates a detached ES512 JWS signature (<c>{header}..{signature}</c>) for a TrueLayer v3 HTTP request.
    /// </summary>
    public static string SignRequest(
        string privateKeyPem,
        string signingKeyId,
        string httpMethod,
        string path,
        string idempotencyKey,
        string body)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            throw new InvalidOperationException("TrueLayer signing private key (PEM) is required.");
        }

        if (string.IsNullOrWhiteSpace(signingKeyId))
        {
            throw new InvalidOperationException("TrueLayer signing Key ID (kid) is required.");
        }

        var normalizedPem = NormalizePem(privateKeyPem);
        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(normalizedPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidOperationException(
                "TrueLayer private key must be a valid EC P-521 (ES512) PEM-encoded private key.",
                ex);
        }

        if (ecdsa.KeySize != 521)
        {
            throw new InvalidOperationException(
                $"TrueLayer requires an EC P-521 (ES512) private key, but received a {ecdsa.KeySize}-bit key.");
        }

        var headers = new List<(string Name, string Value)>(1);
        var tlHeaders = string.Empty;
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            headers.Add((IdempotencyKeyHeader, idempotencyKey));
            tlHeaders = IdempotencyKeyHeader;
        }

        var joseHeader = new Dictionary<string, string>(4)
        {
            ["alg"] = Algorithm,
            ["kid"] = signingKeyId.Trim(),
            ["tl_version"] = SigningVersion,
            ["tl_headers"] = tlHeaders
        };

        var headerJson = JsonSerializer.Serialize(joseHeader);
        var encodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var canonicalPayload = BuildCanonicalPayload(httpMethod, path, headers, body);
        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(canonicalPayload));
        var signingInput = Encoding.ASCII.GetBytes($"{encodedHeader}.{encodedPayload}");

        byte[] rawSignature;
        try
        {
            rawSignature = ecdsa.SignData(
                signingInput,
                HashAlgorithmName.SHA512,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException ex)
        {
            // A public key imports successfully and only fails here
            throw new InvalidOperationException(
                "TrueLayer signing requires the EC P-521 private key, not the public key uploaded to the TrueLayer Console.",
                ex);
        }

        var encodedSignature = Base64UrlEncode(rawSignature);
        return $"{encodedHeader}..{encodedSignature}";
    }

    /// <summary>
    /// Builds the TrueLayer v2 canonical signing payload:
    /// <c>{METHOD} {PATH}\n{Header}: {Value}\n{BODY}</c>.
    /// </summary>
    public static string BuildCanonicalPayload(
        string httpMethod,
        string path,
        IReadOnlyList<(string Name, string Value)> headers,
        string body)
    {
        var sb = new StringBuilder(path.Length + body.Length + 64);
        sb.Append(httpMethod.Trim().ToUpperInvariant());
        sb.Append(' ');
        sb.Append(NormalizePath(path));
        sb.Append('\n');

        foreach (var (name, value) in headers)
        {
            sb.Append(name);
            sb.Append(": ");
            sb.Append(value);
            sb.Append('\n');
        }

        sb.Append(body);
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes a request path per TrueLayer Request Signing v2:
    /// ensures a leading slash, strips any query string, and removes trailing slashes.
    /// </summary>
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var trimmed = path.Trim();
        var queryIndex = trimmed.IndexOf('?');
        if (queryIndex >= 0)
        {
            trimmed = trimmed[..queryIndex];
        }

        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        var withoutTrailingSlash = trimmed.TrimEnd('/');
        return withoutTrailingSlash.Length == 0 ? "/" : withoutTrailingSlash;
    }

    public static string NormalizePem(string pem)
        => pem.Trim()
            .Replace("\\r\\n", "\n", StringComparison.Ordinal)
            .Replace("\\n", "\n", StringComparison.Ordinal);

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            case 1:
                return false;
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
}
