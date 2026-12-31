namespace Merchello.Tests.Customers;

/// <summary>
/// Everything Merchello stores, and what happens to it when a customer is erased. The tests in
/// <see cref="GdprDataManifestTests"/> compare it with the database model and the source code, so new storage fails them
/// until someone has decided what an erasure does with it and has written that down here.
/// </summary>
internal static class GdprDataManifest
{
    /// <summary>
    /// Text columns that can hold a customer's data, by table. An erasure must leave nothing of the customer in them.
    /// The erasure test must put the customer's address in each of them first, so listing a column here is not enough.
    /// </summary>
    public static readonly Dictionary<string, string> ErasedColumns = new(StringComparer.Ordinal)
    {
        ["merchelloAbandonedCheckouts"] = "CustomerName Email ExtendedData RecoveryToken",
        ["merchelloAuditTrailEntries"] = "ActionDescription ChangesJson EntityReference ExtendedData IpAddress NewValue OldValue UserAgent UserEmail UserName",
        ["merchelloBackInStockSubscriptions"] = "Email LastError NormalizedEmail UnsubscribeNonce",
        ["merchelloBaskets"] = "BillingAddress ClickId CustomerNote CustomPropertiesJson DeliveryInstructions GiftMessage LandingPage LineItems ProtectedExtendedDataJson ReferringSite ShippingAddress UtmCampaign UtmContent UtmMedium UtmSource UtmTerm",
        ["merchelloCustomerAddresses"] = "AddressOne AddressTwo Company Label Name Phone PostalCode TownCity",
        ["merchelloCustomers"] = "Email ExtendedData FirstName LastName Notes Phone TagsJson TaxExemptionNumber",
        ["merchelloCustomerSegmentMembers"] = "Notes",
        ["merchelloCustomerSegments"] = "CriteriaJson Description Name",
        ["merchelloDataSyncIssues"] = "EntityKey Message RawValue SuggestedValue",
        ["merchelloDataSyncMappingPresets"] = "ColumnMappingsJson",
        ["merchelloDataSyncRunRecords"] = "ExternalKey",
        ["merchelloDataSyncRuns"] = "ErrorMessage ErrorReportFilePath InputFileName InputFilePath OptionsJson OutputFileName OutputFilePath RedirectMapFilePath StageMessage SummaryJson",
        ["merchelloDataSyncSessions"] = "ArtifactFilePath CellOverridesJson ColumnMappingsJson DryRunPreviewJson FileHealthJson HeadersJson LastValidationJson OptionsJson OriginalFileName TransformsJson",
        ["merchelloDiscounts"] = "Description Name",
        ["merchelloDownloadLinks"] = "Token",
        ["merchelloDraftOrderLineItems"] = "ExtendedData",
        ["merchelloDraftOrders"] = "BillingAddressOne BillingAddressTwo BillingCompany BillingEmail BillingName BillingPhone BillingPostalCode BillingTownCity CustomerEmail ExtendedData Notes PaymentLinkLandingUrl PaymentLinkToken PaymentLinkUrl PurchaseOrder ShippingAddressOne ShippingAddressTwo ShippingCompany ShippingEmail ShippingName ShippingPhone ShippingPostalCode ShippingTownCity",
        ["merchelloFulfilmentWebhookLogs"] = "Payload",
        ["merchelloGiftCards"] = "ExtendedData PersonalMessage RecipientEmail RecipientName",
        ["merchelloGiftCardTransactions"] = "Description",
        ["merchelloInvoices"] = "BillingAddressOne BillingAddressTwo BillingCompany BillingEmail BillingName BillingPhone BillingPostalCode BillingTownCity CancellationReason ClickId CustomerNote DeliveryInstructions ExtendedData GiftMessage LandingPage Notes PurchaseOrder ReferringSite ShippingAddressOne ShippingAddressTwo ShippingCompany ShippingEmail ShippingName ShippingPhone ShippingPostalCode ShippingTownCity TagsJson UtmCampaign UtmContent UtmMedium UtmSource UtmTerm",
        ["merchelloLineItems"] = "CustomPropertiesJson ExtendedData ProtectedExtendedDataJson",
        ["merchelloMcpActionProposals"] = "ConfirmationPhrase PayloadJson PreviewJson ResultJson Summary Title",
        ["merchelloOrders"] = "CancellationReason CustomPropertiesJson ExtendedData FulfilmentErrorMessage InternalNotes ProtectedExtendedDataJson",
        ["merchelloOutboundDeliveries"] = "EmailBody EmailRecipients EmailSubject ErrorMessage ExtendedData RequestBody ResponseBody",
        ["merchelloPayments"] = "Description DisputeReason FraudResponse RefundReason",
        ["merchelloProductReviews"] = "AuthorEmail AuthorName Body ExtendedData MerchantReply PhotosJson ReviewerLocation Title",
        ["merchelloProtocolIdempotencyRecords"] = "ResponseBody",
        ["merchelloProtocolSessions"] = "StateJson",
        ["merchelloReturnLineItems"] = "CustomerComments",
        ["merchelloReturns"] = "CancellationReason CustomerNotes ExtendedData RejectionReason StaffNotes",
        ["merchelloReviewInvitations"] = "CustomerEmail CustomerName LastError ReminderTokenHash TokenHash",
        ["merchelloSavedPaymentMethods"] = "BillingEmail BillingName ConsentIpAddress DisplayLabel ExtendedData ProviderCustomerId ProviderMethodId",
        ["merchelloShipments"] = "Address ExtendedData LineItems PickedUpBy",
        ["merchelloSubscriptions"] = "CancellationReason ExtendedData ProviderCustomerId ShippingAddress",
        ["merchelloUpsellRules"] = "Description Name"
    };

    private const string Catalogue = "Catalogue data the merchant publishes.";
    private const string Setup = "Shop and provider settings. Contact details in them belong to the merchant or a supplier.";
    private const string Staff = "Sign-ins and keys of staff, apps and assistants. Shoppers never have one.";
    private const string Codes = "Codes, currencies, states and references. They mean nothing without the customer's own fields.";
    private const string RowIsDeleted = "Too short or too plain to identify anyone, and the row is deleted.";

    /// <summary>
    /// Text columns an erasure leaves as they are, with the reason.
    /// </summary>
    public static readonly (string Table, string Columns, string Reason)[] KeptColumns =
    [
        ("merchelloAbandonedCheckouts", "Culture CurrencyCode CurrencySymbol", Codes),
        ("merchelloAuditTrailEntries", "EntityType FieldName ParentEntityType Source", Codes),
        ("merchelloBackInStockSubscriptions", "Culture", RowIsDeleted),
        ("merchelloBaskets", "ConcurrencyStamp Culture Currency CurrencySymbol TaxEstimationReason", RowIsDeleted),
        ("merchelloCommerceApiKeys", "AllowedIpCidrsJson CreatedByUserName Description KeyHash KeyPrefix KeySalt LastUsedIpHash Name PermissionsJson RevokedByUserName", Staff),
        ("merchelloCustomerAddresses", "Country CountryCode CountyState CountyStateCode", RowIsDeleted),
        ("merchelloCustomers", "AnonymizedBy", "The staff member who did the erasure."),
        ("merchelloCustomers", "MarketingConsentSource PreferredCulture", "Set to a fixed value by the erasure."),
        ("merchelloCustomOrderStatuses", "Alias ColorHex Name TriggerEmailTopic TriggerWebhookTopic", Setup),
        ("merchelloDataSyncIssues", "AutoFixCode Code Field", Codes),
        ("merchelloDataSyncMappingPresets", "Name OptionsJson SourceAdapterAlias", "How to read a file. The name is what staff call it."),
        ("merchelloDataSyncRunRecords", "EntityKind", Codes),
        ("merchelloDataSyncRuns", "RequestedByUserId RequestedByUserName SourceAdapterAlias", "The staff member who started it."),
        ("merchelloDataSyncSessions", "DetectedDelimiter DetectedEncoding RequestedByUserId RequestedByUserName SourceAdapterAlias", "The staff member who started it, and the file format."),
        ("merchelloDiscountCouponCodes", "BatchName Code", "The link to the customer is removed. The code stays, so that it cannot be used again."),
        ("merchelloDiscounts", "AllowedChannelsJson AllowedMarketIdsJson BuyXGetYConfigJson Code CurrencyValuesJson EligibilityRulesJson FeedPromotionName FreeShippingConfigJson RuleTreeJson TargetRulesJson TieredConfigJson Timezone", "Offer settings. The customer's ID is taken out of the rules."),
        ("merchelloDocumentTemplates", "Alias Description Name PdfSettingsJson TemplateContent ViewPath", Setup),
        ("merchelloDownloadLinks", "FileName MediaId", RowIsDeleted),
        ("merchelloDraftOrderLineItems", "Name Sku", "What was sold. It is part of the financial record."),
        ("merchelloDraftOrders", "BillingCountry BillingCountryCode BillingCountyStateCode BillingCountyStateName ShippingCountry ShippingCountryCode ShippingCountyStateCode ShippingCountyStateName", "Country and region, needed for tax records."),
        ("merchelloDraftOrders", "CreatedBy CurrencyCode CurrencySymbol DiscountDescription DraftNumber DraftOrder_ShippingName StoreCurrencyCode", "Part of the quote: who made it, its number, and the discount and delivery service."),
        ("merchelloEmailConfigurations", "AttachmentAliases BccExpression BodyContent CcExpression CtaLabelExpression CtaUrlExpression Description ExtendedData FooterCopyExpression FromExpression HeadingExpression Name ReplyToExpression SubjectExpression TemplatePath ToExpression Topic", Setup),
        ("merchelloEmailConfigurationTranslations", "BodyTemplate Culture SubjectExpression TemplatePath", Setup),
        ("merchelloFulfilmentSyncLogs", "ErrorMessage", "The result of a product or stock sync."),
        ("merchelloFulfilmentWebhookLogs", "EventType MessageId", Codes),
        ("merchelloGiftCards", "BatchNumber Code ConcurrencyStamp CurrencyCode PhysicalCardNumber Pin PinHash", "Needed to spend the card, which can belong to someone else."),
        ("merchelloGiftCardTransactions", "PerformedBy TransactionReference", "The staff member or system that did it, and the payment reference."),
        ("merchelloInventoryMovements", "ActorName Reason ReferenceType", "The staff member who changed the stock, and why."),
        ("merchelloInvoices", "BillingCountry BillingCountryCode BillingCountyStateCode BillingCountyStateName ShippingCountry ShippingCountryCode ShippingCountyStateCode ShippingCountyStateName", "Country and region, needed for tax records."),
        ("merchelloInvoices", "CancelledBy Channel Culture CurrencyCode CurrencySymbol InvoiceNumber PricingExchangeRateSource Source StoreCurrencyCode", "The financial record itself."),
        ("merchelloLineItems", "DependantLineItemSku Name Sku", "What was sold. It is part of the financial record."),
        ("merchelloMarketCountries", "CountryCode", Setup),
        ("merchelloMarkets", "Alias CurrencyCode DefaultCulture Name", Setup),
        ("merchelloMcpActionProposals", "ConfirmedByUserName CreatedByUserName CredentialId CredentialKind", "The staff member who proposed or confirmed it."),
        ("merchelloMcpActionProposals", "ErrorCode RequiredPermissionsJson ReviewPath SnapshotHash TargetIdsJson", Codes),
        ("merchelloMcpApiKeys", "KeyHash KeyPrefix LastUsedIpHash Name ScopesJson UserName", Staff),
        ("merchelloMcpOAuthAuthorizationCodes", "ClientId CodeChallenge CodeChallengeMethod CodeHash RedirectUri ScopesJson UserName", Staff),
        ("merchelloMcpOAuthAuthorizeRequests", "ClientId ClientName CodeChallenge CodeChallengeMethod RedirectUri RequestedScopesJson State", Staff),
        ("merchelloMcpOAuthClients", "ClientId ClientName ClientSecretHash RedirectUrisJson RegisteredIpHash TokenEndpointAuthMethod", Staff),
        ("merchelloMcpOAuthGrants", "AccessTokenHash AccessTokenPrefix ClientId ClientName LastUsedIpHash PreviousRefreshTokenHash RefreshTokenHash RevokedReason RotatedRefreshTokenHashesJson ScopesJson UserName", Staff),
        ("merchelloOrders", "FulfilmentProviderReference ShippingProviderKey ShippingServiceCode ShippingServiceName", "The delivery service and its reference. The reference is on the checklist of outside systems to contact."),
        ("merchelloOutboundDeliveries", "EmailFrom EntityType RequestHeaders ResponseHeaders TargetUrl Topic", "The sender, the receiving system and its headers. No shopper values are sent as headers."),
        ("merchelloPayments", "CurrencyCode DisputeStatus IdempotencyKey PaymentMethod PaymentProviderAlias RiskScoreSource SettlementCurrencyCode SettlementExchangeRateSource TransactionId WebhookEventId", "The financial record, and the references that tie it to the gateway."),
        ("merchelloPriceListAssignments", "MemberGroupName", Setup),
        ("merchelloPriceListEntries", "CurrencyCode", Setup),
        ("merchelloPriceLists", "Alias CurrencyCode Name", Setup),
        ("merchelloProductAllowedShippingOptions", "", Catalogue),
        ("merchelloProductBundleComponents", "", Catalogue),
        ("merchelloProductCollections", "Description MetaDescription Name PageTitle RulesJson Slug", Catalogue),
        ("merchelloProductCollectionTranslations", "Culture Name", Catalogue),
        ("merchelloProductExcludedShippingOptions", "", Catalogue),
        ("merchelloProductFeeds", "AutoDiscountConfigJson Channel CountryCode CurrencyCode CustomFieldsJson CustomLabelsJson FilterConfigJson Format LanguageCode LastGenerationError LastSuccessfulProductFeedXml LastSuccessfulPromotionsFeedXml ManualPromotionsJson Name OptionsJson Slug", Catalogue),
        ("merchelloProductFilterGroups", "Name", Catalogue),
        ("merchelloProductFilters", "HexColour Name", Catalogue),
        ("merchelloProductFiltersProducts", "", Catalogue),
        ("merchelloProductFilterTranslations", "Culture Name", Catalogue),
        ("merchelloProductOptionTranslations", "Culture Name", Catalogue),
        ("merchelloProductOptionValueTranslations", "Culture FullName Name", Catalogue),
        ("merchelloProductReviews", "ExternalReviewId MerchantReplyAuthorName SourceProvider VariantSummary", "The product variant, the staff member who replied and where the review came from."),
        ("merchelloProductRootCollections", "", Catalogue),
        ("merchelloProductRoots", "CanonicalUrl DefaultPackageConfigurations Description ElementPropertyData ElementTypeAlias ExtendedData GoogleShoppingFeedCategory MetaDescription OpenGraphImage PageTitle ProductOptions RootImages RootName RootUrl ShoppingFeedBrand ShoppingFeedCondition Vendor ViewAlias", Catalogue),
        ("merchelloProductRootSellingPlanGroups", "", Catalogue),
        ("merchelloProductRootShippingOptions", "", Catalogue),
        ("merchelloProductRootTags", "", Catalogue),
        ("merchelloProductRootTranslations", "Culture Description ElementPropertyDataJson MetaDescription PageTitle RootName RootUrl", Catalogue),
        ("merchelloProductRootWarehouse", "", Catalogue),
        ("merchelloProducts", "Gtin HsCode Images Name PackageConfigurations ShoppingFeedBrand ShoppingFeedColour ShoppingFeedCondition ShoppingFeedDescription ShoppingFeedHeight ShoppingFeedMaterial ShoppingFeedSize ShoppingFeedTitle ShoppingFeedWidth Sku SupplierSku Url VariantOptionsKey", Catalogue),
        ("merchelloProductSyncIssues", "Code Field Handle Message Sku", Catalogue),
        ("merchelloProductSyncRuns", "ErrorMessage InputFileName InputFilePath OptionsJson OutputFileName OutputFilePath RequestedByUserId RequestedByUserName", "A product import or export and the staff member who started it. Product files hold no customers."),
        ("merchelloProductTags", "Name NormalizedName", Catalogue),
        ("merchelloProductTypes", "Alias Name", Catalogue),
        ("merchelloProductUrlHistory", "ChangedBy Culture NewPath PreviousPath ResolvedBy", Catalogue),
        ("merchelloProductWarehouse", "", Catalogue),
        ("merchelloProtocolIdempotencyRecords", "AgentId CompositeKeyHash HttpMethod IdempotencyKey Protocol RequestBodyHash RequestPath ResponseContentType State", "The assistant's own reference for a request. The record expires."),
        ("merchelloProtocolSessions", "AgentId ConcurrencyStamp ProfileUri Protocol SessionType Status", RowIsDeleted),
        ("merchelloProviderConfigurations", "DisplayName LastRatesJson MethodSettingsJson ProviderKey ProviderType SettingsJson", Setup),
        ("merchelloReturnLineItems", "Name Sku", "What was sold. It is part of the financial record."),
        ("merchelloReturnReasons", "Description Name", Setup),
        ("merchelloReturns", "ApprovedBy Carrier ConcurrencyStamp CurrencyCode RmaNumber TrackingNumber", "The staff member who approved it, its number and the parcel number."),
        ("merchelloReviewInvitations", "ExternalReferenceId ProductItemsJson ProviderAlias", "The products and the review service's reference."),
        ("merchelloReviewVotes", "VoterHash", "A salted hash. Once the customer is erased, it leads to an empty record."),
        ("merchelloSavedPaymentMethods", "CardBrand Last4 MethodType ProviderAlias", RowIsDeleted),
        ("merchelloSearchProviderSettings", "ProviderKey SettingsJson", Setup),
        ("merchelloSellingPlanGroups", "Description MerchantCode Name", Catalogue),
        ("merchelloSellingPlans", "BraintreePlanId Description Name PayPalPlanId StripePriceId", Catalogue),
        ("merchelloShipments", "Carrier PickupConfirmedByUser ProviderShipmentId TrackingNumber TrackingUrl", "The carrier's references, needed for claims, and the staff member who handed the order over."),
        ("merchelloShippingOptions", "AllowedDaysOfWeek CalculationMethod DeliveryDatePricingMethod ExcludedRegionsJson Name PostcodeRulesJson ProviderKey ProviderSettings ServiceType ShippingCostsJson ShippingPriceTiersJson ShippingQuantityTiersJson ShippingWeightTiersJson", Setup),
        ("merchelloShippingOptionTranslations", "Culture Name", Setup),
        ("merchelloShippingTaxOverrides", "CountryCode StateOrProvinceCode", Setup),
        ("merchelloSigningKeys", "Algorithm CurveName KeyId PrivateKeyPem PublicKeyX PublicKeyY", Setup),
        ("merchelloStoreDomains", "Culture Hostname PathPrefix", Setup),
        ("merchelloStoreProducts", "", Setup),
        ("merchelloStores", "AbandonedCheckoutJson AllowedUserGroupKeysJson BackInStockJson CheckoutJson DefaultShippingCountry DisplayName EmailJson HomeTaxCountryCode InvoiceNumberPrefix InvoiceNumberTemplate InvoiceRemindersJson McpJson OrderStatusSigningSecret PoliciesJson ReturnsJson ReviewsJson StoreAddress StoreCurrencyCode StoreEmail StoreKey StoreName StorePhone StoreWebsiteUrl UcpJson", Setup),
        ("merchelloStoreWarehouses", "", Setup),
        ("merchelloSubscriptionInvoices", "ProviderInvoiceId", "The gateway's number for the invoice."),
        ("merchelloSubscriptions", "CurrencyCode PaymentProviderAlias PlanName ProviderPlanId ProviderSubscriptionId", "The plan, and the gateway's reference for payments already taken."),
        ("merchelloSuppliers", "Address Code ContactEmail ContactName ContactPhone ExtendedData Name", Setup),
        ("merchelloTaxGroupRates", "CountryCode StateOrProvinceCode", Setup),
        ("merchelloTaxGroups", "Name", Setup),
        ("merchelloUpsellRules", "DisplayStylesJson EligibilityRulesJson Heading Message RecommendationRulesJson Timezone TriggerRulesJson", "Offer settings. The customer's ID is taken out of the rules."),
        ("merchelloUrlRedirects", "CreatedBy Culture CultureKey SourcePath TargetPath", Catalogue),
        ("merchelloWarehouses", "Address AutomationMethod Code ExpectedReadyTimeLabel ExtendedData Name PickupInstructions PickupOperatingHoursJson ProviderConfigsJson ServiceRegionsJson", Setup),
        ("merchelloWebhookSubscriptions", "ApiVersion AuthHeaderName AuthHeaderValue AutoDisabledReason ExtendedData FilterExpression Headers LastErrorMessage Name Secret TargetUrl Topic", Setup)
    ];

    /// <summary>
    /// Columns that point at a customer. "Unlinked" ones are cleared or their row is deleted. The others stay, because
    /// the customer record they point at is empty after an erasure.
    /// </summary>
    public static readonly Dictionary<string, bool> CustomerLinks = new(StringComparer.Ordinal)
    {
        ["merchelloAbandonedCheckouts.CustomerId"] = true,
        ["merchelloBackInStockSubscriptions.CustomerId"] = true,
        ["merchelloBaskets.CustomerId"] = true,
        ["merchelloCustomerAddresses.CustomerId"] = true,
        ["merchelloCustomerSegmentMembers.CustomerId"] = true,
        ["merchelloDiscountCouponCodes.RedeemedByCustomerId"] = true,
        ["merchelloDiscountUsages.CustomerId"] = true,
        ["merchelloDownloadLinks.CustomerId"] = true,
        ["merchelloDraftOrders.CustomerId"] = true,
        ["merchelloGiftCards.IssuedToCustomerId"] = true,
        ["merchelloGiftCards.PurchasedByCustomerId"] = true,
        ["merchelloInvoices.CustomerId"] = false,
        ["merchelloProductReviews.CustomerId"] = true,
        ["merchelloReturns.CustomerId"] = false,
        ["merchelloReviewInvitations.CustomerId"] = true,
        ["merchelloSavedPaymentMethods.CustomerId"] = true,
        ["merchelloSubscriptions.CustomerId"] = false,
        ["merchelloUpsellEvents.CustomerId"] = true
    };

    /// <summary>
    /// Where a data export (DSAR) shows each kind of record, or what it says it leaves out. Every table with an erased
    /// column or a link to a customer must be here.
    /// </summary>
    public static readonly Dictionary<string, string> DsarSources = new(StringComparer.Ordinal)
    {
        ["merchelloAbandonedCheckouts"] = "BasketsAndAbandonedCheckouts.AbandonedCheckouts.Id",
        ["merchelloAuditTrailEntries"] = "AuditTrail.Id",
        ["merchelloBackInStockSubscriptions"] = "BackInStockSubscriptions.Id",
        ["merchelloBaskets"] = "BasketsAndAbandonedCheckouts.ActiveBaskets.Id",
        ["merchelloCustomerAddresses"] = "Addresses.Id",
        ["merchelloCustomers"] = "Profile.Id",
        ["merchelloCustomerSegmentMembers"] = "Segments.SegmentId",
        ["merchelloCustomerSegments"] = "omitted: Discounts, offers and segments that name the customer",
        ["merchelloDataSyncIssues"] = "omitted: Imports and exports",
        ["merchelloDataSyncMappingPresets"] = "omitted: Imports and exports",
        ["merchelloDataSyncRunRecords"] = "omitted: Imports and exports",
        ["merchelloDataSyncRuns"] = "omitted: Imports and exports",
        ["merchelloDataSyncSessions"] = "omitted: Imports and exports",
        ["merchelloDiscountCouponCodes"] = "CouponCodes.Id",
        ["merchelloDiscounts"] = "omitted: Discounts, offers and segments that name the customer",
        ["merchelloDiscountUsages"] = "DiscountUsages.Id",
        ["merchelloDownloadLinks"] = "DigitalDownloads.Id",
        ["merchelloDraftOrderLineItems"] = "ContributedData.draftOrders.lineItems.Name",
        ["merchelloDraftOrders"] = "ContributedData.draftOrders.id",
        ["merchelloFulfilmentWebhookLogs"] = "omitted: Fulfilment webhook messages",
        ["merchelloGiftCards"] = "GiftCards.Id",
        ["merchelloGiftCardTransactions"] = "ContributedData.giftCardTransactions.transactions.id",
        ["merchelloInvoices"] = "InvoicesAndOrders.Id",
        ["merchelloLineItems"] = "InvoicesAndOrders.Orders.LineItems.Id",
        ["merchelloMcpActionProposals"] = "omitted: Proposed changes from AI assistants",
        ["merchelloOrders"] = "InvoicesAndOrders.Orders.Id",
        ["merchelloOutboundDeliveries"] = "OutboundCommunications.Id",
        ["merchelloPayments"] = "InvoicesAndOrders.Payments.Id",
        ["merchelloProductReviews"] = "ContributedData.reviews.Reviews.Id",
        ["merchelloProtocolIdempotencyRecords"] = "omitted: Checkouts by AI agents",
        ["merchelloProtocolSessions"] = "omitted: Checkouts by AI agents",
        ["merchelloReturnLineItems"] = "Returns.LineItems.Id",
        ["merchelloReturns"] = "Returns.Id",
        ["merchelloReviewInvitations"] = "ContributedData.reviews.Invitations.Id",
        ["merchelloSavedPaymentMethods"] = "SavedPaymentMethods.Id",
        ["merchelloShipments"] = "InvoicesAndOrders.Orders.Shipments.Id",
        ["merchelloSubscriptions"] = "Subscriptions.Id",
        ["merchelloUpsellEvents"] = "UpsellEvents.Id",
        ["merchelloUpsellRules"] = "omitted: Discounts, offers and segments that name the customer"
    };

    /// <summary>
    /// ExtendedData keys on invoices, orders, lines and shipments that an erasure removes, whatever they hold.
    /// </summary>
    public const string RemovedKeys =
        "PaymentLink:Url PaymentLink:CreatedBy HeldSubscriptionPaymentMethod SubscriptionSetUp CheckoutPaymentState TaxExemptionNumber CustomPropertiesHash " +
        "Shopify:FinancialStatus Shopify:FulfillmentStatus Shopify:OrderId Shopify:OrderNumber Shopify:RawOutstandingBalance " +
        "Shopify:RawRefundedAmount Shopify:RiskLevel Shopify:Source";

    /// <summary>
    /// ExtendedData keys an erasure keeps, with the reason. The customer's names, addresses and phone numbers are still
    /// taken out of every kept value, so only a value that identifies someone in another way matters here.
    /// </summary>
    public static readonly (string Keys, string Reason)[] KeptKeys =
    [
        ("AddonOptionId AddonSelectionSignature AddonValueId BundleComponentProductId CostAdjustment CustomAddonKey CustomAddonValue " +
         "HeightCm ImageUrl IsAddon LengthCm OptionId OptionValueId ParentBundleLineItemId ParentBundleName ParentBundleSku ParentLineItemId " +
         "ProductRootId ProductRootName ProductTypeId SelectedOptions SkuSuffix VariantName WeightKg WidthCm CollectionIds FilterIds " +
         "DigitalPartIds ExpectedReleaseDateUtc HasDigitalPart IsBackorder IsDigital IsPhysicalProduct IsPreOrder IsSubscription IsTestOrder UseRealSandbox",
            "What was sold, part of the financial record."),
        ("DigitalDeliveryMethod DigitalFileIds DownloadLinkExpiryDays MaxDownloadsPerLink Shopify:Collection Shopify:Handle " +
         "Shopify:ProductCategory Shopify:RequiresShipping Shopify:Tags Shopify:Type Shopify:Vendor " +
         "Merchello:AddonOptionsJson Merchello:OptionTypeMapJson Merchello:RootExtendedDataJson Stripe:PriceId PayPal:PlanId Braintree:PlanId",
            "Product settings. On an invoice, every key that starts with Shopify: is removed."),
        ("AssignedToCustomerByStaff PlacedWithOtherAddress PlacedWithoutAccount",
            "How the order was matched to its customer. Says nothing about who placed it."),
        ("AdjustedOrderShippingCost AppliedPriceAdjustments ApplyAfterTax DiscountCategory DiscountCode DiscountEnteredAmount DiscountEnteredIncludesTax DiscountId DiscountName DiscountValue " +
         "DiscountValueType EffectiveShippingTaxRate FrozenPriceFromQuantity HomeTaxRates IsNonTaxReducingDiscount IsTaxExempt LinePricesIncludeTax MerchelloAutoAddedByUpsellRule MerchelloAutoAddedForProduct MerchelloUpsellImpressions " +
         "PaymentFeeMethodAlias PaymentFeeProviderAlias PostTaxAdjustmentsAmount PresentmentPriceOverrideCurrency PriceAdjusterAlias " +
         "PromotionalDiscountValue PromotionalDiscountValueType RawOrderShippingCost Reason ReplacedHomeTaxRate ShippingPricesIncludeTax ShippingPricesIncludeTaxOverride " +
         "CheckoutBasketHash DeclinedAutoAdds RecoveredItems TaxGroupId TaxGroupName VisibleToCustomer TaxableShippingDiscountAmount DiscountRewardType IsGoogleAutoDiscount GoogleAutoDiscountOfferId GoogleAutoDiscountTerms " +
         "GoogleAutoDiscountCode Shopify:LineitemDiscount Shopify:LineitemFulfillmentStatus " +
         "CostInStoreCurrency QuoteBasis TaxRateSource TypedTaxRate",
            "How the price was worked out, part of the financial record."),
        ("TaxEstimationReason TaxIsEstimated TaxProviderAlias TaxProviderAmendmentSequence TaxProviderAmendmentVoidedTransactionId TaxProviderCommittedAmounts TaxProviderCommittedAtUtc TaxProviderCommittedFingerprint " +
         "TaxFiledByPaymentGateway TaxProviderCoveredTotal TaxProviderDidNotCalculate TaxProviderNetShipping TaxProviderNotRecorded TaxProviderOpenRequest TaxProviderPaidInPart TaxProviderReconciliationRequired TaxProviderRecordedTransactionId TaxProviderRefundedPaymentIds TaxProviderRetryAttempts TaxProviderRetryAtUtc TaxProviderReturnedTotal " +
         "TaxProviderShippingTax TaxProviderTotalTax TaxProviderTransactionId TaxProviderVoidedAtUtc taxCode taxjar:exemption_type",
            "The tax record. The fingerprint is made of amounts and the tax provider's reference only. An open request has amounts, references and the names of the goods."),
        ("AcceptedWithoutPayment CancelledAuthorizations CancelledByExpirationJob CheckoutPaymentMethodAlias CheckoutPaymentProviderAlias DraftOrderId DraftOrderNumber InvoiceReminder:LastOverdueSent " +
         "InvoiceReminder:LastSent InvoiceReminder:OverdueCount LastPaymentFailure LatePaymentAfterExpiration LatePaymentHold LatePaymentReceivedUtc " +
         "LatePaymentUnreservedStock Merchello:PaidBeforeEdit Merchello:PendingCaptures Merchello:ProcessedDisputeEvents Merchello:ProcessedFailureWebhooks Merchello:Unfinished:Announcements Merchello:Unfinished:GiftCards Merchello:Unfinished:Payment Merchello:Unfinished:Renewal Merchello:Unfinished:Submission Merchello:Unfinished:UcpOrderEvent NotificationsPublished PaymentAccounts PaymentAttempts PaymentCaptureAttempts PaymentGatewayReferences PaymentLink:Amount PaymentLink:CreatedAt PaymentLink:Currency " +
         "PaymentLink:ProviderAlias PaymentLink:ProviderDisplayName PaymentLink:ProviderId PaymentLink:StillLive PaymentSessions PendingGiftCardCoverage PendingPaymentInitiatedUtc " +
         "PendingPaymentProviderAlias PendingPaymentTransactionId ProviderInvoiceId TestModePayments UcpAgentId UcpProtocol",
            "Payment progress: amounts, dates and gateway references. Needed to settle or refund a payment."),
        ("PaymentRefundAttempts", "Refunds without a clear answer, and how earlier ones ended. Amounts, dates, payment ids and the key of the staff member who started it stay, so nothing is refunded twice and refund limits hold. The reason that staff typed is removed."),
        ("Merchello:ReturnRefundPlan", "On a return. Amounts, dates and payment ids stay, to finish an open refund. The reason that staff typed is removed."),
        ("Merchello:StoreCreditTaxReturn", "On a return that was settled with store credit: the tax provider has to know. No personal data."),
        ("PostPurchaseEarlyChargeFailures PostPurchaseEligible PostPurchaseNeedsReview PostPurchaseOriginalOrderStatus PostPurchasePendingCharge " +
         "PostPurchasePendingVaultProvider PostPurchaseProviderAlias PostPurchaseSavedMethodId PostPurchaseWindowEndsUtc PostPurchaseWindowStartUtc",
            "Post-purchase offer progress. The saved method it points at is deleted. A pending charge is needed to settle the payment."),
        ("DeliveryMethod FileName RemotePath ShipBobCreatedAt ShipBobOrderNumber ShipBobReferenceId ShipBobStatus Fulfilment:ErrorCode Fulfilment:EveryAttemptRefused Fulfilment:SubmissionUnclear " +
         "Fulfilment:ExplodedBundleComponents Fulfilment:ProviderShipmentId Fulfilment:ProviderStatus Fulfilment:StatusAllocatedQuantities " +
         "Fulfilment:StatusUpdatedAt Fulfilment:BundleContents Fulfilment:CancelledByProvider Fulfilment:ParcelGoods Fulfilment:ReleasedQuantities Fulfilment:SeenBeforeSent Fulfilment:SubmissionAttempt Fulfilment:NotSent Fulfilment:WaitingForEnabledProvider Merchello:UnallocatedLineItemIds",
            "Delivery progress and the warehouse's references."),
        ("DataSync:ExternalFulfillmentId DataSync:HistoricalExchangeRate DataSync:LastSyncRunId DataSync:RunId DataSync:SourceShopCurrency",
            "Where an imported order came from. The import's own records are cleared."),
        ("Fulfilment:SupplierDirect:Profile SupplierCode SupplierContactEmail SupplierDirect:DeliveryMethod SupplierDirect:FtpHost SupplierDirect:FtpPassword " +
         "SupplierDirect:FtpPort SupplierDirect:FtpRemotePath SupplierDirect:FtpUsername SupplierDirect:OrderEmail SupplierDirect:SftpHostFingerprint " +
         "SupplierEmail SupplierId SupplierName WarehouseId WarehouseName",
            "Belongs to a supplier or a warehouse, not to a customer."),
        ("AccountActivation:ActivatedAtUtc AccountActivation:InviteExpiresAtUtc AccountActivation:InviteSentAtUtc AccountActivation:NonceHash " +
         "DataSync:AutoCreatedFromOrder DataSync:SynthesizedEmail MergedFromCustomerIds MergedFromEmails Shopify:AcceptsSmsMarketing " +
         "Shopify:AcceptsWhatsAppMarketing Shopify:CustomerId",
            "On the customer record, whose ExtendedData is emptied."),
        ("BillingAddressJson ShippingAddressJson LineItemsSnapshotJson", "On an abandoned checkout, whose ExtendedData is emptied."),
        ("ApprovalRedirectUrl SubscriptionInitialLineItemId SubscriptionLastPaymentFailedAtUtc SubscriptionLastPaymentFailureReason " +
         "SubscriptionPaymentFailureCount SubscriptionPendingQuantity SubscriptionPendingRenewalChange SubscriptionReplacedRenewalTerms SubscriptionWithdrawnRenewalChanges SubscriptionCheckedUnitAmount SubscriptionShippingCost SubscriptionShippingOptionId SubscriptionShippingProviderKey " +
         "SubscriptionShippingServiceCode SubscriptionShippingServiceName SubscriptionTaxIncludedInRenewal SubscriptionWarehouseId",
            "On a subscription, whose ExtendedData is emptied."),
        ("SubscriptionBillingInterval SubscriptionBillingIntervalCount SubscriptionIsZeroUpfrontTrial SubscriptionRecurringPresentmentUnitAmount " +
         "SubscriptionRecurringUnitAmount SubscriptionSellingPlanDiscountType SubscriptionSellingPlanDiscountValue SubscriptionSellingPlanId " +
         "SubscriptionSellingPlanName SubscriptionTrialDays SubscriptionStripePriceId SubscriptionPayPalPlanId SubscriptionBraintreePlanId SubscriptionRenewalShipping",
            "The plan that was sold, on the order line. The delivery terms hold amounts, tax rates, and a country and region."),
        ("DecidedRefunds ExpiryWarningSentUtc SuspendedByDisputes _TransientPin _TransientReturnId", "On a gift card, whose ExtendedData is emptied. The last two are never saved."),
        ("Merchello:AllowedWarehouseIds Merchello:FulfillmentMode Merchello:SelectedPickupWarehouseId", "Passed along while delivery options are worked out, never saved."),
        ("bin country email fingerprint funding payerId sourceDescription uniqueNumberIdentifier username venmoUserId " +
         "merchello:storeScopeStamped merchello:supersededProviderMethodIds",
            "On a saved payment method. The row is deleted."),
        ("allowEmptyBody attachmentNames attachments bcc cc isPlainText listUnsubscribeUrl replyTo requireAttachments",
            "On an email that was sent. The ones that can hold an address or a link are removed."),
        ("actionKind addressesDeleted affectedCount amount authMethod authType autoFixCode captureStatus channel clientName consecutiveFailures consentSource " +
         "credentialId credentialKind currencyCode deleteLinkedMemberRequested downloadLinksDeleted entityType error errorCount expiresAtUtc expiresUtc " +
         "fulfillmentType includeInternalNotes includeOperationalLogs invoicesPreservedAndScrubbed invoicesTransferred isActive latencyMs memberKey mode name " +
         "newAcceptsMarketing newKeyPrefix newOptInLevel newQuantity outboundDeliveriesScrubbed overrideCount parentPaymentId permissions previousAcceptsMarketing " +
         "previousKeyPrefix previousOptInLevel previousQuantity providerAlias rateLimitPerMinute reSignedDownloadLinks reason redirectUriCount refundAmount " +
         "savedPaymentMethodsRevoked scopes sessionId sourceCustomerId status storeScope succeeded targetCustomerId targetUrl threshold toolName topic total " +
         "totalRows transactionId warehouseId",
            "On an audit trail entry. Entries about the customer are emptied, the customer's details are taken out of the others.")
    ];

    /// <summary>
    /// Code that writes ExtendedData keys the compiler does not know, as "file: key". Each was read, and copies keys that
    /// are listed above unless it says otherwise.
    /// </summary>
    public static readonly (string Write, string Reason)[] UnknownKeys =
    [
        ("Merchello.Core/Accounting/Extensions/LineItemTaxBasisExtensions.cs: key", "Copies the entered discount amount and its tax basis, both listed under how the price was worked out."),
        ("Merchello.Core/Accounting/Services/InvoiceService.cs: key", "Copies the values a payment session brings along."),
        ("Merchello.Core/Accounting/Services/InvoiceService.cs: kv.Key", "Copies from the draft of the same invoice."),
        ("Merchello.Core/Accounting/Services/LineItemService.cs: extendedDataEntry.Key", "Copies from another line of the same basket."),
        ("Merchello.Core/Accounting/Services/LineItemService.cs: kvp.Key", "Copies from the discount that is added to the basket."),
        ("Merchello.Core/Auditing/Factories/AuditTrailEntryFactory.cs: key", "Copies the details of an audit entry, without secrets."),
        ("Merchello.Core/Auditing/Factories/AuditTrailEntryFactory.cs: k", "Copies the details of an audit entry, without secrets."),
        ("Merchello.Core/Customers/Services/CustomerMergeService.cs: kvp.Key", "Copies between two customer records, whose ExtendedData is emptied."),
        ("Merchello.Core/Customers/Services/OrderPlacedWithoutAccount.cs: key", "Copies the marks of an order to its renewal, all listed under the invoice."),
        ("Merchello.Core/Customers/Services/CustomerPrivacyService.cs: kvp.Key", "The erasure itself, and the copy for a data export."),
        ("Merchello.Core/Customers/Services/PersonalDataEraser.cs: EraseName(name, erased.ContainsKey)", "The erasure itself. Keeps the keys, without the customer's email address or full name when one is in them."),
        ("Merchello.Core/DraftOrders/Helpers/DraftLineFacts.cs: key", "Copies where the tax rate of a quote line comes from, both keys listed under how the price was worked out."),
        ("Merchello.Core/Fulfilment/Services/FulfilmentService.cs: $\"Fulfilment:{kvp.Key}\"", "Copies what a warehouse or supplier answered. The keys are listed under delivery progress."),
        ("Merchello.Core/Fulfilment/Services/FulfilmentService.cs: kvp.Key", "Copies the supplier settings into a request. Not saved."),
        ("Merchello.Core/Mcp/Security/McpAuditService.cs: key", "Copies the details of an audit entry, without secrets."),
        ("Merchello.Core/Payments/Services/SavedPaymentMethodService.cs: key", "Copies between saved payment methods. The row is deleted."),
        ("Merchello.Core/Payments/Services/PaymentService.cs: pendingCaptureKey", "The gateway reference of a capture, inside Merchello:PendingCaptures."),
        ("Merchello.Core/Products/Services/ProductCatalogOpsService.cs: key", "Copies a product."),
        ("Merchello.Core/Products/Services/ProductSavingGraphSync.cs: key", "Copies product extended data changes made by a ProductSavingNotification handler. Catalogue data, holds no customers."),
        ("Merchello.Core/Products/Services/ProductSavingGraphSync.cs: k", "Copies product extended data changes made by a ProductSavingNotification handler. Catalogue data, holds no customers."),
        ("Merchello.Core/ProductSync/Services/ProductSyncService.cs: key", "Product columns that an import file changed. The keys are listed under product settings."),
        ("Merchello.Core/DataSync/Services/Processors/ProductExtendedReader.cs: key", "The extended data column of a product import file."),
        ("Merchello.Core/DataSync/Services/Processors/ProductDataSyncProcessor.cs: $\"Shopify:Metafield:{kvp.Key}\"", "Extra columns of a product import file."),
        ("Merchello.Core/DataSync/Services/Processors/CustomerDataSyncProcessor.cs: key", "Customer columns that an import file changed. On the customer record, whose ExtendedData is emptied."),
        ("Merchello.Core/DataSync/Services/Processors/ProductDataSyncProcessor.cs: key", "Product columns that an import file changed. The keys are listed under product settings."),
        ("Merchello.Core/DataSync/Services/Processors/ProductImportReader.cs: key", "Extra columns of a product import file."),
        ("Merchello.Core/Subscriptions/Extensions/SubscriptionRenewalExtensions.cs: key", "Puts the delivery details a renewal was paid for, all listed under the subscription, on a copy that is not saved."),
        ("Merchello.Core/Subscriptions/Services/SubscriptionService.cs: key", "Copies between two forms of the same subscription, whose ExtendedData is emptied."),
        ("Merchello/Controllers/AuditTrailApiController.cs: key", "Hides secrets in what the backoffice shows. Not saved."),
        ("Merchello/Controllers/AuditTrailApiController.cs: k", "Hides secrets in what the backoffice shows. Not saved."),
        ("Merchello/Controllers/OrdersApiController.cs: request.Alias", "A field that the shop's own backoffice code adds to an order. Only the customer's details are taken out of it. The documentation tells developers to clear anything else themselves."),
        ("Merchello/Services/CheckoutExpressPaymentService.cs: key", "CheckoutPaymentProviderAlias and CheckoutPaymentMethodAlias."),
        ("Merchello/Services/OrdersDtoMapper.cs: kvp.Key", "Copies into what the backoffice shows. Not saved.")
    ];

    /// <summary>
    /// Source files that write to disk, with what happens to the files they write.
    /// </summary>
    public static readonly (string File, string Reason)[] FileStores =
    [
        ("Merchello.Core/Checkout/Services/CustomLineItemFileService.cs", "Files shoppers upload for a personalised product. Erasure and deletion delete the ones their orders and baskets name."),
        ("Merchello.Core/DataSync/Services/DataSyncArtifactService.cs", "Import and export files. Erasure and deletion delete every file that holds the customer. The rest go after the retention period."),
        ("Merchello.Core/Email/Services/EmailAttachmentStorageService.cs", "Email attachments. Erasure and deletion delete the folder of every email to or about the customer."),
        ("Merchello.Core/Reviews/Services/ReviewPhotoService.cs", "Review photos. Erasure deletes the photos of the customer's reviews."),
        ("Merchello.Core/Reviews/Services/ImportedReviewPhotoService.cs", "Photos of an import of reviews, in the media library. Erasure and deletion delete the photos of the customer's reviews."),
        ("Merchello.Core/ProductFeeds/Services/ProductFeedService.cs", "Product feeds. They hold no customers."),
        ("Merchello/Controllers/ProductFeedsPublicController.cs", "Compressed product feeds. They hold no customers."),
        ("Merchello.Core/ProductSync/Services/ProductSyncArtifactService.cs", "Product import and export files. They hold no customers."),
        ("Merchello.Core/Fulfilment/Providers/SupplierDirect/Transport/SftpRemoteFiles.cs", "Orders sent to a supplier's own server. The erasure result lists the supplier's reference to follow up."),
        ("Merchello/Email/Services/MerchelloHeaderAwareEmailSender.cs", "Emails for a mail server or a developer to pick up. The host chooses the folder and owns the files, so an erasure does not reach them."),
        ("Merchello.uSync/Services/MerchelloUSyncService.cs", "Shop settings for source control. They hold no customers.")
    ];
}
