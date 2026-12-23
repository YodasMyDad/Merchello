using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.GiftCards.Handlers;

/// <summary>
/// Automatically issues and activates purchased LineItemType.GiftCard items once their invoice reaches Paid status.
/// Those in an order held for a late or second payment wait until staff release it, because a spent card cannot be refunded.
/// Serialized per-invoice under <see cref="InvoicePaymentLocks"/> and protected across cluster nodes by
/// the unique filtered index on <c>(SourceInvoiceId, SourceLineItemId, IssuanceIndex)</c>.
/// </summary>
[NotificationHandlerPriority(1550)]
public class GiftCardPurchaseFulfilmentHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IGiftCardService giftCardService,
    ILogger<GiftCardPurchaseFulfilmentHandler> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(GetSettledInvoiceId(notification.Payment), cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(GetSettledInvoiceId(notification.Payment), cancellationToken);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(
            LatePaymentHandler.IsReleaseOfLatePaymentHold(notification) ? notification.Order.InvoiceId : null,
            cancellationToken);

    private static Guid? GetSettledInvoiceId(Payment payment) =>
        payment.PaymentSuccess && payment.PaymentType == PaymentType.Payment ? payment.InvoiceId : null;

    private async Task IssueGiftCardsAsync(Guid? settledInvoiceId, CancellationToken cancellationToken)
    {
        if (settledInvoiceId is not { } invoiceId)
        {
            return;
        }

        try
        {
            await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
            {
                var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
                if (invoice == null || invoice.IsCancelled || invoice.IsDeleted || invoice.Orders == null || invoice.Orders.Count == 0)
                {
                    return;
                }

                var giftCardItems = invoice.Orders
                    .Where(o => !LatePaymentHandler.IsHeldForLatePayment(o))
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li => li.LineItemType == LineItemType.GiftCard && li.Quantity > 0 && li.Amount > 0m)
                    .ToList();

                if (giftCardItems.Count == 0)
                {
                    return;
                }

                var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });

                if (status.Status != InvoicePaymentStatus.Paid)
                {
                    return;
                }

                // Enter the purchasing invoice's store scope synchronously so newly issued gift cards
                // inherit the owning store's StoreId and runtime settings even under All-Stores or webhook contexts.
                var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    invoice.StoreId,
                    multiStoreService,
                    cancellationToken);
                using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

                // Query directly by SourceInvoiceId without any 200-card pagination cap
                var existingForInvoice = await giftCardService.GetGiftCardsBySourceInvoiceAsync(
                    invoice.Id,
                    cancellationToken);

                var existingByLineItem = existingForInvoice
                    .Where(g => g.SourceLineItemId.HasValue)
                    .GroupBy(g => g.SourceLineItemId!.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());

                foreach (var item in giftCardItems)
                {
                    var existingForItem = existingByLineItem.GetValueOrDefault(item.Id) ?? [];
                    var toIssue = item.Quantity - existingForItem.Count;
                    if (toIssue <= 0)
                    {
                        continue;
                    }

                    var usedSlots = existingForItem
                        .Where(g => g.IssuanceIndex.HasValue)
                        .Select(g => g.IssuanceIndex!.Value)
                        .ToHashSet();

                    var recipientEmail = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientEmail)
                        ?? invoice.BillingAddress?.Email;
                    var recipientName = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientName)
                        ?? invoice.BillingAddress?.Name;
                    var personalMessage = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardPersonalMessage);

                    var nextSlot = 0;
                    for (var i = 0; i < toIssue; i++)
                    {
                        while (usedSlots.Contains(nextSlot))
                        {
                            nextSlot++;
                        }

                        var slotIndex = nextSlot++;
                        usedSlots.Add(slotIndex);

                        var createResult = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
                        {
                            InitialBalance = item.Amount,
                            CurrencyCode = invoice.CurrencyCode,
                            CardType = GiftCardType.Digital,
                            ActivateImmediately = true,
                            PurchasedByCustomerId = invoice.CustomerId,
                            IssuedToCustomerId = string.Equals(recipientEmail, invoice.BillingAddress?.Email, StringComparison.OrdinalIgnoreCase)
                                ? invoice.CustomerId
                                : null,
                            RecipientEmail = recipientEmail,
                            RecipientName = recipientName,
                            PersonalMessage = personalMessage,
                            SourceInvoiceId = invoice.Id,
                            SourceLineItemId = item.Id,
                            IssuanceIndex = slotIndex,
                            PerformedBy = "Checkout"
                        }, cancellationToken);

                        if (!createResult.Success)
                        {
                            logger.LogWarning(
                                "Failed to issue purchased gift card for invoice {InvoiceId}, line item {LineItemId}, slot {IssuanceIndex}: {Message}",
                                invoice.Id,
                                item.Id,
                                slotIndex,
                                createResult.Messages.FirstOrDefault()?.Message);
                        }
                    }
                }
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error issuing purchased gift cards for invoice {InvoiceId}", invoiceId);
        }
    }

    private static string? ExtractString(Dictionary<string, object>? data, string key)
    {
        if (data == null || !data.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        var value = unwrapped?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
