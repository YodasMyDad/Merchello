namespace Merchello.Core;

public static class Constants
{
    public const string DefaultPagingVariable = "p";
    public const string ApiName = "merchello";
    public const string StorefrontApiName = "merchello-storefront";
    public const string FallbackCountryCode = "US";

    /// <summary>
    /// Basket limits and safety bounds.
    /// </summary>
    public static class Basket
    {
        /// <summary>
        /// Maximum allowed quantity for a single basket line item.
        /// </summary>
        public const int MaxLineItemQuantity = 10_000;
    }

    /// <summary>
    /// Umbraco backoffice section aliases registered by Merchello.
    /// </summary>
    public static class Sections
    {
        public const string Merchello = "Merchello.Section";
    }

    /// <summary>
    /// Umbraco backoffice entity type aliases registered by Merchello.
    /// Shared across backoffice workspaces and Umbraco.AI entity adapters.
    /// </summary>
    public static class EntityTypes
    {
        public const string Root = "merchello-root";
        public const string Orders = "merchello-orders";
        public const string Products = "merchello-products";
        public const string Inventory = "merchello-inventory";
        public const string Customers = "merchello-customers";
        public const string Collections = "merchello-collections";
        public const string Filters = "merchello-filters";
        public const string ProductTypes = "merchello-product-types";
        public const string ProductFeed = "merchello-product-feed";
        public const string ProductImportExport = "merchello-product-import-export";
        public const string Analytics = "merchello-analytics";
        public const string Discounts = "merchello-discounts";
        public const string Suppliers = "merchello-suppliers";
        public const string Warehouses = "merchello-warehouses";
        public const string Shipping = "merchello-shipping";
        public const string Emails = "merchello-emails";
        public const string Providers = "merchello-providers";
        public const string Webhooks = "merchello-webhooks";
        public const string Outstanding = "merchello-outstanding";
        public const string AbandonedCheckouts = "merchello-abandoned-checkouts";
        public const string Notifications = "merchello-notifications";
        public const string Upsells = "merchello-upsells";
        public const string GiftCards = "merchello-gift-cards";
        public const string DraftOrders = "merchello-draft-orders";
        public const string Subscriptions = "merchello-subscriptions";
        public const string Markets = "merchello-markets";
        public const string Reviews = "merchello-reviews";
        public const string Returns = "merchello-returns";
        public const string ApiKeys = "merchello-api-keys";
        public const string AuditTrail = "merchello-audit-trail";
    }

    public static class QueryParameters
    {
        /// <summary>
        /// The delivery country a first-time visitor sees prices for, e.g. <c>?shippingCountry=DE</c>.
        /// </summary>
        public const string ShippingCountry = "shippingCountry";
    }

    public static class Cookies
    {
        public const string BasketId = "MerchBasketId";
        public const string ShippingCountry = "Merchello.ShippingCountry";
        public const string ShippingRegion = "Merchello.ShippingRegion";
        public const string Currency = "Merchello.Currency";
        public const string ConfirmationToken = "Merchello.ConfirmationToken";
        public const string PendingDiscountCode = "Merchello.PendingDiscount";
        public const string OrderAttribution = "Merchello.Attribution";
        public const string SetAsideBaskets = "Merchello.SetAsideBaskets";
    }

    public static class ExtendedDataKeys
    {
        public const string DiscountValueType = "DiscountValueType";
        public const string DiscountValue = "DiscountValue";
        public const string Reason = "Reason";
        public const string VisibleToCustomer = "VisibleToCustomer";
        public const string IsPhysicalProduct = "IsPhysicalProduct";

        // Promotional discount keys
        public const string DiscountId = "DiscountId";
        public const string DiscountCode = "DiscountCode";
        public const string DiscountName = "DiscountName";
        public const string DiscountCategory = "DiscountCategory";
        public const string ApplyAfterTax = "ApplyAfterTax";
        public const string IsNonTaxReducingDiscount = "IsNonTaxReducingDiscount";
        public const string PostTaxAdjustmentsAmount = "PostTaxAdjustmentsAmount";

        // Product metadata for discount matching
        public const string ProductRootId = "ProductRootId";
        public const string ProductTypeId = "ProductTypeId";
        public const string SupplierId = "SupplierId";
        public const string WarehouseId = "WarehouseId";
        public const string CollectionIds = "CollectionIds";
        public const string FilterIds = "FilterIds";

        // Product options and add-ons
        public const string OptionId = "OptionId";
        public const string OptionValueId = "OptionValueId";
        public const string CostAdjustment = "CostAdjustment";
        public const string IsAddon = "IsAddon";
        public const string ParentLineItemId = "ParentLineItemId";
        public const string AddonSelectionSignature = "AddonSelectionSignature";
        public const string ImageUrl = "ImageUrl";

        // Product display name data
        public const string ProductRootName = "ProductRootName";
        public const string VariantName = "VariantName";
        public const string SelectedOptions = "SelectedOptions";

        /// <summary>
        /// On a checkout invoice: a hash of the basket it was made from. Lets an unchanged basket be recognised exactly.
        /// </summary>
        public const string CheckoutBasketHash = "CheckoutBasketHash";

        /// <summary>
        /// On an invoice: it was matched to a customer account by email address only, the account holder was not signed in.
        /// The account shows it once the address is confirmed. Read and write it with <c>OrderPlacedWithoutAccount</c>.
        /// </summary>
        public const string PlacedWithoutAccount = "PlacedWithoutAccount";

        /// <summary>
        /// On an invoice with <see cref="PlacedWithoutAccount"/>: the address on the order is not exactly the customer's, only
        /// the database takes them for the same. The account never shows it.
        /// </summary>
        public const string PlacedWithOtherAddress = "PlacedWithOtherAddress";

        /// <summary>
        /// On an invoice with <see cref="PlacedWithoutAccount"/>: staff gave it to this customer, so its billing address may be
        /// another one than the customer's.
        /// </summary>
        public const string AssignedToCustomerByStaff = "AssignedToCustomerByStaff";

        // Tax
        public const string TaxGroupId = "TaxGroupId";
        public const string TaxGroupName = "TaxGroupName";
        public const string IsTaxExempt = "IsTaxExempt";
        public const string IsReverseCharge = "IsReverseCharge";
        public const string TaxExemptionNumber = "TaxExemptionNumber";
        public const string EffectiveShippingTaxRate = "EffectiveShippingTaxRate";
        public const string TaxProviderAlias = "TaxProviderAlias";
        public const string PricesIncludeTaxOverride = "PricesIncludeTaxOverride";

        /// <summary>
        /// On a line item: whether that line's price includes tax. Read it with <c>LineItem.GetPricesIncludeTax</c>.
        /// </summary>
        public const string LinePricesIncludeTax = "LinePricesIncludeTax";

        /// <summary>
        /// On a line item with a frozen price: the smallest quantity that price holds for.
        /// </summary>
        public const string FrozenPriceFromQuantity = "FrozenPriceFromQuantity";

        /// <summary>
        /// On a line item: the home country's tax rate inside its price, when the totals hold the destination's tax instead.
        /// </summary>
        public const string ReplacedHomeTaxRate = "ReplacedHomeTaxRate";

        /// <summary>
        /// On an invoice: the home tax rates that were taken out of its prices. Only used to show prices.
        /// </summary>
        public const string HomeTaxRates = "HomeTaxRates";

        /// <summary>
        /// On a fixed order discount: the amount that was entered, kept while the invoice counts in other terms.
        /// </summary>
        public const string DiscountEnteredAmount = "DiscountEnteredAmount";

        /// <summary>
        /// On a fixed order discount: whether <see cref="DiscountEnteredAmount"/> comes off the price with tax.
        /// </summary>
        public const string DiscountEnteredIncludesTax = "DiscountEnteredIncludesTax";
        public const string ShippingPricesIncludeTaxOverride = "ShippingPricesIncludeTaxOverride";
        public const string TaxProviderTransactionId = "TaxProviderTransactionId";
        public const string TaxProviderRecordedTransactionId = "TaxProviderRecordedTransactionId";
        public const string TaxProviderCommittedAtUtc = "TaxProviderCommittedAtUtc";
        public const string TaxProviderVoidedAtUtc = "TaxProviderVoidedAtUtc";
        public const string TaxProviderRefundedPaymentIds = "TaxProviderRefundedPaymentIds";
        public const string TaxIsEstimated = "TaxIsEstimated";
        public const string TaxEstimationReason = "TaxEstimationReason";

        // Physical dimensions
        public const string WeightKg = "WeightKg";
        public const string LengthCm = "LengthCm";
        public const string WidthCm = "WidthCm";
        public const string HeightCm = "HeightCm";

        // Currency conversion audit trail
        public const string OriginalCurrency = "OriginalCurrency";
        public const string OriginalAmount = "OriginalAmount";

        // Upsells
        public const string UpsellImpressions = "MerchelloUpsellImpressions";  // JSON array of upsell impression records
        public const string AutoAddedByUpsellRule = "MerchelloAutoAddedByUpsellRule";  // Upsell rule ID that auto-added this line item
        public const string AutoAddedForProduct = "MerchelloAutoAddedForProduct";  // Product ID that made the rule add this line item

        // Google auto discount
        public const string IsGoogleAutoDiscount = "IsGoogleAutoDiscount";
        public const string GoogleAutoDiscountOfferId = "GoogleAutoDiscountOfferId";
        public const string GoogleAutoDiscountCode = "GoogleAutoDiscountCode";
        public const string GoogleAutoDiscountTerms = "GoogleAutoDiscountTerms";

        // Payment fees
        public const string PaymentFeeProviderAlias = "PaymentFeeProviderAlias";
        public const string PaymentFeeMethodAlias = "PaymentFeeMethodAlias";

        // Gift cards & Draft orders & Composable discounts
        public const string GiftCardCode = "GiftCardCode";
        public const string GiftCardRecipientEmail = "GiftCardRecipientEmail";
        public const string GiftCardRecipientName = "GiftCardRecipientName";
        public const string GiftCardPersonalMessage = "GiftCardPersonalMessage";
        public const string DraftOrderId = "DraftOrderId";
        public const string DraftOrderNumber = "DraftOrderNumber";
        public const string DraftOrderQuoteRevision = "DraftOrderQuoteRevision";
        public const string DraftShippingAmount = "DraftShippingAmount";
        public const string DraftCurrencyCode = "DraftCurrencyCode";
        public const string DraftPricesLocked = "DraftPricesLocked";
        public const string PresentmentPriceOverrideCurrency = "PresentmentPriceOverrideCurrency";
        public const string BulkCouponCodeId = "BulkCouponCodeId";
        public const string PriceAdjustments = "PriceAdjustments";

        // Schedule dates a person cancelled. Stored with a product's extended data, never shown in it.
        public const string CancelledPublishAtUtc = "Merchello:CancelledPublishAtUtc";
        public const string CancelledUnpublishAtUtc = "Merchello:CancelledUnpublishAtUtc";

        // Digital products
        public const string IsDigital = "IsDigital";
        public const string HasDigitalPart = "HasDigitalPart";                  // On a line: a bundle that is sent, with a download in it
        public const string DigitalPartIds = "DigitalPartIds";                  // On a line: JSON array of the digital products (roots) in the bundle when it was sold
        public const string DigitalDeliveryMethod = "DigitalDeliveryMethod";    // "InstantDownload" or "EmailDelivered"
        public const string DigitalFileIds = "DigitalFileIds";                  // JSON array of Umbraco Media IDs
        public const string DownloadLinkExpiryDays = "DownloadLinkExpiryDays";  // int as string, 0 = unlimited
        public const string MaxDownloadsPerLink = "MaxDownloadsPerLink";        // int as string, 0 = unlimited

        // Subscriptions & Bundles (Milestone P5)
        public const string IsSubscription = "IsSubscription";
        public const string SubscriptionBillingInterval = "SubscriptionBillingInterval";
        public const string SubscriptionBillingIntervalCount = "SubscriptionBillingIntervalCount";
        public const string SubscriptionTrialDays = "SubscriptionTrialDays";
        public const string SubscriptionTaxIncludedInRenewal = "SubscriptionTaxIncludedInRenewal";
        public const string SubscriptionInitialLineItemId = "SubscriptionInitialLineItemId";
        public const string SubscriptionApprovalRedirectUrl = "ApprovalRedirectUrl";
        public const string SubscriptionPaymentFailureCount = "SubscriptionPaymentFailureCount";
        public const string SubscriptionLastPaymentFailedAtUtc = "SubscriptionLastPaymentFailedAtUtc";
        public const string SubscriptionLastPaymentFailureReason = "SubscriptionLastPaymentFailureReason";
        public const string SubscriptionPendingQuantity = "SubscriptionPendingQuantity";
        public const string SubscriptionWarehouseId = "SubscriptionWarehouseId";
        public const string SubscriptionShippingOptionId = "SubscriptionShippingOptionId";
        public const string SubscriptionShippingProviderKey = "SubscriptionShippingProviderKey";
        public const string SubscriptionShippingServiceCode = "SubscriptionShippingServiceCode";
        public const string SubscriptionShippingServiceName = "SubscriptionShippingServiceName";
        public const string SubscriptionShippingCost = "SubscriptionShippingCost";
        public const string SubscriptionRenewalShipping = "SubscriptionRenewalShipping";
        public const string SubscriptionSetUp = "SubscriptionSetUp";
        public const string SubscriptionPendingRenewalChange = "SubscriptionPendingRenewalChange";
        public const string SubscriptionReplacedRenewalTerms = "SubscriptionReplacedRenewalTerms";
        public const string SubscriptionWithdrawnRenewalChanges = "SubscriptionWithdrawnRenewalChanges";
        public const string SubscriptionCheckedUnitAmount = "SubscriptionCheckedUnitAmount";
        public const string SubscriptionSellingPlanId = "SubscriptionSellingPlanId";
        public const string SubscriptionSellingPlanName = "SubscriptionSellingPlanName";
        public const string SubscriptionSellingPlanDiscountType = "SubscriptionSellingPlanDiscountType";
        public const string SubscriptionSellingPlanDiscountValue = "SubscriptionSellingPlanDiscountValue";
        public const string SubscriptionRecurringUnitAmount = "SubscriptionRecurringUnitAmount";
        public const string SubscriptionRecurringPresentmentUnitAmount = "SubscriptionRecurringPresentmentUnitAmount";
        public const string SubscriptionIsZeroUpfrontTrial = "SubscriptionIsZeroUpfrontTrial";
        public const string SubscriptionStripePriceId = "SubscriptionStripePriceId";
        public const string SubscriptionPayPalPlanId = "SubscriptionPayPalPlanId";
        public const string SubscriptionBraintreePlanId = "SubscriptionBraintreePlanId";
        public const string StripePriceId = "Stripe:PriceId";
        public const string PayPalPlanId = "PayPal:PlanId";
        public const string BraintreePlanId = "Braintree:PlanId";
        public const string IsBundle = "IsBundle";
        public const string BundleComponentsSnapshot = "BundleComponentsSnapshot";
        public const string CustomPropertiesHash = "CustomPropertiesHash";

        // Payment lifecycle & invoice expiration markers
        public const string NotificationsPublished = "NotificationsPublished";
        /// <summary>The payment method took the order without a payment, as a purchase order. A number alone says nothing: it is saved before.</summary>
        public const string AcceptedWithoutPayment = "AcceptedWithoutPayment";

        /// <summary>
        /// The invoice was fully paid, and a change to the order then raised its total.
        /// </summary>
        public const string PaidBeforeEdit = "Merchello:PaidBeforeEdit";
        public const string PendingPaymentInitiatedUtc = "PendingPaymentInitiatedUtc";
        public const string PendingPaymentProviderAlias = "PendingPaymentProviderAlias";
        public const string PendingPaymentTransactionId = "PendingPaymentTransactionId";
        public const string PendingGiftCardCoverage = "PendingGiftCardCoverage";
        public const string CheckoutPaymentProviderAlias = "CheckoutPaymentProviderAlias";
        public const string CheckoutPaymentMethodAlias = "CheckoutPaymentMethodAlias";
        public const string CancelledByExpirationJob = "CancelledByExpirationJob";
        public const string LatePaymentAfterExpiration = "LatePaymentAfterExpiration";
        public const string LatePaymentReceivedUtc = "LatePaymentReceivedUtc";

        // Saved payment methods (stored in SavedPaymentMethod.ExtendedData): marks SavedPaymentMethod.StoreId as
        // authoritative, even when null (= vaulted under the Global provider configuration). A row with a null
        // StoreId and no marker pre-dates the StoreId column, so the store scope it was vaulted under is unknown.
        public const string SavedPaymentMethodStoreScopeStamped = "merchello:storeScopeStamped";

        // Saved payment methods (stored in SavedPaymentMethod.ExtendedData): comma-separated earlier provider tokens
        // of the same card. Saving a card that is already saved moves the record to the new token instead of adding
        // a duplicate; the earlier tokens are kept here so deleting the record revokes them at the provider too.
        public const string SavedPaymentMethodSupersededProviderMethodIds = "merchello:supersededProviderMethodIds";

        // Basket raw shipping quote metadata (stored in Basket.ProtectedExtendedDataJson)
        public const string RawQuotedShippingAmount = "RawQuotedShippingAmount";
        public const string RawQuotedTaxableShippingAmount = "RawQuotedTaxableShippingAmount";
        public const string RawQuotedShippingAdjustedAmount = "RawQuotedShippingAdjustedAmount";
        public const string RawQuotedShippingContextSignature = "RawQuotedShippingContextSignature";
        public const string RawQuotedShippingIsExplicitSelection = "RawQuotedShippingIsExplicitSelection";

        /// <summary>Set on a basket with goods to deliver that has no delivery cost yet: its shipping of 0 is not free delivery.</summary>
        public const string IsShippingPending = "IsShippingPending";

        /// <summary>
        /// Display-only flag set when the basket's last calculation resolved a tax-exempt buyer (in Basket.ProtectedExtendedDataJson),
        /// so store-currency display after a reload keeps shipping tax-free even when all product lines are zero-rated (N-269).
        /// Never read as an override by <c>CustomerTaxExemption.ResolveAsync</c>.
        /// </summary>
        public const string CalculatedTaxExempt = "CalculatedTaxExempt";

        /// <summary>The totals of a basket in the shopper's currency, as its order will have them (in Basket.ProtectedExtendedDataJson).</summary>
        public const string OrderCurrencyTotals = "OrderCurrencyTotals";

        /// <summary>What price adjusters added to or took off a basket, for its order (in Basket.ProtectedExtendedDataJson).</summary>
        public const string ShownPriceAdjustments = "ShownPriceAdjustments";

        /// <summary>The delivery charge of each order, when a basket becomes several (in Basket.ProtectedExtendedDataJson).</summary>
        public const string ShippingCharges = "ShippingCharges";
        public const string PickupOriginWarehouseId = "PickupOriginWarehouseId";

        /// <summary>
        /// The tax on the payment method fee in store currency (in Basket.ProtectedExtendedDataJson).
        /// </summary>
        public const string PaymentFeeTax = "PaymentFeeTax";
        public const string CheckoutChannel = "CheckoutChannel";

        // Auto-added upsell products the shopper took out again (stored in Basket.ProtectedExtendedDataJson)
        public const string DeclinedAutoAdds = "DeclinedAutoAdds";

        // Set when a recovery link was used, with the units that are copies of a customer's basket (stored in Basket.ProtectedExtendedDataJson)
        public const string RecoveredItems = "RecoveredItems";

        // Order raw pre-VAT-adjusted shipping metadata (stored in Order.ExtendedData so invoice recalculations never double-strip VAT)
        public const string RawOrderShippingCost = "RawOrderShippingCost";
        public const string AdjustedOrderShippingCost = "AdjustedOrderShippingCost";

        // Backorders & Pre-Orders
        public const string IsBackorder = "IsBackorder";
        public const string IsPreOrder = "IsPreOrder";
        public const string ExpectedReleaseDateUtc = "ExpectedReleaseDateUtc";

        // Migrated customer account activation (stored in Customer.ExtendedData; NonceHash is auto-stripped by DSAR because it contains "hash")
        public const string CustomerAccountActivationNonceHash = "AccountActivation:NonceHash";
        public const string CustomerAccountActivationInviteSentAtUtc = "AccountActivation:InviteSentAtUtc";
        public const string CustomerAccountActivationInviteExpiresAtUtc = "AccountActivation:InviteExpiresAtUtc";
        public const string CustomerAccountActivationActivatedAtUtc = "AccountActivation:ActivatedAtUtc";
    }

    /// <summary>
    /// Keys used in InvoiceSource.Metadata for UCP-specific data.
    /// </summary>
    public static class UcpMetadataKeys
    {
        /// <summary>
        /// Webhook URL for order lifecycle updates, extracted from agent profile.
        /// </summary>
        public const string WebhookUrl = "WebhookUrl";

        /// <summary>
        /// Agent's display name from profile.
        /// </summary>
        public const string AgentName = "AgentName";

        /// <summary>
        /// Capabilities supported by the agent.
        /// </summary>
        public const string AgentCapabilities = "AgentCapabilities";
    }

    public static class CacheKeys
    {
        public const string ExchangeRatesPrefix = "merchello:exchange-rates:";
        public const string ShippingQuotePrefix = "shipping-quote:";
        public const string LocalityPrefix = "merchello:locality:";
        public const string LocalityRegionsPrefix = "merchello:locality:regions:";
        public const string TaxRatePrefix = "merchello:tax-rate:";
        public const string GoogleShoppingTaxonomyPrefix = "merchello:products:google-shopping-taxonomy:";
        public const string StoreSettingsPrefix = "merchello:store-settings:";
        public const string StoreDirectoryPrefix = "merchello:stores:";
        public const string MarketsPrefix = "merchello:markets:";
        public const string PriceListsPrefix = "merchello:price-lists:";
        public const string TranslationsPrefix = "merchello:translations:";
        public const string CatalogPrefix = "merchello:catalog:";
        public const string SearchPrefix = "merchello:search:";
        public const string ReviewsPrefix = "merchello:reviews:";
        public const string RedirectsPrefix = "merchello:redirects:";
        public const string SitemapPrefix = "merchello:sitemap:";
        public const string CheckoutSessionPrefix = "MerchelloCheckout_";
        public const string BasketSessionKey = "Basket";
    }

    public static class CacheTags
    {
        public const string ExchangeRates = "merchello-exchange-rates";
        public const string ShippingQuotes = "shipping-quotes";
        public const string Locations = "locations";
        public const string Locality = "merchello:locality:";
        public const string Tax = "merchello:tax";
        public const string GoogleShoppingTaxonomy = "merchello:products:google-shopping-taxonomy";
        public const string StoreSettings = "merchello:store-settings";
        public const string StoreDirectory = "merchello:stores";
        public const string Markets = "merchello:markets";
        public const string PriceLists = "merchello:price-lists";
        public const string Translations = "merchello:translations";
        public const string Catalog = "merchello:catalog";
        public const string Search = "merchello:search";
        public const string Reviews = "merchello:reviews";
        public const string Redirects = "merchello:redirects";
        public const string Sitemap = "merchello:sitemap";
    }

    public static class MultiStore
    {
        public const string StoreHeaderName = "X-Merchello-Store";
        public const string StoreQueryParam = "storeId";
        public const string AllStoresScopeToken = "all";
        public const string DefaultStoreKey = "default";
        public const string StorePickerPropertyAlias = "merchelloStorePicker";
        public const string StorePathPrefixHttpContextItemKey = "Merchello.Routing.StorePathPrefix";
        public const string StoreUmbracoRootKeyHttpContextItemKey = "Merchello.Routing.UmbracoRootKey";
    }

    public static class PaymentProviders
    {
        public static class Aliases
        {
            public const string Manual = "manual";

            /// <summary>A payment that another shop took, saved by an order import.</summary>
            public const string Imported = "imported";
            public const string PurchaseOrder = "purchaseorder";
            public const string Zero = "zero";
            public const string GiftCard = "gift-card";
            public const string Stripe = "stripe";
            public const string PayPal = "paypal";
            public const string Braintree = "braintree";
            public const string Buckaroo = "buckaroo";
            public const string NetsEasy = "nets-easy";
            public const string Opayo = "opayo";
            public const string Kustom = "kustom";
            public const string Klarna = "klarna";
            public const string TrueLayer = "truelayer";
        }

        public static class MethodAliases
        {
            public const string Cards = "cards";
            public const string CardsElements = "cards-elements";
            public const string PayByBank = "paybybank";
            public const string TrueLayerPayByBank = "pay-by-bank";
            public const string ApplePay = "applepay";
            public const string GooglePay = "googlepay";
            public const string Link = "link";
            public const string PayLater = "paylater";
            public const string Venmo = "venmo";
            public const string Ideal = "ideal";
            public const string Bancontact = "bancontact";
            public const string Sepa = "sepa";
            public const string Eps = "eps";
            public const string P24 = "p24";
        }

        public static class ConfigKeys
        {
            public const string SecretKey = "secretKey";
            public const string PublishableKey = "publishableKey";
            public const string WebhookSecret = "webhookSecret";
            public const string ClientId = "clientId";
            public const string ClientSecret = "clientSecret";
            public const string WebhookId = "webhookId";
            public const string BrandName = "brandName";
            public const string MerchantId = "merchantId";
            public const string PublicKey = "publicKey";
            public const string PrivateKey = "privateKey";
            public const string MerchantAccountId = "merchantAccountId";
            public const string SigningKeyId = "signingKeyId";
        }

        public static class MetadataKeys
        {
            public const string InvoiceId = "invoiceId";
            public const string Amount = "amount";
            public const string Currency = "currency";
            public const string ReturnUrl = "returnUrl";
            public const string MethodAlias = "methodAlias";
            public const string Source = "source";
            public const string Mode = "mode";
        }

        public static class Icons
        {
            public const string Wallet = "icon-wallet";
            public const string Document = "icon-document";
            public const string CreditCard = "icon-credit-card";
            public const string PayPal = "icon-paypal";
            public const string Apple = "icon-apple";
            public const string Google = "icon-google";
            public const string Venmo = "icon-venmo";
            public const string Bank = "icon-bank";
        }

        public static class Modes
        {
            public const string Payment = "payment";
        }
    }

    public static class ShippingProviders
    {
        public static class ConfigKeys
        {
            public const string ClientId = "clientId";
            public const string ClientSecret = "clientSecret";
            public const string AccountNumber = "accountNumber";
            public const string Environment = "environment";
            public const string GrantType = "grantType";
            public const string ChildKey = "childKey";
            public const string ChildSecret = "childSecret";
            public const string UseNegotiatedRates = "useNegotiatedRates";
            public const string PickupType = "pickupType";
            public const string CustomerClassification = "customerClassification";
            public const string ResidentialDelivery = "residentialDelivery";
            public const string RateType = "rateType";
            public const string ApiKey = "apiKey";
            public const string ApiSecret = "apiSecret";
            public const string ApiUser = "apiUser";
            public const string CarrierAccountIds = "carrierAccountIds";
            public const string CarrierCodes = "carrierCodes";
            public const string IncludeVat = "includeVat";
            public const string IsCustomsDeclarable = "isCustomsDeclarable";
            public const string PlannedShippingDaysOffset = "plannedShippingDaysOffset";
            public const string Markup = "markup";
            public const string Name = "name";
        }

        public static class Environments
        {
            public const string Sandbox = "sandbox";
            public const string Production = "production";
        }

        public static class Aliases
        {
            public const string FlatRate = "flat-rate";
        }

        public static class Icons
        {
            public const string Truck = "icon-truck";
        }
    }

    public static class WebhookTopics
    {
        // Orders
        public const string OrderCreated = "order.created";
        public const string OrderUpdated = "order.updated";
        public const string OrderStatusChanged = "order.status_changed";
        public const string OrderCustomStatusChanged = "order.custom_status_changed";
        public const string OrderCancelled = "order.cancelled";

        // Invoices
        public const string InvoiceCreated = "invoice.created";
        public const string InvoicePaid = "invoice.paid";
        public const string InvoiceRefunded = "invoice.refunded";
        public const string InvoiceDeleted = "invoice.deleted";

        // Products
        public const string ProductCreated = "product.created";
        public const string ProductUpdated = "product.updated";
        public const string ProductDeleted = "product.deleted";

        // Inventory
        public const string InventoryAdjusted = "inventory.adjusted";
        public const string InventoryLowStock = "inventory.low_stock";
        public const string InventoryReserved = "inventory.reserved";
        public const string InventoryAllocated = "inventory.allocated";

        // Customers
        public const string CustomerCreated = "customer.created";
        public const string CustomerUpdated = "customer.updated";
        public const string CustomerDeleted = "customer.deleted";
        public const string CustomerMerged = "customer.merged";
        public const string CustomerErased = "customer.erased";

        // Shipments
        public const string ShipmentCreated = "shipment.created";
        public const string ShipmentUpdated = "shipment.updated";
        public const string ShipmentStatusChanged = "shipment.status_changed";

        // Subscriptions (Milestone P5.1)
        public const string SubscriptionCreated = "subscription.created";
        public const string SubscriptionRenewed = "subscription.renewed";
        public const string SubscriptionPaymentFailed = "subscription.payment_failed";
        public const string SubscriptionTrialEnding = "subscription.trial_ending";
        public const string SubscriptionCancelled = "subscription.cancelled";
        public const string SubscriptionPaused = "subscription.paused";
        public const string SubscriptionResumed = "subscription.resumed";
        public const string SubscriptionEnded = "subscription.ended";

        // Discounts
        public const string DiscountCreated = "discount.created";
        public const string DiscountUpdated = "discount.updated";
        public const string DiscountDeleted = "discount.deleted";

        // Checkout
        public const string CheckoutAbandoned = "checkout.abandoned";
        public const string CheckoutAbandonedFirst = "checkout.abandoned.first";
        public const string CheckoutAbandonedReminder = "checkout.abandoned.reminder";
        public const string CheckoutAbandonedFinal = "checkout.abandoned.final";
        public const string CheckoutRecovered = "checkout.recovered";
        public const string CheckoutConverted = "checkout.converted";

        // Gift Cards (email-only topics accidentally duplicated here; use Constants.EmailTopics instead)
        [Obsolete("Email-only topic. Use Constants.EmailTopics.GiftCardDelivered for email or Constants.WebhookTopics.GiftCardActivated for webhooks.")]
        public const string GiftCardDelivered = "gift_card.delivered";
        [Obsolete("Email-only topic. Use Constants.EmailTopics.GiftCardExpiring for email.")]
        public const string GiftCardExpiring = "gift_card.expiring";

        // Draft Orders (email-only topic accidentally duplicated here; use Constants.EmailTopics instead)
        [Obsolete("Email-only topic. Use Constants.EmailTopics.DraftOrderPaymentLink for email or Constants.WebhookTopics.DraftOrderLinkSent for webhooks.")]
        public const string DraftOrderPaymentLink = "draft_order.payment_link";

        // Baskets
        public const string BasketCreated = "basket.created";
        public const string BasketUpdated = "basket.updated";

        // Test
        public const string TestPing = "test.ping";

        // Digital Products
        public const string DigitalDelivered = "digital.delivered";

        // Fulfilment
        public const string FulfilmentSubmitted = "fulfilment.submitted";
        public const string FulfilmentFailed = "fulfilment.failed";
        public const string FulfilmentInventoryUpdated = "fulfilment.inventory_updated";
        public const string FulfilmentProductSynced = "fulfilment.product_synced";

        // Gift Cards
        public const string GiftCardCreated = "gift_card.created";
        public const string GiftCardActivated = "gift_card.activated";
        public const string GiftCardRedeemed = "gift_card.redeemed";
        public const string GiftCardReloaded = "gift_card.reloaded";
        public const string GiftCardExpired = "gift_card.expired";

        // Draft Orders
        public const string DraftOrderCreated = "draft_order.created";
        public const string DraftOrderLinkSent = "draft_order.link_sent";
        public const string DraftOrderConverted = "draft_order.converted";
        public const string DraftOrderExpired = "draft_order.expired";

        // Returns (RMA)
        public const string ReturnRequested = "return.requested";
        public const string ReturnApproved = "return.approved";
        public const string ReturnRejected = "return.rejected";
        public const string ReturnReceived = "return.received";
        public const string ReturnRefunded = "return.refunded";
        public const string ReturnStatusChanged = "return.status_changed";

        // Payments
        public const string PaymentAuthorized = "payment.authorized";
        public const string PaymentCaptured = "payment.captured";
        public const string PaymentFailed = "payment.failed";
        public const string PaymentDisputeOpened = "payment.dispute.opened";
        public const string PaymentDisputeResolved = "payment.dispute.resolved";

        // Reviews
        public const string ReviewCreated = "review.created";
        public const string ReviewApproved = "review.approved";
        public const string ReviewStatusChanged = "review.status_changed";
        public const string ReviewReplied = "review.replied";
        public const string ReviewDeleted = "review.deleted";
    }

    public static class EmailTopics
    {
        // Orders
        public const string OrderCreated = "order.created";
        public const string OrderStatusChanged = "order.status_changed";
        public const string OrderCustomStatusChanged = "order.custom_status_changed";
        public const string OrderCancelled = "order.cancelled";

        // Invoices
        public const string InvoiceCreated = "invoice.created";
        public const string InvoicePaid = "invoice.paid";
        public const string InvoiceRefunded = "invoice.refunded";
        public const string InvoiceDeleted = "invoice.deleted";
        public const string InvoiceReminder = "invoice.reminder";
        public const string InvoiceOverdue = "invoice.overdue";

        // Payments
        public const string PaymentCreated = "payment.created";
        public const string PaymentFailed = "payment.failed";
        public const string PaymentRefunded = "payment.refunded";

        // Shipments
        public const string ShipmentCreated = "shipment.created";
        public const string ShipmentUpdated = "shipment.updated";
        public const string ShipmentPreparing = "shipment.preparing";
        public const string ShipmentShipped = "shipment.shipped";
        public const string ShipmentReadyForPickup = "shipment.ready_for_pickup";
        public const string ShipmentDelivered = "shipment.delivered";
        public const string ShipmentPickedUp = "shipment.picked_up";
        public const string ShipmentCancelled = "shipment.cancelled";

        // Customers
        public const string CustomerCreated = "customer.created";
        public const string CustomerUpdated = "customer.updated";
        public const string CustomerPasswordReset = "customer.password_reset";
        public const string CustomerMarketingConfirmation = "customer.marketing_confirmation";
        public const string CustomerAccountActivation = "customer.account_activation";

        // Inventory
        public const string InventoryLowStock = "inventory.low_stock";
        public const string InventoryBackInStock = "inventory.back_in_stock";

        // Checkout
        public const string CheckoutAbandoned = "checkout.abandoned";
        public const string CheckoutAbandonedFirst = "checkout.abandoned.first";
        public const string CheckoutAbandonedReminder = "checkout.abandoned.reminder";
        public const string CheckoutAbandonedFinal = "checkout.abandoned.final";
        public const string CheckoutRecovered = "checkout.recovered";
        public const string CheckoutConverted = "checkout.converted";

        // Gift Cards
        public const string GiftCardDelivered = "gift_card.delivered";
        public const string GiftCardExpiring = "gift_card.expiring";

        // Draft Orders
        public const string DraftOrderPaymentLink = "draft_order.payment_link";

        // Digital Products
        public const string DigitalProductDelivered = "digital.delivered";

        // Fulfilment
        public const string FulfilmentSupplierOrder = "fulfilment.supplier_order";

        // Reviews
        public const string ReviewRequest = "review.request";
        public const string ReviewReminder = "review.reminder";

        // Returns (RMA)
        public const string ReturnRequested = "return.requested";
        public const string ReturnApproved = "return.approved";
        public const string ReturnRejected = "return.rejected";
        public const string ReturnReceived = "return.received";
        public const string ReturnRefunded = "return.refunded";
        public const string ReturnStatusChanged = "return.status_changed";

        // Subscriptions
        public const string SubscriptionCreated = "subscription.created";
        public const string SubscriptionRenewed = "subscription.renewed";
        public const string SubscriptionPaymentFailed = "subscription.payment_failed";
        public const string SubscriptionTrialEnding = "subscription.trial_ending";
        public const string SubscriptionPaused = "subscription.paused";
        public const string SubscriptionResumed = "subscription.resumed";
        public const string SubscriptionCancelled = "subscription.cancelled";
        public const string SubscriptionEnded = "subscription.ended";
    }

    public static class StatusLabels
    {
        public static class Fulfillment
        {
            public const string Unfulfilled = "Unfulfilled";
            public const string Processing = "Processing";
            public const string Fulfilled = "Fulfilled";
            public const string Partial = "Partial";
        }

        public static class Payment
        {
            public const string Paid = "Paid";
            public const string PartiallyPaid = "Partially Paid";
            public const string PartiallyRefunded = "Partially Refunded";
            public const string Refunded = "Refunded";
            public const string ChargedBack = "Charged Back";
            public const string AwaitingPayment = "Awaiting Payment";
            public const string Unpaid = "Unpaid";
        }

        public static class Order
        {
            public const string Pending = "Pending";
            public const string AwaitingStock = "Awaiting Stock";
            public const string ReadyToFulfill = "Ready to Fulfill";
            public const string Processing = "Processing";
            public const string PartiallyShipped = "Partially Shipped";
            public const string Shipped = "Shipped";
            public const string Completed = "Completed";
            public const string Cancelled = "Cancelled";
            public const string OnHold = "On Hold";
        }

        public static class Balance
        {
            public const string Balanced = "Balanced";
        }

        public static class CssClasses
        {
            public const string Positive = "positive";
            public const string Warning = "warning";
            public const string Default = "default";
            public const string Cancelled = "cancelled";
            public const string Shipped = "shipped";
            public const string Unfulfilled = "unfulfilled";
        }

        public static class RiskLevel
        {
            public const string High = "high";
            public const string Medium = "medium";
            public const string Low = "low";
            public const string Minimal = "minimal";
        }
    }

    public static class QueryFilters
    {
        public static class PaymentStatus
        {
            public const string Paid = "paid";
            public const string Unpaid = "unpaid";
        }

        public static class FulfillmentStatus
        {
            public const string Fulfilled = "fulfilled";
            public const string Unfulfilled = "unfulfilled";
        }

        public static class CancellationStatus
        {
            public const string Cancelled = "cancelled";
            public const string Active = "active";
        }

        public static class SortDirection
        {
            public const string Ascending = "asc";
            public const string Descending = "desc";
        }

        public static class SortBy
        {
            public const string Date = "date";
            public const string Total = "total";
            public const string Customer = "customer";
            public const string InvoiceNumber = "invoicenumber";
        }
    }

    public static class FormFields
    {
        public const string PurchaseOrderNumber = "purchaseOrderNumber";
        public const string PaymentMethod = "paymentMethod";
        public const string Reference = "reference";
        public const string Notes = "notes";
        public const string DeviceData = "deviceData";
    }

    public static class LineItemTypes
    {
        public const string Product = "Product";
        public const string Shipping = "shipping";
    }

    public static class InvoiceChannels
    {
        public const string ManualOrder = "Manual order";
    }

    /// <summary>
    /// Well-known invoice source types for tracking order origins.
    /// </summary>
    public static class InvoiceSources
    {
        /// <summary>
        /// Traditional web checkout.
        /// </summary>
        public const string Web = "web";

        /// <summary>
        /// Universal Commerce Protocol (AI agents like Google Gemini, ChatGPT).
        /// </summary>
        public const string Ucp = "ucp";

        /// <summary>
        /// Direct API integration.
        /// </summary>
        public const string Api = "api";

        /// <summary>
        /// Point of Sale system.
        /// </summary>
        public const string Pos = "pos";

        /// <summary>
        /// Admin-created draft order.
        /// </summary>
        public const string Draft = "draft";

        /// <summary>
        /// Legacy alias for draft admin-created orders.
        /// Prefer <see cref="Draft"/>.
        /// </summary>
        public const string Manual = Draft;

        /// <summary>
        /// Mobile application.
        /// </summary>
        public const string Mobile = "mobile";

        /// <summary>
        /// Import from external system.
        /// </summary>
        public const string Import = "import";

        /// <summary>
        /// Unknown/other source.
        /// </summary>
        public const string Other = "other";
    }

    /// <summary>
    /// Built-in product feed channel identifiers.
    /// </summary>
    public static class ProductFeedChannels
    {
        public const string GoogleShopping = "google-shopping";
        public const string OpenAi = "openai";
        public const string Meta = "meta";
        public const string TikTok = "tiktok";
        public const string Pinterest = "pinterest";
    }

    /// <summary>
    /// Supported product feed output formats.
    /// </summary>
    public static class ProductFeedFormats
    {
        public const string Xml = "xml";
        public const string Jsonl = "jsonl";
        public const string Json = "json";
        public const string Csv = "csv";
        public const string Tsv = "tsv";
    }

    /// <summary>
    /// Well-known marketing consent audit sources recorded on <c>Customer.MarketingConsentSource</c>.
    /// </summary>
    public static class MarketingConsentSources
    {
        public const string Checkout = "checkout";
        public const string ExpressCheckout = "express_checkout";
        public const string AccountPortal = "account_portal";
        public const string Backoffice = "backoffice";
        public const string AbandonedCheckoutUnsubscribe = "abandoned_checkout_unsubscribe";
        public const string DoubleOptInConfirmation = "double_opt_in_confirmation";
        public const string Import = "import";
        public const string Ucp = "ucp";
        public const string Merge = "merge";
        public const string GdprErasure = "gdpr_erasure";
        public const string Api = "api";
    }

    /// <summary>
    /// Built-in review provider aliases.
    /// </summary>
    public static class ReviewProviders
    {
        public static class Aliases
        {
            public const string Merchello = "merchello";
            public const string ReviewsIo = "reviews-io";
            public const string Trustpilot = "trustpilot";
            public const string Feefo = "feefo";
        }
    }

    /// <summary>
    /// Well-known keys stored in <c>MerchelloNotification.State</c> for cross-handler metadata.
    /// </summary>
    public static class NotificationStateKeys
    {
        public const string PreviousRootUrl = "merchello:seo:previousRootUrl";
        public const string PreviousLocalizedRootUrl = "merchello:seo:previousLocalizedRootUrl";
        public const string CurrentLocalizedRootUrl = "merchello:seo:currentLocalizedRootUrl";
        public const string LocalizedCulture = "merchello:seo:localizedCulture";
        public const string ChangedVariantId = "merchello:seo:changedVariantId";
        public const string PreviousVariantUrl = "merchello:seo:previousVariantUrl";
        public const string CurrentVariantUrl = "merchello:seo:currentVariantUrl";
        public const string OrderStatusUrl = "merchello:email:orderStatusUrl";
    }

    /// <summary>
    /// Shipping provider &amp; fulfillment constants.
    /// </summary>
    public static class Shipping
    {
        /// <summary>
        /// Provider key stored on orders and options for Click &amp; Collect local pickup.
        /// </summary>
        public const string LocalPickupProviderKey = "local-pickup";

        /// <summary>
        /// ExtendedData key carrying requested fulfillment mode ("ship" | "pickup") in OrderGroupingContext.
        /// </summary>
        public const string FulfillmentModeContextKey = "Merchello:FulfillmentMode";

        /// <summary>
        /// ExtendedData key carrying selected pickup warehouse ID in OrderGroupingContext.
        /// </summary>
        public const string SelectedPickupWarehouseIdContextKey = "Merchello:SelectedPickupWarehouseId";

        /// <summary>
        /// ExtendedData key carrying active store's allowed warehouse IDs (HashSet&lt;Guid&gt;) in OrderGroupingContext.
        /// </summary>
        public const string AllowedWarehouseIdsContextKey = "Merchello:AllowedWarehouseIds";
    }
}
