using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Registry of available webhook topics that map to internal notifications.
/// </summary>
public class WebhookTopicRegistry : IWebhookTopicRegistry
{
    private static readonly Dictionary<string, WebhookTopic> _topics = new()
    {
        // Orders
        [Constants.WebhookTopics.OrderCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.OrderCreated,
            DisplayName = "Order Created",
            Description = "Triggered when a new order is placed",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000001","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","storeId":null,"warehouseId":"0194f2b0-0000-7000-8000-000000000012","status":0,"statusName":"Pending","fulfillmentType":"Parcel","shippingProviderKey":"flat-rate","shippingServiceName":"Standard Shipping","shippingCost":5.99,"shippingCostInStoreCurrency":5.99,"currencyCode":"USD","lineItems":[{"id":"0194f2b0-0000-7000-8000-000000000015","productId":"0194f2b0-0000-7000-8000-000000000011","sku":"TSHIRT-BLK-M","name":"Classic T-Shirt - Black / M","quantity":2,"amount":29.99,"taxRate":20.0,"lineItemType":"Product"}],"dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.OrderUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.OrderUpdated,
            DisplayName = "Order Updated",
            Description = "Triggered when an order is modified",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000001","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","storeId":null,"warehouseId":"0194f2b0-0000-7000-8000-000000000012","status":1,"statusName":"ReadyToFulfill","fulfillmentType":"Parcel","shippingCost":5.99,"lineItems":[{"id":"0194f2b0-0000-7000-8000-000000000015","sku":"TSHIRT-BLK-M","name":"Classic T-Shirt - Black / M","quantity":2,"amount":29.99}],"dateUpdated":"2026-01-15T12:05:00Z"}"""
        },
        [Constants.WebhookTopics.OrderStatusChanged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.OrderStatusChanged,
            DisplayName = "Order Status Changed",
            Description = "Triggered when an order's status changes",
            Category = "Orders",
            SamplePayload = """{"order":{"id":"0194f2b0-0000-7000-8000-000000000001","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","warehouseId":"0194f2b0-0000-7000-8000-000000000012","status":1,"statusName":"ReadyToFulfill","fulfillmentType":"Parcel","shippingCost":5.99,"lineItemCount":2},"previousStatus":"Pending","newStatus":"ReadyToFulfill","reason":"Payment confirmed"}"""
        },
        [Constants.WebhookTopics.OrderCustomStatusChanged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.OrderCustomStatusChanged,
            DisplayName = "Order Custom Status Changed",
            Description = "Triggered when a custom sub-status is assigned to or changed on an order",
            Category = "Orders",
            SamplePayload = """{"order":{"id":"0194f2b0-0000-7000-8000-000000000001","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","status":2,"statusName":"Processing"},"previousCustomStatus":null,"newCustomStatus":{"id":"0194f2b0-0000-7000-8000-000000000099","alias":"awaiting-engraving","name":"Awaiting Engraving","colorHex":"#8b5cf6"},"reason":"Sent to engraving bench"}"""
        },
        [Constants.WebhookTopics.OrderCancelled] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.OrderCancelled,
            DisplayName = "Order Cancelled",
            Description = "Triggered when an order is cancelled",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","customerId":"0194f2b0-0000-7000-8000-000000000020","currencyCode":"USD","total":99.99,"totalInStoreCurrency":99.99,"reason":"Customer requested cancellation","dateCancelled":"2026-01-15T12:30:00Z"}"""
        },

        // Invoices
        [Constants.WebhookTopics.InvoiceCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InvoiceCreated,
            DisplayName = "Invoice Created",
            Description = "Triggered when an invoice is created",
            Category = "Invoices",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","storeId":null,"customerId":"0194f2b0-0000-7000-8000-000000000020","channel":"Online Store","source":"web","currencyCode":"USD","storeCurrencyCode":"USD","subTotal":83.33,"discount":0.00,"tax":16.66,"shippingTotal":0.00,"total":99.99,"totalInStoreCurrency":99.99,"pricingExchangeRate":1.0,"isGift":false,"billingAddress":{"name":"Jane Doe","email":"customer@example.com","townCity":"New York","countryCode":"US"},"shippingAddress":{"name":"Jane Doe","townCity":"New York","countryCode":"US"},"orders":[],"dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.InvoicePaid] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InvoicePaid,
            DisplayName = "Invoice Paid",
            Description = "Triggered when an invoice is fully paid",
            Category = "Invoices",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000003","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","customerId":"0194f2b0-0000-7000-8000-000000000020","amount":99.99,"currencyCode":"USD","amountInStoreCurrency":99.99,"paymentSuccess":true,"paymentProviderAlias":"stripe","transactionId":"pi_3Qx123","captureStatus":"Captured","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.InvoiceRefunded] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InvoiceRefunded,
            DisplayName = "Invoice Refunded",
            Description = "Triggered when a refund is processed",
            Category = "Invoices",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000004","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","parentPaymentId":"0194f2b0-0000-7000-8000-000000000003","refundAmount":25.00,"currencyCode":"USD","amountInStoreCurrency":-25.00,"paymentProviderAlias":"stripe","transactionId":"re_3Qx456","refundReason":"Damaged item","dateCreated":"2026-01-15T13:00:00Z"}"""
        },
        [Constants.WebhookTopics.InvoiceDeleted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InvoiceDeleted,
            DisplayName = "Invoice Deleted",
            Description = "Triggered when an invoice is deleted",
            Category = "Invoices",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","customerId":"0194f2b0-0000-7000-8000-000000000020","total":99.99,"currencyCode":"USD"}"""
        },

        // Products
        [Constants.WebhookTopics.ProductCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ProductCreated,
            DisplayName = "Product Created",
            Description = "Triggered when a new product is created",
            Category = "Products",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000010","name":"Classic T-Shirt","rootUrl":"classic-t-shirt","status":"Active","vendor":"Merchello Apparel","isDigitalProduct":false,"tags":["summer","bestseller"],"variants":[{"id":"0194f2b0-0000-7000-8000-000000000011","sku":"TSHIRT-BLK-M","name":"Classic T-Shirt - Black / M","price":29.99,"onSale":false,"availableForPurchase":true}]}"""
        },
        [Constants.WebhookTopics.ProductUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ProductUpdated,
            DisplayName = "Product Updated",
            Description = "Triggered when a product is modified",
            Category = "Products",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000010","name":"Classic T-Shirt","rootUrl":"classic-t-shirt","status":"Active","vendor":"Merchello Apparel","isDigitalProduct":false,"tags":["summer","bestseller"],"variants":[{"id":"0194f2b0-0000-7000-8000-000000000011","sku":"TSHIRT-BLK-M","name":"Classic T-Shirt - Black / M","price":24.99,"previousPrice":29.99,"onSale":true,"availableForPurchase":true}]}"""
        },
        [Constants.WebhookTopics.ProductDeleted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ProductDeleted,
            DisplayName = "Product Deleted",
            Description = "Triggered when a product is deleted",
            Category = "Products",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000010","name":"Classic T-Shirt","deletedAtUtc":"2026-01-15T12:00:00Z"}"""
        },

        // Inventory
        [Constants.WebhookTopics.InventoryAdjusted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InventoryAdjusted,
            DisplayName = "Inventory Adjusted",
            Description = "Triggered when stock levels are adjusted",
            Category = "Inventory",
            SamplePayload = """{"productId":"0194f2b0-0000-7000-8000-000000000011","warehouseId":"0194f2b0-0000-7000-8000-000000000012","previousStock":50,"newStock":75,"reason":"Cycle count"}"""
        },
        [Constants.WebhookTopics.InventoryLowStock] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InventoryLowStock,
            DisplayName = "Low Stock Alert",
            Description = "Triggered when stock falls below threshold",
            Category = "Inventory",
            SamplePayload = """{"productId":"0194f2b0-0000-7000-8000-000000000011","warehouseId":"0194f2b0-0000-7000-8000-000000000012","currentStock":3,"threshold":5}"""
        },
        [Constants.WebhookTopics.InventoryReserved] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InventoryReserved,
            DisplayName = "Stock Reserved",
            Description = "Triggered when stock is reserved for an order",
            Category = "Inventory",
            SamplePayload = """{"productId":"0194f2b0-0000-7000-8000-000000000011","warehouseId":"0194f2b0-0000-7000-8000-000000000012","quantity":2,"remainingAvailable":48}"""
        },
        [Constants.WebhookTopics.InventoryAllocated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.InventoryAllocated,
            DisplayName = "Stock Allocated",
            Description = "Triggered when stock is allocated for shipment",
            Category = "Inventory",
            SamplePayload = """{"productId":"0194f2b0-0000-7000-8000-000000000011","warehouseId":"0194f2b0-0000-7000-8000-000000000012","quantity":2,"remainingStock":48}"""
        },

        // Customers
        [Constants.WebhookTopics.CustomerCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CustomerCreated,
            DisplayName = "Customer Created",
            Description = "Triggered when a new customer is created",
            Category = "Customers",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000020","email":"customer@example.com","firstName":"Jane","lastName":"Doe","phone":"+1-555-0100","acceptsMarketing":true,"marketingOptInLevel":"SingleOptIn","taxExempt":false,"hasAccountTerms":false,"tags":["vip"],"preferredCulture":"en-US","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.CustomerUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CustomerUpdated,
            DisplayName = "Customer Updated",
            Description = "Triggered when a customer is modified",
            Category = "Customers",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000020","email":"customer@example.com","firstName":"Jane","lastName":"Doe","phone":"+1-555-0100","acceptsMarketing":true,"marketingOptInLevel":"ConfirmedOptIn","taxExempt":false,"hasAccountTerms":true,"paymentTermsDays":30,"tags":["vip"],"preferredCulture":"en-US","dateUpdated":"2026-01-15T12:10:00Z"}"""
        },
        [Constants.WebhookTopics.CustomerDeleted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CustomerDeleted,
            DisplayName = "Customer Deleted",
            Description = "Triggered when a customer is deleted",
            Category = "Customers",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000020","email":"customer@example.com"}"""
        },
        [Constants.WebhookTopics.CustomerMerged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CustomerMerged,
            DisplayName = "Customer Merged",
            Description = "Triggered when a duplicate customer account is merged into a canonical customer",
            Category = "Customers",
            SamplePayload = """{"sourceCustomerId":"0194f2b0-0000-7000-8000-000000000021","targetCustomerId":"0194f2b0-0000-7000-8000-000000000020","invoicesTransferred":3,"mergedAtUtc":"2026-01-15T12:15:00Z"}"""
        },
        [Constants.WebhookTopics.CustomerErased] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CustomerErased,
            DisplayName = "Customer Erased (GDPR)",
            Description = "Triggered when customer PII is erased and anonymized under GDPR (payload contains zero PII)",
            Category = "Customers",
            SamplePayload = """{"customerId":"0194f2b0-0000-7000-8000-000000000020","anonymizedAtUtc":"2026-01-15T12:20:00Z","linkedMemberDeleted":false,"invoicesPreservedAndScrubbed":2}"""
        },

        // Shipments
        [Constants.WebhookTopics.ShipmentCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ShipmentCreated,
            DisplayName = "Shipment Created",
            Description = "Triggered when a shipment is created",
            Category = "Shipments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000030","orderId":"0194f2b0-0000-7000-8000-000000000001","status":"Preparing","carrier":"UPS","trackingNumber":"1Z999AA10123456784","trackingUrl":"https://www.ups.com/track?tracknum=1Z999AA10123456784","shippedDate":null,"actualDeliveryDate":null,"dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.ShipmentUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ShipmentUpdated,
            DisplayName = "Shipment Updated",
            Description = "Triggered when a shipment is modified",
            Category = "Shipments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000030","orderId":"0194f2b0-0000-7000-8000-000000000001","status":"Shipped","carrier":"UPS","trackingNumber":"1Z999AA10123456784","trackingUrl":"https://www.ups.com/track?tracknum=1Z999AA10123456784","shippedDate":"2026-01-15T14:00:00Z","actualDeliveryDate":null,"dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.ShipmentStatusChanged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ShipmentStatusChanged,
            DisplayName = "Shipment Status Changed",
            Description = "Triggered when a shipment transitions status (e.g. Preparing, Shipped, Delivered, Cancelled)",
            Category = "Shipments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000030","orderId":"0194f2b0-0000-7000-8000-000000000001","previousStatus":"Preparing","newStatus":"Shipped","status":"Shipped","carrier":"UPS","trackingNumber":"1Z999AA10123456784","trackingUrl":"https://www.ups.com/track?tracknum=1Z999AA10123456784","shippedDate":"2026-01-15T14:00:00Z","actualDeliveryDate":null}"""
        },

        // Discounts
        [Constants.WebhookTopics.DiscountCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DiscountCreated,
            DisplayName = "Discount Created",
            Description = "Triggered when a discount is created",
            Category = "Discounts",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000040","name":"Summer Sale","code":"SUMMER20","category":0,"status":1}"""
        },
        [Constants.WebhookTopics.DiscountUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DiscountUpdated,
            DisplayName = "Discount Updated",
            Description = "Triggered when a discount is modified",
            Category = "Discounts",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000040","name":"Summer Sale","code":"SUMMER20","category":0,"status":1}"""
        },
        [Constants.WebhookTopics.DiscountDeleted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DiscountDeleted,
            DisplayName = "Discount Deleted",
            Description = "Triggered when a discount is deleted",
            Category = "Discounts",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000040","name":"Summer Sale","code":"SUMMER20"}"""
        },

        // Checkout
        [Constants.WebhookTopics.CheckoutAbandoned] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutAbandoned,
            DisplayName = "Checkout Abandoned",
            Description = "Triggered when a checkout session is abandoned",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","basketId":"0194f2b0-0000-7000-8000-000000000051","customerEmail":"customer@example.com","customerName":"Jane Doe","basketTotal":89.50,"currencyCode":"USD"}"""
        },
        [Constants.WebhookTopics.CheckoutAbandonedFirst] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutAbandonedFirst,
            DisplayName = "Cart Recovery - First Email",
            Description = "Triggered when the first recovery email is due for an abandoned cart",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","basketId":"0194f2b0-0000-7000-8000-000000000051","customerEmail":"customer@example.com","customerName":"Jane Doe","basketTotal":89.50,"currencyCode":"USD","recoveryLink":"https://store.example.com/checkout/recover?token=...","emailSequenceNumber":1,"itemCount":2}"""
        },
        [Constants.WebhookTopics.CheckoutAbandonedReminder] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutAbandonedReminder,
            DisplayName = "Cart Recovery - Reminder",
            Description = "Triggered when the reminder email is due for an abandoned cart",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","basketId":"0194f2b0-0000-7000-8000-000000000051","customerEmail":"customer@example.com","customerName":"Jane Doe","basketTotal":89.50,"currencyCode":"USD","recoveryLink":"https://store.example.com/checkout/recover?token=...","emailSequenceNumber":2,"itemCount":2}"""
        },
        [Constants.WebhookTopics.CheckoutAbandonedFinal] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutAbandonedFinal,
            DisplayName = "Cart Recovery - Final Notice",
            Description = "Triggered when the final recovery email is due for an abandoned cart",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","basketId":"0194f2b0-0000-7000-8000-000000000051","customerEmail":"customer@example.com","customerName":"Jane Doe","basketTotal":89.50,"currencyCode":"USD","recoveryLink":"https://store.example.com/checkout/recover?token=...","emailSequenceNumber":3,"itemCount":2}"""
        },
        [Constants.WebhookTopics.CheckoutRecovered] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutRecovered,
            DisplayName = "Checkout Recovered",
            Description = "Triggered when an abandoned checkout is recovered",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","basketId":"0194f2b0-0000-7000-8000-000000000051","customerEmail":"customer@example.com","basketTotal":89.50,"currencyCode":"USD","originalAbandonmentDate":"2026-01-15T10:00:00Z"}"""
        },
        [Constants.WebhookTopics.CheckoutConverted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.CheckoutConverted,
            DisplayName = "Recovery Converted",
            Description = "Triggered when a recovered checkout is converted to an order",
            Category = "Checkout",
            SamplePayload = """{"abandonedCheckoutId":"0194f2b0-0000-7000-8000-000000000050","invoiceId":"0194f2b0-0000-7000-8000-000000000002","customerEmail":"customer@example.com","orderTotal":89.50,"currencyCode":"USD","originalAbandonmentDate":"2026-01-15T10:00:00Z","recoveredDate":"2026-01-15T12:00:00Z"}"""
        },

        // Baskets
        [Constants.WebhookTopics.BasketCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.BasketCreated,
            DisplayName = "Basket Created",
            Description = "Triggered when a new basket is created",
            Category = "Baskets",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000051","customerId":null,"currency":"USD","displayCurrencyCode":"USD","storeCurrencyCode":"USD","subTotal":0.00,"total":0.00,"dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.BasketUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.BasketUpdated,
            DisplayName = "Basket Updated",
            Description = "Triggered when a basket is modified",
            Category = "Baskets",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000051","event":"item.added","item":{"id":"0194f2b0-0000-7000-8000-000000000052","productId":"0194f2b0-0000-7000-8000-000000000011","sku":"TSHIRT-BLK-M","name":"Classic T-Shirt - Black / M","quantity":1},"displayCurrencyCode":"USD","storeCurrencyCode":"USD","subTotal":29.99,"total":29.99,"dateUpdated":"2026-01-15T12:01:00Z"}"""
        },

        // Digital Products
        [Constants.WebhookTopics.DigitalDelivered] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DigitalDelivered,
            DisplayName = "Digital Product Delivered",
            Description = "Triggered when download links are ready for digital products",
            Category = "Digital Products",
            SamplePayload = """{"invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","customerEmail":"customer@example.com","downloadLinkCount":1,"downloadLinks":[{"id":"0194f2b0-0000-7000-8000-000000000060","fileName":"ebook.pdf","downloadUrl":"https://store.example.com/api/merchello/downloads/...","expiresUtc":"2026-02-14T12:00:00Z","maxDownloads":5}]}"""
        },

        // Fulfilment
        [Constants.WebhookTopics.FulfilmentSubmitted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.FulfilmentSubmitted,
            DisplayName = "Fulfilment Submitted",
            Description = "Triggered when an order is submitted to a fulfilment provider (3PL)",
            Category = "Fulfilment",
            SamplePayload = """{"orderId":"0194f2b0-0000-7000-8000-000000000001","providerKey":"shipbob","providerReference":"SB-12345","submittedAt":"2026-01-15T10:30:00Z"}"""
        },
        [Constants.WebhookTopics.FulfilmentFailed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.FulfilmentFailed,
            DisplayName = "Fulfilment Failed",
            Description = "Triggered when fulfilment submission fails after max retries",
            Category = "Fulfilment",
            SamplePayload = """{"orderId":"0194f2b0-0000-7000-8000-000000000001","providerKey":"shipbob","errorMessage":"Connection timeout","retryCount":5}"""
        },
        [Constants.WebhookTopics.FulfilmentInventoryUpdated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.FulfilmentInventoryUpdated,
            DisplayName = "Fulfilment Inventory Updated",
            Description = "Triggered when inventory is synced from a fulfilment provider",
            Category = "Fulfilment",
            SamplePayload = """{"providerKey":"shipbob","itemsProcessed":100,"itemsSucceeded":98,"itemsFailed":2,"completedAt":"2026-01-15T10:35:00Z"}"""
        },
        [Constants.WebhookTopics.FulfilmentProductSynced] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.FulfilmentProductSynced,
            DisplayName = "Fulfilment Products Synced",
            Description = "Triggered when products are synced to a fulfilment provider",
            Category = "Fulfilment",
            SamplePayload = """{"providerKey":"shipbob","itemsProcessed":50,"itemsSucceeded":48,"itemsFailed":2,"completedAt":"2026-01-15T10:40:00Z"}"""
        },

        // Gift Cards
        [Constants.WebhookTopics.GiftCardCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.GiftCardCreated,
            DisplayName = "Gift Card Created",
            Description = "Triggered when a new gift card is issued",
            Category = "Gift Cards",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000070","maskedCode":"****-EFGH","initialBalance":50.00,"currentBalance":50.00,"currencyCode":"USD","status":"Active","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.GiftCardActivated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.GiftCardActivated,
            DisplayName = "Gift Card Activated",
            Description = "Triggered when a gift card is activated and ready for redemption",
            Category = "Gift Cards",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000070","maskedCode":"****-EFGH","currentBalance":50.00,"currencyCode":"USD","status":"Active"}"""
        },
        [Constants.WebhookTopics.GiftCardRedeemed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.GiftCardRedeemed,
            DisplayName = "Gift Card Redeemed",
            Description = "Triggered when funds are redeemed from a gift card",
            Category = "Gift Cards",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000070","maskedCode":"****-EFGH","amount":-20.00,"balanceAfter":30.00,"currencyCode":"USD","invoiceId":"0194f2b0-0000-7000-8000-000000000002","dateCreated":"2026-01-15T12:05:00Z"}"""
        },
        [Constants.WebhookTopics.GiftCardReloaded] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.GiftCardReloaded,
            DisplayName = "Gift Card Reloaded",
            Description = "Triggered when funds are added to an existing gift card",
            Category = "Gift Cards",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000070","maskedCode":"****-EFGH","amount":25.00,"balanceAfter":55.00,"currencyCode":"USD","dateCreated":"2026-01-15T12:10:00Z"}"""
        },
        [Constants.WebhookTopics.GiftCardExpired] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.GiftCardExpired,
            DisplayName = "Gift Card Expired",
            Description = "Triggered when a gift card reaches its expiry date",
            Category = "Gift Cards",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000070","maskedCode":"****-EFGH","expiredBalance":15.00,"currencyCode":"USD"}"""
        },

        // Draft Orders
        [Constants.WebhookTopics.DraftOrderCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DraftOrderCreated,
            DisplayName = "Draft Order Created",
            Description = "Triggered when a merchant creates a draft order or B2B quote",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000080","draftNumber":"DRF-0001","status":"Draft","total":142.00,"currencyCode":"USD","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.DraftOrderLinkSent] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DraftOrderLinkSent,
            DisplayName = "Draft Order Payment Link Sent",
            Description = "Triggered when a hosted payment link is generated for a draft order",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000080","draftNumber":"DRF-0001","paymentLinkUrl":"https://store.example.com/checkout/draft/abc123","expiresAtUtc":"2026-01-22T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.DraftOrderConverted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DraftOrderConverted,
            DisplayName = "Draft Order Converted",
            Description = "Triggered when a draft order is converted into a live invoice and order",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000080","draftNumber":"DRF-0001","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001"}"""
        },
        [Constants.WebhookTopics.DraftOrderExpired] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.DraftOrderExpired,
            DisplayName = "Draft Order Expired",
            Description = "Triggered when a draft order payment link expires and reserved stock is released",
            Category = "Orders",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000080","draftNumber":"DRF-0001","status":"Expired"}"""
        },

        // Subscriptions (P5.1)
        [Constants.WebhookTopics.SubscriptionCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionCreated,
            DisplayName = "Subscription Created",
            Description = "Triggered when a recurring subscription is created",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Active","amount":29.99,"currencyCode":"USD","customerId":"0194f2b0-0000-7000-8000-000000000020","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.SubscriptionRenewed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionRenewed,
            DisplayName = "Subscription Renewed",
            Description = "Triggered when a recurring subscription billing cycle renews and generates an invoice",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","invoiceId":"0194f2b0-0000-7000-8000-000000000002","amount":29.99,"currencyCode":"USD","currentPeriodEnd":"2026-02-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.SubscriptionPaymentFailed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionPaymentFailed,
            DisplayName = "Subscription Payment Failed",
            Description = "Triggered when a subscription renewal charge fails",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"PastDue","reason":"Card declined"}"""
        },
        [Constants.WebhookTopics.SubscriptionTrialEnding] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionTrialEnding,
            DisplayName = "Subscription Trial Ending",
            Description = "Triggered shortly before a subscription free trial ends",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Trialing","trialEndsAt":"2026-01-18T12:00:00Z","customerId":"0194f2b0-0000-7000-8000-000000000020"}"""
        },
        [Constants.WebhookTopics.SubscriptionCancelled] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionCancelled,
            DisplayName = "Subscription Cancelled",
            Description = "Triggered when a subscription is cancelled",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Cancelled","reason":"Customer requested","cancelAtPeriodEnd":true}"""
        },
        [Constants.WebhookTopics.SubscriptionPaused] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionPaused,
            DisplayName = "Subscription Paused",
            Description = "Triggered when a subscription is paused",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Paused"}"""
        },
        [Constants.WebhookTopics.SubscriptionResumed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionResumed,
            DisplayName = "Subscription Resumed",
            Description = "Triggered when a paused subscription resumes active billing",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Active"}"""
        },
        [Constants.WebhookTopics.SubscriptionEnded] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.SubscriptionEnded,
            DisplayName = "Subscription Ended",
            Description = "Triggered when a subscription reaches the end of its lifecycle",
            Category = "Subscriptions",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000090","planName":"Monthly Coffee Box","providerSubscriptionId":"sub_1234567890","status":"Ended"}"""
        },

        // Returns (RMA)
        [Constants.WebhookTopics.ReturnRequested] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnRequested,
            DisplayName = "Return Requested",
            Description = "Triggered when a customer or staff member creates a return (RMA) request",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","customerId":"0194f2b0-0000-7000-8000-000000000020","status":"Requested","returnType":"Refund","refundAmount":49.99,"currencyCode":"USD","itemCount":1,"dateRequested":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReturnApproved] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnApproved,
            DisplayName = "Return Approved",
            Description = "Triggered when a return request is approved",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","status":"Approved","returnType":"Refund","approvedBy":"Support Team","carrier":"UPS","trackingNumber":"1Z999AA10123456784","dateApproved":"2026-01-15T13:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReturnRejected] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnRejected,
            DisplayName = "Return Rejected",
            Description = "Triggered when a return request is rejected",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","status":"Rejected","rejectionReason":"Outside return window","dateRejected":"2026-01-15T13:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReturnReceived] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnReceived,
            DisplayName = "Return Received",
            Description = "Triggered when returned items are received and graded at the warehouse",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","status":"Received","receivedQuantity":1,"refundAmount":49.99,"currencyCode":"USD","dateReceived":"2026-01-18T10:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReturnRefunded] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnRefunded,
            DisplayName = "Return Settled / Refunded",
            Description = "Triggered when a return refund, store credit, or exchange is settled",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","status":"Completed","returnType":"Refund","refundAmount":49.99,"restockingFee":0.00,"currencyCode":"USD","refundAmountInStoreCurrency":49.99,"refundPaymentId":"0194f2b0-0000-7000-8000-000000000004","giftCardId":null,"exchangeInvoiceId":null,"dateCompleted":"2026-01-18T11:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReturnStatusChanged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReturnStatusChanged,
            DisplayName = "Return Status Changed",
            Description = "Triggered when a return transitions status",
            Category = "Returns",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000100","rmaNumber":"RMA-20260115-ABC123","invoiceId":"0194f2b0-0000-7000-8000-000000000002","previousStatus":"Approved","newStatus":"InTransit","reason":null}"""
        },

        // Payments
        [Constants.WebhookTopics.PaymentAuthorized] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.PaymentAuthorized,
            DisplayName = "Payment Authorized",
            Description = "Triggered when a payment is authorized for later capture",
            Category = "Payments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000003","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","amount":99.99,"authorizedAmount":99.99,"currencyCode":"USD","amountInStoreCurrency":99.99,"paymentProviderAlias":"stripe","paymentMethod":"cards","transactionId":"pi_3Qx123","captureStatus":"Authorized","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.PaymentCaptured] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.PaymentCaptured,
            DisplayName = "Payment Captured",
            Description = "Triggered when a payment is captured (immediate capture or manual capture of an authorization)",
            Category = "Payments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000003","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","amount":99.99,"capturedAmount":99.99,"authorizedAmount":99.99,"currencyCode":"USD","amountInStoreCurrency":99.99,"paymentProviderAlias":"stripe","paymentMethod":"cards","transactionId":"pi_3Qx123","captureStatus":"Captured","dateCapturedUtc":"2026-01-15T12:05:00Z","dateCreated":"2026-01-15T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.PaymentFailed] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.PaymentFailed,
            DisplayName = "Payment Failed",
            Description = "Triggered when a payment fails, declines, or is cancelled by the provider",
            Category = "Payments",
            SamplePayload = """{"invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","providerAlias":"stripe","transactionId":"pi_3Qx999","isCancelled":false,"reason":"Card declined","amount":99.99,"currencyCode":"USD","failedAtUtc":"2026-01-15T12:02:00Z"}"""
        },
        [Constants.WebhookTopics.PaymentDisputeOpened] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.PaymentDisputeOpened,
            DisplayName = "Payment Dispute Opened",
            Description = "Triggered when a chargeback or payment dispute is opened",
            Category = "Payments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000003","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","disputeId":"dp_123456","reason":"fraudulent","amount":99.99,"currencyCode":"USD","paymentProviderAlias":"stripe","transactionId":"pi_3Qx123","disputeStatus":"open","dateDisputedUtc":"2026-01-20T09:00:00Z"}"""
        },
        [Constants.WebhookTopics.PaymentDisputeResolved] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.PaymentDisputeResolved,
            DisplayName = "Payment Dispute Resolved",
            Description = "Triggered when a chargeback or payment dispute is resolved (won or lost)",
            Category = "Payments",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000003","invoiceId":"0194f2b0-0000-7000-8000-000000000002","invoiceNumber":"INV-0001","disputeId":"dp_123456","outcome":"won","amount":99.99,"currencyCode":"USD","paymentProviderAlias":"stripe","transactionId":"pi_3Qx123","disputeStatus":"won","dateDisputedUtc":"2026-01-25T15:00:00Z"}"""
        },

        // Reviews
        [Constants.WebhookTopics.ReviewCreated] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReviewCreated,
            DisplayName = "Review Created",
            Description = "Triggered when a shopper submits a new product review",
            Category = "Reviews",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000200","productRootId":"0194f2b0-0000-7000-8000-000000000010","customerId":"0194f2b0-0000-7000-8000-000000000020","invoiceId":"0194f2b0-0000-7000-8000-000000000002","authorName":"Jane D.","rating":5,"title":"Great quality","body":"Fits perfectly and arrived fast.","status":"Pending","isVerifiedPurchase":true,"dateCreatedUtc":"2026-01-18T10:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReviewApproved] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReviewApproved,
            DisplayName = "Review Approved",
            Description = "Triggered when a product review is approved and published",
            Category = "Reviews",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000200","productRootId":"0194f2b0-0000-7000-8000-000000000010","authorName":"Jane D.","rating":5,"title":"Great quality","status":"Approved","isVerifiedPurchase":true,"dateReviewedUtc":"2026-01-18T11:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReviewStatusChanged] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReviewStatusChanged,
            DisplayName = "Review Status Changed",
            Description = "Triggered when a product review moderation status changes",
            Category = "Reviews",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000200","productRootId":"0194f2b0-0000-7000-8000-000000000010","previousStatus":"Pending","newStatus":"Approved","rating":5,"dateUpdatedUtc":"2026-01-18T11:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReviewReplied] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReviewReplied,
            DisplayName = "Review Replied",
            Description = "Triggered when a merchant posts or updates a public reply on a review",
            Category = "Reviews",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000200","productRootId":"0194f2b0-0000-7000-8000-000000000010","rating":5,"merchantReply":"Thank you for your feedback!","merchantReplyAuthorName":"Store Team","dateRepliedUtc":"2026-01-18T12:00:00Z"}"""
        },
        [Constants.WebhookTopics.ReviewDeleted] = new WebhookTopic
        {
            Key = Constants.WebhookTopics.ReviewDeleted,
            DisplayName = "Review Deleted",
            Description = "Triggered when a product review is deleted",
            Category = "Reviews",
            SamplePayload = """{"id":"0194f2b0-0000-7000-8000-000000000200","productRootId":"0194f2b0-0000-7000-8000-000000000010","previousStatus":"Approved","deletedAtUtc":"2026-01-19T09:00:00Z"}"""
        }
    };

    public IEnumerable<WebhookTopic> GetAllTopics() => _topics.Values;

    public WebhookTopic? GetTopic(string key) =>
        _topics.TryGetValue(key, out var topic) ? topic : null;

    public bool TopicExists(string key) => _topics.ContainsKey(key);
}
