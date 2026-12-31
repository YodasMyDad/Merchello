using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The gateway accounts that payments were taken with. See <see cref="PaymentAccounts"/>.
/// </summary>
public partial class PaymentService
{
    /// <summary>
    /// Gives the provider with the account that took the payment. Call it in the store of the invoice.
    /// </summary>
    /// <returns>The provider, and what staff must know when it uses another account than the one that took the payment.</returns>
    private async Task<(RegisteredPaymentProvider? Provider, string? Hint)> GetProviderOfPaymentAsync(
        Payment payment,
        CancellationToken cancellationToken)
    {
        Dictionary<string, object>? extendedData;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            extendedData = await scope.ExecuteWithContextAsync(async db => (await db.Invoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, cancellationToken))?.ExtendedData);
            scope.Complete();
        }

        var (provider, isOtherAccount) = await PaymentAccounts.GetProviderAsync(
            providerManager, storeContext, extendedData, payment, cancellationToken);
        return (provider, isOtherAccount
            ? $" This payment was taken with the {payment.PaymentProviderAlias} account of the store, but the store now uses the global account. If that is another account, do this at {payment.PaymentProviderAlias} and record it here by hand."
            : null);
    }

    /// <summary>
    /// What to remember about the gateway account of a new payment: whether it is in test mode, so that staff see that no
    /// real money may have come in, and whose account it is. Never stops a payment.
    /// </summary>
    private async Task<(bool IsTest, bool IsAccountKnown, Guid? AccountStoreId)> DescribeAccountAsync(
        RecordPaymentParameters parameters,
        CancellationToken cancellationToken)
    {
        if (!IsGatewayMoney(parameters) || string.IsNullOrWhiteSpace(parameters.ProviderAlias))
        {
            return default;
        }

        try
        {
            var isTest = await TestModePayments.IsTestAsync(
                await providerManager.GetProviderAsync(parameters.ProviderAlias, requireEnabled: false, cancellationToken),
                cancellationToken);

            Guid? storeId;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                storeId = await scope.ExecuteWithContextAsync(async db => await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == parameters.InvoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(cancellationToken));
                scope.Complete();
            }

            // A webhook can come in on the address of another store
            var target = await storeContext.ResolveStoreScopeTargetAsync(storeId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(target);
            var setting = (await providerManager.GetProviderAsync(parameters.ProviderAlias, requireEnabled: false, cancellationToken))?.Setting;
            return (isTest, storeId.HasValue && setting != null, setting?.CredentialsStoreId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not tell which account of {Provider} took a payment.", parameters.ProviderAlias);
            return default;
        }
    }
}
