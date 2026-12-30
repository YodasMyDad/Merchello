using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Locality.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// The tax of a quote. Delivered to the country and region it was made for, a quote costs exactly what the merchant
/// quoted, whatever changed in the shop since. Delivered elsewhere, the prices, discount and delivery charge stay and the
/// tax is worked out for the new destination, because the shop owes the tax there.
/// </summary>
internal static class QuoteTax
{
    private const decimal MaxTaxRounding = 0.02m;

    /// <summary>
    /// Whether an address is taxed as quoted: a quote for a tax-exempt buyer always is.
    /// </summary>
    public static async Task<bool> IsAsQuotedAsync(
        Basket basket,
        QuoteTerms quote,
        string? countryCode,
        string? regionCode,
        ITaxService? taxService,
        ITaxProviderManager? taxProviderManager,
        CancellationToken cancellationToken)
    {
        if (IsExempt(basket) || string.IsNullOrWhiteSpace(countryCode))
        {
            return true;
        }

        if (!Same(countryCode, quote.CountryCode))
        {
            return false;
        }

        if (Same(regionCode, quote.RegionCode) || Same(regionCode, quote.DeliveryRegionCode))
        {
            return true;
        }

        // In a country without a list of regions, the region is whatever the buyer typed in the county field
        var hasRegions = LocalityData.GetSubdivisions(quote.CountryCode.Trim()).Count > 0;
        if (hasRegions && !string.IsNullOrWhiteSpace(regionCode) && !string.IsNullOrWhiteSpace(quote.RegionCode))
        {
            return false;
        }

        // Nothing tells that this is another region, so it is the same destination unless the shop taxes it differently
        if (taxProviderManager != null)
        {
            var shippingTax = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, cancellationToken);
            var quotedShippingTax = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, quote.RegionCode, cancellationToken);
            if (shippingTax?.Mode != quotedShippingTax?.Mode ||
                shippingTax?.Rate != quotedShippingTax?.Rate ||
                (hasRegions && await HasExternalProviderAsync(taxProviderManager, cancellationToken)))
            {
                return false;
            }
        }

        foreach (var taxGroupId in TaxGroups(basket))
        {
            if (taxService != null &&
                await taxService.GetApplicableRateAsync(taxGroupId, countryCode, regionCode, cancellationToken) !=
                await taxService.GetApplicableRateAsync(taxGroupId, countryCode, quote.RegionCode, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gives the lines the tax rates the merchant quoted. For another destination the rates of the shop go on top.
    /// </summary>
    public static async Task SetLineRatesAsync(
        Basket basket,
        QuoteTerms quote,
        bool isTaxAsQuoted,
        string? countryCode,
        string? regionCode,
        ITaxService? taxService,
        CancellationToken cancellationToken)
    {
        var lines = QuotedLines(basket);
        if (lines.Count == quote.Lines.Count)
        {
            foreach (var (line, tax) in lines.Zip(quote.Lines))
            {
                line.TaxRate = tax.Rate;
                line.IsTaxable = tax.IsTaxable;
            }
        }

        if (isTaxAsQuoted || taxService == null || string.IsNullOrWhiteSpace(countryCode))
        {
            return;
        }

        foreach (var taxGroupId in TaxGroups(basket))
        {
            var rate = await taxService.GetApplicableRateAsync(taxGroupId, countryCode, regionCode, cancellationToken);
            foreach (var line in lines.Where(line => line.TaxGroupId == taxGroupId))
            {
                line.TaxRate = rate;
                line.IsTaxable = true;
            }
        }
    }

    /// <summary>
    /// Gives the lines of a quote that staff are saving the tax rates of the store. A rate that staff typed is kept, and so
    /// are the rates of an exempt buyer, who only has them to take home tax out of a price.
    /// </summary>
    public static async Task SetNewLineRatesAsync(
        Basket basket,
        IReadOnlyDictionary<Guid, decimal> typedRates,
        string? countryCode,
        string? regionCode,
        ITaxService? taxService,
        CancellationToken cancellationToken)
    {
        if (IsExempt(basket) || taxService == null || string.IsNullOrWhiteSpace(countryCode))
        {
            return;
        }

        foreach (var lines in QuotedLines(basket)
                     .Where(line => line.TaxGroupId is { } id && id != Guid.Empty && !typedRates.ContainsKey(line.Id))
                     .GroupBy(line => line.TaxGroupId!.Value)
                     .ToList())
        {
            var rate = await taxService.GetApplicableRateAsync(lines.Key, countryCode, regionCode, cancellationToken);
            foreach (var line in lines)
            {
                line.TaxRate = rate;
            }
        }
    }

    /// <summary>
    /// Works out the totals of a quote as the merchant quoted them. The shop's current tax settings are only used while
    /// they still give the quoted tax and total.
    /// </summary>
    /// <param name="quote">The quote.</param>
    /// <param name="pricesIncludeTax">Whether the quoted prices include tax.</param>
    /// <param name="isShippingTaxable">Whether the shop taxes delivery now.</param>
    /// <param name="shippingTaxRate">The rate for delivery now, or null when it follows the items.</param>
    /// <param name="currencyService">Tells the smallest amount of the currency of the quote.</param>
    /// <param name="calculate">Calculates the lines without a payment fee, from whether and at which rate delivery is taxed.</param>
    public static CalculateLineItemsResult Calculate(
        QuoteTerms quote,
        bool pricesIncludeTax,
        bool isShippingTaxable,
        decimal? shippingTaxRate,
        ICurrencyService currencyService,
        Func<bool, decimal?, CalculateLineItemsResult> calculate)
    {
        var result = calculate(isShippingTaxable, shippingTaxRate);
        if (result.Tax != quote.Tax || result.Total != quote.Total)
        {
            if (quote.HasShippingTaxRate)
            {
                shippingTaxRate = quote.ShippingTaxRate ?? 0m;
            }
            else
            {
                // What the lines do not explain was the tax on delivery
                var withoutShippingTax = calculate(false, 0m);
                var shippingTax = Math.Max(0m, quote.Tax - withoutShippingTax.Tax);
                var netShipping = quote.ShippingPricesIncludeTax ? quote.Shipping - shippingTax : quote.Shipping;
                shippingTaxRate = netShipping > 0m ? shippingTax / netShipping * 100m : 0m;
            }

            isShippingTaxable = shippingTaxRate > 0m;
            result = calculate(isShippingTaxable, shippingTaxRate);
        }

        // An exempt buyer pays no home tax, so a home rate that changed moves the amounts that included it
        var netDifference = IsExplainedByRounding(quote, pricesIncludeTax, result, currencyService)
            ? 0m
            : quote.Total - result.Total - (quote.ShippingPricesIncludeTax ? 0m : quote.Tax - result.Tax);
        var isInShipping = quote.ShippingPricesIncludeTax && !pricesIncludeTax;
        return result with
        {
            Tax = quote.Tax,
            Total = quote.Total,
            AdjustedSubTotal = result.AdjustedSubTotal + (isInShipping ? 0m : netDifference),
            Shipping = result.Shipping + (isInShipping ? netDifference : 0m),
            EffectiveShippingTaxRate = quote.HasShippingTaxRate
                ? quote.ShippingTaxRate
                : isShippingTaxable ? shippingTaxRate ?? result.EffectiveShippingTaxRate : null
        };
    }

    /// <summary>
    /// Puts in an invoice what its tax provider is told when the order is paid. When only the prices or only the delivery
    /// charge include tax, that are exactly the quoted amounts: worked out from tax rates they could be a cent off.
    /// </summary>
    public static void SetReportedAmounts(Invoice invoice, QuoteTerms quote, IEnumerable<LineItem> lines, decimal shipping)
    {
        var hasProvider = invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderAlias, out var alias) &&
                          !string.Equals(alias.UnwrapJsonElement()?.ToString(), "manual", StringComparison.OrdinalIgnoreCase);
        if (!hasProvider || GetShippingTax(quote, invoice.PricesIncludeTax, invoice.AdjustedSubTotal, shipping) is not { } shippingTax)
        {
            InvoiceService.SetInvoiceTaxLifecycleMetadata(invoice, quote.ShippingPricesIncludeTax);
            return;
        }

        var giftCards = lines.Where(line => line.LineItemType == LineItemType.GiftCard).Sum(line => line.Amount * line.Quantity);
        InvoiceService.SetInvoiceTaxLifecycleMetadata(
            invoice,
            quote.ShippingPricesIncludeTax,
            providerTotalTax: quote.Tax,
            providerShippingTax: shippingTax,
            providerNetShipping: quote.ShippingPricesIncludeTax ? shipping - shippingTax : shipping,
            providerCoveredTotal: quote.Total - giftCards);
    }

    /// <summary>
    /// The tax on delivery when only the prices or only the delivery charge include tax: the quoted amounts tell it exactly.
    /// Null when both or neither do, or when the amounts are not the quoted ones.
    /// </summary>
    private static decimal? GetShippingTax(QuoteTerms quote, bool pricesIncludeTax, decimal adjustedSubTotal, decimal shipping)
    {
        if (quote.ShippingPricesIncludeTax == pricesIncludeTax || quote.Tax <= 0m)
        {
            return null;
        }

        var tax = quote.ShippingPricesIncludeTax
            ? adjustedSubTotal + quote.Tax + shipping - quote.Total
            : quote.Total - adjustedSubTotal - shipping;
        return tax >= 0m && tax <= quote.Tax ? tax : null;
    }

    /// <summary>
    /// Whether the quoted amounts fit together as they are. A tax provider rounds the tax of every line and authority by
    /// itself, so a calculation from tax rates can be some cents off although nothing changed. The tax on delivery tells:
    /// it is the quoted one to the cent then.
    /// </summary>
    private static bool IsExplainedByRounding(
        QuoteTerms quote,
        bool pricesIncludeTax,
        CalculateLineItemsResult result,
        ICurrencyService currencyService)
    {
        if (!quote.HasShippingTaxRate ||
            GetShippingTax(quote, pricesIncludeTax, result.AdjustedSubTotal, result.Shipping) is not { } shippingTax)
        {
            return false;
        }

        var rate = (quote.ShippingTaxRate ?? 0m) / 100m;
        var expected = quote.ShippingPricesIncludeTax ? result.Shipping - (result.Shipping / (1m + rate)) : result.Shipping * rate;

        // The rate itself is kept with four decimals
        var smallestAmount = 1m / (decimal)Math.Pow(10, currencyService.GetDecimalPlaces(quote.CurrencyCode));
        return Math.Abs(shippingTax - expected) <= smallestAmount + (result.Shipping * 0.000001m);
    }

    /// <summary>Adds the fee of the payment method the buyer chose, which is not part of the quote.</summary>
    public static CalculateLineItemsResult WithPaymentFee(this CalculateLineItemsResult result, decimal fee, decimal feeTax) =>
        result with
        {
            PaymentFee = fee,
            Tax = result.Tax + feeTax,
            Total = result.Total + fee + feeTax
        };

    /// <summary>
    /// Makes the basket ready for its invoice, for the address the order goes to. A basket that was calculated for that
    /// address keeps its tax rates, because the buyer has seen what they cost. Any other rates are worked out again.
    /// </summary>
    /// <returns>Whether that address is taxed as quoted.</returns>
    public static async Task<bool> PrepareInvoiceAsync(
        Basket basket,
        QuoteTerms quote,
        Address address,
        ITaxService? taxService,
        ITaxProviderManager? taxProviderManager,
        CancellationToken cancellationToken)
    {
        var isTaxAsQuoted = quote.Payable?.IsTaxAsQuoted ?? false;
        if (!IsCalculatedFor(quote, address))
        {
            isTaxAsQuoted = await IsAsQuotedAsync(
                basket, quote, address.CountryCode, address.CountyState?.RegionCode, taxService, taxProviderManager, cancellationToken);
            await SetLineRatesAsync(
                basket, quote, isTaxAsQuoted, address.CountryCode, address.CountyState?.RegionCode, taxService, cancellationToken);
        }

        QuotedBasket.SetTerms(basket, quote);
        var data = basket.GetProtectedExtendedData();
        data[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = quote.ShippingPricesIncludeTax ? "true" : "false";
        basket.SetProtectedExtendedData(data);
        return isTaxAsQuoted;
    }

    /// <summary>Whether the amounts and tax rates of a quote are those for this address.</summary>
    public static bool IsCalculatedFor(QuoteTerms quote, Address address) =>
        quote.Payable is { } payable &&
        Same(payable.CountryCode, address.CountryCode) &&
        Same(payable.RegionCode, address.CountyState?.RegionCode);

    /// <summary>
    /// <see cref="Calculate"/> for an invoice, which holds the payment fee as a line.
    /// </summary>
    public static CalculateLineItemsResult CalculateInvoice(
        QuoteTerms quote,
        List<LineItem> lineItems,
        bool pricesIncludeTax,
        bool isShippingTaxable,
        decimal? shippingTaxRate,
        ICurrencyService currencyService,
        Func<List<LineItem>, bool, decimal?, CalculateLineItemsResult> calculate)
    {
        var fees = lineItems.Where(line => line.LineItemType == LineItemType.PaymentFee).ToList();
        var quoted = lineItems.Except(fees).ToList();
        decimal FeeTotal(LineItem fee) => currencyService.Round(fee.Amount * fee.Quantity, quote.CurrencyCode);
        return Calculate(quote, pricesIncludeTax, isShippingTaxable, shippingTaxRate, currencyService, (isTaxable, rate) => calculate(quoted, isTaxable, rate))
            .WithPaymentFee(
                fees.Sum(FeeTotal),
                fees.Where(fee => fee.IsTaxable).Sum(fee => currencyService.Round(FeeTotal(fee) * (fee.TaxRate / 100m), quote.CurrencyCode)));
    }

    /// <summary>
    /// Tells staff why the tax of an order differs from its quote, or null when it does not.
    /// </summary>
    public static string? DescribeChange(QuoteTerms quote, Invoice invoice, ICurrencyService currencyService)
    {
        if (invoice.Tax == quote.Tax)
        {
            return null;
        }

        var symbol = invoice.CurrencySymbol;
        var lines = (invoice.Orders ?? [])
            .SelectMany(order => order.LineItems ?? [])
            .Where(line => line.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .Where(line => line.TaxGroupId is null || line.TaxGroupId == Guid.Empty)
            .Select(line => line.Name)
            .Distinct()
            .ToList();
        var description =
            $"This order is delivered to {Destination(invoice.ShippingAddress.CountryCode, invoice.ShippingAddress.CountyState?.RegionCode)}, " +
            $"but its quote was made for {Destination(quote.CountryCode, quote.RegionCode)}. The tax was worked out again: " +
            $"{currencyService.FormatWithSymbol(invoice.Tax, symbol)} instead of the quoted {currencyService.FormatWithSymbol(quote.Tax, symbol)}. " +
            "Only the tax is different.";
        return lines.Count == 0
            ? description
            : $"{description} These items have no tax group, so they kept the tax rate of the quote: {string.Join(", ", lines)}.";
    }

    /// <summary>
    /// Tells staff that the store's tax provider works out another tax than the quote promised, or null when it does not.
    /// </summary>
    public static string? DescribeProviderDifference(
        QuoteTerms quote,
        string currencySymbol,
        TaxOrchestrationResult? answer,
        ICurrencyService currencyService)
    {
        if (answer is not { ProviderAlias: { } provider, ProviderResult: { Success: true } result })
        {
            return null;
        }

        var tax = currencyService.Round(result.TotalTax, quote.CurrencyCode);
        return Math.Abs(tax - quote.Tax) <= MaxTaxRounding
            ? null
            : $"The customer was charged the quoted tax of {currencyService.FormatWithSymbol(quote.Tax, currencySymbol)}. " +
              $"The tax provider ({provider}) works out {currencyService.FormatWithSymbol(tax, currencySymbol)} for this order now, " +
              "so check the tax in its report.";
    }

    /// <summary>Puts the amounts of the lines in the currency of the quote, to calculate in it.</summary>
    public static void ToQuoteCurrency(Basket basket, QuoteTerms quote)
    {
        foreach (var line in basket.LineItems)
        {
            if (QuotedBasket.IsQuoteDiscount(line))
            {
                line.Amount = -quote.Discount;
            }
            else if (QuotedBasket.IsQuotedLine(line) && line.PresentmentUnitPriceOverride is { } unitPrice)
            {
                line.Amount = unitPrice;
            }
        }
    }

    /// <summary>
    /// Puts the calculated basket back in store currency, and remembers what the buyer pays in the currency of the quote.
    /// </summary>
    public static void ToStoreCurrency(
        Basket basket,
        QuoteTerms quote,
        bool isTaxAsQuoted,
        string? countryCode,
        string? regionCode,
        decimal? shippingTaxRate,
        ICurrencyService currencyService,
        string storeCurrencyCode)
    {
        quote = quote with
        {
            Payable = new QuoteAmounts
            {
                SubTotal = basket.SubTotal,
                Discount = basket.Discount,
                AdjustedSubTotal = basket.AdjustedSubTotal,
                Shipping = basket.Shipping,
                Tax = basket.Tax,
                PaymentFee = basket.PaymentFee ?? 0m,
                PaymentFeeTax = basket.PaymentFeeTax,
                Total = basket.Total,
                ShippingTaxRate = shippingTaxRate,
                IsTaxAsQuoted = isTaxAsQuoted,
                CountryCode = countryCode,
                RegionCode = regionCode
            }
        };
        QuotedBasket.SetTerms(basket, quote);
        QuotedBasket.LinesToStoreCurrency(basket, quote, currencyService, storeCurrencyCode);
        if (Same(quote.CurrencyCode, storeCurrencyCode))
        {
            return;
        }

        decimal ToStore(decimal amount) => currencyService.Round(amount * quote.ToStoreRate, storeCurrencyCode);
        basket.SubTotal = ToStore(basket.SubTotal);
        basket.Discount = ToStore(basket.Discount);
        basket.AdjustedSubTotal = ToStore(basket.AdjustedSubTotal);
        basket.Shipping = ToStore(basket.Shipping);
        basket.TaxableShipping = basket.TaxableShipping is { } taxable ? ToStore(taxable) : null;
        basket.Tax = ToStore(basket.Tax);
        basket.PaymentFee = basket.PaymentFee is { } fee ? ToStore(fee) : null;
        basket.PaymentFeeTax = ToStore(basket.PaymentFeeTax);
        basket.Total = ToStore(basket.Total);
    }

    /// <summary>
    /// The quote as checkout shows it: a copy of the basket in the currency of the quote, so nothing is converted and
    /// what the buyer sees is what they pay. Null for any other basket, or when another currency is shown.
    /// </summary>
    public static (Basket Basket, StorefrontDisplayContext Context)? ForDisplay(Basket basket, StorefrontDisplayContext context)
    {
        if (QuotedBasket.GetTerms(basket) is not { Payable: { } payable } quote || !Same(quote.CurrencyCode, context.CurrencyCode))
        {
            return null;
        }

        var shown = QuotedBasket.CopyWithoutTerms(basket);
        shown.SubTotal = payable.SubTotal;
        shown.Discount = payable.Discount;
        shown.AdjustedSubTotal = payable.AdjustedSubTotal;
        shown.Shipping = payable.Shipping;
        shown.Tax = payable.Tax;
        shown.PaymentFee = payable.PaymentFee;
        shown.PaymentFeeTax = payable.PaymentFeeTax;
        shown.Total = payable.Total;
        shown.EffectiveShippingTaxRate = payable.ShippingTaxRate;
        shown.LineItems = basket.LineItems.Select(line => CopyLine(line, quote)).ToList();
        return (shown, WithShippingTax(context, quote, payable) with { ExchangeRate = 1m, StoreCurrencyCode = quote.CurrencyCode });
    }

    /// <summary>
    /// The tax the buyer pays because the order goes elsewhere, or null while a quote has its quoted tax.
    /// </summary>
    public static decimal? GetChangedTax(Basket? basket) =>
        QuotedBasket.GetTerms(basket) is { Payable: { IsTaxAsQuoted: false } payable } quote && payable.Tax - payable.PaymentFeeTax != quote.Tax
            ? payable.Tax
            : null;

    /// <summary>
    /// Whether an unpaid invoice has the tax that the quote costs now, without the tax on a payment fee. It has not when
    /// it was made for another destination.
    /// </summary>
    public static bool HasTaxOf(Basket basket, Invoice invoice)
    {
        if (QuotedBasket.GetTerms(basket)?.Payable is not { } payable)
        {
            return true;
        }

        var feeTax = (invoice.Orders ?? [])
            .SelectMany(order => order.LineItems ?? [])
            .Where(line => line is { LineItemType: LineItemType.PaymentFee, IsTaxable: true })
            .Sum(line => line.Amount * line.Quantity * line.TaxRate / 100m);
        return Math.Abs(invoice.Tax - feeTax - (payable.Tax - payable.PaymentFeeTax)) <= MaxTaxRounding;
    }

    /// <summary>
    /// Enriches the display context with basket-specific shipping tax context (quote terms, tax-exemption status,
    /// gross shipping override, and proportional home/destination shipping tax rates) so displayed shipping options
    /// match checkout totals before an option is selected.
    /// </summary>
    public static StorefrontDisplayContext ForQuote(this StorefrontDisplayContext context, Basket? basket)
    {
        if (context == null || basket == null)
        {
            return context!;
        }

        if (QuotedBasket.GetTerms(basket) is { Payable: { } payable } quote)
        {
            return WithShippingTax(context, quote, payable) with
            {
                IsTaxExempt = BasketTaxExemption.IsExempt(basket)
            };
        }

        var protectedData = basket.GetProtectedExtendedData();
        var effectiveShippingPricesIncludeTax = context.ShippingPricesIncludeTax;
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var rawOverride) &&
            bool.TryParse(rawOverride, out var parsedOverride))
        {
            effectiveShippingPricesIncludeTax = parsedOverride;
        }

        var isTaxExempt = BasketTaxExemption.IsExempt(basket);
        var replacesHomeTax = effectiveShippingPricesIncludeTax &&
                              !isTaxExempt &&
                              Tax.Services.CrossBorderTax.ReplacesHomeTax(context.CrossBorderHomeTaxCountryCode, context.TaxCountryCode);

        var savedHomeRate = effectiveShippingPricesIncludeTax
            ? Accounting.Helpers.HomeShippingTaxRateHelper.ReadProtectedHomeShippingTaxRate(protectedData)
            : null;

        decimal? proportionalHomeRate = null;
        decimal? proportionalDestRate = null;
        var needsProportional =
            (!isTaxExempt && context.IsShippingTaxable && context.ShippingTaxMode != Tax.Providers.Models.ShippingTaxMode.NotTaxed && !context.ShippingTaxRate.HasValue && !basket.EffectiveShippingTaxRate.HasValue) ||
            (replacesHomeTax && !context.CrossBorderHomeShippingTaxRate.HasValue && !savedHomeRate.HasValue) ||
            (isTaxExempt && effectiveShippingPricesIncludeTax && !context.HomeShippingTaxRate.HasValue && !savedHomeRate.HasValue);

        if (needsProportional && basket.LineItems.Count > 0)
        {
            (proportionalHomeRate, proportionalDestRate) = Accounting.Helpers.HomeShippingTaxRateHelper.ResolveProportionalShippingRates(
                basket.LineItems,
                basket.PricesIncludeTax);
        }

        var effectiveDestRate = isTaxExempt
            ? 0m
            : context.ShippingTaxRate ?? basket.EffectiveShippingTaxRate ?? proportionalDestRate;
        var effectiveCrossBorderHomeRate = replacesHomeTax
            ? context.CrossBorderHomeShippingTaxRate ?? savedHomeRate ?? proportionalHomeRate
            : context.CrossBorderHomeShippingTaxRate;
        // The total was calculated with the saved rate
        var effectiveHomeRate = effectiveShippingPricesIncludeTax
            ? savedHomeRate ?? context.HomeShippingTaxRate ?? effectiveCrossBorderHomeRate ?? proportionalHomeRate
            : context.HomeShippingTaxRate;

        return context with
        {
            ShippingPricesIncludeTax = effectiveShippingPricesIncludeTax,
            IsTaxExempt = isTaxExempt,
            ShippingTaxRate = effectiveDestRate,
            CrossBorderHomeShippingTaxRate = effectiveCrossBorderHomeRate,
            HomeShippingTaxRate = effectiveHomeRate
        };
    }

    private static StorefrontDisplayContext WithShippingTax(StorefrontDisplayContext context, QuoteTerms quote, QuoteAmounts payable) =>
        context with
        {
            ShippingPricesIncludeTax = quote.ShippingPricesIncludeTax,
            IsShippingTaxable = payable.ShippingTaxRate is > 0m,
            ShippingTaxRate = payable.ShippingTaxRate ?? 0m
        };

    private static LineItem CopyLine(LineItem line, QuoteTerms quote)
    {
        var amount = QuotedBasket.IsQuoteDiscount(line)
            ? -quote.Discount
            : line.PresentmentUnitPriceOverride ?? line.Amount;
        var copy = LineItemFactory.CreateCustomLineItem(
            Guid.Empty, line.Name ?? string.Empty, line.Sku ?? string.Empty, amount, line.Cost, line.Quantity, line.IsTaxable, line.TaxRate);
        copy.Id = line.Id;
        copy.LineItemType = line.LineItemType;
        copy.TaxGroupId = line.TaxGroupId;
        copy.CopyPricesIncludeTaxFrom(line);
        copy.CopyReplacedHomeTaxRateFrom(line);
        return copy;
    }

    /// <summary>Whether a service such as Avalara works out the tax, so the rates of the shop do not tell it.</summary>
    private static async Task<bool> HasExternalProviderAsync(ITaxProviderManager taxProviderManager, CancellationToken cancellationToken) =>
        await taxProviderManager.GetActiveProviderAsync(cancellationToken) is { } active &&
        !string.Equals(active.Metadata.Alias, "manual", StringComparison.OrdinalIgnoreCase);

    private static bool IsExempt(Basket basket) =>
        basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var value) &&
        bool.TryParse(value, out var isExempt) &&
        isExempt;

    private static List<LineItem> QuotedLines(Basket basket) =>
        basket.LineItems.Where(line => line.LineItemType is not (LineItemType.Discount or LineItemType.PaymentFee)).ToList();

    private static IEnumerable<Guid> TaxGroups(Basket basket) =>
        QuotedLines(basket)
            .Where(line => line.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .Select(line => line.TaxGroupId ?? Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

    private static string Destination(string? countryCode, string? regionCode) =>
        string.IsNullOrWhiteSpace(regionCode) ? $"{countryCode}" : $"{countryCode} ({regionCode})";

    private static bool Same(string? left, string? right) =>
        string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
}
