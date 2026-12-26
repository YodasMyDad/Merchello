using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Upsells.Services;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

public class CheckoutDtoMapper(
    IStorefrontContextService storefrontContext,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> merchelloSettings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductService? productService = null,
    IPublishedMediaCache? mediaCache = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null,
    ICheckoutService? checkoutService = null,
    ICheckoutSessionService? checkoutSessionService = null,
    ISubscriptionRenewalQuoteService? renewalQuoteService = null) : ICheckoutDtoMapper
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;

    public async Task<CheckoutBasketDto> MapBasketToDtoWithCurrencyAsync(Basket basket, CancellationToken ct = default)
    {
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        return await MapBasketToDtoAsync(basket, displayContext, ct);
    }

    public async Task<CheckoutBasketDto> MapBasketToDtoAsync(
        Basket basket,
        StorefrontDisplayContext displayContext,
        CancellationToken ct = default)
    {
        var dto = MapBasketToDto(basket, displayContext);
        await PopulateLineItemImagesAsync(dto.LineItems, ct);
        await PopulateRenewalTotalsAsync(basket, dto.LineItems, ct);
        if (checkoutSessionService != null && QuotedBasket.GetTerms(basket)?.Payable is { } payable)
        {
            await checkoutSessionService.SaveQuoteTotalShownAsync(basket.Id, payable.Total, ct);
        }

        // Enrich checkout line items with live backorder / pre-order disclosure before payment
        if (basket.LineItems.Any(li => li.ProductId.HasValue))
        {
            var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : null;
            var regionCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountyState?.RegionCode)
                ? basket.ShippingAddress.CountyState.RegionCode
                : null;

            var availability = await storefrontContext.GetBasketAvailabilityAsync(
                basket.LineItems,
                countryCode,
                regionCode,
                ct);

            if (availability?.Items is { Count: > 0 })
            {
                var availByLineId = availability.Items.ToDictionary(i => i.LineItemId);
                foreach (var lineDto in dto.LineItems)
                {
                    if (availByLineId.TryGetValue(lineDto.Id, out var itemAvail))
                    {
                        lineDto.IsBackorder = itemAvail.IsBackorder || lineDto.IsBackorder;
                        lineDto.IsPreOrder = itemAvail.IsPreOrder || lineDto.IsPreOrder;
                        lineDto.ExpectedReleaseDateUtc ??= itemAvail.ExpectedReleaseDateUtc;
                    }
                }
            }
        }

        return dto;
    }

    /// <summary>
    /// Shows what each renewal charges in full, so that the shopper agrees to the amount that is billed.
    /// </summary>
    private async Task PopulateRenewalTotalsAsync(
        Basket basket,
        IReadOnlyCollection<CheckoutLineItemDto> lineItems,
        CancellationToken ct)
    {
        if (renewalQuoteService == null || !lineItems.Any(li => li.IsSubscription))
        {
            return;
        }

        var session = checkoutSessionService == null ? null : await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var groups = checkoutService == null || session is not { SelectedShippingOptions.Count: > 0 }
            ? []
            : (await checkoutService.GetOrderGroupsAsync(
                new GetOrderGroupsParameters { Basket = basket, Session = session },
                ct)).Groups;
        var quotesByLineId = await renewalQuoteService.QuoteBasketAsync(basket, session, groups, ct);
        foreach (var line in lineItems)
        {
            if (!quotesByLineId.TryGetValue(line.Id, out var quotes) || quotes.Count == 0)
            {
                continue;
            }

            line.RenewalShipping = quotes[0].Shipping?.Mode.ToString();
            line.RenewalPlanPriceProviders = quotes[0].PlanPriceProviders;
            if (quotes.Any(q => !q.IsShippingKnown))
            {
                continue;
            }

            var currency = currencyService.GetCurrency(quotes[0].CurrencyCode);
            var shipping = quotes.Sum(q => q.Shipping?.Amount ?? 0m);
            line.RenewalTotal = quotes.Sum(q => q.RenewalTotal);
            line.FormattedRenewalTotal =
                currencyService.FormatWithSymbol(line.RenewalTotal.Value, currency.Symbol, currency.DecimalPlaces);
            line.FormattedRenewalShipping = shipping > 0m
                ? currencyService.FormatWithSymbol(shipping, currency.Symbol, currency.DecimalPlaces)
                : null;
        }
    }

    public async Task PopulateLineItemImagesAsync(
        IEnumerable<CheckoutLineItemDto> lineItems,
        CancellationToken ct = default)
    {
        var itemList = lineItems as IList<CheckoutLineItemDto> ?? lineItems.ToList();
        if (itemList.Count == 0)
        {
            return;
        }

        // First normalize any explicit ImageUrl already present (e.g. an Umbraco Media GUID in ExtendedData)
        foreach (var item in itemList)
        {
            if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                item.ImageUrl = StorefrontMediaUrlResolver.Resolve(
                    item.ImageUrl,
                    mediaCache,
                    mediaService,
                    mediaUrlGenerators,
                    width: 240,
                    height: 240);
            }
        }

        if (productService == null)
        {
            return;
        }

        var missingProductIds = itemList
            .Where(item => string.IsNullOrWhiteSpace(item.ImageUrl) &&
                           item.ProductId is Guid pid &&
                           pid != Guid.Empty)
            .Select(item => item.ProductId!.Value)
            .Distinct()
            .ToList();

        if (missingProductIds.Count == 0)
        {
            return;
        }

        var imagesByProductId = await productService.GetProductImagesAsync(missingProductIds, ct);
        if (imagesByProductId == null || imagesByProductId.Count == 0)
        {
            return;
        }

        foreach (var item in itemList)
        {
            if (string.IsNullOrWhiteSpace(item.ImageUrl) &&
                item.ProductId is Guid productId &&
                imagesByProductId.TryGetValue(productId, out var rawImage))
            {
                item.ImageUrl = StorefrontMediaUrlResolver.Resolve(
                    rawImage,
                    mediaCache,
                    mediaService,
                    mediaUrlGenerators,
                    width: 240,
                    height: 240);
            }
        }
    }

    public CheckoutBasketDto MapBasketToDto(Basket basket, StorefrontDisplayContext displayContext)
    {
        var effectiveStoreCurrencyCode = !string.IsNullOrWhiteSpace(displayContext.StoreCurrencyCode)
            ? displayContext.StoreCurrencyCode
            : ResolveStoreCurrencyCodeFallback();
        var storeCurrencyInfo = currencyService.GetCurrency(effectiveStoreCurrencyCode);
        var storeCurrencySymbol = storeCurrencyInfo.Symbol;
        var storeDecimalPlaces = storeCurrencyInfo.DecimalPlaces;
        var displayCurrencyCode = displayContext.CurrencyCode;
        var displayCurrencySymbol = displayContext.CurrencySymbol;
        var displayDecimalPlaces = displayContext.DecimalPlaces;
        var exchangeRate = displayContext.ExchangeRate;

        // Honor Market-level PricesIncludeTax override and B2B tax exemption across all line items, add-ons, and discounts
        var protectedData = basket.GetProtectedExtendedData();
        var parsedExempt = false;
        var hasExplicitExempt = protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
                                bool.TryParse(rawExempt, out parsedExempt);
        var isTaxExemptBasket = hasExplicitExempt
            ? parsedExempt
            : basket.IsTaxExempt || (basket.Tax == 0m &&
                                     basket.AdjustedSubTotal > 0m &&
                                     basket.LineItems.Any(li =>
                                         li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                                         li.IsTaxable && li.TaxRate > 0m));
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

        var lineItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.Addon
                      || li.LineItemType == LineItemType.GiftCard)
            .Select(li =>
            {
                var lineContext = effectiveContext.ForLine(li, basket, isTaxExemptBasket);
                var storeUnitPrice = li.ToContainerAmount(li.Amount, lineContext.CatalogPricesIncludeTax, currencyService, effectiveStoreCurrencyCode);
                var storeLineTotal = li.ToContainerAmount(li.Amount * li.Quantity, lineContext.CatalogPricesIncludeTax, currencyService, effectiveStoreCurrencyCode);
                var displayUnitPrice = li.GetDisplayLineItemUnitPrice(lineContext, currencyService);
                var displayLineTotal = li.GetDisplayLineItemTotal(lineContext, currencyService);
                var displayUnitPriceWithAddons = li.GetDisplayLineItemUnitPriceWithAddons(
                    basket.LineItems,
                    lineContext,
                    currencyService);
                var displayLineTotalWithAddons = li.GetDisplayLineItemTotalWithAddons(
                    basket.LineItems,
                    lineContext,
                    currencyService);
                li.ExtendedData.TryGetValue("ImageUrl", out var imageUrlObj);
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

                return new CheckoutLineItemDto
                {
                    Id = li.Id,
                    ProductId = li.ProductId,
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
                    FormattedUnitPrice = currencyService.FormatWithSymbol(storeUnitPrice, storeCurrencySymbol, storeDecimalPlaces),
                    FormattedLineTotal = currencyService.FormatWithSymbol(storeLineTotal, storeCurrencySymbol, storeDecimalPlaces),
                    DisplayUnitPrice = displayUnitPrice,
                    DisplayLineTotal = displayLineTotal,
                    FormattedDisplayUnitPrice = currencyService.FormatWithSymbol(displayUnitPrice, displayCurrencySymbol, displayDecimalPlaces),
                    FormattedDisplayLineTotal = currencyService.FormatWithSymbol(displayLineTotal, displayCurrencySymbol, displayDecimalPlaces),
                    DisplayUnitPriceWithAddons = displayUnitPriceWithAddons,
                    DisplayLineTotalWithAddons = displayLineTotalWithAddons,
                    FormattedDisplayUnitPriceWithAddons = currencyService.FormatWithSymbol(displayUnitPriceWithAddons, displayCurrencySymbol, displayDecimalPlaces),
                    FormattedDisplayLineTotalWithAddons = currencyService.FormatWithSymbol(displayLineTotalWithAddons, displayCurrencySymbol, displayDecimalPlaces),
                    TaxRate = li.TaxRate,
                    IsTaxable = li.IsTaxable,
                    LineItemType = li.LineItemType,
                    DependantLineItemSku = li.DependantLineItemSku,
                    ParentLineItemId = li.GetParentLineItemId()?.ToString(),
                    ImageUrl = imageUrlObj.UnwrapJsonElement()?.ToString(),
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
                        ? currencyService.FormatWithSymbol(displayRecurringUnitPrice.Value, displayCurrencySymbol, displayDecimalPlaces)
                        : null,
                    DisplayRecurringLineTotal = displayRecurringLineTotal,
                    FormattedDisplayRecurringLineTotal = displayRecurringLineTotal.HasValue
                        ? currencyService.FormatWithSymbol(displayRecurringLineTotal.Value, displayCurrencySymbol, displayDecimalPlaces)
                        : null,
                    IsBackorder = li.GetIsBackorder(),
                    IsPreOrder = li.GetIsPreOrder(),
                    ExpectedReleaseDateUtc = li.GetExpectedReleaseDateUtc()
                };
            })
            .ToList();

        // Discounts are shown as the order will have them: a quote in its own currency, any other basket in the shopper's
        var order = OrderCurrencyTotals.ForDisplay(basket, effectiveContext, currencyService);
        var shownBasket = order?.Basket ?? basket;
        var basketProductItems = shownBasket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        var totalProductAmount = basketProductItems.Sum(li => li.Amount * li.Quantity);
        var orderLevelEffectiveTaxRatePercent = totalProductAmount > 0m
            ? basketProductItems
                .Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0m)
                .Sum(li => li.Amount * li.Quantity * li.TaxRate) / totalProductAmount
            : 0m;
        var effectivePaymentFeeTaxRate = basket.PaymentFee is > 0m
            ? (basket.ResolvePaymentFeeTax() / basket.PaymentFee.Value) * 100m
            : 0m;

        var discountContext = order is { } shown
            ? effectiveContext with { ExchangeRate = shown.Context.ExchangeRate, StoreCurrencyCode = shown.Context.StoreCurrencyCode }
            : effectiveContext;
        var appliedDiscounts = shownBasket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(li =>
            {
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj);
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var discountCodeObj);

                var parentId = li.GetParentLineItemId();
                var linkedItem = parentId.HasValue
                    ? basketProductItems.FirstOrDefault(p => p.Id == parentId.Value)
                    : !string.IsNullOrEmpty(li.DependantLineItemSku)
                        ? basketProductItems.FirstOrDefault(p => string.Equals(p.Sku, li.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                        : null;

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
                    applicableTaxRate = orderLevelEffectiveTaxRatePercent > 0m ? orderLevelEffectiveTaxRatePercent : null;
                }

                var displayDiscountAmount = li.GetDisplayDiscountTotal(
                    shownBasket, discountContext.ForLine(linkedItem, basket, isTaxExemptBasket), currencyService, applicableTaxRate, linkedItem);
                var hasPromotionalId = Guid.TryParse(discountIdObj.UnwrapJsonElement()?.ToString(), out var discountId)
                    && discountId != Guid.Empty;
                var parsedDiscountId = hasPromotionalId ? discountId : li.Id;
                var parsedDiscountCode = discountCodeObj.UnwrapJsonElement()?.ToString();

                return new
                {
                    GroupKey = parsedDiscountId,
                    Id = parsedDiscountId,
                    Name = li.Name ?? "Discount",
                    Code = parsedDiscountCode,
                    Amount = displayDiscountAmount,
                    IsAutomatic = string.IsNullOrWhiteSpace(parsedDiscountCode)
                };
            })
            .GroupBy(d => d.GroupKey)
            .Select(group =>
            {
                var first = group.First();
                var totalAmount = currencyService.Round(group.Sum(x => x.Amount), displayCurrencyCode);
                return new AppliedDiscountDto
                {
                    Id = first.Id,
                    Name = first.Name,
                    Code = first.Code,
                    Amount = totalAmount,
                    FormattedAmount = currencyService.FormatWithSymbol(totalAmount, displayCurrencySymbol, displayDecimalPlaces),
                    IsAutomatic = first.IsAutomatic
                };
            })
            .ToList();

        // Get display amounts with proper tax-inclusive calculations
        var displayAmounts = basket.GetDisplayAmounts(effectiveContext, currencyService);
        var storePaymentFee = basket.PaymentFee ?? 0m;
        var displayPaymentFee = basket.GetDisplayPaymentFee(displayAmounts, effectiveContext, currencyService);
        var storeAdjustmentsAfterTax = basket.AppliedPriceAdjustments.Count > 0
            ? basket.AppliedPriceAdjustments.Where(a => a.IsPostTax).Sum(a => a.Amount)
            : ShownPriceAdjustments.Read(basket)?.AmountAdjustments.Sum(a => a.Amount) ?? 0m;

        return new CheckoutBasketDto
        {
            Id = basket.Id,
            LineItems = lineItems,

            // Store currency amounts (for calculations/backend)
            SubTotal = basket.SubTotal,
            Discount = basket.Discount,
            AdjustedSubTotal = basket.AdjustedSubTotal,
            Tax = basket.Tax,
            Shipping = basket.Shipping,
            IsShippingPending = basket.IsShippingPending(),
            PaymentFee = storePaymentFee,
            AdjustmentsAfterTax = storeAdjustmentsAfterTax,
            Total = basket.Total,
            IsTaxEstimated = basket.IsTaxEstimated,
            TaxEstimationReason = basket.TaxEstimationReason,
            FormattedChangedQuoteTax = QuoteTax.GetChangedTax(basket) is { } changedTax
                ? currencyService.FormatWithSymbol(changedTax, displayCurrencySymbol, displayDecimalPlaces)
                : null,
            QuoteTotal = QuotedBasket.GetTerms(basket)?.Payable?.Total,
            FormattedSubTotal = currencyService.FormatWithSymbol(basket.SubTotal, storeCurrencySymbol, storeDecimalPlaces),
            FormattedDiscount = currencyService.FormatWithSymbol(basket.Discount, storeCurrencySymbol, storeDecimalPlaces),
            FormattedAdjustedSubTotal = currencyService.FormatWithSymbol(basket.AdjustedSubTotal, storeCurrencySymbol, storeDecimalPlaces),
            FormattedTax = currencyService.FormatWithSymbol(basket.Tax, storeCurrencySymbol, storeDecimalPlaces),
            FormattedShipping = currencyService.FormatWithSymbol(basket.Shipping, storeCurrencySymbol, storeDecimalPlaces),
            FormattedPaymentFee = currencyService.FormatWithSymbol(storePaymentFee, storeCurrencySymbol, storeDecimalPlaces),
            FormattedAdjustmentsAfterTax = currencyService.FormatWithSymbol(storeAdjustmentsAfterTax, storeCurrencySymbol, storeDecimalPlaces),
            FormattedTotal = currencyService.FormatWithSymbol(basket.Total, storeCurrencySymbol, storeDecimalPlaces),
            Currency = effectiveStoreCurrencyCode,
            CurrencySymbol = storeCurrencySymbol,

            // Display currency amounts (customer's selected currency, tax-inclusive when configured)
            DisplaySubTotal = displayAmounts.SubTotal,
            DisplayDiscount = displayAmounts.Discount,
            DisplayTax = displayAmounts.Tax,
            DisplayShipping = displayAmounts.Shipping,
            DisplayPaymentFee = displayPaymentFee,
            DisplayAdjustmentsAfterTax = displayAmounts.AdjustmentsAfterTax,
            DisplayTotal = displayAmounts.Total,
            FormattedDisplaySubTotal = currencyService.FormatWithSymbol(displayAmounts.SubTotal, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayDiscount = currencyService.FormatWithSymbol(displayAmounts.Discount, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayTax = currencyService.FormatWithSymbol(displayAmounts.Tax, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayShipping = currencyService.FormatWithSymbol(displayAmounts.Shipping, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayPaymentFee = currencyService.FormatWithSymbol(displayPaymentFee, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayAdjustmentsAfterTax = currencyService.FormatWithSymbol(displayAmounts.AdjustmentsAfterTax, displayCurrencySymbol, displayDecimalPlaces),
            FormattedDisplayTotal = currencyService.FormatWithSymbol(displayAmounts.Total, displayCurrencySymbol, displayDecimalPlaces),
            DisplayCurrencyCode = displayCurrencyCode,
            DisplayCurrencySymbol = displayCurrencySymbol,
            ExchangeRate = exchangeRate,
            DisplayPricesIncTax = displayAmounts.DisplayPricesIncTax,
            TaxInclusiveDisplaySubTotal = displayAmounts.TaxInclusiveSubTotal,
            FormattedTaxInclusiveDisplaySubTotal = currencyService.FormatWithSymbol(displayAmounts.TaxInclusiveSubTotal, displayCurrencySymbol, displayDecimalPlaces),
            TaxInclusiveDisplayDiscount = displayAmounts.TaxInclusiveDiscount,
            FormattedTaxInclusiveDisplayDiscount = currencyService.FormatWithSymbol(displayAmounts.TaxInclusiveDiscount, displayCurrencySymbol, displayDecimalPlaces),
            TaxIncludedMessage = displayAmounts.TaxIncludedMessage,

            BillingAddress = MapAddressToDto(basket.BillingAddress),
            ShippingAddress = MapAddressToDto(basket.ShippingAddress),
            AppliedDiscounts = appliedDiscounts,
            Errors = basket.Errors.Select(e => new BasketErrorDto
            {
                Message = e.Message,
                RelatedLineItemId = e.RelatedLineItemId,
                IsShippingError = e.IsShippingError,
                IsStockError = e.IsStockError
            }).ToList(),
            IsEmpty = basket.LineItems.Count == 0
        };
    }

    public List<ShippingGroupDto> MapOrderGroupsToDto(
        OrderGroupingResult result,
        Dictionary<Guid, string>? selectedOptions,
        StorefrontDisplayContext displayContext,
        decimal? effectiveShippingTaxRate = null,
        Dictionary<Guid, DateTime>? selectedDeliveryDates = null)
    {
        var exchangeRate = displayContext.ExchangeRate;
        var currencySymbol = displayContext.CurrencySymbol;

        // Use basket's effective shipping tax rate when context rate is null (proportional mode)
        var effectiveContext = displayContext.ShippingTaxRate.HasValue
            ? displayContext
            : displayContext with { ShippingTaxRate = effectiveShippingTaxRate };

        return result.Groups.Select(group => new ShippingGroupDto
        {
            GroupId = group.GroupId,
            GroupName = group.GroupName,
            WarehouseId = group.WarehouseId,
            LineItems = group.LineItems.Select(li =>
            {
                var lineTotal = li.Amount * li.Quantity;
                var displayLineTotal = currencyService.Round(lineTotal * exchangeRate, displayContext.CurrencyCode);
                return new ShippingGroupLineItemDto
                {
                    Id = li.LineItemId,
                    Sku = li.Sku ?? "",
                    Name = li.Name,
                    ProductRootName = li.ProductRootName,
                    SelectedOptions = li.SelectedOptions
                        .Select(o => new SelectedOptionDto
                        {
                            OptionName = o.OptionName,
                            ValueName = o.ValueName
                        }).ToList(),
                    Quantity = li.Quantity,
                    Amount = displayLineTotal,
                    FormattedAmount = currencyService.FormatWithSymbol(displayLineTotal, currencySymbol, displayContext.DecimalPlaces)
                };
            }).ToList(),
            ShippingOptions = group.AvailableShippingOptions.Select(opt =>
            {
                var displayCost = DisplayCurrencyExtensions.GetDisplayShippingOptionCost(
                    opt.Cost, effectiveContext, currencyService, opt.RatesIncludeTax);
                return new CheckoutShippingOptionDto
                {
                    Id = opt.ShippingOptionId,
                    Name = opt.Name,
                    DaysFrom = opt.DaysFrom,
                    DaysTo = opt.DaysTo,
                    IsNextDay = opt.IsNextDay,
                    Cost = displayCost,
                    FormattedCost = currencyService.FormatWithSymbol(displayCost, currencySymbol, displayContext.DecimalPlaces),
                    DeliveryDescription = opt.DeliveryTimeDescription,
                    ProviderKey = opt.ProviderKey,
                    SelectionKey = opt.SelectionKey,
                    ServiceCode = opt.ServiceCode,
                    EstimatedDeliveryDate = opt.EstimatedDeliveryDate,
                    IsFallbackRate = opt.IsFallbackRate,
                    FallbackReason = opt.FallbackReason,
                    AllowsDeliveryDateSelection = opt.AllowsDeliveryDateSelection,
                    MinDeliveryDays = opt.MinDeliveryDays,
                    MaxDeliveryDays = opt.MaxDeliveryDays,
                    MinDeliveryDate = opt.MinDeliveryDate,
                    MaxDeliveryDate = opt.MaxDeliveryDate,
                    NextDayCutOffTime = opt.NextDayCutOffTime?.ToString(@"hh\:mm"),
                    AllowedDaysOfWeek = opt.AllowedDaysOfWeek,
                    IsDeliveryDateGuaranteed = opt.IsDeliveryDateGuaranteed,
                    IsLocalPickup = opt.IsLocalPickup,
                    PickupWarehouseId = opt.PickupWarehouseId,
                    PickupAddressSummary = opt.PickupAddressSummary,
                    PickupInstructions = opt.PickupInstructions,
                    ExpectedReadyTimeLabel = opt.ExpectedReadyTimeLabel,
                    PickupOperatingHours = opt.PickupOperatingHours,
                    IsAvailable = opt.IsAvailable,
                    UnavailableReason = opt.UnavailableReason,
                    HasBackorderedItems = opt.HasBackorderedItems
                };
            }).ToList(),
            SelectedShippingOptionId = selectedOptions?.TryGetValue(group.GroupId, out var selectedId) == true
                ? selectedId
                : group.SelectedShippingOptionId,
            SelectedDeliveryDate = selectedDeliveryDates != null && selectedDeliveryDates.TryGetValue(group.GroupId, out var deliveryDate)
                ? deliveryDate
                : null,
            HasFallbackRates = group.AvailableShippingOptions.Any(o => o.IsFallbackRate)
        }).ToList();
    }

    public List<CheckoutShippingOptionDto> MapPickupLocationsToDto(
        IEnumerable<ShippingOptionInfo>? pickupLocations,
        StorefrontDisplayContext displayContext)
    {
        if (pickupLocations == null)
        {
            return [];
        }

        var zeroFormatted = currencyService.FormatWithSymbol(0m, displayContext.CurrencySymbol, displayContext.DecimalPlaces);
        return pickupLocations.Select(opt => new CheckoutShippingOptionDto
        {
            Id = Guid.Empty,
            Name = opt.Name,
            Cost = 0m,
            FormattedCost = zeroFormatted,
            DeliveryDescription = opt.DeliveryTimeDescription,
            ProviderKey = opt.ProviderKey,
            SelectionKey = opt.SelectionKey,
            ServiceCode = opt.ServiceCode,
            IsLocalPickup = true,
            PickupWarehouseId = opt.PickupWarehouseId,
            PickupAddressSummary = opt.PickupAddressSummary,
            PickupInstructions = opt.PickupInstructions,
            ExpectedReadyTimeLabel = opt.ExpectedReadyTimeLabel,
            PickupOperatingHours = opt.PickupOperatingHours,
            IsAvailable = opt.IsAvailable,
            UnavailableReason = opt.UnavailableReason,
            HasBackorderedItems = opt.HasBackorderedItems
        }).ToList();
    }

    public AddressDto? MapAddressToDto(Address? address)
    {
        if (address == null ||
            (string.IsNullOrWhiteSpace(address.Name) &&
             string.IsNullOrWhiteSpace(address.AddressOne) &&
             string.IsNullOrWhiteSpace(address.TownCity) &&
             string.IsNullOrWhiteSpace(address.PostalCode) &&
             string.IsNullOrWhiteSpace(address.CountryCode)))
        {
            return null;
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = string.IsNullOrWhiteSpace(address.CountyState?.Name)
                ? address.CountyState?.RegionCode
                : address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    public int EnrichOrderConfirmationDisplay(
        OrderConfirmationDto confirmation,
        StorefrontDisplayContext displayContext,
        string storeCurrencyCode)
    {
        // Enrich confirmation DTO in its locked invoice currency (the currency actually charged).
        // Never apply the storefront store->display exchange rate directly to already-converted presentment invoice amounts.
        var currency = string.IsNullOrWhiteSpace(confirmation.DisplayCurrencyCode)
            ? storeCurrencyCode
            : confirmation.DisplayCurrencyCode;
        var currencyInfo = currencyService.GetCurrency(currency);
        var symbol = string.IsNullOrWhiteSpace(confirmation.CurrencySymbol)
            ? currencyInfo.Symbol
            : confirmation.CurrencySymbol;
        var decimalPlaces = currencyInfo.DecimalPlaces;

        confirmation.ExchangeRate = 1m;
        confirmation.DisplayCurrencyCode = currency;
        confirmation.DisplayCurrencySymbol = symbol;
        confirmation.CurrencyDecimalPlaces = decimalPlaces;
        var effectiveDisplayPricesIncTax = confirmation.IsTaxExempt && !confirmation.PricesIncludeTax
            ? false
            : displayContext.DisplayPricesIncTax;
        confirmation.DisplayPricesIncTax = effectiveDisplayPricesIncTax;

        // Ensure display amounts match the locked invoice amounts directly
        confirmation.DisplayTotal = confirmation.Total;
        confirmation.DisplaySubTotal = confirmation.SubTotal;
        confirmation.DisplayShipping = confirmation.Shipping;
        confirmation.DisplayPaymentFee = confirmation.PaymentFee;
        confirmation.DisplayAdjustmentsAfterTax = confirmation.AdjustmentsAfterTax;
        confirmation.DisplayTax = confirmation.Tax;
        confirmation.DisplayDiscount = confirmation.Discount;

        confirmation.FormattedDisplayTotal = currencyService.FormatWithSymbol(confirmation.DisplayTotal, symbol, decimalPlaces);
        confirmation.FormattedDisplaySubTotal = currencyService.FormatWithSymbol(confirmation.DisplaySubTotal, symbol, decimalPlaces);
        confirmation.FormattedDisplayShipping = currencyService.FormatWithSymbol(confirmation.DisplayShipping, symbol, decimalPlaces);
        confirmation.FormattedDisplayPaymentFee = currencyService.FormatWithSymbol(confirmation.DisplayPaymentFee, symbol, decimalPlaces);
        confirmation.FormattedDisplayAdjustmentsAfterTax = currencyService.FormatWithSymbol(confirmation.DisplayAdjustmentsAfterTax, symbol, decimalPlaces);
        confirmation.FormattedDisplayTax = currencyService.FormatWithSymbol(confirmation.DisplayTax, symbol, decimalPlaces);
        confirmation.FormattedDisplayDiscount = currencyService.FormatWithSymbol(confirmation.DisplayDiscount, symbol, decimalPlaces);

        if (effectiveDisplayPricesIncTax && confirmation.DisplayTax > 0)
        {
            confirmation.TaxIncludedMessage = $"Including {currencyService.FormatWithSymbol(confirmation.DisplayTax, symbol, decimalPlaces)} in taxes";
        }

        foreach (var li in confirmation.LineItems)
        {
            li.DisplayUnitPrice = li.UnitPrice;
            li.DisplayLineTotal = li.LineTotal;
            li.FormattedDisplayUnitPrice = currencyService.FormatWithSymbol(li.DisplayUnitPrice, symbol, decimalPlaces);
            li.FormattedDisplayLineTotal = currencyService.FormatWithSymbol(li.DisplayLineTotal, symbol, decimalPlaces);
        }

        foreach (var li in confirmation.LineItems)
        {
            var displayUnitPriceWithAddons = li.GetDisplayLineItemUnitPriceWithAddons(confirmation.LineItems);
            var displayLineTotalWithAddons = li.GetDisplayLineItemTotalWithAddons(confirmation.LineItems);
            li.DisplayUnitPriceWithAddons = displayUnitPriceWithAddons;
            li.DisplayLineTotalWithAddons = displayLineTotalWithAddons;
            li.FormattedDisplayUnitPriceWithAddons = currencyService.FormatWithSymbol(displayUnitPriceWithAddons, symbol, decimalPlaces);
            li.FormattedDisplayLineTotalWithAddons = currencyService.FormatWithSymbol(displayLineTotalWithAddons, symbol, decimalPlaces);
        }

        // Calculate tax-inclusive subtotal from line items (never double-tax when invoice prices already include tax or invoice is tax-exempt)
        var shouldAddTaxToItems = effectiveDisplayPricesIncTax && !confirmation.PricesIncludeTax && !confirmation.IsTaxExempt;
        var shouldAddTaxToShipping = effectiveDisplayPricesIncTax && !confirmation.ShippingPricesIncludeTax && !displayContext.ShippingPricesIncludeTax && !confirmation.IsTaxExempt;

        var (rawTaxInclusiveSubTotal, productItemCount) = confirmation.LineItems
            .GetRawTaxInclusiveSubTotal(shouldAddTaxToItems, currencyService, currency);

        // Calculate tax-inclusive shipping and discount for reconciliation
        var taxInclusiveShipping = confirmation.DisplayShipping;
        var taxInclusiveDiscount = confirmation.DisplayDiscount;

        if (effectiveDisplayPricesIncTax && !confirmation.IsTaxExempt)
        {
            // Prefer the invoice's own locked EffectiveShippingTaxRate over the visitor's live storefront cookie location
            var shippingTaxRate = confirmation.EffectiveShippingTaxRate
                ?? (displayContext.IsShippingTaxable ? displayContext.ShippingTaxRate : null);

            if (confirmation.ShippingIncludingTax.HasValue ||
                (shouldAddTaxToShipping && confirmation.DisplayShipping > 0 && shippingTaxRate.HasValue && shippingTaxRate.Value > 0))
            {
                taxInclusiveShipping = confirmation.ShippingIncludingTax ?? currencyService.Round(
                    confirmation.DisplayShipping * (1 + (shippingTaxRate!.Value / 100m)),
                    currency);

                confirmation.DisplayShipping = taxInclusiveShipping;
                confirmation.FormattedDisplayShipping = currencyService.FormatWithSymbol(taxInclusiveShipping, symbol, decimalPlaces);
            }

            if (shouldAddTaxToItems)
            {
                taxInclusiveDiscount = DisplayCurrencyExtensions.CalculateConfirmationTaxInclusiveDiscount(
                    confirmation.LineItems,
                    confirmation.DisplayDiscount,
                    currencyService,
                    currency,
                    isShippingTaxable: shouldAddTaxToShipping && shippingTaxRate.HasValue && shippingTaxRate.Value > 0,
                    shippingTaxRate: shippingTaxRate);
            }
        }

        var paymentFeeIncludingTax = shouldAddTaxToItems && confirmation.PaymentFeeTaxRate is { } feeTaxRate
            ? currencyService.Round(confirmation.PaymentFee * (1 + (feeTaxRate / 100m)), currency)
            : confirmation.PaymentFee;

        // Use centralized reconciliation method (excluding payment fee and adjustments after tax from subtotal reconciliation)
        var taxInclusiveSubTotal = DisplayCurrencyExtensions.ReconcileTaxInclusiveSubTotal(
            rawTaxInclusiveSubTotal,
            productItemCount,
            confirmation.DisplayTotal,
            taxInclusiveShipping,
            taxInclusiveDiscount,
            paymentFeeIncludingTax + confirmation.DisplayAdjustmentsAfterTax);

        // N-268: For a single discounted item shown inc-tax, keep subtotal aligned with the line item and absorb
        // a 1-minor-unit net-to-gross rounding gap into TaxInclusiveDisplayDiscount so rows sum cleanly to DisplayTotal.
        if (shouldAddTaxToItems && productItemCount == 1 && taxInclusiveDiscount > 0m)
        {
            var discrepancy = currencyService.Round(
                confirmation.DisplayTotal - (taxInclusiveSubTotal + taxInclusiveShipping + paymentFeeIncludingTax + confirmation.DisplayAdjustmentsAfterTax - taxInclusiveDiscount),
                currency);
            var minorUnit = currencyService.FromMinorUnits(1, currency);
            if (Math.Abs(discrepancy) == minorUnit && taxInclusiveDiscount - discrepancy > 0m)
            {
                taxInclusiveDiscount = currencyService.Round(taxInclusiveDiscount - discrepancy, currency);
            }
        }

        if (shouldAddTaxToItems && paymentFeeIncludingTax > confirmation.PaymentFee)
        {
            confirmation.DisplayPaymentFee = PaymentFeeDisplayExtensions.CloseRoundingGap(
                paymentFeeIncludingTax,
                confirmation.DisplayTotal - (taxInclusiveSubTotal - taxInclusiveDiscount + taxInclusiveShipping + confirmation.DisplayAdjustmentsAfterTax),
                exchangeRate: 1m,
                currencyService.FromMinorUnits(1, currency));
            confirmation.FormattedDisplayPaymentFee = currencyService.FormatWithSymbol(confirmation.DisplayPaymentFee, symbol, decimalPlaces);
        }

        confirmation.TaxInclusiveDisplaySubTotal = taxInclusiveSubTotal;
        confirmation.FormattedTaxInclusiveDisplaySubTotal = currencyService.FormatWithSymbol(taxInclusiveSubTotal, symbol, decimalPlaces);
        confirmation.TaxInclusiveDisplayDiscount = taxInclusiveDiscount;
        confirmation.FormattedTaxInclusiveDisplayDiscount = currencyService.FormatWithSymbol(taxInclusiveDiscount, symbol, decimalPlaces);

        return decimalPlaces;
    }

    private string ResolveStoreCurrencyCodeFallback()
    {
        if (storeSettingsService != null)
        {
            var runtimeCurrency = storeSettingsService.GetCachedOrReadRuntimeSettings().Merchello.StoreCurrencyCode;
            if (!string.IsNullOrWhiteSpace(runtimeCurrency))
            {
                return runtimeCurrency;
            }
        }

        return _settings.StoreCurrencyCode;
    }
}
