using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Factory for creating sample notification instances for email preview and testing.
/// </summary>
public class SampleNotificationFactory : ISampleNotificationFactory
{
    private const string SamplePurchaseOrder = "PO-10001";

    private readonly IEmailTopicRegistry _topicRegistry;
    private readonly Dictionary<Type, Func<MerchelloNotification>> _sampleProviders;

    public SampleNotificationFactory(IEmailTopicRegistry topicRegistry)
    {
        _topicRegistry = topicRegistry;
        _sampleProviders = BuildSampleProviders();
    }

    /// <inheritdoc />
    public MerchelloNotification? CreateSampleNotification(string topic)
    {
        var notificationType = _topicRegistry.GetNotificationType(topic);
        if (notificationType == null)
            return null;

        // Check if we have an explicit provider for this type
        if (_sampleProviders.TryGetValue(notificationType, out var provider))
            return provider();

        // Try reflection for types with settable properties (like CheckoutAbandonedNotificationBase subclasses)
        return TryCreateViaReflection(notificationType);
    }

    private Dictionary<Type, Func<MerchelloNotification>> BuildSampleProviders()
    {
        return new Dictionary<Type, Func<MerchelloNotification>>
        {
            // Invoice notifications
            [typeof(InvoiceSavedNotification)] = () => new InvoiceSavedNotification(CreateSampleInvoice()),
            [typeof(InvoiceDeletedNotification)] = () => new InvoiceDeletedNotification(CreateSampleInvoice()),
            [typeof(InvoiceCancelledNotification)] = () => new InvoiceCancelledNotification(CreateSampleInvoice(), "Customer requested cancellation", 1),
            [typeof(InvoiceReminderNotification)] = () => new InvoiceReminderNotification(CreateSampleInvoice(), 7),
            [typeof(InvoiceOverdueNotification)] = () => new InvoiceOverdueNotification(CreateSampleInvoice(), 5, 1),

            // Payment notifications
            [typeof(PaymentCreatedNotification)] = () => new PaymentCreatedNotification(CreateSamplePayment()),
            [typeof(PaymentFailedNotification)] = () =>
            {
                var invoice = CreateSampleInvoice();
                return new PaymentFailedNotification(
                    invoice.Id,
                    "stripe",
                    "txn_failed_sample123",
                    isCancelled: false,
                    reason: "Card declined by issuing bank",
                    amount: invoice.Total,
                    currencyCode: invoice.CurrencyCode,
                    invoice: invoice);
            },
            [typeof(PaymentRefundedNotification)] = () =>
            {
                var originalPayment = CreateSamplePayment();
                var refundPayment = CreateSampleRefundPayment(originalPayment.Invoice!);
                return new PaymentRefundedNotification(originalPayment, refundPayment);
            },

            // Order notifications
            [typeof(OrderCreatedNotification)] = () => new OrderCreatedNotification(CreateSampleOrder()),
            [typeof(OrderSavedNotification)] = () => new OrderSavedNotification(CreateSampleOrder()),
            [typeof(OrderStatusChangedNotification)] = () => new OrderStatusChangedNotification(CreateSampleOrder(), OrderStatus.Pending, OrderStatus.Processing),
            [typeof(OrderCustomStatusChangedNotification)] = () => new OrderCustomStatusChangedNotification(
                CreateSampleOrder(),
                null,
                new CustomOrderStatus
                {
                    Id = Guid.NewGuid(),
                    Alias = "awaiting-engraving",
                    Name = "Awaiting Engraving",
                    ColorHex = "#8b5cf6",
                    MappedOrderStatus = OrderStatus.Processing
                },
                "Assigned to engraving workshop"),

            // Shipment notifications
            [typeof(ShipmentCreatedNotification)] = () => new ShipmentCreatedNotification(CreateSampleShipment(ShipmentStatus.Preparing)),
            [typeof(ShipmentSavedNotification)] = () => new ShipmentSavedNotification(CreateSampleShipment(ShipmentStatus.Shipped)),
            [typeof(ShipmentStatusChangedNotification)] = () => new ShipmentStatusChangedNotification(CreateSampleShipment(ShipmentStatus.Shipped), ShipmentStatus.Preparing, ShipmentStatus.Shipped),

            // Customer notifications
            [typeof(CustomerCreatedNotification)] = () => new CustomerCreatedNotification(CreateSampleCustomer()),
            [typeof(CustomerSavedNotification)] = () => new CustomerSavedNotification(CreateSampleCustomer()),
            [typeof(CustomerPasswordResetRequestedNotification)] = () => new CustomerPasswordResetRequestedNotification(
                CreateSampleCustomer(),
                "sample-reset-token-abc123",
                "https://example.com/reset-password?token=sample-reset-token-abc123",
                DateTime.UtcNow.AddHours(1)),
            [typeof(CustomerMarketingConfirmationRequestedNotification)] = () => new CustomerMarketingConfirmationRequestedNotification(
                CreateSampleCustomer(),
                "sample-confirm-token-abc123",
                "https://example.com/marketing/confirm?token=sample-confirm-token-abc123",
                DateTime.UtcNow.AddDays(7)),
            [typeof(CustomerAccountActivationRequestedNotification)] = () => new CustomerAccountActivationRequestedNotification(
                CreateSampleCustomer(),
                "sample-activation-token-abc123",
                "https://example.com/account/activate?token=sample-activation-token-abc123",
                DateTime.UtcNow.AddDays(7)),

            // Inventory notifications
            [typeof(LowStockNotification)] = () => new LowStockNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "Sample Product",
                3,
                5),
            [typeof(BackInStockNotification)] = () => new BackInStockNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                "Sample Hoodie",
                "Large / Navy",
                "HOOD-L-NVY",
                "https://example.com/products/sample-hoodie",
                "https://example.com/media/sample-hoodie.jpg",
                "$49.99",
                "customer@example.com",
                "en-US",
                "https://example.com/waitlist/unsubscribe?token=sample-token"),

            // Checkout notifications
            [typeof(CheckoutAbandonedNotification)] = () => new CheckoutAbandonedNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "customer@example.com",
                "John Doe",
                99.99m,
                "USD",
                "https://example.com/checkout/recover/sample-recovery-token",
                formattedTotal: "$99.99",
                lineItems: CreateSampleAbandonedLineItems(),
                unsubscribeLink: "https://example.com/checkout/recovery/unsubscribe?token=sample-unsubscribe-token",
                itemCount: 3),
            [typeof(CheckoutAbandonedFirstNotification)] = CreateAbandonedCheckoutNotification<CheckoutAbandonedFirstNotification>,
            [typeof(CheckoutAbandonedReminderNotification)] = CreateAbandonedCheckoutNotification<CheckoutAbandonedReminderNotification>,
            [typeof(CheckoutAbandonedFinalNotification)] = CreateAbandonedCheckoutNotification<CheckoutAbandonedFinalNotification>,
            [typeof(CheckoutRecoveredNotification)] = () => new CheckoutRecoveredNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "customer@example.com",
                99.99m,
                DateTime.UtcNow.AddDays(-1)),
            [typeof(CheckoutRecoveryConvertedNotification)] = () => new CheckoutRecoveryConvertedNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "customer@example.com",
                99.99m,
                DateTime.UtcNow.AddDays(-2),
                DateTime.UtcNow.AddDays(-1)),

            // Digital product notifications
            [typeof(DigitalProductDeliveredNotification)] = () => new DigitalProductDeliveredNotification(
                CreateSampleInvoice(),
                CreateSampleDownloadLinks()),

            // Fulfilment notifications
            [typeof(SupplierOrderNotification)] = () => new SupplierOrderNotification(
                CreateSampleFulfilmentRequest(),
                "Sample Supplier Inc",
                "supplier@example.com",
                "New Order: ORD-00001"),

            // Gift card notifications
            [typeof(GiftCardActivatedNotification)] = () => new GiftCardActivatedNotification(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = "GC-ABCD-1234-EFGH",
                InitialBalance = 50.00m,
                CurrentBalance = 50.00m,
                CurrencyCode = "USD",
                Status = GiftCardStatus.Active,
                CardType = GiftCardType.Digital,
                RecipientEmail = "recipient@example.com",
                RecipientName = "Jane Doe",
                PersonalMessage = "Happy Birthday!"
            }),
            [typeof(GiftCardExpiringNotification)] = () => new GiftCardExpiringNotification(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = "GC-ABCD-1234-EFGH",
                InitialBalance = 50.00m,
                CurrentBalance = 25.00m,
                CurrencyCode = "USD",
                Status = GiftCardStatus.Active,
                CardType = GiftCardType.Digital,
                RecipientEmail = "recipient@example.com",
                RecipientName = "Jane Doe",
                ExpirationDate = DateTime.UtcNow.AddDays(14)
            }, 14),

            // Draft order notifications
            [typeof(DraftOrderLinkSentNotification)] = () => new DraftOrderLinkSentNotification(new DraftOrder
            {
                Id = Guid.NewGuid(),
                DraftNumber = "DRF-0001",
                Status = DraftOrderStatus.LinkSent,
                CurrencyCode = "USD",
                SubTotal = 120.00m,
                Tax = 12.00m,
                ShippingAmount = 10.00m,
                Total = 142.00m,
                CustomerEmail = "customer@example.com"
            }, "https://example.com/checkout/draft/sample-token", DateTime.UtcNow.AddDays(7)),

            // Review invitation notification
            [typeof(ReviewInvitationEmailNotification)] = () => new ReviewInvitationEmailNotification(
                new ReviewInvitation
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = Guid.NewGuid(),
                    CustomerEmail = "customer@example.com",
                    CustomerName = "Jane Doe",
                    ScheduledForUtc = DateTime.UtcNow,
                    TokenExpiresUtc = DateTime.UtcNow.AddDays(60)
                },
                "https://example.com/reviews/submit/sample-token",
                "https://example.com/reviews/unsubscribe?token=sample-token",
                "INV-10001",
                [
                    new ReviewInvitationProductItem
                    {
                        ProductRootId = Guid.NewGuid(),
                        ProductName = "Sample Product",
                        VariantSummary = "Large / Black",
                        Sku = "SKU-001",
                        ProductUrl = "https://example.com/products/sample-product"
                    }
                ]),

            // Return (RMA) notifications
            [typeof(ReturnRequestedNotification)] = () => new ReturnRequestedNotification(CreateSampleReturn(ReturnStatus.Requested)),
            [typeof(ReturnApprovedNotification)] = () => new ReturnApprovedNotification(CreateSampleReturn(ReturnStatus.Approved)),
            [typeof(ReturnRejectedNotification)] = () => new ReturnRejectedNotification(CreateSampleReturn(ReturnStatus.Rejected), "Item is outside the 30-day return window."),
            [typeof(ReturnReceivedNotification)] = () => new ReturnReceivedNotification(CreateSampleReturn(ReturnStatus.Received)),
            [typeof(ReturnRefundedNotification)] = () =>
            {
                var sampleReturn = CreateSampleReturn(ReturnStatus.Completed);
                var refundPayment = CreateSampleRefundPayment(sampleReturn.Invoice!);
                return new ReturnRefundedNotification(sampleReturn, sampleReturn.RefundAmount, refundPayment);
            },
            [typeof(ReturnStatusChangedNotification)] = () => new ReturnStatusChangedNotification(
                CreateSampleReturn(ReturnStatus.InTransit),
                ReturnStatus.Approved,
                ReturnStatus.InTransit),

            // Subscription notifications
            [typeof(SubscriptionCreatedNotification)] = () => new SubscriptionCreatedNotification(CreateSampleSubscription(SubscriptionStatus.Active)),
            [typeof(SubscriptionRenewedNotification)] = () => new SubscriptionRenewedNotification(CreateSampleSubscription(SubscriptionStatus.Active), CreateSampleInvoice()),
            [typeof(SubscriptionPaymentFailedNotification)] = () => new SubscriptionPaymentFailedNotification(CreateSampleSubscription(SubscriptionStatus.PastDue), "Card declined by issuing bank"),
            [typeof(SubscriptionTrialEndingNotification)] = () => new SubscriptionTrialEndingNotification(CreateSampleSubscription(SubscriptionStatus.Trialing)),
            [typeof(SubscriptionPausedNotification)] = () => new SubscriptionPausedNotification(CreateSampleSubscription(SubscriptionStatus.Paused)),
            [typeof(SubscriptionResumedNotification)] = () => new SubscriptionResumedNotification(CreateSampleSubscription(SubscriptionStatus.Active)),
            [typeof(SubscriptionCancelledNotification)] = () => new SubscriptionCancelledNotification(CreateSampleSubscription(SubscriptionStatus.Active, cancelAtPeriodEnd: true), cancelAtPeriodEnd: true, reason: "Customer requested cancellation"),
            [typeof(SubscriptionEndedNotification)] = () => new SubscriptionEndedNotification(CreateSampleSubscription(SubscriptionStatus.Ended))
        };
    }

    private Subscription CreateSampleSubscription(SubscriptionStatus status, bool cancelAtPeriodEnd = false)
    {
        var customer = CreateSampleCustomer();
        var now = DateTime.UtcNow;
        return new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Customer = customer,
            ProductId = Guid.NewGuid(),
            PlanName = "Monthly Coffee Roasters Club",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_sample_123456",
            ProviderCustomerId = "cus_sample_123456",
            Status = status,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 29.99m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = 29.99m,
            Quantity = 1,
            HasTrial = status == SubscriptionStatus.Trialing,
            TrialEndsAt = status == SubscriptionStatus.Trialing ? now.AddDays(3) : null,
            CurrentPeriodStart = now.AddDays(-27),
            CurrentPeriodEnd = now.AddDays(3),
            NextBillingDate = status is SubscriptionStatus.Cancelled or SubscriptionStatus.Ended ? null : now.AddDays(3),
            CancelAtPeriodEnd = cancelAtPeriodEnd,
            CancelledAt = cancelAtPeriodEnd || status == SubscriptionStatus.Cancelled ? now : null,
            EndedAt = status == SubscriptionStatus.Ended ? now : null,
            IsPaused = status == SubscriptionStatus.Paused,
            PausedAt = status == SubscriptionStatus.Paused ? now : null,
            ResumeAt = status == SubscriptionStatus.Paused ? now.AddDays(14) : null,
            DateCreated = now.AddMonths(-2),
            DateUpdated = now
        };
    }

    private Return CreateSampleReturn(ReturnStatus status)
    {
        var invoice = CreateSampleInvoice();
        var reason = new ReturnReason
        {
            Id = Guid.NewGuid(),
            Name = "Wrong size or fit",
            Description = "Item did not fit as expected.",
            IsActive = true,
            SortOrder = 10
        };
        var returnId = Guid.NewGuid();
        var ret = new Return
        {
            Id = returnId,
            InvoiceId = invoice.Id,
            Invoice = invoice,
            CustomerId = invoice.CustomerId,
            RmaNumber = "RMA-20260115-ABC123",
            Status = status,
            ReturnType = ReturnType.Refund,
            CustomerNotes = "Ordered medium, need large instead.",
            ApprovedBy = status >= ReturnStatus.Approved ? "Support Team" : null,
            RejectionReason = status == ReturnStatus.Rejected ? "Item is outside the 30-day return window." : null,
            Carrier = status is ReturnStatus.Approved or ReturnStatus.InTransit or ReturnStatus.Received or ReturnStatus.Completed ? "UPS" : null,
            TrackingNumber = status is ReturnStatus.InTransit or ReturnStatus.Received or ReturnStatus.Completed ? "1Z999AA10123456784" : null,
            RefundAmount = 49.99m,
            RestockingFee = 0m,
            CurrencyCode = invoice.CurrencyCode,
            RefundAmountInStoreCurrency = 49.99m,
            DateRequested = DateTime.UtcNow.AddDays(-2),
            DateApproved = status >= ReturnStatus.Approved && status != ReturnStatus.Rejected ? DateTime.UtcNow.AddDays(-1) : null,
            DateRejected = status == ReturnStatus.Rejected ? DateTime.UtcNow.AddDays(-1) : null,
            DateReceived = status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed ? DateTime.UtcNow.AddHours(-4) : null,
            DateCompleted = status == ReturnStatus.Completed ? DateTime.UtcNow : null,
            LineItems =
            [
                new ReturnLineItem
                {
                    Id = Guid.NewGuid(),
                    ReturnId = returnId,
                    OriginalLineItemId = Guid.NewGuid(),
                    Sku = "TSHIRT-BLK-M",
                    Name = "Classic T-Shirt - Black / Medium",
                    QuantityRequested = 1,
                    QuantityReceived = status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed ? 1 : 0,
                    QuantityRestocked = status == ReturnStatus.Completed ? 1 : 0,
                    UnitPrice = 49.99m,
                    RefundAmount = 49.99m,
                    ReturnReasonId = reason.Id,
                    ReturnReason = reason,
                    Condition = status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed
                        ? ReturnLineItemCondition.New
                        : ReturnLineItemCondition.Unknown,
                    ShouldRestock = true
                }
            ]
        };
        return ret;
    }

    private MerchelloNotification? TryCreateViaReflection(Type notificationType)
    {
        var parameterlessCtor = notificationType.GetConstructor(Type.EmptyTypes);
        if (parameterlessCtor == null)
            return null;

        try
        {
            var instance = Activator.CreateInstance(notificationType) as MerchelloNotification;
            if (instance == null)
                return null;

            PopulateSampleProperties(instance);
            return instance;
        }
        catch
        {
            return null;
        }
    }

    private void PopulateSampleProperties(object instance)
    {
        var properties = instance.GetType().GetProperties()
            .Where(p => p.CanWrite && p.GetSetMethod() != null);

        foreach (var prop in properties)
        {
            var value = GetSampleValueForProperty(prop.Name, prop.PropertyType);
            if (value != null)
            {
                try
                {
                    prop.SetValue(instance, value);
                }
                catch
                {
                    // Ignore properties that can't be set
                }
            }
        }
    }

    private object? GetSampleValueForProperty(string propertyName, Type propertyType)
    {
        var nameLower = propertyName.ToLowerInvariant();

        if (propertyType == typeof(string))
        {
            return nameLower switch
            {
                "customeremail" or "email" => "customer@example.com",
                "customername" or "name" => "John Doe",
                "currencycode" => "USD",
                "currencysymbol" => "$",
                "recoverylink" => "https://example.com/checkout/recover/sample-recovery-token",
                "unsubscribelink" => "https://example.com/checkout/recovery/unsubscribe?token=sample-unsubscribe-token",
                "formattedtotal" => "$99.99",
                _ => "Sample Value"
            };
        }

        if (propertyType == typeof(decimal))
        {
            return nameLower switch
            {
                "baskettotal" or "total" => 99.99m,
                _ => 0m
            };
        }

        if (propertyType == typeof(int))
        {
            return nameLower switch
            {
                "itemcount" => 3,
                "emailsequencenumber" => 1,
                _ => 0
            };
        }

        if (propertyType == typeof(Guid) || propertyType == typeof(Guid?))
            return Guid.NewGuid();

        return null;
    }

    private Invoice CreateSampleInvoice()
    {
        var invoiceId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        var lineItems = new List<LineItem>
        {
            new()
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                InvoiceId = invoiceId,
                Sku = "SKU-001",
                Name = "Sample Product",
                Quantity = 1,
                Amount = 49.99m,
                LineItemType = LineItemType.Product
            },
            new()
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                InvoiceId = invoiceId,
                Sku = "SKU-002",
                Name = "Another Product",
                Quantity = 2,
                Amount = 19.99m,
                LineItemType = LineItemType.Product
            }
        };

        var order = new Accounting.Models.Order
        {
            Id = orderId,
            InvoiceId = invoiceId,
            WarehouseId = Guid.NewGuid(),
            Status = OrderStatus.Pending,
            ShippingCost = 9.99m,
            LineItems = lineItems
        };

        var invoice = new Invoice
        {
            Id = invoiceId,
            CustomerId = Guid.NewGuid(),
            InvoiceNumber = "INV-00001",
            PurchaseOrder = SamplePurchaseOrder,
            BillingAddress = CreateSampleAddress(),
            ShippingAddress = CreateSampleAddress(),
            Orders = [order],
            SubTotal = 89.97m,
            Tax = 9.00m,
            Total = 108.96m,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            DueDate = DateTime.UtcNow.AddDays(30)
        };

        order.Invoice = invoice;
        return invoice;
    }

    private Accounting.Models.Order CreateSampleOrder()
    {
        var invoice = CreateSampleInvoice();
        var order = invoice.Orders!.First();
        order.Status = OrderStatus.Processing;
        return order;
    }

    private Payment CreateSamplePayment()
    {
        var invoice = CreateSampleInvoice();

        return new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            PaymentMethod = "Credit Card",
            PaymentProviderAlias = "stripe",
            PaymentSuccess = true,
            TransactionId = "txn_sample123",
            Invoice = invoice
        };
    }

    private Payment CreateSampleRefundPayment(Invoice invoice)
    {
        return new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Invoice = invoice,
            Amount = -25.00m,
            CurrencyCode = invoice.CurrencyCode,
            PaymentMethod = "Credit Card",
            PaymentProviderAlias = "stripe",
            PaymentType = Payments.Models.PaymentType.Refund,
            PaymentSuccess = true,
            RefundReason = "Customer requested partial refund",
            TransactionId = "txn_refund123"
        };
    }

    private Shipment CreateSampleShipment(ShipmentStatus status)
    {
        var order = CreateSampleOrder();
        var isPickup = status is ShipmentStatus.ReadyForPickup or ShipmentStatus.PickedUp;
        var sampleWarehouse = new Warehouses.Models.Warehouse
        {
            Id = order.WarehouseId,
            Name = "Flagship Store - Downtown",
            Code = "MAIN-01",
            AllowLocalPickup = true,
            ExpectedReadyTimeLabel = "Usually ready in 2 hours",
            PickupInstructions = "Bring your order confirmation email and photo ID to the customer service desk.",
            Address = new Address
            {
                Name = "Flagship Store - Downtown",
                AddressOne = "450 Market Street",
                TownCity = "San Francisco",
                CountyState = new CountyState { Name = "California", RegionCode = "CA" },
                PostalCode = "94105",
                Country = "United States",
                CountryCode = "US"
            }
        };

        return new Shipment
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Order = order,
            WarehouseId = order.WarehouseId,
            Warehouse = sampleWarehouse,
            ShipmentType = isPickup ? ShipmentType.LocalPickup : ShipmentType.Parcel,
            Address = isPickup ? sampleWarehouse.Address : CreateSampleAddress(),
            TrackingNumber = isPickup ? null : "1Z999AA10123456784",
            TrackingUrl = isPickup ? null : "https://www.ups.com/track?tracknum=1Z999AA10123456784",
            Carrier = isPickup ? null : "UPS",
            Status = status,
            ShippedDate = status is ShipmentStatus.Shipped or ShipmentStatus.Delivered ? DateTime.UtcNow : null,
            ActualDeliveryDate = status == ShipmentStatus.Delivered ? DateTime.UtcNow : null,
            ReadyForPickupDate = isPickup ? DateTime.UtcNow.AddHours(-2) : null,
            PickedUpDate = status == ShipmentStatus.PickedUp ? DateTime.UtcNow : null,
            PickedUpBy = status == ShipmentStatus.PickedUp ? "Jane Doe" : null,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    OrderId = order.Id,
                    InvoiceId = order.InvoiceId,
                    Sku = "SKU-001",
                    Name = "Sample Product",
                    Quantity = 1,
                    Amount = 49.99m,
                    LineItemType = LineItemType.Product
                }
            ]
        };
    }

    private Customer CreateSampleCustomer()
    {
        return new Customer
        {
            Id = Guid.NewGuid(),
            Email = "customer@example.com",
            FirstName = "John",
            LastName = "Doe",
            AcceptsMarketing = true
        };
    }

    private Address CreateSampleAddress()
    {
        return new Address
        {
            Name = "John Doe",
            AddressOne = "123 Main Street",
            AddressTwo = "Apt 4B",
            TownCity = "New York",
            CountyState = new CountyState
            {
                Name = "New York",
                RegionCode = "NY"
            },
            PostalCode = "10001",
            Country = "United States",
            CountryCode = "US",
            Email = "customer@example.com",
            Phone = "+1 (555) 123-4567"
        };
    }

    private List<DownloadLink> CreateSampleDownloadLinks()
    {
        return
        [
            new DownloadLink
            {
                Id = Guid.NewGuid(),
                InvoiceId = Guid.NewGuid(),
                LineItemId = Guid.NewGuid(),
                CustomerId = Guid.NewGuid(),
                MediaId = "12345",
                FileName = "Digital Product Guide.pdf",
                Token = "sample-download-token-abc123",
                ExpiresUtc = DateTime.UtcNow.AddDays(7),
                MaxDownloads = 5,
                DownloadCount = 0,
                DateCreated = DateTime.UtcNow,
                DownloadUrl = "https://example.com/api/merchello/downloads/sample-download-token-abc123"
            }
        ];
    }

    private static FulfilmentOrderRequest CreateSampleFulfilmentRequest()
    {
        return new FulfilmentOrderRequest
        {
            OrderId = Guid.NewGuid(),
            OrderNumber = "ORD-00001",
            LineItems =
            [
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "SKU-001",
                    Name = "Sample Product",
                    Quantity = 2,
                    UnitPrice = 49.99m
                },
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "SKU-002",
                    Name = "Another Product",
                    Quantity = 1,
                    UnitPrice = 29.99m
                }
            ],
            ShippingAddress = new FulfilmentAddress
            {
                Name = "John Doe",
                Company = "Acme Corp",
                AddressOne = "123 Main Street",
                AddressTwo = "Apt 4B",
                TownCity = "New York",
                CountyState = "NY",
                PostalCode = "10001",
                CountryCode = "US",
                Phone = "+1 (555) 123-4567"
            },
            CustomerEmail = "customer@example.com"
        };
    }

    private static List<AbandonedCheckoutLineItemSnapshot> CreateSampleAbandonedLineItems() =>
    [
        new AbandonedCheckoutLineItemSnapshot
        {
            Sku = "SKU-001",
            Name = "Sample Product - Black / Medium",
            ProductRootName = "Sample Product",
            SelectedOptions =
            [
                new SelectedOptionDto { OptionName = "Color", ValueName = "Black" },
                new SelectedOptionDto { OptionName = "Size", ValueName = "Medium" }
            ],
            Quantity = 1,
            UnitPrice = 59.99m,
            FormattedUnitPrice = "$59.99",
            LineTotal = 59.99m,
            FormattedLineTotal = "$59.99"
        },
        new AbandonedCheckoutLineItemSnapshot
        {
            Sku = "SKU-002",
            Name = "Another Product",
            ProductRootName = "Another Product",
            SelectedOptions = [],
            Quantity = 2,
            UnitPrice = 20.00m,
            FormattedUnitPrice = "$20.00",
            LineTotal = 40.00m,
            FormattedLineTotal = "$40.00"
        }
    ];

    private static T CreateAbandonedCheckoutNotification<T>() where T : CheckoutAbandonedNotificationBase, new()
    {
        var notification = new T
        {
            AbandonedCheckoutId = Guid.NewGuid(),
            BasketId = Guid.NewGuid(),
            CustomerEmail = "customer@example.com",
            CustomerName = "John Doe",
            BasketTotal = 104.99m,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            RecoveryLink = "https://example.com/checkout/recover/sample-recovery-token",
            UnsubscribeLink = "https://example.com/checkout/recovery/unsubscribe?token=sample-unsubscribe-token",
            AcceptsMarketing = true,
            FormattedTotal = "$104.99",
            ItemCount = 3,
            LineItems = CreateSampleAbandonedLineItems(),
            TotalRows = [new AbandonedCartTotalRow("Subtotal", "$99.99"), new AbandonedCartTotalRow("Shipping", "$5.00")]
        };
        // EmailSequenceNumber is set by the constructor of T
        return notification;
    }
}
