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
        EvaluateAutoAddAsync(
            notification.Basket,
            new ShopperChange { AddedProductId = notification.Product.Id, AddedQuantity = notification.Quantity },
            ct);

    public Task HandleAsync(BasketItemQuantityChangedNotification notification, CancellationToken ct) =>
        EvaluateAutoAddAsync(
            notification.Basket,
            new ShopperChange
            {
                LoweredLineItemId = notification.NewQuantity < notification.OldQuantity ? notification.Item.Id : null
            },
            ct);

    public Task HandleAsync(BasketItemRemovedNotification notification, CancellationToken ct) =>
        EvaluateAutoAddAsync(notification.Basket, new ShopperChange { RemovedItem = notification.Item }, ct);

    private async Task EvaluateAutoAddAsync(Basket basket, ShopperChange change, CancellationToken ct)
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

                // Check if any active auto-add rules exist (early exit if neither active rules nor existing auto-add items)
                var activeRules = await upsellService.GetActiveUpsellRulesAsync(ct);
                var autoAddRules = activeRules
                    .Where(r => r.AutoAddToBasket)
                    .ToDictionary(r => r.Id);

                if (autoAddRules.Count == 0 && !currentBasket.LineItems.Any(AutoAddedUnits.IsAutoAdded))
                    return;

                var basketMutated = false;
                var declined = await LoadDeclinedAsync(currentBasket, ct);

                // The rule's unit is the first one the shopper takes off. What is left is what they asked for.
                if (currentBasket.LineItems.FirstOrDefault(li => li.Id == change.LoweredLineItemId && AutoAddedUnits.IsAutoAdded(li)) is { } lowered)
                {
                    declined.Add(AutoAddedUnits.GetRuleId(lowered), lowered.ProductId);
                    AutoAddedUnits.Unmark(lowered);
                    basketMutated = true;
                }

                if (change.RemovedItem is { } removedItem)
                {
                    declined.Add(AutoAddedUnits.GetRuleId(removedItem), removedItem.ProductId);
                }

                var existingAutoAddItems = currentBasket.LineItems.Where(AutoAddedUnits.IsAutoAdded).ToList();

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

                // Evaluate triggers on the shopper's own units only, so an auto-added unit never triggers a rule or keeps one going
                var triggerSourceItems = currentBasket.LineItems
                    .Where(li => AutoAddedUnits.CountShopperUnits(li) > 0)
                    .ToList();
                var lineItems = autoAddRules.Count > 0 && triggerSourceItems.Count > 0
                    ? await upsellContextBuilder.BuildLineItemsAsync(triggerSourceItems, ct)
                    : [];
                foreach (var lineItem in lineItems.Where(li => existingAutoAddItems.Any(auto => auto.Id == li.LineItemId)))
                {
                    lineItem.Quantity -= AutoAddedUnits.PerRule;
                }

                async Task<List<UpsellSuggestion>> GetAutoAddSuggestionsAsync(List<UpsellContextLineItem> items)
                {
                    if (items.Count == 0)
                        return [];

                    var suggestions = await upsellEngine.GetSuggestionsAsync(
                        new UpsellContext
                        {
                            CustomerId = currentBasket.CustomerId,
                            BasketId = currentBasket.Id,
                            CountryCode = countryCode,
                            RegionCode = regionCode,
                            AutoAddOnly = true,
                            LineItems = items
                        },
                        ct);
                    return suggestions.Where(s => autoAddRules.ContainsKey(s.UpsellRuleId)).ToList();
                }

                var autoAddSuggestions = await GetAutoAddSuggestionsAsync(lineItems);

                // 1. Take back the units of rules that are no longer active or no longer triggered
                var validAutoAddRuleIds = autoAddSuggestions.Select(s => s.UpsellRuleId).ToHashSet();
                var orphans = existingAutoAddItems.Where(li => !validAutoAddRuleIds.Contains(AutoAddedUnits.GetRuleId(li))).ToList();
                orphans.AddRange(await FindUnitsOfRemovedTriggersAsync(existingAutoAddItems.Except(orphans).ToList(), lineItems, autoAddRules, ct));
                foreach (var orphan in orphans)
                {
                    basketMutated = true;
                    if (AutoAddedUnits.CountShopperUnits(orphan) > 0)
                    {
                        await KeepShopperUnitsAsync(currentBasket, orphan, countryCode, ct);
                    }
                    else
                    {
                        currentBasket.LineItems.Remove(orphan);
                    }
                }

                // 2. Add the products of rules that fire now
                var newImpressions = new List<UpsellImpressionRecord>();
                if (autoAddSuggestions.Count > 0)
                {
                    // A product the shopper just took out themselves is not put back by a rule that recommends it
                    if (change.RemovedItem?.ProductId is { } removedProductId)
                    {
                        foreach (var suggestion in autoAddSuggestions.Where(s => s.Products.Any(p => p.ProductId == removedProductId)))
                        {
                            declined.Add(suggestion.UpsellRuleId, removedProductId);
                        }
                    }

                    autoAddSuggestions = await LimitToNewTriggersAsync(
                        currentBasket, change, lineItems, autoAddSuggestions, declined, GetAutoAddSuggestionsAsync);

                    var basketProductIds = currentBasket.LineItems
                        .Where(li => li.ProductId.HasValue)
                        .Select(li => li.ProductId!.Value)
                        .ToHashSet();

                    var candidateProductIds = autoAddSuggestions
                        .SelectMany(s => s.Products)
                        .Select(p => p.ProductId)
                        .Where(id => !basketProductIds.Contains(id) && !declined.HasProduct(id))
                        .Distinct()
                        .ToList();

                    var loadedProducts = await LoadProductsWithMetadataAsync(candidateProductIds, ct);

                    foreach (var suggestion in autoAddSuggestions)
                    {
                        // Everything the rule put in the basket counts, also what the shopper took out again
                        var remaining = autoAddRules[suggestion.UpsellRuleId].MaxProducts -
                            currentBasket.LineItems.Count(li => AutoAddedUnits.IsAutoAdded(li) && AutoAddedUnits.GetRuleId(li) == suggestion.UpsellRuleId) -
                            declined.CountForRule(suggestion.UpsellRuleId);
                        var addedForRule = new List<Guid>();
                        Guid? triggerProductId = change.AddedProductId is { } newProductId &&
                                                 suggestion.TriggerProductIds.Contains(newProductId)
                            ? newProductId
                            : suggestion.TriggerProductIds.Count > 0 ? suggestion.TriggerProductIds[0] : null;
                        foreach (var product in suggestion.Products)
                        {
                            if (addedForRule.Count >= remaining) break;
                            if (basketProductIds.Contains(product.ProductId) || declined.HasProduct(product.ProductId)) continue;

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
                                AutoAddedUnits.Mark(lineItem, suggestion.UpsellRuleId, triggerProductId);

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
                                    []);
                                AutoAddedUnits.Mark(lineItem, suggestion.UpsellRuleId, triggerProductId);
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
                                IsAutoAdded = true,
                                ProductIds = addedForRule,
                                Timestamp = DateTime.UtcNow
                            });
                        }
                    }
                }

                if (!basketMutated && !declined.HasNew)
                {
                    return;
                }

                declined.Save(currentBasket);

                if (basketMutated)
                {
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
                }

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

    /// <summary>
    /// A rule adds its products once. After that it adds more only for a product the shopper newly put in the basket, and
    /// only what it recommends for that product. A changed quantity, stock level or recommendation never makes it add more.
    /// </summary>
    private static async Task<List<UpsellSuggestion>> LimitToNewTriggersAsync(
        Basket basket,
        ShopperChange change,
        List<UpsellContextLineItem> lineItems,
        List<UpsellSuggestion> suggestions,
        DeclinedAutoAdds declined,
        Func<List<UpsellContextLineItem>, Task<List<UpsellSuggestion>>> getSuggestionsAsync)
    {
        var rulesThatFiredBefore = suggestions
            .Select(s => s.UpsellRuleId)
            .Where(id => declined.CountForRule(id) > 0 || basket.LineItems.Any(li => AutoAddedUnits.IsAutoAdded(li) && AutoAddedUnits.GetRuleId(li) == id))
            .ToHashSet();
        if (rulesThatFiredBefore.Count == 0)
            return suggestions;

        var newItems = lineItems.Where(li => !li.IsAddon && li.ProductId == change.AddedProductId).ToList();
        var isNewProduct = newItems.Count > 0 && newItems.Sum(li => li.Quantity) <= change.AddedQuantity;
        var suggestionsForNewProduct = isNewProduct ? await getSuggestionsAsync(newItems) : [];

        return suggestions
            .Select(s => rulesThatFiredBefore.Contains(s.UpsellRuleId)
                ? suggestionsForNewProduct.FirstOrDefault(n => n.UpsellRuleId == s.UpsellRuleId)
                : s)
            .OfType<UpsellSuggestion>()
            .ToList();
    }

    /// <summary>
    /// The units whose own trigger product is gone, when what is left does not bring them either: a rule that matches
    /// filters put in the red case for a red phone, and only the blue phone is still there.
    /// </summary>
    private async Task<List<LineItem>> FindUnitsOfRemovedTriggersAsync(
        List<LineItem> autoAddedItems,
        List<UpsellContextLineItem> shopperItems,
        Dictionary<Guid, UpsellRule> autoAddRules,
        CancellationToken ct)
    {
        var withoutTrigger = autoAddedItems
            .Where(li => AutoAddedUnits.GetTriggerProductId(li) is { } triggerId && shopperItems.All(item => item.ProductId != triggerId))
            .ToList();
        if (withoutTrigger.Count == 0)
        {
            return [];
        }

        var products = (await upsellContextBuilder.BuildLineItemsAsync(withoutTrigger, ct)).ToDictionary(p => p.LineItemId);
        return withoutTrigger
            .Where(li => products.TryGetValue(li.Id, out var product) &&
                         !UpsellTriggerMatcher.StillRecommends(autoAddRules[AutoAddedUnits.GetRuleId(li)], shopperItems, product))
            .ToList();
    }

    /// <summary>
    /// Takes the rule's unit off a line that also holds units of the shopper, and turns it into an ordinary line.
    /// </summary>
    private async Task KeepShopperUnitsAsync(Basket basket, LineItem lineItem, string? countryCode, CancellationToken ct)
    {
        var previousQuantity = lineItem.Quantity;
        lineItem.Quantity = AutoAddedUnits.CountShopperUnits(lineItem);
        AutoAddedUnits.Unmark(lineItem);

        // The price can depend on the quantity
        if (lineItem.ProductId is not { } productId ||
            !(await LoadProductsWithMetadataAsync([productId], ct)).TryGetValue(productId, out var product))
        {
            return;
        }

        if (lineItem.FrozenUnitPrice.HasValue)
        {
            await checkoutService.RepriceFrozenLineItemAsync(basket, lineItem, previousQuantity, product, countryCode, ct);
            return;
        }

        lineItem.PresentmentUnitPriceOverride = null;
        lineItem.PriceListId = null;
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
        await checkoutService.ResolveLineItemPriceAsync(basket, lineItem, product, countryCode, ct);
    }

    private async Task<DeclinedAutoAdds> LoadDeclinedAsync(Basket basket, CancellationToken ct)
    {
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        return DeclinedAutoAdds.Load(basket, session.RemovedAutoAddUpsells);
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

    /// <summary>
    /// What the shopper just did to the basket.
    /// </summary>
    private sealed record ShopperChange
    {
        public Guid? AddedProductId { get; init; }
        public int AddedQuantity { get; init; }
        public Guid? LoweredLineItemId { get; init; }
        public LineItem? RemovedItem { get; init; }
    }
}
