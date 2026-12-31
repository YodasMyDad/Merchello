using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Marks on a session or run that say: a customer was removed while this could not be checked, because the file is on
/// another server or the import was running. Whoever has the file checks it before it is used.
/// </summary>
/// <remarks>
/// A mark does not hold the customer's address. It holds a salted hash of it, encrypted with the site's data protection
/// keys, so a copy of the database is not enough to test an address against it. A mark goes as soon as the check is done,
/// or with the file. A session keeps its marks in <c>TransformsJson</c>, which nothing else uses, and a run next to its
/// options.
/// </remarks>
internal static class DataSyncErasureMarks
{
    private const string MarksProperty = "erasureMarks";

    /// <summary>
    /// Text that only JSON with a mark holds.
    /// </summary>
    public const string Marker = "\"erasureMarks\":[";

    private const string Purpose = "Merchello.DataSync.ErasureMark.v1";
    private const int SaltLength = 16;

    /// <summary>
    /// Null when this site has no data protection. The caller must then do without a mark.
    /// </summary>
    public static string? Create(IDataProtectionProvider? dataProtection, IReadOnlyCollection<string> emails)
    {
        if (dataProtection == null || emails.Count == 0)
        {
            return null;
        }

        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] content = [.. salt, .. emails.SelectMany(email => Hash(salt, email))];
        return Convert.ToBase64String(dataProtection.CreateProtector(Purpose).Protect(content));
    }

    public static List<string> Read(string? json) =>
        Parse(json)?[MarksProperty] is JsonArray marks
            ? [.. marks.Select(m => m?.ToString() ?? string.Empty).Where(m => m.Length > 0)]
            : [];

    public static string Add(string? json, IEnumerable<string> marks)
    {
        var node = Parse(json) ?? [];
        node[MarksProperty] = new JsonArray([.. Read(json).Concat(marks).Distinct().Select(m => (JsonNode)m)]);
        return node.ToJsonString();
    }

    public static string? Remove(string? json)
    {
        if (Parse(json) is not { } node || !node.Remove(MarksProperty))
        {
            return json;
        }

        return node.Count == 0 ? null : node.ToJsonString();
    }

    /// <summary>
    /// Removes everything except the marks.
    /// </summary>
    public static string? KeepOnlyMarks(string? json) => Read(json) is { Count: > 0 } marks ? Add(null, marks) : null;

    /// <summary>
    /// Whether one of the addresses belongs to a customer who was removed. Null when a mark was made with other keys, so
    /// this server cannot tell.
    /// </summary>
    public static bool? Matches(IDataProtectionProvider? dataProtection, IReadOnlyCollection<string> marks, IReadOnlySet<string> emails)
    {
        if (dataProtection == null)
        {
            return marks.Count > 0 ? null : false;
        }

        var isKnown = true;
        foreach (var mark in marks)
        {
            if (TryRead(dataProtection, mark) is not { } content)
            {
                isKnown = false;
                continue;
            }

            var salt = content[..SaltLength];
            var hashes = content[SaltLength..].Chunk(SHA256.HashSizeInBytes).Select(Convert.ToHexString).ToHashSet();
            if (emails.Any(email => hashes.Contains(Convert.ToHexString(Hash(salt, email)))))
            {
                return true;
            }
        }

        return isKnown ? false : null;
    }

    /// <summary>
    /// Whether this server has the keys that the mark was made with.
    /// </summary>
    public static bool IsReadable(IDataProtectionProvider? dataProtection, string mark) => TryRead(dataProtection, mark) != null;

    private static byte[]? TryRead(IDataProtectionProvider? dataProtection, string mark)
    {
        try
        {
            return dataProtection?.CreateProtector(Purpose).Unprotect(Convert.FromBase64String(mark));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static byte[] Hash(byte[] salt, string email) =>
        SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())]);

    private static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
