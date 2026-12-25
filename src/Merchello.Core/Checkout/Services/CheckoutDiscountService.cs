using System.Text.Json;
using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Extensions;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

public class CheckoutDiscountService(
    ILineItemService lineItemService,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<MerchelloSettings> settings,
    IRateLimiter rateLimiter,
    Lazy<ICheckoutService> checkoutService,
    ICheckoutSessionService? checkoutSessionService = null,
    IWarehouseService? warehouseService = null,
    IDiscountEngine? discountEngine = null,
    IDiscountService? discountService = null,
    IAbandonedCheckoutService? abandonedCheckoutService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductService? productService = null,
    IExchangeRateCache? exchangeRateCache = null,
    ICurrencyService? currencyService = null) : ICheckoutDiscountService
{
    private const int MAX_DISCOUNT_CODE_ATTEMPTS_PER_MINUTE = 5;
    private const string QuoteLockedMessage = "This checkout session is locked to a quoted draft order. Discounts cannot be modified.";
    private static readonly TimeSpan DiscountCodeRateLimitWindow = TimeSpan.FromMinutes(1);

    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> ApplyGoogleAutoDiscountAsync(
        ApplyGoogleAutoDiscountParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();
        var basket = parameters.Basket;
        if (QuotedBasket.IsQuote(basket))
        {
            result.AddErrorMessage(QuoteLockedMessage);
            return result;
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var currencyCode = effectiveSettings.StoreCurrencyCode;

        var targetLineItem = parameters.ParentLineItemId.HasValue
            ? basket.LineItems.FirstOrDefault(li =>
                li.Id == parameters.ParentLineItemId.Value &&
                li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            : basket.LineItems.FirstOrDefault(li =>
                li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                !string.IsNullOrEmpty(li.Sku) &&
                string.Equals(li.Sku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase));

        // Prefer exact signed price ('p' + 'c') from Google's JWT when provided so checkout matches
        // the landing-page discounted price; fall back to 'dp' percentage when price is omitted or unconvertible.
        decimal effectivePercentage = 0m;
        if (parameters.DiscountedPrice.HasValue &&
            parameters.DiscountedPrice.Value > 0m &&
            targetLineItem is { Amount: > 0m })
        {
            decimal? targetStorePrice = parameters.DiscountedPrice.Value;
            if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode) &&
                !string.Equals(parameters.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
            {
                if (exchangeRateCache != null)
                {
                    var rate = await exchangeRateCache.GetRateAsync(
                        parameters.CurrencyCode,
                        currencyCode,
                        cancellationToken);
                    targetStorePrice = rate.HasValue && rate.Value > 0m
                        ? parameters.DiscountedPrice.Value * rate.Value
                        : null;
                }
                else
                {
                    targetStorePrice = null;
                }
            }

            if (targetStorePrice.HasValue)
            {
                var netTargetUnitPrice = targetStorePrice.Value;
                if (effectiveSettings.DisplayPricesIncTax &&
                    !targetLineItem.GetPricesIncludeTax(basket.PricesIncludeTax) &&
                    targetLineItem.IsTaxable &&
                    targetLineItem.TaxRate > 0m)
                {
                    netTargetUnitPrice = targetStorePrice.Value / (1m + (targetLineItem.TaxRate / 100m));
                }

                if (netTargetUnitPrice < targetLineItem.Amount)
                {
                    effectivePercentage = Math.Clamp(
                        Math.Round(
                            ((targetLineItem.Amount - netTargetUnitPrice) / targetLineItem.Amount) * 100m,
                            6,
                            MidpointRounding.AwayFromZero),
                        0m,
                        100m);
                }
            }
        }

        if (effectivePercentage <= 0m && parameters.DiscountPercentage > 0 && parameters.DiscountPercentage <= 100)
        {
            effectivePercentage = parameters.DiscountPercentage;
        }

        if (effectivePercentage <= 0m || effectivePercentage > 100m)
        {
            result.AddErrorMessage("Invalid Google auto discount percentage.");
            result.ResultObject = basket;
            return result;
        }

        var parentLineItemId = targetLineItem?.Id ?? parameters.ParentLineItemId;

        // Remove any existing Google auto discount for the same target line (or SKU when unlinked by ID)
        var existingGoogleDiscounts = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount
                         && li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsGoogleAutoDiscount)
                         && (parentLineItemId.HasValue
                             ? (li.GetParentLineItemId() == parentLineItemId.Value ||
                                (!li.GetParentLineItemId().HasValue &&
                                 !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                 string.Equals(li.DependantLineItemSku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase)))
                             : (!string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                string.Equals(li.DependantLineItemSku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        foreach (var existing in existingGoogleDiscounts)
        {
            basket.LineItems.Remove(existing);
        }

        var displayPercent = parameters.DiscountPercentage > 0
            ? parameters.DiscountPercentage
            : (int)Math.Round(effectivePercentage, MidpointRounding.AwayFromZero);

        var errors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
        {
            LineItems = basket.LineItems,
            Amount = effectivePercentage,
            DiscountValueType = DiscountValueType.Percentage,
            CurrencyCode = currencyCode,
            LinkedSku = parameters.LinkedSku,
            ParentLineItemId = parentLineItemId,
            Name = $"Google Discount ({displayPercent}% off)",
            Reason = "Google automatic discount",
            ExtendedData = new Dictionary<string, string>
            {
                [Constants.ExtendedDataKeys.IsGoogleAutoDiscount] = "true",
                [Constants.ExtendedDataKeys.GoogleAutoDiscountOfferId] = parameters.OfferId,
                [Constants.ExtendedDataKeys.GoogleAutoDiscountCode] = parameters.DiscountCode
            }
        });

        if (errors.Count > 0)
        {
            result.AddErrorMessage(errors.First());
            result.ResultObject = basket;
            return result;
        }

        var resolvedCountryCode = parameters.CountryCode ?? basket.ShippingAddress?.CountryCode;
        var (shippingOverride, taxableShippingOverride) = await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);

        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = resolvedCountryCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride
        }, cancellationToken);

        // Re-evaluate promotional discounts so stacked discounts respect the reduced item price
        var refreshResult = await RefreshPromotionalDiscountsAsync(basket, resolvedCountryCode, cancellationToken);
        basket = refreshResult.ResultObject ?? basket;
        result.Messages.AddRange(refreshResult.Messages);

        basket.DateUpdated = DateTime.UtcNow;
        try
        {
            await checkoutService.Value.SaveBasketAsync(new SaveBasketParameters
            {
                Basket = basket
            }, cancellationToken);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            // Reload latest basket and re-apply Google auto discount once on concurrent modification
            var reloadedBasket = await checkoutService.Value.GetBasketByIdAsync(
                new GetBasketByIdParameters { BasketId = basket.Id },
                cancellationToken);
            if (reloadedBasket == null)
            {
                throw;
            }

            var retryTarget = (parameters.ParentLineItemId.HasValue
                    ? reloadedBasket.LineItems.FirstOrDefault(li => li.Id == parameters.ParentLineItemId.Value)
                    : null)
                ?? reloadedBasket.LineItems.FirstOrDefault(li =>
                    li.LineItemType == LineItemType.Product &&
                    string.Equals(li.Sku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase));
            var retryParentId = retryTarget?.Id ?? parameters.ParentLineItemId;

            foreach (var existing in reloadedBasket.LineItems
                .Where(li => li.LineItemType == LineItemType.Discount
                             && li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsGoogleAutoDiscount)
                             && (retryParentId.HasValue
                                 ? (li.GetParentLineItemId() == retryParentId.Value ||
                                    (!li.GetParentLineItemId().HasValue &&
                                     !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                     string.Equals(li.DependantLineItemSku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase)))
                                 : (!string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                    string.Equals(li.DependantLineItemSku, parameters.LinkedSku, StringComparison.OrdinalIgnoreCase))))
                .ToList())
            {
                reloadedBasket.LineItems.Remove(existing);
            }

            var retryErrors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
            {
                LineItems = reloadedBasket.LineItems,
                Amount = effectivePercentage,
                DiscountValueType = DiscountValueType.Percentage,
                CurrencyCode = currencyCode,
                LinkedSku = parameters.LinkedSku,
                ParentLineItemId = retryParentId,
                Name = $"Google Discount ({displayPercent}% off)",
                Reason = "Google automatic discount",
                ExtendedData = new Dictionary<string, string>
                {
                    [Constants.ExtendedDataKeys.IsGoogleAutoDiscount] = "true",
                    [Constants.ExtendedDataKeys.GoogleAutoDiscountOfferId] = parameters.OfferId,
                    [Constants.ExtendedDataKeys.GoogleAutoDiscountCode] = parameters.DiscountCode
                }
            });

            if (retryErrors.Count > 0)
            {
                result.AddErrorMessage(retryErrors.First());
                result.ResultObject = reloadedBasket;
                return result;
            }

            var retryCountry = parameters.CountryCode ?? reloadedBasket.ShippingAddress?.CountryCode;
            var (retryShip, retryTaxShip) = await ResolvePreservedShippingOverridesAsync(reloadedBasket, cancellationToken);
            await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = reloadedBasket,
                CountryCode = retryCountry,
                ShippingAmountOverride = retryShip,
                TaxableShippingAmountOverride = retryTaxShip
            }, cancellationToken);

            var retryRefresh = await RefreshPromotionalDiscountsAsync(reloadedBasket, retryCountry, cancellationToken);
            reloadedBasket = retryRefresh.ResultObject ?? reloadedBasket;
            reloadedBasket.DateUpdated = DateTime.UtcNow;

            await checkoutService.Value.SaveBasketAsync(new SaveBasketParameters
            {
                Basket = reloadedBasket
            }, cancellationToken);
            basket = reloadedBasket;
        }

        result.ResultObject = basket;
        return result;
    }

    /// <inheritdoc />
    public async Task AddDiscountToBasketAsync(
        AddDiscountToBasketParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var amount = parameters.Amount;
        var discountValueType = parameters.DiscountValueType;
        var linkedSku = parameters.LinkedSku;
        var name = parameters.Name;
        var reason = parameters.Reason;
        var countryCode = parameters.CountryCode;
        if (QuotedBasket.IsQuote(basket))
        {
            basket.Errors = [new BasketError { Message = QuoteLockedMessage }];
            return;
        }

        var currencyCode = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
        var errors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
        {
            LineItems = basket.LineItems,
            Amount = amount,
            DiscountValueType = discountValueType,
            CurrencyCode = currencyCode,
            LinkedSku = linkedSku,
            Name = name,
            Reason = reason
        });

        basket.Errors = errors.Select(x => new BasketError { Message = x }).ToList();
        if (basket.Errors.Count > 0)
        {
            return;
        }

        var (shippingOverride, taxableShippingOverride) = await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride
        }, cancellationToken);
        basket.DateUpdated = DateTime.UtcNow;
    }

    /// <inheritdoc />
    public async Task RemoveDiscountFromBasketAsync(
        Basket basket,
        Guid discountLineItemId,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        if (QuotedBasket.IsQuote(basket))
        {
            basket.Errors.Add(new BasketError { Message = QuoteLockedMessage, RelatedLineItemId = discountLineItemId });
            return;
        }

        // Find the discount line item BEFORE removing to get discount info for notification
        var discountLineItem = basket.LineItems.FirstOrDefault(li =>
            li.Id == discountLineItemId && li.LineItemType == LineItemType.Discount);

        if (discountLineItem == null)
        {
            basket.Errors.Add(new BasketError
            {
                Message = "Discount line item not found",
                RelatedLineItemId = discountLineItemId
            });
            return;
        }

        // Get the discount ID from ExtendedData to look up the discount for notification
        Discount? discount = null;
        if (discountLineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj) &&
            Guid.TryParse(discountIdObj.UnwrapJsonElement()?.ToString(), out var discountId) &&
            discountService != null)
        {
            discount = await discountService.GetByIdAsync(discountId, cancellationToken);
        }

        // Remove the line item
        basket.LineItems.Remove(discountLineItem);

        // Publish notification if we have the discount info
        if (discount != null)
        {
            await notificationPublisher.PublishAsync(
                new DiscountCodeRemovedNotification(basket, discount),
                cancellationToken);
        }

        var (shippingOverride, taxableShippingOverride) = await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride
        }, cancellationToken);
        basket.DateUpdated = DateTime.UtcNow;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> ApplyDiscountCodeAsync(
        Basket basket,
        string code,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();
        if (QuotedBasket.IsQuote(basket))
        {
            result.AddErrorMessage(QuoteLockedMessage);
            return result;
        }

        if (discountEngine == null || discountService == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Discount engine not configured.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Rate limiting: Check if too many discount code attempts
        var rateLimitResult = await CheckDiscountCodeRateLimitAsync(basket.Id);
        if (!rateLimitResult.Allowed)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = rateLimitResult.ErrorMessage ?? "Too many discount code attempts. Please try again later.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Build discount context from basket
        var (context, groupRatesIncludeTax) = await BuildDiscountContextWithShippingTaxInfoAsync(basket, cancellationToken);

        // Validate the code
        var validationResult = await discountEngine.ValidateCodeAsync(code, context, cancellationToken);
        if (!validationResult.IsValid)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = validationResult.ErrorMessage ?? "Invalid discount code.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var discount = validationResult.Discount!;

        // Publish "Before" notification - handlers can cancel
        var applyingNotification = new DiscountCodeApplyingNotification(basket, code);
        if (await notificationPublisher.PublishCancelableAsync(applyingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = applyingNotification.CancelReason ?? "Discount code application cancelled.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Calculate the discount
        var calculationResult = await discountEngine.CalculateAsync(discount, context, cancellationToken);
        if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = calculationResult.ErrorMessage ?? "Discount does not apply to items in your cart.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var submittedCode = code.Trim().ToUpperInvariant();
        decimal? initialTaxableShippingDiscount = discount.Category == DiscountCategory.FreeShipping && context.ShippingOptions.Count > 0
            ? AllocateShippingDiscountAcrossGroups(
                discount,
                calculationResult.ShippingDiscountAmount,
                context.ShippingOptions,
                groupRatesIncludeTax,
                context.CurrencyCode,
                mutateOptionCosts: false)
            : null;
        var errors = AddCalculatedDiscountLineItems(
            basket,
            discount,
            calculationResult,
            isAutomatic: false,
            discountCode: submittedCode,
            storeCurrencyCode: context.CurrencyCode,
            taxableShippingDiscountAmount: initialTaxableShippingDiscount);

        if (errors.Count > 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = errors.First(),
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var (shippingOverride, taxableShippingOverride) = await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride
        }, cancellationToken);

        // Recompute promotional discounts so combination/priority rules are respected after code application.
        var refreshResult = await RefreshPromotionalDiscountsAsync(basket, countryCode, cancellationToken);
        basket = refreshResult.ResultObject ?? basket;
        basket.DateUpdated = DateTime.UtcNow;

        // Verify the newly applied code actually survived combination filtering and yielded > 0 savings.
        var appliedDiscountSurvived = basket.LineItems.Any(li =>
            li.LineItemType == LineItemType.Discount &&
            li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var idObj) &&
            ParseGuid(idObj) == discount.Id);

        if (!appliedDiscountSurvived)
        {
            var displayCode = !string.IsNullOrWhiteSpace(submittedCode) ? submittedCode : discount.Code;
            var rejectionMessage = refreshResult.Messages
                .FirstOrDefault(m =>
                    !string.IsNullOrWhiteSpace(m.Message) &&
                    !string.IsNullOrWhiteSpace(displayCode) &&
                    m.Message.Contains(displayCode, StringComparison.OrdinalIgnoreCase))?.Message
                ?? refreshResult.Messages.FirstOrDefault()?.Message
                ?? $"Discount code '{displayCode}' could not be combined with other discounts.";

            result.AddErrorMessage(rejectionMessage);
            result.ResultObject = basket;
            return result;
        }

        result.Messages.AddRange(refreshResult.Messages);

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new DiscountCodeAppliedNotification(basket, discount), cancellationToken);

        // Track checkout activity for abandoned cart recovery
        if (abandonedCheckoutService != null)
        {
            await abandonedCheckoutService.TrackCheckoutActivityAsync(basket.Id, cancellationToken);
        }

        result.ResultObject = basket;
        return result;
    }

    /// <inheritdoc />
    public async Task<List<ApplicableDiscount>> GetApplicableAutomaticDiscountsAsync(
        Basket basket,
        CancellationToken cancellationToken = default)
    {
        if (discountEngine == null || QuotedBasket.IsQuote(basket))
        {
            return [];
        }

        var context = await BuildDiscountContextAsync(basket, cancellationToken);
        return await discountEngine.GetApplicableAutomaticDiscountsAsync(context, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CrudResult<Basket>> RefreshPromotionalDiscountsAsync(
        Basket basket,
        string? countryCode = null,
        CancellationToken cancellationToken = default) =>
        RefreshPromotionalDiscountsAsync(
            basket,
            countryCode,
            shippingAmountOverride: null,
            taxableShippingAmountOverride: null,
            cancellationToken);

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> RefreshPromotionalDiscountsAsync(
        Basket basket,
        string? countryCode,
        decimal? shippingAmountOverride,
        decimal? taxableShippingAmountOverride,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();

        // Every checkout step ends here, so this is where a quote is protected from the store's promotions
        if (QuotedBasket.IsQuote(basket))
        {
            await checkoutService.Value.CalculateBasketAsync(
                new CalculateBasketParameters { Basket = basket, CountryCode = countryCode },
                cancellationToken);
            basket.DateUpdated = DateTime.UtcNow;
            result.ResultObject = basket;
            return result;
        }

        if (discountEngine == null)
        {
            result.ResultObject = basket;
            return result;
        }

        var persistedCodeDiscounts = SnapshotPersistedCodeDiscounts(basket);

        // Remove existing promotional discount lines before revalidation/reapplication.
        var promotionalDiscountLineItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId))
            .ToList();

        foreach (var lineItem in promotionalDiscountLineItems)
        {
            basket.LineItems.Remove(lineItem);
        }

        var (preservedShippingOverride, preservedTaxableShippingOverride) =
            await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        var effectiveShippingOverride = shippingAmountOverride ?? preservedShippingOverride;
        var effectiveTaxableShippingOverride = taxableShippingAmountOverride ?? preservedTaxableShippingOverride;

        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = effectiveShippingOverride,
            TaxableShippingAmountOverride = effectiveTaxableShippingOverride
        }, cancellationToken);

        // Revalidate persisted code discounts against base basket context.
        var (baseContext, groupRatesIncludeTax) = await BuildDiscountContextWithShippingTaxInfoAsync(basket, cancellationToken);
        var validCodeDiscounts = new List<Discount>();
        var codeByDiscountId = new Dictionary<Guid, string>();
        foreach (var persistedCode in persistedCodeDiscounts)
        {
            var validationResult = await discountEngine.ValidateCodeAsync(
                persistedCode.Code,
                baseContext,
                cancellationToken);

            if (!validationResult.IsValid || validationResult.Discount == null)
            {
                result.AddWarningMessage(validationResult.ErrorMessage ??
                    $"Discount code '{persistedCode.Code}' is no longer valid and was removed.");
                continue;
            }

            if (codeByDiscountId.ContainsKey(validationResult.Discount.Id))
            {
                continue;
            }

            codeByDiscountId[validationResult.Discount.Id] = persistedCode.Code;
            validCodeDiscounts.Add(validationResult.Discount);
        }

        // Gather currently applicable automatic discounts and resolve full combination filtering once.
        var automaticDiscounts = (await discountEngine.GetApplicableAutomaticDiscountsAsync(baseContext, cancellationToken))
            .Select(x => x.Discount)
            .ToList();

        var candidateDiscounts = validCodeDiscounts
            .Concat(automaticDiscounts)
            .ToList();

        // Apply non-promotional / Google auto discounts BEFORE BestDiscountWins arbitration so
        // combinable discount selection evaluates accurate remaining line totals and subtotal.
        var remainingLineTotals = baseContext.LineItems.ToDictionary(
            li => li.LineItemId,
            li => Math.Max(0m, li.LineTotal));
        var runningSubTotal = Math.Max(0m, baseContext.SubTotal);
        var remainingShippingTotal = Math.Max(0m, baseContext.ShippingTotal);
        var remainingShippingOptions = baseContext.ShippingOptions
            .Select(o => new DiscountContextShippingOption
            {
                GroupId = o.GroupId,
                ShippingOptionId = o.ShippingOptionId,
                SelectionKey = o.SelectionKey,
                Cost = Math.Max(0m, o.Cost)
            })
            .ToList();
        var remainingPaymentFeeTotal = Math.Max(0m, baseContext.PaymentFeeTotal);

        ApplyExistingNonPromotionalDiscounts(basket, baseContext, remainingLineTotals, ref runningSubTotal);

        var arbitrationContext = CreateWorkingContext(
            baseContext,
            runningSubTotal,
            remainingShippingTotal,
            remainingShippingOptions,
            remainingPaymentFeeTotal,
            remainingLineTotals,
            DiscountCategory.AmountOffOrder);

        var filteredDiscounts = await discountEngine.SelectCombinableDiscountsAsync(
            candidateDiscounts,
            arbitrationContext,
            cancellationToken);
        var filteredDiscountIds = filteredDiscounts.Select(d => d.Id).ToHashSet();

        foreach (var removedCodeDiscount in validCodeDiscounts.Where(d => !filteredDiscountIds.Contains(d.Id)))
        {
            if (codeByDiscountId.TryGetValue(removedCodeDiscount.Id, out var code))
            {
                var message = baseContext.SelectionMode == DiscountSelectionMode.BestDiscountWins
                    ? $"A better discount is already applied to your order, so discount code '{code}' was not applied."
                    : $"Discount code '{code}' could not be combined with other discounts and was removed.";
                result.AddWarningMessage(message);
            }
        }

        // Apply selected discounts in priority order with per-line remaining amounts,
        // running subtotal, and remaining shipping total (already net of non-promotional discounts).
        // PaymentFee discounts run in Pass 2 after recalculating the post-discount payment fee (M11).
        var primaryDiscounts = filteredDiscounts.Where(d => d.RewardType != DiscountRewardType.PaymentFee).ToList();
        var paymentFeeDiscounts = filteredDiscounts.Where(d => d.RewardType == DiscountRewardType.PaymentFee).ToList();

        foreach (var discount in primaryDiscounts)
        {
            var workingContext = CreateWorkingContext(
                baseContext,
                runningSubTotal,
                remainingShippingTotal,
                remainingShippingOptions,
                remainingPaymentFeeTotal,
                remainingLineTotals,
                discount.Category);

            var calculationResult = await discountEngine.CalculateAsync(discount, workingContext, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                continue;
            }

            var cappedResult = CapCalculationResultToRemaining(
                discount,
                calculationResult,
                remainingLineTotals,
                ref runningSubTotal,
                ref remainingShippingTotal,
                remainingShippingOptions,
                groupRatesIncludeTax,
                ref remainingPaymentFeeTotal,
                baseContext.CurrencyCode,
                out var taxableShippingDiscountAmount);

            if (cappedResult == null || cappedResult.TotalDiscountAmount <= 0m)
            {
                continue;
            }

            var isAutomatic = !codeByDiscountId.ContainsKey(discount.Id);
            codeByDiscountId.TryGetValue(discount.Id, out var code);
            var addErrors = AddCalculatedDiscountLineItems(
                basket,
                discount,
                cappedResult,
                isAutomatic,
                code,
                baseContext.CurrencyCode,
                taxableShippingDiscountAmount);
            if (addErrors.Count > 0)
            {
                result.AddWarningMessage(addErrors.First());
            }
        }

        // Pass 2: Recalculate percentage-based payment fee on post-discount basket totals before applying PaymentFee discounts (M11)
        if (paymentFeeDiscounts.Count > 0)
        {
            if (primaryDiscounts.Count > 0)
            {
                await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = countryCode,
                    ShippingAmountOverride = effectiveShippingOverride,
                    TaxableShippingAmountOverride = effectiveTaxableShippingOverride
                }, cancellationToken);
                remainingPaymentFeeTotal = Math.Max(0m, basket.PaymentFee ?? 0m);
            }

            foreach (var discount in paymentFeeDiscounts)
            {
                var workingContext = CreateWorkingContext(
                    baseContext,
                    runningSubTotal,
                    remainingShippingTotal,
                    remainingShippingOptions,
                    remainingPaymentFeeTotal,
                    remainingLineTotals,
                    discount.Category);

                var calculationResult = await discountEngine.CalculateAsync(discount, workingContext, cancellationToken);
                if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
                {
                    continue;
                }

                var cappedResult = CapCalculationResultToRemaining(
                    discount,
                    calculationResult,
                    remainingLineTotals,
                    ref runningSubTotal,
                    ref remainingShippingTotal,
                    remainingShippingOptions,
                    groupRatesIncludeTax,
                    ref remainingPaymentFeeTotal,
                    baseContext.CurrencyCode,
                    out var feeTaxableShippingDiscountAmount);

                if (cappedResult == null || cappedResult.TotalDiscountAmount <= 0m)
                {
                    continue;
                }

                var isAutomatic = !codeByDiscountId.ContainsKey(discount.Id);
                codeByDiscountId.TryGetValue(discount.Id, out var code);
                var addErrors = AddCalculatedDiscountLineItems(
                    basket,
                    discount,
                    cappedResult,
                    isAutomatic,
                    code,
                    baseContext.CurrencyCode,
                    feeTaxableShippingDiscountAmount);
                if (addErrors.Count > 0)
                {
                    result.AddWarningMessage(addErrors.First());
                }
            }
        }

        var (finalPreservedShippingOverride, finalPreservedTaxableShippingOverride) =
            await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = shippingAmountOverride ?? finalPreservedShippingOverride,
            TaxableShippingAmountOverride = taxableShippingAmountOverride ?? finalPreservedTaxableShippingOverride
        }, cancellationToken);
        basket.DateUpdated = DateTime.UtcNow;

        result.ResultObject = basket;
        return result;
    }

    /// <inheritdoc />
    public async Task<Basket> RefreshAutomaticDiscountsAsync(
        Basket basket,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var refreshResult = await RefreshPromotionalDiscountsAsync(basket, countryCode, cancellationToken);
        return refreshResult.ResultObject ?? basket;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> RemovePromotionalDiscountAsync(
        Basket basket,
        Guid discountId,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();
        if (QuotedBasket.IsQuote(basket))
        {
            result.AddErrorMessage(QuoteLockedMessage);
            return result;
        }

        // Find ALL discount line items with matching discount ID (multi-SKU / BuyXGetY discounts create multiple lines)
        var matchingDiscountLines = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var id) &&
                         Guid.TryParse(id.UnwrapJsonElement()?.ToString(), out var parsedId) &&
                         parsedId == discountId)
            .ToList();

        if (matchingDiscountLines.Count == 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Discount not found in basket.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        Discount? removedDiscount = null;
        if (discountService != null)
        {
            removedDiscount = await discountService.GetByIdAsync(discountId, cancellationToken);
        }

        foreach (var lineItem in matchingDiscountLines)
        {
            basket.LineItems.Remove(lineItem);
        }

        var (shippingOverride, taxableShippingOverride) = await ResolvePreservedShippingOverridesAsync(basket, cancellationToken);
        await checkoutService.Value.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride
        }, cancellationToken);

        // Recompute the full promotional discount set after removing a code.
        var refreshResult = await RefreshPromotionalDiscountsAsync(basket, countryCode, cancellationToken);
        basket = refreshResult.ResultObject ?? basket;
        result.Messages.AddRange(refreshResult.Messages);
        basket.DateUpdated = DateTime.UtcNow;

        if (removedDiscount != null)
        {
            await notificationPublisher.PublishAsync(
                new DiscountCodeRemovedNotification(basket, removedDiscount),
                cancellationToken);
        }

        result.ResultObject = basket;
        return result;
    }

    /// <summary>
    /// Builds a discount context from the basket for discount engine calculations.
    /// </summary>
    private async Task<DiscountContext> BuildDiscountContextAsync(
        Basket basket,
        CancellationToken cancellationToken)
    {
        var (context, _) = await BuildDiscountContextWithShippingTaxInfoAsync(basket, cancellationToken);
        return context;
    }

    private async Task<(DiscountContext Context, Dictionary<Guid, bool> GroupRatesIncludeTax)> BuildDiscountContextWithShippingTaxInfoAsync(
        Basket basket,
        CancellationToken cancellationToken)
    {
        var selectedShippingOptionIds = new HashSet<Guid>();
        var shippingOptions = new List<DiscountContextShippingOption>();
        var ratesIncludeTaxByGroupId = new Dictionary<Guid, bool>();
        var selectedWarehouseByLineItemId = new Dictionary<Guid, Guid>();
        var supplierByWarehouseId = new Dictionary<Guid, Guid?>();
        var hasSelectedShippingContext = false;
        string? selectedPaymentProviderAlias = null;
        string? selectedPaymentMethodAlias = null;

        if (checkoutSessionService != null)
        {
            var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
            selectedPaymentProviderAlias = session.SelectedPaymentProviderAlias;
            selectedPaymentMethodAlias = session.SelectedPaymentMethodAlias;
            hasSelectedShippingContext = session.SelectedShippingOptions.Count > 0;

            var populatedFromActiveGroups = false;
            if (hasSelectedShippingContext && !string.IsNullOrWhiteSpace(session.ShippingAddress.CountryCode))
            {
                var groupingResult = await checkoutService.Value.GetOrderGroupsAsync(new GetOrderGroupsParameters
                {
                    Basket = basket,
                    Session = session
                }, cancellationToken);

                if (groupingResult.Success)
                {
                    populatedFromActiveGroups = true;

                    foreach (var group in groupingResult.Groups)
                    {
                        var groupSelection = group.SelectedShippingOptionId;
                        if (string.IsNullOrEmpty(groupSelection))
                        {
                            session.SelectedShippingOptions.TryGetValue(group.GroupId, out groupSelection);
                        }
                        if (string.IsNullOrEmpty(groupSelection) && group.WarehouseId.HasValue)
                        {
                            session.SelectedShippingOptions.TryGetValue(group.WarehouseId.Value, out groupSelection);
                        }

                        if (string.IsNullOrEmpty(groupSelection))
                        {
                            continue;
                        }

                        AddSelectedShippingOptionId(selectedShippingOptionIds, groupSelection);

                        // Capture per-group shipping cost & option ID for multi-warehouse partial shipping discounts
                        Guid? flatOptionId = SelectionKeyExtensions.TryParse(groupSelection, out var parsedOptionId, out _, out _)
                            ? parsedOptionId
                            : null;
                        var matchedOption = group.AvailableShippingOptions.FirstOrDefault(o =>
                            string.Equals(o.SelectionKey, groupSelection, StringComparison.OrdinalIgnoreCase));
                        var hasQuoted = session.QuotedShippingCosts.TryGetValue(group.GroupId, out var quoted);
                        var groupCost = matchedOption?.Cost
                            ?? (hasQuoted ? quoted!.Cost : 0m);
                        ratesIncludeTaxByGroupId[group.GroupId] = matchedOption?.RatesIncludeTax
                            ?? (hasQuoted && quoted!.RatesIncludeTax);
                        shippingOptions.Add(new DiscountContextShippingOption
                        {
                            GroupId = group.GroupId,
                            ShippingOptionId = flatOptionId,
                            SelectionKey = groupSelection,
                            Cost = Math.Max(0m, groupCost)
                        });

                        if (group.WarehouseId.HasValue)
                        {
                            foreach (var groupLineItem in group.LineItems)
                            {
                                selectedWarehouseByLineItemId.TryAdd(groupLineItem.LineItemId, group.WarehouseId.Value);
                            }
                        }
                    }
                }
            }

            if (!populatedFromActiveGroups)
            {
                foreach (var kvp in session.SelectedShippingOptions)
                {
                    AddSelectedShippingOptionId(selectedShippingOptionIds, kvp.Value);
                    if (session.QuotedShippingCosts.TryGetValue(kvp.Key, out var quoted))
                    {
                        Guid? flatOptionId = SelectionKeyExtensions.TryParse(kvp.Value, out var parsedOptionId, out _, out _)
                            ? parsedOptionId
                            : null;
                        ratesIncludeTaxByGroupId[kvp.Key] = quoted.RatesIncludeTax;
                        shippingOptions.Add(new DiscountContextShippingOption
                        {
                            GroupId = kvp.Key,
                            ShippingOptionId = flatOptionId,
                            SelectionKey = kvp.Value,
                            Cost = Math.Max(0m, quoted.Cost)
                        });
                    }
                }
            }
        }

        if (warehouseService != null && selectedWarehouseByLineItemId.Count > 0)
        {
            var distinctWarehouseIds = selectedWarehouseByLineItemId.Values.Distinct().ToHashSet();
            if (distinctWarehouseIds.Count == 1)
            {
                var warehouseId = distinctWarehouseIds.First();
                var warehouse = await warehouseService.GetWarehouseByIdAsync(warehouseId, cancellationToken);
                supplierByWarehouseId[warehouseId] = warehouse?.SupplierId;
            }
            else
            {
                // Batch-load warehouses in a single query to avoid N+1 DB lookups on multi-warehouse baskets (H5)
                var allWarehouses = await warehouseService.GetWarehouses(cancellationToken);
                var lookup = allWarehouses.ToDictionary(w => w.Id, w => w.SupplierId);
                foreach (var warehouseId in distinctWarehouseIds)
                {
                    supplierByWarehouseId[warehouseId] = lookup.GetValueOrDefault(warehouseId);
                }
            }
        }

        var customerEmail = !string.IsNullOrWhiteSpace(basket.BillingAddress?.Email)
            ? basket.BillingAddress.Email
            : basket.ShippingAddress?.Email;

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var storeCurrencyCode = effectiveSettings.StoreCurrencyCode;
        var protectedData = basket.GetProtectedExtendedData();
        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, effectiveSettings);

        // Keep shipping discounts in the same pre-VAT-adjustment (raw gross) price space that
        // LineItemService and InvoiceService use before VAT back-out/stripping, so TaxExempt and
        // cross-border dynamic-VAT baskets never under-discount or oscillate across refreshes.
        var effectiveShippingTotal = basket.Shipping;
        if (shippingPricesIncludeTax &&
            TryGetProtectedDecimal(protectedData, Constants.ExtendedDataKeys.RawQuotedShippingAmount, out var storedRawShipping) &&
            storedRawShipping >= 0m)
        {
            var hasStoredAdjusted = TryGetProtectedDecimal(
                protectedData,
                Constants.ExtendedDataKeys.RawQuotedShippingAdjustedAmount,
                out var storedAdjustedShipping);
            if (!hasStoredAdjusted || storedAdjustedShipping == basket.Shipping)
            {
                effectiveShippingTotal = storedRawShipping;
            }
        }

        // Proportionally align per-group shipping costs with effectiveShippingTotal when overrides
        // (e.g. draft shipping overrides) differ from raw quoted group sums.
        if (shippingOptions.Count > 0 && effectiveShippingTotal > 0m)
        {
            var rawGroupSum = shippingOptions.Sum(o => o.Cost);
            if (rawGroupSum > 0m && rawGroupSum != effectiveShippingTotal)
            {
                var remainingTarget = RoundCurrency(effectiveShippingTotal, storeCurrencyCode);
                var positiveIndices = new List<int>(shippingOptions.Count);
                for (var i = 0; i < shippingOptions.Count; i++)
                {
                    if (shippingOptions[i].Cost > 0m)
                    {
                        positiveIndices.Add(i);
                    }
                }

                for (var k = 0; k < positiveIndices.Count; k++)
                {
                    var idx = positiveIndices[k];
                    var scaled = k == positiveIndices.Count - 1
                        ? Math.Max(0m, remainingTarget)
                        : Math.Max(0m, RoundCurrency(effectiveShippingTotal * (shippingOptions[idx].Cost / rawGroupSum), storeCurrencyCode));
                    shippingOptions[idx].Cost = scaled;
                    remainingTarget = Math.Max(0m, RoundCurrency(remainingTarget - scaled, storeCurrencyCode));
                }
            }
        }

        var presentmentCurrency = string.IsNullOrWhiteSpace(basket.Currency) ? storeCurrencyCode : basket.Currency;
        var isSameCurrency = string.Equals(presentmentCurrency, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);
        decimal? presentmentToStoreRate = isSameCurrency ? 1m : null;
        if (!isSameCurrency && exchangeRateCache != null)
        {
            var fetchedRate = await exchangeRateCache.GetRateAsync(presentmentCurrency, storeCurrencyCode, cancellationToken);
            if (fetchedRate is > 0m)
            {
                presentmentToStoreRate = fetchedRate.Value;
            }
        }

        Dictionary<string, object>? orderExtendedData = null;
        if (!string.IsNullOrWhiteSpace(basket.CustomPropertiesJson))
        {
            var customProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(basket.CustomPropertiesJson);
            if (customProps.Count > 0)
            {
                orderExtendedData = customProps.ToDictionary(
                    kvp => kvp.Key,
                    kvp => (object)kvp.Value,
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        var isTaxExemptBasket = basket.IsTaxExempt ||
            (protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var exemptVal) &&
             bool.TryParse(exemptVal, out var parsedExempt) && parsedExempt);
        var resolvedChannel =
            protectedData.TryGetValue(Constants.ExtendedDataKeys.CheckoutChannel, out var rawChannel) &&
            !string.IsNullOrWhiteSpace(rawChannel)
                ? rawChannel.Trim().ToLowerInvariant()
                : QuotedBasket.IsQuote(basket)
                    ? Constants.InvoiceSources.Draft
                    : Constants.InvoiceSources.Web;
        var selectedShippingOptionsList = selectedShippingOptionIds.ToList();
        var context = new DiscountContext
        {
            CustomerId = basket.CustomerId,
            CustomerEmail = customerEmail,
            BasketId = basket.Id,
            SubTotal = basket.SubTotal,
            ShippingTotal = effectiveShippingTotal,
            PaymentFeeTotal = basket.PaymentFee ?? 0m,
            CurrencyCode = storeCurrencyCode,
            PresentmentCurrencyCode = presentmentCurrency,
            PresentmentToStoreRate = presentmentToStoreRate,
            PricesIncludeTax = basket.PricesIncludeTax,
            IsTaxExempt = isTaxExemptBasket,
            OrderExtendedData = orderExtendedData,
            ShippingAddress = basket.ShippingAddress,
            BillingAddress = basket.BillingAddress,
            SelectedShippingOptionId = selectedShippingOptionsList.Count > 0
                ? selectedShippingOptionsList[0]
                : null,
            SelectedShippingOptionIds = selectedShippingOptionsList,
            ShippingOptions = shippingOptions,
            SelectedPaymentProviderAlias = selectedPaymentProviderAlias,
            SelectedPaymentMethodAlias = selectedPaymentMethodAlias,
            Channel = resolvedChannel,
            MarketId = basket.MarketId,
            SelectionMode = effectiveSettings.DiscountSelectionMode,
            AppliedDiscountIds = basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Discount)
                .Select(li => li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var id)
                    ? ParseGuid(id)
                    : null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToList()
        };

        // Build lookups of product line items for add-on parent linking.
        // ParentLineItemId is authoritative; SKU is fallback for legacy rows.
        var productLineItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && !string.IsNullOrEmpty(li.Sku))
            .ToList();

        var productLineItemsById = productLineItems
            .ToDictionary(li => li.Id, li => li);

        var productLineItemsBySku = productLineItems
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        // Batch-enrich any product line items missing persisted targeting metadata (e.g. legacy or UCP baskets)
        var productsById = new Dictionary<Guid, Products.Models.Product>();
        if (productService != null)
        {
            var missingMetadataProductIds = productLineItems
                .Where(li => li.ProductId.HasValue &&
                             (!li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.ProductRootId) ||
                              !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CollectionIds) ||
                              !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.ProductTypeId)))
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList();

            if (missingMetadataProductIds.Count > 0)
            {
                var loadedProducts = await productService.GetVariantsByIds(missingMetadataProductIds, cancellationToken);
                productsById = loadedProducts.ToDictionary(p => p.Id, p => p);
            }
        }

        // Convert basket line items to discount context line items (products and add-ons)
        foreach (var lineItem in basket.LineItems.Where(li =>
            li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Addon))
        {
            var isAddon = lineItem.LineItemType == LineItemType.Addon;
            LineItem? parentLineItem = null;

            // For add-ons, resolve parent by line item ID first, then SKU fallback for legacy rows.
            if (isAddon)
            {
                var parentLineItemId = lineItem.GetParentLineItemId();
                if (parentLineItemId.HasValue)
                {
                    productLineItemsById.TryGetValue(parentLineItemId.Value, out parentLineItem);
                }

                if (parentLineItem == null && !string.IsNullOrEmpty(lineItem.DependantLineItemSku))
                {
                    productLineItemsBySku.TryGetValue(lineItem.DependantLineItemSku, out parentLineItem);
                }
            }

            // Read product metadata from ExtendedData (for products) or parent (for add-ons),
            // falling back to DB-loaded product metadata when ExtendedData is incomplete.
            var metadataSource = isAddon && parentLineItem != null ? parentLineItem : lineItem;
            Products.Models.Product? enrichedProduct = null;
            if (metadataSource.ProductId.HasValue)
            {
                productsById.TryGetValue(metadataSource.ProductId.Value, out enrichedProduct);
            }

            var resolvedWarehouseId = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.WarehouseId, out var warehouseIdObj)
                ? ParseGuid(warehouseIdObj)
                : null;
            var resolvedSupplierId = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SupplierId, out var supplierIdObj)
                ? ParseGuid(supplierIdObj)
                : null;

            if (hasSelectedShippingContext)
            {
                var mappedWarehouseId = selectedWarehouseByLineItemId.TryGetValue(lineItem.Id, out var directWarehouseId)
                    ? directWarehouseId
                    : parentLineItem != null && selectedWarehouseByLineItemId.TryGetValue(parentLineItem.Id, out var parentWarehouseId)
                        ? parentWarehouseId
                        : (Guid?)null;

                if (mappedWarehouseId.HasValue)
                {
                    resolvedWarehouseId = mappedWarehouseId.Value;
                    resolvedSupplierId = supplierByWarehouseId.GetValueOrDefault(mappedWarehouseId.Value);
                }
                else
                {
                    // Selected shipping context is strict; do not infer supplier/warehouse for unassigned items.
                    resolvedWarehouseId = null;
                    resolvedSupplierId = null;
                }
            }

            var resolvedProductRootId = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ProductRootId, out var rootIdObj)
                ? ParseGuid(rootIdObj) ?? enrichedProduct?.ProductRootId ?? Guid.Empty
                : enrichedProduct?.ProductRootId ?? Guid.Empty;

            var resolvedProductTypeId = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ProductTypeId, out var typeIdObj)
                ? ParseGuid(typeIdObj) ?? enrichedProduct?.ProductRoot?.ProductTypeId
                : enrichedProduct?.ProductRoot?.ProductTypeId;

            var resolvedCollectionIds = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.CollectionIds, out var collectionIdsObj)
                ? ParseGuidList(collectionIdsObj)
                : enrichedProduct?.ProductRoot?.Collections?.Select(c => c.Id).ToList() ?? [];

            var resolvedFilterIds = metadataSource.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.FilterIds, out var filterIdsObj)
                ? ParseGuidList(filterIdsObj)
                : enrichedProduct?.Filters?.Select(f => f.Id).ToList() ?? [];

            Dictionary<string, string>? customProps = null;
            if (!string.IsNullOrWhiteSpace(lineItem.CustomPropertiesJson))
            {
                var parsedCustomProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(lineItem.CustomPropertiesJson);
                if (parsedCustomProps.Count > 0)
                {
                    customProps = new Dictionary<string, string>(parsedCustomProps, StringComparer.OrdinalIgnoreCase);
                }
            }

            // The engine works in the basket's terms, so a mixed basket is discounted on prices with tax.
            var unitPrice = lineItem.ToContainerAmount(lineItem.Amount, basket.PricesIncludeTax);
            var ctxLineItem = new DiscountContextLineItem
            {
                LineItemId = lineItem.Id,
                ProductId = lineItem.ProductId ?? parentLineItem?.ProductId ?? Guid.Empty,
                ProductRootId = resolvedProductRootId,
                ProductTypeId = resolvedProductTypeId,
                SupplierId = resolvedSupplierId,
                WarehouseId = resolvedWarehouseId,
                CollectionIds = resolvedCollectionIds,
                ProductFilterIds = resolvedFilterIds,
                Sku = lineItem.Sku ?? string.Empty,
                Quantity = lineItem.Quantity,
                UnitPrice = unitPrice,
                LineTotal = lineItem.Quantity * unitPrice,
                IsTaxable = lineItem.IsTaxable,
                TaxRate = lineItem.TaxRate,
                IsAddon = isAddon,
                ParentLineItemId = parentLineItem?.Id,
                ExtendedData = lineItem.ExtendedData,
                CustomProperties = customProps
            };

            context.LineItems.Add(ctxLineItem);
        }

        return (context, ratesIncludeTaxByGroupId);
    }

    private List<string> AddCalculatedDiscountLineItems(
        Basket basket,
        Discount discount,
        DiscountCalculationResult calculationResult,
        bool isAutomatic,
        string? discountCode,
        string storeCurrencyCode,
        decimal? taxableShippingDiscountAmount = null)
    {
        var lineItemsById = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToDictionary(li => li.Id, li => li);

        // Always store as FixedAmount with the exact engine-calculated dollar amount in DiscountValueType/DiscountValue
        // so LineItemService honors BuyXGetY and sequentially stacked discount amounts without recomputing over full lines.
        // Store the original rule display type/value under separate metadata keys.
        var lineItemDiscountType = DiscountValueType.FixedAmount;

        var metadata = new Dictionary<string, string>
        {
            [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
            [Constants.ExtendedDataKeys.DiscountName] = discount.Name,
            [Constants.ExtendedDataKeys.DiscountCategory] = discount.Category.ToString(),
            [Constants.ExtendedDataKeys.ApplyAfterTax] = discount.ApplyAfterTax.ToString(),
            ["PromotionalDiscountValueType"] = discount.ValueType.ToString(),
            ["PromotionalDiscountValue"] = discount.Value.ToString(CultureInfo.InvariantCulture)
        };

        if (discount.Category == DiscountCategory.FreeShipping && taxableShippingDiscountAmount.HasValue)
        {
            metadata[LineItemTaxCalculationExtensions.TaxableShippingDiscountAmountExtendedDataKey] =
                RoundCurrency(Math.Max(0m, taxableShippingDiscountAmount.Value), storeCurrencyCode)
                    .ToString("G29", CultureInfo.InvariantCulture);
        }

        if (calculationResult.PaymentFeeDiscountAmount > 0m || discount.RewardType == DiscountRewardType.PaymentFee)
        {
            metadata["DiscountRewardType"] = nameof(DiscountRewardType.PaymentFee);
        }

        if (!string.IsNullOrWhiteSpace(discountCode))
        {
            metadata[Constants.ExtendedDataKeys.DiscountCode] = discountCode;
        }

        var allErrors = new List<string>();
        var appliedLinkedDiscount = false;
        var hasItemAllocations = calculationResult.DiscountedLineItems.Count > 0 &&
                                 discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY;

        if (hasItemAllocations)
        {
            foreach (var discountedLineItem in calculationResult.DiscountedLineItems.Where(x => x.TotalDiscount > 0))
            {
                if (!lineItemsById.TryGetValue(discountedLineItem.LineItemId, out var basketLineItem) ||
                    string.IsNullOrWhiteSpace(basketLineItem.Sku))
                {
                    continue;
                }

                var amount = GetLineItemAmountForDiscount(
                    lineItemDiscountType,
                    discount,
                    ToLineAmount(basketLineItem, discountedLineItem.TotalDiscount, basket.PricesIncludeTax, storeCurrencyCode));

                var errors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
                {
                    LineItems = basket.LineItems,
                    Amount = amount,
                    DiscountValueType = lineItemDiscountType,
                    CurrencyCode = storeCurrencyCode,
                    LinkedSku = basketLineItem.Sku,
                    ParentLineItemId = basketLineItem.Id,
                    Name = discount.Name,
                    Reason = isAutomatic ? "Automatic discount" : discountCode,
                    ExtendedData = metadata
                });

                if (errors.Count == 0)
                {
                    appliedLinkedDiscount = true;
                }

                allErrors.AddRange(errors);
            }
        }

        if (!hasItemAllocations || !appliedLinkedDiscount)
        {
            var amount = GetLineItemAmountForDiscount(
                lineItemDiscountType,
                discount,
                calculationResult.TotalDiscountAmount);

            var errors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
            {
                LineItems = basket.LineItems,
                Amount = amount,
                DiscountValueType = lineItemDiscountType,
                CurrencyCode = storeCurrencyCode,
                LinkedSku = null,
                Name = discount.Name,
                Reason = isAutomatic ? "Automatic discount" : discountCode,
                ExtendedData = metadata
            });

            allErrors.AddRange(errors);
        }

        return allErrors;
    }

    private decimal RoundCurrency(decimal amount, string currencyCode)
    {
        return currencyService != null
            ? currencyService.Round(amount, currencyCode)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);
    }

    private decimal ToLineAmount(LineItem lineItem, decimal amount, bool pricesIncludeTax, string currencyCode) =>
        currencyService != null
            ? lineItem.FromContainerAmount(amount, pricesIncludeTax, currencyService, currencyCode)
            : amount;

    private void ApplyExistingNonPromotionalDiscounts(
        Basket basket,
        DiscountContext baseContext,
        Dictionary<Guid, decimal> remainingLineTotals,
        ref decimal runningSubTotal)
    {
        var nonPromoDiscounts = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         !li.IsShippingDiscount() &&
                         !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId))
            .ToList();

        if (nonPromoDiscounts.Count == 0)
        {
            return;
        }

        var productItems = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        foreach (var discountLine in nonPromoDiscounts)
        {
            var isLinked = !string.IsNullOrEmpty(discountLine.DependantLineItemSku) ||
                           discountLine.GetParentLineItemId().HasValue;
            var valueType = discountLine.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var vtObj)
                ? vtObj.UnwrapJsonElement()?.ToString()
                : null;
            var rawValue = 0m;
            if (discountLine.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valObj))
            {
                decimal.TryParse(valObj.UnwrapJsonElement()?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out rawValue);
            }

            if (isLinked)
            {
                var parentId = discountLine.GetParentLineItemId();
                var target = parentId.HasValue
                    ? productItems.FirstOrDefault(p => p.Id == parentId.Value)
                    : productItems.FirstOrDefault(p =>
                        string.Equals(p.Sku, discountLine.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));

                if (target == null || !remainingLineTotals.TryGetValue(target.Id, out var remaining) || remaining <= 0m)
                {
                    continue;
                }

                var lineTotal = RoundCurrency(target.Amount * target.Quantity, baseContext.CurrencyCode);
                var discountAbs = valueType == nameof(DiscountValueType.Percentage)
                    ? RoundCurrency(lineTotal * (rawValue / 100m), baseContext.CurrencyCode)
                    : valueType == nameof(DiscountValueType.Free)
                        ? lineTotal
                        : Math.Abs(discountLine.Amount);

                var capped = Math.Min(Math.Max(0m, target.ToContainerAmount(discountAbs, basket.PricesIncludeTax)), remaining);
                remainingLineTotals[target.Id] = Math.Max(0m, remaining - capped);
                runningSubTotal = Math.Max(0m, runningSubTotal - capped);
            }
            else
            {
                var discountAbs = valueType == nameof(DiscountValueType.Percentage)
                    ? RoundCurrency(baseContext.SubTotal * (rawValue / 100m), baseContext.CurrencyCode)
                    : valueType == nameof(DiscountValueType.Free)
                        ? baseContext.SubTotal
                        : Math.Abs(discountLine.Amount);

                var capped = Math.Min(Math.Max(0m, discountAbs), runningSubTotal);
                runningSubTotal = Math.Max(0m, runningSubTotal - capped);
            }
        }
    }

    private DiscountContext CreateWorkingContext(
        DiscountContext source,
        decimal runningSubTotal,
        decimal remainingShippingTotal,
        List<DiscountContextShippingOption> remainingShippingOptions,
        decimal remainingPaymentFeeTotal,
        Dictionary<Guid, decimal> remainingLineTotals,
        DiscountCategory category)
    {
        var remainingLineSum = remainingLineTotals.Values.Sum();
        var orderScale = category == DiscountCategory.AmountOffOrder &&
                         remainingLineSum > 0m &&
                         runningSubTotal < remainingLineSum
            ? runningSubTotal / remainingLineSum
            : 1m;

        var workingItems = source.LineItems.Select(li =>
        {
            var baseRemaining = remainingLineTotals.GetValueOrDefault(li.LineItemId, Math.Max(0m, li.LineTotal));
            var effectiveLineTotal = orderScale < 1m
                ? RoundCurrency(baseRemaining * orderScale, source.CurrencyCode)
                : baseRemaining;
            var effectiveUnitPrice = li.Quantity > 0
                ? effectiveLineTotal / li.Quantity
                : 0m;

            return new DiscountContextLineItem
            {
                LineItemId = li.LineItemId,
                ProductId = li.ProductId,
                ProductRootId = li.ProductRootId,
                CollectionIds = li.CollectionIds,
                ProductFilterIds = li.ProductFilterIds,
                ProductTypeId = li.ProductTypeId,
                SupplierId = li.SupplierId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Quantity = li.Quantity,
                UnitPrice = effectiveUnitPrice,
                LineTotal = effectiveLineTotal,
                IsTaxable = li.IsTaxable,
                TaxRate = li.TaxRate,
                IsAddon = li.IsAddon,
                ParentLineItemId = li.ParentLineItemId,
                ExtendedData = li.ExtendedData,
                CustomProperties = li.CustomProperties
            };
        }).ToList();

        return new DiscountContext
        {
            CustomerId = source.CustomerId,
            CustomerEmail = source.CustomerEmail,
            LineItems = workingItems,
            SubTotal = runningSubTotal,
            ShippingTotal = remainingShippingTotal,
            PaymentFeeTotal = remainingPaymentFeeTotal,
            CurrencyCode = source.CurrencyCode,
            PresentmentCurrencyCode = source.PresentmentCurrencyCode,
            PresentmentToStoreRate = source.PresentmentToStoreRate,
            PricesIncludeTax = source.PricesIncludeTax,
            IsTaxExempt = source.IsTaxExempt,
            ShippingAddress = source.ShippingAddress,
            BillingAddress = source.BillingAddress,
            SelectedShippingOptionId = source.SelectedShippingOptionId,
            SelectedShippingOptionIds = source.SelectedShippingOptionIds,
            ShippingOptions = remainingShippingOptions,
            SelectedPaymentProviderAlias = source.SelectedPaymentProviderAlias,
            SelectedPaymentMethodAlias = source.SelectedPaymentMethodAlias,
            OrderExtendedData = source.OrderExtendedData,
            CustomerSegmentIds = source.CustomerSegmentIds,
            BasketId = source.BasketId,
            AppliedDiscountIds = source.AppliedDiscountIds,
            Channel = source.Channel,
            MarketId = source.MarketId,
            SelectionMode = source.SelectionMode
        };
    }

    private DiscountCalculationResult? CapCalculationResultToRemaining(
        Discount discount,
        DiscountCalculationResult calculationResult,
        Dictionary<Guid, decimal> remainingLineTotals,
        ref decimal runningSubTotal,
        ref decimal remainingShippingTotal,
        List<DiscountContextShippingOption> remainingShippingOptions,
        IReadOnlyDictionary<Guid, bool> groupRatesIncludeTax,
        ref decimal remainingPaymentFeeTotal,
        string currencyCode,
        out decimal? taxableShippingDiscountAmount)
    {
        taxableShippingDiscountAmount = null;
        if (discount.RewardType == DiscountRewardType.PaymentFee)
        {
            var capped = RoundCurrency(
                Math.Min(Math.Max(0m, calculationResult.PaymentFeeDiscountAmount), remainingPaymentFeeTotal),
                currencyCode);
            if (capped <= 0m)
            {
                return null;
            }

            remainingPaymentFeeTotal = Math.Max(0m, remainingPaymentFeeTotal - capped);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                PaymentFeeDiscountAmount = capped,
                TotalDiscountAmount = capped
            };
        }

        if (discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
        {
            var cappedItems = new List<DiscountedLineItem>();
            var appliedTotal = 0m;

            foreach (var item in calculationResult.DiscountedLineItems)
            {
                var remaining = remainingLineTotals.GetValueOrDefault(item.LineItemId, 0m);
                if (remaining <= 0m)
                {
                    continue;
                }

                var capped = RoundCurrency(
                    Math.Min(Math.Max(0m, item.TotalDiscount), remaining),
                    currencyCode);
                if (capped <= 0m)
                {
                    continue;
                }

                remainingLineTotals[item.LineItemId] = Math.Max(0m, remaining - capped);
                appliedTotal += capped;

                var qty = Math.Max(1, item.DiscountedQuantity);
                var perUnit = RoundCurrency(capped / qty, currencyCode);
                cappedItems.Add(new DiscountedLineItem
                {
                    LineItemId = item.LineItemId,
                    ProductId = item.ProductId,
                    DiscountedQuantity = qty,
                    DiscountPerUnit = perUnit,
                    TotalDiscount = capped,
                    OriginalUnitPrice = item.OriginalUnitPrice,
                    DiscountedUnitPrice = Math.Max(0m, item.OriginalUnitPrice - perUnit)
                });
            }

            appliedTotal = RoundCurrency(appliedTotal, currencyCode);
            if (appliedTotal <= 0m)
            {
                return null;
            }

            runningSubTotal = Math.Max(0m, runningSubTotal - appliedTotal);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                DiscountedLineItems = cappedItems,
                ProductDiscountAmount = appliedTotal,
                TotalDiscountAmount = appliedTotal
            };
        }

        if (discount.Category == DiscountCategory.AmountOffOrder)
        {
            var capped = RoundCurrency(
                Math.Min(Math.Max(0m, calculationResult.OrderDiscountAmount), runningSubTotal),
                currencyCode);
            if (capped <= 0m)
            {
                return null;
            }

            runningSubTotal = Math.Max(0m, runningSubTotal - capped);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                OrderDiscountAmount = capped,
                TotalDiscountAmount = capped
            };
        }

        if (discount.Category == DiscountCategory.FreeShipping)
        {
            var capped = RoundCurrency(
                Math.Min(Math.Max(0m, calculationResult.ShippingDiscountAmount), remainingShippingTotal),
                currencyCode);
            if (capped <= 0m)
            {
                return null;
            }

            if (remainingShippingOptions.Count > 0)
            {
                taxableShippingDiscountAmount = AllocateShippingDiscountAcrossGroups(
                    discount,
                    capped,
                    remainingShippingOptions,
                    groupRatesIncludeTax,
                    currencyCode,
                    mutateOptionCosts: true);
            }

            remainingShippingTotal = Math.Max(0m, remainingShippingTotal - capped);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                ShippingDiscountAmount = capped,
                TotalDiscountAmount = capped
            };
        }

        return calculationResult;
    }

    private decimal? AllocateShippingDiscountAcrossGroups(
        Discount discount,
        decimal shippingDiscountAmount,
        List<DiscountContextShippingOption> shippingOptions,
        IReadOnlyDictionary<Guid, bool> groupRatesIncludeTax,
        string currencyCode,
        bool mutateOptionCosts)
    {
        if (shippingOptions.Count == 0 || shippingDiscountAmount <= 0m)
        {
            return null;
        }

        var config = discount.FreeShippingConfig;
        var allowedList = config?.GetAllowedShippingOptionIdsList();
        var allowedIds = allowedList is { Count: > 0 }
            ? allowedList.ToHashSet()
            : null;
        var maxRateThreshold = config is { ExcludeRatesOverAmount: true, ExcludeRatesOverValue: > 0m }
            ? config.ExcludeRatesOverValue.Value
            : (decimal?)null;
        var matchingOptions = shippingOptions
            .Where(o => o.Cost > 0m &&
                        (!maxRateThreshold.HasValue || o.Cost <= maxRateThreshold.Value) &&
                        (allowedIds == null || (o.ShippingOptionId.HasValue && allowedIds.Contains(o.ShippingOptionId.Value))))
            .ToList();
        var matchingSum = matchingOptions.Sum(o => o.Cost);
        if (matchingSum <= 0m)
        {
            return null;
        }

        var taxableDiscount = 0m;
        var remainingToDeduct = Math.Min(shippingDiscountAmount, matchingSum);
        for (var i = 0; i < matchingOptions.Count && remainingToDeduct > 0m; i++)
        {
            var opt = matchingOptions[i];
            var deduction = i == matchingOptions.Count - 1
                ? Math.Min(opt.Cost, remainingToDeduct)
                : Math.Min(opt.Cost, RoundCurrency(shippingDiscountAmount * (opt.Cost / matchingSum), currencyCode));

            if (mutateOptionCosts)
            {
                opt.Cost = Math.Max(0m, opt.Cost - deduction);
            }

            remainingToDeduct = Math.Max(0m, remainingToDeduct - deduction);
            var optRatesIncludeTax = groupRatesIncludeTax.TryGetValue(opt.GroupId, out var incTax) && incTax;
            if (!optRatesIncludeTax)
            {
                taxableDiscount += deduction;
            }
        }

        return RoundCurrency(taxableDiscount, currencyCode);
    }

    private async Task<(decimal? ShippingAmountOverride, decimal? TaxableShippingAmountOverride)> ResolvePreservedShippingOverridesAsync(
        Basket basket,
        CancellationToken ct)
    {
        // When BasketCalculationService has already stored raw shipping metadata on the basket,
        // omit overrides so BasketCalculationService reuses the raw (pre-VAT-adjustment) shipping
        // when the cart/destination signature matches, or re-quotes cleanly if items/destination changed.
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.ContainsKey(Constants.ExtendedDataKeys.RawQuotedShippingAmount))
        {
            return (null, null);
        }

        // Legacy fallback when no raw shipping metadata is persisted on the basket yet:
        // prefer raw session-quoted shipping costs rather than potentially VAT-adjusted basket.Shipping.
        if (checkoutSessionService != null)
        {
            var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
            if (session.QuotedShippingCosts.Count > 0)
            {
                var rawTotal = session.QuotedShippingCosts.Values.Sum(q => Math.Max(0m, q.Cost));
                var hasTaxInclusiveProvider = session.QuotedShippingCosts.Values.Any(q => q.RatesIncludeTax);
                if (!hasTaxInclusiveProvider)
                {
                    return (rawTotal, rawTotal);
                }

                var taxableSum = session.QuotedShippingCosts.Values
                    .Where(q => !q.RatesIncludeTax)
                    .Sum(q => Math.Max(0m, q.Cost));

                return (rawTotal, Math.Clamp(taxableSum, 0m, rawTotal));
            }
        }

        return (null, null);
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        return storeSettingsService == null
            ? _settings
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
    }

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken ct)
    {
        var currencyCode = (await GetEffectiveSettingsAsync(ct)).StoreCurrencyCode;
        return string.IsNullOrWhiteSpace(currencyCode) ? _settings.StoreCurrencyCode : currencyCode;
    }

    private static decimal GetLineItemAmountForDiscount(
        DiscountValueType lineItemDiscountType,
        Discount discount,
        decimal calculatedAmount)
    {
        // Always return the calculated money amount.
        // The discount percentage/type is preserved separately in ExtendedData metadata.
        return calculatedAmount;
    }

    private static List<PersistedCodeDiscount> SnapshotPersistedCodeDiscounts(Basket basket)
    {
        return basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(li =>
            {
                if (!li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var codeObj) ||
                    !li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var idObj))
                {
                    return null;
                }

                var code = codeObj.UnwrapJsonElement()?.ToString()?.Trim();
                var discountId = ParseGuid(idObj);
                if (string.IsNullOrWhiteSpace(code) || !discountId.HasValue)
                {
                    return null;
                }

                return new PersistedCodeDiscount(discountId.Value, code);
            })
            .Where(x => x != null)
            .Select(x => x!)
            .ToList();
    }

    private static Guid? ParseGuid(object? value)
    {
        return Guid.TryParse(value.UnwrapJsonElement()?.ToString(), out var parsedId)
            ? parsedId
            : null;
    }

    private static List<Guid> ParseGuidList(object? value)
    {
        var unwrapped = value.UnwrapJsonElement();
        if (unwrapped == null)
        {
            return [];
        }

        if (unwrapped is IEnumerable<Guid> enumerable)
        {
            return enumerable.Distinct().ToList();
        }

        var rawValue = unwrapped.ToString();
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return [];
        }

        try
        {
            if (rawValue.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                return JsonSerializer.Deserialize<List<Guid>>(rawValue) ?? [];
            }
        }
        catch (JsonException)
        {
            // Fallback to simple token parsing below.
        }

        return rawValue
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => Guid.TryParse(token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
    }

    private Task<(bool Allowed, string? ErrorMessage)> CheckDiscountCodeRateLimitAsync(Guid basketId)
    {
        var rateLimitKey = $"discount-code-attempts:{basketId}";

        var result = rateLimiter.TryAcquire(rateLimitKey, MAX_DISCOUNT_CODE_ATTEMPTS_PER_MINUTE, DiscountCodeRateLimitWindow);

        if (!result.IsAllowed)
        {
            var retryMessage = result.RetryAfter.HasValue
                ? $" Please wait {result.RetryAfter.Value.TotalSeconds:F0} seconds before trying again."
                : " Please wait a minute before trying again.";
            return Task.FromResult<(bool, string?)>((false, $"Too many discount code attempts.{retryMessage}"));
        }

        return Task.FromResult<(bool, string?)>((true, null));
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

    private static void AddSelectedShippingOptionId(HashSet<Guid> selectedShippingOptionIds, string selection)
    {
        if (SelectionKeyExtensions.TryParse(selection, out var shippingOptionId, out _, out _) &&
            shippingOptionId.HasValue)
        {
            selectedShippingOptionIds.Add(shippingOptionId.Value);
        }
        else if (SelectionKeyExtensions.IsDynamicProvider(selection))
        {
            // Include sentinel Guid.Empty so FreeShipping AllowedShippingOptionIds checks
            // fail closed when any active group in a multi-warehouse basket uses a dynamic carrier.
            selectedShippingOptionIds.Add(Guid.Empty);
        }
    }
}
