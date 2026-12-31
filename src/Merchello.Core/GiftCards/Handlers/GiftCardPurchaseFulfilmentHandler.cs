using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.GiftCards.Handlers;

/// <summary>
/// Issues bought gift cards once their invoice is paid. A card in an order on hold waits for the release, because a card
/// is money: once it is spent, it cannot be taken back. <see cref="IPurchasedGiftCardService"/> does the work.
/// </summary>
[NotificationHandlerPriority(1550)]
public class GiftCardPurchaseFulfilmentHandler
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>
{
    private readonly IPurchasedGiftCardService? _purchasedGiftCardService;
    private readonly ILogger<GiftCardPurchaseFulfilmentHandler> _logger;

    /// <summary>
    /// For code that was built before <see cref="IPurchasedGiftCardService"/>, which it gets from the site.
    /// </summary>
    public GiftCardPurchaseFulfilmentHandler(
        IInvoiceService invoiceService,
        IPaymentService paymentService,
        IGiftCardService giftCardService,
        ILogger<GiftCardPurchaseFulfilmentHandler> logger,
        IStoreContext? storeContext = null,
        IMerchelloMultiStoreService? multiStoreService = null)
        : this(invoiceService, paymentService, giftCardService, logger, storeContext, multiStoreService, null)
    {
    }

    /// <summary>
    /// Only the logger and the last service are used. The container needs one constructor with every parameter of the
    /// others.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public GiftCardPurchaseFulfilmentHandler(
        IInvoiceService? invoiceService,
        IPaymentService? paymentService,
        IGiftCardService? giftCardService,
        ILogger<GiftCardPurchaseFulfilmentHandler> logger,
        IStoreContext? storeContext,
        IMerchelloMultiStoreService? multiStoreService,
        IPurchasedGiftCardService? purchasedGiftCardService)
    {
        _logger = logger;
        _purchasedGiftCardService = purchasedGiftCardService;
    }

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(GetSettledInvoiceId(notification.Payment), cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(GetSettledInvoiceId(notification.Payment), cancellationToken);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(notification.Invoice.Id, cancellationToken);

    // GiftCardRefundClawbackHandler does this for a cancelled order, after it took back the cards of that order.
    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
        => IssueGiftCardsAsync(
            notification is { OldStatus: OrderStatus.OnHold, NewStatus: not (OrderStatus.OnHold or OrderStatus.Cancelled) }
                ? notification.Order.InvoiceId
                : null,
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
            if (_purchasedGiftCardService != null)
            {
                await _purchasedGiftCardService.IssueAsync(invoiceId, cancellationToken);
                return;
            }

            await using var scope = StaticServiceProvider.Instance.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().IssueAsync(invoiceId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error issuing purchased gift cards for invoice {InvoiceId}", invoiceId);
        }
    }
}
