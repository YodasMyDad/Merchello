using Merchello.Core.Accounting.Models;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.DraftOrders.Services;

/// <content>The tax of a quote, and what happens when the tax provider gives no answer.</content>
public partial class DraftOrderService
{
    /// <summary>
    /// Works out the amounts and tax rates of a draft order in the scope of its own store. The tax provider can be asked, so
    /// call it outside any EFCoreScope.
    /// </summary>
    /// <param name="shippingPricesIncludeTax">Whether the delivery charge includes tax, or null for the setting of the store.</param>
    private async Task CalculateAmountsAsync(
        DraftOrder draft,
        bool? shippingPricesIncludeTax,
        MerchelloSettings storeSettings,
        CancellationToken ct)
    {
        await QuoteCalculator.CalculateNewAsync(draft, shippingPricesIncludeTax, storeSettings, Baskets, lineItemFactory, ct);
        if (QuoteBasis.Get(draft) is not { IsTaxEstimated: true } basis)
        {
            return;
        }

        QuoteBasis.Set(draft, basis with
        {
            IsTaxUnknown = await QuoteTaxEstimate.HasNoRateAsync(draft, basis, storeSettings.TaxCalculationSource, taxService, ct)
        });
        logger.LogWarning(
            "The tax provider did not answer, so the tax of draft order {DraftNumber} comes from the tax rates of the store",
            draft.DraftNumber);
    }

    /// <summary>
    /// Asks the tax provider again about a quote that it gave no answer for, and saves what the quote costs now. Call it
    /// before the quote is promised to the buyer or becomes an order, outside any EFCoreScope.
    /// </summary>
    /// <returns>
    /// The draft order as it is now, why it may not be promised, or null, and what staff must know about its tax, or null.
    /// </returns>
    private async Task<(DraftOrder Draft, string? Problem, string? Warning)> AskTaxProviderAgainAsync(DraftOrder read, CancellationToken ct)
    {
        if (!QuoteTaxEstimate.IsEstimated(read) || await GetByIdAsync(read.Id, ct) is not { } draft)
        {
            return (read, null, null);
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(read.StoreId, multiStoreService, ct);
        using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
        {
            var runtime = storeSettingsService != null ? await storeSettingsService.GetRuntimeSettingsAsync(ct) : null;
            await CalculateAmountsAsync(draft, QuoteBasis.Get(draft)?.ShippingPricesIncludeTax, runtime?.Merchello ?? settings.Value, ct);
        }

        if (QuoteTaxEstimate.IsTaxUnknown(draft))
        {
            return (read, QuoteTaxEstimate.Describe(draft), null);
        }

        if (await SaveAmountsAsync(read, draft, ct) is { } problem)
        {
            return (read, problem, null);
        }

        List<string> warnings = [];
        if (draft.Total != read.Total)
        {
            warnings.Add(
                $"The tax of draft order {draft.DraftNumber} was worked out again. Its total is now " +
                $"{currencyService.FormatWithSymbol(draft.Total, draft.CurrencySymbol)} instead of {currencyService.FormatWithSymbol(read.Total, read.CurrencySymbol)}.");
        }

        if (QuoteTaxEstimate.Describe(draft) is { } estimate)
        {
            warnings.Add(estimate);
        }

        return (await GetByIdAsync(read.Id, ct) ?? draft, null, warnings.Count == 0 ? null : string.Join(" ", warnings));
    }

    /// <summary>
    /// Saves the amounts of a quote that were worked out again, unless somebody changed the quote since. An unpaid order that
    /// its buyer placed for the old total or tax is cancelled, as when staff save the quote.
    /// </summary>
    /// <returns>Why nothing was saved, or null.</returns>
    private async Task<string?> SaveAmountsAsync(DraftOrder read, DraftOrder calculated, CancellationToken ct)
    {
        string? problem = null;
        List<StockHold> staleReservations = [];
        List<(Order Order, OrderStatus Before)> cancelledOrders = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var (tracked, checkoutInvoice, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                    db,
                    db.DraftOrders.ApplyStoreScope(storeContext, d => d.StoreId).Include(d => d.LineItems).AsSplitQuery(),
                    read,
                    GetConvertedInvoicePaymentState,
                    cancelsInvoice: true,
                    ct);
                var lines = calculated.LineItems.ToDictionary(line => line.Id);
                problem = checkoutProblem ??
                          (tracked != null &&
                           tracked.Status == read.Status &&
                           DraftTaxQuestion.IsSame(read, tracked) &&
                           tracked.LineItems.All(line => lines.ContainsKey(line.Id))
                              ? null
                              : "The draft order was changed while its tax was worked out. Reload it and try again.");
                if (problem != null)
                {
                    return false;
                }

                (tracked!.SubTotal, tracked.Tax, tracked.Total) = (calculated.SubTotal, calculated.Tax, calculated.Total);
                tracked.ExtendedData = new Dictionary<string, object>(tracked.ExtendedData);
                QuoteBasis.Set(tracked, QuoteBasis.Get(calculated));
                tracked.DateUpdated = DateTime.UtcNow;
                foreach (var line in tracked.LineItems)
                {
                    line.TaxRate = lines[line.Id].TaxRate;
                    line.ExtendedData = new Dictionary<string, object>(line.ExtendedData);
                    DraftLineFacts.CopyRateSource(lines[line.Id], line);
                }

                // With prices that include tax only the tax changes
                if (checkoutInvoice != null && !DraftOrderQuoteFingerprint.Matches(DraftOrderQuoteFingerprint.Compute(read), calculated))
                {
                    (staleReservations, cancelledOrders) = await DraftOrderCheckoutInvoice.CancelAsync(db, checkoutInvoice, "Draft order quote updated", ct);
                    tracked.ConvertedInvoiceId = null;
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await FinishCheckoutInvoiceAsync(read, staleReservations, cancelledOrders);
        return problem;
    }

    /// <summary>
    /// Works out what the order from a draft order contains, and tells the tax provider about the sale. A quote that the
    /// provider gave no answer for is asked about once more, unless a buyer already has its total. Call it before the draft
    /// order is locked and before any stock is reserved, outside any EFCoreScope.
    /// </summary>
    private async Task AskTaxProviderAsync(
        ConvertDraftOrderParameters parameters,
        DraftOrder draft,
        DraftSale sale,
        MerchelloSettings storeSettings,
        CrudResult<Invoice> result,
        CancellationToken ct)
    {
        string? warning = null;
        if (!IsPromised(draft))
        {
            var totalShown = draft.Total;
            (draft, var problem, warning) = await AskTaxProviderAgainAsync(draft, ct);
            if (problem == null && parameters.MarkAsPaid && draft.Total != totalShown)
            {
                // Staff were paid the total they saw
                problem = $"{warning} No order was made yet, because you marked it as paid. Check the new total, then convert it again.";
            }

            if (problem != null)
            {
                result.AddErrorMessage(problem);
                return;
            }
        }

        var taxExemptionNumber = draft.TaxExempt ? await GetTaxExemptionNumberAsync(draft, ct) : null;
        var (quote, calculation) = await QuoteCalculator.CalculateOrderAsync(draft, taxExemptionNumber, storeSettings, Baskets, lineItemFactory, ct);
        sale.Set(draft, quote, calculation, taxExemptionNumber, warning);
    }

    private static Task<T> LockWhenAskedAsync<T>(DraftSale sale, Guid draftOrderId, Func<Task<T>> action, CancellationToken ct) =>
        sale.Draft == null ? action() : DraftOrderLocks.ExecuteLockedAsync(draftOrderId, action, ct);

    /// <summary>Whether a buyer has a payment link that promises the total of the draft order.</summary>
    private static bool IsPromised(DraftOrder draft) =>
        draft.Status == DraftOrderStatus.LinkSent && (draft.PaymentLinkExpiresAtUtc is not { } expires || expires > DateTime.UtcNow);

    /// <summary>
    /// Tells staff that the tax provider did not hear about an order made from a quote. The order has the quoted tax.
    /// </summary>
    private string DescribeUnreportedSale(DraftOrder draft, string? providerError) =>
        $"The tax provider gave no answer when this order was made, so it has the tax of its quote, " +
        $"{currencyService.FormatWithSymbol(draft.Tax, draft.CurrencySymbol)}" +
        $"{(QuoteTaxEstimate.DescribeRates(draft) is { } rates ? $", from the tax rates of your store ({rates})" : string.Empty)}. " +
        $"Check that the sale is in the report of the tax provider, and add it there when it is not.{(string.IsNullOrWhiteSpace(providerError) ? string.Empty : $" The answer was: {providerError.Trim()}")}";
}
