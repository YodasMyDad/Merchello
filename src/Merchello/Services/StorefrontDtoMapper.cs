using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Warehouses.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Services;

public class StorefrontDtoMapper(
    ICurrencyService currencyService,
    ICurrencyConversionService currencyConversion,
    IOptions<MerchelloSettings>? settings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ISubscriptionRenewalQuoteService? renewalQuoteService = null) : IStorefrontDtoMapper
{
    public async Task PopulateRenewalShippingAsync(StorefrontBasketDto dto, Basket? basket, CancellationToken ct = default)
    {
        if (renewalQuoteService == null || basket == null || !dto.Items.Any(i => i.IsSubscription))
        {
            return;
        }

        var quotesByLineId = await renewalQuoteService.QuoteBasketAsync(basket, session: null, groups: [], ct);
        foreach (var item in dto.Items)
        {
            item.RenewalShipping = quotesByLineId.GetValueOrDefault(item.Id)?.FirstOrDefault()?.Shipping?.Mode.ToString();
        }
    }

    private int GetStoreCurrencyDecimalPlaces(string? storeCurrencyCode = null)
    {
        var code = !string.IsNullOrWhiteSpace(storeCurrencyCode)
            ? storeCurrencyCode
            : storeSettingsService?.GetCachedOrReadRuntimeSettings().Merchello.StoreCurrencyCode
              ?? settings?.Value.StoreCurrencyCode
              ?? "USD";
        return currencyService.GetDecimalPlaces(code);
    }

    public BasketOperationResultDto MapBasketOperationResult(
        bool success,
        string? message,
        Basket? basket,
        string storeCurrencySymbol,
        StorefrontDisplayContext? displayContext = null)
    {
        var total = basket?.Total ?? 0m;
        var storeDecimals = GetStoreCurrencyDecimalPlaces(displayContext?.StoreCurrencyCode);
        var formattedTotal = currencyConversion.Format(total, storeCurrencySymbol, storeDecimals);
        var (displayTotal, formattedDisplayTotal, displayCurrencyCode, displayCurrencySymbol) =
            ResolveDisplaySummaryTotal(basket, total, formattedTotal, storeCurrencySymbol, displayContext);

        return new BasketOperationResultDto
        {
            Success = success,
            Message = message,
            ItemCount = basket?.GetStorefrontItemCount() ?? 0,
            Total = total,
            FormattedTotal = formattedTotal,
            DisplayTotal = displayTotal,
            FormattedDisplayTotal = formattedDisplayTotal,
            DisplayCurrencyCode = displayCurrencyCode,
            DisplayCurrencySymbol = displayCurrencySymbol
        };
    }

    public BasketCountDto MapBasketCount(
        Basket? basket,
        string storeCurrencySymbol,
        StorefrontDisplayContext? displayContext = null)
    {
        var total = basket?.Total ?? 0m;
        var storeDecimals = GetStoreCurrencyDecimalPlaces(displayContext?.StoreCurrencyCode);
        var formattedTotal = currencyConversion.Format(total, storeCurrencySymbol, storeDecimals);
        var (displayTotal, formattedDisplayTotal, displayCurrencyCode, displayCurrencySymbol) =
            ResolveDisplaySummaryTotal(basket, total, formattedTotal, storeCurrencySymbol, displayContext);

        return new BasketCountDto
        {
            ItemCount = basket?.GetStorefrontItemCount() ?? 0,
            Total = total,
            FormattedTotal = formattedTotal,
            DisplayTotal = displayTotal,
            FormattedDisplayTotal = formattedDisplayTotal,
            DisplayCurrencyCode = displayCurrencyCode,
            DisplayCurrencySymbol = displayCurrencySymbol
        };
    }

    private (decimal DisplayTotal, string FormattedDisplayTotal, string? DisplayCurrencyCode, string DisplayCurrencySymbol)
        ResolveDisplaySummaryTotal(
            Basket? basket,
            decimal storeTotal,
            string formattedStoreTotal,
            string storeCurrencySymbol,
            StorefrontDisplayContext? displayContext)
    {
        if (displayContext == null)
        {
            return (storeTotal, formattedStoreTotal, null, storeCurrencySymbol);
        }

        decimal displayTotal = 0m;
        if (basket != null && basket.LineItems.Count > 0)
        {
            var effectiveContext = displayContext.ShippingTaxRate.HasValue
                ? displayContext
                : displayContext with { ShippingTaxRate = basket.EffectiveShippingTaxRate };
            displayTotal = basket.GetDisplayAmounts(effectiveContext, currencyService).Total;
        }

        var formattedDisplayTotal = currencyConversion.Format(
            displayTotal,
            displayContext.CurrencySymbol,
            displayContext.DecimalPlaces);

        return (displayTotal, formattedDisplayTotal, displayContext.CurrencyCode, displayContext.CurrencySymbol);
    }

    public StorefrontBasketDto MapBasket(
        Basket? basket,
        StorefrontDisplayContext displayContext,
        string storeCurrencySymbol,
        BasketLocationAvailability? availability = null) =>
        MapBasket(basket, displayContext, storeCurrencySymbol, availability, isTaxExempt: null);

    public StorefrontBasketDto MapBasket(
        Basket? basket,
        StorefrontDisplayContext displayContext,
        string storeCurrencySymbol,
        BasketLocationAvailability? availability,
        bool? isTaxExempt)
    {
        var symbol = displayContext.CurrencySymbol;
        if (basket == null || basket.LineItems.Count == 0)
        {
            return new StorefrontBasketDto
            {
                IsEmpty = true,
                CurrencySymbol = storeCurrencySymbol,
                DisplayCurrencyCode = displayContext.CurrencyCode,
                DisplayCurrencySymbol = symbol,
                ExchangeRate = displayContext.ExchangeRate,
                DisplayPricesIncTax = displayContext.DisplayPricesIncTax,
                IsTaxEstimated = false,
                AllItemsAvailable = true
            };
        }

        // Honor Market/PriceList PricesIncludeTax overrides and B2B tax exemption identically to CheckoutDtoMapper
        var protectedData = basket.GetProtectedExtendedData();
        var parsedExempt = false;
        var hasExplicitExempt = protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
                                bool.TryParse(rawExempt, out parsedExempt);
        var isTaxExemptBasket = isTaxExempt
            ?? (hasExplicitExempt
                ? parsedExempt
                : basket.IsTaxExempt || (basket.Tax == 0m &&
                                         basket.AdjustedSubTotal > 0m &&
                                         basket.LineItems.Any(li =>
                                             li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                                             li.IsTaxable && li.TaxRate > 0m)));

        var effectiveCatalogPricesIncludeTax = basket.GetPricesIncludeTax(displayContext.CatalogPricesIncludeTax);

        var effectiveContext = displayContext with
        {
            CatalogPricesIncludeTax = effectiveCatalogPricesIncludeTax,
            DisplayPricesIncTax = isTaxExemptBasket && !effectiveCatalogPricesIncludeTax
                ? false
                : displayContext.DisplayPricesIncTax,
            IsShippingTaxable = isTaxExemptBasket ? false : displayContext.IsShippingTaxable,
            ShippingTaxRate = isTaxExemptBasket
                ? 0m
                : (displayContext.ShippingTaxRate ?? basket.EffectiveShippingTaxRate)
        };
        var previousIsTaxExempt = basket.IsTaxExempt;
        if (isTaxExempt.HasValue)
        {
            basket.IsTaxExempt = isTaxExempt.Value;
        }
        DisplayAmounts displayAmounts;
        try
        {
            displayAmounts = basket.GetDisplayAmounts(effectiveContext, currencyService);
        }
        finally
        {
            if (isTaxExempt.HasValue)
            {
                basket.IsTaxExempt = previousIsTaxExempt;
            }
        }
        var displayDecimals = displayContext.DecimalPlaces;
        var storeDecimals = GetStoreCurrencyDecimalPlaces(displayContext.StoreCurrencyCode);
        var productLines = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        var totalProductStoreAmount = productLines.Sum(li => li.Amount * li.Quantity);
        var orderLevelTaxRatePercent = totalProductStoreAmount > 0m
            ? productLines.Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0m)
                .Sum(li => li.Amount * li.Quantity * li.TaxRate) / totalProductStoreAmount
            : 0m;
        var effectivePaymentFeeTaxRate = basket.PaymentFee is > 0m
            ? (basket.ResolvePaymentFeeTax() / basket.PaymentFee.Value) * 100m
            : 0m;

        var appliedDiscountEntries = new List<(Guid GroupKey, Guid Id, string Name, string? Code, decimal Amount, bool IsAutomatic)>();

        var availabilityByLineId = availability?.Items.ToDictionary(i => i.LineItemId)
            ?? [];

        var items = basket.LineItems.Select(li =>
        {
            var lineContext = effectiveContext.ForLine(li, basket, isTaxExemptBasket);
            var storeUnitPrice = li.ToContainerAmount(li.Amount, lineContext.CatalogPricesIncludeTax, currencyService, displayContext.StoreCurrencyCode);
            var storeLineTotal = li.ToContainerAmount(li.Amount * li.Quantity, lineContext.CatalogPricesIncludeTax, currencyService, displayContext.StoreCurrencyCode);
            decimal displayUnitPrice;
            decimal displayLineTotal;
            decimal displayUnitPriceWithAddons;
            decimal displayLineTotalWithAddons;

            if (li.LineItemType == LineItemType.Discount)
            {
                var parentId = li.GetParentLineItemId();
                var linkedItem = parentId.HasValue
                    ? productLines.FirstOrDefault(p => p.Id == parentId.Value)
                    : !string.IsNullOrEmpty(li.DependantLineItemSku)
                        ? productLines.FirstOrDefault(p => string.Equals(p.Sku, li.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                        : null;

                var resolvedStoreDiscount = li.ToContainerDiscountAmount(
                    DisplayCurrencyExtensions.ResolveDiscountAmount(li, linkedItem, basket.SubTotal),
                    linkedItem,
                    effectiveContext.ForLine(linkedItem, basket, isTaxExemptBasket).CatalogPricesIncludeTax);
                storeLineTotal = -currencyService.Round(resolvedStoreDiscount, displayContext.StoreCurrencyCode);
                storeUnitPrice = li.Quantity > 0
                    ? -currencyService.Round(resolvedStoreDiscount / li.Quantity, displayContext.StoreCurrencyCode)
                    : storeLineTotal;

                decimal? applicableTaxRate;
                if (li.IsShippingDiscount())
                {
                    applicableTaxRate = effectiveContext.IsShippingTaxable && effectiveContext.ShippingTaxRate is > 0m
                        ? effectiveContext.ShippingTaxRate
                        : null;
                }
                else if (li.IsPaymentFeeDiscount())
                {
                    applicableTaxRate = effectivePaymentFeeTaxRate > 0m ? effectivePaymentFeeTaxRate : null;
                }
                else if (linkedItem != null)
                {
                    applicableTaxRate = linkedItem is { IsTaxable: true, TaxRate: > 0m } && linkedItem.LineItemType != LineItemType.GiftCard
                        ? linkedItem.TaxRate
                        : null;
                }
                else
                {
                    applicableTaxRate = orderLevelTaxRatePercent > 0m ? orderLevelTaxRatePercent : null;
                }

                var displayDiscountAbs = li.GetDisplayDiscountTotal(
                    basket, effectiveContext.ForLine(linkedItem, basket, isTaxExemptBasket), currencyService, applicableTaxRate, linkedItem);
                displayLineTotal = -displayDiscountAbs;
                displayUnitPrice = li.Quantity > 0
                    ? -currencyService.Round(displayDiscountAbs / li.Quantity, displayContext.CurrencyCode)
                    : displayLineTotal;
                displayUnitPriceWithAddons = displayUnitPrice;
                displayLineTotalWithAddons = displayLineTotal;

                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj);
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var discountCodeObj);
                var hasPromotionalId = Guid.TryParse(discountIdObj.UnwrapJsonElement()?.ToString(), out var discountId)
                    && discountId != Guid.Empty;
                var parsedDiscountId = hasPromotionalId ? discountId : li.Id;
                var parsedDiscountCode = discountCodeObj.UnwrapJsonElement()?.ToString();
                appliedDiscountEntries.Add((
                    parsedDiscountId,
                    parsedDiscountId,
                    li.Name ?? "Discount",
                    string.IsNullOrWhiteSpace(parsedDiscountCode) ? null : parsedDiscountCode,
                    displayDiscountAbs,
                    !hasPromotionalId || string.IsNullOrWhiteSpace(parsedDiscountCode)));
            }
            else
            {
                displayUnitPrice = li.GetDisplayLineItemUnitPrice(lineContext, currencyService);
                displayLineTotal = li.GetDisplayLineItemTotal(lineContext, currencyService);
                displayUnitPriceWithAddons = li.GetDisplayLineItemUnitPriceWithAddons(
                    basket.LineItems,
                    lineContext,
                    currencyService);
                displayLineTotalWithAddons = li.GetDisplayLineItemTotalWithAddons(
                    basket.LineItems,
                    lineContext,
                    currencyService);
            }

            var autoAddRuleId = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.AutoAddedByUpsellRule, out var autoAddObj) &&
                                Guid.TryParse(autoAddObj.UnwrapJsonElement()?.ToString(), out var parsedAutoAddId) &&
                                parsedAutoAddId != Guid.Empty
                ? parsedAutoAddId
                : (Guid?)null;

            var customProps = li.GetCustomProperties();
            var isSubscription = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var isSubObj) &&
                                 string.Equals(isSubObj.UnwrapJsonElement()?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
            var subInterval = isSubscription && li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingInterval, out var subIntObj)
                ? subIntObj.UnwrapJsonElement()?.ToString()
                : null;
            int? subIntervalCount = isSubscription &&
                                    li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount, out var subCntObj) &&
                                    int.TryParse(subCntObj.UnwrapJsonElement()?.ToString(), out var parsedSubCnt)
                ? parsedSubCnt
                : null;
            int? subTrialDays = isSubscription &&
                                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTrialDays, out var subTrialObj) &&
                                int.TryParse(subTrialObj.UnwrapJsonElement()?.ToString(), out var parsedTrialDays) &&
                                parsedTrialDays > 0
                ? parsedTrialDays
                : null;

            var sellingPlanId = isSubscription ? li.GetSellingPlanId() : null;
            var sellingPlanName = isSubscription ? li.GetSellingPlanName() : null;
            var isZeroUpfrontTrial = isSubscription && li.IsZeroUpfrontTrialLine();
            decimal? displayRecurringUnitPrice = null;
            decimal? displayRecurringLineTotal = null;
            if (isSubscription && li.GetSubscriptionRecurringUnitAmount() is decimal recurringStoreUnit)
            {
                var hasPresentmentRecurring = DisplayCurrencyExtensions.HasMatchingPresentmentOverride(li, effectiveContext.CurrencyCode) &&
                                              li.GetSubscriptionRecurringPresentmentUnitAmount().HasValue;
                var rawDisplayRecurring = hasPresentmentRecurring
                    ? li.GetSubscriptionRecurringPresentmentUnitAmount()!.Value
                    : recurringStoreUnit * effectiveContext.ExchangeRate;
                rawDisplayRecurring = li.ToContainerAmount(rawDisplayRecurring * li.GetDestinationTaxFactor(), lineContext.CatalogPricesIncludeTax);
                if (lineContext.DisplayPricesIncTax && !lineContext.CatalogPricesIncludeTax && li.IsTaxable && li.TaxRate > 0m)
                {
                    rawDisplayRecurring *= 1m + (li.TaxRate / 100m);
                }
                else if (!lineContext.DisplayPricesIncTax && lineContext.CatalogPricesIncludeTax && li.IsTaxable && li.TaxRate > 0m)
                {
                    rawDisplayRecurring /= 1m + (li.TaxRate / 100m);
                }

                displayRecurringUnitPrice = currencyService.Round(rawDisplayRecurring, effectiveContext.CurrencyCode);
                displayRecurringLineTotal = currencyService.Round(displayRecurringUnitPrice.Value * li.Quantity, effectiveContext.CurrencyCode);
            }

            availabilityByLineId.TryGetValue(li.Id, out var lineAvail);
            var isBackorder = lineAvail?.IsBackorder ?? li.GetIsBackorder();
            var isPreOrder = lineAvail?.IsPreOrder ?? li.GetIsPreOrder();
            var expectedReleaseUtc = lineAvail?.ExpectedReleaseDateUtc ?? li.GetExpectedReleaseDateUtc();

            return new StorefrontLineItemDto
            {
                Id = li.Id,
                Sku = li.Sku ?? "",
                Name = li.Name ?? "",
                ProductRootName = li.GetProductRootName(),
                SelectedOptions = li.GetSelectedOptions()
                    .Select(o => new SelectedOptionDto
                    {
                        OptionName = o.OptionName,
                        ValueName = o.ValueName
                    }).ToList(),
                Quantity = li.Quantity,
                UnitPrice = storeUnitPrice,
                LineTotal = storeLineTotal,
                FormattedUnitPrice = currencyConversion.Format(storeUnitPrice, storeCurrencySymbol, storeDecimals),
                FormattedLineTotal = currencyConversion.Format(storeLineTotal, storeCurrencySymbol, storeDecimals),
                DisplayUnitPrice = displayUnitPrice,
                DisplayLineTotal = displayLineTotal,
                FormattedDisplayUnitPrice = currencyConversion.Format(displayUnitPrice, symbol, displayDecimals),
                FormattedDisplayLineTotal = currencyConversion.Format(displayLineTotal, symbol, displayDecimals),
                DisplayUnitPriceWithAddons = displayUnitPriceWithAddons,
                DisplayLineTotalWithAddons = displayLineTotalWithAddons,
                FormattedDisplayUnitPriceWithAddons = currencyConversion.Format(displayUnitPriceWithAddons, symbol, displayDecimals),
                FormattedDisplayLineTotalWithAddons = currencyConversion.Format(displayLineTotalWithAddons, symbol, displayDecimals),
                TaxRate = li.TaxRate,
                IsTaxable = li.IsTaxable,
                LineItemType = li.LineItemType.ToString(),
                DependentLineItemSku = li.DependantLineItemSku,
                ParentLineItemId = li.GetParentLineItemId()?.ToString(),
                IsAutoAdded = autoAddRuleId.HasValue,
                AutoAddedByUpsellRuleId = autoAddRuleId,
                AutoAddedForProductName = AutoAddedUnits.GetTriggerProductName(basket.LineItems, li),
                CustomProperties = customProps.Count > 0 ? customProps : null,
                IsSubscription = isSubscription,
                SubscriptionBillingInterval = subInterval,
                SubscriptionBillingIntervalCount = subIntervalCount,
                SubscriptionTrialDays = subTrialDays,
                SellingPlanId = sellingPlanId,
                SellingPlanName = sellingPlanName,
                IsZeroUpfrontTrial = isZeroUpfrontTrial,
                DisplayRecurringUnitPrice = displayRecurringUnitPrice,
                FormattedDisplayRecurringUnitPrice = displayRecurringUnitPrice.HasValue
                    ? currencyConversion.Format(displayRecurringUnitPrice.Value, symbol, displayDecimals)
                    : null,
                DisplayRecurringLineTotal = displayRecurringLineTotal,
                FormattedDisplayRecurringLineTotal = displayRecurringLineTotal.HasValue
                    ? currencyConversion.Format(displayRecurringLineTotal.Value, symbol, displayDecimals)
                    : null,
                IsBackorder = isBackorder,
                IsPreOrder = isPreOrder,
                ExpectedReleaseDateUtc = expectedReleaseUtc
            };
        }).ToList();

        var itemAvailability = availability?.Items.ToDictionary(
            i => i.LineItemId.ToString(),
            i => new BasketItemAvailabilityDto
            {
                CanShipToLocation = i.CanShipToLocation,
                HasStock = i.HasStock,
                Message = i.StatusMessage,
                IsBackorder = i.IsBackorder,
                IsPreOrder = i.IsPreOrder,
                ExpectedReleaseDateUtc = i.ExpectedReleaseDateUtc
            }) ?? [];

        var appliedDiscounts = appliedDiscountEntries
            .GroupBy(d => d.GroupKey)
            .Select(group =>
            {
                var first = group.First();
                var totalAmount = currencyService.Round(group.Sum(x => x.Amount), displayContext.CurrencyCode);
                return new AppliedDiscountDto
                {
                    Id = first.Id,
                    Name = first.Name,
                    Code = first.Code,
                    Amount = totalAmount,
                    FormattedAmount = currencyConversion.Format(totalAmount, symbol, displayDecimals),
                    IsAutomatic = first.IsAutomatic
                };
            })
            .ToList();

        return new StorefrontBasketDto
        {
            Items = items,
            AppliedDiscounts = appliedDiscounts,
            SubTotal = basket.SubTotal,
            Discount = basket.Discount,
            Tax = basket.Tax,
            Shipping = basket.Shipping,
            IsShippingPending = basket.IsShippingPending(),
            Total = basket.Total,
            IsTaxEstimated = basket.IsTaxEstimated,
            TaxEstimationReason = basket.TaxEstimationReason,
            FormattedSubTotal = currencyConversion.Format(basket.SubTotal, storeCurrencySymbol, storeDecimals),
            FormattedDiscount = currencyConversion.Format(basket.Discount, storeCurrencySymbol, storeDecimals),
            FormattedTax = currencyConversion.Format(basket.Tax, storeCurrencySymbol, storeDecimals),
            FormattedTotal = currencyConversion.Format(basket.Total, storeCurrencySymbol, storeDecimals),
            CurrencySymbol = storeCurrencySymbol,
            DisplaySubTotal = displayAmounts.SubTotal,
            DisplayDiscount = displayAmounts.Discount,
            DisplayTax = displayAmounts.Tax,
            DisplayShipping = displayAmounts.Shipping,
            DisplayTotal = displayAmounts.Total,
            FormattedDisplaySubTotal = currencyConversion.Format(displayAmounts.SubTotal, symbol, displayDecimals),
            FormattedDisplayDiscount = currencyConversion.Format(displayAmounts.Discount, symbol, displayDecimals),
            FormattedDisplayTax = currencyConversion.Format(displayAmounts.Tax, symbol, displayDecimals),
            FormattedDisplayShipping = currencyConversion.Format(displayAmounts.Shipping, symbol, displayDecimals),
            FormattedDisplayTotal = currencyConversion.Format(displayAmounts.Total, symbol, displayDecimals),
            DisplayCurrencyCode = displayContext.CurrencyCode,
            DisplayCurrencySymbol = symbol,
            ExchangeRate = displayContext.ExchangeRate,
            DisplayPricesIncTax = displayAmounts.DisplayPricesIncTax,
            TaxInclusiveDisplaySubTotal = displayAmounts.TaxInclusiveSubTotal,
            FormattedTaxInclusiveDisplaySubTotal = currencyConversion.Format(displayAmounts.TaxInclusiveSubTotal, symbol, displayDecimals),
            TaxInclusiveDisplayShipping = displayAmounts.TaxInclusiveShipping,
            FormattedTaxInclusiveDisplayShipping = currencyConversion.Format(displayAmounts.TaxInclusiveShipping, symbol, displayDecimals),
            TaxInclusiveDisplayDiscount = displayAmounts.TaxInclusiveDiscount,
            FormattedTaxInclusiveDisplayDiscount = currencyConversion.Format(displayAmounts.TaxInclusiveDiscount, symbol, displayDecimals),
            TaxIncludedMessage = displayAmounts.TaxIncludedMessage,
            ItemCount = basket.GetStorefrontItemCount(),
            IsEmpty = false,
            AllItemsAvailable = availability?.AllItemsAvailable ?? true,
            ItemAvailability = itemAvailability
        };
    }

    public ShippingCountriesDto MapShippingCountries(
        IReadOnlyCollection<CountryAvailability> countries,
        ShippingLocation currentLocation,
        StorefrontCurrency currency)
    {
        return new ShippingCountriesDto
        {
            Countries = countries.Select(c => new CountryDto
            {
                Code = c.Code,
                Name = c.Name
            }).ToList(),
            Current = new CountryDto
            {
                Code = currentLocation.CountryCode,
                Name = currentLocation.CountryName
            },
            CurrentRegionCode = currentLocation.RegionCode,
            CurrentRegionName = currentLocation.RegionName,
            Currency = MapCurrency(currency)
        };
    }

    public StorefrontCurrencyDto MapCurrency(StorefrontCurrency currency)
    {
        return new StorefrontCurrencyDto
        {
            CurrencyCode = currency.CurrencyCode,
            CurrencySymbol = currency.CurrencySymbol,
            DecimalPlaces = currency.DecimalPlaces
        };
    }

    public SetCountryResultDto MapSetCountryResult(CountryAvailability country, StorefrontCurrency currency)
    {
        return new SetCountryResultDto
        {
            CountryCode = country.Code,
            CountryName = country.Name,
            CurrencyCode = currency.CurrencyCode,
            CurrencySymbol = currency.CurrencySymbol
        };
    }

    public List<RegionDto> MapRegions(string countryCode, IReadOnlyCollection<RegionAvailability> regions)
    {
        return regions.Select(r => new RegionDto
        {
            CountryCode = countryCode,
            RegionCode = r.RegionCode,
            Name = r.Name
        }).ToList();
    }

    public StorefrontContextDto MapStorefrontContext(
        ShippingLocation currentLocation,
        StorefrontCurrency currency,
        Basket? basket,
        string storeCurrencySymbol,
        StorefrontDisplayContext? displayContext = null,
        bool isLoggedIn = false,
        string? memberEmail = null)
    {
        return new StorefrontContextDto
        {
            Country = new CountryDto
            {
                Code = currentLocation.CountryCode,
                Name = currentLocation.CountryName
            },
            RegionCode = currentLocation.RegionCode,
            RegionName = currentLocation.RegionName,
            Currency = MapCurrency(currency),
            Basket = MapBasketCount(basket, storeCurrencySymbol, displayContext),
            DisplayPricesIncTax = displayContext?.DisplayPricesIncTax ?? false,
            IsLoggedIn = isLoggedIn,
            MemberEmail = memberEmail
        };
    }

    public ProductAvailabilityDto MapProductAvailability(ProductLocationAvailability availability)
    {
        return new ProductAvailabilityDto
        {
            CanShipToLocation = availability.CanShipToLocation,
            HasStock = availability.HasStock,
            AvailableStock = availability.AvailableStock,
            Message = availability.StatusMessage,
            ShowStockLevels = availability.ShowStockLevels,
            IsBackorder = availability.IsBackorder,
            IsPreOrder = availability.IsPreOrder,
            ExpectedReleaseDateUtc = availability.ExpectedReleaseDateUtc,
            AllowBackorder = availability.AllowBackorder,
            MaxOrderableQuantity = availability.MaxOrderableQuantity
        };
    }

    public BasketAvailabilityDto MapBasketAvailability(BasketLocationAvailability availability)
    {
        return new BasketAvailabilityDto
        {
            AllItemsAvailable = availability.AllItemsAvailable,
            Items = availability.Items.Select(item => new BasketItemAvailabilityDetailDto
            {
                LineItemId = item.LineItemId,
                ProductId = item.ProductId,
                CanShipToLocation = item.CanShipToLocation,
                HasStock = item.HasStock,
                Message = item.StatusMessage,
                IsBackorder = item.IsBackorder,
                IsPreOrder = item.IsPreOrder,
                ExpectedReleaseDateUtc = item.ExpectedReleaseDateUtc
            }).ToList()
        };
    }

    public EstimatedShippingDto MapEstimatedShippingFailure(string? message)
    {
        return new EstimatedShippingDto
        {
            Success = false,
            Message = message
        };
    }

    public EstimatedShippingDto MapEstimatedShippingSuccess(
        GetEstimatedShippingResult result,
        Basket basket,
        StorefrontDisplayContext displayContext,
        string storeCurrencySymbol)
    {
        var symbol = displayContext.CurrencySymbol;
        var displayDecimals = displayContext.DecimalPlaces;
        var storeDecimals = GetStoreCurrencyDecimalPlaces(displayContext.StoreCurrencyCode);
        var displayAmounts = basket.GetDisplayAmounts(displayContext, currencyService);
        var displayEstimatedShipping = currencyConversion.Convert(
            result.EstimatedShipping,
            displayContext.ExchangeRate,
            displayContext.CurrencyCode);

        return new EstimatedShippingDto
        {
            Success = true,
            EstimatedShipping = result.EstimatedShipping,
            FormattedEstimatedShipping = currencyConversion.Format(result.EstimatedShipping, storeCurrencySymbol, storeDecimals),
            DisplayEstimatedShipping = displayEstimatedShipping,
            FormattedDisplayEstimatedShipping = currencyConversion.Format(displayEstimatedShipping, symbol, displayDecimals),
            DisplayTotal = displayAmounts.Total,
            FormattedDisplayTotal = currencyConversion.Format(displayAmounts.Total, symbol, displayDecimals),
            DisplayTax = displayAmounts.Tax,
            FormattedDisplayTax = currencyConversion.Format(displayAmounts.Tax, symbol, displayDecimals),
            DisplayPricesIncTax = displayAmounts.DisplayPricesIncTax,
            TaxInclusiveDisplaySubTotal = displayAmounts.TaxInclusiveSubTotal,
            FormattedTaxInclusiveDisplaySubTotal = currencyConversion.Format(displayAmounts.TaxInclusiveSubTotal, symbol, displayDecimals),
            TaxInclusiveDisplayShipping = displayAmounts.TaxInclusiveShipping,
            FormattedTaxInclusiveDisplayShipping = currencyConversion.Format(displayAmounts.TaxInclusiveShipping, symbol, displayDecimals),
            TaxInclusiveDisplayDiscount = displayAmounts.TaxInclusiveDiscount,
            FormattedTaxInclusiveDisplayDiscount = currencyConversion.Format(displayAmounts.TaxInclusiveDiscount, symbol, displayDecimals),
            TaxIncludedMessage = displayAmounts.TaxIncludedMessage,
            GroupCount = result.GroupCount
        };
    }
}
