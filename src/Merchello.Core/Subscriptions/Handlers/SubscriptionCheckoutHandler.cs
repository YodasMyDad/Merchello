using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Handlers;

/// <summary>
/// Provisions <see cref="Subscription"/> records when initial checkout payment settles on an invoice
/// containing recurring subscription line items (<see cref="Constants.ExtendedDataKeys.IsSubscription"/> = true).
/// Idempotent across PaymentCreated and PaymentCaptured notifications.
/// An order held for a late or second payment starts nothing until staff release it.
/// </summary>
[NotificationHandlerPriority(1550)]
public class SubscriptionCheckoutHandler(
    IInvoiceService invoiceService,
    ISubscriptionService subscriptionService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SubscriptionCheckoutHandler> logger,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    ICurrencyService? currencyService = null,
    ITaxService? taxService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPaymentService? paymentService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ISubscriptionSetUpService? subscriptionSetUpService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>
{
    private readonly ISubscriptionSetUpService _setUpService = subscriptionSetUpService ?? new SubscriptionSetUpService(
        invoiceService,
        subscriptionService,
        new SubscriptionRenewalQuoteService(
            efCoreScopeProvider,
            currencyService,
            shippingCostResolver,
            taxService,
            storeSettingsService: storeSettingsService),
        efCoreScopeProvider,
        NullLogger<SubscriptionSetUpService>.Instance,
        savedPaymentMethodService,
        currencyService,
        storeSettingsService,
        storeContext,
        multiStoreService,
        paymentService,
        shippingCostResolver);

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        SetUpAsync(() => _setUpService.SetUpForPaymentAsync(notification.Payment, cancellationToken), notification.Payment.InvoiceId);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        SetUpAsync(() => _setUpService.SetUpForPaymentAsync(notification.Payment, cancellationToken), notification.Payment.InvoiceId);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken) =>
        SetUpAsync(
            () => notification.Payment is { } payment ? _setUpService.SetUpForPaymentAsync(payment, cancellationToken) : Task.CompletedTask,
            notification.Invoice.Id);

    /// <summary>
    /// Starts the subscriptions that waited for staff to release an order held for a late or second payment.
    /// </summary>
    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (LatePaymentHandler.IsReleaseOfLatePaymentHold(notification))
            {
                await _setUpService.SetUpForReleasedOrderAsync(notification.Order, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error starting subscriptions for released order {OrderId}", notification.Order.Id);
        }
    }

    private async Task SetUpAsync(Func<Task> setUpAsync, Guid invoiceId)
    {
        try
        {
            await setUpAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error setting up subscriptions for paid invoice {InvoiceId}", invoiceId);
        }
    }
}
