using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Handles basket item mutations to automatically add matching auto-add upsell products
/// and remove orphaned auto-add products when their trigger conditions are no longer met.
/// This enables "package protection" style opt-out upsells.
/// </summary>
[NotificationHandlerPriority(2300)]
public class AutoAddUpsellHandler(
    IUpsellEngine upsellEngine,
    IUpsellService upsellService,
    IUpsellContextBuilder upsellContextBuilder,
    ILineItemService lineItemService,
    LineItemFactory lineItemFactory,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    ILogger<AutoAddUpsellHandler> logger,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    ICheckoutDiscountService? checkoutDiscountService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null)
    : INotificationAsyncHandler<BasketItemAddedNotification>,
      INotificationAsyncHandler<BasketItemQuantityChangedNotification>,
      INotificationAsyncHandler<BasketItemRemovedNotification>
{
    public Task HandleAsync(BasketItemAddedNotification notification, CancellationToken ct) =>
        EvaluateAutoAddAsync(notification.Basket, ct);

    public Task HandleAsync(BasketItemQuantityChangedNotification notification, CancellationToken ct) =>
        EvaluateAutoAddAsync(notification.Basket, ct);

    public Task HandleAsync(BasketItemRemovedNotification notification, CancellationToken ct) =>
        EvaluateAutoAddAsync(notification.Basket, ct);

    private async Task EvaluateAutoAddAsync(Basket basket, CancellationToken ct)
    {
        const int maxConcurrencyRetries = 3;
        var currentBasket = basket;
        try
        {
            for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
            {
                if (attempt > 0)
                {
                    if (basket.Id == Guid.Empty)
                    {
                        return;
                    }

                    var reloaded = await checkoutService.GetBasketByIdAsync(
                        new GetBasketByIdParameters { BasketId = basket.Id }, ct);
                    if (reloaded == null)
                    {
                        return;
                    }

                    currentBasket = reloaded;
                }

                var existingAutoAddItems = currentBasket.LineItems
                    .Where(li => li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule))
                    .ToList();

                // Check if any active auto-add rules exist (early exit if neither active rules nor existing auto-add items)
                var activeRules = await upsellService.GetActiveUpsellRulesAsync(ct);
                var autoAddRuleIds = activeRules
                    .Where(r => r.AutoAddToBasket)
                    .Select(r => r.Id)
                    .ToHashSet();

                if (autoAddRuleIds.Count == 0 && existingAutoAddItems.Count == 0)
                    return;

                var hasShippingCountry = !string.IsNullOrWhiteSpace(currentBasket.ShippingAddress?.CountryCode);
                var hasBillingCountry = !string.IsNullOrWhiteSpace(currentBasket.BillingAddress?.CountryCode);
                var defaultCountry = storeSettingsService != null
                    ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.DefaultShippingCountry
                    : merchelloSettings?.Value.DefaultShippingCountry;
                var countryCode = hasShippingCountry
                    ? currentBasket.ShippingAddress!.CountryCode
                    : hasBillingCountry
                        ? currentBasket.BillingAddress!.CountryCode
                        : defaultCountry;
                var regionCode = hasShippingCountry
                    ? currentBasket.ShippingAddress!.CountyState?.RegionCode
                    : hasBillingCountry
                        ? currentBasket.BillingAddress!.CountyState?.RegionCode
                        : null;

                // Evaluate triggers using customer-added items only (exclude previously auto-added items so they cannot self-sustain cart thresholds)
                var triggerSourceItems = currentBasket.LineItems
                    .Where(li => !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule))
                    .ToList();

                List<UpsellSuggestion> autoAddSuggestions = [];
                if (autoAddRuleIds.Count > 0 && triggerSourceItems.Count > 0)
                {
                    var lineItems = await upsellContextBuilder.BuildLineItemsAsync(triggerSourceItems, ct);
                    if (lineItems.Count > 0)
                    {
                        var context = new UpsellContext
                        {
                            CustomerId = currentBasket.CustomerId,
                            BasketId = currentBasket.Id,
                            CountryCode = countryCode,
                            RegionCode = regionCode,
                            AutoAddOnly = true,
                            LineItems = lineItems
                        };

                        var suggestions = await upsellEngine.GetSuggestionsAsync(context, ct);
                        autoAddSuggestions = suggestions
                            .Where(s => autoAddRuleIds.Contains(s.UpsellRuleId))
                            .ToList();
                    }
                }

                var basketMutated = false;

                // 1. Remove orphaned auto-added items whose rule is no longer active or no longer triggered
                var validAutoAddRuleIds = autoAddSuggestions.Select(s => s.UpsellRuleId).ToHashSet();
                foreach (var existingAutoItem in existingAutoAddItems)
                {
                    if (!existingAutoItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.AutoAddedByUpsellRule, out var ruleIdObj) ||
                        !Guid.TryParse(ruleIdObj?.UnwrapJsonElement()?.ToString(), out var ownerRuleId) ||
                        !validAutoAddRuleIds.Contains(ownerRuleId))
                    {
                        if (currentBasket.LineItems.Remove(existingAutoItem))
                        {
                            basketMutated = true;
                        }
                    }
                }

                // 2. Add newly matched auto-add products (respecting session suppression)
                var newImpressions = new List<UpsellImpressionRecord>();
                if (autoAddSuggestions.Count > 0)
                {
                    var session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, ct);
                    var suppressedItems = session.RemovedAutoAddUpsells
                        .Select(r => (r.UpsellRuleId, r.ProductId))
                        .ToHashSet();

                    var basketProductIds = currentBasket.LineItems
                        .Where(li => li.ProductId.HasValue)
                        .Select(li => li.ProductId!.Value)
                        .ToHashSet();

                    var candidateProductIds = autoAddSuggestions
                        .SelectMany(s => s.Products)
                        .Select(p => p.ProductId)
                        .Where(id => !basketProductIds.Contains(id))
                        .Distinct()
                        .ToList();

                    var loadedProducts = await LoadProductsWithMetadataAsync(candidateProductIds, ct);

                    foreach (var suggestion in autoAddSuggestions)
                    {
                        var addedForRule = new List<Guid>();
                        foreach (var product in suggestion.Products)
                        {
                            if (basketProductIds.Contains(product.ProductId)) continue;
                            if (suppressedItems.Contains((suggestion.UpsellRuleId, product.ProductId))) continue;

                            LineItem? lineItem;
                            if (efCoreScopeProvider != null)
                            {
                                if (!loadedProducts.TryGetValue(product.ProductId, out var realProduct) ||
                                    realProduct.ProductRoot == null)
                                {
                                    continue;
                                }

                                // Use CheckoutService.CreateLineItem so IsDigital, CollectionIds, FilterIds, ProductRootId,
                                // ProductTypeId, TaxGroupId, and TaxRate are all populated consistently.
                                lineItem = checkoutService.CreateLineItem(realProduct, 1)
                                    ?? lineItemFactory.CreateFromProduct(realProduct, 1);
                                lineItem.ExtendedData[Constants.ExtendedDataKeys.AutoAddedByUpsellRule] =
                                    suggestion.UpsellRuleId.ToString();

                                // Resolve Market / Fixed Price List pricing consistently with AddToBasketAsync
                                await checkoutService.ResolveLineItemPriceAsync(currentBasket, lineItem, realProduct, countryCode, ct);
                            }
                            else
                            {
                                // Fallback only when constructed without EF scope provider in isolated unit tests
                                lineItem = lineItemFactory.CreateAutoAddProductLineItem(
                                    product.ProductId,
                                    product.Name,
                                    product.Sku ?? string.Empty,
                                    product.Price,
                                    new Dictionary<string, object>
                                    {
                                        [Constants.ExtendedDataKeys.AutoAddedByUpsellRule] = suggestion.UpsellRuleId.ToString()
                                    });
                            }

                            // Use AddLineItem directly to avoid recursive notification
                            var errors = lineItemService.AddLineItem(currentBasket.LineItems, lineItem);
                            if (errors.Count == 0)
                            {
                                basketProductIds.Add(product.ProductId);
                                addedForRule.Add(product.ProductId);
                                basketMutated = true;
                            }
                        }

                        if (addedForRule.Count > 0)
                        {
                            newImpressions.Add(new UpsellImpressionRecord
                            {
                                UpsellRuleId = suggestion.UpsellRuleId,
                                DisplayLocation = UpsellDisplayLocation.Checkout,
                                ProductIds = addedForRule,
                                Timestamp = DateTime.UtcNow
                            });
                        }
                    }
                }

                if (!basketMutated)
                {
                    return;
                }

                if (checkoutDiscountService != null)
                {
                    await checkoutDiscountService.RefreshPromotionalDiscountsAsync(currentBasket, countryCode, ct);
                }
                else
                {
                    await checkoutService.CalculateBasketAsync(
                        new CalculateBasketParameters
                        {
                            Basket = currentBasket,
                            CountryCode = countryCode
                        }, ct);
                }

                currentBasket.DateUpdated = DateTime.UtcNow;

                try
                {
                    // Persist updated basket to DB and update per-request cache so changes survive subsequent requests
                    await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = currentBasket }, ct);
                    checkoutSessionService.CacheBasket(currentBasket);
                }
                catch (DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
                {
                    logger.LogWarning(
                        "Basket {BasketId} was modified concurrently during auto-add upsell evaluation (attempt {Attempt}). Reloading.",
                        currentBasket.Id, attempt + 1);
                    continue;
                }

                if (newImpressions.Count > 0 && currentBasket.Id != Guid.Empty)
                {
                    await checkoutSessionService.AddUpsellImpressionsAsync(new AddUpsellImpressionsParameters
                    {
                        BasketId = currentBasket.Id,
                        Impressions = newImpressions
                    }, ct);
                }

                return;
            }
        }
        catch (Exception ex)
        {
            // Auto-add must never break the primary basket mutation flow
            logger.LogWarning(ex, "Failed to evaluate auto-add upsell products for basket");
        }
    }

    private async Task<Dictionary<Guid, Product>> LoadProductsWithMetadataAsync(
        List<Guid> productIds,
        CancellationToken ct)
    {
        if (efCoreScopeProvider == null || productIds.Count == 0)
            return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.Filters)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.TaxGroup)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.Collections)
                .Where(p => productIds.Contains(p.Id))
                .AsSplitQuery()
                .ToDictionaryAsync(p => p.Id, ct));
        scope.Complete();

        return products;
    }
}
