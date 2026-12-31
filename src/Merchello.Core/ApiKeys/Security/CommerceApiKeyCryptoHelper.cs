using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.ApiKeys.Security;

/// <summary>
/// Cryptographic and network helpers for M2M Admin API Keys (<c>mk_live_*</c>).
/// Uses per-key random salts with HMAC-SHA256 and constant-time comparison.
/// </summary>
public static class CommerceApiKeyCryptoHelper
{
    public const int PrefixLength = 16;
    private const int KeyRandomBytes = 32;
    private const int SaltRandomBytes = 16;

    /// <summary>
    /// Generates a cryptographically strong raw M2M API key (<c>mk_live_...</c>) along with
    /// its public prefix, random salt, and salted HMAC-SHA256 hash.
    /// </summary>
    public static (string PlaintextKey, string KeyPrefix, string KeySalt, string KeyHash) GenerateKey()
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(KeyRandomBytes);
        var plaintext = CommerceApiKeyAuthenticationDefaults.LiveKeyPrefix + Base64UrlEncode(tokenBytes);
        var prefix = ExtractPrefix(plaintext);
        var saltBytes = RandomNumberGenerator.GetBytes(SaltRandomBytes);
        var saltHex = Convert.ToHexStringLower(saltBytes);
        var hashHex = ComputeSaltedHash(plaintext, saltHex);
        return (plaintext, prefix, saltHex, hashHex);
    }

    public static string ExtractPrefix(string rawKey)
    {
        if (string.IsNullOrEmpty(rawKey))
        {
            return string.Empty;
        }

        return rawKey.Length <= PrefixLength ? rawKey : rawKey[..PrefixLength];
    }

    public static string ComputeSaltedHash(string rawKey, string saltHex)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawKey);
        ArgumentException.ThrowIfNullOrEmpty(saltHex);

        var saltBytes = Convert.FromHexString(saltHex);
        var keyBytes = Encoding.UTF8.GetBytes(rawKey);
        var hash = HMACSHA256.HashData(saltBytes, keyBytes);
        return Convert.ToHexStringLower(hash);
    }

    public static bool VerifySaltedHash(string? rawKey, string? saltHex, string? expectedHashHex)
    {
        if (string.IsNullOrEmpty(rawKey) ||
            string.IsNullOrEmpty(saltHex) ||
            string.IsNullOrEmpty(expectedHashHex))
        {
            return false;
        }

        try
        {
            var computedHex = ComputeSaltedHash(rawKey, saltHex);
            var computedBytes = Encoding.UTF8.GetBytes(computedHex);
            var expectedBytes = Encoding.UTF8.GetBytes(expectedHashHex);
            return computedBytes.Length == expectedBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(computedBytes, expectedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    [Obsolete("This hash has no key, so every IPv4 address can be tried against it. Use IMcpIpHasher.")]
    public static string? HashIpAddress(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return null;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ipAddress.Trim().ToLowerInvariant()));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>
    /// Validates a list of IP addresses or CIDR notations (e.g. <c>203.0.113.10</c> or <c>10.0.0.0/24</c>).
    /// </summary>
    public static bool TryNormalizeIpAllowlist(
        IEnumerable<string>? entries,
        out List<string> normalized,
        out string? error)
    {
        normalized = [];
        error = null;

        if (entries == null)
        {
            return true;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in entries)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (trimmed.Contains('/'))
            {
                if (!System.Net.IPNetwork.TryParse(trimmed, out var network))
                {
                    error = $"Invalid CIDR range '{trimmed}'.";
                    return false;
                }

                var canonical = NormalizeNetwork(network).ToString();
                if (seen.Add(canonical))
                {
                    normalized.Add(canonical);
                }
            }
            else
            {
                if (!IPAddress.TryParse(trimmed, out var ip))
                {
                    error = $"Invalid IP address '{trimmed}'.";
                    return false;
                }

                var canonical = NormalizeIp(ip).ToString();
                if (seen.Add(canonical))
                {
                    normalized.Add(canonical);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Checks whether <paramref name="remoteIpString"/> is permitted by <paramref name="allowedIpCidrs"/>.
    /// Empty allowlists allow all callers. Non-empty allowlists fail closed if remote IP is missing or unparseable.
    /// </summary>
    public static bool IsIpAllowed(string? remoteIpString, IReadOnlyCollection<string>? allowedIpCidrs)
    {
        if (allowedIpCidrs == null || allowedIpCidrs.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(remoteIpString) || !IPAddress.TryParse(remoteIpString.Trim(), out var remoteIp))
        {
            return false;
        }

        remoteIp = NormalizeIp(remoteIp);

        foreach (var entry in allowedIpCidrs)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var trimmed = entry.Trim();
            if (trimmed.Contains('/'))
            {
                if (System.Net.IPNetwork.TryParse(trimmed, out var network) &&
                    NormalizeNetwork(network).Contains(remoteIp))
                {
                    return true;
                }
            }
            else if (IPAddress.TryParse(trimmed, out var allowedIp) && NormalizeIp(allowedIp).Equals(remoteIp))
            {
                return true;
            }
        }

        return false;
    }

    private static IPAddress NormalizeIp(IPAddress ip) =>
        ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static System.Net.IPNetwork NormalizeNetwork(System.Net.IPNetwork network) =>
        network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96
            ? new System.Net.IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
            : network;

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
