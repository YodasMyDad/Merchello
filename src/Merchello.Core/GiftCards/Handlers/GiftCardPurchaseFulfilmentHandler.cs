using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.GiftCards.Handlers;

/// <summary>
/// Automatically issues and activates purchased LineItemType.GiftCard items once their invoice reaches Paid status.
/// Idempotent via SourceInvoiceId + SourceLineItemId checks.
/// </summary>
[NotificationHandlerPriority(1550)]
public class GiftCardPurchaseFulfilmentHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IGiftCardService giftCardService,
    ILogger<GiftCardPurchaseFulfilmentHandler> logger)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken);
            if (invoice == null || invoice.Orders == null || invoice.Orders.Count == 0)
            {
                return;
            }

            var giftCardItems = invoice.Orders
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

            // Check existing cards issued for this invoice to guarantee idempotency
            var existingForInvoice = await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters
            {
                CustomerId = invoice.CustomerId,
                Page = 1,
                PageSize = 200
            }, cancellationToken);

            var alreadyIssuedLineItemIds = existingForInvoice.Items
                .Where(g => g.SourceInvoiceId == invoice.Id && g.SourceLineItemId.HasValue)
                .GroupBy(g => g.SourceLineItemId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());

            foreach (var item in giftCardItems)
            {
                var existingCount = alreadyIssuedLineItemIds.GetValueOrDefault(item.Id, 0);
                var toIssue = item.Quantity - existingCount;
                if (toIssue <= 0)
                {
                    continue;
                }

                var recipientEmail = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientEmail)
                    ?? invoice.BillingAddress?.Email;
                var recipientName = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardRecipientName)
                    ?? invoice.BillingAddress?.Name;
                var personalMessage = ExtractString(item.ExtendedData, Constants.ExtendedDataKeys.GiftCardPersonalMessage);

                for (var i = 0; i < toIssue; i++)
                {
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
                        PerformedBy = "Checkout"
                    }, cancellationToken);

                    if (!createResult.Success)
                    {
                        logger.LogWarning(
                            "Failed to issue purchased gift card for invoice {InvoiceId}, line item {LineItemId}: {Message}",
                            invoice.Id,
                            item.Id,
                            createResult.Messages.FirstOrDefault()?.Message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error issuing purchased gift cards for payment {PaymentId}", payment.Id);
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
