using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// What the store's tax provider has to do with a renewal. The payment gateway charges a renewal without asking the tax
/// provider, so the provider is told afterwards, with the amounts that were really paid.
/// </summary>
/// <param name="ProviderAlias">The provider that has to know the sale, or null.</param>
/// <param name="ProductTaxRate">
/// The rate (percent) that the provider gave for the product when it was sold, also when that is 0. The renewal price holds
/// tax at that rate, and not at the rate of the store's own tax groups. Null when no provider calculated the sale, or the
/// rate is not known.
/// </param>
/// <param name="IsProviderUnknown">A provider is active but cannot be loaded, and nothing tells which one.</param>
internal sealed record SubscriptionRenewalTax(string? ProviderAlias, decimal? ProductTaxRate, bool IsProviderUnknown)
{
    private const string UnknownProviderNote =
        "The tax provider could not be used when this renewal was paid, so it does not know this sale. Check it under Tax, and " +
        "enter this sale there by hand.";

    /// <summary>Reads the provider of the current store. Must run outside a transaction.</summary>
    public static async Task<SubscriptionRenewalTax> LoadAsync(
        ITaxProviderManager? taxProviderManager,
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        Guid subscriptionId,
        Guid productId,
        SubscriptionRenewalTerms terms,
        Dictionary<string, object>? previousInvoiceData,
        CancellationToken cancellationToken)
    {
        var none = new SubscriptionRenewalTax(null, null, false);
        if (taxProviderManager == null)
        {
            return none;
        }

        string? alias;
        var active = await taxProviderManager.GetActiveProviderAsync(cancellationToken);
        var isMissing = active == null && await taxProviderManager.HasFailedActiveProviderAsync(cancellationToken);
        if (isMissing)
        {
            // The sale is sent when the provider can be used again. With settings that cannot be read it is still listed.
            alias = (await taxProviderManager.GetProvidersAsync(cancellationToken))?.FirstOrDefault(p => p.IsActive)?.Metadata.Alias
                ?? GetProviderAlias(previousInvoiceData);
        }
        else
        {
            alias = active?.Metadata.Alias;
        }

        if (!IsExternal(alias))
        {
            return isMissing ? none with { IsProviderUnknown = true } : none;
        }

        return new SubscriptionRenewalTax(
            isMissing || active?.Provider is ITaxTransactionLifecycleProvider ? alias : null,
            await FindSoldRateAsync(efCoreScopeProvider, subscriptionId, productId, terms.Shipping, cancellationToken),
            IsProviderUnknown: false);
    }

    /// <summary>
    /// Makes sure that the tax provider is told about a paid renewal. The mark is saved together with the invoice, so a site
    /// that stops here loses nothing: <see cref="TaxTransactionRetryJob"/> sends the sale within some minutes, and also
    /// waits for an order on hold.
    /// </summary>
    public void Prepare(Invoice invoice, SubscriptionWebhookData data, decimal shippingCost, decimal productTaxRate, ICurrencyService currencyService)
    {
        if (invoice.Total <= 0m || (ProviderAlias == null && !IsProviderUnknown))
        {
            return;
        }

        if (data.IsTaxReportedByProvider)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.FiledByGateway] = true;
            return;
        }

        if (ProviderAlias == null)
        {
            InvoiceService.AddStaffNote(invoice, UnknownProviderNote);
            return;
        }

        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = ProviderAlias;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.CollectedWithoutProvider] = true;
        TaxTransactionRetrySchedule.SetNext(invoice.ExtendedData, DateTime.UtcNow);

        // The division of the total between goods, delivery and tax is known here, and nowhere later
        var shippingTax = GetShippingTax(invoice, shippingCost, productTaxRate, currencyService);
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderTotalTax] = invoice.Tax;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderShippingTax] = shippingTax;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderNetShipping] = invoice.PricesIncludeTax ? shippingCost - shippingTax : shippingCost;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderCoveredTotal] = invoice.Total;
    }

    private static decimal GetShippingTax(Invoice invoice, decimal shippingCost, decimal productTaxRate, ICurrencyService currencyService)
    {
        if (shippingCost <= 0m)
        {
            return 0m;
        }

        var productTax = invoice.PricesIncludeTax
            ? invoice.SubTotal - currencyService.Round(invoice.SubTotal / (1m + (productTaxRate / 100m)), invoice.CurrencyCode)
            : currencyService.Round(invoice.SubTotal * (productTaxRate / 100m), invoice.CurrencyCode);
        var smallestUnit = 1m / (decimal)Math.Pow(10, currencyService.GetDecimalPlaces(invoice.CurrencyCode));
        var shippingTax = invoice.Tax - productTax;

        // One unit is the rounding of the product's tax
        return shippingTax <= smallestUnit ? 0m : shippingTax;
    }

    /// <summary>
    /// The rate that the customer accepted, or else the latest one on an invoice of this subscription. Null when the store's
    /// own rates were used: then the rate of today counts, as without a provider.
    /// </summary>
    private static async Task<decimal?> FindSoldRateAsync(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        Guid subscriptionId,
        Guid productId,
        SubscriptionRenewalShipping? acceptedTerms,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var lines = await scope.ExecuteWithContextAsync(async db => await (
            from subscriptionInvoice in db.SubscriptionInvoices.AsNoTracking()
            join invoice in db.Invoices.AsNoTracking() on subscriptionInvoice.InvoiceId equals invoice.Id
            join order in db.Orders.AsNoTracking() on invoice.Id equals order.InvoiceId
            join line in db.LineItems.AsNoTracking() on order.Id equals line.OrderId
            where subscriptionInvoice.SubscriptionId == subscriptionId && line.ProductId == productId
            orderby subscriptionInvoice.DateCreated descending
            select new { line.TaxRate, line.IsTaxable, line.Amount, invoice.ExtendedData }).ToListAsync(cancellationToken));
        scope.Complete();

        // A renewal has the provider's alias too, but the provider did not calculate it
        var calculated = lines
            .Where(line => IsExternal(GetProviderAlias(line.ExtendedData)) &&
                           !IsSet(line.ExtendedData, TaxLifecycleExtendedDataKeys.CollectedWithoutProvider))
            .ToList();
        if (calculated.Count > 0 && acceptedTerms is { IsTaxExempt: false })
        {
            return acceptedTerms.ProductTaxRate;
        }

        // The 0 of a free trial or an exempt customer says nothing about the product
        return calculated
            .FirstOrDefault(line => line.TaxRate > 0m ||
                                    (line.IsTaxable && line.Amount > 0m && !IsSet(line.ExtendedData, Constants.ExtendedDataKeys.IsTaxExempt)))
            ?.TaxRate;
    }

    private static bool IsSet(Dictionary<string, object> data, string key) =>
        data.TryGetValue(key, out var raw) && bool.TryParse(raw.UnwrapJsonElement()?.ToString(), out var isSet) && isSet;

    private static bool IsExternal(string? alias) =>
        !string.IsNullOrWhiteSpace(alias) && !string.Equals(alias, "manual", StringComparison.OrdinalIgnoreCase);

    private static string? GetProviderAlias(Dictionary<string, object>? data) =>
        data != null && data.TryGetValue(Constants.ExtendedDataKeys.TaxProviderAlias, out var raw) ? raw.UnwrapJsonElement()?.ToString() : null;
}
