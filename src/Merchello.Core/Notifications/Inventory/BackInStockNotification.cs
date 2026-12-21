using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Inventory;

/// <summary>
/// Published when a previously out-of-stock product returns to stock and a waitlisted shopper should be notified.
/// Consumed by <see cref="Email.Handlers.EmailNotificationHandler"/> for the <c>inventory.back_in_stock</c> email topic.
/// </summary>
public class BackInStockNotification(
    Guid subscriptionId,
    Guid productId,
    Guid productRootId,
    string productName,
    string? variantName,
    string? sku,
    string productUrl,
    string? imageUrl,
    string formattedPrice,
    string customerEmail,
    string? culture,
    string unsubscribeUrl,
    Guid? storeId = null) : MerchelloNotification
{
    public Guid SubscriptionId { get; } = subscriptionId;
    public Guid ProductId { get; } = productId;
    public Guid ProductRootId { get; } = productRootId;
    public string ProductName { get; } = productName;
    public string? VariantName { get; } = variantName;
    public string? Sku { get; } = sku;
    public string ProductUrl { get; } = productUrl;
    public string? ImageUrl { get; } = imageUrl;
    public string FormattedPrice { get; } = formattedPrice;
    public string CustomerEmail { get; } = customerEmail;
    public string? Culture { get; } = culture;
    public string UnsubscribeUrl { get; } = unsubscribeUrl;
    public Guid? StoreId { get; } = storeId;
}
