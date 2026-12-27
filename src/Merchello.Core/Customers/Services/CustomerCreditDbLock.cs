using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Serializes trade-credit checks and purchase-order commits for one customer across all application servers.
/// Uses SQL Server transaction-scoped <c>sp_getapplock</c> (avoiding row locks on <c>merchelloCustomers</c>,
/// which would conflict with <c>CustomerPrivacyService</c> locking invoices before customers).
/// On SQLite, <c>ExecuteWriteWithContextAsync</c> already serializes writers via <c>umbracoLock</c>.
/// Must be acquired FIRST inside a write scope, before <c>OrderRowLock</c> (lock order: customer credit -> invoice -> order).
/// </summary>
internal static class CustomerCreditDbLock
{
    public const string CreditLimitExceededMessage =
        "This order exceeds your account credit limit. Please contact accounts or choose another payment method.";

    public static async Task LockAsync(MerchelloDbContext db, Guid customerId, CancellationToken ct)
    {
        if (customerId == Guid.Empty || db.Database.IsSqlite())
        {
            return;
        }

        var resource = $"merchello:customer-credit:{customerId:N}";
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 25000;
            IF @result < 0 THROW 51000, 'Another credit check for this customer did not finish in time. Try again.', 1;
            """,
            ct);
    }

    /// <summary>
    /// Verifies live customer credit-limit headroom inside the active write transaction (after <see cref="LockAsync"/>).
    /// Returns <c>null</c> when within limit or when the customer has no credit limit; otherwise returns the rejection message.
    /// </summary>
    public static async Task<string?> CheckLimitAsync(
        MerchelloDbContext db,
        IPaymentService paymentService,
        ICurrencyService currencyService,
        IStoreContext? storeContext,
        string fallbackStoreCurrencyCode,
        Guid customerId,
        Guid? basketId,
        Guid? invoiceToPayId,
        decimal additionalStoreExposure,
        CancellationToken ct)
    {
        var creditLimit = await db.Customers
            .AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => c.CreditLimit)
            .FirstOrDefaultAsync(ct);

        if (creditLimit is not { } enforcedLimit)
        {
            return null;
        }

        var invoices = await db.Invoices
            .AsNoTracking()
            .ApplyStoreScope(storeContext, i => i.StoreId)
            .Include(i => i.Payments)
            .Where(i => i.CustomerId == customerId && !i.IsDeleted && !i.IsCancelled)
            .ToListAsync(ct);

        decimal totalOutstanding = 0m;
        foreach (var invoice in invoices)
        {
            if (OrderPlacedWithoutAccount.IsPlacedWithOtherAddress(invoice))
            {
                continue;
            }

            if (basketId.HasValue &&
                invoice.BasketId == basketId.Value &&
                invoice.Id != invoiceToPayId &&
                !StatementService.IsPlacedForCreditLimit(invoice))
            {
                continue;
            }

            var invoiceStoreCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
                ? fallbackStoreCurrencyCode
                : invoice.StoreCurrencyCode;

            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoiceStoreCurrency
            });

            if (InvoiceBalanceRule.IsSettled(paymentStatus))
            {
                continue;
            }

            decimal balanceInStore;
            if (paymentStatus.BalanceDueInStoreCurrency.HasValue)
            {
                balanceInStore = paymentStatus.BalanceDueInStoreCurrency.Value;
            }
            else if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
                     string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase))
            {
                balanceInStore = currencyService.Round(paymentStatus.BalanceDue, invoiceStoreCurrency);
            }
            else if (invoice.PricingExchangeRate is > 0m)
            {
                balanceInStore = currencyService.Round(
                    paymentStatus.BalanceDue * invoice.PricingExchangeRate.Value,
                    invoiceStoreCurrency);
            }
            else
            {
                balanceInStore = currencyService.Round(paymentStatus.BalanceDue, invoiceStoreCurrency);
            }

            if (balanceInStore > 0m)
            {
                totalOutstanding += balanceInStore;
            }
        }

        return totalOutstanding > enforcedLimit || totalOutstanding + additionalStoreExposure > enforcedLimit
            ? CreditLimitExceededMessage
            : null;
    }
}
