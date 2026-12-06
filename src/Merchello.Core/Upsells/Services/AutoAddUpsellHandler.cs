using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Products.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Handles BasketItemAddedNotification to automatically add upsell products to the basket
/// when auto-add rules match. This enables "package protection" style opt-out upsells
/// where products are added by default and customers can remove them.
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
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null)
    : INotificationAsyncHandler<BasketItemAddedNotification>
{
    public async Task HandleAsync(BasketItemAddedNotification notification, CancellationToken ct)
    {
        try
        {
            // Check if any active auto-add rules exist (early exit to avoid unnecessary work)
            var activeRules = await upsellService.GetActiveUpsellRulesAsync(ct);
            var autoAddRuleIds = activeRules
                .Where(r => r.AutoAddToBasket)
                .Select(r => r.Id)
                .ToHashSet();

            if (autoAddRuleIds.Count == 0) return;

            var basket = notification.Basket;

            // Build upsell context from current basket including region for warehouse eligibility
            var lineItems = await upsellContextBuilder.BuildLineItemsAsync(basket.LineItems, ct);
            if (lineItems.Count == 0) return;

            var hasShippingCountry = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode);
            var countryCode = hasShippingCountry
                ? basket.ShippingAddress!.CountryCode
                : basket.BillingAddress?.CountryCode;
            var regionCode = hasShippingCountry
                ? basket.ShippingAddress!.CountyState?.RegionCode
                : basket.BillingAddress?.CountyState?.RegionCode;

            var context = new UpsellContext
            {
                CustomerId = basket.CustomerId,
                BasketId = basket.Id,
                CountryCode = countryCode,
                RegionCode = regionCode,
                LineItems = lineItems
            };

            // Evaluate all rules using the existing engine (reuses trigger/eligibility/scheduling/region logic)
            var suggestions = await upsellEngine.GetSuggestionsAsync(context, ct);
            var autoAddSuggestions = suggestions
                .Where(s => autoAddRuleIds.Contains(s.UpsellRuleId))
                .ToList();

            if (autoAddSuggestions.Count == 0) return;

            // Load suppressed items from checkout session (products customer previously removed)
            var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
            var suppressedItems = session.RemovedAutoAddUpsells
                .Select(r => (r.UpsellRuleId, r.ProductId))
                .ToHashSet();

            // Track which product IDs are already in the basket
            var basketProductIds = basket.LineItems
                .Where(li => li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .ToHashSet();

            // Load full Product + ProductRoot + TaxGroup entities so auto-added items preserve net store price,
            // CostOfGoods, IsTaxable, TaxGroupId, and TaxRate instead of using tax-inclusive display prices.
            var candidateProductIds = autoAddSuggestions
                .SelectMany(s => s.Products)
                .Select(p => p.ProductId)
                .Where(id => !basketProductIds.Contains(id))
                .Distinct()
                .ToList();

            var loadedProducts = await LoadProductsWithTaxAsync(candidateProductIds, ct);

            var itemsAdded = false;

            foreach (var suggestion in autoAddSuggestions)
            {
                foreach (var product in suggestion.Products)
                {
                    // Skip if already in basket
                    if (basketProductIds.Contains(product.ProductId)) continue;

                    // Skip if customer previously removed this auto-added item
                    if (suppressedItems.Contains((suggestion.UpsellRuleId, product.ProductId))) continue;

                    LineItem? lineItem;
                    if (efCoreScopeProvider != null)
                    {
                        if (!loadedProducts.TryGetValue(product.ProductId, out var realProduct) ||
                            realProduct.ProductRoot == null)
                        {
                            continue;
                        }

                        lineItem = lineItemFactory.CreateFromProduct(realProduct, 1);
                        lineItem.ExtendedData[Constants.ExtendedDataKeys.AutoAddedByUpsellRule] =
                            suggestion.UpsellRuleId.ToString();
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
                    var errors = lineItemService.AddLineItem(basket.LineItems, lineItem);
                    if (errors.Count == 0)
                    {
                        basketProductIds.Add(product.ProductId);
                        itemsAdded = true;
                    }
                }
            }

            if (itemsAdded)
            {
                await checkoutService.CalculateBasketAsync(
                    new CalculateBasketParameters
                    {
                        Basket = basket,
                        CountryCode = countryCode
                    }, ct);

                basket.DateUpdated = DateTime.UtcNow;

                // Persist updated basket to DB and update per-request cache so auto-added items survive subsequent requests
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
                checkoutSessionService.CacheBasket(basket);
            }
        }
        catch (Exception ex)
        {
            // Auto-add must never break the primary add-to-basket flow
            logger.LogWarning(ex, "Failed to auto-add upsell products to basket");
        }
    }

    private async Task<Dictionary<Guid, Product>> LoadProductsWithTaxAsync(
        List<Guid> productIds,
        CancellationToken ct)
    {
        if (efCoreScopeProvider == null || productIds.Count == 0)
            return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.TaxGroup)
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, ct));
        scope.Complete();

        return products;
    }
}
