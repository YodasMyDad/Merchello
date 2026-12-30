using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <inheritdoc />
/// <remarks>
/// Delivery is priced for the renewal order, which holds only the subscribed product: a flat rate is worked out for that
/// product alone, with its renewal price. A carrier's rate can only be asked for a whole parcel, so a product that
/// travels with others gets its share of the first order's rate by weight.
/// </remarks>
public class SubscriptionRenewalQuoteService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICurrencyService? currencyService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxService? taxService = null,
    ITaxProviderManager? taxProviderManager = null,
    ITaxCalculationService? taxCalculationService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IExchangeRateCache? exchangeRateCache = null,
    IPaymentProviderManager? paymentProviderManager = null) : ISubscriptionRenewalQuoteService
{
    public async Task<IReadOnlyCollection<string>> GetSubscriptionProvidersAsync(CancellationToken ct = default) =>
        paymentProviderManager == null
            ? []
            : (await paymentProviderManager.GetEnabledProvidersAsync(ct))
                .Where(p => p.Provider is ISubscriptionPaymentProvider { SubscriptionCapabilities.SupportsSubscriptions: true })
                .Select(p => p.Metadata.Alias)
                .ToList();

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<SubscriptionRenewalQuote>>> QuoteBasketAsync(
        Basket basket,
        CheckoutSession? session,
        IReadOnlyCollection<OrderGroup> groups,
        CancellationToken ct = default)
    {
        var quotes = new Dictionary<Guid, IReadOnlyList<SubscriptionRenewalQuote>>();
        var lines = basket.LineItems.Where(li => li.ProductId.HasValue && li.IsSubscriptionLine()).ToList();
        if (lines.Count == 0)
        {
            return quotes;
        }

        var settings = await GetSettingsAsync(ct);
        var currency = string.IsNullOrWhiteSpace(basket.Currency) ? settings.StoreCurrencyCode : basket.Currency;
        decimal? pricingExchangeRate = null;
        if (!IsSameCurrency(currency, settings.StoreCurrencyCode))
        {
            pricingExchangeRate = exchangeRateCache == null
                ? null
                : (await exchangeRateCache.GetRateQuoteAsync(currency, settings.StoreCurrencyCode, ct))?.Rate;
            if (pricingExchangeRate is not > 0m)
            {
                return quotes; // Checkout cannot create an invoice without a rate either
            }
        }

        var address = !string.IsNullOrWhiteSpace(session?.ShippingAddress.CountryCode)
            ? session.ShippingAddress
            : basket.ShippingAddress;
        var context = new RenewalContext(
            settings,
            currency,
            settings.StoreCurrencyCode,
            pricingExchangeRate,
            basket.GetPricesIncludeTax(settings.PricesIncludeTax),
            InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, settings),
            BasketTaxExemption.IsExempt(basket),
            basket.EffectiveShippingTaxRate,
            address);
        var catalog = await LoadCatalogAsync(
            basket.LineItems,
            groups.SelectMany(g => g.AvailableShippingOptions).Select(o => o.ShippingOptionId),
            ct);

        foreach (var line in lines)
        {
            var baseUnitAmount = GetBaseUnitAmount(line, context);
            var lineGroups = groups
                .Select(group => (Group: group, Line: group.LineItems.FirstOrDefault(li => li.LineItemId == line.Id)))
                .Where(x => x.Line is { Quantity: > 0 })
                .ToList();
            if (lineGroups.Count == 0)
            {
                quotes[line.Id] = [await QuoteAsync(line, line.Quantity, baseUnitAmount, delivery: null, catalog, context, ct)];
                continue;
            }

            var lineQuotes = new List<SubscriptionRenewalQuote>(lineGroups.Count);
            foreach (var (group, groupLine) in lineGroups)
            {
                var delivery = GetDelivery(group, line, basket, session, catalog, context);
                lineQuotes.Add(await QuoteAsync(line, groupLine!.Quantity, baseUnitAmount, delivery, catalog, context, ct));
            }

            quotes[line.Id] = lineQuotes;
        }

        return quotes;
    }

    public async Task RecordOnInvoiceAsync(Invoice invoice, CancellationToken ct = default)
    {
        var lines = GetSubscriptionLines(invoice);
        if (lines.Count == 0)
        {
            return;
        }

        var context = await CreateContextAsync(invoice, ct);
        var catalog = await LoadCatalogAsync(invoice, ct);
        foreach (var (order, line) in lines)
        {
            var quote = await QuoteAsync(
                line,
                line.Quantity,
                GetInvoicedBaseUnitAmount(line),
                GetDelivery(order, line, catalog),
                catalog,
                context,
                ct);
            line.SetRenewalShipping(quote.Shipping);
        }
    }

    public async Task<SubscriptionRenewalQuote> QuoteLineAsync(
        Invoice invoice,
        Order order,
        LineItem line,
        CancellationToken ct = default)
    {
        var context = await CreateContextAsync(invoice, ct);
        var accepted = line.GetRenewalShipping();
        var isEdited = accepted is { Mode: RenewalShippingMode.Charged } &&
                       (accepted.Quantity != line.Quantity ||
                        !IsSameText(accepted.CountryCode, invoice.ShippingAddress?.CountryCode) ||
                        !IsSameText(accepted.RegionCode, invoice.ShippingAddress?.CountyState?.RegionCode));

        var catalog = isEdited ? await LoadCatalogAsync(invoice, ct) : Catalog.Empty;
        var quote = await QuoteAsync(
            line,
            line.Quantity,
            GetInvoicedBaseUnitAmount(line),
            isEdited ? GetDelivery(order, line, catalog) : null,
            catalog,
            context,
            ct);
        return isEdited ? quote : quote with { Shipping = accepted, IsShippingKnown = true };
    }

    public async Task<SubscriptionRenewalShipping?> RequoteShippingAsync(
        RequoteRenewalShippingParameters parameters,
        CancellationToken ct = default)
    {
        var current = parameters.Current;
        var subscription = parameters.Subscription;
        var destination = parameters.NewAddress;
        var countryCode = destination.CountryCode?.Trim().ToUpperInvariant();
        var regionCode = destination.CountyState?.RegionCode;
        var productTaxRate = parameters.NewProductTaxRate ?? current.ProductTaxRate;
        var unitAmount = parameters.NewUnitAmount ?? subscription.Amount;
        var moved = current with
        {
            Quantity = parameters.NewQuantity,
            CountryCode = countryCode,
            RegionCode = regionCode,
            ProductTaxRate = productTaxRate
        };
        if (current.Mode != RenewalShippingMode.Charged || string.IsNullOrWhiteSpace(countryCode))
        {
            return moved;
        }

        var settings = await GetSettingsAsync(ct);
        var isStoreCurrency = IsSameCurrency(subscription.CurrencyCode, settings.StoreCurrencyCode);
        var pricingExchangeRate = isStoreCurrency || exchangeRateCache == null
            ? null
            : await exchangeRateCache.GetRateAsync(subscription.CurrencyCode, settings.StoreCurrencyCode, ct);
        var context = new RenewalContext(
            settings,
            subscription.CurrencyCode,
            settings.StoreCurrencyCode,
            pricingExchangeRate,
            PricesIncludeTax: true,
            current.RawCostIncludesTax,
            current.IsTaxExempt,
            EffectiveShippingTaxRate: null,
            destination);

        var isSameRegion = IsSameText(current.CountryCode, countryCode) && IsSameText(current.RegionCode, regionCode);
        var rawCost = current.RawCost;
        if (parameters.NewOption != null)
        {
            var weightKg = GetUnitWeightKg(subscription.Product);
            if (!isStoreCurrency && pricingExchangeRate is not > 0m)
            {
                throw new InvalidOperationException(
                    $"No exchange rate from {subscription.CurrencyCode} to {settings.StoreCurrencyCode}.");
            }

            // Compare at today's rates, so that a new price list never changes the amount by itself
            var oldCost = parameters.CurrentOption != null && !string.IsNullOrWhiteSpace(parameters.CurrentAddress?.CountryCode)
                ? GetFlatRateCost(
                    parameters.CurrentOption,
                    parameters.CurrentAddress,
                    weightKg,
                    subscription.Quantity,
                    subscription.Amount,
                    current.ProductTaxRate,
                    context)
                : null;
            var movedCost = parameters.CurrentOption != null
                ? GetFlatRateCost(
                    parameters.CurrentOption, destination, weightKg, parameters.NewQuantity, unitAmount, productTaxRate, context)
                : null;

            // The option they were sold with decides whether the change costs anything, also when it is no longer offered.
            // When it is gone, only another region or quantity is a reason for another price.
            var isUnchanged = oldCost.HasValue
                ? movedCost == oldCost
                : isSameRegion && parameters.NewQuantity == subscription.Quantity;
            if (!isUnchanged)
            {
                var newCost = GetFlatRateCost(
                    parameters.NewOption, destination, weightKg, parameters.NewQuantity, unitAmount, productTaxRate, context);
                if (!newCost.HasValue)
                {
                    return null;
                }

                if (newCost != oldCost)
                {
                    rawCost = ToPresentment(newCost.Value, context);
                }
            }
        }

        // The same cost for the same country and region is the same amount, whatever happened to the tax rates meanwhile
        if (rawCost == current.RawCost &&
            productTaxRate == current.ProductTaxRate &&
            isSameRegion)
        {
            return moved;
        }

        var taxed = await ApplyTaxAsync(
            rawCost,
            new TaxedProduct(
                currencyRound(unitAmount * parameters.NewQuantity),
                productTaxRate > 0m,
                productTaxRate,
                HomeTaxRate: null,
                PricesIncludeTax: true),
            current.TaxRate,
            context,
            ct);
        return moved with { RawCost = rawCost, Amount = taxed.Amount, TaxRate = taxed.TaxRate };

        decimal currencyRound(decimal amount) => Round(amount, subscription.CurrencyCode);
    }

    private async Task<SubscriptionRenewalQuote> QuoteAsync(
        LineItem line,
        int quantity,
        decimal baseUnitAmount,
        Delivery? delivery,
        Catalog catalog,
        RenewalContext context,
        CancellationToken ct)
    {
        quantity = Math.Max(1, quantity);
        var product = catalog.GetProduct(line);
        var price = await GetUnitPriceAsync(line, baseUnitAmount, context, ct);
        var quote = new SubscriptionRenewalQuote
        {
            CurrencyCode = context.CurrencyCode,
            UnitAmount = price.UnitAmount,
            Quantity = quantity,
            TaxIncluded = price.TaxIncluded,
            PricesIncludeTax = price.PricesIncludeTax,
            ProductTaxRate = price.TaxRate
        };
        if (IsDigital(line) || product?.ProductRoot?.IsDigitalProduct == true)
        {
            return quote;
        }

        var plan = catalog.GetPlan(line);
        var stripePriceId = GetPlanId(line, Constants.ExtendedDataKeys.SubscriptionStripePriceId) ?? plan?.StripePriceId;
        var payPalPlanId = GetPlanId(line, Constants.ExtendedDataKeys.SubscriptionPayPalPlanId) ?? plan?.PayPalPlanId;
        var root = product?.ProductRoot;
        var terms = new SubscriptionRenewalShipping
        {
            Mode = root?.GetRenewalShippingMode(
                       plan?.FreeRenewalShipping == true, stripePriceId, payPalPlanId, await GetSubscriptionProvidersAsync(ct))
                   ?? (plan?.FreeRenewalShipping == true ? RenewalShippingMode.Free : RenewalShippingMode.Charged),
            ProductTaxRate = price.TaxRate,
            IsTaxExempt = context.IsTaxExempt,
            RawCostIncludesTax = context.ShippingPricesIncludeTax,
            Quantity = quantity,
            CountryCode = context.Address?.CountryCode?.Trim().ToUpperInvariant(),
            RegionCode = context.Address?.CountyState?.RegionCode
        };
        if (terms.Mode != RenewalShippingMode.Charged)
        {
            return quote with { Shipping = terms };
        }

        quote = quote with { PlanPriceProviders = root.GetProvidersWithOwnPrice(stripePriceId, payPalPlanId) };
        if (delivery == null)
        {
            return quote with { Shipping = terms, IsShippingKnown = false };
        }

        var flatRateCost = delivery.FlatRate != null && !string.IsNullOrWhiteSpace(context.Address?.CountryCode)
            ? GetFlatRateCost(
                delivery.FlatRate, context.Address, GetUnitWeightKg(product), quantity, price.UnitAmount, price.TaxRate, context, price.TaxIncluded)
            : null;
        var rawCost = flatRateCost.HasValue
            ? ToPresentment(flatRateCost.Value, context)
            : Round(delivery.OrderCost * delivery.Share, context.CurrencyCode);
        var taxed = await ApplyTaxAsync(
            rawCost,
            new TaxedProduct(
                Round(baseUnitAmount * quantity, context.CurrencyCode),
                line.IsTaxable,
                price.TaxRate,
                price.HomeTaxRate,
                price.PricesIncludeTax),
            context.EffectiveShippingTaxRate,
            context,
            ct);
        return quote with
        {
            Shipping = terms with { RawCost = rawCost, Amount = taxed.Amount, TaxRate = taxed.TaxRate }
        };
    }

    /// <summary>
    /// What the provider charges per unit: the price with the tax of the destination, and without tax for exempt buyers.
    /// </summary>
    private async Task<UnitPrice> GetUnitPriceAsync(
        LineItem line,
        decimal baseUnitAmount,
        RenewalContext context,
        CancellationToken ct)
    {
        var taxRate = line.TaxRate;
        if (line.IsTaxable &&
            !context.IsTaxExempt &&
            line.Amount == 0m &&
            taxRate <= 0m &&
            line.TaxGroupId.HasValue &&
            taxService != null &&
            !string.IsNullOrWhiteSpace(context.Address?.CountryCode))
        {
            // External tax providers (Stripe Tax, Avalara, TaxJar) return 0% tax on $0 upfront trial lines;
            // fall back to catalog destination tax rate so future recurring charges collect accurate tax.
            taxRate = await taxService.GetApplicableRateAsync(
                line.TaxGroupId.Value,
                context.Address.CountryCode,
                context.Address.CountyState?.RegionCode,
                ct);
        }

        taxRate = Math.Max(0m, taxRate);
        var pricesIncludeTax = line.GetPricesIncludeTax(context.PricesIncludeTax);
        var price = new UnitPrice(
            baseUnitAmount,
            TaxIncluded: false,
            line.IsTaxable && !context.IsTaxExempt ? taxRate : 0m,
            HomeTaxRate: null,
            pricesIncludeTax);
        if (!line.IsTaxable || baseUnitAmount <= 0m)
        {
            return price;
        }

        if (!pricesIncludeTax)
        {
            // Net price: add the destination tax so that renewals collect it
            return !context.IsTaxExempt && taxRate > 0m
                ? price with { UnitAmount = Round(baseUnitAmount * (1m + (taxRate / 100m)), context.CurrencyCode), TaxIncluded = true }
                : price;
        }

        var stripsHomeTax = context.IsTaxExempt || context.Settings.ReplacesHomeTax(context.Address?.CountryCode);
        if (!stripsHomeTax)
        {
            return price with { TaxIncluded = taxRate > 0m };
        }

        var homeTaxRate = line.TaxGroupId is { } taxGroupId && taxGroupId != Guid.Empty && taxService != null
            ? await taxService.GetApplicableRateAsync(taxGroupId, GetHomeCountry(context.Settings), null, ct)
            : taxRate;
        price = price with { HomeTaxRate = homeTaxRate };
        if (context.IsTaxExempt)
        {
            // The embedded tax is the HOME country's, not the destination's
            return homeTaxRate > 0m
                ? price with { UnitAmount = Round(baseUnitAmount / (1m + (homeTaxRate / 100m)), context.CurrencyCode) }
                : price;
        }

        // Cross-border VAT: take the home tax out and put the destination's in
        var net = homeTaxRate > 0m ? baseUnitAmount / (1m + (homeTaxRate / 100m)) : baseUnitAmount;
        return price with
        {
            UnitAmount = Round(net * (1m + (taxRate / 100m)), context.CurrencyCode),
            TaxIncluded = taxRate > 0m
        };
    }

    /// <summary>
    /// Applies the store's tax rules for delivery, as checkout does for the whole order.
    /// </summary>
    private async Task<(decimal Amount, decimal TaxRate)> ApplyTaxAsync(
        decimal rawCost,
        TaxedProduct product,
        decimal? providerTaxRate,
        RenewalContext context,
        CancellationToken ct)
    {
        if (rawCost <= 0m || taxCalculationService == null || taxProviderManager == null)
        {
            return (Math.Max(0m, rawCost), 0m);
        }

        var configuration = await taxProviderManager.GetShippingTaxConfigurationAsync(
            context.Address?.CountryCode ?? string.Empty,
            context.Address?.CountyState?.RegionCode,
            ct) ?? ShippingTaxConfigurationResult.NotTaxed();
        var isTaxable = !context.IsTaxExempt && configuration.Mode != ShippingTaxMode.NotTaxed;
        var fixedTaxRate = configuration.Mode switch
        {
            ShippingTaxMode.FixedRate => Math.Max(0m, configuration.Rate ?? 0m),
            ShippingTaxMode.ProviderCalculated => providerTaxRate,
            _ => null
        };

        decimal? homeTaxRate = null;
        if (context.ShippingPricesIncludeTax && (context.IsTaxExempt || context.Settings.ReplacesHomeTax(context.Address?.CountryCode)))
        {
            homeTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(
                await taxProviderManager.GetShippingTaxConfigurationAsync(GetHomeCountry(context.Settings), null, ct));
        }

        var result = taxCalculationService.CalculateOrderTax(
            new OrderTaxInput
            {
                TaxableItems =
                [
                    new TaxableItemWithDiscounts
                    {
                        ItemTotal = product.Total,
                        IsTaxable = product.IsTaxable,
                        TaxRate = product.TaxRate,
                        HomeTaxRate = product.HomeTaxRate,
                        PricesIncludeTax = product.PricesIncludeTax
                    }
                ],
                TotalTaxableAmount = product.Total,
                PricesIncludeTax = product.PricesIncludeTax,
                ShippingAmount = rawCost,
                ShippingPricesIncludeTax = context.ShippingPricesIncludeTax,
                IsShippingTaxable = isTaxable,
                ShippingTaxRate = fixedTaxRate,
                EnableCrossBorderDynamicVat = context.Settings.ReplacesHomeTax(context.Address?.CountryCode),
                HomeTaxRate = homeTaxRate,
                IsTaxExempt = context.IsTaxExempt
            },
            context.CurrencyCode);

        var amount = context.ShippingPricesIncludeTax
            ? rawCost + result.GrossShippingAdjustment
            : rawCost + result.ShippingTax;
        var taxRate = isTaxable ? fixedTaxRate ?? (product.IsTaxable ? product.TaxRate : 0m) : 0m;
        return (Math.Max(0m, Round(amount, context.CurrencyCode)), taxRate);
    }

    /// <summary>
    /// The flat rate for the renewal order in store currency, or null when the option does not deliver there.
    /// </summary>
    private decimal? GetFlatRateCost(
        ShippingOption option,
        Address address,
        decimal unitWeightKg,
        int quantity,
        decimal unitAmount,
        decimal productTaxRate,
        RenewalContext context,
        bool taxIncluded = true)
    {
        if (shippingCostResolver == null || string.IsNullOrWhiteSpace(address.CountryCode))
        {
            return null;
        }

        var total = Math.Max(0m, unitAmount * quantity);
        var net = taxIncluded && productTaxRate > 0m ? total / (1m + (productTaxRate / 100m)) : total;
        var cost = shippingCostResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = address.CountryCode,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            WeightKg = unitWeightKg > 0m ? unitWeightKg * quantity : null,
            OrderSubTotal = ToStore(net, context),
            OrderTax = ToStore(total - net, context),
            ItemQuantity = quantity,
            CurrencyCode = context.StoreCurrencyCode
        });
        return cost.HasValue ? ApplyWarehouseMarkup(option, Math.Max(0m, cost.Value), context.StoreCurrencyCode) : null;
    }

    private decimal? ApplyWarehouseMarkup(ShippingOption option, decimal cost, string storeCurrencyCode)
    {
        var configuration = option.Warehouse?.ProviderConfigs
            .FirstOrDefault(c => string.Equals(c.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase));
        if (configuration == null)
        {
            return cost;
        }

        var serviceCode = $"flat-{option.Id}";
        if (!configuration.IsEnabled || configuration.IsServiceExcluded(serviceCode))
        {
            return null;
        }

        var markup = configuration.GetMarkupForService(serviceCode);
        return markup == 0m ? cost : Round(Math.Max(0m, cost * (1m + (markup / 100m))), storeCurrencyCode);
    }

    private static Delivery GetDelivery(Order order, LineItem line, Catalog catalog)
    {
        var goods = (order.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigital(li))
            .Select(li => (li.Id, WeightKg: GetWeightKg(li, li.Quantity, catalog), li.Quantity))
            .ToList();
        var orderCost = Math.Max(0m, InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(order) - (order.DeliveryDateSurcharge ?? 0m));
        return new Delivery(catalog.GetFlatRate(order.ShippingOptionId), orderCost, GetShare(goods, line.Id));
    }

    private Delivery? GetDelivery(
        OrderGroup group,
        LineItem line,
        Basket basket,
        CheckoutSession? session,
        Catalog catalog,
        RenewalContext context)
    {
        var selectionKey = session?.SelectedShippingOptions.GetValueOrDefault(group.GroupId) ?? group.SelectedShippingOptionId;
        var option = group.AvailableShippingOptions
            .FirstOrDefault(o => string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));
        if (option == null)
        {
            return null;
        }

        // A quoted carrier rate is honored while it is valid and lower, as when the order is created
        var cost = Math.Max(0m, option.Cost);
        if (session != null &&
            SelectionKeyExtensions.IsDynamicProvider(selectionKey) &&
            session.QuotedShippingCosts.TryGetValue(group.GroupId, out var quoted) &&
            quoted.IsValidFor(selectionKey, QuotedShippingCost.ComputeBasketFingerprint(basket, session.ShippingAddress)))
        {
            cost = Math.Min(cost, Math.Max(0m, quoted.Cost));
        }

        var basketLines = basket.LineItems.ToDictionary(li => li.Id);
        var goods = group.LineItems
            .Where(li => basketLines.TryGetValue(li.LineItemId, out var basketLine) && !IsDigital(basketLine))
            .Select(li => (Id: li.LineItemId, WeightKg: GetWeightKg(basketLines[li.LineItemId], li.Quantity, catalog), li.Quantity))
            .ToList();
        return new Delivery(
            catalog.GetFlatRate(option.ShippingOptionId),
            ToPresentment(cost, context),
            GetShare(goods, line.Id));
    }

    /// <summary>
    /// The part of the parcel that is this line: by weight, or by quantity when not every product has a weight.
    /// </summary>
    private static decimal GetShare(IReadOnlyCollection<(Guid Id, decimal WeightKg, int Quantity)> goods, Guid lineId)
    {
        if (goods.Count <= 1)
        {
            return 1m;
        }

        var own = goods.FirstOrDefault(g => g.Id == lineId);
        if (goods.All(g => g.WeightKg > 0m))
        {
            return own.WeightKg / goods.Sum(g => g.WeightKg);
        }

        var totalQuantity = goods.Sum(g => Math.Max(0, g.Quantity));
        return totalQuantity > 0 ? (decimal)own.Quantity / totalQuantity : 1m;
    }

    private Task<Catalog> LoadCatalogAsync(Invoice invoice, CancellationToken ct) =>
        LoadCatalogAsync(
            (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []).ToList(),
            (invoice.Orders ?? []).Select(o => o.ShippingOptionId),
            ct);

    private async Task<Catalog> LoadCatalogAsync(
        IReadOnlyCollection<LineItem> lines,
        IEnumerable<Guid> shippingOptionIds,
        CancellationToken ct)
    {
        var optionIds = shippingOptionIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var productIds = lines.Where(li => li.ProductId.HasValue).Select(li => li.ProductId!.Value).Distinct().ToList();
        var planIds = lines.Select(li => li.GetSellingPlanId()).OfType<Guid>().Distinct().ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var catalog = await scope.ExecuteWithContextAsync(async db =>
        {
            var products = await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .Where(p => productIds.Contains(p.Id))
                .ToListAsync(ct);
            var plans = planIds.Count == 0
                ? []
                : await db.SellingPlans.AsNoTracking().Where(p => planIds.Contains(p.Id)).ToListAsync(ct);
            var options = await db.ShippingOptions
                .AsNoTracking()
                .Include(o => o.Warehouse)
                .Where(o => optionIds.Contains(o.Id) && (o.ProviderKey == null || o.ProviderKey == "" || o.ProviderKey == "flat-rate"))
                .ToListAsync(ct);
            return new Catalog(
                products.ToDictionary(p => p.Id),
                plans.ToDictionary(p => p.Id),
                options.ToDictionary(o => o.Id));
        });
        scope.Complete();
        return catalog;
    }

    private async Task<RenewalContext> CreateContextAsync(Invoice invoice, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(ct);
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? settings.StoreCurrencyCode : invoice.StoreCurrencyCode;
        decimal? effectiveShippingTaxRate =
            invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var raw) &&
            decimal.TryParse(
                Convert.ToString(raw.UnwrapJsonElement(), System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out var rate)
                ? rate
                : null;
        return new RenewalContext(
            settings,
            invoice.CurrencyCode,
            storeCurrency,
            IsSameCurrency(invoice.CurrencyCode, storeCurrency) ? null : invoice.PricingExchangeRate,
            invoice.PricesIncludeTax,
            InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(invoice.ExtendedData, settings.ShippingPricesIncludeTax),
            InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice),
            effectiveShippingTaxRate,
            invoice.ShippingAddress);
    }

    private async Task<MerchelloSettings> GetSettingsAsync(CancellationToken ct) =>
        storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : new MerchelloSettings();

    internal static List<(Order Order, LineItem Line)> GetSubscriptionLines(Invoice invoice) =>
        (invoice.Orders ?? [])
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, Line: li)))
            .Where(x => x.Line.ProductId.HasValue && x.Line.IsSubscriptionLine())
            .ToList();

    // For $0 upfront free trials, the recurring price is kept on the line
    private static decimal GetInvoicedBaseUnitAmount(LineItem line) =>
        line.Amount > 0m
            ? line.Amount
            : line.GetSubscriptionRecurringPresentmentUnitAmount()
              ?? line.GetSubscriptionRecurringUnitAmount()
              ?? line.OriginalAmount
              ?? 0m;

    /// <summary>
    /// The price of a basket line as it will be on the invoice.
    /// </summary>
    private decimal GetBaseUnitAmount(LineItem line, RenewalContext context)
    {
        var hasFixedPrice = line.HasMatchingPresentmentOverride(context.CurrencyCode);
        if (line.Amount > 0m)
        {
            return hasFixedPrice
                ? Round(line.PresentmentUnitPriceOverride!.Value, context.CurrencyCode)
                : ToPresentment(line.Amount, context);
        }

        if (hasFixedPrice && line.GetSubscriptionRecurringPresentmentUnitAmount() is { } fixedRecurring)
        {
            return Round(fixedRecurring, context.CurrencyCode);
        }

        return ToPresentment(line.GetSubscriptionRecurringUnitAmount() ?? line.OriginalAmount ?? 0m, context);
    }

    private static string? GetPlanId(LineItem line, string key) =>
        line.ExtendedData.TryGetValue(key, out var raw) && raw.UnwrapJsonElement()?.ToString() is { Length: > 0 } id ? id : null;

    private static decimal GetWeightKg(LineItem line, int quantity, Catalog catalog)
    {
        var product = catalog.GetProduct(line);
        var unitWeightKg = product != null
            ? GetUnitWeightKg(product)
            : ShippingGroupMetricsHelper.ReadWeightKg(line.ExtendedData);
        return unitWeightKg * Math.Max(0, quantity);
    }

    private static decimal GetUnitWeightKg(Product? product)
    {
        var packages = product?.PackageConfigurations is { Count: > 0 } own
            ? own
            : product?.ProductRoot?.DefaultPackageConfigurations;
        return packages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
    }

    private static bool IsDigital(LineItem line) =>
        line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var raw) &&
        raw.UnwrapJsonElement() is true or "true" or "True";

    private static string GetHomeCountry(MerchelloSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.HomeTaxCountryCode)
            ? settings.HomeTaxCountryCode
            : settings.DefaultShippingCountry ?? Constants.FallbackCountryCode;

    private decimal ToPresentment(decimal storeAmount, RenewalContext context) =>
        context.PricingExchangeRate is > 0m
            ? Round(storeAmount / context.PricingExchangeRate.Value, context.CurrencyCode)
            : Round(storeAmount, context.CurrencyCode);

    private decimal ToStore(decimal amount, RenewalContext context) =>
        Round(amount * (context.PricingExchangeRate is > 0m ? context.PricingExchangeRate.Value : 1m), context.StoreCurrencyCode);

    private decimal Round(decimal amount, string currencyCode) =>
        currencyService?.Round(amount, currencyCode) ?? Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    private static bool IsSameCurrency(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second) || IsSameText(first, second);

    private static bool IsSameText(string? first, string? second) =>
        string.Equals(first?.Trim() ?? string.Empty, second?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private sealed record RenewalContext(
        MerchelloSettings Settings,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        bool PricesIncludeTax,
        bool ShippingPricesIncludeTax,
        bool IsTaxExempt,
        decimal? EffectiveShippingTaxRate,
        Address? Address);

    private sealed record UnitPrice(
        decimal UnitAmount,
        bool TaxIncluded,
        decimal TaxRate,
        decimal? HomeTaxRate,
        bool PricesIncludeTax);

    private sealed record TaxedProduct(
        decimal Total,
        bool IsTaxable,
        decimal TaxRate,
        decimal? HomeTaxRate,
        bool PricesIncludeTax);

    /// <param name="FlatRate">The flat rate that delivers the order, or null for a carrier's rate or pickup.</param>
    /// <param name="OrderCost">What delivering the whole order costs, in the invoice currency and before tax rules.</param>
    /// <param name="Share">The part of that cost that belongs to the subscription.</param>
    private sealed record Delivery(ShippingOption? FlatRate, decimal OrderCost, decimal Share);

    private sealed record Catalog(
        IReadOnlyDictionary<Guid, Product> Products,
        IReadOnlyDictionary<Guid, SellingPlan> Plans,
        IReadOnlyDictionary<Guid, ShippingOption> FlatRates)
    {
        public static Catalog Empty { get; } = new(
            new Dictionary<Guid, Product>(),
            new Dictionary<Guid, SellingPlan>(),
            new Dictionary<Guid, ShippingOption>());

        public Product? GetProduct(LineItem line) => line.ProductId is { } id ? Products.GetValueOrDefault(id) : null;

        public SellingPlan? GetPlan(LineItem line) => line.GetSellingPlanId() is { } id ? Plans.GetValueOrDefault(id) : null;

        public ShippingOption? GetFlatRate(Guid optionId) => FlatRates.GetValueOrDefault(optionId);
    }
}
