using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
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
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Projects checkout basket and session state into protocol-facing session snapshots (e.g. UCP).
/// </summary>
public class CheckoutProtocolStateService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICheckoutSessionService checkoutSessionService,
    Lazy<ICheckoutService> checkoutService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<CheckoutProtocolStateService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ICheckoutProtocolStateService
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<CheckoutSessionState?> GetSessionStateAsync(
        GetSessionStateParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basketId = parameters.BasketId;

        // Load basket directly from database (complete and close read scope before external/service calls)
        Basket? basket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            basket = await scope.ExecuteWithContextAsync(async db =>
                await db.Baskets.FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
            scope.Complete();
        }

        if (basket == null)
        {
            return null;
        }

        // Load checkout session
        var session = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);

        // Calculate order groups for fulfillment
        OrderGroupingResult? orderGroups = null;
        if (!string.IsNullOrEmpty(basket.ShippingAddress.CountryCode))
        {
            orderGroups = await checkoutService.Value.GetOrderGroupsAsync(
                new GetOrderGroupsParameters
                {
                    Basket = basket,
                    Session = session
                },
                cancellationToken);

            // Propagate grouping errors (e.g., warehouse cannot serve region, insufficient stock) to basket for protocol message mapping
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

        // Determine session status
        var status = DetermineSessionStatus(basket, session, orderGroups);

        // Build messages from basket errors
        var messages = MapProtocolMessages(basket);

        // Map to protocol state
        var effectiveStoreCurrency = (await GetEffectiveSettingsAsync(cancellationToken)).StoreCurrencyCode;
        var requestedCurrencyCode = string.IsNullOrWhiteSpace(basket.Currency)
            ? effectiveStoreCurrency
            : basket.Currency.Trim().ToUpperInvariant();
        var (currencyCode, displayRate) = await ResolveDisplayRateAsync(requestedCurrencyCode, effectiveStoreCurrency, cancellationToken);

        return new CheckoutSessionState
        {
            SessionId = basketId.ToString(),
            Status = status,
            CreatedAt = basket.DateCreated,
            UpdatedAt = basket.DateUpdated,
            ExpiresAt = session.CreatedAt.AddHours(24),
            Currency = currencyCode,
            LineItems = MapLineItems(basket, currencyCode, effectiveStoreCurrency, displayRate),
            BillingAddress = MapAddress(basket.BillingAddress),
            ShippingAddress = MapAddress(basket.ShippingAddress),
            ShippingSameAsBilling = session.ShippingSameAsBilling,
            Discounts = MapDiscounts(basket, currencyCode, effectiveStoreCurrency, displayRate),
            Fulfillment = MapFulfillment(orderGroups, session, currencyCode, effectiveStoreCurrency, displayRate),
            Totals = MapTotals(basket, currencyCode, effectiveStoreCurrency, displayRate),
            Messages = messages,
            ContinueUrl = status == ProtocolSessionStatuses.RequiresEscalation
                ? $"/checkout/{basketId}"
                : null,
            BuyerEmail = basket.BillingAddress.Email ?? basket.ShippingAddress.Email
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

    private static string DetermineSessionStatus(Basket basket, CheckoutSession session, OrderGroupingResult? orderGroups)
    {
        if (basket.Errors.Count > 0 || basket.LineItems.Count == 0)
        {
            return ProtocolSessionStatuses.Incomplete;
        }

        if (string.IsNullOrEmpty(basket.BillingAddress.Email) ||
            string.IsNullOrEmpty(basket.BillingAddress.CountryCode))
        {
            return ProtocolSessionStatuses.Incomplete;
        }

        var hasPhysicalProducts = basket.LineItems.Any(li =>
            li.LineItemType == LineItemType.Product && !IsDigitalProduct(li));

        if (hasPhysicalProducts)
        {
            if (string.IsNullOrEmpty(basket.ShippingAddress.CountryCode))
            {
                return ProtocolSessionStatuses.Incomplete;
            }

            if (orderGroups?.Groups.Count > 0)
            {
                var allGroupsHaveSelection = orderGroups.Groups
                    .All(g => !string.IsNullOrEmpty(g.SelectedShippingOptionId) ||
                              session.SelectedShippingOptions.ContainsKey(g.GroupId));

                if (!allGroupsHaveSelection)
                {
                    return ProtocolSessionStatuses.Incomplete;
                }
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
        decimal displayRate)
    {
        var linkedDiscountsByLineItemId = CalculateLinkedDiscountsByLineItemId(basket);

        return basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product)
            .Select(li =>
            {
                var lineGross = li.Amount * li.Quantity;
                var lineDiscount = linkedDiscountsByLineItemId.GetValueOrDefault(li.Id);
                var lineNet = Math.Max(0m, lineGross - lineDiscount);

                return new CheckoutLineItemState
                {
                    LineItemId = li.Id.ToString(),
                    ProductId = li.ProductId?.ToString(),
                    VariantId = li.ExtendedData.TryGetValue("VariantId", out var vid)
                        ? vid.UnwrapJsonElement()?.ToString()
                        : null,
                    Sku = li.Sku ?? string.Empty,
                    Name = li.Name ?? string.Empty,
                    Description = li.ExtendedData.TryGetValue("Description", out var desc)
                        ? desc.UnwrapJsonElement()?.ToString()
                        : null,
                    Quantity = li.Quantity,
                    UnitPrice = ToMinorUnits(ConvertAmountForDisplay(li.Amount, currencyCode, storeCurrencyCode, displayRate), currencyCode),
                    LineTotal = ToMinorUnits(ConvertAmountForDisplay(lineGross, currencyCode, storeCurrencyCode, displayRate), currencyCode),
                    DiscountAmount = ToMinorUnits(ConvertAmountForDisplay(lineDiscount, currencyCode, storeCurrencyCode, displayRate), currencyCode),
                    TaxAmount = li.IsTaxable
                        ? ToMinorUnits(ConvertAmountForDisplay(lineNet * li.TaxRate / 100m, currencyCode, storeCurrencyCode, displayRate), currencyCode)
                        : 0,
                    FinalTotal = ToMinorUnits(ConvertAmountForDisplay(lineNet, currencyCode, storeCurrencyCode, displayRate), currencyCode),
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

    private static Dictionary<Guid, decimal> CalculateLinkedDiscountsByLineItemId(Basket basket)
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

            var resolved = DisplayCurrencyExtensions.ResolveDiscountAmount(discountItem, linkedItem, basket.SubTotal);
            if (resolved <= 0m)
            {
                continue;
            }

            var lineGross = linkedItem.Amount * linkedItem.Quantity;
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
        if (string.IsNullOrEmpty(address.CountryCode) && string.IsNullOrEmpty(address.Email))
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
        decimal displayRate)
    {
        var productItems = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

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

        foreach (var group in grouped)
        {
            var first = group.First();
            var totalStoreAmount = 0m;
            var allocations = new List<DiscountAllocation>();
            var allLinked = true;

            foreach (var li in group)
            {
                var linkedItem = li.IsShippingDiscount()
                    ? null
                    : FindLinkedProductLineItem(li, productItems);
                var resolvedStoreAmount = DisplayCurrencyExtensions.ResolveDiscountAmount(li, linkedItem, basket.SubTotal);
                totalStoreAmount += resolvedStoreAmount;

                if (linkedItem != null)
                {
                    allocations.Add(new DiscountAllocation
                    {
                        Target = $"$.line_items[?(@.id=='{linkedItem.Id}')]",
                        Amount = ToMinorUnits(
                            ConvertAmountForDisplay(resolvedStoreAmount, currencyCode, storeCurrencyCode, displayRate),
                            currencyCode)
                    });
                }
                else
                {
                    allLinked = false;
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
                Amount = ToMinorUnits(
                    Math.Abs(ConvertAmountForDisplay(totalStoreAmount, currencyCode, storeCurrencyCode, displayRate)),
                    currencyCode),
                IsAutomatic = string.IsNullOrWhiteSpace(code),
                Method = allLinked && allocations.Count > 0
                    ? ProtocolDiscountAllocationMethods.Each
                    : ProtocolDiscountAllocationMethods.Across,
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

    private CheckoutFulfillmentState? MapFulfillment(
        OrderGroupingResult? orderGroups,
        CheckoutSession? session,
        string currency,
        string storeCurrencyCode,
        decimal displayRate)
    {
        if (orderGroups?.Groups == null || orderGroups.Groups.Count == 0)
        {
            return null;
        }

        var allLineItemIds = orderGroups.Groups
            .SelectMany(g => g.LineItems.Select(li => li.LineItemId.ToString()))
            .Distinct()
            .ToList();

        return new CheckoutFulfillmentState
        {
            Methods =
            [
                new FulfillmentMethodState
                {
                    Type = ProtocolFulfillmentTypes.Shipping,
                    LineItemIds = allLineItemIds,
                    Groups = orderGroups.Groups.Select(g => new FulfillmentGroupState
                    {
                        GroupId = g.GroupId.ToString(),
                        GroupName = g.GroupName,
                        LineItemIds = g.LineItems.Select(li => li.LineItemId.ToString()).ToList(),
                        SelectedOptionId = g.SelectedShippingOptionId
                            ?? (session?.SelectedShippingOptions.TryGetValue(g.GroupId, out var selId) == true
                                ? selId
                                : null),
                        Options = g.AvailableShippingOptions.Select(opt => new FulfillmentOptionState
                        {
                            OptionId = opt.SelectionKey,
                            Title = opt.Name,
                            Description = opt.DeliveryTimeDescription,
                            Amount = ToMinorUnits(ConvertAmountForDisplay(opt.Cost, currency, storeCurrencyCode, displayRate), currency),
                            Currency = currency,
                            EstimatedDeliveryDays = opt.DaysTo > 0 ? opt.DaysTo : null
                        }).ToList()
                    }).ToList()
                }
            ]
        };
    }

    private CheckoutTotalsState MapTotals(
        Basket basket,
        string currency,
        string storeCurrencyCode,
        decimal displayRate)
    {
        var subtotalAmount = ConvertAmountForDisplay(basket.SubTotal, currency, storeCurrencyCode, displayRate);
        var itemsDiscountStore = CalculateLinkedDiscountsByLineItemId(basket).Values.Sum();
        var itemsDiscountAmount = ConvertAmountForDisplay(itemsDiscountStore, currency, storeCurrencyCode, displayRate);
        var discountAmount = ConvertAmountForDisplay(basket.Discount, currency, storeCurrencyCode, displayRate);
        var shippingAmount = ConvertAmountForDisplay(basket.Shipping, currency, storeCurrencyCode, displayRate);
        var taxAmount = ConvertAmountForDisplay(basket.Tax, currency, storeCurrencyCode, displayRate);
        var totalAmount = ConvertAmountForDisplay(basket.Total, currency, storeCurrencyCode, displayRate);

        var breakdown = new List<CheckoutTotalBreakdown>
        {
            new() { Label = "Subtotal", Amount = ToMinorUnits(subtotalAmount, currency), Type = "subtotal" }
        };

        if (discountAmount > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Discount", Amount = -ToMinorUnits(discountAmount, currency), Type = "discount" });
        }

        if (shippingAmount > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Shipping", Amount = ToMinorUnits(shippingAmount, currency), Type = "fulfillment" });
        }

        if (taxAmount > 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Label = "Tax", Amount = ToMinorUnits(taxAmount, currency), Type = "tax" });
        }

        breakdown.Add(new CheckoutTotalBreakdown { Label = "Total", Amount = ToMinorUnits(totalAmount, currency), Type = "total" });

        return new CheckoutTotalsState
        {
            Subtotal = ToMinorUnits(subtotalAmount, currency),
            ItemsDiscount = ToMinorUnits(itemsDiscountAmount, currency),
            Discount = ToMinorUnits(discountAmount, currency),
            Fulfillment = ToMinorUnits(shippingAmount, currency),
            Tax = ToMinorUnits(taxAmount, currency),
            Total = ToMinorUnits(totalAmount, currency),
            Currency = currency,
            Breakdown = breakdown
        };
    }

    private static IReadOnlyList<CheckoutMessageState> MapProtocolMessages(Basket basket)
    {
        return basket.Errors
            .Select(e => new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = e.IsShippingError
                    ? ProtocolMessageCodes.ShippingUnavailable
                    : (e.RelatedLineItemId.HasValue
                        ? ProtocolMessageCodes.OutOfStock
                        : ProtocolMessageCodes.Missing),
                Path = e.RelatedLineItemId.HasValue
                    ? $"$.line_items[?(@.id=='{e.RelatedLineItemId}')]"
                    : (e.IsShippingError ? "$.fulfillment" : null),
                Content = e.Message ?? "An error occurred",
                Severity = ProtocolMessageSeverities.RequiresBuyerInput
            })
            .ToList();
    }

    private async Task<(string EffectiveCurrencyCode, decimal DisplayRate)> ResolveDisplayRateAsync(
        string currencyCode,
        string effectiveStoreCurrency,
        CancellationToken cancellationToken)
    {
        if (string.Equals(currencyCode, effectiveStoreCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (effectiveStoreCurrency, 1m);
        }

        var rate = await exchangeRateCache.GetRateAsync(effectiveStoreCurrency, currencyCode, cancellationToken);
        if (rate is > 0m)
        {
            return (currencyCode, rate.Value);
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
        decimal displayRate)
    {
        if (string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return storeAmount;
        }

        return currencyService.Round(storeAmount * displayRate, currencyCode);
    }

    private long ToMinorUnits(decimal amount, string currencyCode) => currencyService.ToMinorUnits(amount, currencyCode);
}
