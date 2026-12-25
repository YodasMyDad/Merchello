using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Handlers;

/// <summary>
/// Listens to order lifecycle notifications and schedules deduplicated post-purchase review invitations
/// according to the active store's configured <see cref="ReviewInvitationTrigger"/>.
/// </summary>
[NotificationHandlerPriority(2175)]
public class ReviewInvitationTriggerHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IReviewProviderManager reviewProviderManager,
    ReviewFactory reviewFactory,
    IMediaUrlResolver mediaUrlResolver,
    ILogger<ReviewInvitationTriggerHandler> logger,
    IPaymentService? paymentService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.NewStatus != OrderStatus.Completed || notification.SuppressCustomerMessages)
            {
                return;
            }

            await TryScheduleForInvoiceAsync(
                notification.Order.InvoiceId,
                notification.Order.Id,
                ReviewInvitationTrigger.OrderDelivered,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed evaluating review invitation trigger on OrderStatusChangedNotification for order {OrderId}.",
                notification.Order.Id);
        }
    }

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.SuppressCustomerMessages)
            {
                return;
            }

            var invoiceId = await ResolveInvoiceIdForOrderAsync(notification.Shipment.OrderId, cancellationToken);
            if (!invoiceId.HasValue)
            {
                return;
            }

            await TryScheduleForInvoiceAsync(
                invoiceId.Value,
                notification.Shipment.OrderId,
                ReviewInvitationTrigger.ShipmentCreated,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed evaluating review invitation trigger on ShipmentCreatedNotification for shipment {ShipmentId}.",
                notification.Shipment.Id);
        }
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.SuppressCustomerMessages)
            {
                return;
            }

            if (notification.NewStatus is not (ShipmentStatus.Delivered or ShipmentStatus.PickedUp))
            {
                return;
            }

            var invoiceId = await ResolveInvoiceIdForOrderAsync(notification.Shipment.OrderId, cancellationToken);
            if (!invoiceId.HasValue)
            {
                return;
            }

            await TryScheduleForInvoiceAsync(
                invoiceId.Value,
                notification.Shipment.OrderId,
                ReviewInvitationTrigger.OrderDelivered,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed evaluating review invitation trigger on ShipmentStatusChangedNotification for shipment {ShipmentId}.",
                notification.Shipment.Id);
        }
    }

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken) =>
        HandlePaymentSettledAsync(notification.WasPaidBefore ? null : notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    private async Task HandlePaymentSettledAsync(Payment? payment, CancellationToken cancellationToken)
    {
        try
        {
            if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
            {
                return;
            }

            if (paymentService != null)
            {
                var status = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, cancellationToken);
                if (status != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }

            await TryScheduleForInvoiceAsync(
                payment.InvoiceId,
                orderId: null,
                ReviewInvitationTrigger.OrderPaid,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed evaluating review invitation trigger on payment for invoice {InvoiceId}.",
                payment?.InvoiceId);
        }
    }

    private async Task<Guid?> ResolveInvoiceIdForOrderAsync(Guid orderId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoiceId = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => (Guid?)o.InvoiceId)
                .FirstOrDefaultAsync(ct));
        scope.Complete();
        return invoiceId;
    }

    private async Task TryScheduleForInvoiceAsync(
        Guid invoiceId,
        Guid? orderId,
        ReviewInvitationTrigger firedTrigger,
        CancellationToken ct)
    {
        // Load invoice header first so we can enter its exact store scope before reading store settings & active provider
        Guid? invoiceStoreId;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            invoiceStoreId = await readScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(ct));
            readScope.Complete();
        }

        await storeContext.RunInEntityStoreScopeAsync(
            invoiceStoreId,
            multiStoreService,
            async scopedCt =>
            {
                var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(scopedCt);
                var reviewSettings = runtimeSettings.Reviews;
                if (!reviewSettings.Enabled || !reviewSettings.EnableReviewInvitations)
                {
                    return;
                }

                if (reviewSettings.InvitationTrigger != firedTrigger)
                {
                    return;
                }

                var activeProvider = await reviewProviderManager.GetActiveProviderAsync(scopedCt);
                if (activeProvider == null || !activeProvider.Metadata.SupportsInvitations)
                {
                    return;
                }

                var providerAlias = activeProvider.Metadata.Alias;
                var websiteUrl = runtimeSettings.Merchello.Store?.WebsiteUrl?.TrimEnd('/');
                var delayDays = Math.Clamp(reviewSettings.InvitationDelayDays, 0, 90);

                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var invoice = await db.Invoices
                        .AsNoTracking()
                        .AsSplitQuery()
                        .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems!)
                        .FirstOrDefaultAsync(i => i.Id == invoiceId, scopedCt);

                    if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
                    {
                        return false;
                    }

                    // Never send review invitations for historical imported orders
                    if (string.Equals(invoice.Source?.Type, Constants.InvoiceSources.Import, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    var customerEmail = invoice.BillingAddress?.Email?.Trim();
                    var customerName = invoice.BillingAddress?.Name?.Trim();
                    Guid? customerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null;

                    if (customerId.HasValue)
                    {
                        var customer = await db.Customers
                            .AsNoTracking()
                            .Where(c => c.Id == customerId.Value)
                            .Select(c => new { c.Email, c.FirstName, c.LastName, c.AcceptsMarketing, c.IsAnonymized })
                            .FirstOrDefaultAsync(scopedCt);

                        if (customer != null)
                        {
                            if (customer.IsAnonymized)
                            {
                                return false;
                            }

                            if (reviewSettings.RequireMarketingConsent && !customer.AcceptsMarketing)
                            {
                                return false;
                            }

                            if (string.IsNullOrWhiteSpace(customerEmail))
                            {
                                customerEmail = customer.Email;
                            }

                            if (string.IsNullOrWhiteSpace(customerName))
                            {
                                customerName = $"{customer.FirstName} {customer.LastName}".Trim();
                            }
                        }
                    }
                    else if (reviewSettings.RequireMarketingConsent)
                    {
                        return false;
                    }

                    if (string.IsNullOrWhiteSpace(customerEmail))
                    {
                        return false;
                    }

                    var alreadyExists = await db.ReviewInvitations
                        .AsNoTracking()
                        .AnyAsync(
                            i => i.InvoiceId == invoice.Id && i.ProviderAlias == providerAlias,
                            scopedCt);

                    if (alreadyExists)
                    {
                        return false;
                    }

                    var lineItems = (invoice.Orders ?? [])
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue)
                        .ToList();

                    var productIds = lineItems
                        .Select(li => li.ProductId!.Value)
                        .Distinct()
                        .ToList();

                    if (productIds.Count == 0)
                    {
                        return false;
                    }

                    var productLookup = await db.Products
                        .AsNoTracking()
                        .Where(p => productIds.Contains(p.Id))
                        .Select(p => new
                        {
                            p.Id,
                            p.ProductRootId,
                            p.Name,
                            p.Sku,
                            RootName = p.ProductRoot != null ? p.ProductRoot.RootName : p.Name,
                            RootUrl = p.ProductRoot != null ? p.ProductRoot.RootUrl : null,
                            RootImages = p.ProductRoot != null ? p.ProductRoot.RootImages : null
                        })
                        .ToDictionaryAsync(x => x.Id, scopedCt);

                    List<ReviewInvitationProductItem> snapshotItems = [];
                    HashSet<Guid> seenRoots = [];
                    foreach (var li in lineItems)
                    {
                        if (!li.ProductId.HasValue || !productLookup.TryGetValue(li.ProductId.Value, out var prod))
                        {
                            continue;
                        }

                        if (!seenRoots.Add(prod.ProductRootId))
                        {
                            continue;
                        }

                        string? imageUrl = null;
                        if (prod.RootImages is { Count: > 0 })
                        {
                            var firstImg = prod.RootImages[0];
                            imageUrl = Guid.TryParse(firstImg, out var mediaKey)
                                ? mediaUrlResolver.ResolveMediaUrl(mediaKey)
                                : firstImg;
                        }

                        string? productUrl = null;
                        if (!string.IsNullOrWhiteSpace(prod.RootUrl))
                        {
                            var relative = "/" + prod.RootUrl.TrimStart('/');
                            productUrl = !string.IsNullOrWhiteSpace(websiteUrl)
                                ? $"{websiteUrl}{relative}"
                                : relative;
                        }

                        var variantSummary = !string.IsNullOrWhiteSpace(prod.Name) &&
                            !string.Equals(prod.Name, prod.RootName, StringComparison.OrdinalIgnoreCase)
                            ? prod.Name
                            : null;

                        snapshotItems.Add(new ReviewInvitationProductItem
                        {
                            ProductRootId = prod.ProductRootId,
                            ProductId = prod.Id,
                            ProductName = prod.RootName ?? li.Name ?? "Product",
                            VariantSummary = variantSummary,
                            Sku = prod.Sku ?? li.Sku,
                            ProductUrl = productUrl,
                            ImageUrl = imageUrl,
                            IsReviewed = false
                        });
                    }

                    if (snapshotItems.Count == 0)
                    {
                        return false;
                    }

                    var (invitation, _) = reviewFactory.CreateInvitation(
                        invoiceId: invoice.Id,
                        customerEmail: customerEmail,
                        customerName: string.IsNullOrWhiteSpace(customerName) ? "Customer" : customerName,
                        scheduledForUtc: DateTime.UtcNow.AddDays(delayDays),
                        providerAlias: providerAlias,
                        storeId: invoice.StoreId,
                        orderId: orderId ?? invoice.Orders?.FirstOrDefault()?.Id,
                        customerId: customerId,
                        productItemsJson: JsonSerializer.Serialize(snapshotItems, JsonOptions));

                    db.ReviewInvitations.Add(invitation);
                    await db.SaveChangesAsync(scopedCt);
                    return true;
                });
                scope.Complete();
            },
            ct);
    }
}
