using Merchello.Core.Auditing.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class CustomerLifecycleAndMergeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomerLifecycleAndMergeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ManualCreateAndDuplicateEmailValidation_WorksCorrectly()
    {
        var customerService = _fixture.GetService<ICustomerService>();

        var created = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "Jane.Doe@Example.com",
            FirstName = "Jane",
            LastName = "Doe",
            Phone = "+44 7700 900111",
            TaxExempt = true,
            TaxExemptionNumber = "VAT-1234",
            HasAccountTerms = true,
            PaymentTermsDays = 30,
            CreditLimit = 2500m,
            Tags = ["VIP", "B2B"]
        });

        created.Success.ShouldBeTrue();
        created.ResultObject.ShouldNotBeNull();
        created.ResultObject.Email.ShouldBe("jane.doe@example.com");
        created.ResultObject.TaxExemptionNumber.ShouldBe("VAT-1234");
        created.ResultObject.PaymentTermsDays.ShouldBe(30);
        created.ResultObject.CreditLimit.ShouldBe(2500m);

        var duplicate = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "JANE.DOE@example.com",
            FirstName = "Duplicate"
        });
        duplicate.Success.ShouldBeFalse();
        duplicate.Messages.ShouldContain(m => m.Message!.Contains("already exists", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteAsync_BlocksWhenCustomerHasInvoices_AndSucceedsWithZeroHistoryAndRevokesVault()
    {
        var builder = _fixture.CreateDataBuilder();
        var withInvoice = builder.CreateCustomer("ordered@example.com", "Ordered", "User");
        builder.CreateInvoice(customerEmail: withInvoice.Email, total: 99m, customer: withInvoice);

        var deletable = builder.CreateCustomer("clean@example.com", "Clean", "User");
        var address = new CustomerAddress
        {
            Id = Guid.NewGuid(),
            CustomerId = deletable.Id,
            AddressOne = "10 High St",
            TownCity = "London",
            CountryCode = "GB"
        };
        _fixture.DbContext.CustomerAddresses.Add(address);

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = deletable.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_delete_test",
            ProviderCustomerId = "cus_delete_test",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Visa •••• 4242"
        };
        _fixture.DbContext.SavedPaymentMethods.Add(savedMethod);

        var basket = builder.CreateBasket(deletable.Id, "USD", "$");
        _fixture.DbContext.Baskets.Add(basket);

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Targeted",
            Status = DiscountStatus.Active
        };
        discount.SetEligibilityRules([
            new DiscountEligibilityRule
            {
                EligibilityType = DiscountEligibilityType.SpecificCustomers,
                EligibilityIds = System.Text.Json.JsonSerializer.Serialize(new[] { deletable.Id })
            }
        ]);
        _fixture.DbContext.Discounts.Add(discount);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.DeleteAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var spMock = new Mock<IServiceProvider>();
        spMock
            .Setup(sp => sp.GetService(typeof(ISavedPaymentMethodService)))
            .Returns(savedMethodServiceMock.Object);

        var customerService = new CustomerService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<ILogger<CustomerService>>(),
            spMock.Object);

        // Customer with invoice must fail hard-delete
        var blocked = await customerService.DeleteAsync(withInvoice.Id);
        blocked.Success.ShouldBeFalse();
        blocked.Messages.ShouldContain(m => m.Message!.Contains("GDPR", StringComparison.OrdinalIgnoreCase));

        // Customer with zero financial/legal history succeeds, revokes vault method, cleans basket & eligibility rule
        var deleted = await customerService.DeleteAsync(deletable.Id);
        deleted.Success.ShouldBeTrue();
        savedMethodServiceMock.Verify(s => s.DeleteAsync(savedMethod.Id, It.IsAny<CancellationToken>()), Times.Once);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Customers.FindAsync(deletable.Id)).ShouldBeNull();
        (await _fixture.DbContext.Baskets.AnyAsync(b => b.CustomerId == deletable.Id)).ShouldBeFalse();
        var updatedDiscount = await _fixture.DbContext.Discounts.AsNoTracking().FirstAsync(d => d.Id == discount.Id);
        (updatedDiscount.EligibilityRulesJson ?? string.Empty).ShouldNotContain(deletable.Id.ToString());
    }

    [Fact]
    public async Task DeleteAsync_BlocksWhenCustomerHasActiveBalanceGiftCardOrSubscription()
    {
        var builder = _fixture.CreateDataBuilder();
        var giftCardOwner = builder.CreateCustomer("gc@example.com");
        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-ACTIVE-1",
            InitialBalance = 50m,
            CurrentBalance = 25m,
            Status = GiftCardStatus.Active,
            IssuedToCustomerId = giftCardOwner.Id
        });

        var subscriber = builder.CreateCustomer("sub@example.com");
        var productRoot = builder.CreateProductRoot("Plan");
        var product = builder.CreateProduct("Plan Monthly", productRoot, 20m);
        _fixture.DbContext.Subscriptions.Add(new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = subscriber.Id,
            ProductId = product.Id,
            PlanName = "Monthly",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_123",
            Status = SubscriptionStatus.Active,
            Amount = 20m
        });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customerService = _fixture.GetService<ICustomerService>();

        (await customerService.DeleteAsync(giftCardOwner.Id)).Success.ShouldBeFalse();
        (await customerService.DeleteAsync(subscriber.Id)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task MergeAsync_TransfersRecordsDeduplicatesUniqueIndexesReSignsDownloadsAndRewritesEligibility()
    {
        var builder = _fixture.CreateDataBuilder();
        var sourceMemberKey = Guid.NewGuid();
        var source = builder.CreateCustomer("guest-source@example.com", "Alex", "Guest");
        source.MemberKey = sourceMemberKey;
        source.Notes = "Source note";
        source.AcceptsMarketing = true;

        var target = builder.CreateCustomer("member-target@example.com", "Alex", "Canonical");
        target.MemberKey = null;
        target.Notes = "Target note";
        target.AcceptsMarketing = false;

        var sourceInvoice = builder.CreateInvoice(customerEmail: source.Email, total: 120m, customer: source);
        var segment = builder.CreateCustomerSegment("VIP");
        _fixture.DbContext.CustomerSegmentMembers.AddRange(
            new CustomerSegmentMember { Id = Guid.NewGuid(), SegmentId = segment.Id, CustomerId = source.Id },
            new CustomerSegmentMember { Id = Guid.NewGuid(), SegmentId = segment.Id, CustomerId = target.Id });

        // Duplicate SavedPaymentMethod (same ProviderAlias + ProviderMethodId) + unique one
        _fixture.DbContext.SavedPaymentMethods.AddRange(
            new SavedPaymentMethod
            {
                Id = Guid.NewGuid(),
                CustomerId = target.Id,
                ProviderAlias = "stripe",
                ProviderMethodId = "pm_shared_1",
                MethodType = SavedPaymentMethodType.Card,
                DisplayLabel = "Visa 4242"
            },
            new SavedPaymentMethod
            {
                Id = Guid.NewGuid(),
                CustomerId = source.Id,
                ProviderAlias = "stripe",
                ProviderMethodId = "pm_shared_1",
                MethodType = SavedPaymentMethodType.Card,
                DisplayLabel = "Visa 4242"
            },
            new SavedPaymentMethod
            {
                Id = Guid.NewGuid(),
                CustomerId = source.Id,
                ProviderAlias = "stripe",
                ProviderMethodId = "pm_unique_source",
                MethodType = SavedPaymentMethodType.Card,
                DisplayLabel = "Mastercard 1111"
            });

        // Digital DownloadLink owned by source -> must be transferred & HMAC re-signed for target
        var downloadLinkFactory = _fixture.GetService<DownloadLinkFactory>();
        var downloadLink = downloadLinkFactory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = sourceInvoice.Id,
            LineItemId = Guid.NewGuid(),
            CustomerId = source.Id,
            MediaId = "media-ebook-01",
            FileName = "ebook.pdf",
            ExpiryDays = 30,
            MaxDownloads = 5
        });
        var originalToken = downloadLink.Token;
        _fixture.DbContext.DownloadLinks.Add(downloadLink);

        // SpecificCustomers eligibility rule referencing source
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Loyalty",
            Status = DiscountStatus.Active
        };
        discount.SetEligibilityRules([
            new DiscountEligibilityRule
            {
                EligibilityType = DiscountEligibilityType.SpecificCustomers,
                EligibilityIds = System.Text.Json.JsonSerializer.Serialize(new[] { source.Id })
            }
        ]);
        _fixture.DbContext.Discounts.Add(discount);

        var upsellRule = new UpsellRule
        {
            Id = Guid.NewGuid(),
            Name = "Merge Test Upsell",
            Heading = "You may also like",
            Status = UpsellStatus.Active
        };
        _fixture.DbContext.UpsellRules.Add(upsellRule);

        var upsellEvent = new UpsellEvent
        {
            Id = Guid.NewGuid(),
            UpsellRuleId = upsellRule.Id,
            EventType = UpsellEventType.Impression,
            DisplayLocation = UpsellDisplayLocation.Checkout,
            CustomerId = source.Id,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.UpsellEvents.Add(upsellEvent);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var mergeService = _fixture.GetService<ICustomerMergeService>();

        // Dry-run preview
        var preview = await mergeService.PreviewMergeAsync(source.Id, target.Id);
        preview.Success.ShouldBeTrue();
        preview.ResultObject!.InvoicesToTransfer.ShouldBe(1);
        preview.ResultObject.SavedPaymentMethodsToTransfer.ShouldBe(1);
        preview.ResultObject.DuplicatePaymentMethodsToSkip.ShouldBe(1);
        preview.ResultObject.DuplicateSegmentMembershipsToSkip.ShouldBe(1);
        preview.ResultObject.DownloadLinksToReSignCount.ShouldBe(1);
        preview.ResultObject.EligibilityRulesToUpdate.ShouldBe(1);

        // Execute merge
        var merged = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            MarketingStrategy = MergeMarketingStrategy.OptInIfEither,
            NotesStrategy = MergeNotesStrategy.AppendSource,
            ReSignDownloadLinks = true,
            ActorUserName = "admin"
        });

        merged.Success.ShouldBeTrue();
        merged.ResultObject.ShouldNotBeNull();
        merged.ResultObject.InvoicesTransferred.ShouldBe(1);
        merged.ResultObject.SavedPaymentMethodsTransferred.ShouldBe(1);
        merged.ResultObject.DuplicatePaymentMethodsSkipped.ShouldBe(1);
        merged.ResultObject.ReSignedDownloadLinkCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();

        // Source deleted; target auto-adopted MemberKey, opted into marketing, merged notes
        (await _fixture.DbContext.Customers.FindAsync(source.Id)).ShouldBeNull();
        var survivingTarget = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == target.Id);
        survivingTarget.MemberKey.ShouldBe(sourceMemberKey);
        survivingTarget.AcceptsMarketing.ShouldBeTrue();
        survivingTarget.Notes!.ShouldContain("Target note");
        survivingTarget.Notes!.ShouldContain("Source note");

        // Invoice transferred
        var migratedInvoice = await _fixture.DbContext.Invoices.AsNoTracking().FirstAsync(i => i.Id == sourceInvoice.Id);
        migratedInvoice.CustomerId.ShouldBe(target.Id);

        // Saved payment methods deduplicated (2 total: pm_shared_1 + pm_unique_source)
        var targetMethods = await _fixture.DbContext.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.CustomerId == target.Id).ToListAsync();
        targetMethods.Count.ShouldBe(2);

        // Segment memberships deduplicated (1 row)
        (await _fixture.DbContext.CustomerSegmentMembers.AsNoTracking()
            .CountAsync(m => m.CustomerId == target.Id)).ShouldBe(1);

        // DownloadLink transferred and HMAC re-signed cleanly for target
        var migratedLink = await _fixture.DbContext.DownloadLinks.AsNoTracking().FirstAsync(d => d.Id == downloadLink.Id);
        migratedLink.CustomerId.ShouldBe(target.Id);
        migratedLink.Token.ShouldNotBe(originalToken);
        migratedLink.Token.ShouldBe(downloadLinkFactory.ReSignToken(migratedLink, target.Id));

        var digitalService = _fixture.GetService<IDigitalProductService>();
        var validated = await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters
        {
            Token = migratedLink.Token,
            CustomerId = target.Id
        });
        validated.Success.ShouldBeTrue();

        // Eligibility rule rewritten from source ID to target ID
        var updatedDiscount = await _fixture.DbContext.Discounts.AsNoTracking().FirstAsync(d => d.Id == discount.Id);
        (updatedDiscount.EligibilityRulesJson ?? string.Empty).ShouldContain(target.Id.ToString());
        (updatedDiscount.EligibilityRulesJson ?? string.Empty).ShouldNotContain(source.Id.ToString());

        // Audit trail written
        (await _fixture.DbContext.AuditTrailEntries.AsNoTracking()
            .AnyAsync(a => a.EntityId == target.Id && a.EntityType == "Customer")).ShouldBeTrue();
    }

    [Fact]
    public async Task MergeAsync_DualMemberKeyConflict_RequiresExplicitStrategy()
    {
        var builder = _fixture.CreateDataBuilder();
        var memberA = Guid.NewGuid();
        var memberB = Guid.NewGuid();
        var source = builder.CreateCustomer("member-a@example.com");
        source.MemberKey = memberA;
        var target = builder.CreateCustomer("member-b@example.com");
        target.MemberKey = memberB;

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var mergeService = _fixture.GetService<ICustomerMergeService>();

        // Omitting strategy must fail with conflict
        var conflictResult = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            MemberKeyStrategy = null
        });
        conflictResult.Success.ShouldBeFalse();
        conflictResult.Messages.ShouldContain(m => m.Message!.Contains("Conflict:", StringComparison.OrdinalIgnoreCase));

        // Explicit TakeSource succeeds and updates target's MemberKey
        var resolved = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            MemberKeyStrategy = MergeMemberKeyStrategy.TakeSource
        });
        resolved.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var surviving = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == target.Id);
        surviving.MemberKey.ShouldBe(memberA);
    }

    [Fact]
    public async Task DeleteAsync_CleansUpAbandonedCheckoutsAndOutboundDeliveries()
    {
        var builder = _fixture.CreateDataBuilder();
        var deletable = builder.CreateCustomer("cleanup@example.com", "Clean", "Delete");
        var basket = builder.CreateBasket(deletable.Id, "USD", "$");
        _fixture.DbContext.Baskets.Add(basket);

        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = basket.Id,
            CustomerId = deletable.Id,
            Email = deletable.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-1)
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);

        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Status = OutboundDeliveryStatus.Succeeded,
            Topic = "checkout.abandoned.first",
            EntityType = "AbandonedCheckout",
            EntityId = abandoned.Id,
            EmailRecipients = deletable.Email,
            EmailSubject = "Cart",
            EmailBody = "<p>Cart</p>"
        };
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customerService = _fixture.GetService<ICustomerService>();
        var result = await customerService.DeleteAsync(deletable.Id);
        result.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.AbandonedCheckouts.AnyAsync(a => a.Id == abandoned.Id)).ShouldBeFalse();
        (await _fixture.DbContext.OutboundDeliveries.AnyAsync(d => d.Id == delivery.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task MergeAsync_TransfersGuestAbandonedCheckoutsAndExpiresBasketlessOnes()
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("guest-abandoned@example.com", "Guest", "One");
        var target = builder.CreateCustomer("canonical@example.com", "Canonical", "One");
        var sourceBasket = builder.CreateBasket(source.Id, "USD", "$");
        var targetBasket = builder.CreateBasket(target.Id, "USD", "$");
        _fixture.DbContext.Baskets.AddRange(sourceBasket, targetBasket);

        // Guest abandoned checkout matching source email (CustomerId == null)
        var guestAbandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = sourceBasket.Id,
            CustomerId = null,
            Email = source.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            RecoveryToken = "guest-token-to-revoke"
        };
        _fixture.DbContext.AbandonedCheckouts.Add(guestAbandoned);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var merged = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            ActorUserName = "admin"
        });
        merged.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var updatedAbandoned = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == guestAbandoned.Id);
        updatedAbandoned.CustomerId.ShouldBe(target.Id);
        updatedAbandoned.Status.ShouldBe(AbandonedCheckoutStatus.Expired);
        updatedAbandoned.RecoveryToken.ShouldBeNull();
    }

    [Fact]
    public async Task MergeAsync_ForUserLimitedToSomeStores_IsRefusedAndChangesNothing()
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("source@example.com");
        var target = builder.CreateCustomer("target@example.com");
        var invoice = builder.CreateInvoice(customerEmail: source.Email, customer: source);
        var delivery = AddEmailDelivery(source.Email);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var limited = new StoreContext();
        limited.SetStore(Guid.Empty, "all", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);
        limited.SetAllowedStores([Guid.NewGuid()], includesDefaultStore: false);
        var result = await new CustomerMergeService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<DownloadLinkFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<ILogger<CustomerMergeService>>(),
            storeContext: limited).MergeAsync(new MergeCustomersParameters { SourceCustomerId = source.Id, TargetCustomerId = target.Id });

        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull();
        result.Messages.ShouldContain(x => x.Message!.Contains("access to all active stores"));
        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync(x => x.Id == source.Id || x.Id == target.Id)).ShouldBe(2);
        (await db.Invoices.SingleAsync(x => x.Id == invoice.Id)).CustomerId.ShouldBe(source.Id);
        (await db.OutboundDeliveries.SingleAsync(x => x.Id == delivery)).EntityId.ShouldBeNull();
        (await db.AuditTrailEntries.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task MergeAsync_LinksDeliveriesToTheExactAddressOnly()
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("bob@x.com");
        var target = builder.CreateCustomer("robert@x.com");
        var exact = AddEmailDelivery("shop@x.com, Bob@x.com");
        var longerStart = AddEmailDelivery("notbob@x.com");
        var longerEnd = AddEmailDelivery("bob@x.com.au");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _fixture.GetService<ICustomerMergeService>().MergeAsync(
            new MergeCustomersParameters { SourceCustomerId = source.Id, TargetCustomerId = target.Id });

        result.Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        var linkedTo = await db.OutboundDeliveries.ToDictionaryAsync(x => x.Id, x => x.EntityId);
        linkedTo[exact].ShouldBe(target.Id);
        linkedTo[longerStart].ShouldBeNull();
        linkedTo[longerEnd].ShouldBeNull();
    }

    private Guid AddEmailDelivery(string recipients)
    {
        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Status = OutboundDeliveryStatus.Succeeded,
            Topic = "custom.contact",
            EmailRecipients = recipients
        };
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        return delivery.Id;
    }
}
