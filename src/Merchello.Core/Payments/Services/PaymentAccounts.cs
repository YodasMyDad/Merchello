using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Remembers on the invoice whose gateway account took each payment: the store's own, or the global one. A store can
/// switch between the two, but only the account that took a payment can refund, capture or void it.
/// Payments that an older version recorded are not here. They go to the account that the store uses now.
/// </summary>
internal static class PaymentAccounts
{
    internal const string Key = "PaymentAccounts";

    /// <summary>
    /// Saves the account of a payment.
    /// </summary>
    /// <param name="invoice">The invoice of the payment.</param>
    /// <param name="paymentId">The payment.</param>
    /// <param name="ownerStoreId">The store that owns the account, or null for the global one.</param>
    internal static void Add(Invoice invoice, Guid paymentId, Guid? ownerStoreId)
    {
        var accounts = Read(invoice.ExtendedData);
        accounts[paymentId] = ownerStoreId;
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(accounts);
    }

    /// <summary>
    /// Gives the provider with the account that took the payment. Call it in the store of the invoice.
    /// </summary>
    /// <param name="providerManager">Gives the provider for the current store.</param>
    /// <param name="storeContext">Switches to the global account.</param>
    /// <param name="extendedData">The extended data of the payment's invoice.</param>
    /// <param name="payment">The payment.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>
    /// The provider, or null when it is not installed. The second value is true when the payment was taken with the store's
    /// own account and the store has none any more. Then this is the global account, which may be the same one.
    /// </returns>
    internal static async Task<(RegisteredPaymentProvider? Provider, bool IsOtherAccount)> GetProviderAsync(
        IPaymentProviderManager providerManager,
        IStoreContext? storeContext,
        IReadOnlyDictionary<string, object>? extendedData,
        Payment payment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
        {
            return (null, false);
        }

        var provider = await providerManager.GetProviderAsync(payment.PaymentProviderAlias, requireEnabled: false, cancellationToken);
        if (extendedData == null || storeContext == null || !Read(extendedData).TryGetValue(payment.Id, out var ownerStoreId))
        {
            return (provider, false);
        }

        var currentOwnerStoreId = provider?.Setting?.CredentialsStoreId;
        if (currentOwnerStoreId == ownerStoreId)
        {
            return (provider, false);
        }

        if (ownerStoreId != null)
        {
            return (provider, true);
        }

        using var globalScope = storeContext.BeginAllStoresScope();
        return (await providerManager.GetProviderAsync(payment.PaymentProviderAlias, requireEnabled: false, cancellationToken), false);
    }

    private static Dictionary<Guid, Guid?> Read(IReadOnlyDictionary<string, object> extendedData)
    {
        if (!extendedData.TryGetValue(Key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, Guid?>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
