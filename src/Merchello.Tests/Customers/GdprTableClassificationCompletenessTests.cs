using System.Globalization;
using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// S14-05: Reflection completeness guardrail ensuring EVERY DbSet&lt;T&gt; on <see cref="MerchelloDbContext"/>
/// (all 86 tables) is explicitly classified for GDPR right-to-erasure compliance, preventing new
/// PII-bearing tables from shipping unaudited.
/// </summary>
[Collection("Integration Tests")]
public class GdprTableClassificationCompletenessTests
{
    private readonly ServiceTestFixture _fixture;

    public GdprTableClassificationCompletenessTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    /// <summary>
    /// Tables containing customer PII that <c>CustomerPrivacyService.EraseCustomerAsync</c> hard-deletes
    /// or scrubs in place (including financial records preserved with zero PII).
    /// </summary>
    private static readonly HashSet<string> PiiErasedOrScrubbedTables = new(StringComparer.Ordinal)
    {
        nameof(MerchelloDbContext.Customers),
        nameof(MerchelloDbContext.CustomerSegmentMembers),
        nameof(MerchelloDbContext.CustomerAddresses),
        nameof(MerchelloDbContext.Baskets),
        nameof(MerchelloDbContext.AbandonedCheckouts),
        nameof(MerchelloDbContext.Invoices),
        nameof(MerchelloDbContext.LineItems),
        nameof(MerchelloDbContext.Orders),
        nameof(MerchelloDbContext.Payments),
        nameof(MerchelloDbContext.Shipments),
        nameof(MerchelloDbContext.SavedPaymentMethods),
        nameof(MerchelloDbContext.Discounts),
        nameof(MerchelloDbContext.DiscountUsages),
        nameof(MerchelloDbContext.DiscountCouponCodes),
        nameof(MerchelloDbContext.DraftOrders),
        nameof(MerchelloDbContext.DraftOrderLineItems),
        nameof(MerchelloDbContext.UpsellRules),
        nameof(MerchelloDbContext.UpsellEvents),
        nameof(MerchelloDbContext.OutboundDeliveries),
        nameof(MerchelloDbContext.DownloadLinks),
        nameof(MerchelloDbContext.ProtocolSessions),
        nameof(MerchelloDbContext.ProtocolIdempotencyRecords),
        nameof(MerchelloDbContext.AuditTrailEntries),
        nameof(MerchelloDbContext.GiftCards),
        nameof(MerchelloDbContext.GiftCardTransactions),
        nameof(MerchelloDbContext.Returns),
        nameof(MerchelloDbContext.ReturnLineItems),
        nameof(MerchelloDbContext.Subscriptions),
        nameof(MerchelloDbContext.FulfilmentWebhookLogs),
        nameof(MerchelloDbContext.DataSyncSessions),
        nameof(MerchelloDbContext.DataSyncRuns),
        nameof(MerchelloDbContext.DataSyncIssues),
        nameof(MerchelloDbContext.DataSyncRunRecords),
        nameof(MerchelloDbContext.McpActionProposals),
        nameof(MerchelloDbContext.ProductReviews),
        nameof(MerchelloDbContext.ReviewInvitations),
        nameof(MerchelloDbContext.BackInStockSubscriptions)
    };

    /// <summary>
    /// Tables verified to hold exclusively catalog, store configuration, localization, provider/OAuth
    /// metadata, or non-PII relational links (no customer PII columns).
    /// </summary>
    private static readonly HashSet<string> NonCustomerPiiTables = new(StringComparer.Ordinal)
    {
        nameof(MerchelloDbContext.RootProducts),
        nameof(MerchelloDbContext.Products),
        nameof(MerchelloDbContext.ProductTags),
        nameof(MerchelloDbContext.ProductRootTags),
        nameof(MerchelloDbContext.ProductCollections),
        nameof(MerchelloDbContext.ProductRootCollections),
        nameof(MerchelloDbContext.ProductFilters),
        nameof(MerchelloDbContext.ProductFilterGroups),
        nameof(MerchelloDbContext.ProductTypes),
        nameof(MerchelloDbContext.ProductWarehouses),
        nameof(MerchelloDbContext.InventoryMovements),
        nameof(MerchelloDbContext.ProductRootWarehouses),
        nameof(MerchelloDbContext.ProductFeeds),
        nameof(MerchelloDbContext.ProductSyncRuns),
        nameof(MerchelloDbContext.ProductSyncIssues),
        nameof(MerchelloDbContext.DataSyncMappingPresets),
        nameof(MerchelloDbContext.CustomerSegments),
        nameof(MerchelloDbContext.Suppliers),
        nameof(MerchelloDbContext.Warehouses),
        nameof(MerchelloDbContext.CustomOrderStatuses),
        nameof(MerchelloDbContext.DocumentTemplates),
        nameof(MerchelloDbContext.TaxGroups),
        nameof(MerchelloDbContext.TaxGroupRates),
        nameof(MerchelloDbContext.ShippingTaxOverrides),
        nameof(MerchelloDbContext.ShippingOptions),
        nameof(MerchelloDbContext.ProviderConfigurations),
        nameof(MerchelloDbContext.FulfilmentSyncLogs),
        nameof(MerchelloDbContext.WebhookSubscriptions),
        nameof(MerchelloDbContext.EmailConfigurations),
        nameof(MerchelloDbContext.SigningKeys),
        nameof(MerchelloDbContext.SearchProviderSettings),
        nameof(MerchelloDbContext.MerchelloStores),
        nameof(MerchelloDbContext.MerchelloStoreDomains),
        nameof(MerchelloDbContext.MerchelloStoreProducts),
        nameof(MerchelloDbContext.MerchelloStoreWarehouses),
        nameof(MerchelloDbContext.Markets),
        nameof(MerchelloDbContext.MarketCountries),
        nameof(MerchelloDbContext.PriceLists),
        nameof(MerchelloDbContext.PriceListEntries),
        nameof(MerchelloDbContext.PriceListAssignments),
        nameof(MerchelloDbContext.ProductRootTranslations),
        nameof(MerchelloDbContext.ProductOptionTranslations),
        nameof(MerchelloDbContext.ProductOptionValueTranslations),
        nameof(MerchelloDbContext.ProductCollectionTranslations),
        nameof(MerchelloDbContext.ProductFilterTranslations),
        nameof(MerchelloDbContext.ShippingOptionTranslations),
        nameof(MerchelloDbContext.EmailConfigurationTranslations),
        nameof(MerchelloDbContext.ReturnReasons),
        nameof(MerchelloDbContext.SubscriptionInvoices),
        nameof(MerchelloDbContext.SellingPlanGroups),
        nameof(MerchelloDbContext.SellingPlans),
        nameof(MerchelloDbContext.ProductRootSellingPlanGroups),
        nameof(MerchelloDbContext.ProductBundleComponents),
        nameof(MerchelloDbContext.McpOAuthClients),
        nameof(MerchelloDbContext.McpOAuthAuthorizeRequests),
        nameof(MerchelloDbContext.McpOAuthAuthorizationCodes),
        nameof(MerchelloDbContext.McpOAuthGrants),
        nameof(MerchelloDbContext.McpApiKeys),
        nameof(MerchelloDbContext.CommerceApiKeys),
        nameof(MerchelloDbContext.ReviewVotes),
        nameof(MerchelloDbContext.UrlRedirects),
        nameof(MerchelloDbContext.ProductUrlHistories),

        // Mapped without a DbSet: provider settings and many-to-many join entities (catalog/configuration only)
        "AddressLookupProviderSetting",
        "ExchangeRateProviderSetting",
        "FulfilmentProviderConfiguration",
        "PaymentProviderSetting",
        "ReviewProviderSetting",
        "ShippingProviderConfiguration",
        "TaxProviderSetting",
        "ProductShippingOption",
        "ProductShippingOption1",
        "merchelloProductFiltersProducts",
        "merchelloProductRootShippingOptions"
    };

    [Fact]
    public void S14_05_AllMerchelloDbContextTables_AreExplicitlyClassifiedForGdprCompliance()
    {
        // Every mapped entity type (not only those exposed as a DbSet) must be classified
        using var db = _fixture.CreateDbContext();
        var dbSetNames = GetTableKeys(db).Keys.ToHashSet(StringComparer.Ordinal);

        dbSetNames.Count.ShouldBeGreaterThanOrEqualTo(86);

        var overlap = PiiErasedOrScrubbedTables.Intersect(NonCustomerPiiTables, StringComparer.Ordinal).ToList();
        overlap.ShouldBeEmpty($"Tables must not appear in both PII and Non-PII registries: {string.Join(", ", overlap)}");

        var classified = PiiErasedOrScrubbedTables.Union(NonCustomerPiiTables, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var unclassified = dbSetNames.Except(classified, StringComparer.Ordinal).OrderBy(x => x).ToList();
        unclassified.ShouldBeEmpty(
            $"New entity type(s) mapped by MerchelloDbContext must be audited for GDPR erasure and added to GdprTableClassificationCompletenessTests: {string.Join(", ", unclassified)}");

        var stale = classified.Except(dbSetNames, StringComparer.Ordinal).OrderBy(x => x).ToList();
        stale.ShouldBeEmpty(
            $"Stale entries no longer mapped by MerchelloDbContext should be removed from GDPR manifest: {string.Join(", ", stale)}");
    }

    [Fact]
    public async Task S14_05_EraseCustomerAsync_ScrubsGiftCardTransactionDescriptionsAndLineItemExtendedDataPii()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("gdpr-manifest-subject@example.test", "Evelyn", "Vance");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 100m, customer);
        var order = dataBuilder.CreateOrder(invoice);
        var line = new LineItem
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            OrderId = order.Id,
            Name = "Engraved Watch",
            Sku = "WATCH-1",
            Quantity = 1,
            Amount = 100m,
            LineItemType = LineItemType.Product,
            ExtendedData = new Dictionary<string, object>
            {
                ["EngravingNote"] = "For Evelyn Vance (gdpr-manifest-subject@example.test)",
                ["GiftCardRecipientEmail"] = "gdpr-manifest-subject@example.test"
            }
        };
        order.LineItems!.Add(line);
        await dataBuilder.SaveChangesAsync();

        var giftCardService = _fixture.GetService<IGiftCardService>();
        var createdCard = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            CardType = GiftCardType.Digital,
            IsReloadable = true,
            ActivateImmediately = true,
            PurchasedByCustomerId = customer.Id,
            IssuedToCustomerId = customer.Id,
            RecipientEmail = customer.Email,
            RecipientName = "Evelyn Vance",
            PersonalMessage = "Happy birthday Evelyn!",
            PerformedBy = "Staff"
        });
        createdCard.Success.ShouldBeTrue();

        var reloadRes = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = createdCard.ResultObject!.Id,
            Amount = 25m,
            Description = "Reload requested by gdpr-manifest-subject@example.test (Evelyn Vance)",
            PerformedBy = "Staff"
        });
        reloadRes.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ActorUserEmail = "dpo@example.test",
            Reason = "GDPR Art. 17",
            AllowEraseWithOpenOrders = true
        });
        eraseRes.Success.ShouldBeTrue(eraseRes.Messages.FirstOrDefault()?.Message);

        await using var verifyDb = _fixture.CreateDbContext();
        var scrubbedLine = await verifyDb.LineItems.AsNoTracking().SingleAsync(l => l.Id == line.Id);
        scrubbedLine.ExtendedData.ContainsKey("GiftCardRecipientEmail").ShouldBeFalse();
        foreach (var val in scrubbedLine.ExtendedData.Values)
        {
            var str = val?.ToString() ?? string.Empty;
            str.ShouldNotContain("gdpr-manifest-subject@example.test", Case.Insensitive);
            str.ShouldNotContain("Evelyn Vance", Case.Insensitive);
        }

        var scrubbedTxns = await verifyDb.GiftCardTransactions
            .AsNoTracking()
            .Where(t => t.GiftCardId == createdCard.ResultObject!.Id)
            .ToListAsync();
        scrubbedTxns.ShouldNotBeEmpty();
        scrubbedTxns.ShouldAllBe(t =>
            t.Description == null ||
            !t.Description.Contains("gdpr-manifest-subject@example.test", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every string/JSON column of every PII-classified table, as reviewed against <c>EraseCustomerAsync</c>
    /// (scrubbed, nulled, token-redacted or deliberately kept because it holds no customer PII). Owned and complex
    /// type members are listed as <c>Navigation.Member</c>. A new column fails
    /// <see cref="S14_05_EveryStringColumnOfAPiiTable_IsReviewedForErasure"/> until it is reviewed and added here.
    /// </summary>
    private static readonly Dictionary<string, string> PiiTableReviewedStringColumns = new(StringComparer.Ordinal)
    {
        ["AbandonedCheckouts"] = "Culture CurrencyCode CurrencySymbol CustomerName Email ExtendedData RecoveryToken",
        ["AuditTrailEntries"] = "ActionDescription ChangesJson EntityReference EntityType ExtendedData FieldName IpAddress NewValue OldValue ParentEntityType Source UserAgent UserEmail UserName",
        ["BackInStockSubscriptions"] = "Culture Email LastError NormalizedEmail UnsubscribeNonce",
        ["Baskets"] = "BillingAddress ClickId ConcurrencyStamp Culture Currency CurrencySymbol CustomPropertiesJson CustomerNote DeliveryInstructions GiftMessage LandingPage LineItems ProtectedExtendedDataJson ReferringSite ShippingAddress TaxEstimationReason UtmCampaign UtmContent UtmMedium UtmSource UtmTerm",
        ["CustomerAddresses"] = "AddressOne AddressTwo Company Country CountryCode CountyState CountyStateCode Label Name Phone PostalCode TownCity",
        ["CustomerSegmentMembers"] = "Notes",
        ["Customers"] = "AnonymizedBy Email ExtendedData FirstName LastName MarketingConsentSource Notes Phone PreferredCulture TagsJson TaxExemptionNumber",
        ["DataSyncIssues"] = "AutoFixCode Code EntityKey Field Message RawValue SuggestedValue",
        ["DataSyncRunRecords"] = "EntityKind ExternalKey",
        ["DataSyncRuns"] = "ErrorMessage ErrorReportFilePath InputFileName InputFilePath OptionsJson OutputFileName OutputFilePath RedirectMapFilePath RequestedByUserId RequestedByUserName SourceAdapterAlias StageMessage SummaryJson",
        ["DataSyncSessions"] = "ArtifactFilePath CellOverridesJson ColumnMappingsJson DetectedDelimiter DetectedEncoding DryRunPreviewJson FileHealthJson HeadersJson LastValidationJson OptionsJson OriginalFileName RequestedByUserId RequestedByUserName SourceAdapterAlias TransformsJson",
        ["DiscountCouponCodes"] = "BatchName Code",
        ["Discounts"] = "AllowedChannelsJson AllowedMarketIdsJson BuyXGetYConfigJson Code CurrencyValuesJson Description EligibilityRulesJson FeedPromotionName FreeShippingConfigJson Name RuleTreeJson TargetRulesJson TieredConfigJson Timezone",
        ["DownloadLinks"] = "FileName MediaId Token",
        ["DraftOrderLineItems"] = "ExtendedData Name Sku",
        ["DraftOrders"] = "BillingAddress.AddressOne BillingAddress.AddressTwo BillingAddress.Company BillingAddress.Country BillingAddress.CountryCode BillingAddress.CountyState.Name BillingAddress.CountyState.RegionCode BillingAddress.Email BillingAddress.Name BillingAddress.Phone BillingAddress.PostalCode BillingAddress.TownCity CreatedBy CurrencyCode CurrencySymbol CustomerEmail DiscountDescription DraftNumber ExtendedData Notes PaymentLinkLandingUrl PaymentLinkToken PaymentLinkUrl PurchaseOrder ShippingAddress.AddressOne ShippingAddress.AddressTwo ShippingAddress.Company ShippingAddress.Country ShippingAddress.CountryCode ShippingAddress.CountyState.Name ShippingAddress.CountyState.RegionCode ShippingAddress.Email ShippingAddress.Name ShippingAddress.Phone ShippingAddress.PostalCode ShippingAddress.TownCity ShippingName StoreCurrencyCode",
        ["FulfilmentWebhookLogs"] = "EventType MessageId Payload",
        ["GiftCardTransactions"] = "Description PerformedBy TransactionReference",
        ["GiftCards"] = "BatchNumber Code ConcurrencyStamp CurrencyCode ExtendedData PersonalMessage PhysicalCardNumber Pin PinHash RecipientEmail RecipientName",
        ["Invoices"] = "BillingAddress.AddressOne BillingAddress.AddressTwo BillingAddress.Company BillingAddress.Country BillingAddress.CountryCode BillingAddress.CountyState.Name BillingAddress.CountyState.RegionCode BillingAddress.Email BillingAddress.Name BillingAddress.Phone BillingAddress.PostalCode BillingAddress.TownCity CancellationReason CancelledBy Channel ClickId Culture CurrencyCode CurrencySymbol CustomerNote DeliveryInstructions ExtendedData GiftMessage InvoiceNumber LandingPage Notes PricingExchangeRateSource PurchaseOrder ReferringSite ShippingAddress.AddressOne ShippingAddress.AddressTwo ShippingAddress.Company ShippingAddress.Country ShippingAddress.CountryCode ShippingAddress.CountyState.Name ShippingAddress.CountyState.RegionCode ShippingAddress.Email ShippingAddress.Name ShippingAddress.Phone ShippingAddress.PostalCode ShippingAddress.TownCity Source StoreCurrencyCode TagsJson UtmCampaign UtmContent UtmMedium UtmSource UtmTerm",
        ["LineItems"] = "CustomPropertiesJson DependantLineItemSku ExtendedData Name ProtectedExtendedDataJson Sku",
        ["McpActionProposals"] = "ConfirmationPhrase ConfirmedByUserName CreatedByUserName CredentialId CredentialKind ErrorCode PayloadJson PreviewJson RequiredPermissionsJson ResultJson ReviewPath SnapshotHash Summary TargetIdsJson Title",
        ["Orders"] = "CancellationReason CustomPropertiesJson ExtendedData FulfilmentErrorMessage FulfilmentProviderReference InternalNotes ProtectedExtendedDataJson ShippingProviderKey ShippingServiceCode ShippingServiceName",
        ["OutboundDeliveries"] = "EmailBody EmailFrom EmailRecipients EmailSubject EntityType ErrorMessage ExtendedData RequestBody RequestHeaders ResponseBody ResponseHeaders TargetUrl Topic",
        ["Payments"] = "CurrencyCode Description DisputeReason DisputeStatus FraudResponse IdempotencyKey PaymentMethod PaymentProviderAlias RefundReason RiskScoreSource SettlementCurrencyCode SettlementExchangeRateSource TransactionId WebhookEventId",
        ["ProductReviews"] = "AuthorEmail AuthorName Body ExtendedData ExternalReviewId MerchantReply MerchantReplyAuthorName PhotosJson ReviewerLocation SourceProvider Title VariantSummary",
        ["ProtocolIdempotencyRecords"] = "AgentId CompositeKeyHash HttpMethod IdempotencyKey Protocol RequestBodyHash RequestPath ResponseBody ResponseContentType State",
        ["ProtocolSessions"] = "AgentId ConcurrencyStamp ProfileUri Protocol SessionType StateJson Status",
        ["ReturnLineItems"] = "CustomerComments Name Sku",
        ["Returns"] = "ApprovedBy CancellationReason Carrier ConcurrencyStamp CurrencyCode CustomerNotes ExtendedData RejectionReason RmaNumber StaffNotes TrackingNumber",
        ["ReviewInvitations"] = "CustomerEmail CustomerName ExternalReferenceId LastError ProductItemsJson ProviderAlias TokenHash",
        ["SavedPaymentMethods"] = "BillingEmail BillingName CardBrand ConsentIpAddress DisplayLabel ExtendedData Last4 MethodType ProviderAlias ProviderCustomerId ProviderMethodId",
        ["Shipments"] = "Address Carrier ExtendedData LineItems PickedUpBy PickupConfirmedByUser ProviderShipmentId TrackingNumber TrackingUrl",
        ["Subscriptions"] = "CancellationReason CurrencyCode ExtendedData PaymentProviderAlias PlanName ProviderCustomerId ProviderPlanId ProviderSubscriptionId ShippingAddress",
        ["UpsellRules"] = "Description DisplayStylesJson EligibilityRulesJson Heading Message Name RecommendationRulesJson Timezone TriggerRulesJson"
    };

    [Fact]
    public void S14_05_EveryStringColumnOfAPiiTable_IsReviewedForErasure()
    {
        using var db = _fixture.CreateDbContext();
        var tables = GetTableKeys(db);
        List<string> problems = [];

        foreach (var table in PiiErasedOrScrubbedTables.Order(StringComparer.Ordinal))
        {
            var actual = GetStringColumns(tables[table]).ToHashSet(StringComparer.Ordinal);
            var reviewed = PiiTableReviewedStringColumns.TryGetValue(table, out var columns)
                ? columns.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
                : [];

            var unreviewed = actual.Except(reviewed).Order(StringComparer.Ordinal).ToList();
            if (unreviewed.Count > 0)
            {
                problems.Add($"{table}: unreviewed {string.Join(" ", unreviewed)} (full: [\"{table}\"] = \"{string.Join(" ", actual.Order(StringComparer.Ordinal))}\")");
            }

            var stale = reviewed.Except(actual).Order(StringComparer.Ordinal).ToList();
            if (stale.Count > 0)
            {
                problems.Add($"{table}: stale {string.Join(" ", stale)}");
            }
        }

        var unknownTables = PiiTableReviewedStringColumns.Keys.Except(PiiErasedOrScrubbedTables, StringComparer.Ordinal).ToList();
        unknownTables.ShouldBeEmpty("Reviewed-column manifest lists tables that are not PII-classified");

        problems.ShouldBeEmpty(
            "String/JSON columns of PII tables must be reviewed for GDPR erasure (scrub them in CustomerPrivacyService.EraseCustomerAsync " +
            "or confirm they hold no customer PII), then listed in PiiTableReviewedStringColumns:\n" + string.Join("\n", problems));
    }

    [Fact]
    public async Task S14_05_EraseCustomerAsync_LeavesNoTraceOfTheCustomerInAnyStringColumnOfAnyTable()
    {
        // A unique marker seeded into the customer-linked string columns of the erased tables...
        var marker = $"gdprmk{Guid.NewGuid():N}"[..22];
        var email = $"{marker}@example.test";

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 5m);
        var customer = builder.CreateCustomer(email, "Mark", marker);
        customer.Phone = $"+44 {marker}";
        customer.Notes = $"VIP {marker}";
        customer.TaxExemptionNumber = $"VAT-{marker}";
        customer.TagsJson = $"[\"{marker}\"]";

        var invoice = builder.CreateInvoice(email, 60m, customer);
        FillAddress(invoice.BillingAddress, marker, email);
        FillAddress(invoice.ShippingAddress, marker, email);
        invoice.Notes.Add(new InvoiceNote { DateCreated = DateTime.UtcNow, Author = "Staff", Description = $"Called {marker}" });
        invoice.UtmSource = $"email-{marker}";
        invoice.UtmMedium = $"cpc-{marker}";
        invoice.UtmCampaign = $"promo-{marker}";
        invoice.UtmTerm = $"term-{marker}";
        invoice.UtmContent = $"ad-{marker}";
        invoice.ClickId = $"gclid-{marker}";
        invoice.ReferringSite = $"https://partner.example.test/{marker}";
        invoice.LandingPage = $"/products/{marker}";

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        order.InternalNotes = $"Leave with {marker}";
        var shipment = builder.CreateShipment(order, warehouse);
        shipment.Address = new Address();
        FillAddress(shipment.Address, marker, email);

        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 60m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = 60m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            PaymentProviderAlias = "manual",
            Description = $"Payment by {email}",
            FraudResponse = $"{{\"email\":\"{email}\"}}",
            DateCreated = DateTime.UtcNow
        });

        var segment = builder.CreateCustomerSegment("Marker VIPs");
        _fixture.DbContext.CustomerSegmentMembers.Add(new CustomerSegmentMember
        {
            Id = Guid.NewGuid(),
            SegmentId = segment.Id,
            CustomerId = customer.Id,
            Notes = $"Added for {marker}"
        });

        var basket = builder.CreateBasket(customer.Id, "USD", "$");
        FillAddress(basket.BillingAddress, marker, email);
        FillAddress(basket.ShippingAddress, marker, email);
        basket.UtmSource = $"meta-{marker}";
        basket.ClickId = $"fbclid-{marker}";
        basket.ReferringSite = $"https://social.example.test/{marker}";
        basket.LandingPage = $"/shop/{marker}";
        _fixture.DbContext.Baskets.Add(basket);

        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Label = $"Home of {marker}",
            Name = $"Mark {marker}",
            Company = $"{marker} Ltd",
            AddressOne = $"1 {marker} Road",
            AddressTwo = $"Flat {marker}",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB",
            Phone = $"+44 {marker}"
        });

        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = basket.Id,
            CustomerId = customer.Id,
            Email = email,
            CustomerName = $"Mark {marker}",
            Status = AbandonedCheckoutStatus.Abandoned
        });

        var productRoot = builder.CreateProductRoot("GDPR Reviewed Product");
        var subVariant = builder.CreateProduct("GDPR Sub Variant", productRoot, 20m);
        var subShippingAddress = new Address();
        FillAddress(subShippingAddress, marker, email);
        _fixture.DbContext.Subscriptions.Add(new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = subVariant.Id,
            PlanName = "Monthly Box",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = $"sub_gdpr_{Guid.NewGuid():N}",
            ProviderCustomerId = $"cus_gdpr_{marker}",
            Status = SubscriptionStatus.Cancelled,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 20m,
            CurrencyCode = "USD",
            Quantity = 1,
            CancellationReason = $"Cancelled by Mark {marker}",
            ShippingAddress = subShippingAddress,
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow
        });
        var reviewInvitation = new ReviewInvitation
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            OrderId = order.Id,
            CustomerId = customer.Id,
            CustomerEmail = email,
            CustomerName = $"Mark {marker}",
            TokenHash = $"hash-{marker}",
            TokenExpiresUtc = DateTime.UtcNow.AddDays(14),
            Status = ReviewInvitationStatus.Sent,
            ScheduledForUtc = DateTime.UtcNow,
            LastError = $"Temp error for {email}"
        };
        _fixture.DbContext.ReviewInvitations.Add(reviewInvitation);

        _fixture.DbContext.ProductReviews.Add(new ProductReview
        {
            Id = Guid.NewGuid(),
            ProductRootId = productRoot.Id,
            CustomerId = customer.Id,
            InvoiceId = invoice.Id,
            AuthorName = $"Mark {marker}",
            AuthorEmail = email,
            ReviewerLocation = $"{marker} City",
            Rating = 5,
            Title = $"Review by Mark {marker}",
            Body = $"Contact me at {email} - Mark {marker}",
            MerchantReply = $"Thanks Mark {marker}!",
            PhotosJson = $"[{{\"Id\":\"p1\",\"Url\":\"/api/merchello/reviews/photos/tok1\",\"StorageToken\":\"tok1\",\"AltText\":\"Mark {marker} review photo\"}}]",
            Status = ReviewStatus.Approved,
            DateReviewedUtc = DateTime.UtcNow,
            DateCreatedUtc = DateTime.UtcNow,
            DateUpdatedUtc = DateTime.UtcNow
        });

        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = "customer.created",
            EntityType = "Customer",
            EntityId = customer.Id,
            EmailRecipients = email,
            EmailSubject = $"Welcome {marker}",
            EmailBody = $"Hello Mark {marker}",
            ExtendedData = new Dictionary<string, object>
            {
                ["listUnsubscribeUrl"] = $"https://shop.example/checkout/recovery/unsubscribe?token={marker}"
            },
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow
        });

        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = "review.request",
            EntityType = "ReviewInvitation",
            EntityId = reviewInvitation.Id,
            EmailRecipients = "staff-bcc@example.test",
            EmailSubject = $"Review request for {marker}",
            EmailBody = $"Review link for Mark {marker}",
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow
        });

        var returnReason = new ReturnReason
        {
            Id = Guid.NewGuid(),
            Name = "GDPR Reason",
            IsActive = true,
            SortOrder = 1,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.ReturnReasons.Add(returnReason);

        var originalLine = builder.CreateLineItem(order, name: "GDPR Item", quantity: 1, amount: 60m, isTaxable: false, taxRate: 0m);
        var seededReturnId = Guid.NewGuid();
        var seededReturn = new Return
        {
            Id = seededReturnId,
            InvoiceId = invoice.Id,
            CustomerId = customer.Id,
            RmaNumber = $"RMA-GDPR-{marker[..6]}",
            Status = ReturnStatus.Requested,
            ReturnType = ReturnType.Refund,
            CurrencyCode = "USD",
            RefundAmount = 60m,
            RefundAmountInStoreCurrency = 60m,
            CustomerNotes = $"Customer return note for Mark {marker}",
            StaffNotes = $"Staff return note for {email}",
            RejectionReason = $"Rejected note for {marker}",
            CancellationReason = $"Cancelled note for {marker}",
            TrackingNumber = "1Z999AA10123456784",
            ExtendedData = new Dictionary<string, object> { ["contact"] = email },
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow,
            LineItems =
            [
                new ReturnLineItem
                {
                    Id = Guid.NewGuid(),
                    ReturnId = seededReturnId,
                    OriginalLineItemId = originalLine.Id,
                    ReturnReasonId = returnReason.Id,
                    Name = "GDPR Item",
                    Sku = "GDPR-1",
                    QuantityRequested = 1,
                    UnitPrice = 60m,
                    CustomerComments = $"Returned by Mark {marker} ({email})"
                }
            ]
        };
        _fixture.DbContext.Returns.Add(seededReturn);

        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.WebhookTopics.ReturnRequested,
            EntityType = "Return",
            EntityId = seededReturn.Id,
            EmailRecipients = null,
            RequestBody = $"{{\"customer\":\"Mark {marker}\",\"email\":\"{email}\"}}",
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow
        });

        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.ReturnRequested,
            EntityType = "Return",
            EntityId = seededReturn.Id,
            EmailRecipients = "merchant@example.test",
            EmailSubject = $"New return from Mark {marker}",
            EmailBody = $"Customer {email} requested return {marker}",
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow
        });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await using (var seeded = _fixture.CreateDbContext())
        {
            (await FindColumnsContainingAsync(seeded, marker)).Count.ShouldBeGreaterThan(10, "the marker must be seeded before erasure");
        }

        // ...must be gone from EVERY string column of EVERY table after the real erasure
        var eraseRes = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ActorUserEmail = "dpo@example.test",
            Reason = "GDPR Art. 17",
            AllowEraseWithOpenOrders = true
        });
        eraseRes.Success.ShouldBeTrue(eraseRes.Messages.FirstOrDefault()?.Message);

        await using var verifyDb = _fixture.CreateDbContext();
        var leaks = await FindColumnsContainingAsync(verifyDb, marker);
        leaks.ShouldBeEmpty($"Erased customer data survived in: {string.Join(", ", leaks)}");
    }

    private static void FillAddress(Address address, string marker, string email)
    {
        address.Name = $"Mark {marker}";
        address.Company = $"{marker} Ltd";
        address.AddressOne = $"1 {marker} Road";
        address.AddressTwo = $"Flat {marker}";
        address.TownCity = "London";
        address.PostalCode = "SW1A 1AA";
        address.Country = "United Kingdom";
        address.CountryCode = "GB";
        address.Phone = $"+44 {marker}";
        address.Email = email;
    }

    /// <summary>
    /// Maps every mapped (non-owned) entity type to its classification key: its DbSet name when it has one,
    /// otherwise its CLR (or shared-type) name.
    /// </summary>
    private static Dictionary<string, IEntityType> GetTableKeys(MerchelloDbContext db)
    {
        var dbSetNamesByClrType = typeof(MerchelloDbContext)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType &&
                        p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToDictionary(p => p.PropertyType.GetGenericArguments()[0], p => p.Name);

        return db.Model.GetEntityTypes()
            .Where(et => !et.IsOwned())
            .ToDictionary(
                et => et.HasSharedClrType
                    ? et.Name
                    : dbSetNamesByClrType.GetValueOrDefault(et.ClrType) ?? et.ClrType.Name,
                et => et,
                StringComparer.Ordinal);
    }

    /// <summary>String-typed (or string-stored, e.g. JSON-converted) members of a type, including owned/complex members.</summary>
    private static IEnumerable<string> GetStringColumns(ITypeBase type, string prefix = "")
    {
        foreach (var property in type.GetProperties())
        {
            if ((property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType) == typeof(string))
            {
                yield return prefix + property.Name;
            }
        }

        foreach (var complex in type.GetComplexProperties())
        {
            foreach (var column in GetStringColumns(complex.ComplexType, $"{prefix}{complex.Name}."))
            {
                yield return column;
            }
        }

        if (type is IEntityType entityType)
        {
            foreach (var owned in entityType.GetNavigations().Where(n => n.ForeignKey.IsOwnership && !n.IsOnDependent))
            {
                foreach (var column in GetStringColumns(owned.TargetEntityType, $"{prefix}{owned.Name}."))
                {
                    yield return column;
                }
            }
        }
    }

    /// <summary>Scans every string column of every table in the relational model for <paramref name="marker"/>.</summary>
    private static async Task<List<string>> FindColumnsContainingAsync(MerchelloDbContext db, string marker)
    {
        List<string> hits = [];
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var table in db.Model.GetRelationalModel().Tables)
            {
                foreach (var column in table.Columns.Where(c => c.ProviderClrType == typeof(string)))
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"SELECT COUNT(*) FROM \"{table.Name}\" WHERE \"{column.Name}\" LIKE @marker";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@marker";
                    parameter.Value = $"%{marker}%";
                    command.Parameters.Add(parameter);

                    var count = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                    if (count > 0)
                    {
                        hits.Add($"{table.Name}.{column.Name} ({count})");
                    }
                }
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        return hits;
    }
}
