using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Remembers on the invoice which payments were taken while the gateway was in test mode. The setting can change later.
/// Payments that an older version recorded are not marked.
/// </summary>
internal static class TestModePayments
{
    internal const string Key = "TestModePayments";

    /// <summary>
    /// Whether payments through this gateway are tests. Providers without settings have no account, so no test mode.
    /// </summary>
    internal static async Task<bool> IsTestAsync(RegisteredPaymentProvider? provider, CancellationToken cancellationToken)
    {
        if (provider?.Setting is not { } setting ||
            !(await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).Any())
        {
            return false;
        }

        // Stripe and Mollie go by the key. An older version can have saved a key that contradicts the setting.
        var isOtherKind = PaymentProviderManager.ValidateTestModeKeyConsistency(
            setting.ProviderAlias, setting.IsTestMode, setting.Configuration) != null;
        return setting.IsTestMode != isOtherKind;
    }

    internal static void Add(Invoice invoice, Guid paymentId) =>
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(Read(invoice).Append(paymentId).Distinct());

    /// <summary>
    /// The gateway's references of the test payments that count as paid.
    /// </summary>
    internal static List<string> GetReferences(Invoice invoice, IEnumerable<Payment> payments)
    {
        var ids = Read(invoice);
        return ids.Count == 0
            ? []
            : payments
                .Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true } && ids.Contains(p.Id))
                .OrderBy(p => p.DateCreated)
                .Select(p => string.IsNullOrWhiteSpace(p.TransactionId) ? p.Id.ToString() : p.TransactionId)
                .ToList();
    }

    private static List<Guid> Read(Invoice invoice)
    {
        if (!invoice.ExtendedData.TryGetValue(Key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
