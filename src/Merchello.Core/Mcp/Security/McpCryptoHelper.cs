using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Cryptographic helpers for MCP OAuth 2.1, PKCE S256, API keys, and RFC 8252 redirect URI validation.
/// </summary>
public static class McpCryptoHelper
{
    public const string ApiKeyPrefix = "mch_live_";
    public const string AccessTokenPrefix = "mch_mcp_";
    public const string RefreshTokenPrefix = "mch_rt_";
    public const string AuthCodePrefix = "mch_code_";
    public const string ClientIdPrefix = "mch_cid_";
    public const string ClientSecretPrefix = "mch_cs_";

    private const int MinPkceVerifierLength = 43;
    private const int MaxPkceVerifierLength = 128;
    private const int MaxRedirectUriLength = 2000;

    public static string GenerateToken(string prefix, int randomByteCount = 32)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (randomByteCount < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(randomByteCount), "Token entropy must be at least 16 bytes.");
        }

        var bytes = RandomNumberGenerator.GetBytes(randomByteCount);
        return prefix + Base64UrlEncode(bytes);
    }

    public static string ExtractPrefix(string token, int length = 14)
    {
        if (string.IsNullOrEmpty(token))
        {
            return string.Empty;
        }

        return token.Length <= length ? token : token[..length];
    }

    public static string ComputeSha256Hex(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    [Obsolete("This hash has no key, so every IPv4 address can be tried against it. Use IMcpIpHasher.")]
    public static string? HashIpAddress(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return null;
        }

        return ComputeSha256Hex(ipAddress.Trim().ToLowerInvariant());
    }

    public static string ComputePkceS256Challenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    /// <summary>
    /// Verifies an RFC 7636 PKCE S256 verifier against its stored challenge using constant-time comparison.
    /// </summary>
    public static bool VerifyPkceS256(string? codeVerifier, string? expectedChallenge)
    {
        if (string.IsNullOrWhiteSpace(codeVerifier) || string.IsNullOrWhiteSpace(expectedChallenge))
        {
            return false;
        }

        if (codeVerifier.Length is < MinPkceVerifierLength or > MaxPkceVerifierLength)
        {
            return false;
        }

        foreach (var ch in codeVerifier)
        {
            if (!IsPkceUnreservedChar(ch))
            {
                return false;
            }
        }

        var computed = ComputePkceS256Challenge(codeVerifier);
        return FixedTimeEquals(computed, expectedChallenge);
    }

    public static bool IsValidPkceChallenge(string? codeChallenge)
    {
        if (string.IsNullOrWhiteSpace(codeChallenge) || codeChallenge.Length is < 43 or > 128)
        {
            return false;
        }

        foreach (var ch in codeChallenge)
        {
            if (!(ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left == null || right == null)
        {
            return false;
        }

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        if (leftBytes.Length != rightBytes.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    /// <summary>
    /// Validates an OAuth 2.1 redirect URI per RFC 8252:
    /// requires HTTPS except for loopback HTTP (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>);
    /// rejects fragments, embedded userinfo credentials, non-HTTP(S) schemes, and non-loopback private/link-local IPs.
    /// </summary>
    public static bool IsValidRedirectUri(string? uriString, out string? errorReason)
    {
        errorReason = null;

        if (string.IsNullOrWhiteSpace(uriString))
        {
            errorReason = "Redirect URI is required.";
            return false;
        }

        if (uriString.Length > MaxRedirectUriLength)
        {
            errorReason = $"Redirect URI exceeds maximum length of {MaxRedirectUriLength} characters.";
            return false;
        }

        if (uriString.Any(char.IsControl))
        {
            errorReason = "Redirect URI must not contain control characters.";
            return false;
        }

        if (uriString.Contains('#'))
        {
            errorReason = "Redirect URI must not contain a fragment component.";
            return false;
        }

        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri))
        {
            errorReason = "Redirect URI must be a valid absolute URI.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            errorReason = "Redirect URI must not contain a fragment component.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errorReason = "Redirect URI must not contain embedded credentials.";
            return false;
        }

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !isHttp)
        {
            errorReason = "Redirect URI must use the https scheme (or http for loopback addresses only).";
            return false;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            errorReason = "Redirect URI must specify a valid host.";
            return false;
        }

        var isLoopback = IsLoopbackHost(host);
        if (isHttp && !isLoopback)
        {
            errorReason = "HTTP redirect URIs are only permitted for loopback hosts (localhost, 127.0.0.1, [::1]).";
            return false;
        }

        if (!isLoopback && IPAddress.TryParse(host, out var ip) && IsDisallowedPrivateOrSpecialIp(ip))
        {
            errorReason = "Redirect URI host must not target a private, link-local, or non-routable IP address.";
            return false;
        }

        return true;
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static bool IsPkceUnreservedChar(char ch) =>
        ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.' or '_' or '~';

    private static bool IsLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    private static bool IsDisallowedPrivateOrSpecialIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,                                            // 0.0.0.0/8 (unspecified)
                10 => true,                                           // 10.0.0.0/8 (RFC 1918)
                100 when bytes[1] is >= 64 and <= 127 => true,        // 100.64.0.0/10 (CGNAT)
                127 => false,                                         // loopback handled separately
                169 when bytes[1] == 254 => true,                     // 169.254.0.0/16 (link-local / cloud metadata)
                172 when bytes[1] is >= 16 and <= 31 => true,         // 172.16.0.0/12 (RFC 1918)
                192 when bytes[1] == 168 => true,                     // 192.168.0.0/16 (RFC 1918)
                >= 224 => true,                                       // multicast / reserved / broadcast
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // fc00::/7 Unique Local Addresses (ULA)
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }
        }

        return false;
    }
}
