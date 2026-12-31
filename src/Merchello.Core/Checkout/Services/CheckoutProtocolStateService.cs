using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Projects checkout basket and session state into protocol-facing session snapshots (e.g. UCP v2026-08-25).
/// Enforces exact totals accounting identity (sum of non-total entries == total), single-source-of-truth
/// tax calculations, accurate lifecycle statuses, and actionable RFC 9535 messages.
/// </summary>
public class CheckoutProtocolStateService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICheckoutSessionService checkoutSessionService,
    Lazy<ICheckoutService> checkoutService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<CheckoutProtocolStateService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IPresentmentTotalsService? presentmentTotalsService = null,
    IBasketCalculationService? basketCalculationService = null,
    ITaxProviderManager? taxProviderManager = null,
    ITaxService? taxService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ICheckoutProtocolStateService
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<CheckoutSessionState?> GetSessionStateAsync(
        GetSessionStateParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basketId = parameters.BasketId;

        Basket? basket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            basket = await scope.ExecuteWithContextAsync(async db =>
                await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
            scope.Complete();
        }

        if (basket == null)
        {
            return null;
        }

        var session = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);

        // Calculate order groups for fulfillment when shipping country is known
        OrderGroupingResult? orderGroups = null;
        if (!string.IsNullOrEmpty(basket.ShippingAddress.CountryCode))
        {
            // Ensure session shipping address reflects basket shipping address for stateless API flows
            if (string.IsNullOrEmpty(session.ShippingAddress.CountryCode))
            {
                session.ShippingAddress = basket.ShippingAddress;
            }

            orderGroups = await checkoutService.Value.GetOrderGroupsAsync(
                new GetOrderGroupsParameters
                {
                    Basket = basket,
                    Session = session
                },
                cancellationToken);

            foreach (var error in orderGroups.Errors)
            {
                if (!basket.Errors.Any(e => e.Message == error))
                {
                    var isStockError = orderGroups.StockErrors.Contains(error);
                    basket.Errors.Add(new BasketError
                    {
                        Message = error,
                        IsShippingError = !isStockError,
                        IsStockError = isStockError
                    });
                }
            }
        }

        // Map messages (basket errors + transient operation messages + actionable completeness messages)
        var messages = MapProtocolMessages(basket, session, orderGroups, parameters.AdditionalMessages);

        // Determine canonical UCP session status
        var status = DetermineSessionStatus(basket, session, orderGroups, messages);

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var effectiveStoreCurrency = effectiveSettings.StoreCurrencyCode;
        var requestedCurrencyCode = string.IsNullOrWhiteSpace(basket.Currency)
            ? effectiveStoreCurrency
            : basket.Currency.Trim().ToUpperInvariant();
        var (currencyCode, pricingRate) = await ResolvePricingRateAsync(requestedCurrencyCode, effectiveStoreCurrency, cancellationToken);

        var effectivePricesIncludeTax = basket.GetPricesIncludeTax(effectiveSettings.PricesIncludeTax);
        var lineItems = MapLineItems(basket, currencyCode, effectiveStoreCurrency, pricingRate, effectivePricesIncludeTax);
        var effectiveShippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(
            basket,
            effectiveSettings);
        var totals = MapTotals(
            basket,
            await CalculateTotalsAsync(basket, session, orderGroups, currencyCode, effectiveStoreCurrency, pricingRate, cancellationToken),
            lineItems,
            currencyCode,
            effectiveStoreCurrency,
            pricingRate,
            effectivePricesIncludeTax,
            effectiveShippingPricesIncludeTax);
        var discounts = MapDiscounts(basket, currencyCode, effectiveStoreCurrency, pricingRate, effectivePricesIncludeTax);

        var isTerminal = status is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled;
        var storePathPrefix = StoreUrlHelper.ExtractPathPrefix(effectiveSettings.Store?.WebsiteUrl);

        return new CheckoutSessionState
        {
            SessionId = basketId.ToString(),
            Status = status,
            CreatedAt = basket.DateCreated,
            UpdatedAt = basket.DateUpdated,
            ExpiresAt = (session.CreatedAt == default ? basket.DateCreated : session.CreatedAt).AddHours(6),
            Currency = currencyCode,
            LineItems = lineItems,
            BillingAddress = MapAddress(basket.BillingAddress),
            ShippingAddress = MapAddress(basket.ShippingAddress),
            ShippingSameAsBilling = BillingAddressBox.IsTicked(session, basket.BillingAddress, basket.ShippingAddress),
            Discounts = discounts,
            Fulfillment = await MapFulfillmentAsync(
                basket,
                orderGroups,
                session,
                currencyCode,
                effectiveStoreCurrency,
                pricingRate,
                effectiveSettings,
                effectivePricesIncludeTax,
                effectiveShippingPricesIncludeTax,
                cancellationToken),
            Totals = totals,
            Messages = messages,
            ContinueUrl = isTerminal ? null : $"{storePathPrefix}/checkout/{basketId}",
            BuyerEmail = FirstNonEmpty(basket.BillingAddress.Email, basket.ShippingAddress.Email, session.BillingAddress.Email)
        };
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    private static string DetermineSessionStatus(
        Basket basket,
        CheckoutSession session,
        OrderGroupingResult? orderGroups,
        IReadOnlyList<CheckoutMessageState> messages)
    {
        // Per UCP v2026-08-25: any requires_buyer_input or requires_buyer_review error escalates to requires_escalation
        if (messages.Any(m =>
                string.Equals(m.Type, ProtocolMessageTypes.Error, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(m.Severity, ProtocolMessageSeverities.RequiresBuyerInput, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(m.Severity, ProtocolMessageSeverities.RequiresBuyerReview, StringComparison.OrdinalIgnoreCase))))
        {
            return ProtocolSessionStatuses.RequiresEscalation;
        }

        // Once an invoice has been created and payment is still pending/in-progress
        if (session.InvoiceId.HasValue)
        {
            return ProtocolSessionStatuses.CompleteInProgress;
        }

        // Any error message (including recoverable validation/stock/shipping/completeness errors) -> incomplete
        if (messages.Any(m => string.Equals(m.Type, ProtocolMessageTypes.Error, StringComparison.OrdinalIgnoreCase)))
        {
            return ProtocolSessionStatuses.Incomplete;
        }

        var productItems = basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ToList();
        if (productItems.Count == 0)
        {
            return ProtocolSessionStatuses.Incomplete;
        }

        var buyerEmail = FirstNonEmpty(basket.BillingAddress.Email, basket.ShippingAddress.Email, session.BillingAddress.Email);
        if (string.IsNullOrWhiteSpace(buyerEmail))
        {
            return ProtocolSessionStatuses.Incomplete;
        }

        var hasPhysicalProducts = productItems.Any(li => !IsDigitalProduct(li));
        if (hasPhysicalProducts)
        {
            if (string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
            {
                return ProtocolSessionStatuses.Incomplete;
            }

            if (orderGroups == null || orderGroups.Groups.Count == 0)
            {
                return ProtocolSessionStatuses.Incomplete;
            }

            var allGroupsHaveSelection = orderGroups.Groups
                .All(g => !string.IsNullOrEmpty(g.SelectedShippingOptionId) ||
                          session.SelectedShippingOptions.ContainsKey(g.GroupId));

            if (!allGroupsHaveSelection)
            {
                return ProtocolSessionStatuses.Incomplete;
            }
        }

        return ProtocolSessionStatuses.ReadyForComplete;
    }

    private static bool IsDigitalProduct(LineItem li)
    {
        if (!li.ExtendedData.TryGetValue("IsDigital", out var isDigital))
        {
            return false;
        }

        var unwrapped = isDigital.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private IReadOnlyList<CheckoutLineItemState> MapLineItems(
        Basket basket,
        string currencyCode,
        string storeCurrencyCode,
        decimal pricingRate,
        bool pricesIncludeTax)
    {
        var linkedDiscountsByLineItemId = CalculateLinkedDiscountsByLineItemId(basket, pricesIncludeTax);

        return basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product)
            .Select(li =>
            {
                var hasFixedPrice = li.HasMatchingPresentmentOverride(currencyCode);
                var unitDisplayAmount = hasFixedPrice
                    ? currencyService.Round(li.ToContainerAmount(li.PresentmentUnitPriceOverride!.Value, pricesIncludeTax), currencyCode)
                    : ConvertAmountForDisplay(li.ToContainerAmount(li.Amount, pricesIncludeTax), currencyCode, storeCurrencyCode, pricingRate);
                // An invoice converts the price of one and multiplies it, so the lines add up to its subtotal
                var lineGrossDisplayAmount = hasFixedPrice ||
                                             !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase)
                    ? currencyService.Round(unitDisplayAmount * li.Quantity, currencyCode)
                    : li.ToContainerAmount(li.Amount * li.Quantity, pricesIncludeTax);
                var lineDiscount = linkedDiscountsByLineItemId.GetValueOrDefault(li.Id) * li.GetDestinationTaxFactor();

                // The totals hold the destination's tax, so the lines do too
                unitDisplayAmount = li.ToDestinationAmount(unitDisplayAmount, currencyService, currencyCode);
                lineGrossDisplayAmount = li.ToDestinationAmount(lineGrossDisplayAmount, currencyService, currencyCode);

                var unitPriceMinor = ToMinorUnits(unitDisplayAmount, currencyCode);
                var subtotalMinor = ToMinorUnits(lineGrossDisplayAmount, currencyCode);
                var discountMinor = ToMinorUnits(ConvertAmountForDisplay(lineDiscount, currencyCode, storeCurrencyCode, pricingRate), currencyCode);
                var finalTotalMinor = Math.Max(0L, subtotalMinor - discountMinor);

                return new CheckoutLineItemState
                {
                    LineItemId = li.Id.ToString(),
                    ProductId = li.ProductId?.ToString(),
                    VariantId = li.ExtendedData.TryGetValue("VariantId", out var vid)
                        ? vid.UnwrapJsonElement()?.ToString()
                        : li.ProductId?.ToString(),
                    Sku = li.Sku ?? string.Empty,
                    Name = li.Name ?? string.Empty,
                    Description = li.ExtendedData.TryGetValue("Description", out var desc)
                        ? desc.UnwrapJsonElement()?.ToString()
                        : null,
                    Quantity = li.Quantity,
                    UnitPrice = unitPriceMinor,
                    LineTotal = subtotalMinor,
                    DiscountAmount = discountMinor,
                    // Do not locally re-calculate tax on line items; tax is authoritative at basket level via ITaxOrchestrationService
                    TaxAmount = 0,
                    FinalTotal = finalTotalMinor,
                    RequiresShipping = !IsDigitalProduct(li),
                    ImageUrl = li.ExtendedData.TryGetValue("ImageUrl", out var img)
                        ? img.UnwrapJsonElement()?.ToString()
                        : null,
                    ProductUrl = li.ExtendedData.TryGetValue("ProductUrl", out var url)
                        ? url.UnwrapJsonElement()?.ToString()
                        : null,
                    SelectedOptions = MapLineItemOptions(li)
                };
            })
            .ToList();
    }

    private static Dictionary<Guid, decimal> CalculateLinkedDiscountsByLineItemId(Basket basket, bool pricesIncludeTax)
    {
        var productItems = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var result = new Dictionary<Guid, decimal>();

        foreach (var discountItem in basket.LineItems.Where(li => li.LineItemType == LineItemType.Discount))
        {
            if (discountItem.IsShippingDiscount())
            {
                continue;
            }

            var linkedItem = FindLinkedProductLineItem(discountItem, productItems);
            if (linkedItem == null)
            {
                continue;
            }

            var resolved = discountItem.ToContainerDiscountAmount(
                DisplayCurrencyExtensions.ResolveDiscountAmount(discountItem, linkedItem, basket.SubTotal),
                linkedItem,
                pricesIncludeTax);
            if (resolved <= 0m)
            {
                continue;
            }

            var lineGross = linkedItem.ToContainerAmount(linkedItem.Amount * linkedItem.Quantity, pricesIncludeTax);
            var current = result.GetValueOrDefault(linkedItem.Id);
            result[linkedItem.Id] = Math.Min(lineGross, current + resolved);
        }

        return result;
    }

    private static LineItem? FindLinkedProductLineItem(LineItem discountItem, IReadOnlyList<LineItem> productItems)
    {
        var parentId = discountItem.GetParentLineItemId();
        if (parentId.HasValue)
        {
            return productItems.FirstOrDefault(p => p.Id == parentId.Value);
        }

        if (!string.IsNullOrEmpty(discountItem.DependantLineItemSku))
        {
            return productItems.FirstOrDefault(p =>
                string.Equals(p.Sku, discountItem.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static IReadOnlyList<CheckoutLineItemOption>? MapLineItemOptions(LineItem li)
    {
        var selectedOptions = li.GetSelectedOptions();
        if (selectedOptions.Count > 0)
        {
            return selectedOptions
                .Select(o => new CheckoutLineItemOption
                {
                    Name = o.OptionName,
                    Value = o.ValueName
                })
                .ToList();
        }

        return null;
    }

    private static CheckoutAddressState? MapAddress(Address address)
    {
        if (string.IsNullOrWhiteSpace(address.CountryCode) &&
            string.IsNullOrWhiteSpace(address.AddressOne) &&
            string.IsNullOrWhiteSpace(address.TownCity) &&
            string.IsNullOrWhiteSpace(address.PostalCode) &&
            string.IsNullOrWhiteSpace(address.Name) &&
            string.IsNullOrWhiteSpace(address.Email))
        {
            return null;
        }

        var nameParts = (address.Name ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

        return new CheckoutAddressState
        {
            FirstName = nameParts.Length > 0 ? nameParts[0] : null,
            LastName = nameParts.Length > 1 ? nameParts[1] : null,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState.Name,
            RegionCode = address.CountyState.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Phone = address.Phone,
            Email = address.Email
        };
    }

    private IReadOnlyList<CheckoutDiscountState> MapDiscounts(
        Basket basket,
        string currencyCode,
        string storeCurrencyCode,
        decimal pricingRate,
        bool pricesIncludeTax)
    {
        var productItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product)
            .ToList();
        var productIndexById = productItems
            .Select((item, idx) => (item.Id, idx))
            .ToDictionary(x => x.Id, x => x.idx);

        var discountItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();

        var grouped = discountItems
            .GroupBy(li =>
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj) &&
                Guid.TryParse(discountIdObj.UnwrapJsonElement()?.ToString(), out var parsedDiscountId)
                    ? parsedDiscountId.ToString()
                    : li.Id.ToString());

        var results = new List<CheckoutDiscountState>();
        var priority = 1;

        foreach (var group in grouped)
        {
            var first = group.First();
            var totalStoreAmount = 0m;
            var allocations = new List<DiscountAllocation>();
            var allLinked = true;

            foreach (var li in group)
            {
                var isShipping = li.IsShippingDiscount();
                var linkedItem = isShipping
                    ? null
                    : FindLinkedProductLineItem(li, productItems);
                var resolvedStoreAmount = li.ToContainerDiscountAmount(
                    DisplayCurrencyExtensions.ResolveDiscountAmount(li, linkedItem, basket.SubTotal),
                    linkedItem,
                    pricesIncludeTax) * li.GetDiscountTaxFactor(linkedItem, basket.LineItems, pricesIncludeTax);
                totalStoreAmount += resolvedStoreAmount;

                var allocMinor = ToMinorUnits(
                    Math.Abs(ConvertAmountForDisplay(resolvedStoreAmount, currencyCode, storeCurrencyCode, pricingRate)),
                    currencyCode);

                if (allocMinor <= 0)
                {
                    continue;
                }

                if (linkedItem != null && productIndexById.TryGetValue(linkedItem.Id, out var itemIndex))
                {
                    // RFC 9535 positional JSONPath per UCP v2026-08-25 discount.json
                    allocations.Add(new DiscountAllocation
                    {
                        Target = $"$.line_items[{itemIndex}]",
                        Amount = allocMinor
                    });
                }
                else if (isShipping)
                {
                    allLinked = false;
                    allocations.Add(new DiscountAllocation
                    {
                        Target = "$.totals[?@.type == \"fulfillment\"]",
                        Amount = allocMinor
                    });
                }
                else
                {
                    allLinked = false;
                    allocations.Add(new DiscountAllocation
                    {
                        Target = "$.totals[?@.type == \"subtotal\"]",
                        Amount = allocMinor
                    });
                }
            }

            var totalMinor = ToMinorUnits(
                Math.Abs(ConvertAmountForDisplay(totalStoreAmount, currencyCode, storeCurrencyCode, pricingRate)),
                currencyCode);

            // Enforce UCP invariant: sum(allocations[].amount) == applied.amount
            if (allocations.Count > 0)
            {
                var allocSum = allocations.Sum(a => a.Amount);
                var diff = totalMinor - allocSum;
                if (diff != 0)
                {
                    var last = allocations[^1];
                    allocations[^1] = new DiscountAllocation
                    {
                        Target = last.Target,
                        Amount = Math.Max(0L, last.Amount + diff)
                    };
                }
            }

            var code = first.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var codeObj)
                ? codeObj.UnwrapJsonElement()?.ToString()
                : null;

            results.Add(new CheckoutDiscountState
            {
                DiscountId = group.Key,
                Code = code,
                Name = first.Name ?? "Discount",
                Type = MapDiscountType(
                    first.ExtendedData.TryGetValue("PromotionalDiscountValueType", out var promoValueTypeObj)
                        ? promoValueTypeObj.UnwrapJsonElement()?.ToString()
                        : first.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var valueTypeObj)
                            ? valueTypeObj.UnwrapJsonElement()?.ToString()
                            : null,
                    first.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCategory, out var categoryObj)
                        ? categoryObj.UnwrapJsonElement()?.ToString()
                        : null),
                Amount = totalMinor,
                IsAutomatic = string.IsNullOrWhiteSpace(code),
                Method = allLinked && allocations.Count > 0
                    ? ProtocolDiscountAllocationMethods.Each
                    : ProtocolDiscountAllocationMethods.Across,
                Priority = priority++,
                Allocation = allocations.Count > 0 ? allocations : null
            });
        }

        return results;
    }

    private static string MapDiscountType(string? valueType, string? category)
    {
        var normalizedCategory = category?.Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        if (normalizedCategory is "freeshipping")
        {
            return ProtocolDiscountTypes.FreeShipping;
        }

        if (normalizedCategory is "buyxgety")
        {
            return ProtocolDiscountTypes.BuyXGetY;
        }

        return valueType?.ToLowerInvariant() switch
        {
            "percentage" => ProtocolDiscountTypes.Percentage,
            _ => ProtocolDiscountTypes.FixedAmount
        };
    }

    private async Task<CheckoutFulfillmentState?> MapFulfillmentAsync(
        Basket basket,
        OrderGroupingResult? orderGroups,
        CheckoutSession? session,
        string currency,
        string storeCurrencyCode,
        decimal pricingRate,
        MerchelloSettings effectiveSettings,
        bool effectivePricesIncludeTax,
        bool effectiveShippingPricesIncludeTax,
        CancellationToken ct)
    {
        var hasShippingAddress = !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode);
        if ((orderGroups?.Groups == null || orderGroups.Groups.Count == 0) && !hasShippingAddress)
        {
            return null;
        }

        var destCountry = !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode)
            ? basket.ShippingAddress.CountryCode
            : effectiveSettings.DefaultShippingCountry;
        var destRegion = basket.ShippingAddress.CountyState?.RegionCode;
        var isTaxExempt = BasketTaxExemption.IsExempt(basket);
        var enableCrossBorderDynamicVat = effectiveShippingPricesIncludeTax &&
                                          !isTaxExempt &&
                                          effectiveSettings.ReplacesHomeTax(destCountry);

        decimal? homeShippingTaxRate = null;
        var isShippingTaxable = !isTaxExempt;
        decimal? destShippingTaxRate = isTaxExempt ? 0m : basket.EffectiveShippingTaxRate;

        if (effectiveShippingPricesIncludeTax && (isTaxExempt || enableCrossBorderDynamicVat))
        {
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                basket.StoreId,
                multiStoreService,
                ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var protectedData = basket.GetProtectedExtendedData();
            homeShippingTaxRate = HomeShippingTaxRateHelper.ReadProtectedHomeShippingTaxRate(protectedData);

            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            if (!homeShippingTaxRate.HasValue && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, ct);
                homeShippingTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
            }

            if (!isTaxExempt && taxProviderManager != null && !string.IsNullOrWhiteSpace(destCountry))
            {
                var destShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(destCountry, destRegion, ct);
                if (destShipConfig.Mode == ShippingTaxMode.NotTaxed)
                {
                    isShippingTaxable = false;
                    destShippingTaxRate = 0m;
                }
                else if (destShipConfig.Mode == ShippingTaxMode.FixedRate && destShipConfig.Rate.HasValue)
                {
                    isShippingTaxable = true;
                    destShippingTaxRate = Math.Max(0m, destShipConfig.Rate.Value);
                }
            }

            if ((!homeShippingTaxRate.HasValue || (isShippingTaxable && !destShippingTaxRate.HasValue)) &&
                basket.LineItems.Count > 0)
            {
                Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
                if (isTaxExempt && !homeShippingTaxRate.HasValue && taxService != null)
                {
                    homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
                    foreach (var groupId in basket.LineItems
                                 .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                                 .Select(li => li.TaxGroupId!.Value)
                                 .Distinct())
                    {
                        homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, ct);
                    }
                }

                var (proportionalHomeRate, proportionalDestRate) = HomeShippingTaxRateHelper.ResolveProportionalShippingRates(
                    basket.LineItems,
                    effectivePricesIncludeTax,
                    homeTaxRatesByGroup);
                homeShippingTaxRate ??= proportionalHomeRate;
                if (isShippingTaxable)
                {
                    destShippingTaxRate ??= proportionalDestRate;
                }
            }
        }

        var mappedAddress = MapAddress(basket.ShippingAddress);
        List<FulfillmentDestinationState>? destinations = mappedAddress != null
            ?
            [
                new FulfillmentDestinationState
                {
                    Id = "dest_1",
                    Type = "shipping_address",
                    Address = mappedAddress
                }
            ]
            : null;

        var groups = orderGroups?.Groups ?? [];
        var allLineItemIds = groups.Count > 0
            ? groups.SelectMany(g => g.LineItems.Select(li => li.LineItemId.ToString())).Distinct().ToList()
            : basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Product && !IsDigitalProduct(li))
                .Select(li => li.Id.ToString())
                .ToList();

        return new CheckoutFulfillmentState
        {
            Methods =
            [
                new FulfillmentMethodState
                {
                    MethodId = "method_shipping",
                    Type = ProtocolFulfillmentTypes.Shipping,
                    LineItemIds = allLineItemIds,
                    Destinations = destinations,
                    SelectedDestinationId = destinations != null ? "dest_1" : null,
                    Groups = groups.Select(g => new FulfillmentGroupState
                    {
                        GroupId = g.GroupId.ToString(),
                        GroupName = g.GroupName,
                        LineItemIds = g.LineItems.Select(li => li.LineItemId.ToString()).ToList(),
                        SelectedOptionId = g.SelectedShippingOptionId
                            ?? (session?.SelectedShippingOptions.TryGetValue(g.GroupId, out var selId) == true
                                ? selId
                                : null),
                        Options = g.AvailableShippingOptions.Select(opt =>
                        {
                            var presentmentCost = ConvertAmountForDisplay(opt.Cost, currency, storeCurrencyCode, pricingRate);
                            var adjustedCost = HomeShippingTaxRateHelper.ApplyShippingOptionTaxAdjustment(
                                presentmentCost,
                                currency,
                                currencyService,
                                shippingPricesIncludeTax: effectiveShippingPricesIncludeTax,
                                displayPricesIncTax: false,
                                isTaxExempt: isTaxExempt,
                                isShippingTaxable: isShippingTaxable,
                                enableCrossBorderDynamicVat: enableCrossBorderDynamicVat,
                                homeShippingTaxRate: homeShippingTaxRate,
                                destinationShippingTaxRate: destShippingTaxRate,
                                ratesIncludeTax: opt.RatesIncludeTax);

                            return new FulfillmentOptionState
                            {
                                OptionId = opt.SelectionKey,
                                Title = opt.Name,
                                Description = opt.DeliveryTimeDescription,
                                Amount = ToMinorUnits(adjustedCost, currency),
                                Currency = currency,
                                EstimatedDeliveryDays = opt.DaysTo > 0 ? opt.DaysTo : null
                            };
                        }).ToList()
                    }).ToList()
                }
            ]
        };
    }

    /// <summary>
    /// What the shopper pays, as the invoice will say it. The tax and the rounding of an invoice are worked out in the
    /// currency of the shopper, so amounts in the store currency must not simply be converted.
    /// </summary>
    private async Task<PresentmentTotals> CalculateTotalsAsync(
        Basket basket,
        CheckoutSession session,
        OrderGroupingResult? orderGroups,
        string currency,
        string storeCurrency,
        decimal pricingRate,
        CancellationToken ct)
    {
        if (!string.Equals(currency, storeCurrency, StringComparison.OrdinalIgnoreCase) &&
            presentmentTotalsService != null)
        {
            var (shipping, taxableShipping) = PresentmentTotalsService.GetStoreShipping(basket);
            return await presentmentTotalsService.CalculateAsync(
                new PresentmentTotalsParameters
                {
                    Basket = basket,
                    ShippingAmount = shipping,
                    TaxableShippingAmount = taxableShipping,
                    ShippingCountryCode = basket.ShippingAddress.CountryCode,
                    ShippingRegionCode = basket.ShippingAddress.CountyState?.RegionCode,
                    PresentmentCurrency = currency,
                    StoreCurrency = storeCurrency,
                    PricingRate = pricingRate,
                    OrderShipping = await GetOrderShippingAsync(orderGroups, session, ct)
                },
                ct);
        }

        decimal Convert(decimal amount) => ConvertAmountForDisplay(amount, currency, storeCurrency, pricingRate);
        var shown = Convert(basket.Shipping);
        return new PresentmentTotals(Convert(basket.SubTotal), Convert(basket.Discount), shown, shown, 0m, Convert(basket.Tax), Convert(basket.Total),
            Convert(basket.ResolveAdjustmentsAfterTax()));
    }

    private async Task<List<OrderShippingAmount>?> GetOrderShippingAsync(
        OrderGroupingResult? orderGroups,
        CheckoutSession session,
        CancellationToken ct)
    {
        if (basketCalculationService == null || orderGroups is not { Success: true, Groups.Count: > 1 })
        {
            return null;
        }

        var providerRatesIncludeTax = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        List<OrderShippingAmount> amounts = [];
        foreach (var group in orderGroups.Groups)
        {
            var key = session.SelectedShippingOptions.GetValueOrDefault(group.GroupId) ?? group.SelectedShippingOptionId;
            if (group.AvailableShippingOptions.FirstOrDefault(o => string.Equals(o.SelectionKey, key, StringComparison.OrdinalIgnoreCase))
                is { Cost: > 0m } selected)
            {
                amounts.Add(new OrderShippingAmount(
                    selected.Cost,
                    IsTaxable: !await basketCalculationService.DoesShippingProviderIncludeTaxAsync(selected.ProviderKey, providerRatesIncludeTax, ct)));
            }
        }

        return amounts;
    }

    private CheckoutTotalsState MapTotals(
        Basket basket,
        PresentmentTotals totals,
        IReadOnlyList<CheckoutLineItemState> mappedLineItems,
        string currency,
        string storeCurrencyCode,
        decimal pricingRate,
        bool pricesIncludeTax,
        bool shippingPricesIncludeTax)
    {
        var (subTotal, discount) = (totals.SubTotal, totals.Discount);
        if (basket.LineItems.Any(li => li.GetReplacedHomeTaxRate().HasValue))
        {
            // These hold the home country's tax. The lines and the total hold the destination's.
            var prices = ShownLinePrices.For(basket, pricesIncludeTax, BasketTaxExemption.IsExempt(basket), storeCurrencyCode, currencyService);
            subTotal = ConvertAmountForDisplay(prices.SubTotal, currency, storeCurrencyCode, pricingRate);
            discount = ConvertAmountForDisplay(prices.Discount, currency, storeCurrencyCode, pricingRate);
        }

        var subtotalMinor = ToMinorUnits(subTotal, currency);
        var itemsDiscountMinor = mappedLineItems.Sum(li => li.DiscountAmount);
        var totalDiscountMinor = ToMinorUnits(discount, currency);
        var orderLevelDiscountMinor = Math.Max(0L, totalDiscountMinor - itemsDiscountMinor);
        var shippingMinor = ToMinorUnits(totals.Shipping, currency);
        var feeMinor = ToMinorUnits(ConvertAmountForDisplay(basket.PaymentFee ?? 0m, currency, storeCurrencyCode, pricingRate), currency);
        var taxMinor = ToMinorUnits(totals.Tax, currency);
        var totalMinor = ToMinorUnits(totals.Total, currency);

        // Enforce UCP v2026-08-25 accounting identity without double-taxing tax-inclusive (gross) baskets:
        // subtotal + (-items_discount) + (-discount) + fulfillment + fee + tax == total
        var computedSum = subtotalMinor - itemsDiscountMinor - orderLevelDiscountMinor + shippingMinor + feeMinor + taxMinor;
        var (adjustmentMinor, totalBeforeMinor) = AdjustmentAfterTax.TakeOff(
            ToMinorUnits(totals.AdjustmentAfterTax, currency),
            totalMinor,
            pricesIncludeTax ? computedSum - taxMinor : computedSum);
        if ((pricesIncludeTax || shippingPricesIncludeTax) && computedSum > totalBeforeMinor)
        {
            // Under tax-inclusive pricing, separate embedded shipping VAT from embedded product VAT so
            // fulfillment reflects net shipping and subtotal reflects net goods.
            var excess = computedSum - totalBeforeMinor;
            if (shippingPricesIncludeTax && shippingMinor > 0)
            {
                long embeddedShippingVat;
                if (basket.EffectiveShippingTaxRate is > 0m)
                {
                    var netShip = Math.Round(shippingMinor / (1m + (basket.EffectiveShippingTaxRate.Value / 100m)), 0, MidpointRounding.AwayFromZero);
                    embeddedShippingVat = Math.Max(0L, shippingMinor - (long)netShip);
                }
                else
                {
                    var grossBase = Math.Max(1L, Math.Max(0L, subtotalMinor - itemsDiscountMinor - orderLevelDiscountMinor) + shippingMinor);
                    embeddedShippingVat = (long)Math.Round(excess * ((decimal)shippingMinor / grossBase), 0, MidpointRounding.AwayFromZero);
                }

                var reduceShipping = Math.Min(excess, Math.Min(embeddedShippingVat, shippingMinor));
                shippingMinor -= reduceShipping;
                excess -= reduceShipping;
            }

            if (excess > 0 && subtotalMinor > 0)
            {
                var reduceSubtotal = Math.Min(excess, subtotalMinor);
                subtotalMinor -= reduceSubtotal;
                excess -= reduceSubtotal;
            }

            if (excess > 0 && shippingMinor > 0)
            {
                var reduceShipping = Math.Min(excess, shippingMinor);
                shippingMinor -= reduceShipping;
            }

            computedSum = subtotalMinor - itemsDiscountMinor - orderLevelDiscountMinor + shippingMinor + feeMinor + taxMinor;
        }

        // The total is what is charged. The parts are rounded each, so they carry the difference.
        var roundingDrift = totalBeforeMinor - computedSum;
        if (taxMinor > 0 && taxMinor + roundingDrift >= 0)
        {
            taxMinor += roundingDrift;
        }
        else if (roundingDrift > 0)
        {
            subtotalMinor += roundingDrift;
        }
        else
        {
            orderLevelDiscountMinor -= roundingDrift;
        }

        // Per totals.json: ALWAYS emit exactly one subtotal and exactly one total
        var breakdown = new List<CheckoutTotalBreakdown>
        {
            new() { Label = "Subtotal", Amount = subtotalMinor, Type = "subtotal" }
        };

        if (itemsDiscountMinor > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Items Discount", Amount = -itemsDiscountMinor, Type = "items_discount" });
        }

        if (orderLevelDiscountMinor > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Discount", Amount = -orderLevelDiscountMinor, Type = "discount" });
        }

        if (shippingMinor > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Shipping", Amount = shippingMinor, Type = "fulfillment" });
        }

        if (feeMinor > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Payment Fee", Amount = feeMinor, Type = "fee" });
        }

        if (taxMinor > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Tax", Amount = taxMinor, Type = "tax" });
        }

        AdjustmentAfterTax.AddRow(breakdown, adjustmentMinor);
        breakdown.Add(new CheckoutTotalBreakdown { Label = "Total", Amount = totalMinor, Type = "total" });

        return new CheckoutTotalsState
        {
            Subtotal = subtotalMinor,
            ItemsDiscount = itemsDiscountMinor,
            Discount = orderLevelDiscountMinor,
            Fulfillment = shippingMinor,
            Fee = feeMinor,
            Tax = taxMinor,
            Adjustment = adjustmentMinor,
            Total = totalMinor,
            Currency = currency,
            Breakdown = breakdown
        };
    }

    private static IReadOnlyList<CheckoutMessageState> MapProtocolMessages(
        Basket basket,
        CheckoutSession session,
        OrderGroupingResult? orderGroups,
        IReadOnlyList<CheckoutMessageState>? additionalMessages)
    {
        var messages = new List<CheckoutMessageState>();

        if (additionalMessages is { Count: > 0 })
        {
            messages.AddRange(additionalMessages);
        }

        foreach (var e in basket.Errors)
        {
            messages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = e.IsShippingError
                    ? ProtocolMessageCodes.AddressUndeliverable
                    : (e.IsStockError || e.RelatedLineItemId.HasValue
                        ? ProtocolMessageCodes.OutOfStock
                        : ProtocolMessageCodes.Missing),
                Path = e.RelatedLineItemId.HasValue
                    ? $"$.line_items[?@.id=='{e.RelatedLineItemId}']"
                    : (e.IsShippingError ? "$.fulfillment" : null),
                Content = e.Message ?? "An error occurred.",
                Severity = ProtocolMessageSeverities.Recoverable
            });
        }

        // Emit actionable recoverable messages per UCP v2026-08-25 so platforms know exactly what to supply next
        if (!session.InvoiceId.HasValue)
        {
            var productItems = basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ToList();
            if (productItems.Count == 0 && !messages.Any(m => m.Path == "$.line_items"))
            {
                messages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Missing,
                    Path = "$.line_items",
                    Content = "At least one line item is required.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
            }

            var buyerEmail = FirstNonEmpty(basket.BillingAddress.Email, basket.ShippingAddress.Email, session.BillingAddress.Email);
            if (string.IsNullOrWhiteSpace(buyerEmail))
            {
                messages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Missing,
                    Path = "$.buyer.email",
                    Content = "Buyer email address is required.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
            }

            var hasPhysicalProducts = productItems.Any(li => !IsDigitalProduct(li));
            if (hasPhysicalProducts)
            {
                if (string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
                {
                    messages.Add(new CheckoutMessageState
                    {
                        Type = ProtocolMessageTypes.Error,
                        Code = ProtocolMessageCodes.Missing,
                        Path = "$.fulfillment.methods[0].destinations",
                        Content = "A shipping destination address is required for physical items.",
                        Severity = ProtocolMessageSeverities.Recoverable
                    });
                }
                else if (orderGroups?.Groups is { Count: > 0 })
                {
                    for (var i = 0; i < orderGroups.Groups.Count; i++)
                    {
                        var group = orderGroups.Groups[i];
                        var hasSelection = !string.IsNullOrEmpty(group.SelectedShippingOptionId) ||
                                           session.SelectedShippingOptions.ContainsKey(group.GroupId);
                        if (!hasSelection)
                        {
                            messages.Add(new CheckoutMessageState
                            {
                                Type = ProtocolMessageTypes.Error,
                                Code = ProtocolMessageCodes.Missing,
                                Path = $"$.fulfillment.methods[0].groups[{i}].selected_option_id",
                                Content = $"Select a shipping option for '{group.GroupName}'.",
                                Severity = ProtocolMessageSeverities.Recoverable
                            });
                        }
                    }
                }
            }
        }

        return messages;
    }

    private async Task<(string EffectiveCurrencyCode, decimal PricingRate)> ResolvePricingRateAsync(
        string currencyCode,
        string effectiveStoreCurrency,
        CancellationToken cancellationToken)
    {
        if (string.Equals(currencyCode, effectiveStoreCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (effectiveStoreCurrency, 1m);
        }

        // The rate that the invoice will use. The other direction is rounded on its own and gives other cents.
        if (await exchangeRateCache.GetRateQuoteAsync(currencyCode, effectiveStoreCurrency, cancellationToken) is { Rate: > 0m } quote)
        {
            return (currencyCode, quote.Rate);
        }

        var rate = await exchangeRateCache.GetRateAsync(effectiveStoreCurrency, currencyCode, cancellationToken);
        if (rate is > 0m)
        {
            return (currencyCode, 1m / rate.Value);
        }

        logger.LogWarning(
            "No exchange rate available for protocol session display conversion {StoreCurrency}->{DisplayCurrency}; falling back to store currency {StoreCurrency}.",
            effectiveStoreCurrency,
            currencyCode,
            effectiveStoreCurrency);
        return (effectiveStoreCurrency, 1m);
    }

    private decimal ConvertAmountForDisplay(
        decimal storeAmount,
        string currencyCode,
        string storeCurrencyCode,
        decimal pricingRate)
    {
        if (string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return storeAmount;
        }

        return currencyService.ConvertToPresentmentCurrency(storeAmount, pricingRate, currencyCode);
    }

    private long ToMinorUnits(decimal amount, string currencyCode) => currencyService.ToMinorUnits(amount, currencyCode);

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
