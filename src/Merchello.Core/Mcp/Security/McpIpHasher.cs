using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// HMAC-SHA-256 of an IP address with a random key of this site.
/// </summary>
/// <remarks>
/// The database only holds the key encrypted with the site's data protection keys, so a copy of the database is not enough
/// to test addresses. Every stored key has its own entry. A server uses the oldest entry that it can read and adds one when
/// it can read none, so servers with other data protection keys never overwrite each other's key. Their values for the same
/// address differ, as do the values from before and after the data protection keys were lost. Without data protection or a
/// database the key lives as long as the process.
/// </remarks>
public sealed class McpIpHasher(
    IKeyValueService? keyValueService = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    ILogger<McpIpHasher>? logger = null) : IMcpIpHasher
{
    /// <summary>
    /// Start of every keyed value. Values without it were stored by an earlier version.
    /// </summary>
    public const string Prefix = "k1:";

    /// <summary>
    /// Start of the unkeyed values that earlier versions wrote to the audit trail.
    /// </summary>
    public const string UnkeyedAuditPrefix = "h:";

    internal const string KeyNamePrefix = "Merchello.Mcp.IpHashKey.";

    /// <summary>
    /// A server that loses its data protection keys at every start would add an entry each time. From this number on the
    /// oldest entry is used again.
    /// </summary>
    internal const int MaxStoredKeys = 20;

    private const string Purpose = "Merchello.Mcp.IpHashKey.v1";
    private const int KeyLength = 32;

    // Earlier versions kept only this much of the hash in the audit trail, so the keyed value is made from this part.
    private const int UnkeyedAuditLength = 32;

    // Prefix and hash fit the 45 characters of AuditTrailEntry.IpAddress.
    private const int HashLength = 40;

    private readonly byte[] _processKey = RandomNumberGenerator.GetBytes(KeyLength);
    private readonly Lock _lock = new();
    private byte[]? _storedKey;
    private long _readAgainAt = long.MaxValue;

    /// <summary>
    /// When a server that added a key looks again. Another server may have added an older one at the same moment.
    /// </summary>
    internal TimeSpan ReadAgainAfter { get; init; } = TimeSpan.FromMinutes(1);

    public string? Hash(string? ipAddress) =>
        string.IsNullOrWhiteSpace(ipAddress)
            ? null
            : HashPart(McpCryptoHelper.ComputeSha256Hex(ipAddress.Trim().ToLowerInvariant())[..UnkeyedAuditLength]);

    public string? UpgradeUnkeyedHash(string? storedValue)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            return null;
        }

        var hash = storedValue.StartsWith(UnkeyedAuditPrefix, StringComparison.Ordinal)
            ? storedValue[UnkeyedAuditPrefix.Length..]
            : storedValue;

        return hash.Length >= UnkeyedAuditLength && hash.All(char.IsAsciiHexDigit)
            ? HashPart(hash[..UnkeyedAuditLength].ToLowerInvariant())
            : null;
    }

    private string HashPart(string part) =>
        Prefix + Convert.ToHexStringLower(HMACSHA256.HashData(GetKey(), Encoding.ASCII.GetBytes(part)))[..HashLength];

    private byte[] GetKey()
    {
        if (_storedKey is { } key && Environment.TickCount64 < Volatile.Read(ref _readAgainAt))
        {
            return key;
        }

        if (keyValueService == null || dataProtectionProvider == null)
        {
            return _processKey;
        }

        lock (_lock)
        {
            try
            {
                if (_storedKey == null || Environment.TickCount64 >= _readAgainAt)
                {
                    _storedKey = ReadOrCreateKey(keyValueService, dataProtectionProvider.CreateProtector(Purpose));
                }

                return _storedKey;
            }
            catch (Exception ex)
            {
                // The address is only extra information, so a failure here must not stop the request.
                logger?.LogWarning(ex, "Could not read or store the key for MCP IP address hashes. A temporary key is used.");
                return _processKey;
            }
        }
    }

    private byte[] ReadOrCreateKey(IKeyValueService store, IDataProtector protector)
    {
        var entries = FindEntries(store);
        if (FindReadableKey(entries, protector) is { } existing)
        {
            Volatile.Write(ref _readAgainAt, long.MaxValue);
            return existing;
        }

        if (entries.Count > 0)
        {
            logger?.LogWarning(
                "None of the {Count} stored keys for MCP IP address hashes can be read with the data protection keys of this server. A new key is added, so hashes of this server do not match earlier ones or those of other servers. Share and keep the data protection keys to avoid this.",
                entries.Count);
        }

        // The names sort by time, so servers that add a key at the same moment agree on the oldest one when they look again
        var name = entries.Count < MaxStoredKeys
            ? KeyNamePrefix + Guid.CreateVersion7().ToString("N")
            : entries[0].Name;
        store.SetValue(name, protector.Protect(Convert.ToBase64String(_processKey)));

        Volatile.Write(ref _readAgainAt, Environment.TickCount64 + (long)ReadAgainAfter.TotalMilliseconds);
        return FindReadableKey(FindEntries(store), protector) ?? _processKey;
    }

    private static List<(string Name, string? Value)> FindEntries(IKeyValueService store) =>
        (store.FindByKeyPrefix(KeyNamePrefix) ?? new Dictionary<string, string?>())
        .OrderBy(entry => entry.Key, StringComparer.Ordinal)
        .Select(entry => (entry.Key, entry.Value))
        .ToList();

    private static byte[]? FindReadableKey(List<(string Name, string? Value)> entries, IDataProtector protector) =>
        entries.Select(entry => Read(entry.Value, protector)).FirstOrDefault(key => key != null);

    private static byte[]? Read(string? protectedKey, IDataProtector protector)
    {
        if (string.IsNullOrWhiteSpace(protectedKey))
        {
            return null;
        }

        try
        {
            var key = Convert.FromBase64String(protector.Unprotect(protectedKey));
            return key.Length == KeyLength ? key : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Written by a server with other data protection keys
            return null;
        }
    }
}
