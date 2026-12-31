using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Notifications;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;

namespace Merchello.Automate.Bridge;

/// <summary>
/// Bridges Merchello domain notifications (dispatched by <c>MerchelloNotificationPublisher</c>)
/// into Umbraco's <see cref="IEventAggregator"/> as immutable, pre-enriched Automate bridge notifications.
/// Runs at priority <c>2250</c> (after timeline <c>2000</c>, email <c>2100</c>, and webhooks <c>2200</c>).
/// </summary>
[NotificationHandlerPriority(2250)]
public sealed class MerchelloAutomateNotificationBridgeHandler(
    IEventAggregator eventAggregator,
    IServiceScopeFactory serviceScopeFactory,
    IOptionsMonitor<MerchelloAutomateOptions> optionsMonitor,
    ILogger<MerchelloAutomateNotificationBridgeHandler> logger,
    ITriggerSubscriptionRegistry? triggerSubscriptionRegistry = null,
    IAutomationOriginAccessor? automationOriginAccessor = null,
    ISeedDataInstallationState? seedDataInstallationState = null)
    : INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<InvoiceOverdueNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<PaymentFailedNotification>,
      INotificationAsyncHandler<PaymentDisputeOpenedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<FulfilmentSubmissionFailedNotification>,
      INotificationAsyncHandler<LowStockNotification>,
      INotificationAsyncHandler<CustomerCreatedNotification>,
      INotificationAsyncHandler<CheckoutAbandonedNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFirstNotification>,
      INotificationAsyncHandler<CheckoutAbandonedReminderNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFinalNotification>,
      INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<ProductCreatedNotification>,
      INotificationAsyncHandler<ProductSavedNotification>,
      INotificationAsyncHandler<CustomerSavedNotification>,
      INotificationAsyncHandler<CustomerErasedNotification>,
      INotificationAsyncHandler<CheckoutRecoveredNotification>,
      INotificationAsyncHandler<CheckoutRecoveryConvertedNotification>,
      INotificationAsyncHandler<DiscountCodeAppliedNotification>,
      INotificationAsyncHandler<DiscountStatusChangedNotification>,
      INotificationAsyncHandler<FulfilmentSubmittedNotification>,
      INotificationAsyncHandler<InvoiceReminderNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>,
      INotificationAsyncHandler<DigitalProductDeliveredNotification>,
      INotificationAsyncHandler<ExchangeRateFetchFailedNotification>,
      INotificationAsyncHandler<GiftCardCreatedNotification>,
      INotificationAsyncHandler<GiftCardRedeemedNotification>,
      INotificationAsyncHandler<DraftOrderCreatedNotification>,
      INotificationAsyncHandler<DraftOrderConvertedNotification>,
      INotificationAsyncHandler<SubscriptionCreatedNotification>,
      INotificationAsyncHandler<SubscriptionRenewedNotification>,
      INotificationAsyncHandler<SubscriptionPaymentFailedNotification>,
      INotificationAsyncHandler<SubscriptionTrialEndingNotification>,
      INotificationAsyncHandler<SubscriptionPausedNotification>,
      INotificationAsyncHandler<SubscriptionResumedNotification>,
      INotificationAsyncHandler<SubscriptionCancelledNotification>,
      INotificationAsyncHandler<SubscriptionEndedNotification>,
      INotificationAsyncHandler<ReturnRequestedNotification>,
      INotificationAsyncHandler<ReturnApprovedNotification>,
      INotificationAsyncHandler<ReturnReceivedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>
{
    public async Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.OrderCreated, cancellationToken))
            {
                return;
            }

            var order = notification.Order;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken);
            var (memberKey, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, order.WarehouseId, cancellationToken);
            var resolvedStoreId = order.StoreId ?? invoice?.StoreId;

            await PublishBridgedAsync(
                new MerchelloAutomateOrderCreatedNotification
                {
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    WarehouseId = order.WarehouseId,
                    WarehouseName = warehouseName,
                    Status = order.Status.ToString(),
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    MemberKey = memberKey,
                    SourceType = invoice?.Source?.Type ?? Merchello.Core.Constants.InvoiceSources.Web,
                    Total = invoice?.Total ?? 0m,
                    CurrencyCode = invoice?.CurrencyCode ?? string.Empty,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? invoice?.Total ?? 0m,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? invoice?.CurrencyCode ?? string.Empty,
                    ShippingCost = order.ShippingCost,
                    ItemCount = order.LineItems?.Sum(li => li.Quantity) ?? 0,
                    DateCreatedUtc = order.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain,
                    StoreId = resolvedStoreId
                },
                resolvedStoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(OrderCreatedNotification));
        }
    }

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.OrderStatusChanged, cancellationToken))
            {
                return;
            }

            var order = notification.Order;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, order.WarehouseId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateOrderStatusChangedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    WarehouseId = order.WarehouseId,
                    WarehouseName = warehouseName,
                    OldStatus = notification.OldStatus.ToString(),
                    NewStatus = notification.NewStatus.ToString(),
                    Reason = notification.Reason,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? invoice?.Total ?? 0m,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? invoice?.CurrencyCode ?? string.Empty,
                    DateUpdatedUtc = order.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                order.StoreId ?? invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(OrderStatusChangedNotification));
        }
    }

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.OrderCustomStatusChanged, cancellationToken))
            {
                return;
            }

            var order = notification.Order;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, order.WarehouseId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateOrderCustomStatusChangedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    WarehouseId = order.WarehouseId,
                    WarehouseName = warehouseName,
                    CoreOrderStatus = order.Status.ToString(),
                    PreviousCustomStatusId = notification.PreviousStatus?.Id,
                    PreviousCustomStatusAlias = notification.PreviousStatus?.Alias,
                    PreviousCustomStatusName = notification.PreviousStatus?.Name,
                    NewCustomStatusId = notification.NewStatus?.Id,
                    NewCustomStatusAlias = notification.NewStatus?.Alias,
                    NewCustomStatusName = notification.NewStatus?.Name,
                    Reason = notification.Reason,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? invoice?.Total ?? 0m,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? invoice?.CurrencyCode ?? string.Empty,
                    DateUpdatedUtc = order.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                order.StoreId ?? invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(OrderCustomStatusChangedNotification));
        }
    }

    public async Task HandleAsync(InvoiceSavedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.InvoiceCreated, cancellationToken))
            {
                return;
            }

            var invoice = notification.Invoice;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var (memberKey, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateInvoiceCreatedNotification
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    MemberKey = memberKey,
                    SourceType = invoice.Source?.Type ?? Merchello.Core.Constants.InvoiceSources.Web,
                    Channel = invoice.Channel,
                    SubTotal = invoice.SubTotal,
                    Tax = invoice.Tax,
                    Discount = invoice.Discount,
                    Total = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    TotalInStoreCurrency = invoice.TotalInStoreCurrency ?? invoice.Total,
                    StoreCurrencyCode = invoice.StoreCurrencyCode,
                    PricingExchangeRate = invoice.PricingExchangeRate,
                    OrderCount = invoice.Orders?.Count ?? 0,
                    PurchaseOrder = invoice.PurchaseOrder,
                    DateCreatedUtc = invoice.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(InvoiceSavedNotification));
        }
    }

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.WasPaidBefore ? null : notification.Payment, cancellationToken);

    private async Task HandlePaymentSettledAsync(Payment? payment, CancellationToken cancellationToken)
    {
        try
        {
            if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
            {
                return;
            }

            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.InvoicePaid, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var paymentService = scope.ServiceProvider.GetService<IPaymentService>();

            if (paymentService is not null)
            {
                var status = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, cancellationToken);
                if (status != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }

            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, payment.Invoice, payment.InvoiceId, cancellationToken);
            var (memberKey, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var digitalService = scope.ServiceProvider.GetService<IDigitalProductService>();
            var isDigitalOnly = digitalService is not null &&
                                await digitalService.IsDigitalOnlyInvoiceAsync(payment.InvoiceId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateInvoicePaidNotification
                {
                    InvoiceId = payment.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    PaymentId = payment.Id,
                    SettlingPaymentId = await ResolveSettlingPaymentIdAsync(paymentService, invoice, payment, cancellationToken),
                    PaymentProviderAlias = payment.PaymentProviderAlias ?? string.Empty,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    MemberKey = memberKey,
                    SourceType = invoice?.Source?.Type ?? Merchello.Core.Constants.InvoiceSources.Web,
                    AmountPaid = payment.Amount,
                    CurrencyCode = payment.CurrencyCode,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? payment.AmountInStoreCurrency ?? payment.Amount,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? payment.CurrencyCode,
                    IsDigitalOnly = isDigitalOnly,
                    PaidAtUtc = payment.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, "PaymentSettled");
        }
    }

    /// <summary>
    /// Finds the payment that completed the invoice's current total, by adding up its payments in the order in which
    /// they were made. Two part payments that are handled late therefore name the same one, and so does an extra
    /// payment for an invoice that is already paid.
    /// </summary>
    private static async Task<Guid> ResolveSettlingPaymentIdAsync(
        IPaymentService? paymentService,
        Invoice? invoice,
        Payment payment,
        CancellationToken cancellationToken)
    {
        if (paymentService is null || invoice is null)
        {
            return payment.Id;
        }

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
            .OrderBy(p => p.DateCreated)
            .ThenBy(p => p.Id)
            .ToList();

        for (var count = 1; count <= payments.Count; count++)
        {
            var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments.Take(count),
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            }).Status;

            if (status == InvoicePaymentStatus.Paid)
            {
                return payments[count - 1].Id;
            }
        }

        return payment.Id;
    }

    public async Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.InvoiceCancelled, cancellationToken))
            {
                return;
            }

            var invoice = notification.Invoice;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateInvoiceCancelledNotification
                {
                    EventId = BridgedEventId.For(notification),
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Reason = notification.Reason,
                    CancelledOrderCount = notification.CancelledOrderCount,
                    CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    Total = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    TotalInStoreCurrency = invoice.TotalInStoreCurrency ?? invoice.Total,
                    StoreCurrencyCode = invoice.StoreCurrencyCode,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(InvoiceCancelledNotification));
        }
    }

    public async Task HandleAsync(InvoiceOverdueNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.InvoiceOverdue, cancellationToken))
            {
                return;
            }

            var invoice = notification.Invoice;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var (balanceDue, balanceDueInStoreCurrency) = await ResolveBalanceDueAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateInvoiceOverdueNotification
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    DaysOverdue = notification.DaysOverdue,
                    ReminderNumber = notification.ReminderNumber,
                    DueDateUtc = invoice.DueDate,
                    BalanceDue = balanceDue,
                    CurrencyCode = invoice.CurrencyCode,
                    BalanceDueInStoreCurrency = balanceDueInStoreCurrency,
                    StoreCurrencyCode = invoice.StoreCurrencyCode,
                    CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(InvoiceOverdueNotification));
        }
    }

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.PaymentRefunded, cancellationToken))
            {
                return;
            }

            var refund = notification.RefundPayment;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, refund.Invoice, refund.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomatePaymentRefundedNotification
                {
                    InvoiceId = refund.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    OriginalPaymentId = notification.OriginalPayment.Id,
                    RefundPaymentId = refund.Id,
                    PaymentProviderAlias = refund.PaymentProviderAlias ?? notification.OriginalPayment.PaymentProviderAlias ?? string.Empty,
                    RefundAmount = notification.RefundAmount,
                    CurrencyCode = refund.CurrencyCode,
                    RefundAmountInStoreCurrency = Math.Abs(refund.AmountInStoreCurrency ?? notification.RefundAmount),
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? refund.CurrencyCode,
                    RefundReason = notification.RefundReason,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(PaymentRefundedNotification));
        }
    }

    public async Task HandleAsync(PaymentFailedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.PaymentFailed, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoice = notification.Invoice;
            if (invoice is null && notification.InvoiceId.HasValue && notification.InvoiceId.Value != Guid.Empty)
            {
                invoice = await ResolveInvoiceAsync(scope.ServiceProvider, null, notification.InvoiceId.Value, cancellationToken);
            }

            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomatePaymentFailedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    InvoiceId = notification.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber,
                    ProviderAlias = notification.ProviderAlias,
                    TransactionId = notification.TransactionId,
                    IsCancelled = notification.IsCancelled,
                    Reason = notification.Reason,
                    Amount = notification.Amount,
                    CurrencyCode = notification.CurrencyCode ?? invoice?.CurrencyCode,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(PaymentFailedNotification));
        }
    }

    public async Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.PaymentDisputeOpened, cancellationToken))
            {
                return;
            }

            var payment = notification.Payment;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, payment.Invoice, payment.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var currencyService = scope.ServiceProvider.GetRequiredService<ICurrencyService>();

            await PublishBridgedAsync(
                new MerchelloAutomatePaymentDisputeOpenedNotification
                {
                    InvoiceId = payment.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    PaymentId = payment.Id,
                    DisputeId = notification.DisputeId,
                    PaymentProviderAlias = payment.PaymentProviderAlias ?? string.Empty,
                    Reason = notification.Reason,
                    Amount = notification.Amount ?? payment.Amount,
                    CurrencyCode = notification.CurrencyCode,
                    AmountInStoreCurrency = payment.GetDisputedAmountInStoreCurrency(
                        notification.Amount, notification.CurrencyCode, invoice, currencyService),
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? payment.CurrencyCode,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(PaymentDisputeOpenedNotification));
        }
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ShipmentStatusChanged, cancellationToken))
            {
                return;
            }

            var shipment = notification.Shipment;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoiceService = scope.ServiceProvider.GetService<IInvoiceService>();

            var order = shipment.Order;
            if (order is null && invoiceService is not null && shipment.OrderId != Guid.Empty)
            {
                order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, cancellationToken);
            }

            var invoice = order is not null
                ? await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken)
                : null;
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateShipmentStatusChangedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    ShipmentId = shipment.Id,
                    OrderId = shipment.OrderId,
                    InvoiceId = invoice?.Id ?? order?.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    WarehouseId = shipment.WarehouseId,
                    OldStatus = notification.OldStatus.ToString(),
                    NewStatus = notification.NewStatus.ToString(),
                    Carrier = shipment.Carrier,
                    TrackingNumber = shipment.TrackingNumber,
                    TrackingUrl = shipment.TrackingUrl,
                    CustomerEmail = customerEmail ?? shipment.Address?.Email,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                order?.StoreId ?? invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ShipmentStatusChangedNotification));
        }
    }

    public async Task HandleAsync(FulfilmentSubmissionFailedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.FulfilmentSubmissionFailed, cancellationToken))
            {
                return;
            }

            var order = notification.Order;
            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateFulfilmentSubmissionFailedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    ProviderKey = notification.ProviderConfiguration.ProviderKey,
                    ProviderName = notification.ProviderConfiguration.DisplayName ?? notification.ProviderConfiguration.ProviderKey,
                    ErrorMessage = notification.ErrorMessage,
                    RetryCount = notification.RetryCount,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                order.StoreId ?? invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(FulfilmentSubmissionFailedNotification));
        }
    }

    public async Task HandleAsync(LowStockNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.LowStock, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var productService = scope.ServiceProvider.GetService<IProductService>();
            var product = productService is not null
                ? await productService.GetProduct(
                    new GetProductParameters { ProductId = notification.ProductId, IncludeProductRoot = true },
                    cancellationToken)
                : null;
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, notification.WarehouseId, cancellationToken);

            await PublishForCatalogOrWarehouseStoresAsync(
                () => new MerchelloAutomateLowStockNotification
                {
                    EventId = BridgedEventId.For(notification),
                    ProductId = notification.ProductId,
                    ProductRootId = product?.ProductRootId,
                    Sku = product?.Sku,
                    ProductName = notification.ProductName ?? product?.Name ?? product?.ProductRoot?.RootName,
                    WarehouseId = notification.WarehouseId,
                    WarehouseName = warehouseName,
                    CurrentStock = notification.CurrentStock,
                    Threshold = notification.Threshold,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                product?.ProductRootId,
                notification.WarehouseId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(LowStockNotification));
        }
    }

    public async Task HandleAsync(CustomerCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CustomerCreated, cancellationToken))
            {
                return;
            }

            var customer = notification.Customer;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateCustomerCreatedNotification
                {
                    CustomerId = customer.Id,
                    Email = customer.Email,
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Phone = customer.Phone,
                    MemberKey = customer.MemberKey,
                    AcceptsMarketing = customer.AcceptsMarketing,
                    HasAccountTerms = customer.HasAccountTerms,
                    Tags = customer.Tags ?? [],
                    DateCreatedUtc = customer.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(CustomerCreatedNotification));
        }
    }

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken cancellationToken)
        => PublishCheckoutAbandonedAsync(
            notification.AbandonedCheckoutId,
            notification.BasketId,
            "Detected",
            0,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.BasketTotalInStoreCurrency,
            notification.CurrencyCode,
            notification.FormattedTotal,
            notification.ItemCount,
            notification.RecoveryLink,
            cancellationToken);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken cancellationToken)
        => PublishCheckoutAbandonedBaseAsync(notification, "First", cancellationToken);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken cancellationToken)
        => PublishCheckoutAbandonedBaseAsync(notification, "Reminder", cancellationToken);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken cancellationToken)
        => PublishCheckoutAbandonedBaseAsync(notification, "Final", cancellationToken);

    private Task PublishCheckoutAbandonedBaseAsync(
        CheckoutAbandonedNotificationBase notification,
        string stage,
        CancellationToken cancellationToken)
        => PublishCheckoutAbandonedAsync(
            notification.AbandonedCheckoutId,
            notification.BasketId,
            stage,
            notification.EmailSequenceNumber,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.BasketTotalInStoreCurrency,
            notification.CurrencyCode,
            notification.FormattedTotal,
            notification.ItemCount,
            notification.RecoveryLink,
            cancellationToken);

    private async Task PublishCheckoutAbandonedAsync(
        Guid abandonedCheckoutId,
        Guid? basketId,
        string stage,
        int emailSequenceNumber,
        string? customerEmail,
        string? customerName,
        decimal basketTotal,
        decimal? basketTotalInStoreCurrency,
        string? currencyCode,
        string formattedTotal,
        int itemCount,
        string? recoveryLink,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CheckoutAbandoned, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
            var storeCurrency = currencyCode ?? "USD";
            if (storeSettingsService is not null)
            {
                var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                storeCurrency = runtimeSettings.Merchello.StoreCurrencyCode;
            }

            decimal resolvedStoreTotal;
            if (basketTotalInStoreCurrency.HasValue)
            {
                resolvedStoreTotal = basketTotalInStoreCurrency.Value;
            }
            else if (string.IsNullOrWhiteSpace(currencyCode) ||
                     string.Equals(currencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                resolvedStoreTotal = basketTotal;
            }
            else
            {
                decimal? persistedOrConverted = null;

                var abandonedCheckoutService = scope.ServiceProvider.GetService<IAbandonedCheckoutService>();
                if (abandonedCheckoutService is not null && abandonedCheckoutId != Guid.Empty)
                {
                    var checkout = await abandonedCheckoutService.GetByIdAsync(abandonedCheckoutId, cancellationToken);
                    if (checkout?.BasketTotalInStoreCurrency is { } persistedTotal)
                    {
                        persistedOrConverted = persistedTotal;
                    }
                }

                if (!persistedOrConverted.HasValue)
                {
                    var exchangeRateCache = scope.ServiceProvider.GetService<IExchangeRateCache>();
                    if (exchangeRateCache is not null)
                    {
                        var storeToPresentmentRate = await exchangeRateCache.GetRateAsync(storeCurrency, currencyCode, cancellationToken);
                        if (storeToPresentmentRate is > 0m)
                        {
                            var rawConverted = basketTotal / storeToPresentmentRate.Value;
                            var currencyService = scope.ServiceProvider.GetService<ICurrencyService>();
                            persistedOrConverted = currencyService is not null
                                ? currencyService.Round(rawConverted, storeCurrency)
                                : Math.Round(rawConverted, 2, MidpointRounding.AwayFromZero);
                        }
                    }
                }

                resolvedStoreTotal = persistedOrConverted ?? 0m;
            }

            await PublishBridgedAsync(
                new MerchelloAutomateCheckoutAbandonedNotification
                {
                    AbandonedCheckoutId = abandonedCheckoutId,
                    BasketId = basketId,
                    Stage = stage,
                    EmailSequenceNumber = emailSequenceNumber,
                    CustomerEmail = customerEmail,
                    CustomerName = customerName,
                    BasketTotal = basketTotal,
                    CurrencyCode = currencyCode ?? storeCurrency,
                    BasketTotalInStoreCurrency = resolvedStoreTotal,
                    StoreCurrencyCode = storeCurrency,
                    FormattedTotal = formattedTotal,
                    ItemCount = itemCount,
                    RecoveryLink = recoveryLink,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, $"CheckoutAbandoned({stage})");
        }
    }

    public async Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.StockAdjusted, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var productService = scope.ServiceProvider.GetService<IProductService>();
            var product = productService is not null
                ? await productService.GetProduct(
                    new GetProductParameters { ProductId = notification.ProductId },
                    cancellationToken)
                : null;
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, notification.WarehouseId, cancellationToken);

            var direction = notification.NewStock <= 0
                ? "OutOfStock"
                : notification.Change > 0
                    ? "Increased"
                    : notification.Change < 0
                        ? "Decreased"
                        : "Unchanged";

            var adjustedAtUtc = DateTime.UtcNow;
            await PublishForCatalogOrWarehouseStoresAsync(
                () => new MerchelloAutomateStockAdjustedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    ProductId = notification.ProductId,
                    ProductRootId = product?.ProductRootId,
                    Sku = product?.Sku,
                    ProductName = product?.Name,
                    WarehouseId = notification.WarehouseId,
                    WarehouseName = warehouseName,
                    PreviousStock = notification.PreviousStock,
                    NewStock = notification.NewStock,
                    Change = notification.Change,
                    Direction = direction,
                    Reason = notification.Reason,
                    AdjustedAtUtc = adjustedAtUtc,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                product?.ProductRootId,
                notification.WarehouseId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(StockAdjustedNotification));
        }
    }

    public async Task HandleAsync(ProductCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ProductCreated, cancellationToken))
            {
                return;
            }

            var root = notification.Product;
            var origin = automationOriginAccessor?.Current;
            var variants = root.Products?.ToList() ?? [];
            var prices = variants.Select(v => v.GetEffectiveSalePricing().EffectivePrice).ToList();

            var occurredAtUtc = DateTime.UtcNow;
            var primarySku = variants.FirstOrDefault(v => v.Default)?.Sku ?? variants.FirstOrDefault()?.Sku;
            decimal? minPrice = prices.Count > 0 ? prices.Min() : null;
            decimal? maxPrice = prices.Count > 0 ? prices.Max() : null;

            await PublishForCatalogOrWarehouseStoresAsync(
                () => new MerchelloAutomateProductCreatedNotification
                {
                    ProductRootId = root.Id,
                    RootName = root.RootName,
                    RootUrl = root.RootUrl,
                    IsDigitalProduct = root.IsDigitalProduct,
                    AllowExternalCarrierShipping = root.AllowExternalCarrierShipping,
                    VariantCount = variants.Count,
                    PrimarySku = primarySku,
                    MinPrice = minPrice,
                    MaxPrice = maxPrice,
                    OccurredAtUtc = occurredAtUtc,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                root.Id,
                warehouseId: null,
                existingScopeProvider: null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ProductCreatedNotification));
        }
    }

    public async Task HandleAsync(ProductSavedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ProductSaved, cancellationToken))
            {
                return;
            }

            var root = notification.Product;
            var origin = automationOriginAccessor?.Current;
            var variants = root.Products?.ToList() ?? [];
            var prices = variants.Select(v => v.GetEffectiveSalePricing().EffectivePrice).ToList();

            var occurredAtUtc = DateTime.UtcNow;
            var primarySku = variants.FirstOrDefault(v => v.Default)?.Sku ?? variants.FirstOrDefault()?.Sku;
            decimal? minPrice = prices.Count > 0 ? prices.Min() : null;
            decimal? maxPrice = prices.Count > 0 ? prices.Max() : null;

            await PublishForCatalogOrWarehouseStoresAsync(
                () => new MerchelloAutomateProductSavedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    ProductRootId = root.Id,
                    RootName = root.RootName,
                    RootUrl = root.RootUrl,
                    IsDigitalProduct = root.IsDigitalProduct,
                    AllowExternalCarrierShipping = root.AllowExternalCarrierShipping,
                    VariantCount = variants.Count,
                    PrimarySku = primarySku,
                    MinPrice = minPrice,
                    MaxPrice = maxPrice,
                    OccurredAtUtc = occurredAtUtc,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                root.Id,
                warehouseId: null,
                existingScopeProvider: null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ProductSavedNotification));
        }
    }

    public async Task HandleAsync(CustomerSavedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var customer = notification.Customer;
            // Never fire CustomerUpdated for GDPR-anonymized customers; CustomerErasedNotification covers erasure.
            if (customer.IsAnonymized)
            {
                return;
            }

            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CustomerUpdated, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateCustomerUpdatedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    CustomerId = customer.Id,
                    Email = customer.Email,
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Phone = customer.Phone,
                    MemberKey = customer.MemberKey,
                    AcceptsMarketing = customer.AcceptsMarketing,
                    IsFlagged = customer.IsFlagged,
                    HasAccountTerms = customer.HasAccountTerms,
                    TaxExempt = customer.TaxExempt,
                    Tags = customer.Tags ?? [],
                    DateUpdatedUtc = customer.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(CustomerSavedNotification));
        }
    }

    public async Task HandleAsync(CustomerErasedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CustomerErased, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateCustomerErasedNotification
                {
                    CustomerId = notification.CustomerId,
                    AnonymizedAtUtc = notification.AnonymizedAtUtc,
                    AnonymizedBy = notification.AnonymizedBy,
                    LinkedMemberDeleted = notification.LinkedMemberDeleted,
                    InvoicesPreservedAndScrubbed = notification.InvoicesPreservedAndScrubbed,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(CustomerErasedNotification));
        }
    }

    public async Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CheckoutRecovered, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            await PublishBridgedAsync(
                new MerchelloAutomateCheckoutRecoveredNotification
                {
                    AbandonedCheckoutId = notification.AbandonedCheckoutId,
                    BasketId = notification.BasketId,
                    CustomerEmail = notification.CustomerEmail,
                    BasketTotal = notification.BasketTotal,
                    CurrencyCode = notification.CurrencyCode ?? string.Empty,
                    OriginalAbandonmentDateUtc = notification.OriginalAbandonmentDate,
                    RecoveredDateUtc = notification.RecoveredDate,
                    HoursToRecovery = Math.Round(notification.TimeToRecovery.TotalHours, 2),
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(CheckoutRecoveredNotification));
        }
    }

    public async Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.CheckoutRecoveryConverted, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, null, notification.InvoiceId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateCheckoutRecoveryConvertedNotification
                {
                    AbandonedCheckoutId = notification.AbandonedCheckoutId,
                    InvoiceId = notification.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    CustomerEmail = notification.CustomerEmail ?? invoice?.BillingAddress?.Email,
                    OrderTotal = notification.OrderTotal,
                    CurrencyCode = notification.CurrencyCode ?? invoice?.CurrencyCode ?? string.Empty,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? invoice?.Total ?? notification.OrderTotal,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? notification.CurrencyCode ?? string.Empty,
                    OriginalAbandonmentDateUtc = notification.OriginalAbandonmentDate,
                    RecoveredDateUtc = notification.RecoveredDate,
                    ConvertedDateUtc = notification.ConvertedDate,
                    HoursToConversion = Math.Round(notification.TimeToConversion.TotalHours, 2),
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(CheckoutRecoveryConvertedNotification));
        }
    }

    public async Task HandleAsync(DiscountCodeAppliedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.DiscountCodeApplied, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            var basket = notification.Basket;
            var discount = notification.Discount;

            await PublishBridgedAsync(
                new MerchelloAutomateDiscountCodeAppliedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    BasketId = basket.Id,
                    DiscountId = discount.Id,
                    DiscountName = discount.Name,
                    DiscountCode = discount.Code,
                    ValueType = discount.ValueType.ToString(),
                    Value = discount.Value,
                    CustomerId = basket.CustomerId,
                    BasketTotal = basket.Total,
                    CurrencyCode = basket.Currency ?? string.Empty,
                    AppliedAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                basket.StoreId ?? discount.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(DiscountCodeAppliedNotification));
        }
    }

    public async Task HandleAsync(DiscountStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.DiscountStatusChanged, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            var discount = notification.Discount;

            await PublishBridgedAsync(
                new MerchelloAutomateDiscountStatusChangedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    DiscountId = discount.Id,
                    DiscountName = discount.Name,
                    DiscountCode = discount.Code,
                    OldStatus = notification.OldStatus.ToString(),
                    NewStatus = notification.NewStatus.ToString(),
                    StartsAtUtc = discount.StartsAt,
                    EndsAtUtc = discount.EndsAt,
                    ChangedAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                discount.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(DiscountStatusChangedNotification));
        }
    }

    public async Task HandleAsync(FulfilmentSubmittedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.FulfilmentSubmitted, cancellationToken))
            {
                return;
            }

            var order = notification.Order;
            var config = notification.ProviderConfiguration;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, order.Invoice, order.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var warehouseName = await ResolveWarehouseNameAsync(scope.ServiceProvider, order.WarehouseId, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateFulfilmentSubmittedNotification
                {
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    WarehouseId = order.WarehouseId,
                    WarehouseName = warehouseName,
                    ProviderKey = config.ProviderKey,
                    ProviderName = config.DisplayName ?? config.ProviderKey,
                    ProviderReference = notification.ProviderReference,
                    CustomerEmail = customerEmail,
                    TotalInStoreCurrency = invoice?.TotalInStoreCurrency ?? invoice?.Total ?? 0m,
                    StoreCurrencyCode = invoice?.StoreCurrencyCode ?? invoice?.CurrencyCode ?? string.Empty,
                    SubmittedAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                order.StoreId ?? invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(FulfilmentSubmittedNotification));
        }
    }

    public async Task HandleAsync(InvoiceReminderNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.InvoiceDueSoon, cancellationToken))
            {
                return;
            }

            var invoice = notification.Invoice;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var (balanceDue, balanceDueStore) = await ResolveBalanceDueAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomateInvoiceDueSoonNotification
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    DaysUntilDue = notification.DaysUntilDue,
                    DueDateUtc = invoice.DueDate,
                    BalanceDue = balanceDue,
                    CurrencyCode = invoice.CurrencyCode,
                    BalanceDueInStoreCurrency = balanceDueStore,
                    StoreCurrencyCode = invoice.StoreCurrencyCode ?? invoice.CurrencyCode,
                    CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(InvoiceReminderNotification));
        }
    }

    public async Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.PaymentDisputeResolved, cancellationToken))
            {
                return;
            }

            var payment = notification.Payment;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, payment.Invoice, payment.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            await PublishBridgedAsync(
                new MerchelloAutomatePaymentDisputeResolvedNotification
                {
                    InvoiceId = payment.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    PaymentId = payment.Id,
                    PaymentProviderAlias = payment.PaymentProviderAlias,
                    DisputeId = notification.DisputeId,
                    Outcome = notification.Outcome,
                    Amount = notification.Amount ?? Math.Abs(payment.Amount),
                    CurrencyCode = notification.CurrencyCode,
                    CustomerId = invoice is not null && invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    ResolvedAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice?.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(PaymentDisputeResolvedNotification));
        }
    }

    public async Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.DigitalProductDelivered, cancellationToken))
            {
                return;
            }

            var invoice = notification.Invoice;
            var links = notification.DownloadLinks ?? [];
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);

            var earliestExpiry = links
                .Where(l => l.ExpiresUtc.HasValue)
                .Select(l => l.ExpiresUtc!.Value)
                .OrderBy(d => d)
                .Cast<DateTime?>()
                .FirstOrDefault();

            await PublishBridgedAsync(
                new MerchelloAutomateDigitalProductDeliveredNotification
                {
                    EventId = BridgedEventId.For(notification),
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                    CustomerEmail = customerEmail,
                    LinkCount = links.Count,
                    FileNames = links.Select(l => l.FileName).Where(f => !string.IsNullOrWhiteSpace(f)).ToList(),
                    EarliestExpiryUtc = earliestExpiry,
                    DeliveredAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                invoice.StoreId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(DigitalProductDeliveredNotification));
        }
    }

    public async Task HandleAsync(ExchangeRateFetchFailedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ExchangeRateFetchFailed, cancellationToken))
            {
                return;
            }

            var origin = automationOriginAccessor?.Current;
            await PublishBridgedAsync(
                new MerchelloAutomateExchangeRateFetchFailedNotification
                {
                    EventId = BridgedEventId.For(notification),
                    ProviderAlias = notification.ProviderAlias,
                    BaseCurrency = notification.BaseCurrency,
                    ErrorMessage = notification.ErrorMessage,
                    ConsecutiveFailureCount = notification.ConsecutiveFailureCount,
                    OccurredAtUtc = DateTime.UtcNow,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                null,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ExchangeRateFetchFailedNotification));
        }
    }

    private async Task<bool> ShouldBridgeAsync(string triggerAlias, CancellationToken cancellationToken)
    {
        if (!optionsMonitor.CurrentValue.Enabled)
        {
            return false;
        }

        if (seedDataInstallationState?.IsInstalling == true)
        {
            return false;
        }

        if (MerchelloAutomateRecursionContext.IsSuppressed)
        {
            return false;
        }

        if (triggerSubscriptionRegistry is not null &&
            !await triggerSubscriptionRegistry.HasSubscribersAsync(triggerAlias, cancellationToken))
        {
            return false;
        }

        return true;
    }

    private static async Task<Invoice?> ResolveInvoiceAsync(
        IServiceProvider serviceProvider,
        Invoice? existing,
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        if (existing is not null)
        {
            return existing;
        }

        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        var invoiceService = serviceProvider.GetService<IInvoiceService>();
        return invoiceService is not null
            ? await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken)
            : null;
    }

    private static async Task<(Guid? MemberKey, string? Email)> ResolveCustomerContextAsync(
        IServiceProvider serviceProvider,
        Invoice? invoice,
        CancellationToken cancellationToken)
    {
        if (invoice is null)
        {
            return (null, null);
        }

        Guid? memberKey = null;
        var email = invoice.BillingAddress?.Email;
        if (invoice.CustomerId != Guid.Empty)
        {
            var customerService = serviceProvider.GetService<ICustomerService>();
            if (customerService is not null)
            {
                var customer = await customerService.GetByIdAsync(invoice.CustomerId, cancellationToken);
                if (customer is not null && !customer.IsAnonymized)
                {
                    memberKey = customer.MemberKey;
                    email ??= customer.Email;
                }
            }
        }

        return (memberKey, email);
    }

    private static async Task<string?> ResolveWarehouseNameAsync(
        IServiceProvider serviceProvider,
        Guid warehouseId,
        CancellationToken cancellationToken)
    {
        if (warehouseId == Guid.Empty)
        {
            return null;
        }

        var warehouseService = serviceProvider.GetService<IWarehouseService>();
        if (warehouseService is null)
        {
            return null;
        }

        var warehouse = await warehouseService.GetWarehouseByIdAsync(warehouseId, cancellationToken);
        return warehouse?.Name;
    }

    private static async Task<(decimal BalanceDue, decimal BalanceDueInStoreCurrency)> ResolveBalanceDueAsync(
        IServiceProvider serviceProvider,
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        var paymentService = serviceProvider.GetService<IPaymentService>();
        if (paymentService is null)
        {
            return (invoice.Total, invoice.TotalInStoreCurrency ?? invoice.Total);
        }

        var payments = invoice.Payments ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
        var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        return (details.BalanceDue, details.BalanceDueInStoreCurrency ?? details.BalanceDue);
    }

    private void LogBridgeError(Exception ex, string notificationName)
    {
        logger.LogError(
            ex,
            "Error bridging Merchello {NotificationType} to Umbraco Automate.",
            notificationName);
    }

    public async Task HandleAsync(GiftCardCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.GiftCardCreated, cancellationToken))
            {
                return;
            }

            var card = notification.GiftCard;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateGiftCardCreatedNotification
                {
                    GiftCardId = card.Id,
                    MaskedCode = MaskGiftCardCode(card.Code),
                    CardType = card.CardType.ToString(),
                    Status = card.Status.ToString(),
                    InitialBalance = card.InitialBalance,
                    CurrentBalance = card.CurrentBalance,
                    CurrencyCode = card.CurrencyCode,
                    PurchasedByCustomerId = card.PurchasedByCustomerId,
                    IssuedToCustomerId = card.IssuedToCustomerId,
                    RecipientEmail = card.RecipientEmail,
                    RecipientName = card.RecipientName,
                    ExpirationDateUtc = card.ExpirationDate,
                    DateCreatedUtc = card.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                card.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(GiftCardCreatedNotification));
        }
    }

    public async Task HandleAsync(GiftCardRedeemedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.GiftCardRedeemed, cancellationToken))
            {
                return;
            }

            var card = notification.GiftCard;
            var tx = notification.Transaction;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateGiftCardRedeemedNotification
                {
                    GiftCardId = card.Id,
                    TransactionId = tx.Id,
                    MaskedCode = MaskGiftCardCode(card.Code),
                    AmountRedeemed = Math.Abs(tx.Amount),
                    BalanceAfter = tx.BalanceAfter,
                    CurrencyCode = card.CurrencyCode,
                    Status = card.Status.ToString(),
                    InvoiceId = tx.InvoiceId,
                    IssuedToCustomerId = card.IssuedToCustomerId,
                    DateCreatedUtc = tx.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                card.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(GiftCardRedeemedNotification));
        }
    }

    public async Task HandleAsync(DraftOrderCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.DraftOrderCreated, cancellationToken))
            {
                return;
            }

            var draft = notification.DraftOrder;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateDraftOrderCreatedNotification
                {
                    DraftOrderId = draft.Id,
                    DraftNumber = draft.DraftNumber,
                    Status = draft.Status.ToString(),
                    CustomerId = draft.CustomerId,
                    CustomerEmail = draft.CustomerEmail ?? draft.BillingAddress?.Email,
                    Total = draft.Total,
                    CurrencyCode = draft.CurrencyCode,
                    ItemCount = draft.TotalItemCount,
                    ReserveInventory = draft.ReserveInventory,
                    DateCreatedUtc = draft.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                draft.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(DraftOrderCreatedNotification));
        }
    }

    public async Task HandleAsync(DraftOrderConvertedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.DraftOrderConverted, cancellationToken))
            {
                return;
            }

            var draft = notification.DraftOrder;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateDraftOrderConvertedNotification
                {
                    DraftOrderId = draft.Id,
                    DraftNumber = draft.DraftNumber,
                    InvoiceId = notification.InvoiceId,
                    InvoiceNumber = notification.InvoiceNumber,
                    CustomerId = draft.CustomerId,
                    CustomerEmail = draft.CustomerEmail ?? draft.BillingAddress?.Email,
                    Total = draft.Total,
                    CurrencyCode = draft.CurrencyCode,
                    DateUpdatedUtc = draft.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                draft.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(DraftOrderConvertedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionCreated, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionCreatedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    ProductId = sub.ProductId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    Status = sub.Status.ToString(),
                    BillingInterval = sub.BillingInterval.ToString(),
                    BillingIntervalCount = sub.BillingIntervalCount,
                    Amount = sub.Amount,
                    CurrencyCode = sub.CurrencyCode,
                    Quantity = sub.Quantity,
                    NextBillingDateUtc = sub.NextBillingDate,
                    DateCreatedUtc = sub.DateCreated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionCreatedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionRenewedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionRenewed, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionRenewedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    RenewalInvoiceId = notification.RenewalInvoice?.Id,
                    RenewalInvoiceNumber = notification.RenewalInvoice?.InvoiceNumber,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    Amount = sub.Amount,
                    CurrencyCode = sub.CurrencyCode,
                    NextBillingDateUtc = sub.NextBillingDate,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId ?? notification.RenewalInvoice?.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionRenewedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionCancelled, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionCancelledNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    CancelAtPeriodEnd = notification.CancelAtPeriodEnd,
                    Reason = notification.Reason,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionCancelledNotification));
        }
    }

    public async Task HandleAsync(SubscriptionPaymentFailedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionPaymentFailed, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionPaymentFailedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    Status = sub.Status.ToString(),
                    FailureReason = notification.FailureReason,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionPaymentFailedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionTrialEndingNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionTrialEnding, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionTrialEndingNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    TrialEndsAtUtc = sub.TrialEndsAt,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionTrialEndingNotification));
        }
    }

    public async Task HandleAsync(SubscriptionPausedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionPaused, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionPausedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    ResumeAtUtc = sub.ResumeAt,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionPausedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionResumedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionResumed, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionResumedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    NextBillingDateUtc = sub.NextBillingDate,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionResumedNotification));
        }
    }

    public async Task HandleAsync(SubscriptionEndedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.SubscriptionEnded, cancellationToken))
            {
                return;
            }

            var sub = notification.Subscription;
            var origin = automationOriginAccessor?.Current;

            await PublishBridgedAsync(
                new MerchelloAutomateSubscriptionEndedNotification
                {
                    StoreId = sub.StoreId,
                    SubscriptionId = sub.Id,
                    CustomerId = sub.CustomerId,
                    PlanName = sub.PlanName,
                    PaymentProviderAlias = sub.PaymentProviderAlias,
                    EndedAtUtc = sub.EndedAt,
                    DateUpdatedUtc = sub.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                sub.StoreId,
                null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(SubscriptionEndedNotification));
        }
    }

    public async Task HandleAsync(ReturnRequestedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ReturnRequested, cancellationToken))
            {
                return;
            }

            var ret = notification.Return;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, ret.Invoice, ret.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var storeId = ret.StoreId ?? invoice?.StoreId;

            await PublishBridgedAsync(
                new MerchelloAutomateReturnRequestedNotification
                {
                    StoreId = storeId,
                    ReturnId = ret.Id,
                    RmaNumber = ret.RmaNumber,
                    InvoiceId = ret.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    CustomerId = ret.CustomerId,
                    CustomerEmail = customerEmail,
                    ReturnType = ret.ReturnType.ToString(),
                    Status = ret.Status.ToString(),
                    RefundAmount = ret.RefundAmount,
                    CurrencyCode = ret.CurrencyCode,
                    ItemCount = ret.LineItems?.Sum(li => li.QuantityRequested) ?? 0,
                    DateRequestedUtc = ret.DateRequested,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                storeId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ReturnRequestedNotification));
        }
    }

    public async Task HandleAsync(ReturnApprovedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ReturnApproved, cancellationToken))
            {
                return;
            }

            var ret = notification.Return;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, ret.Invoice, ret.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var storeId = ret.StoreId ?? invoice?.StoreId;

            await PublishBridgedAsync(
                new MerchelloAutomateReturnApprovedNotification
                {
                    StoreId = storeId,
                    ReturnId = ret.Id,
                    RmaNumber = ret.RmaNumber,
                    InvoiceId = ret.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    CustomerId = ret.CustomerId,
                    CustomerEmail = customerEmail,
                    ReturnType = ret.ReturnType.ToString(),
                    ApprovedBy = ret.ApprovedBy,
                    Carrier = ret.Carrier,
                    TrackingNumber = ret.TrackingNumber,
                    DateApprovedUtc = ret.DateApproved ?? ret.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                storeId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ReturnApprovedNotification));
        }
    }

    public async Task HandleAsync(ReturnReceivedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ReturnReceived, cancellationToken))
            {
                return;
            }

            var ret = notification.Return;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, ret.Invoice, ret.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var storeId = ret.StoreId ?? invoice?.StoreId;

            await PublishBridgedAsync(
                new MerchelloAutomateReturnReceivedNotification
                {
                    StoreId = storeId,
                    ReturnId = ret.Id,
                    RmaNumber = ret.RmaNumber,
                    InvoiceId = ret.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    CustomerId = ret.CustomerId,
                    CustomerEmail = customerEmail,
                    ReturnType = ret.ReturnType.ToString(),
                    ReceivedQuantity = ret.LineItems?.Sum(li => li.QuantityReceived) ?? 0,
                    RefundAmount = ret.RefundAmount,
                    CurrencyCode = ret.CurrencyCode,
                    DateReceivedUtc = ret.DateReceived ?? ret.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                storeId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ReturnReceivedNotification));
        }
    }

    public async Task HandleAsync(ReturnRefundedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ShouldBridgeAsync(MerchelloAutomateConstants.TriggerAliases.ReturnRefunded, cancellationToken))
            {
                return;
            }

            var ret = notification.Return;
            var origin = automationOriginAccessor?.Current;

            using var scope = serviceScopeFactory.CreateScope();
            var invoice = await ResolveInvoiceAsync(scope.ServiceProvider, ret.Invoice, ret.InvoiceId, cancellationToken);
            var (_, customerEmail) = await ResolveCustomerContextAsync(scope.ServiceProvider, invoice, cancellationToken);
            var storeId = ret.StoreId ?? invoice?.StoreId;

            await PublishBridgedAsync(
                new MerchelloAutomateReturnRefundedNotification
                {
                    StoreId = storeId,
                    ReturnId = ret.Id,
                    RmaNumber = ret.RmaNumber,
                    InvoiceId = ret.InvoiceId,
                    InvoiceNumber = invoice?.InvoiceNumber ?? string.Empty,
                    CustomerId = ret.CustomerId,
                    CustomerEmail = customerEmail,
                    ReturnType = ret.ReturnType.ToString(),
                    RefundAmount = notification.RefundAmount,
                    RestockingFee = ret.RestockingFee,
                    CurrencyCode = ret.CurrencyCode,
                    RefundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency,
                    RefundPaymentId = ret.RefundPaymentId,
                    GiftCardId = ret.GiftCardId,
                    ExchangeInvoiceId = ret.ExchangeInvoiceId,
                    DateCompletedUtc = ret.DateCompleted ?? ret.DateUpdated,
                    OriginRunId = origin?.RunId,
                    OriginAutomationChain = origin?.AutomationChain
                },
                storeId,
                scope.ServiceProvider,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex, nameof(ReturnRefundedNotification));
        }
    }

    private async Task PublishForCatalogOrWarehouseStoresAsync<TNotification>(
        Func<TNotification> createNotification,
        Guid? productRootId,
        Guid? warehouseId,
        IServiceProvider? existingScopeProvider,
        CancellationToken cancellationToken)
        where TNotification : MerchelloAutomateBridgeNotificationBase
    {
        IServiceScope? ownedScope = null;
        try
        {
            var provider = existingScopeProvider;
            if (provider is null)
            {
                ownedScope = serviceScopeFactory.CreateScope();
                provider = ownedScope.ServiceProvider;
            }

            var storeContext = provider.GetService<IStoreContext>();
            var ambientStoreId = storeContext is { IsAllStoresScope: false }
                ? storeContext.GetStampStoreId()
                : null;

            if (ambientStoreId.HasValue && ambientStoreId.Value != Guid.Empty)
            {
                await PublishBridgedAsync(createNotification(), ambientStoreId, provider, cancellationToken);
                return;
            }

            var multiStoreService = provider.GetService<IMerchelloMultiStoreService>();
            if (multiStoreService is null)
            {
                await PublishBridgedAsync(createNotification(), null, provider, cancellationToken);
                return;
            }

            var activeStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, cancellationToken);
            if (activeStores.Count == 0)
            {
                await PublishBridgedAsync(createNotification(), null, provider, cancellationToken);
                return;
            }

            List<(Guid StoreId, string StoreKey)> targetStores = [];
            foreach (var store in activeStores)
            {
                if (productRootId.HasValue && store.RestrictCatalogToAssignedProducts)
                {
                    var allowedProducts = await multiStoreService.GetAllowedProductRootIdsAsync(store.Id, cancellationToken);
                    if (allowedProducts != null && !allowedProducts.Contains(productRootId.Value))
                    {
                        continue;
                    }
                }

                if (warehouseId.HasValue && store.RestrictWarehousesToAssigned)
                {
                    var allowedWarehouses = await multiStoreService.GetAllowedWarehouseIdsAsync(store.Id, cancellationToken);
                    if (allowedWarehouses != null && !allowedWarehouses.Contains(warehouseId.Value))
                    {
                        continue;
                    }
                }

                targetStores.Add((store.Id, store.StoreKey));
            }

            foreach (var (storeId, storeKey) in targetStores)
            {
                var notification = createNotification();
                notification.StoreKey = storeKey;
                await PublishBridgedAsync(notification, storeId, provider, cancellationToken);
            }
        }
        finally
        {
            ownedScope?.Dispose();
        }
    }

    private async Task PublishBridgedAsync<TNotification>(
        TNotification bridgeNotification,
        Guid? explicitStoreId,
        IServiceProvider? existingScopeProvider,
        CancellationToken cancellationToken)
        where TNotification : MerchelloAutomateBridgeNotificationBase
    {
        IServiceScope? ownedScope = null;
        try
        {
            var provider = existingScopeProvider;
            if (provider is null)
            {
                ownedScope = serviceScopeFactory.CreateScope();
                provider = ownedScope.ServiceProvider;
            }

            var storeContext = provider.GetService<IStoreContext>();
            var resolvedStoreId = explicitStoreId ?? bridgeNotification.StoreId ?? storeContext?.GetStampStoreId();
            string? resolvedStoreKey = bridgeNotification.StoreKey;

            if (!resolvedStoreId.HasValue || resolvedStoreId.Value == Guid.Empty)
            {
                var multiStoreService = provider.GetService<IMerchelloMultiStoreService>();
                if (multiStoreService is not null)
                {
                    var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                    if (defaultStore is not null)
                    {
                        resolvedStoreId = defaultStore.Id;
                        if (string.IsNullOrWhiteSpace(resolvedStoreKey))
                        {
                            resolvedStoreKey = defaultStore.StoreKey;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedStoreKey) && resolvedStoreId.HasValue && resolvedStoreId.Value != Guid.Empty)
            {
                if (storeContext is not null && storeContext.CurrentStoreId == resolvedStoreId.Value)
                {
                    resolvedStoreKey = storeContext.CurrentStoreKey;
                }
                else
                {
                    var multiStoreService = provider.GetService<IMerchelloMultiStoreService>();
                    if (multiStoreService is not null)
                    {
                        var store = await multiStoreService.GetStoreByIdAsync(resolvedStoreId.Value, cancellationToken);
                        resolvedStoreKey = store?.StoreKey;
                    }
                }
            }

            bridgeNotification.StoreId = resolvedStoreId;
            bridgeNotification.StoreKey = resolvedStoreKey ?? storeContext?.CurrentStoreKey;
        }
        finally
        {
            ownedScope?.Dispose();
        }

        await eventAggregator.PublishAsync(bridgeNotification, cancellationToken);
    }

    private static string MaskGiftCardCode(string code) =>
        GiftCardCodeMask.Mask(code);
}
