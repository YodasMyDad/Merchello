using Merchello.Core;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class CustomerDeletePrivacyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomerDeletePrivacyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S10_02_CustomerService_DeleteAsync_ScrubsUnverifiedProductReviews_ReviewInvitations_AndAuditTrailEntries()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Hard Delete Review Product", taxGroup);
        var customer = dataBuilder.CreateCustomer("harddelete@example.com", "Jane", "Privacy");
        // Separate customer's invoice used only to satisfy FK on ReviewInvitation while target customer has zero invoices
        var otherCustomer = dataBuilder.CreateCustomer("other-buyer@example.com", "Other", "Buyer");
        var otherInvoice = dataBuilder.CreateInvoice("other-buyer@example.com", 50m, otherCustomer);
        await dataBuilder.SaveChangesAsync();

        var reviewFactory = _fixture.GetService<ReviewFactory>();
        var review = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Jane Privacy",
            rating: 5,
            body: "Contact me at harddelete@example.com — Jane Privacy.",
            title: "Jane Privacy review",
            authorEmail: "harddelete@example.com",
            reviewerLocation: "Bristol, UK",
            customerId: customer.Id,
            status: ReviewStatus.Approved,
            photosJson: """[{"id":"tok1","storageToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png","url":"/api/merchello/storefront/reviews/photos/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png"}]""");

        var (invitation, _) = reviewFactory.CreateInvitation(
            invoiceId: otherInvoice.Id,
            customerEmail: "harddelete@example.com",
            customerName: "Jane Privacy",
            scheduledForUtc: DateTime.UtcNow.AddDays(1),
            providerAlias: Constants.ReviewProviders.Aliases.Merchello,
            customerId: customer.Id);

        var auditFactory = new AuditTrailEntryFactory();
        var directAudit = auditFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Customer",
            EntityId = customer.Id,
            EntityReference = "harddelete@example.com",
            Action = AuditAction.Updated,
            ActionDescription = "Updated Jane Privacy profile",
            UserEmail = "harddelete@example.com",
            UserName = "Jane Privacy"
        });
        directAudit.IpAddress = "203.0.113.42";
        directAudit.UserAgent = "Mozilla/5.0";
        var relatedAudit = auditFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "ProductReview",
            EntityId = review.Id,
            EntityReference = "harddelete@example.com",
            Action = AuditAction.Created,
            ActionDescription = "Review submitted by Jane Privacy (harddelete@example.com)"
        });

        _fixture.DbContext.ProductReviews.Add(review);
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        _fixture.DbContext.AuditTrailEntries.AddRange(directAudit, relatedAudit);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customerService = _fixture.GetService<ICustomerService>();
        var deleteRes = await customerService.DeleteAsync(customer.Id);
        deleteRes.Success.ShouldBeTrue(string.Join("; ", deleteRes.Messages.Select(m => m.Message)));

        await using var dbCheck = _fixture.CreateDbContext();
        (await dbCheck.Customers.AnyAsync(c => c.Id == customer.Id)).ShouldBeFalse();

        var scrubbedReview = await dbCheck.ProductReviews.SingleAsync(r => r.Id == review.Id);
        scrubbedReview.CustomerId.ShouldBeNull();
        scrubbedReview.AuthorEmail.ShouldBeNull();
        scrubbedReview.AuthorName.ShouldBe("Anonymous");
        scrubbedReview.ReviewerLocation.ShouldBeNull();
        scrubbedReview.PhotosJson.ShouldBeNull();
        scrubbedReview.IsAnonymized.ShouldBeTrue();
        (scrubbedReview.Title ?? string.Empty).ShouldNotContain("Jane Privacy");
        scrubbedReview.Body.ShouldNotContain("harddelete@example.com");
        scrubbedReview.Body.ShouldNotContain("Jane Privacy");

        var scrubbedInv = await dbCheck.ReviewInvitations.SingleAsync(i => i.Id == invitation.Id);
        scrubbedInv.CustomerId.ShouldBeNull();
        scrubbedInv.CustomerEmail.ShouldNotContain("harddelete@example.com");
        scrubbedInv.CustomerName.ShouldBe("Anonymous");
        scrubbedInv.Status.ShouldBe(ReviewInvitationStatus.Cancelled);

        var scrubbedDirectAudit = await dbCheck.AuditTrailEntries.SingleAsync(a => a.Id == directAudit.Id);
        (scrubbedDirectAudit.EntityReference ?? string.Empty).ShouldNotContain("harddelete@example.com");
        (scrubbedDirectAudit.ActionDescription ?? string.Empty).ShouldNotContain("Jane Privacy");
        scrubbedDirectAudit.IpAddress.ShouldBeNull();
        scrubbedDirectAudit.UserAgent.ShouldBeNull();

        var scrubbedRelatedAudit = await dbCheck.AuditTrailEntries.SingleAsync(a => a.Id == relatedAudit.Id);
        (scrubbedRelatedAudit.EntityReference ?? string.Empty).ShouldNotContain("harddelete@example.com");
        (scrubbedRelatedAudit.ActionDescription ?? string.Empty).ShouldNotContain("harddelete@example.com");
        (scrubbedRelatedAudit.ActionDescription ?? string.Empty).ShouldNotContain("Jane Privacy");
    }

    [Fact]
    public async Task S10_04_CustomerService_ScopesOrderCountsAndGuestSearchByActiveStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b",
            StoreCurrencyCode = "EUR"
        })).ResultObject!;

        var dataBuilder = _fixture.CreateDataBuilder();
        var sharedCustomer = dataBuilder.CreateCustomer("shared@example.com", "Shared", "Customer");
        var storeAInvoice = dataBuilder.CreateInvoice("shared@example.com", 100m, sharedCustomer);
        storeAInvoice.StoreId = defaultStore.Id;
        storeAInvoice.BillingAddress.AddressOne = "100 Store A Blvd";
        storeAInvoice.ShippingAddress.AddressOne = "100 Store A Ship";
        var storeBInvoice = dataBuilder.CreateInvoice("shared@example.com", 50m, sharedCustomer);
        storeBInvoice.StoreId = storeB.Id;
        storeBInvoice.BillingAddress.AddressOne = "200 Store B St";
        storeBInvoice.ShippingAddress.AddressOne = "200 Store B Ship";

        // Guest invoice in Store A whose billing email has no matching non-anonymized Customer record
        var anonymizedOwner = dataBuilder.CreateCustomer("anon-owner@example.com", "Anon", "Owner");
        anonymizedOwner.IsAnonymized = true;
        var guestStoreA = dataBuilder.CreateInvoice("guest-only-a@example.com", 75m, anonymizedOwner);
        guestStoreA.StoreId = defaultStore.Id;
        guestStoreA.BillingAddress.Name = "Guest Store A";
        guestStoreA.BillingAddress.Email = "guest-only-a@example.com";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = _fixture.GetService<IStoreContext>();
        var customerService = _fixture.GetService<ICustomerService>();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var dto = await customerService.GetDtoByIdAsync(sharedCustomer.Id);
            dto.ShouldNotBeNull();
            dto.OrderCount.ShouldBe(1);

            var paged = await customerService.GetPagedAsync(new CustomerQueryParameters { Search = "shared@example.com" });
            paged.Items.ShouldHaveSingleItem().OrderCount.ShouldBe(1);

            // Registered customer's Store A invoice addresses must not leak into Store B lookup
            var sharedLookup = await customerService.SearchCustomersAsync(email: "shared@example.com", name: null);
            var sharedHit = sharedLookup.ShouldHaveSingleItem();
            sharedHit.BillingAddress!.AddressOne.ShouldBe("200 Store B St");
            sharedHit.PastShippingAddresses.ShouldNotContain(a => a.AddressOne == "100 Store A Ship");

            // Store A guest-only invoice PII must NOT leak to Store B lookup
            var guestLookup = await customerService.SearchCustomersAsync(email: "guest-only-a@example.com", name: null);
            guestLookup.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task S10_05_ExportCustomerDataAsync_IncludesUnlinkedDraftOrderDeliveriesMatchedByBillingOrShippingEmail()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("dsar-draft@example.com", "Dsar", "Buyer");
        await dataBuilder.SaveChangesAsync();

        var draftBilling = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-BILL-001",
            CustomerId = null,
            CustomerEmail = null,
            Status = DraftOrderStatus.Open,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            BillingAddress = new Address { Name = "Dsar Buyer", Email = "dsar-draft@example.com" },
            ShippingAddress = new Address { Name = "Other Recipient", Email = "other@example.com" }
        };
        var draftShipping = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-SHIP-001",
            CustomerId = null,
            CustomerEmail = null,
            Status = DraftOrderStatus.Open,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            BillingAddress = new Address { Name = "Other Billing", Email = "billing-other@example.com" },
            ShippingAddress = new Address { Name = "Dsar Buyer", Email = "dsar-draft@example.com" }
        };

        var billingDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Topic = "draftorder.sent",
            EntityType = "DraftOrder",
            EntityId = draftBilling.Id,
            EmailRecipients = "alt-recipient-1@example.com",
            EmailSubject = "Draft Quote Billing Match",
            Status = OutboundDeliveryStatus.Succeeded
        };
        var shippingDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Topic = "draftorder.sent",
            EntityType = "DraftOrder",
            EntityId = draftShipping.Id,
            EmailRecipients = "alt-recipient-2@example.com",
            EmailSubject = "Draft Quote Shipping Match",
            Status = OutboundDeliveryStatus.Succeeded
        };

        _fixture.DbContext.DraftOrders.AddRange(draftBilling, draftShipping);
        _fixture.DbContext.OutboundDeliveries.AddRange(billingDelivery, shippingDelivery);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var exportRes = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id,
            IncludeOperationalLogs = true
        });
        exportRes.Success.ShouldBeTrue(string.Join("; ", exportRes.Messages.Select(m => m.Message)));
        var comms = exportRes.ResultObject!.OutboundCommunications;
        comms.ShouldContain(c => c.Id == billingDelivery.Id);
        comms.ShouldContain(c => c.Id == shippingDelivery.Id);
    }
}
