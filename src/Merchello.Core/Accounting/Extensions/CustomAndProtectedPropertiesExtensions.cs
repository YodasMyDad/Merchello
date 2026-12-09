using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Helpers for canonicalizing customer-supplied <c>CustomPropertiesJson</c> (including deterministic SHA-256 hash
/// used to prevent identical-SKU basket lines with distinct personalizations from merging) and accessing
/// server-only <c>ProtectedExtendedDataJson</c> safely (P5.3).
/// </summary>
public static class CustomAndProtectedPropertiesExtensions
{
    public static Dictionary<string, string> DeserializeStringDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return raw == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string? SerializeCanonical(IDictionary<string, string>? properties)
    {
        if (properties == null || properties.Count == 0)
        {
            return null;
        }

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kvp in properties)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key)) continue;
            var val = kvp.Value?.Trim() ?? string.Empty;
            if (val.Length == 0) continue;
            sorted[kvp.Key.Trim()] = val;
        }

        return sorted.Count == 0 ? null : JsonSerializer.Serialize(sorted);
    }

    public static string ComputeCustomPropertiesHash(string? customPropertiesJson)
    {
        if (string.IsNullOrWhiteSpace(customPropertiesJson))
        {
            return string.Empty;
        }

        var parsed = DeserializeStringDictionary(customPropertiesJson);
        var canonical = SerializeCanonical(parsed);
        if (string.IsNullOrEmpty(canonical))
        {
            return string.Empty;
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hashBytes);
    }

    public static Dictionary<string, string> GetCustomProperties(this LineItem lineItem) =>
        DeserializeStringDictionary(lineItem.CustomPropertiesJson);

    public static void SetCustomProperties(this LineItem lineItem, IDictionary<string, string>? properties)
    {
        lineItem.CustomPropertiesJson = SerializeCanonical(properties);
    }

    public static Dictionary<string, string> GetProtectedExtendedData(this LineItem lineItem) =>
        DeserializeStringDictionary(lineItem.ProtectedExtendedDataJson);

    public static void SetProtectedExtendedData(this LineItem lineItem, IDictionary<string, string>? properties)
    {
        lineItem.ProtectedExtendedDataJson = SerializeCanonical(properties);
    }

    public static Dictionary<string, string> GetProtectedExtendedData(this Basket basket) =>
        DeserializeStringDictionary(basket.ProtectedExtendedDataJson);

    public static void SetProtectedExtendedData(this Basket basket, IDictionary<string, string>? properties)
    {
        basket.ProtectedExtendedDataJson = SerializeCanonical(properties);
    }

    public static Dictionary<string, string> GetProtectedExtendedData(this Order order) =>
        DeserializeStringDictionary(order.ProtectedExtendedDataJson);

    public static void SetProtectedExtendedData(this Order order, IDictionary<string, string>? properties)
    {
        order.ProtectedExtendedDataJson = SerializeCanonical(properties);
    }
}
