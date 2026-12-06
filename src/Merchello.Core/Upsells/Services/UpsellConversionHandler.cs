using System.Text.Json;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Notification handler that records upsell conversions when an order is created.
/// Checks basket ExtendedData for previously shown upsell impressions and compares
/// against purchased line items.
/// </summary>
[NotificationHandlerPriority(2200)]
public class UpsellConversionHandler(
    IUpsellAnalyticsService analyticsService,
    ILogger<UpsellConversionHandler> logger)
    : INotificationAsyncHandler<OrderCreatedNotification>
{
    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            var order = notification.Order;
            var lineItems = order.LineItems?.Where(li => li.ProductId.HasValue).ToList() ?? [];
            if (lineItems.Count == 0)
                return;

            var purchasedProductIds = lineItems
                .Select(li => li.ProductId!.Value)
                .ToHashSet();

            // Load previously-shown upsell impressions from invoice ExtendedData (if present)
            List<UpsellImpressionRecord> impressions = [];
            var extendedData = order.Invoice?.ExtendedData;
            if (extendedData != null &&
                extendedData.TryGetValue(Constants.ExtendedDataKeys.UpsellImpressions, out var impressionsJson))
            {
                var rawImpressionsJson = impressionsJson?.UnwrapJsonElement()?.ToString();
                if (!string.IsNullOrWhiteSpace(rawImpressionsJson))
                {
                    impressions = JsonSerializer.Deserialize<List<UpsellImpressionRecord>>(
                        rawImpressionsJson,
                        CaseInsensitiveJsonOptions) ?? [];
                }
            }

            // Track attributed products per order so multi-surface impressions never double-count conversions/revenue
            var attributedProductIds = new HashSet<Guid>();

            // 1. Attribute auto-added upsell items directly from their line item metadata
            foreach (var li in lineItems)
            {
                var productId = li.ProductId!.Value;
                if (!li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.AutoAddedByUpsellRule, out var ruleIdObj) ||
                    !Guid.TryParse(ruleIdObj?.UnwrapJsonElement()?.ToString(), out var autoRuleId) ||
                    autoRuleId == Guid.Empty)
                {
                    continue;
                }

                if (!attributedProductIds.Add(productId))
                {
                    continue;
                }

                var matchingImpression = impressions
                    .OrderByDescending(i => i.Timestamp)
                    .FirstOrDefault(i => i.UpsellRuleId == autoRuleId);
                var displayLocation = matchingImpression?.DisplayLocation ?? UpsellDisplayLocation.Checkout;

                var revenue = lineItems
                    .Where(item => item.ProductId == productId)
                    .Sum(item => (item.AmountInStoreCurrency ?? item.Amount) * item.Quantity);

                await analyticsService.RecordConversionAsync(new RecordUpsellConversionParameters
                {
                    UpsellRuleId = autoRuleId,
                    DisplayLocation = displayLocation,
                    ProductId = productId,
                    Amount = revenue,
                    InvoiceId = order.InvoiceId,
                    CustomerId = order.Invoice?.CustomerId,
                }, ct);
            }

            if (impressions.Count == 0)
                return;

            // 2. Last-touch attribution across recorded upsell impressions (deduplicated per productId per order)
            foreach (var impression in impressions.OrderByDescending(i => i.Timestamp))
            {
                if (impression.UpsellRuleId == Guid.Empty || impression.ProductIds.Count == 0)
                    continue;

                foreach (var productId in impression.ProductIds.Distinct())
                {
                    if (!purchasedProductIds.Contains(productId) || !attributedProductIds.Add(productId))
                        continue;

                    // Sum total store-currency revenue across all matching line items (price * quantity)
                    var revenue = lineItems
                        .Where(li => li.ProductId == productId)
                        .Sum(li => (li.AmountInStoreCurrency ?? li.Amount) * li.Quantity);

                    await analyticsService.RecordConversionAsync(new RecordUpsellConversionParameters
                    {
                        UpsellRuleId = impression.UpsellRuleId,
                        DisplayLocation = impression.DisplayLocation,
                        ProductId = productId,
                        Amount = revenue,
                        InvoiceId = order.InvoiceId,
                        CustomerId = order.Invoice?.CustomerId,
                    }, ct);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to process upsell conversions for order");
        }
    }
}
