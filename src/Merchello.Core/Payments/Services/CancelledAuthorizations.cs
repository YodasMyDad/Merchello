using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Remembers on the invoice the authorizations that the gateway cancelled before their payment was on record. Events can
/// arrive in the wrong order, and the money of such an authorization is not reserved any more.
/// </summary>
internal static class CancelledAuthorizations
{
    internal const string Key = "CancelledAuthorizations";
    private const int MaxEntries = 25;

    internal static void Add(Invoice invoice, string providerAlias, string transactionId)
    {
        var cancelled = Read(invoice);
        cancelled.Remove(GetEntry(providerAlias, transactionId));
        cancelled.Add(GetEntry(providerAlias, transactionId));
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(cancelled.TakeLast(MaxEntries));
    }

    internal static bool Contains(Invoice invoice, string? providerAlias, string? transactionId) =>
        !string.IsNullOrWhiteSpace(providerAlias) &&
        !string.IsNullOrWhiteSpace(transactionId) &&
        Read(invoice).Contains(GetEntry(providerAlias, transactionId));

    private static string GetEntry(string providerAlias, string transactionId) =>
        $"{providerAlias.Trim().ToLowerInvariant()}:{transactionId.Trim()}";

    private static List<string> Read(Invoice invoice)
    {
        if (!invoice.ExtendedData.TryGetValue(Key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
