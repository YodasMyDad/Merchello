using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Phase 11 integration, security, and upgrade-compatibility tests for:
/// - Unified Customer Detail profile aggregation & actions (ICustomerProfileService)
/// - Customers list LTV, location, sorting, filtering, bulk tag/segment, and CSV export
/// - Expanded 24-field SegmentCriteriaEvaluator, live pre-save preview, and segment CSV export
/// </summary>
[Collection("Integration Tests")]
public class Phase11CustomerProfileAndSegmentationTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerService _customerService;
    private readonly ICustomerProfileService _profileService;
    private readonly ICustomerSegmentService _segmentService;
    private readonly ISegmentCriteriaEvaluator _evaluator;
    private readonly TestDataBuilder _dataBuilder;

    public Phase11CustomerProfileAndSegmentationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _customerService = fixture.GetService<ICustomerService>();
        _profileService = fixture.GetService<ICustomerProfileService>();
        _segmentService = fixture.GetService<ICustomerSegmentService>();
        _evaluator = fixture.GetService<ISegmentCriteriaEvaluator>();
        _dataBuilder = fixture.CreateDataBuilder();
    }

    #region Expanded Segment Criteria Evaluator (14 New Fields + Backward Compat)

    [Fact]
    public async Task SegmentCriteria_BooleanProfileFields_EvaluateAndQueryConsistently()
    {
        // Arrange
        var matching = _dataBuilder.CreateCustomer(email: "vip-member@example.com", firstName: "Ada", lastName: "Lovelace");
        matching.AcceptsMarketing = true;
        matching.TaxExempt = true;
        matching.HasAccountTerms = true;
        matching.IsFlagged = true;
        matching.MemberKey = Guid.NewGuid();
        matching.PreferredCulture = "fr-FR";

        var nonMatching = _dataBuilder.CreateCustomer(email: "guest@example.com", firstName: "Bob", lastName: "Guest");
        nonMatching.AcceptsMarketing = false;
        nonMatching.TaxExempt = false;
        nonMatching.HasAccountTerms = false;
        nonMatching.IsFlagged = false;
        nonMatching.MemberKey = null;
        nonMatching.PreferredCulture = "en-GB";

        var anonymized = _dataBuilder.CreateCustomer(email: "anon@example.com");
        anonymized.AcceptsMarketing = true;
        anonymized.TaxExempt = true;
        anonymized.IsAnonymized = true;

        await _dataBuilder.SaveChangesAsync();

        var fieldChecks = new[]
        {
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.AcceptsMarketing), Operator = SegmentCriteriaOperator.Equals, Value = true },
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.TaxExempt), Operator = SegmentCriteriaOperator.Equals, Value = true },
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.HasAccountTerms), Operator = SegmentCriteriaOperator.Equals, Value = true },
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.IsFlagged), Operator = SegmentCriteriaOperator.Equals, Value = true },
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.IsRegisteredMember), Operator = SegmentCriteriaOperator.Equals, Value = true },
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.PreferredCulture), Operator = SegmentCriteriaOperator.Equals, Value = "fr-FR" },
        };

        foreach (var criterion in fieldChecks)
        {
            var set = new SegmentCriteriaSet { MatchMode = SegmentMatchMode.All, Criteria = [criterion] };

            (await _evaluator.EvaluateAsync(matching.Id, set)).ShouldBeTrue($"Expected match on {criterion.Field}");
            (await _evaluator.EvaluateAsync(nonMatching.Id, set)).ShouldBeFalse($"Expected non-match on {criterion.Field}");
            (await _evaluator.EvaluateAsync(anonymized.Id, set)).ShouldBeFalse($"Anonymized must not match {criterion.Field}");

            var queried = await _evaluator.QueryMatchingCustomersAsync(set, 1, 50);
            queried.Items.ShouldBe([matching.Id]);
            (await _evaluator.CountMatchingCustomersAsync(set)).ShouldBe(1);
        }

        // Combined All vs Any
        var allSet = new SegmentCriteriaSet { MatchMode = SegmentMatchMode.All, Criteria = [.. fieldChecks] };
        (await _evaluator.CountMatchingCustomersAsync(allSet)).ShouldBe(1);

        var anySet = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.Any,
            Criteria =
            [
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.PreferredCulture), Operator = SegmentCriteriaOperator.Equals, Value = "fr-FR" },
                new SegmentCriteria { Field = nameof(SegmentCriteriaField.IsRegisteredMember), Operator = SegmentCriteriaOperator.Equals, Value = false },
            ]
        };
        (await _evaluator.CountMatchingCustomersAsync(anySet)).ShouldBe(2);
    }

    [Fact]
    public async Task SegmentCriteria_CountryCodeAndLegacyCountry_SupportInvoicesAndSavedAddresses()
    {
        // Arrange
        var invoiceUkCustomer = _dataBuilder.CreateCustomer(email: "uk-buyer@example.com", firstName: "Jane", lastName: "UK");
        var ukInvoice = _dataBuilder.CreateInvoice(customer: invoiceUkCustomer, total: 100m);
        ukInvoice.BillingAddress.Country = "United Kingdom";
        ukInvoice.BillingAddress.CountryCode = "GB";

        var savedAddressFrCustomer = _dataBuilder.CreateCustomer(email: "fr-saved@example.com", firstName: "Jean", lastName: "FR");
        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            CustomerId = savedAddressFrCustomer.Id,
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Jean FR",
            AddressOne = "10 Rue de Rivoli",
            TownCity = "Paris",
            PostalCode = "75001",
            Country = "France",
            CountryCode = "FR"
        });

        var noCountryCustomer = _dataBuilder.CreateCustomer(email: "nocountry@example.com");

        await _dataBuilder.SaveChangesAsync();

        // CountryCode matches invoice billing/shipping
        var gbSet = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.CountryCode), Operator = SegmentCriteriaOperator.Equals, Value = "GB" }]
        };
        (await _evaluator.EvaluateAsync(invoiceUkCustomer.Id, gbSet)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(gbSet, 1, 50)).Items.ShouldBe([invoiceUkCustomer.Id]);

        // CountryCode falls back to saved customer address when customer has no invoices
        var frSet = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.CountryCode), Operator = SegmentCriteriaOperator.Equals, Value = "FR" }]
        };
        (await _evaluator.EvaluateAsync(savedAddressFrCustomer.Id, frSet)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(frSet, 1, 50)).Items.ShouldBe([savedAddressFrCustomer.Id]);

        // IsEmpty matches customer with neither invoice nor saved address country
        var emptyCountrySet = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.CountryCode), Operator = SegmentCriteriaOperator.IsEmpty }]
        };
        (await _evaluator.EvaluateAsync(noCountryCustomer.Id, emptyCountrySet)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(emptyCountrySet, 1, 50)).Items.ShouldBe([noCountryCustomer.Id]);

        // Legacy Country field continues working for saved segments
        var legacyUkSet = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.Country), Operator = SegmentCriteriaOperator.Equals, Value = "United Kingdom" }]
        };
        (await _evaluator.EvaluateAsync(invoiceUkCustomer.Id, legacyUkSet)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(legacyUkSet, 1, 50)).Items.ShouldBe([invoiceUkCustomer.Id]);
    }

    [Fact]
    public async Task SegmentCriteria_PurchaseHistoryCurrencyChannelSubscriptionAndAbandoned_EvaluateConsistently()
    {
        // Arrange: Product, Collection, Warehouse, Customers
        var collection = _dataBuilder.CreateProductCollection("Summer Essentials");
        var root = _dataBuilder.CreateProductRoot("Linen Shirt");
        root.Collections.Add(collection);
        var variant = _dataBuilder.CreateProduct("Linen Shirt - Blue", root, price: 80m);
        variant.Sku = "LINEN-BLUE-01";
        var warehouse = _dataBuilder.CreateWarehouse("London Hub");
        var shippingOption = _dataBuilder.CreateShippingOption("Standard", warehouse);

        var buyer = _dataBuilder.CreateCustomer(email: "buyer@example.com", firstName: "Clara", lastName: "Buyer");
        var other = _dataBuilder.CreateCustomer(email: "other@example.com", firstName: "Dan", lastName: "Other");

        // Buyer purchased Linen Shirt in EUR via POS channel
        var invoice = _dataBuilder.CreateInvoice(customer: buyer, total: 80m);
        invoice.CurrencyCode = "EUR";
        invoice.Channel = "POS";
        var order = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        _dataBuilder.CreateLineItem(order, variant, quantity: 1, amount: 80m);

        // Cancelled invoice for `other` must NOT count as purchased
        var cancelledInvoice = _dataBuilder.CreateInvoice(customer: other, total: 80m);
        cancelledInvoice.IsCancelled = true;
        cancelledInvoice.CurrencyCode = "EUR";
        cancelledInvoice.Channel = "POS";
        var cancelledOrder = _dataBuilder.CreateOrder(cancelledInvoice, warehouse, shippingOption);
        _dataBuilder.CreateLineItem(cancelledOrder, variant, quantity: 1, amount: 80m);

        // Buyer has active subscription; Other has paused subscription
        _fixture.DbContext.Subscriptions.AddRange(
            new Subscription
            {
                CustomerId = buyer.Id,
                ProductId = variant.Id,
                PlanName = "Monthly Linen Box",
                PaymentProviderAlias = "stripe",
                ProviderSubscriptionId = "sub_active_1",
                Status = SubscriptionStatus.Active,
                BillingInterval = BillingInterval.Monthly,
                BillingIntervalCount = 1,
                Amount = 50m,
                CurrencyCode = "EUR",
                IsPaused = false
            },
            new Subscription
            {
                CustomerId = other.Id,
                ProductId = variant.Id,
                PlanName = "Paused Plan",
                PaymentProviderAlias = "stripe",
                ProviderSubscriptionId = "sub_paused_1",
                Status = SubscriptionStatus.Active,
                BillingInterval = BillingInterval.Monthly,
                BillingIntervalCount = 1,
                Amount = 50m,
                CurrencyCode = "EUR",
                IsPaused = true
            });

        // Other has unconverted abandoned checkout; Buyer has converted checkout
        _fixture.DbContext.AbandonedCheckouts.AddRange(
            new AbandonedCheckout
            {
                CustomerId = other.Id,
                Email = other.Email,
                Status = AbandonedCheckoutStatus.Abandoned,
                BasketTotal = 120m,
                CurrencyCode = "GBP",
                DateAbandoned = DateTime.UtcNow.AddHours(-2)
            },
            new AbandonedCheckout
            {
                CustomerId = buyer.Id,
                Email = buyer.Email,
                Status = AbandonedCheckoutStatus.Converted,
                BasketTotal = 80m,
                CurrencyCode = "EUR",
                DateConverted = DateTime.UtcNow.AddHours(-1)
            });

        await _dataBuilder.SaveChangesAsync();

        // PurchasedProduct by RootId & by VariantId
        var byRoot = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.PurchasedProduct), Operator = SegmentCriteriaOperator.Contains, Value = root.Id.ToString() }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, byRoot)).ShouldBeTrue();
        (await _evaluator.EvaluateAsync(other.Id, byRoot)).ShouldBeFalse();
        (await _evaluator.QueryMatchingCustomersAsync(byRoot, 1, 50)).Items.ShouldBe([buyer.Id]);

        var byVariant = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.PurchasedProduct), Operator = SegmentCriteriaOperator.Contains, Value = variant.Id.ToString() }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, byVariant)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(byVariant, 1, 50)).Items.ShouldBe([buyer.Id]);

        // PurchasedSku
        var bySku = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.PurchasedSku), Operator = SegmentCriteriaOperator.StartsWith, Value = "LINEN-" }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, bySku)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(bySku, 1, 50)).Items.ShouldBe([buyer.Id]);

        // PurchasedCollection
        var byCollection = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.PurchasedCollection), Operator = SegmentCriteriaOperator.Contains, Value = collection.Id.ToString() }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, byCollection)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(byCollection, 1, 50)).Items.ShouldBe([buyer.Id]);

        // OrderCurrency & OrderChannel
        var byCurrency = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.OrderCurrency), Operator = SegmentCriteriaOperator.Equals, Value = "EUR" }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, byCurrency)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(byCurrency, 1, 50)).Items.ShouldBe([buyer.Id]);

        var byChannel = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.OrderChannel), Operator = SegmentCriteriaOperator.Equals, Value = "POS" }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, byChannel)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(byChannel, 1, 50)).Items.ShouldBe([buyer.Id]);

        // HasActiveSubscription (active & not paused)
        var activeSub = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.HasActiveSubscription), Operator = SegmentCriteriaOperator.Equals, Value = true }]
        };
        (await _evaluator.EvaluateAsync(buyer.Id, activeSub)).ShouldBeTrue();
        (await _evaluator.EvaluateAsync(other.Id, activeSub)).ShouldBeFalse();
        (await _evaluator.QueryMatchingCustomersAsync(activeSub, 1, 50)).Items.ShouldBe([buyer.Id]);

        // HasAbandonedCheckout (unconverted only)
        var abandoned = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.HasAbandonedCheckout), Operator = SegmentCriteriaOperator.Equals, Value = true }]
        };
        (await _evaluator.EvaluateAsync(other.Id, abandoned)).ShouldBeTrue();
        (await _evaluator.EvaluateAsync(buyer.Id, abandoned)).ShouldBeFalse();
        (await _evaluator.QueryMatchingCustomersAsync(abandoned, 1, 50)).Items.ShouldBe([other.Id]);
    }

    [Fact]
    public async Task LivePreSavePreview_ValidatesAndComputesStatisticsWithoutSavingSegment()
    {
        // Arrange
        var c1 = _dataBuilder.CreateCustomer(email: "high@example.com", firstName: "High", lastName: "Spender");
        c1.AcceptsMarketing = true;
        _dataBuilder.CreateInvoice(customer: c1, total: 200m);
        _dataBuilder.CreateInvoice(customer: c1, total: 300m);

        var c2 = _dataBuilder.CreateCustomer(email: "optout@example.com");
        c2.AcceptsMarketing = false;
        _dataBuilder.CreateInvoice(customer: c2, total: 1000m);
        await _dataBuilder.SaveChangesAsync();

        var validCriteria = new List<SegmentCriteria>
        {
            new() { Field = nameof(SegmentCriteriaField.AcceptsMarketing), Operator = SegmentCriteriaOperator.Equals, Value = true }
        };

        // Act: validate & get stats before saving any segment
        var validation = await _segmentService.ValidateCriteriaAsync(validCriteria);
        validation.IsValid.ShouldBeTrue();

        var stats = await _segmentService.GetStatisticsForCriteriaAsync(new SegmentCriteriaSet
        {
            Criteria = validCriteria,
            MatchMode = SegmentMatchMode.All
        });
        stats.TotalMembers.ShouldBe(1);
        stats.TotalRevenue.ShouldBe(500m);
        stats.AverageOrderValue.ShouldBe(250m);

        // Invalid criteria (non-GUID PurchasedProduct) must fail validation cleanly
        var invalidValidation = await _segmentService.ValidateCriteriaAsync(
        [
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.PurchasedProduct), Operator = SegmentCriteriaOperator.Contains, Value = "not-a-guid" }
        ]);
        invalidValidation.IsValid.ShouldBeFalse();
        invalidValidation.Errors.ShouldNotBeEmpty();
    }

    #endregion

    #region Customers List Upgrades & Legacy Upgrade Compatibility

    [Fact]
    public async Task CustomerService_GetPagedAsync_ComputesLtvLocationFilteringSortingAndLegacyNullSafety()
    {
        // Arrange
        var alice = _dataBuilder.CreateCustomer(email: "alice@example.com", firstName: "Alice", lastName: "Top");
        alice.SetTags(["VIP", "Wholesale"]);
        alice.IsFlagged = true;
        alice.TaxExempt = true;
        alice.HasAccountTerms = true;
        alice.PaymentTermsDays = 30;
        var inv1 = _dataBuilder.CreateInvoice(customer: alice, total: 400m);
        inv1.BillingAddress.TownCity = "Manchester";
        inv1.BillingAddress.CountryCode = "GB";
        inv1.BillingAddress.Country = "United Kingdom";
        var inv2 = _dataBuilder.CreateInvoice(customer: alice, total: 200m);
        inv2.BillingAddress.TownCity = "Manchester";
        inv2.BillingAddress.CountryCode = "GB";
        inv2.BillingAddress.Country = "United Kingdom";

        // Legacy-style minimal customer with null fields & zero orders (upgrade-compat check)
        var legacy = _dataBuilder.CreateCustomer(email: "legacy@example.com", firstName: null, lastName: null);
        legacy.Notes = null;
        legacy.SetTags([]);
        legacy.PreferredCulture = null;

        var manualSegment = _dataBuilder.CreateCustomerSegment("VIP Manual");
        _fixture.DbContext.CustomerSegmentMembers.Add(new CustomerSegmentMember
        {
            SegmentId = manualSegment.Id,
            CustomerId = alice.Id
        });

        await _dataBuilder.SaveChangesAsync();

        // Sort by totalSpend desc
        var paged = await _customerService.GetPagedAsync(new CustomerQueryParameters
        {
            SortBy = "totalSpend",
            SortDir = "desc"
        });
        paged.Items.Count.ShouldBe(2);
        var top = paged.Items[0];
        top.Id.ShouldBe(alice.Id);
        top.OrderCount.ShouldBe(2);
        top.TotalSpend.ShouldBe(600m);
        top.AverageOrderValue.ShouldBe(300m);
        top.TownCity.ShouldBe("Manchester");
        top.CountryCode.ShouldBe("GB");

        // Legacy row has clean zero/null defaults
        var bottom = paged.Items[1];
        bottom.Id.ShouldBe(legacy.Id);
        bottom.OrderCount.ShouldBe(0);
        bottom.TotalSpend.ShouldBe(0m);
        bottom.AverageOrderValue.ShouldBe(0m);
        bottom.CountryCode.ShouldBeNull();

        // Filters: Tag, CountryCode, IsFlagged, TaxExempt, HasAccountTerms, SegmentId
        var filtered = await _customerService.GetPagedAsync(new CustomerQueryParameters
        {
            Tag = "VIP",
            CountryCode = "GB",
            IsFlagged = true,
            TaxExempt = true,
            HasAccountTerms = true,
            SegmentId = manualSegment.Id
        });
        filtered.Items.Select(x => x.Id).ShouldBe([alice.Id]);
    }

    #endregion

    #region Unified Customer Detail, Bulk Actions, IDOR & Formula-Safe CSV Export

    [Fact]
    public async Task CustomerProfileService_GetCustomerDetailAsync_AggregatesAllEntitiesSecurelyAndMatchesExactEmail()
    {
        // Arrange
        var customer = _dataBuilder.CreateCustomer(email: "bob@example.com", firstName: "Bob", lastName: "Builder");
        customer.SetTags(["Trade"]);
        customer.AcceptsMarketing = true;

        var otherCustomer = _dataBuilder.CreateCustomer(email: "superbob@example.com", firstName: "Super", lastName: "Bob");
        var root = _dataBuilder.CreateProductRoot("Power Drill");
        var product = _dataBuilder.CreateProduct("Power Drill", root, 99m);

        var invoice = _dataBuilder.CreateInvoice(customer: customer, total: 150m);
        var cancelled = _dataBuilder.CreateInvoice(customer: customer, total: 99m);
        cancelled.IsCancelled = true;

        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            CustomerId = customer.Id,
            Label = "Workshop",
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Bob Builder",
            AddressOne = "1 High St",
            TownCity = "Leeds",
            PostalCode = "LS1 1AA",
            Country = "United Kingdom",
            CountryCode = "GB"
        });

        _fixture.DbContext.AuditTrailEntries.Add(new AuditTrailEntry
        {
            EntityType = "Customer",
            EntityId = customer.Id,
            Action = AuditAction.Updated,
            ActionDescription = "Opted in via Checkout",
            Source = "MarketingConsent",
            UserName = "Checkout",
            ExtendedData = new Dictionary<string, object>
            {
                ["previousAcceptsMarketing"] = false,
                ["newAcceptsMarketing"] = true,
                ["newOptInLevel"] = "ConfirmedOptIn",
                ["consentSource"] = "checkout"
            }
        });

        var savedPm = _dataBuilder.CreateSavedPaymentMethod(
            customer: customer,
            providerAlias: "stripe",
            displayLabel: "Visa ending in 4242",
            last4: "4242");
        savedPm.ProviderMethodId = "pm_secret_vault_token_999";

        _fixture.DbContext.GiftCards.AddRange(
            new GiftCard
            {
                Code = "GC-SECRET-1234",
                CardType = GiftCardType.Digital,
                InitialBalance = 100m,
                CurrentBalance = 75m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Active,
                IssuedToCustomerId = customer.Id
            },
            new GiftCard
            {
                Code = "SC-SECRET-5678",
                CardType = GiftCardType.StoreCredit,
                InitialBalance = 40m,
                CurrentBalance = 25m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Active,
                IssuedToCustomerId = customer.Id
            });

        _fixture.DbContext.Subscriptions.Add(new Subscription
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Pro Tools Club",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_pro_1",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 29m,
            CurrencyCode = "GBP"
        });

        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            CustomerId = customer.Id,
            Email = customer.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 65m,
            CurrencyCode = "GBP",
            DateAbandoned = DateTime.UtcNow.AddHours(-3)
        });

        // Outbound emails: exact match vs substring-trap email (superbob@example.com must NOT leak into bob@example.com!)
        _fixture.DbContext.OutboundDeliveries.AddRange(
            new OutboundDelivery
            {
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "Order.Created",
                EntityType = "Invoice",
                EntityId = invoice.Id,
                EmailRecipients = "bob@example.com",
                EmailSubject = "Your Order Confirmation",
                Status = OutboundDeliveryStatus.Succeeded
            },
            new OutboundDelivery
            {
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "Order.Created",
                EntityType = "Invoice",
                EntityId = Guid.NewGuid(),
                EmailRecipients = "superbob@example.com",
                EmailSubject = "Other Customer Private Email",
                Status = OutboundDeliveryStatus.Succeeded
            });

        await _dataBuilder.SaveChangesAsync();

        // Act
        var detail = await _profileService.GetCustomerDetailAsync(customer.Id);

        // Assert
        detail.ShouldNotBeNull();
        detail.OrderCount.ShouldBe(1);
        detail.CancelledOrderCount.ShouldBe(1);
        detail.TotalSpend.ShouldBe(150m);
        detail.AverageOrderValue.ShouldBe(150m);
        detail.TotalGiftCardBalance.ShouldBe(75m);
        detail.TotalStoreCreditBalance.ShouldBe(25m);

        detail.Addresses.Count.ShouldBe(1);
        detail.MarketingConsentHistory.Count.ShouldBe(1);
        detail.MarketingConsentHistory[0].NewAcceptsMarketing.ShouldBe(true);
        detail.SavedPaymentMethods.Count.ShouldBe(1);
        detail.SavedPaymentMethods[0].Last4.ShouldBe("4242");

        // Gift card codes MUST be masked — never raw codes
        detail.GiftCards.Count.ShouldBe(2);
        detail.GiftCards.ShouldAllBe(g => !g.MaskedCode.Contains("SECRET"));

        detail.Subscriptions.Count.ShouldBe(1);
        detail.AbandonedCheckouts.Count.ShouldBe(1);

        // Email log MUST match exact address and NOT leak superbob@example.com
        detail.EmailDeliveries.Count.ShouldBe(1);
        detail.EmailDeliveries[0].EmailSubject.ShouldBe("Your Order Confirmation");

        // Cross-customer saved payment method revocation MUST fail closed (IDOR protection)
        var idorResult = await _profileService.RevokeSavedPaymentMethodAsync(otherCustomer.Id, savedPm.Id);
        idorResult.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CustomerProfileService_BulkTagsBulkSegmentsAndFormulaSafeCsvExport_WorkEndToEnd()
    {
        // Arrange
        var c1 = _dataBuilder.CreateCustomer(email: "formula@example.com", firstName: "=CMD('calc')", lastName: "+Smith");
        c1.SetTags(["Existing"]);
        var c2 = _dataBuilder.CreateCustomer(email: "normal@example.com", firstName: "Normal", lastName: "User");
        var anon = _dataBuilder.CreateCustomer(email: "anon@example.com", firstName: "Anon", lastName: "User");
        anon.IsAnonymized = true;

        var manualSegment = _dataBuilder.CreateCustomerSegment("Bulk Manual Segment");
        var autoSegment = _dataBuilder.CreateAutomatedSegment("Auto Segment", []);

        await _dataBuilder.SaveChangesAsync();

        // Bulk tags: adds/removes cleanly and skips anonymized customer
        var tagResult = await _profileService.BulkUpdateTagsAsync(new BulkUpdateCustomerTagsParameters
        {
            CustomerIds = [c1.Id, c2.Id, anon.Id],
            AddTags = ["VIP", "Launch"],
            RemoveTags = ["Existing"]
        });
        tagResult.Success.ShouldBeTrue();
        tagResult.ResultObject!.SucceededCount.ShouldBe(2);
        tagResult.ResultObject.SkippedCount.ShouldBe(1);

        var updatedC1 = await _customerService.GetByIdAsync(c1.Id);
        updatedC1!.Tags.ShouldContain("VIP");
        updatedC1.Tags.ShouldContain("Launch");
        updatedC1.Tags.ShouldNotContain("Existing");

        // Bulk segment add/remove: succeeds on Manual segment, rejects Automated segment
        var autoReject = await _profileService.BulkUpdateSegmentMembershipAsync(new BulkUpdateCustomerSegmentsParameters
        {
            CustomerIds = [c1.Id],
            SegmentId = autoSegment.Id,
            Remove = false
        });
        autoReject.Success.ShouldBeFalse();

        var segAdd = await _profileService.BulkUpdateSegmentMembershipAsync(new BulkUpdateCustomerSegmentsParameters
        {
            CustomerIds = [c1.Id, c2.Id, anon.Id],
            SegmentId = manualSegment.Id,
            Remove = false
        });
        segAdd.Success.ShouldBeTrue();
        segAdd.ResultObject!.SucceededCount.ShouldBe(2);
        segAdd.ResultObject.SkippedCount.ShouldBe(1);

        // Export customers CSV: UTF-8 BOM + formula-injection neutralization + anonymized excluded by default
        await using var customersCsvStream = new MemoryStream();
        await _profileService.WriteCustomersCsvExportAsync(new CustomerExportParameters(), customersCsvStream);
        var customersCsvBytes = customersCsvStream.ToArray();
        customersCsvBytes[0].ShouldBe((byte)0xEF);
        customersCsvBytes[1].ShouldBe((byte)0xBB);
        customersCsvBytes[2].ShouldBe((byte)0xBF);
        var customersCsv = Encoding.UTF8.GetString(customersCsvBytes, 3, customersCsvBytes.Length - 3);
        customersCsv.ShouldContain("formula@example.com");
        customersCsv.ShouldContain("normal@example.com");
        customersCsv.ShouldNotContain("anon@example.com");
        customersCsv.ShouldContain("'=CMD('calc')");
        customersCsv.ShouldContain("'+Smith");

        // Export segment CSV
        await using var segmentCsvStream = new MemoryStream();
        var (found, safeFileName) = await _profileService.WriteSegmentCsvExportAsync(manualSegment.Id, segmentCsvStream);
        found.ShouldBeTrue();
        safeFileName.ShouldEndWith(".csv");
        var segmentCsvBytes = segmentCsvStream.ToArray();
        var segmentCsv = Encoding.UTF8.GetString(segmentCsvBytes, 3, segmentCsvBytes.Length - 3);
        segmentCsv.ShouldContain("formula@example.com");
        segmentCsv.ShouldContain("normal@example.com");
    }

    [Fact]
    public async Task SpendAndLtv_DeductsSuccessfulRefundsAndChargebacksAcrossCustomerAndSegmentEvaluation()
    {
        var customer = _dataBuilder.CreateCustomer(email: "refund-ltv@example.com", firstName: "Ref", lastName: "Buyer");
        var invoice = _dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 200m, customer: customer);
        invoice.TotalInStoreCurrency = 200m;
        invoice.StoreCurrencyCode = "USD";
        invoice.CurrencyCode = "USD";

        var payment = _dataBuilder.CreatePayment(invoice, amount: 200m);
        payment.AmountInStoreCurrency = 200m;
        var partialRefund = _dataBuilder.CreatePayment(invoice, amount: -60m);
        partialRefund.PaymentType = PaymentType.PartialRefund;
        partialRefund.AmountInStoreCurrency = -60m;
        var chargeback = _dataBuilder.CreatePayment(invoice, amount: -40m);
        chargeback.PaymentType = PaymentType.Chargeback;
        chargeback.AmountInStoreCurrency = -40m;
        // Failed refund must NOT reduce LTV
        var failedRefund = _dataBuilder.CreatePayment(invoice, amount: -50m);
        failedRefund.PaymentSuccess = false;
        failedRefund.PaymentType = PaymentType.Refund;
        failedRefund.AmountInStoreCurrency = -50m;

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dto = await _customerService.GetDtoByIdAsync(customer.Id);
        dto.ShouldNotBeNull();
        dto!.TotalSpend.ShouldBe(100m);
        dto.AverageOrderValue.ShouldBe(100m);

        var criteriaOver150 = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = nameof(SegmentCriteriaField.TotalSpend),
                    Operator = SegmentCriteriaOperator.GreaterThanOrEqual,
                    Value = 150m
                }
            ]
        };
        var criteriaAt100 = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = nameof(SegmentCriteriaField.TotalSpend),
                    Operator = SegmentCriteriaOperator.Equals,
                    Value = 100m
                }
            ]
        };

        (await _evaluator.EvaluateAsync(customer.Id, criteriaOver150)).ShouldBeFalse();
        (await _evaluator.QueryMatchingCustomersAsync(criteriaOver150)).Items.ShouldNotContain(customer.Id);

        (await _evaluator.EvaluateAsync(customer.Id, criteriaAt100)).ShouldBeTrue();
        (await _evaluator.QueryMatchingCustomersAsync(criteriaAt100)).Items.ShouldContain(customer.Id);

        var (_, stats) = await _segmentService.PreviewCriteriaAsync(criteriaAt100, 1, 20);
        stats.TotalRevenue.ShouldBe(100m);
        stats.AverageOrderValue.ShouldBe(100m);
    }

    [Fact]
    public async Task CustomerDetail_ExcludesExpiredGiftCardsAndPreventsCrossCustomerEmailLeakage()
    {
        var customerA = _dataBuilder.CreateCustomer(email: "owner-a@example.com", firstName: "Owner", lastName: "A");
        var customerB = _dataBuilder.CreateCustomer(email: "owner-b@example.com", firstName: "Owner", lastName: "B");

        // Active non-expired card issued to B
        var activeCardB = new GiftCard
        {
            Code = "GC-ACTIVE-B",
            CardType = GiftCardType.Digital,
            InitialBalance = 75m,
            CurrentBalance = 75m,
            CurrencyCode = "USD",
            Status = GiftCardStatus.Active,
            IssuedToCustomerId = customerB.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(30)
        };
        // Expired active-status card issued to B (must NOT count toward balance)
        var expiredCardB = new GiftCard
        {
            Code = "GC-EXPIRED-B",
            CardType = GiftCardType.Digital,
            InitialBalance = 50m,
            CurrentBalance = 50m,
            CurrencyCode = "USD",
            Status = GiftCardStatus.Active,
            IssuedToCustomerId = customerB.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(-1)
        };
        // Card explicitly issued to A whose RecipientEmail happens to match B (must NOT leak to B)
        var cardOwnedByA = new GiftCard
        {
            Code = "GC-OWNED-A",
            CardType = GiftCardType.StoreCredit,
            InitialBalance = 120m,
            CurrentBalance = 120m,
            CurrencyCode = "USD",
            Status = GiftCardStatus.Active,
            IssuedToCustomerId = customerA.Id,
            RecipientEmail = customerB.Email
        };
        // Abandoned checkout explicitly linked to A with B's email (must NOT leak to B)
        var abandonedOwnedByA = new AbandonedCheckout
        {
            CustomerId = customerA.Id,
            Email = customerB.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 99m,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            LastActivityUtc = DateTime.UtcNow
        };

        _fixture.DbContext.GiftCards.AddRange(activeCardB, expiredCardB, cardOwnedByA);
        _fixture.DbContext.AbandonedCheckouts.Add(abandonedOwnedByA);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var detailB = await _profileService.GetCustomerDetailAsync(customerB.Id);
        detailB.ShouldNotBeNull();
        detailB!.TotalGiftCardBalance.ShouldBe(75m);
        detailB.TotalStoreCreditBalance.ShouldBe(0m);
        detailB.GiftCards.Select(g => g.Id).ShouldNotContain(cardOwnedByA.Id);
        detailB.AbandonedCheckouts.Select(a => a.Id).ShouldNotContain(abandonedOwnedByA.Id);
    }

    [Fact]
    public async Task SegmentCriteria_PurchasedProduct_ExcludesCancelledSplitOrders()
    {
        var customer = _dataBuilder.CreateCustomer(email: "cancelled-split@example.com", firstName: "Split", lastName: "Order");
        var warehouse = _dataBuilder.CreateWarehouse("Split WH", "US");
        var shippingOption = _dataBuilder.CreateShippingOption("Std", warehouse, fixedCost: 5m);
        var root = _dataBuilder.CreateProductRoot("Cancelled Jacket");
        var product = _dataBuilder.CreateProduct("Cancelled Jacket", root, price: 90m);
        product.Sku = "CANCEL-JKT";
        var invoice = _dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 95m, customer: customer);
        var cancelledOrder = _dataBuilder.CreateOrder(invoice, warehouse, shippingOption, status: OrderStatus.Cancelled);
        _dataBuilder.CreateLineItem(cancelledOrder, product, quantity: 1);

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var productCriteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = nameof(SegmentCriteriaField.PurchasedProduct),
                    Operator = SegmentCriteriaOperator.Contains,
                    Value = product.ProductRootId
                }
            ]
        };

        (await _evaluator.EvaluateAsync(customer.Id, productCriteria)).ShouldBeFalse();
        (await _evaluator.QueryMatchingCustomersAsync(productCriteria)).Items.ShouldNotContain(customer.Id);
    }

    [Fact]
    public async Task ValidateCriteria_RejectsInvalidNumericCurrencyDateAndInvertedBetweenRanges()
    {
        var badNumeric = await _segmentService.ValidateCriteriaAsync(
        [
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.OrderCount), Operator = SegmentCriteriaOperator.GreaterThan, Value = "not-a-number" }
        ]);
        badNumeric.IsValid.ShouldBeFalse();

        var invertedSpend = await _segmentService.ValidateCriteriaAsync(
        [
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.TotalSpend), Operator = SegmentCriteriaOperator.Between, Value = 500m, Value2 = 100m }
        ]);
        invertedSpend.IsValid.ShouldBeFalse();

        var invertedDates = await _segmentService.ValidateCriteriaAsync(
        [
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.LastOrderDate), Operator = SegmentCriteriaOperator.Between, Value = "2026-12-31", Value2 = "2026-01-01" }
        ]);
        invertedDates.IsValid.ShouldBeFalse();

        var validRange = await _segmentService.ValidateCriteriaAsync(
        [
            new SegmentCriteria { Field = nameof(SegmentCriteriaField.TotalSpend), Operator = SegmentCriteriaOperator.Between, Value = 100m, Value2 = 500m }
        ]);
        validRange.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task BulkTagAndSegmentUpdates_ReportTrueChangedVsSkippedCounts()
    {
        var c1 = _dataBuilder.CreateCustomer(email: "noop-1@example.com", firstName: "One", lastName: "Test");
        c1.SetTags(["VIP"]);
        var c2 = _dataBuilder.CreateCustomer(email: "noop-2@example.com", firstName: "Two", lastName: "Test");
        var manualSegment = _dataBuilder.CreateCustomerSegment("Noop Manual Seg");
        await _dataBuilder.SaveChangesAsync();

        // Adding VIP to c1 (already has VIP) and c2 (does not): 1 succeeded, 1 skipped
        var tagRes = await _profileService.BulkUpdateTagsAsync(new BulkUpdateCustomerTagsParameters
        {
            CustomerIds = [c1.Id, c2.Id],
            AddTags = ["VIP"]
        });
        tagRes.Success.ShouldBeTrue();
        tagRes.ResultObject!.SucceededCount.ShouldBe(1);
        tagRes.ResultObject.SkippedCount.ShouldBe(1);

        // First add both to segment: 2 succeeded, 0 skipped
        var add1 = await _profileService.BulkUpdateSegmentMembershipAsync(new BulkUpdateCustomerSegmentsParameters
        {
            CustomerIds = [c1.Id, c2.Id],
            SegmentId = manualSegment.Id,
            Remove = false
        });
        add1.Success.ShouldBeTrue();
        add1.ResultObject!.SucceededCount.ShouldBe(2);
        add1.ResultObject.SkippedCount.ShouldBe(0);

        // Re-adding both: 0 succeeded, 2 skipped
        var add2 = await _profileService.BulkUpdateSegmentMembershipAsync(new BulkUpdateCustomerSegmentsParameters
        {
            CustomerIds = [c1.Id, c2.Id],
            SegmentId = manualSegment.Id,
            Remove = false
        });
        add2.Success.ShouldBeTrue();
        add2.ResultObject!.SucceededCount.ShouldBe(0);
        add2.ResultObject.SkippedCount.ShouldBe(2);
    }

    #endregion
}
