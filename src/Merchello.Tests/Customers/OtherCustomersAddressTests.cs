using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// An order can carry the email address of another customer, such as a partner's wallet or a shared accounts mailbox.
/// The export and the erasure of the buyer leave everything else of that other customer alone.
/// </summary>
[Collection("Integration Tests")]
public class OtherCustomersAddressTests
{
    private const string BuyerEmail = "alex+shop@example.com";
    private const string OtherEmail = "vic+home@example.com";
    private const string GuestEmail = "guest-address@example.com";
    private const string OtherSecret = "Secret-of-Vic";

    private readonly ServiceTestFixture _fixture;
    private readonly TestDataBuilder _builder;
    private readonly List<object> _othersRows = [];

    public OtherCustomersAddressTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _builder = _fixture.CreateDataBuilder();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Export_HoldsNothingOfTheOtherCustomer(bool isEmailOnOrder)
    {
        var (buyer, other, invoice) = await SeedOrderWithAddressOfOtherAsync(isEmailOnOrder);

        var export = await ExportAsync(buyer.Id);

        JsonSerializer.Serialize(export).ShouldNotContain(OtherSecret);
        export.BasketsAndAbandonedCheckouts.ActiveBaskets.ShouldBeEmpty();
        export.BasketsAndAbandonedCheckouts.AbandonedCheckouts.ShouldBeEmpty();
        export.GiftCards.ShouldBeEmpty();
        export.BackInStockSubscriptions.ShouldBeEmpty();
        export.OutboundCommunications.ShouldBeEmpty();

        // The file is for the buyer, so it does not say that the address belongs to an account.
        var notice = export.OmittedData.Where(o => o.Reason.Contains(invoice.InvoiceNumber)).ToList();
        notice.Count.ShouldBe(isEmailOnOrder ? 1 : 0);
        notice.ShouldAllBe(n => !n.Reason.Contains(OtherEmail) && !n.Reason.Contains(other.Id.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Erasure_LeavesTheOtherCustomersRecordsAlone(bool isEmailOnOrder)
    {
        var (buyer, _, invoice) = await SeedOrderWithAddressOfOtherAsync(isEmailOnOrder);
        var before = await ReadAsync(_othersRows);

        var result = await EraseAsync(buyer.Id);

        (await ReadAsync(_othersRows)).ShouldBe(before);
        await using var db = _fixture.CreateDbContext();
        var stored = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        JsonSerializer.Serialize(stored).ShouldNotContain(OtherEmail);
        JsonSerializer.Serialize(stored).ShouldNotContain("vic\\u002Bhome@example.com");
        result.Warnings.Count(w => w.Contains(invoice.InvoiceNumber)).ShouldBe(isEmailOnOrder ? 1 : 0);
    }

    [Fact]
    public async Task HardDelete_LeavesTheOtherCustomersRecordsAlone()
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var other = _builder.CreateCustomer(OtherEmail, "Vic", OtherSecret);
        var ownCheckout = new AbandonedCheckout { CustomerId = buyer.Id, Email = OtherEmail, Status = AbandonedCheckoutStatus.Abandoned };
        _fixture.DbContext.Add(ownCheckout);
        AddRecordsOf(other);
        await SaveAsync();
        var before = await ReadAsync(_othersRows);

        await DeleteAsync(buyer.Id);

        (await ReadAsync(_othersRows)).ShouldBe(before);
        await using var db = _fixture.CreateDbContext();
        (await db.AbandonedCheckouts.AnyAsync(a => a.Id == ownCheckout.Id)).ShouldBeFalse();
    }

    /// <summary>Nobody has an account with this address, so the records it finds are the buyer's.</summary>
    [Fact]
    public async Task GuestRecordsOfAnAddressWithoutAccount_AreStillExportedAndErased()
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        _builder.CreateInvoice(total: 10m, customer: buyer).BillingAddress.Email = GuestEmail;
        var basket = new Basket { BillingAddress = new Address { Email = GuestEmail } };
        var card = new GiftCard { Code = "GC-GUEST", RecipientEmail = GuestEmail, RecipientName = "Alex" };
        var email = CreateEmail(GuestEmail, "Basket", basket.Id);
        _fixture.DbContext.AddRange(basket, card, email);
        await SaveAsync();

        var export = await ExportAsync(buyer.Id);
        export.BasketsAndAbandonedCheckouts.ActiveBaskets.ShouldHaveSingleItem();
        export.GiftCards.ShouldHaveSingleItem().Role.ShouldBe("Recipient");
        export.OutboundCommunications.ShouldHaveSingleItem();

        (await EraseAsync(buyer.Id)).Warnings.ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        (await db.Baskets.AnyAsync()).ShouldBeFalse();
        (await db.GiftCards.SingleAsync()).RecipientEmail.ShouldBeNull();
        (await db.OutboundDeliveries.SingleAsync()).EmailRecipients.ShouldNotBe(GuestEmail);
    }

    /// <summary>An address without account can be on the orders of two customers. Each has a claim to their own records only.</summary>
    [Fact]
    public async Task SharedAddressWithoutAccount_DoesNotReachTheOtherCustomersRecords()
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var other = _builder.CreateCustomer(OtherEmail, "Vic", OtherSecret);
        _builder.CreateInvoice(total: 10m, customer: buyer).BillingAddress.Email = GuestEmail;
        AddRecordsOf(other, address: GuestEmail);
        await SaveAsync();
        var shared = _othersRows.Where(r => r is AuditTrailEntry or McpActionProposal or ProtocolSession or FulfilmentWebhookLog or ProtocolIdempotencyRecord).ToList();
        var owned = _othersRows.Except(shared).ToList();
        var before = await ReadAsync(owned);

        JsonSerializer.Serialize(await ExportAsync(buyer.Id)).ShouldNotContain(OtherSecret);
        await EraseAsync(buyer.Id);

        (await ReadAsync(owned)).ShouldBe(before);
    }

    /// <summary>The buyer's own address goes everywhere, but the record it stands in stays with its owner.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnAddressInTheOtherCustomersRecords_IsTakenOut_AndTheRestStays(bool isErasure)
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var other = _builder.CreateCustomer(OtherEmail, "Vic", OtherSecret);
        AddRecordsOf(other, address: BuyerEmail);
        // Next to the address stands the name of the person it belongs to
        _othersRows.OfType<GiftCard>().Single().RecipientName = "Alex Buyer";
        _othersRows.OfType<ProductReview>().Single().AuthorName = "Alex Buyer";
        _othersRows.OfType<ReviewInvitation>().Single().CustomerName = "Alex Buyer";
        await SaveAsync();

        if (isErasure)
        {
            JsonSerializer.Serialize(await ExportAsync(buyer.Id)).ShouldNotContain(OtherSecret);
            await EraseAsync(buyer.Id);
        }
        else
        {
            await DeleteAsync(buyer.Id);
        }

        await using var db = _fixture.CreateDbContext();
        var checkout = await db.AbandonedCheckouts.SingleAsync();
        checkout.Email.ShouldBeNull();
        checkout.CustomerId.ShouldBe(other.Id);
        checkout.CustomerName.ShouldBe(OtherSecret);
        checkout.BasketId.ShouldNotBeNull();
        (await db.Baskets.SingleAsync()).CustomerId.ShouldBe(other.Id);
        var card = await db.GiftCards.SingleAsync();
        card.RecipientEmail.ShouldBeNull();
        card.RecipientName.ShouldBeNull();
        card.IssuedToCustomerId.ShouldBe(other.Id);
        card.PersonalMessage.ShouldBe(OtherSecret);
        var review = await db.ProductReviews.SingleAsync();
        review.AuthorEmail.ShouldBeNull();
        review.AuthorName.ShouldBe("Anonymous");
        review.CustomerId.ShouldBe(other.Id);
        review.Title.ShouldBe(OtherSecret);
        var invitation = await db.ReviewInvitations.SingleAsync();
        invitation.CustomerEmail.ShouldNotContain(BuyerEmail);
        invitation.CustomerName.ShouldBe("Anonymous");
        (await db.BackInStockSubscriptions.AnyAsync()).ShouldBeFalse("without the address there is nobody to write to");
        (await db.OutboundDeliveries.CountAsync(d => d.EmailRecipients == BuyerEmail)).ShouldBe(0);
    }

    /// <summary>Staff see it before they erase or delete the customer, so it counts what that does.</summary>
    [Fact]
    public async Task Summary_CountsNoRecordsOfTheOtherCustomer()
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var other = _builder.CreateCustomer(OtherEmail, "Vic", OtherSecret);
        AddRecordsOf(other, address: BuyerEmail);
        var draft = _othersRows.OfType<DraftOrder>().Single();
        draft.CustomerEmail = draft.BillingAddress.Email = BuyerEmail;
        _othersRows.OfType<GiftCard>().Single().CurrentBalance = 10m;
        await SaveAsync();

        var summary = (await _fixture.GetService<ICustomerPrivacyService>().GetPrivacySummaryAsync(buyer.Id)).ResultObject.ShouldNotBeNull();

        summary.HardDeleteBlockers.ShouldBeEmpty();
        summary.CanHardDelete.ShouldBeTrue();
        (summary.AbandonedCheckoutCount, summary.GiftCardCount, summary.DraftOrderCount).ShouldBe((0, 0, 0));
        await DeleteAsync(buyer.Id);
    }

    /// <summary>A record without a customer belongs to the one whose address it has.</summary>
    [Fact]
    public async Task Summary_SaysThatAGiftCardOfTheAddressBlocksADelete()
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        _fixture.DbContext.Add(new GiftCard { Code = "GC-GUEST", RecipientEmail = BuyerEmail, CurrentBalance = 10m });
        await SaveAsync();

        var summary = (await _fixture.GetService<ICustomerPrivacyService>().GetPrivacySummaryAsync(buyer.Id)).ResultObject.ShouldNotBeNull();

        summary.GiftCardCount.ShouldBe(1);
        summary.CanHardDelete.ShouldBeFalse();
        (await _fixture.GetService<ICustomerService>().DeleteAsync(buyer.Id)).Success.ShouldBeFalse();
    }

    /// <summary>The address of an account that was merged is the customer's own, also when they are deleted.</summary>
    [Fact]
    public async Task HardDelete_AfterAMerge_LeavesNothingOfTheMergedAddress()
    {
        const string mergedEmail = "former-name@example.com";
        var customer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var merged = _builder.CreateCustomer(mergedEmail, "Alex", "Former");
        _builder.CreateAutomatedSegment(
            $"Only {mergedEmail}",
            [new SegmentCriteria { Field = "Email", Operator = SegmentCriteriaOperator.Equals, Value = mergedEmail }]);
        await SaveAsync();
        var mergeResult = await _fixture.GetService<ICustomerMergeService>().MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = merged.Id,
            TargetCustomerId = customer.Id
        });
        mergeResult.Success.ShouldBeTrue(string.Join("; ", mergeResult.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        _fixture.DbContext.Add(new AbandonedCheckout { Email = mergedEmail, CustomerName = "Alex Former", Status = AbandonedCheckoutStatus.Abandoned });
        _fixture.DbContext.Add(CreateEmail(mergedEmail, "Customer", merged.Id));
        await SaveAsync();

        await DeleteAsync(customer.Id);

        await using var db = _fixture.CreateDbContext();
        (await DatabaseText.FindColumnsContainingAsync(db, "former-name")).ShouldBeEmpty();
        (await DatabaseText.FindColumnsContainingAsync(db, "Former")).ShouldBeEmpty();
    }

    private async Task<(Customer Buyer, Customer Other, Invoice Invoice)> SeedOrderWithAddressOfOtherAsync(bool isEmailOnOrder)
    {
        var buyer = _builder.CreateCustomer(BuyerEmail, "Alex", "Buyer");
        var other = _builder.CreateCustomer(OtherEmail, "Vic", OtherSecret);
        var invoice = _builder.CreateInvoice(total: 10m, customer: buyer);
        invoice.BillingAddress.Email = isEmailOnOrder ? OtherEmail : BuyerEmail;
        invoice.CancellationReason = isEmailOnOrder ? $"Asked by {OtherEmail}" : null;
        AddRecordsOf(other);
        await SaveAsync();
        return (buyer, other, invoice);
    }

    /// <summary>One row in each table that the export or the erasure searches by address.</summary>
    private void AddRecordsOf(Customer other, string? address = null)
    {
        address ??= other.Email;
        var taxGroup = _builder.CreateTaxGroup("Standard", 20m);
        var product = _builder.CreateProduct("Watch", _builder.CreateProductRoot("Watch", taxGroup), price: 10m);
        var invoice = _builder.CreateInvoice(total: 20m, customer: other);
        invoice.BillingAddress.Email = address;
        var basket = new Basket { CustomerId = other.Id, BillingAddress = new Address { Email = address, Name = OtherSecret } };
        _othersRows.AddRange(
        [
            other,
            invoice,
            basket,
            new AbandonedCheckout
            {
                CustomerId = other.Id,
                BasketId = basket.Id,
                Email = address,
                CustomerName = OtherSecret,
                Status = AbandonedCheckoutStatus.Abandoned,
                ExtendedData = new Dictionary<string, object> { ["street"] = OtherSecret }
            },
            new GiftCard { Code = "GC-OTHER", IssuedToCustomerId = other.Id, RecipientEmail = address, RecipientName = OtherSecret, PersonalMessage = OtherSecret },
            new BackInStockSubscription
            {
                CustomerId = other.Id, ProductId = product.Id, ProductRootId = product.ProductRootId, Email = address, NormalizedEmail = address.ToLowerInvariant()
            },
            new ProductReview { ProductRootId = product.ProductRootId, CustomerId = other.Id, AuthorEmail = address, AuthorName = OtherSecret, Title = OtherSecret, Body = "Good", Rating = 5 },
            new ReviewInvitation
            {
                InvoiceId = invoice.Id, CustomerId = other.Id, CustomerEmail = address, CustomerName = OtherSecret, TokenHash = "hash", ProviderAlias = "merchello",
                ScheduledForUtc = DateTime.UtcNow
            },
            new DraftOrder { DraftNumber = "D-OTHER", CustomerId = other.Id, CustomerEmail = other.Email, Notes = OtherSecret },
            CreateEmail(address, "Invoice", invoice.Id),
            CreateEmail(address, "Basket", basket.Id),
            CreateEmail(address, "Customer", other.Id),
            new AuditTrailEntry { EntityType = "Customer", EntityId = other.Id, EntityReference = address, ActionDescription = $"{OtherSecret} changed {address}" },
            new McpActionProposal { Title = $"Discount for {address}", PayloadJson = $"{{\"note\":\"{OtherSecret} {address}\"}}", ExpiresAtUtc = DateTime.UtcNow.AddDays(1) },
            new ProtocolSession { AgentId = "agent", StateJson = $"{{\"email\":\"{address}\"}}" },
            new ProtocolIdempotencyRecord { CompositeKeyHash = "hash", AgentId = "agent", ResponseBody = $"{{\"email\":\"{address}\"}}" },
            new FulfilmentWebhookLog
            {
                ProviderConfigurationId = _builder.CreateFulfilmentProviderConfiguration().Id, MessageId = "message", Payload = $"{{\"email\":\"{address}\"}}"
            }
        ]);
        _fixture.DbContext.AddRange(_othersRows.Where(r => _fixture.DbContext.Entry(r).State == EntityState.Detached));
    }

    private static OutboundDelivery CreateEmail(string recipient, string entityType, Guid entityId) => new()
    {
        DeliveryType = OutboundDeliveryType.Email,
        ConfigurationId = Guid.NewGuid(),
        Topic = "test",
        EntityType = entityType,
        EntityId = entityId,
        Status = OutboundDeliveryStatus.Succeeded,
        EmailRecipients = recipient,
        EmailSubject = OtherSecret,
        EmailBody = OtherSecret
    };

    private async Task SaveAsync()
    {
        await _builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<CustomerDsarExportDto> ExportAsync(Guid customerId)
    {
        var result = await _fixture.GetService<ICustomerPrivacyService>().ExportCustomerDataAsync(
            new ExportCustomerDataParameters { CustomerId = customerId, IncludeOperationalLogs = true });
        result.Success.ShouldBeTrue();
        return result.ResultObject.ShouldNotBeNull();
    }

    private async Task<CustomerErasureResultDto> EraseAsync(Guid customerId)
    {
        var result = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customerId, Reason = "Asked for", AllowEraseWithOpenOrders = true });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject.ShouldNotBeNull();
    }

    private async Task DeleteAsync(Guid customerId)
    {
        var result = await _fixture.GetService<ICustomerService>().DeleteAsync(customerId);
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    /// <summary>What the database holds for these rows, one text per row.</summary>
    private async Task<List<string>> ReadAsync(IEnumerable<object> rows)
    {
        await using var db = _fixture.CreateDbContext();
        List<string> texts = [];
        foreach (var row in rows)
        {
            var id = db.Entry(row).Property("Id").CurrentValue;
            db.ChangeTracker.Clear();
            var stored = await db.FindAsync(row.GetType(), id);
            texts.Add($"{row.GetType().Name}: {(stored == null ? "gone" : JsonSerializer.Serialize(db.Entry(stored).Properties
                .Where(p => p.Metadata.Name != "ConcurrencyToken")
                .ToDictionary(p => p.Metadata.Name, p => p.CurrentValue)))}");
        }

        return texts;
    }
}
