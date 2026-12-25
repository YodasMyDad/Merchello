namespace Merchello.Automate.Configuration;

/// <summary>
/// Canonical constants for Merchello's Umbraco Automate triggers, actions, outcomes, and field editors.
/// </summary>
public static class MerchelloAutomateConstants
{
    public const string Group = "Merchello";

    public const string AliasPrefix = "merchello.";

    public static class Outcomes
    {
        public const string Found = "found";
        public const string NotFound = "notFound";
        public const string InSegment = "inSegment";
        public const string NotInSegment = "notInSegment";
        public const string InStock = "inStock";
        public const string LowStock = "lowStock";
        public const string OutOfStock = "outOfStock";
        public const string Submitted = "submitted";
        public const string Rebuilt = "rebuilt";
        public const string Failed = "failed";
    }

    public static class EditorUiAliases
    {
        public const string Dropdown = "Umb.PropertyEditorUi.Dropdown.Single";
        public const string TextArea = "Umb.PropertyEditorUi.TextArea";
        public const string MemberPicker = "Umb.PropertyEditorUi.MemberPicker";
        public const string DatePicker = "Umb.PropertyEditorUi.DatePicker";

        /// <summary>
        /// A number field. For a text setting that supports bindings, Umbraco Automate adds a switch for a binding. Unlike
        /// the text box, it saves no value when it is cleared.
        /// </summary>
        public const string Decimal = "Umb.PropertyEditorUi.Decimal";

        public const string WarehousePicker = "Merchello.PropertyEditorUi.WarehousePicker";
        public const string CustomerSegmentPicker = "Merchello.PropertyEditorUi.CustomerSegmentPicker";
        public const string ProductFeedPicker = "Merchello.PropertyEditorUi.ProductFeedPicker";
        public const string ServerSideActionPicker = "Merchello.PropertyEditorUi.ServerSideActionPicker";
        public const string StorePicker = "Merchello.PropertyEditorUi.StorePicker";
        public const string ProductPicker = "Merchello.PropertyEditorUi.ProductPicker";
        public const string ProductRootPicker = "Merchello.PropertyEditorUi.ProductRootPicker";
        public const string CustomerPicker = "Merchello.PropertyEditorUi.CustomerPicker";
        public const string SupplierPicker = "Merchello.PropertyEditorUi.SupplierPicker";
        public const string DiscountPicker = "Merchello.PropertyEditorUi.DiscountPicker";
        public const string InvoicePicker = "Merchello.PropertyEditorUi.InvoicePicker";
        public const string OrderPicker = "Merchello.PropertyEditorUi.OrderPicker";
        public const string DraftOrderPicker = "Merchello.PropertyEditorUi.DraftOrderPicker";
        public const string SubscriptionPicker = "Merchello.PropertyEditorUi.SubscriptionPicker";
        public const string PaymentPicker = "Merchello.PropertyEditorUi.PaymentPicker";
        public const string ShipmentPicker = "Merchello.PropertyEditorUi.ShipmentPicker";
        public const string OrderCustomStatusPicker = "Merchello.PropertyEditorUi.OrderCustomStatusPicker";
        public const string PaymentProviderPicker = "Merchello.PropertyEditorUi.PaymentProviderPicker";
        public const string FulfilmentProviderPicker = "Merchello.PropertyEditorUi.FulfilmentProviderPicker";
        public const string ExchangeRateProviderPicker = "Merchello.PropertyEditorUi.ExchangeRateProviderPicker";
        public const string CurrencyPicker = "Merchello.PropertyEditorUi.CurrencyPicker";
        public const string CustomerTagPicker = "Merchello.PropertyEditorUi.CustomerTagPicker";
    }

    public static class EditorConfigs
    {
        public const string AutomationOriginatedEvent =
            """[{ "alias": "items", "value": [{ "name": "Always run", "value": "Run" }, { "name": "Skip if this would loop", "value": "SkipOnCycle" }, { "name": "Skip entirely", "value": "SkipAlways" }] }]""";

        public const string OrderStatusesOptional =
            """[{ "alias": "placeholder", "value": "Any status" }, { "alias": "items", "value": [{ "name": "Pending", "value": "Pending" }, { "name": "Awaiting Stock", "value": "AwaitingStock" }, { "name": "Ready To Fulfill", "value": "ReadyToFulfill" }, { "name": "Processing", "value": "Processing" }, { "name": "Partially Shipped", "value": "PartiallyShipped" }, { "name": "Shipped", "value": "Shipped" }, { "name": "Completed", "value": "Completed" }, { "name": "Cancelled", "value": "Cancelled" }, { "name": "On Hold", "value": "OnHold" }, { "name": "Fulfilment Failed", "value": "FulfilmentFailed" }] }]""";

        public const string OrderStatusesRequired =
            """[{ "alias": "items", "value": [{ "name": "Pending", "value": "Pending" }, { "name": "Awaiting Stock", "value": "AwaitingStock" }, { "name": "Ready To Fulfill", "value": "ReadyToFulfill" }, { "name": "Processing", "value": "Processing" }, { "name": "Partially Shipped", "value": "PartiallyShipped" }, { "name": "Shipped", "value": "Shipped" }, { "name": "Completed", "value": "Completed" }, { "name": "Cancelled", "value": "Cancelled" }, { "name": "On Hold", "value": "OnHold" }, { "name": "Fulfilment Failed", "value": "FulfilmentFailed" }] }]""";

        public const string ShipmentStatusesOptional =
            """[{ "alias": "placeholder", "value": "Any status" }, { "alias": "items", "value": [{ "name": "Preparing", "value": "Preparing" }, { "name": "Ready for Pickup", "value": "ReadyForPickup" }, { "name": "Shipped", "value": "Shipped" }, { "name": "Delivered", "value": "Delivered" }, { "name": "Picked Up", "value": "PickedUp" }, { "name": "Cancelled", "value": "Cancelled" }] }]""";

        public const string ShipmentStatusesRequired =
            """[{ "alias": "items", "value": [{ "name": "Preparing", "value": "Preparing" }, { "name": "Ready for Pickup", "value": "ReadyForPickup" }, { "name": "Shipped", "value": "Shipped" }, { "name": "Delivered", "value": "Delivered" }, { "name": "Picked Up", "value": "PickedUp" }, { "name": "Cancelled", "value": "Cancelled" }] }]""";

        public const string InvoiceSourcesOptional =
            """[{ "alias": "placeholder", "value": "Any source" }, { "alias": "items", "value": [{ "name": "Web Checkout (web)", "value": "web" }, { "name": "Universal Commerce Protocol (ucp)", "value": "ucp" }, { "name": "API (api)", "value": "api" }, { "name": "Point of Sale (pos)", "value": "pos" }, { "name": "Draft / Manual (draft)", "value": "draft" }, { "name": "Mobile (mobile)", "value": "mobile" }, { "name": "Import (import)", "value": "import" }, { "name": "Other (other)", "value": "other" }] }]""";

        public const string AbandonedCheckoutStages =
            """[{ "alias": "placeholder", "value": "Any stage" }, { "alias": "items", "value": [{ "name": "Detected", "value": "Detected" }, { "name": "First Email", "value": "First" }, { "name": "Reminder Email", "value": "Reminder" }, { "name": "Final Email", "value": "Final" }] }]""";

        public const string TriStateBoolean =
            """[{ "alias": "placeholder", "value": "No change" }, { "alias": "items", "value": [{ "name": "Yes (true)", "value": "true" }, { "name": "No (false)", "value": "false" }] }]""";

        public const string TriStateFilter =
            """[{ "alias": "placeholder", "value": "Any" }, { "alias": "items", "value": [{ "name": "Yes (true)", "value": "true" }, { "name": "No (false)", "value": "false" }] }]""";

        public const string StockDirectionFilter =
            """[{ "alias": "placeholder", "value": "Any change" }, { "alias": "items", "value": [{ "name": "Increased", "value": "Increased" }, { "name": "Decreased", "value": "Decreased" }, { "name": "Out of Stock (0 or less)", "value": "OutOfStock" }] }]""";

        public const string DiscountStatusesOptional =
            """[{ "alias": "placeholder", "value": "Any status" }, { "alias": "items", "value": [{ "name": "Draft", "value": "Draft" }, { "name": "Active", "value": "Active" }, { "name": "Scheduled", "value": "Scheduled" }, { "name": "Expired", "value": "Expired" }, { "name": "Disabled", "value": "Disabled" }] }]""";

        public const string ReturnTypesOptional =
            """[{ "alias": "placeholder", "value": "Any return type" }, { "alias": "items", "value": [{ "name": "Refund", "value": "Refund" }, { "name": "Exchange", "value": "Exchange" }, { "name": "Store Credit", "value": "StoreCredit" }] }]""";

        public const string StorePickerTriggerOptional =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any store" }]""";

        public const string StorePickerActionOptional =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Default store" }]""";

        public const string WarehousePickerOptional =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any warehouse" }]""";

        public const string WarehousePickerActionOptional =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "No warehouse" }]""";

        public const string WarehousePickerRequired =
            """[{ "alias": "allowEmpty", "value": false }]""";

        public const string ManualSegmentPicker =
            """[{ "alias": "manualOnly", "value": true }]""";

        public const string ProductPickerSingle =
            """[{ "alias": "maxItems", "value": 1 }]""";

        public const string OrderCustomStatusFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any custom status" }]""";

        public const string OrderCustomStatusClearable =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Clear custom status" }]""";

        public const string PaymentProviderFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any payment provider" }]""";

        public const string PaymentLinkProviderPicker =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Default payment link provider" }, { "alias": "paymentLinksOnly", "value": true }]""";

        public const string FulfilmentProviderFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any fulfilment provider" }]""";

        public const string ExchangeRateProviderFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any exchange rate provider" }]""";

        public const string CurrencyFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Any currency" }]""";

        public const string CurrencyDefaultStore =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "emptyLabel", "value": "Store default currency" }]""";

        public const string CustomerTagFilter =
            """[{ "alias": "allowEmpty", "value": true }, { "alias": "allowCustom", "value": true }, { "alias": "emptyLabel", "value": "Any tag" }]""";

        public const string CustomerTagRequired =
            """[{ "alias": "allowEmpty", "value": false }, { "alias": "allowCustom", "value": true }]""";

        public const string DatePickerDateOnly =
            """[{ "alias": "format", "value": "YYYY-MM-DD" }]""";

        public const string DatePickerDateTime =
            """[{ "alias": "format", "value": "YYYY-MM-DD HH:mm" }]""";
    }

    public static class TriggerAliases
    {
        public const string OrderCreated = "merchello.orderCreated";
        public const string OrderStatusChanged = "merchello.orderStatusChanged";
        public const string OrderCustomStatusChanged = "merchello.orderCustomStatusChanged";
        public const string InvoiceCreated = "merchello.invoiceCreated";
        public const string InvoicePaid = "merchello.invoicePaid";
        public const string InvoiceCancelled = "merchello.invoiceCancelled";
        public const string InvoiceOverdue = "merchello.invoiceOverdue";
        public const string InvoiceDueSoon = "merchello.invoiceDueSoon";
        public const string PaymentRefunded = "merchello.paymentRefunded";
        public const string PaymentFailed = "merchello.paymentFailed";
        public const string PaymentDisputeOpened = "merchello.paymentDisputeOpened";
        public const string PaymentDisputeResolved = "merchello.paymentDisputeResolved";
        public const string ShipmentStatusChanged = "merchello.shipmentStatusChanged";
        public const string FulfilmentSubmitted = "merchello.fulfilmentSubmitted";
        public const string FulfilmentSubmissionFailed = "merchello.fulfilmentSubmissionFailed";
        public const string LowStock = "merchello.lowStock";
        public const string StockAdjusted = "merchello.stockAdjusted";
        public const string ProductCreated = "merchello.productCreated";
        public const string ProductSaved = "merchello.productSaved";
        public const string CustomerCreated = "merchello.customerCreated";
        public const string CustomerUpdated = "merchello.customerUpdated";
        public const string CustomerErased = "merchello.customerErased";
        public const string CheckoutAbandoned = "merchello.checkoutAbandoned";
        public const string CheckoutRecovered = "merchello.checkoutRecovered";
        public const string CheckoutRecoveryConverted = "merchello.checkoutRecoveryConverted";
        public const string DiscountCodeApplied = "merchello.discountCodeApplied";
        public const string DiscountStatusChanged = "merchello.discountStatusChanged";
        public const string DigitalProductDelivered = "merchello.digitalProductDelivered";
        public const string ExchangeRateFetchFailed = "merchello.exchangeRateFetchFailed";
        public const string GiftCardCreated = "merchello.giftCardCreated";
        public const string GiftCardRedeemed = "merchello.giftCardRedeemed";
        public const string DraftOrderCreated = "merchello.draftOrderCreated";
        public const string DraftOrderConverted = "merchello.draftOrderConverted";
        public const string SubscriptionCreated = "merchello.subscriptionCreated";
        public const string SubscriptionRenewed = "merchello.subscriptionRenewed";
        public const string SubscriptionPaymentFailed = "merchello.subscriptionPaymentFailed";
        public const string SubscriptionTrialEnding = "merchello.subscriptionTrialEnding";
        public const string SubscriptionPaused = "merchello.subscriptionPaused";
        public const string SubscriptionResumed = "merchello.subscriptionResumed";
        public const string SubscriptionCancelled = "merchello.subscriptionCancelled";
        public const string SubscriptionEnded = "merchello.subscriptionEnded";
        public const string ReturnRequested = "merchello.returnRequested";
        public const string ReturnApproved = "merchello.returnApproved";
        public const string ReturnReceived = "merchello.returnReceived";
        public const string ReturnRefunded = "merchello.returnRefunded";
    }

    public static class ActionAliases
    {
        public const string GetInvoice = "merchello.getInvoice";
        public const string GetOrder = "merchello.getOrder";
        public const string SearchInvoices = "merchello.searchInvoices";
        public const string UpdateOrderStatus = "merchello.updateOrderStatus";
        public const string SetOrderCustomStatus = "merchello.setOrderCustomStatus";
        public const string AddInvoiceNote = "merchello.addInvoiceNote";
        public const string CancelInvoice = "merchello.cancelInvoice";
        public const string SubmitOrderToFulfilment = "merchello.submitOrderToFulfilment";
        public const string UpdateShipmentStatus = "merchello.updateShipmentStatus";
        public const string GetCustomer = "merchello.getCustomer";
        public const string CheckCustomerSegment = "merchello.checkCustomerSegment";
        public const string AddCustomerTag = "merchello.addCustomerTag";
        public const string UpdateCustomerFlags = "merchello.updateCustomerFlags";
        public const string ManageCustomerSegment = "merchello.manageCustomerSegment";
        public const string GetProductStock = "merchello.getProductStock";
        public const string AdjustStock = "merchello.adjustStock";
        public const string GetLowStockProducts = "merchello.getLowStockProducts";
        public const string CreateUniqueDiscountCode = "merchello.createUniqueDiscountCode";
        public const string InvokeMerchelloAction = "merchello.invokeMerchelloAction";
        public const string CapturePayment = "merchello.capturePayment";
        public const string VoidAuthorization = "merchello.voidAuthorization";
        public const string ProcessRefund = "merchello.processRefund";
        public const string CreatePaymentLink = "merchello.createPaymentLink";
        public const string GetSalesSummary = "merchello.getSalesSummary";
        public const string RebuildProductFeed = "merchello.rebuildProductFeed";
        public const string RegenerateDownloadLinks = "merchello.regenerateDownloadLinks";
        public const string IssueGiftCard = "merchello.issueGiftCard";
        public const string CreateDraftOrderPaymentLink = "merchello.createDraftOrderPaymentLink";
        public const string CancelSubscription = "merchello.cancelSubscription";
        public const string PauseSubscription = "merchello.pauseSubscription";
        public const string ResumeSubscription = "merchello.resumeSubscription";
        public const string UpdateSubscriptionQuantity = "merchello.updateSubscriptionQuantity";
    }
}
