using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Single source of truth for basket subtotal, discount, tax, and shipping total calculations.
/// </summary>
public class BasketCalculationService(
    ILineItemService lineItemService,
    IShippingQuoteService shippingQuoteService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<BasketCalculationService> logger,
    ITaxProviderManager? taxProviderManager = null,
    ITaxService? taxService = null,
    ITaxOrchestrationService? taxOrchestrationService = null,
    ICountryCurrencyMappingService? countryCurrencyMappingService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingProviderManager? shippingProviderManager = null,
    ICustomerService? customerService = null,
    IPaymentProviderManager? paymentProviderManager = null,
    IWarehouseService? warehouseService = null,
    IPriceAdjusterPipeline? priceAdjusterPipeline = null,
    IPriceFreezerService? priceFreezerService = null,
    IMarketService? marketService = null) : IBasketCalculationService
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task CalculateBasketAsync(
        CalculateBasketParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        if (QuotedBasket.GetTerms(basket) is not { } quote)
        {
            await CalculateAsync(parameters, quote: null, isTaxAsQuoted: false, cancellationToken);
            return;
        }

        // A quote is calculated in its own currency, like its invoice, so the two agree to the penny
        var countryCode = !string.IsNullOrWhiteSpace(parameters.CountryCode) ? parameters.CountryCode : basket.ShippingAddress.CountryCode;
        var regionCode = !string.IsNullOrWhiteSpace(parameters.RegionCode) ? parameters.RegionCode : basket.ShippingAddress.CountyState?.RegionCode;
        var isTaxAsQuoted = parameters.QuoteCalculation is not { IsNew: true } && await QuoteTax.IsAsQuotedAsync(
            basket, quote, countryCode, regionCode, taxService, taxProviderManager, cancellationToken);
        var storeCurrencyCode = (await GetEffectiveSettingsAsync(cancellationToken)).StoreCurrencyCode;
        QuoteTax.ToQuoteCurrency(basket, quote);
        try
        {
            var shippingTaxRate = await CalculateAsync(parameters, quote, isTaxAsQuoted, cancellationToken);
            QuoteTax.ToStoreCurrency(
                basket, quote, isTaxAsQuoted, countryCode, regionCode, shippingTaxRate, currencyService, storeCurrencyCode);
        }
        catch
        {
            QuotedBasket.LinesToStoreCurrency(basket, quote, currencyService, storeCurrencyCode);
            throw;
        }
    }

    /// <summary>
    /// Calculates the basket, a quote in the currency of the quote.
    /// </summary>
    /// <returns>The tax rate of the delivery charge in percent, or null when it is not taxed.</returns>
    private async Task<decimal?> CalculateAsync(
        CalculateBasketParameters parameters,
        QuoteTerms? quote,
        bool isTaxAsQuoted,
        CancellationToken cancellationToken)
    {
        var basket = parameters.Basket;
        var countryCode = parameters.CountryCode;
        if (quote != null && string.IsNullOrWhiteSpace(countryCode) && !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
        {
            countryCode = basket.ShippingAddress.CountryCode;
        }

        // When no sellable items remain, reset all totals and short-circuit.
        var hasSellableItems = basket.LineItems.Any(li =>
            li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard);

        if (!hasSellableItems)
        {
            basket.SubTotal = 0;
            basket.Discount = 0;
            basket.AdjustedSubTotal = 0;
            basket.Tax = 0;
            basket.Shipping = 0;
            basket.TaxableShipping = null;
            basket.PaymentFee = null;
            basket.PaymentFeeTax = 0m;
            basket.IsTaxExempt = false;
            basket.Total = 0;
            basket.EffectiveShippingTaxRate = null;
            basket.IsTaxEstimated = false;
            basket.TaxEstimationReason = null;
            basket.AvailableShippingQuotes = [];
            basket.AppliedPriceAdjustments = [];
            basket.Errors = basket.Errors.Where(e => !e.IsShippingError).ToList();
            ClearRawShippingMetadata(basket);
            return null;
        }

        // Resolve country code from settings if not provided
        var runtimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;

        // Thaw any expired frozen basket line prices (or all frozen prices if price freezing was disabled)
        if (priceFreezerService != null && basket.LineItems.Any(li => li.FrozenUnitPrice.HasValue))
        {
            await priceFreezerService.ThawPricesAsync(new ThawPricesParameters
            {
                Basket = basket,
                FreezeDurationMinutes = effectiveSettings.PriceFreezeDurationMinutes,
                Force = !effectiveSettings.FreezeBasketPrices,
                RefreshFromCatalog = true
            }, cancellationToken);
        }
        var resolvedCountryCode = countryCode ?? effectiveSettings.DefaultShippingCountry ?? "US";
        var stateCode = !string.IsNullOrWhiteSpace(parameters.RegionCode)
            ? parameters.RegionCode
            : basket.ShippingAddress.CountyState.RegionCode;
        basket.IsTaxEstimated = false;
        basket.TaxEstimationReason = null;

        // Resolve warehouse ship-from origin address for external tax providers and origin-based tax calculation
        var protectedData = basket.GetProtectedExtendedData();
        Guid? effectiveOriginWarehouseId = parameters.OriginWarehouseIdOverride;
        if (!effectiveOriginWarehouseId.HasValue &&
            protectedData.TryGetValue(Constants.ExtendedDataKeys.PickupOriginWarehouseId, out var rawPickupOrigin) &&
            Guid.TryParse(rawPickupOrigin, out var parsedPickupOrigin) &&
            parsedPickupOrigin != Guid.Empty)
        {
            effectiveOriginWarehouseId = parsedPickupOrigin;
        }

        var taxSource = effectiveSettings.TaxCalculationSource;
        var originAddress = await ResolveOriginTaxAddressAsync(
            effectiveOriginWarehouseId ?? runtimeSettings?.DefaultWarehouseId,
            effectiveSettings,
            cancellationToken,
            fallbackToDefaultCountry: taxSource == TaxCalculationSource.Origin);
        var taxCountryCode = resolvedCountryCode;
        var taxStateCode = stateCode;
        if (taxSource == TaxCalculationSource.Origin && !string.IsNullOrWhiteSpace(originAddress?.CountryCode))
        {
            taxCountryCode = originAddress.CountryCode;
            taxStateCode = originAddress.CountyState?.RegionCode;
        }

        // Resolve location-specific tax rates for basket line items
        if (parameters.QuoteCalculation is { IsNew: true } newQuote)
        {
            await QuoteTax.SetNewLineRatesAsync(
                basket, newQuote.TypedRates, taxCountryCode, taxStateCode, taxService, cancellationToken);
        }
        else if (quote != null)
        {
            await QuoteTax.SetLineRatesAsync(
                basket, quote, isTaxAsQuoted, taxCountryCode, taxStateCode, taxService, cancellationToken);
        }
        else if (taxService != null && !string.IsNullOrWhiteSpace(taxCountryCode))
        {
            await ResolveLineItemTaxRatesAsync(
                basket.LineItems, taxCountryCode, taxStateCode, cancellationToken);
        }

        basket.Errors = basket.Errors.Where(error => !error.IsShippingError).ToList();

        var hasStoredRawShipping = TryGetProtectedDecimal(protectedData, Constants.ExtendedDataKeys.RawQuotedShippingAmount, out var storedRawShipping);
        var hasStoredRawTaxableShipping = TryGetProtectedDecimal(protectedData, Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount, out var storedRawTaxableShipping);
        var hasStoredAdjustedShipping = TryGetProtectedDecimal(protectedData, Constants.ExtendedDataKeys.RawQuotedShippingAdjustedAmount, out var storedAdjustedShipping);
        protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedShippingContextSignature, out var storedContextSignature);
        var storedIsExplicitSelection = protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedShippingIsExplicitSelection, out var rawExplicitSelection) &&
                                        bool.TryParse(rawExplicitSelection, out var parsedExplicitSelection) &&
                                        parsedExplicitSelection;

        var currentContextSignature = ComputeShippingContextSignature(basket, resolvedCountryCode, stateCode);
        var contextMatches = !string.IsNullOrEmpty(storedContextSignature) &&
                             string.Equals(storedContextSignature, currentContextSignature, StringComparison.Ordinal);

        var effectiveShippingOverride = QuotedBasket.GetShippingAmount(basket) ?? parameters.ShippingAmountOverride;

        decimal shippingCost;
        decimal taxableShippingCost;
        bool isExplicitShippingSelection;
        var isShippingPending = false;

        if (quote != null)
        {
            basket.AvailableShippingQuotes = [];
            shippingCost = quote.Shipping;
            taxableShippingCost = quote.Shipping;
            isExplicitShippingSelection = true;
        }
        else if (effectiveShippingOverride.HasValue)
        {
            // Shipping was already resolved via order grouping (multi-warehouse aware) or locked by a Draft Order.
            // Do not call single-basket GetQuotesAsync here: its cross-product option intersection
            // produces false "No shipping options available for all items" errors on multi-warehouse baskets.
            basket.AvailableShippingQuotes = [];
            var overrideAmount = Math.Max(0m, effectiveShippingOverride.Value);
            var isEchoedAdjustedShipping =
                hasStoredRawShipping &&
                hasStoredAdjustedShipping &&
                contextMatches &&
                !parameters.TaxableShippingAmountOverride.HasValue &&
                overrideAmount == storedAdjustedShipping &&
                storedAdjustedShipping != storedRawShipping;

            if (isEchoedAdjustedShipping)
            {
                // Defend against callers that pass the previously VAT-adjusted basket.Shipping back as
                // ShippingAmountOverride: unwrap to the stored raw shipping cost so VAT never compounds.
                shippingCost = Math.Max(0m, storedRawShipping);
                taxableShippingCost = hasStoredRawTaxableShipping
                    ? Math.Clamp(storedRawTaxableShipping, 0m, shippingCost)
                    : shippingCost;
                isExplicitShippingSelection = storedIsExplicitSelection;
            }
            else
            {
                shippingCost = overrideAmount;
                if (parameters.TaxableShippingAmountOverride.HasValue)
                {
                    taxableShippingCost = Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost);
                }
                else if (hasStoredRawShipping &&
                         hasStoredRawTaxableShipping &&
                         contextMatches &&
                         overrideAmount == storedRawShipping)
                {
                    taxableShippingCost = Math.Clamp(storedRawTaxableShipping, 0m, shippingCost);
                }
                else
                {
                    taxableShippingCost = shippingCost;
                }

                isExplicitShippingSelection = true;
            }
        }
        else if (hasStoredRawShipping && contextMatches && storedIsExplicitSelection)
        {
            // Preserve explicit checkout shipping selection across recalculations that do not alter
            // sellable line items or destination (e.g. applying/removing discounts), always feeding
            // the stored raw pre-VAT-adjustment cost to avoid compounding.
            shippingCost = Math.Max(0m, storedRawShipping);
            taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                : (hasStoredRawTaxableShipping
                    ? Math.Clamp(storedRawTaxableShipping, 0m, shippingCost)
                    : shippingCost);
            isExplicitShippingSelection = true;
        }
        else
        {
            var shippingQuotes = (await shippingQuoteService
                .GetQuotesAsync(basket, resolvedCountryCode, stateCode, cancellationToken))
                .ToList();

            basket.AvailableShippingQuotes = shippingQuotes;

            var hasQuoteErrors = false;
            foreach (var quoteError in shippingQuotes.SelectMany(q => q.Errors))
            {
                hasQuoteErrors = true;
                basket.Errors.Add(new BasketError
                {
                    Message = quoteError,
                    IsShippingError = true
                });
            }

            // Pick the single cheapest service level across all providers (never sum across competing providers)
            var cheapestQuote = shippingQuotes
                .SelectMany(q => q.ServiceLevels.Select(level => new { Quote = q, Level = level }))
                .OrderBy(x => x.Level.TotalCost)
                .FirstOrDefault();

            if (cheapestQuote != null)
            {
                shippingCost = Math.Max(0m, cheapestQuote.Level.TotalCost);
                var cheapestIncludesTax = cheapestQuote.Quote.Metadata?.RatesIncludeTax == true;
                taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                    ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                    : (cheapestIncludesTax ? 0m : shippingCost);
                isExplicitShippingSelection = false;
            }
            else if (!hasQuoteErrors && hasStoredRawShipping && contextMatches)
            {
                shippingCost = Math.Max(0m, storedRawShipping);
                taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                    ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                    : (hasStoredRawTaxableShipping
                        ? Math.Clamp(storedRawTaxableShipping, 0m, shippingCost)
                        : shippingCost);
                isExplicitShippingSelection = storedIsExplicitSelection;
                isShippingPending = protectedData.ContainsKey(Constants.ExtendedDataKeys.IsShippingPending);
            }
            else if (!hasQuoteErrors && !hasStoredRawShipping && basket.Shipping > 0m)
            {
                // Backward compatibility for pre-seeded/legacy baskets when no quote service levels are returned.
                shippingCost = basket.Shipping;
                taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                    ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                    : shippingCost;
                isExplicitShippingSelection = false;
            }
            else
            {
                shippingCost = 0m;
                taxableShippingCost = 0m;
                isExplicitShippingSelection = false;
                isShippingPending = basket.HasGoodsToDeliver();
            }
        }

        var currencyCode = quote?.CurrencyCode ?? effectiveSettings.StoreCurrencyCode;

        var providerCountryCode = countryCode ?? basket.ShippingAddress.CountryCode;
        var taxShippingAddress = BuildTaxAddressForBasket(basket, providerCountryCode, stateCode);
        var (isTaxExempt, taxExemptionNumber) = await CustomerTaxExemption.ResolveAsync(
            basket, customerService, storeSettingsService, cancellationToken);
        basket.IsTaxExempt = isTaxExempt;
        var roundingMode = effectiveSettings.OrderRoundingMode;
        // Resolve active Market first; discard deactivated/deleted bound markets and fall back to active country market / store defaults.
        Market? activeMarket = null;
        var boundMarketWasDeactivated = false;
        if (marketService != null && quote == null)
        {
            if (basket.MarketId.HasValue)
            {
                var boundMarket = await marketService.GetMarketByIdAsync(basket.MarketId.Value, cancellationToken);
                if (boundMarket is { IsActive: true })
                {
                    activeMarket = boundMarket;
                }
                else
                {
                    boundMarketWasDeactivated = true;
                }
            }

            if (activeMarket == null && !string.IsNullOrWhiteSpace(providerCountryCode))
            {
                activeMarket = await marketService.ResolveMarketForCountryAsync(providerCountryCode, cancellationToken);
            }
        }

        // Let Market-specific or PriceList-specific PricesIncludeTax override store-level gross pricing
        // Reuse the single protectedData dictionary loaded above so later SetProtectedExtendedData calls
        // (payment method selection / PersistRawShippingMetadata) never clobber ShippingPricesIncludeTaxOverride.
        if (boundMarketWasDeactivated)
        {
            basket.MarketId = activeMarket?.Id;
            if (activeMarket?.PricesIncludeTax.HasValue == true)
            {
                basket.PricesIncludeTax = activeMarket.PricesIncludeTax.Value;
                protectedData[Constants.ExtendedDataKeys.PricesIncludeTaxOverride] =
                    activeMarket.PricesIncludeTax.Value ? "true" : "false";
                basket.SetProtectedExtendedData(protectedData);
            }
            else
            {
                basket.PricesIncludeTax = effectiveSettings.PricesIncludeTax;
                if (protectedData.Remove(Constants.ExtendedDataKeys.PricesIncludeTaxOverride))
                {
                    basket.SetProtectedExtendedData(protectedData);
                }
            }
        }

        // Lines without a record of their own, such as add-ons, are priced like the market or store. In a basket saved
        // before lines had records, they follow what was set for the whole basket.
        var defaultPricesIncludeTax = quote != null
            ? basket.LineItems.Any(li => li.GetPricesIncludeTax(effectiveSettings.PricesIncludeTax))
            : basket.LineItems.HasOwnTaxBasis() && (activeMarket != null || !basket.MarketId.HasValue)
            ? activeMarket?.PricesIncludeTax ?? effectiveSettings.PricesIncludeTax
            : basket.ReadPricesIncludeTaxOverride() ??
              (basket.MarketId.HasValue ? basket.PricesIncludeTax : effectiveSettings.PricesIncludeTax);
        var pricesIncludeTax = basket.LineItems.AlignPricesIncludeTax(defaultPricesIncludeTax);

        // Honor active Market.ShippingPricesIncludeTax and snapshot onto basket
        var shippingPricesIncludeTax = effectiveSettings.ShippingPricesIncludeTax;
        if (quote != null)
        {
            // What the merchant quoted includes tax or not, whatever market the buyer moves to
            shippingPricesIncludeTax = quote.ShippingPricesIncludeTax;
            protectedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = shippingPricesIncludeTax ? "true" : "false";
            basket.SetProtectedExtendedData(protectedData);
        }
        else if (marketService != null)
        {
            if (activeMarket?.ShippingPricesIncludeTax.HasValue == true)
            {
                shippingPricesIncludeTax = activeMarket.ShippingPricesIncludeTax.Value;
                protectedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] =
                    shippingPricesIncludeTax ? "true" : "false";
                basket.SetProtectedExtendedData(protectedData);
            }
            else if (protectedData.Remove(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride))
            {
                basket.SetProtectedExtendedData(protectedData);
            }
        }
        else if (protectedData.TryGetValue(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var rawShippingPricesIncludeTaxOverride) &&
                 bool.TryParse(rawShippingPricesIncludeTaxOverride, out var parsedShippingPricesIncludeTaxOverride))
        {
            shippingPricesIncludeTax = parsedShippingPricesIncludeTaxOverride;
        }

        var enableCrossBorderDynamicVat = isTaxAsQuoted && quote?.ReplacesHomeTax is { } wasReplaced
            ? wasReplaced
            : effectiveSettings.ReplacesHomeTax(resolvedCountryCode);
        basket.PricesIncludeTax = pricesIncludeTax;

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if (pricesIncludeTax || shippingPricesIncludeTax)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            if (taxService != null)
            {
                homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
                foreach (var groupId in basket.LineItems
                             .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                             .Select(li => li.TaxGroupId!.Value)
                             .Distinct())
                {
                    homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
                }
            }

            if (shippingPricesIncludeTax && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, cancellationToken);
                // For Proportional mode this stays null so TaxCalculationService computes the net-weighted home rate
                homeTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
            }
        }

        // Persist, clear, or restore selected payment method in basket ProtectedExtendedDataJson so recalculations
        // triggered outside SelectPaymentMethodAsync (e.g., shipping/discount updates) never drop basket.PaymentFee,
        // while explicit clearing (null selection, $0 orders, express checkout) cleanly removes stale payment fees.
        var effectivePaymentProviderAlias = parameters.SelectedPaymentProviderAlias;
        var effectivePaymentMethodAlias = parameters.SelectedPaymentMethodAlias;
        if (parameters.ClearPaymentMethodSelection)
        {
            effectivePaymentProviderAlias = null;
            effectivePaymentMethodAlias = null;
            var removedSelection = protectedData.Remove("SelectedPaymentProviderAlias")
                | protectedData.Remove("SelectedPaymentMethodAlias");
            if (removedSelection)
            {
                basket.SetProtectedExtendedData(protectedData);
            }
        }
        else if (!string.IsNullOrWhiteSpace(effectivePaymentProviderAlias))
        {
            protectedData["SelectedPaymentProviderAlias"] = effectivePaymentProviderAlias.Trim();
            if (!string.IsNullOrWhiteSpace(effectivePaymentMethodAlias))
            {
                protectedData["SelectedPaymentMethodAlias"] = effectivePaymentMethodAlias.Trim();
            }
            else
            {
                protectedData.Remove("SelectedPaymentMethodAlias");
            }
            basket.SetProtectedExtendedData(protectedData);
        }
        else if (protectedData.TryGetValue("SelectedPaymentProviderAlias", out var savedProv) &&
                 !string.IsNullOrWhiteSpace(savedProv))
        {
            effectivePaymentProviderAlias = savedProv;
            protectedData.TryGetValue("SelectedPaymentMethodAlias", out effectivePaymentMethodAlias);
        }

        // Resolve optional payment method fee config if a payment method is selected
        var paymentFeeConfig = await ResolvePaymentMethodFeeConfigAsync(
            effectivePaymentProviderAlias,
            effectivePaymentMethodAlias,
            cancellationToken);
        var paymentFeeTaxRate = !isTaxExempt && taxService != null && paymentFeeConfig?.FeeTaxGroupId is { } feeTaxGroupId && feeTaxGroupId != Guid.Empty
            ? Math.Max(0m, await taxService.GetApplicableRateAsync(feeTaxGroupId, taxCountryCode, taxStateCode, cancellationToken))
            : 0m;

        // When EnableCrossBorderDynamicVat or IsTaxExempt is active with gross catalog/shipping prices, strip embedded
        // home VAT before calling external providers so Avalara/StripeTax/TaxJar calculate destination tax or record
        // exempt net sales matching the true base net charged to the customer.
        var stripHomeVatForExternalProvider = (enableCrossBorderDynamicVat || isTaxExempt) && (pricesIncludeTax || shippingPricesIncludeTax);

        // What is sold in store currency, and in the shopper's own currency as the order will have it
        var sale = new BasketSale
        {
            CurrencyCode = currencyCode,
            ToStoreRate = quote?.ToStoreRate ?? 1m,
            Goods = basket.LineItems,
            Shipping = shippingCost,
            TaxableShipping = taxableShippingCost
        };
        BasketSale? orderSale = null;
        BasketSaleTotals? totals = null;
        List<PriceAdjustment> priceAdjustments = [];
        var adjustmentTaxRate = 0m;
        (bool IsTaxable, decimal? Rate)? deliveryTax = null;
        basket.TaxableShipping = isTaxExempt ? 0m : taxableShippingCost;
        basket.AppliedPriceAdjustments = [];
        if (quote == null)
        {
            var charges = protectedData.ResolveShippingCharges(parameters.ShippingCharges, shippingCost);
            protectedData.Remove(Constants.ExtendedDataKeys.OrderCurrencyTotals);
            protectedData.Remove(Constants.ExtendedDataKeys.ShownPriceAdjustments);
            RecordReplacedHomeTaxRates(sale);
            if (!string.IsNullOrWhiteSpace(basket.Currency) &&
                !string.Equals(basket.Currency, currencyCode, StringComparison.OrdinalIgnoreCase) &&
                await exchangeRateCache.GetRateAsync(basket.Currency, currencyCode, cancellationToken) is > 0m and var pricingRate)
            {
                decimal Convert(decimal amount) => currencyService.ConvertToPresentmentCurrency(amount, pricingRate, basket.Currency);
                orderSale = new BasketSale
                {
                    CurrencyCode = basket.Currency,
                    ToStoreRate = pricingRate,
                    Goods = OrderCurrencyTotals.ConvertLines(basket.LineItems, pricingRate, basket.Currency, currencyService),
                    Shipping = charges.Count > 1 ? charges.Sum(charge => Convert(charge.Cost)) : Convert(shippingCost),
                    TaxableShipping = charges.Count > 1
                        ? charges.Where(charge => !charge.RatesIncludeTax).Sum(charge => Convert(charge.Cost))
                        : Convert(taxableShippingCost)
                };
            }

            if (priceAdjusterPipeline != null)
            {
                // Price adjusters go first, with our own tax rates, so a tax provider is asked once and for everything
                totals = await CalculateWithOurRatesAsync(sale);
                totals.ApplyTo(basket);
                basket.SetProtectedExtendedData(protectedData);
                priceAdjustments = await priceAdjusterPipeline.ApplyPriceAdjustersAsync(CreateAdjusterContext(), cancellationToken);
                protectedData = basket.GetProtectedExtendedData();
                if (priceAdjustments.Count > 0)
                {
                    adjustmentTaxRate = PriceAdjustmentLines.GetTaxRate(basket.LineItems, pricesIncludeTax, isTaxExempt);
                    var ids = priceAdjustments.Select(_ => Guid.NewGuid()).ToList();
                    sale = AddAdjustments(sale, ids);
                    orderSale = orderSale == null ? null : AddAdjustments(orderSale, ids);
                    totals = null;
                }
            }
        }

        PriceAdjusterContext CreateAdjusterContext() => new()
        {
            Basket = basket,
            CurrencyCode = currencyCode,
            CountryCode = resolvedCountryCode,
            RegionCode = stateCode,
            SubTotal = basket.SubTotal,
            Shipping = basket.Shipping,
            Tax = basket.Tax,
            PaymentFee = basket.PaymentFee ?? 0m,
            Total = basket.Total
        };

        BasketSale AddAdjustments(BasketSale target, List<Guid> ids) => target with
        {
            Adjustments = PriceAdjustmentLines.Create(
                priceAdjustments,
                adjustmentTaxRate,
                Guid.Empty,
                new LineItemFactory(currencyService),
                amount => currencyService.ConvertToPresentmentCurrency(amount, target.ToStoreRate, target.CurrencyCode),
                ids)
        };

        void RecordReplacedHomeTaxRates(BasketSale target) =>
            target.LineItems.RecordReplacedHomeTaxRates(enableCrossBorderDynamicVat && !isTaxExempt, pricesIncludeTax, homeTaxRatesByGroup);

        async Task<(bool IsTaxable, decimal? Rate)> GetDeliveryTaxAsync()
        {
            if (deliveryTax is not { } known)
            {
                var configuration = isTaxExempt
                    ? ShippingTaxConfigurationResult.NotTaxed()
                    : await ResolveShippingTaxConfigurationAsync(taxCountryCode, taxStateCode, cancellationToken);
                known = (
                    !isTaxExempt && (parameters.IsShippingTaxable ?? configuration.Mode != ShippingTaxMode.NotTaxed),
                    isTaxExempt ? 0m : configuration.Mode == ShippingTaxMode.FixedRate ? configuration.Rate : null);
                deliveryTax = known;
            }

            return known;
        }

        async Task<BasketSaleTotals> CalculateWithOurRatesAsync(BasketSale target)
        {
            var (isShippingTaxable, shippingTaxRate) = await GetDeliveryTaxAsync();
            CalculateLineItemsResult Calculate(List<LineItem> lineItems, bool isDeliveryTaxable, decimal? deliveryTaxRate, decimal? fee = null) =>
                lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = lineItems,
                    ShippingAmount = target.Shipping,
                    TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : target.TaxableShipping,
                    CurrencyCode = target.CurrencyCode,
                    IsShippingTaxable = isDeliveryTaxable,
                    ShippingTaxRate = deliveryTaxRate,
                    IsTaxExempt = isTaxExempt,
                    RoundingMode = roundingMode,
                    PaymentFeeAmount = fee,
                    IsPaymentFeeTaxable = fee.HasValue && paymentFeeTaxRate > 0m,
                    PaymentFeeTaxRate = fee.HasValue ? paymentFeeTaxRate : 0m,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                });

            // A percentage fee is taken of the total without the fee, and without what price adjusters add or take off
            var result = quote != null && isTaxAsQuoted
                ? QuoteTax.Calculate(
                    quote, pricesIncludeTax, isShippingTaxable, shippingTaxRate, currencyService, (isTaxable, rate) => Calculate(target.Goods, isTaxable, rate))
                : Calculate(target.Goods, isShippingTaxable, shippingTaxRate);
            var fee = ComputePaymentFeeAmount(paymentFeeConfig, result.Total, target.CurrencyCode, target.ToStoreRate);
            if (isTaxAsQuoted && fee > 0m)
            {
                result = result.WithPaymentFee(fee, currencyService.Round(fee * (paymentFeeTaxRate / 100m), target.CurrencyCode));
            }
            else if (fee > 0m || target.Adjustments.Count > 0)
            {
                result = Calculate(target.LineItems, isShippingTaxable, shippingTaxRate, fee > 0m ? fee : null);
            }

            return BasketSaleTotals.Create(
                target, result, currencyService.Round(result.PaymentFee * (paymentFeeTaxRate / 100m), target.CurrencyCode), isTaxExempt);
        }

        // A tax provider is asked with the amounts of the order
        var taxedSale = orderSale ?? sale;
        List<TaxableLineItem> CreateProviderLineItems()
        {
            var taxable = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                taxedSale.LineItems, currencyService, taxedSale.CurrencyCode, pricesIncludeTax, roundingMode);
            return stripHomeVatForExternalProvider && pricesIncludeTax
                ? StripEmbeddedHomeVatFromTaxableLineItems(taxable, homeTaxRatesByGroup, homeTaxRate, taxedSale.CurrencyCode)
                : taxable;
        }

        var providerLineItems = CreateProviderLineItems();
        var effectiveHomeShippingRate = ResolveEffectiveHomeShippingRate(
            taxedSale.LineItems, homeTaxRatesByGroup, homeTaxRate, pricesIncludeTax);
        var providerShippingBase = isTaxExempt && !shippingPricesIncludeTax
            ? 0m
            : LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                taxedSale.LineItems, taxedSale.Shipping, taxedSale.TaxableShipping, currencyService, taxedSale.CurrencyCode);
        var providerShippingAmount = stripHomeVatForExternalProvider && shippingPricesIncludeTax && effectiveHomeShippingRate > 0m && providerShippingBase > 0m
            ? currencyService.Round(providerShippingBase / (1m + (effectiveHomeShippingRate / 100m)), taxedSale.CurrencyCode)
            : providerShippingBase;
        Dictionary<string, string>? taxExtendedData = null;
        if (protectedData.TryGetValue(TaxLifecycleExtendedDataKeys.TaxJarExemptionType, out var taxJarExemptionType) &&
            !string.IsNullOrWhiteSpace(taxJarExemptionType))
        {
            taxExtendedData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [TaxLifecycleExtendedDataKeys.TaxJarExemptionType] = taxJarExemptionType.Trim()
            };
        }

        var orchestrationResult = taxOrchestrationService != null && (parameters.QuoteCalculation?.AsksProvider(isTaxExempt) ?? !isTaxAsQuoted)
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = taxShippingAddress,
                    BillingAddress = basket.BillingAddress,
                    OriginAddress = originAddress,
                    TaxCalculationSource = taxSource,
                    CurrencyCode = taxedSale.CurrencyCode,
                    LineItems = providerLineItems,
                    RebuildLineItems = isTaxExempt || isTaxAsQuoted || !taxedSale.LineItems.HasMixedTaxBasis(pricesIncludeTax)
                        ? null
                        : lineResults =>
                        {
                            ApplyProviderLineResultsToLineItems(taxedSale.LineItems, lineResults);
                            return CreateProviderLineItems();
                        },
                    ShippingAmount = providerShippingAmount,
                    CustomerId = basket.CustomerId,
                    CustomerEmail = basket.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = parameters.QuoteCalculation?.TaxExemptionNumber ?? taxExemptionNumber,
                    TransactionDate = DateTime.UtcNow,
                    ReferenceNumber = parameters.QuoteCalculation?.SaleReference,
                    AllowEstimate = parameters.QuoteCalculation?.SaleReference == null,
                    PricesIncludeTax = pricesIncludeTax && !stripHomeVatForExternalProvider,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax && !stripHomeVatForExternalProvider,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup,
                    ExtendedData = taxExtendedData
                },
                cancellationToken)
            : TaxOrchestrationResult.Centralized();
        if (parameters.QuoteCalculation is { } calculation)
        {
            calculation.HomeTaxRates = pricesIncludeTax && (isTaxExempt || enableCrossBorderDynamicVat) ? homeTaxRatesByGroup : null;
            orchestrationResult = calculation.Use(
                orchestrationResult, providerLineItems, pricesIncludeTax, amount => currencyService.Round(amount, currencyCode));
        }

        if (!orchestrationResult.Success)
        {
            orchestrationResult = TaxOrchestrationResult.Centralized(
                isEstimated: true,
                estimationReason: "ProviderUnavailable",
                warnings: [orchestrationResult.ErrorMessage ?? "Tax provider unavailable. Using estimated tax."]);
        }

        var providerTax = orchestrationResult.UseCentralizedCalculation ? null : orchestrationResult.ProviderResult;
        BasketSaleTotals? orderTotals = null;
        if (providerTax != null)
        {
            ApplyProviderRates(sale, providerTax);
            totals = CalculateWithProviderTax(sale, orderSale == null ? providerTax : providerTax.ToStoreCurrency(orderSale.ToStoreRate, currencyCode, currencyService));
            if (orderSale != null)
            {
                ApplyProviderRates(orderSale, providerTax);
                orderTotals = CalculateWithProviderTax(orderSale, providerTax);
            }
        }
        else
        {
            RecordReplacedHomeTaxRates(sale);
            totals ??= await CalculateWithOurRatesAsync(sale);
            orderTotals = orderSale == null ? null : await CalculateWithOurRatesAsync(orderSale);
        }

        totals.ApplyTo(basket);
        basket.IsTaxEstimated = providerTax?.IsEstimated ?? orchestrationResult.IsEstimated;
        basket.TaxEstimationReason = basket.IsTaxEstimated
            ? providerTax != null ? providerTax.EstimationReason : orchestrationResult.EstimationReason
            : null;
        if (quote != null)
        {
            // Nothing the shop adds to its prices belongs on a quote
            return isTaxAsQuoted || providerTax != null
                ? totals.ShippingTaxRate
                : await GetDeliveryTaxAsync() is { IsTaxable: true } delivery ? delivery.Rate ?? totals.ShippingTaxRate : null;
        }

        PersistRawShippingMetadata(
            basket,
            protectedData,
            shippingCost,
            taxableShippingCost,
            basket.Shipping,
            currentContextSignature,
            isExplicitShippingSelection,
            isShippingPending);
        if (shippingPricesIncludeTax)
        {
            var resolvedHomeRateForDisplay = homeTaxRate.HasValue
                ? Math.Max(0m, homeTaxRate.Value)
                : HomeShippingTaxRateHelper.ResolveProportionalShippingRates(
                    sale.LineItems,
                    pricesIncludeTax,
                    homeTaxRatesByGroup).HomeRate;
            HomeShippingTaxRateHelper.SaveProtectedHomeShippingTaxRate(protectedData, resolvedHomeRateForDisplay);
            basket.SetProtectedExtendedData(protectedData);
        }
        else if (protectedData.Remove(HomeShippingTaxRateHelper.ProtectedHomeShippingTaxRateKey))
        {
            basket.SetProtectedExtendedData(protectedData);
        }

        // Amounts that come after tax, such as rounding up for charity
        List<PriceAdjustment> amountAdjustments = priceAdjusterPipeline == null
            ? []
            : await priceAdjusterPipeline.ApplyAmountAdjustersAsync(CreateAdjusterContext(), cancellationToken);
        amountAdjustments = amountAdjustments.Select(AsPostTax).ToList();
        var addedAfterTax = amountAdjustments.Sum(a => a.Amount);
        basket.AppliedPriceAdjustments = [.. priceAdjustments, .. amountAdjustments];
        basket.Total = AddAfterTax(sale, totals);

        if (orderTotals == null && basket.AppliedPriceAdjustments.Count == 0)
        {
            return null;
        }

        protectedData = basket.GetProtectedExtendedData();
        orderTotals?.ToOrderCurrencyTotals(orderSale!, basket, AddAfterTax(orderSale!, orderTotals)).Save(protectedData);
        if (basket.AppliedPriceAdjustments.Count > 0)
        {
            new ShownPriceAdjustments
            {
                PriceAdjustments = priceAdjustments,
                TaxRate = adjustmentTaxRate,
                AmountAdjustments = amountAdjustments,
                StoreAmounts = OrderCurrencyTotals.DescribeStoreAmounts(basket)
            }.Save(protectedData);
        }

        basket.SetProtectedExtendedData(protectedData);
        return null;

        void ApplyProviderRates(BasketSale target, TaxCalculationResult result)
        {
            // An exempt buyer's lines keep our own rates: prices with and without tax are compared with them.
            if (!isTaxExempt || !target.LineItems.HasMixedTaxBasis(pricesIncludeTax))
            {
                ApplyProviderLineResultsToLineItems(target.LineItems, result.LineResults);
            }

            RecordReplacedHomeTaxRates(target);
        }

        BasketSaleTotals CalculateWithProviderTax(BasketSale target, TaxCalculationResult result)
        {
            var taxed = new ProviderTaxedSale
            {
                LineItems = target.LineItems,
                ProviderTax = result,
                Shipping = target.Shipping,
                TaxableShipping = target.TaxableShipping,
                CurrencyCode = target.CurrencyCode,
                RoundingMode = roundingMode,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                IsTaxExempt = isTaxExempt,
                RemovesHomeTax = stripHomeVatForExternalProvider,
                HomeTaxRate = homeTaxRate,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            };
            var fee = paymentFeeConfig == null
                ? 0m
                : ComputePaymentFeeAmount(
                    paymentFeeConfig, taxed.CalculateFeeBase(lineItemService, currencyService), target.CurrencyCode, target.ToStoreRate);
            taxed = taxed with { PaymentFee = fee > 0m ? fee : null, PaymentFeeTaxRate = paymentFeeTaxRate };

            // The provider's own answer, in its currency, gives the rate
            var taxedShipping = shippingPricesIncludeTax && !stripHomeVatForExternalProvider
                ? providerShippingAmount - providerTax.ShippingTax
                : providerShippingAmount;
            return BasketSaleTotals.Create(
                target,
                taxed.Calculate(lineItemService, currencyService),
                !isTaxExempt && taxedShipping > 0m ? Math.Round((providerTax.ShippingTax / taxedShipping) * 100m, 4) : null);
        }

        decimal AddAfterTax(BasketSale target, BasketSaleTotals before) => Math.Max(0m, currencyService.Round(
            before.Total + currencyService.ConvertToPresentmentCurrency(addedAfterTax, target.ToStoreRate, target.CurrencyCode), target.CurrencyCode));
    }

    private static PriceAdjustment AsPostTax(PriceAdjustment adjustment) => adjustment.IsPostTax
        ? adjustment
        : new PriceAdjustment
        {
            AdjusterAlias = adjustment.AdjusterAlias,
            Name = adjustment.Name,
            Amount = adjustment.Amount,
            LineItemId = adjustment.LineItemId,
            IsTaxable = false,
            IsPostTax = true,
            Metadata = adjustment.Metadata
        };

    /// <inheritdoc />
    public async Task SyncBasketCurrencyToCountryAsync(
        Basket basket,
        string? countryCode,
        CancellationToken cancellationToken = default)
    {
        // The agent chose the currency of its checkout, and shows it to the buyer.
        if (string.IsNullOrWhiteSpace(countryCode) || AgentBasket.IsAgentBasket(basket))
        {
            return;
        }

        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        string? candidateCurrency = null;

        // Honor explicit Market currency override first (matching StorefrontContextService.ResolveCurrencyForCountryAsync).
        if (marketService != null)
        {
            var activeMarket = await marketService.ResolveMarketForCountryAsync(normalizedCountry, cancellationToken);
            if (!string.IsNullOrWhiteSpace(activeMarket?.CurrencyCode))
            {
                candidateCurrency = activeMarket.CurrencyCode.Trim().ToUpperInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(candidateCurrency) && countryCurrencyMappingService != null)
        {
            candidateCurrency = countryCurrencyMappingService.GetCurrencyForCountry(normalizedCountry);
        }

        if (string.IsNullOrWhiteSpace(candidateCurrency))
        {
            return;
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var storeCurrencyCode = effectiveSettings.StoreCurrencyCode.Trim().ToUpperInvariant();
        var targetCurrency = candidateCurrency.Trim().ToUpperInvariant();

        if (!string.Equals(storeCurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var supportedCurrencies = currencyService.GetSupportedCurrencies();
            if (supportedCurrencies is { Count: > 0 } &&
                !supportedCurrencies.Any(c => string.Equals(c.Code, targetCurrency, StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogWarning(
                    "Mapped currency {MappedCurrency} for country {CountryCode} is not supported; falling back to store currency {StoreCurrency} for basket {BasketId}.",
                    targetCurrency,
                    normalizedCountry,
                    storeCurrencyCode,
                    basket.Id);
                targetCurrency = storeCurrencyCode;
            }
            else
            {
                var rate = await exchangeRateCache.GetRateAsync(storeCurrencyCode, targetCurrency, cancellationToken);
                if (rate is null or <= 0m)
                {
                    logger.LogWarning(
                        "Exchange rate unavailable for {StoreCurrency} -> {MappedCurrency} ({CountryCode}); falling back to store currency {StoreCurrency} for basket {BasketId}.",
                        storeCurrencyCode,
                        targetCurrency,
                        normalizedCountry,
                        storeCurrencyCode,
                        basket.Id);
                    targetCurrency = storeCurrencyCode;
                }
            }
        }

        if (string.Equals(basket.Currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        basket.Currency = targetCurrency;
        basket.CurrencySymbol = currencyService.GetCurrency(targetCurrency).Symbol;
    }

    /// <inheritdoc />
    public async Task<bool> DoesShippingProviderIncludeTaxAsync(
        string? providerKey,
        Dictionary<string, bool> cache,
        CancellationToken cancellationToken = default)
    {
        if (shippingProviderManager == null || string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        if (cache.TryGetValue(providerKey, out var cached))
        {
            return cached;
        }

        var provider = await shippingProviderManager.GetProviderAsync(providerKey, requireEnabled: false, cancellationToken);
        var includesTax = provider?.Metadata.RatesIncludeTax == true;
        cache[providerKey] = includesTax;
        return includesTax;
    }

    private List<TaxableLineItem> StripEmbeddedHomeVatFromTaxableLineItems(
        List<TaxableLineItem> items,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        string currencyCode)
    {
        var stripped = new List<TaxableLineItem>(items.Count);
        foreach (var item in items)
        {
            var unitAmount = item.Amount;
            if (item.IsTaxable && item.PricesIncludeTax != false && unitAmount > 0m)
            {
                decimal? rate = null;
                if (item.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    rate = groupRate;
                }
                else if (homeTaxRate is > 0m)
                {
                    rate = homeTaxRate.Value;
                }

                if (rate is > 0m)
                {
                    unitAmount = currencyService.Round(unitAmount / (1m + (rate.Value / 100m)), currencyCode);
                }
            }

            stripped.Add(new TaxableLineItem
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                Name = item.Name,
                Amount = unitAmount,
                Quantity = item.Quantity,
                TaxGroupId = item.TaxGroupId,
                TaxCode = item.TaxCode,
                IsTaxable = item.IsTaxable,
                PricesIncludeTax = false
            });
        }

        return stripped;
    }

    private static decimal ResolveEffectiveHomeShippingRate(
        List<LineItem> lineItems,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        bool pricesIncludeTax)
    {
        if (homeTaxRate.HasValue)
        {
            return Math.Max(0m, homeTaxRate.Value);
        }

        if (homeTaxRatesByGroup == null || homeTaxRatesByGroup.Count == 0)
        {
            return 0m;
        }

        var sellable = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable && li.TaxGroupId.HasValue && homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupRate)
                ? Math.Max(0m, groupRate)
                : 0m;
            var weight = li.GetPricesIncludeTax(pricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m ? weightedRateSum / totalWeight : 0m;
    }

    private async Task<MerchelloStoreRuntimeSettings?> GetEffectiveRuntimeSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        return await storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        var runtime = await GetEffectiveRuntimeSettingsAsync(ct);
        return runtime?.Merchello ?? _settings;
    }

    private async Task<Address?> ResolveOriginTaxAddressAsync(
        Guid? defaultWarehouseId,
        MerchelloSettings effectiveSettings,
        CancellationToken ct,
        bool fallbackToDefaultCountry = true)
    {
        if (warehouseService != null)
        {
            if (defaultWarehouseId.HasValue && defaultWarehouseId.Value != Guid.Empty)
            {
                var defaultWarehouse = await warehouseService.GetWarehouseByIdAsync(defaultWarehouseId.Value, ct);
                if (!string.IsNullOrWhiteSpace(defaultWarehouse?.Address?.CountryCode))
                {
                    return defaultWarehouse.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(ct);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry != null)
            {
                return firstWithCountry.Address;
            }
        }

        if (fallbackToDefaultCountry && !string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry))
        {
            return new Address { CountryCode = effectiveSettings.DefaultShippingCountry };
        }

        return null;
    }

    private async Task<PaymentMethodSetting?> ResolvePaymentMethodFeeConfigAsync(
        string? providerAlias,
        string? methodAlias,
        CancellationToken ct)
    {
        if (paymentProviderManager == null || string.IsNullOrWhiteSpace(providerAlias))
        {
            return null;
        }

        var provider = await paymentProviderManager.GetProviderAsync(providerAlias.Trim(), requireEnabled: true, ct);
        if (provider?.Setting == null)
        {
            return null;
        }

        var effectiveMethodAlias = string.IsNullOrWhiteSpace(methodAlias)
            ? provider.Provider.GetAvailablePaymentMethods().FirstOrDefault()?.Alias
            : methodAlias.Trim();
        if (string.IsNullOrWhiteSpace(effectiveMethodAlias))
        {
            return null;
        }

        var setting = provider.Setting.MethodSettings.FirstOrDefault(ms =>
            ms.IsEnabled &&
            string.Equals(ms.MethodAlias, effectiveMethodAlias, StringComparison.OrdinalIgnoreCase));

        return setting is { FeeType: not PaymentFeeType.None, FeeAmount: > 0m } ? setting : null;
    }

    private decimal ComputePaymentFeeAmount(
        PaymentMethodSetting? feeConfig,
        decimal preFeePayableTotal,
        string currencyCode,
        decimal toStoreRate)
    {
        if (feeConfig == null || feeConfig.FeeType == PaymentFeeType.None || !feeConfig.FeeAmount.HasValue || feeConfig.FeeAmount.Value <= 0m)
        {
            return 0m;
        }

        if (preFeePayableTotal <= 0m)
        {
            return 0m;
        }

        return feeConfig.FeeType switch
        {
            PaymentFeeType.FixedAmount => currencyService.Round(feeConfig.FeeAmount.Value / toStoreRate, currencyCode),
            PaymentFeeType.Percentage => currencyService.Round(preFeePayableTotal * (feeConfig.FeeAmount.Value / 100m), currencyCode),
            _ => 0m
        };
    }

    private async Task ResolveLineItemTaxRatesAsync(
        List<LineItem> lineItems,
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken)
    {
        var taxableItems = lineItems
            .Where(li => li.TaxGroupId.HasValue &&
                         li.TaxGroupId.Value != Guid.Empty &&
                         li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        if (taxableItems.Count == 0)
        {
            return;
        }

        // Batch by distinct TaxGroupId (typically 1-3 per basket)
        var resolvedRates = new Dictionary<Guid, decimal>();
        foreach (var taxGroupId in taxableItems.Select(li => li.TaxGroupId!.Value).Distinct())
        {
            resolvedRates[taxGroupId] = await taxService!.GetApplicableRateAsync(
                taxGroupId, countryCode, stateCode, cancellationToken);
        }

        foreach (var item in taxableItems)
        {
            if (resolvedRates.TryGetValue(item.TaxGroupId!.Value, out var rate))
            {
                item.TaxRate = rate;
                item.IsTaxable = item.TaxGroupId.HasValue && item.TaxGroupId.Value != Guid.Empty;
            }
        }
    }

    private async Task<ShippingTaxConfigurationResult> ResolveShippingTaxConfigurationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken)
    {
        if (taxProviderManager == null)
        {
            return ShippingTaxConfigurationResult.NotTaxed();
        }

        return await taxProviderManager.GetShippingTaxConfigurationAsync(
            countryCode,
            stateCode,
            cancellationToken)
            ?? ShippingTaxConfigurationResult.NotTaxed();
    }

    private static Address BuildTaxAddressForBasket(Basket basket, string? countryCode, string? regionCode)
    {
        var source = basket.ShippingAddress;
        var effectiveCountryCode = !string.IsNullOrWhiteSpace(countryCode)
            ? countryCode.Trim()
            : source.CountryCode;
        var effectiveRegionCode = !string.IsNullOrWhiteSpace(regionCode)
            ? regionCode.Trim()
            : source.CountyState?.RegionCode;

        return new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = new CountyState
            {
                Name = source.CountyState?.Name,
                RegionCode = effectiveRegionCode
            },
            PostalCode = source.PostalCode,
            Country = source.Country,
            CountryCode = effectiveCountryCode,
            Email = source.Email,
            Phone = source.Phone
        };
    }

    private static void ApplyProviderLineResultsToLineItems(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        if (lineResults.Count == 0)
        {
            return;
        }

        var taxableLineItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var byIdItem))
            {
                lineItem = byIdItem;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var bySkuItems)
                     && bySkuItems.Count > 0)
            {
                lineItem = bySkuItems.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            // External tax providers (Stripe Tax, Avalara, TaxJar) return TaxRate = 0 on $0 upfront trial lines;
            // preserve the pre-resolved catalog tax rate so SubscriptionCheckoutHandler provisions recurring billing with accurate tax.
            var isZeroUpfrontTrialLine = lineItem.Amount == 0m &&
                Subscriptions.Extensions.SubscriptionLineItemExtensions.IsZeroUpfrontTrialLine(lineItem);
            if (!(isZeroUpfrontTrialLine && lineResult.TaxRate <= 0m && lineItem.TaxRate > 0m))
            {
                lineItem.TaxRate = lineResult.TaxRate;
                lineItem.IsTaxable = lineResult.IsTaxable;
            }
        }
    }

    private static bool TryGetProtectedDecimal(
        IDictionary<string, string> protectedData,
        string key,
        out decimal value)
    {
        if (protectedData.TryGetValue(key, out var raw) &&
            decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        value = 0m;
        return false;
    }

    private static string ComputeShippingContextSignature(Basket basket, string countryCode, string? stateCode)
    {
        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        var normalizedState = stateCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var normalizedPostal = basket.ShippingAddress?.PostalCode?.Trim().ToUpperInvariant() ?? string.Empty;

        var items = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .OrderBy(li => (int)li.LineItemType)
            .ThenBy(li => li.ProductId)
            .ThenBy(li => li.Sku ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(li => li.Quantity)
            .ThenBy(li => li.Amount)
            .Select(li => string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)li.LineItemType}:{(li.ProductId?.ToString("N") ?? string.Empty)}:{li.Sku}:{li.Quantity}:{li.Amount:F4}"));

        var raw = $"{normalizedCountry}|{normalizedState}|{normalizedPostal}|{string.Join(";", items)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private static void PersistRawShippingMetadata(
        Basket basket,
        Dictionary<string, string> protectedData,
        decimal rawShipping,
        decimal rawTaxableShipping,
        decimal adjustedShipping,
        string contextSignature,
        bool isExplicitSelection,
        bool isPending)
    {
        protectedData[Constants.ExtendedDataKeys.RawQuotedShippingAmount] = rawShipping.ToString("G29", CultureInfo.InvariantCulture);
        protectedData[Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount] = rawTaxableShipping.ToString("G29", CultureInfo.InvariantCulture);
        protectedData[Constants.ExtendedDataKeys.RawQuotedShippingAdjustedAmount] = adjustedShipping.ToString("G29", CultureInfo.InvariantCulture);
        protectedData[Constants.ExtendedDataKeys.RawQuotedShippingContextSignature] = contextSignature;
        protectedData[Constants.ExtendedDataKeys.RawQuotedShippingIsExplicitSelection] = isExplicitSelection ? "true" : "false";
        if (isPending)
        {
            protectedData[Constants.ExtendedDataKeys.IsShippingPending] = "true";
        }
        else
        {
            protectedData.Remove(Constants.ExtendedDataKeys.IsShippingPending);
        }

        if (basket.IsTaxExempt)
        {
            protectedData[Constants.ExtendedDataKeys.CalculatedTaxExempt] = "true";
        }
        else
        {
            protectedData.Remove(Constants.ExtendedDataKeys.CalculatedTaxExempt);
        }

        if (basket.EffectiveShippingTaxRate.HasValue)
        {
            protectedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] =
                basket.EffectiveShippingTaxRate.Value.ToString("G29", CultureInfo.InvariantCulture);
        }
        else
        {
            protectedData.Remove(Constants.ExtendedDataKeys.EffectiveShippingTaxRate);
        }
        if (basket.PaymentFeeTax > 0m)
        {
            protectedData[Constants.ExtendedDataKeys.PaymentFeeTax] = basket.PaymentFeeTax.ToString("G29", CultureInfo.InvariantCulture);
        }
        else
        {
            protectedData.Remove(Constants.ExtendedDataKeys.PaymentFeeTax);
        }
        basket.SetProtectedExtendedData(protectedData);
    }

    /// <summary>
    /// What the chosen delivery options cost when the basket was calculated, before any tax adjustment. Null when the
    /// delivery in the basket is only an estimate.
    /// </summary>
    internal static decimal? GetSelectedShipping(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        return bool.TryParse(protectedData.GetValueOrDefault(Constants.ExtendedDataKeys.RawQuotedShippingIsExplicitSelection), out var isExplicit) &&
               isExplicit &&
               TryGetProtectedDecimal(protectedData, Constants.ExtendedDataKeys.RawQuotedShippingAmount, out var shipping)
            ? shipping
            : null;
    }

    /// <summary>
    /// True when the basket was calculated with this payment method, so that its fee is in the total.
    /// </summary>
    internal static bool IsPaymentMethodSelected(Basket basket, string providerAlias, string methodAlias)
    {
        var protectedData = basket.GetProtectedExtendedData();
        return string.Equals(protectedData.GetValueOrDefault("SelectedPaymentProviderAlias"), providerAlias, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(protectedData.GetValueOrDefault("SelectedPaymentMethodAlias"), methodAlias, StringComparison.OrdinalIgnoreCase);
    }

    private static void ClearRawShippingMetadata(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        var removed = protectedData.Remove(Constants.ExtendedDataKeys.RawQuotedShippingAmount)
            | protectedData.Remove(Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount)
            | protectedData.Remove(Constants.ExtendedDataKeys.RawQuotedShippingAdjustedAmount)
            | protectedData.Remove(Constants.ExtendedDataKeys.RawQuotedShippingContextSignature)
            | protectedData.Remove(Constants.ExtendedDataKeys.RawQuotedShippingIsExplicitSelection)
            | protectedData.Remove(Constants.ExtendedDataKeys.IsShippingPending)
            | protectedData.Remove(Constants.ExtendedDataKeys.CalculatedTaxExempt)
            | protectedData.Remove(Constants.ExtendedDataKeys.EffectiveShippingTaxRate)
            | protectedData.Remove(Constants.ExtendedDataKeys.PaymentFeeTax)
            | protectedData.Remove(Constants.ExtendedDataKeys.OrderCurrencyTotals)
            | protectedData.Remove(Constants.ExtendedDataKeys.ShownPriceAdjustments)
            | protectedData.Remove(Constants.ExtendedDataKeys.ShippingCharges);
        if (removed)
        {
            basket.SetProtectedExtendedData(protectedData);
        }
    }
}
