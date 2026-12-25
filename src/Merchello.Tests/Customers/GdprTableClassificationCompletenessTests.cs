using System.Globalization;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Erases and deletes a customer whose address is in every column <see cref="GdprDataManifest"/> says an erasure
/// clears, and looks for that address in every text column of every table afterwards.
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

    [Fact]
    public async Task S14_05_EraseCustomerAsync_LeavesNoTraceOfTheCustomerInAnyStringColumnOfAnyTable()
    {
        var (customer, marker, _) = await SeedCustomerInEveryErasedColumnAsync();

        // The marker must be gone from EVERY string column of EVERY table after the real erasure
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

    [Fact]
    public async Task DsarExport_HoldsEveryKindOfRecord_OrSaysWhatItLeavesOut()
    {
        var (customer, _, _) = await SeedCustomerInEveryErasedColumnAsync();

        var exported = await _fixture.GetService<ICustomerPrivacyService>().ExportCustomerDataAsync(
            new ExportCustomerDataParameters { CustomerId = customer.Id, IncludeOperationalLogs = true });

        exported.Success.ShouldBeTrue(exported.Messages.FirstOrDefault()?.Message);
        var export = JsonSerializer.SerializeToElement(exported.ResultObject!);
        var omitted = exported.ResultObject!.OmittedData.Select(o => o.RecordType).ToList();
        exported.ResultObject.OmittedData.ShouldAllBe(o => o.Reason.Length > 20);
        List<string> problems = [];
        foreach (var (table, source) in GdprDataManifest.DsarSources)
        {
            if (source.StartsWith("omitted: ", StringComparison.Ordinal))
            {
                if (!omitted.Contains(source["omitted: ".Length..]))
                {
                    problems.Add($"{table}: the export does not say that it leaves out '{source["omitted: ".Length..]}'");
                }
            }
            else if (!HoldsRecords(export, source.Split('.')))
            {
                problems.Add($"{table}: nothing in {source}");
            }
        }

        problems.ShouldBeEmpty(string.Join("\n", problems));
    }

    /// <summary>Whether a property, at any depth and in any item of a list on the way, has something in it.</summary>
    private static bool HoldsRecords(JsonElement element, ReadOnlySpan<string> path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (HoldsRecords(item, path))
                {
                    return true;
                }
            }

            return false;
        }

        return path.Length == 0
            ? element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            : element.ValueKind == JsonValueKind.Object && element.TryGetProperty(path[0], out var child) && HoldsRecords(child, path[1..]);
    }

    /// <summary>
    /// A customer with a row in every table that can hold their data, and their address in every column an erasure clears.
    /// </summary>
    private async Task<(Customer Customer, string Marker, string Email)> SeedCustomerInEveryErasedColumnAsync()
    {
        var marker = $"gdprmk{Guid.NewGuid():N}"[..14];
        var email = $"{marker}@example.test";

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 5m);
        var customer = builder.CreateCustomer(email, $"Mark{marker}", marker);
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
            Name = $"Mark{marker} {marker}",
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
            CustomerName = $"Mark{marker} {marker}",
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
            CancellationReason = $"Cancelled by Mark{marker} {marker}",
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
            CustomerName = $"Mark{marker} {marker}",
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
            AuthorName = $"Mark{marker} {marker}",
            AuthorEmail = email,
            ReviewerLocation = $"{marker} City",
            Rating = 5,
            Title = $"Review by Mark{marker} {marker}",
            Body = $"Contact me at {email} - Mark{marker} {marker}",
            MerchantReply = $"Thanks Mark{marker} {marker}!",
            PhotosJson = $"[{{\"Id\":\"p1\",\"Url\":\"/api/merchello/reviews/photos/tok1\",\"StorageToken\":\"tok1\",\"AltText\":\"Mark{marker} {marker} review photo\"}}]",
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
            EmailBody = $"Hello Mark{marker} {marker}",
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
            EmailBody = $"Review link for Mark{marker} {marker}",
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
            CustomerNotes = $"Customer return note for Mark{marker} {marker}",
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
                    CustomerComments = $"Returned by Mark{marker} {marker} ({email})"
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
            RequestBody = $"{{\"customer\":\"Mark{marker} {marker}\",\"email\":\"{email}\"}}",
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
            EmailSubject = $"New return from Mark{marker} {marker}",
            EmailBody = $"Customer {email} requested return {marker}",
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow
        });

        AddRemainingRecords(builder, customer, invoice, order, subVariant, basket, marker, email);
        FillErasedColumns(marker, email);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await using (var seeded = _fixture.CreateDbContext())
        {
            var seededColumns = await FindColumnsContainingAsync(seeded, marker);
            GdprDataManifest.ErasedColumns
                .SelectMany(table => table.Value.Split(' ').Select(column => $"{table.Key}.{column}"))
                .Except(seededColumns)
                .ShouldBeEmpty("Every erased column must hold the customer's address first, or this test proves nothing about it. Add it to the test data.");
        }

        return (customer, marker, email);
    }

    [Fact]
    public async Task HardDelete_LeavesNoTraceOfTheCustomerInAnyTextColumnOfAnyTable()
    {
        var marker = $"gdprmk{Guid.NewGuid():N}"[..14];
        var email = $"{marker}@example.test";
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email, $"Mark{marker}", marker);
        customer.Phone = $"+44 {marker}";
        var product = builder.CreateProduct("Watch", builder.CreateProductRoot("Watch"), 20m);

        var basket = builder.CreateBasket(customer.Id);
        FillAddress(basket.BillingAddress, marker, email);
        _fixture.DbContext.Baskets.Add(basket);
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout { Id = Guid.NewGuid(), BasketId = basket.Id, CustomerId = customer.Id, Email = email });
        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress { Id = Guid.NewGuid(), CustomerId = customer.Id, CountryCode = "GB" });
        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = Guid.NewGuid(), DeliveryType = OutboundDeliveryType.Email, Topic = "customer.created", EntityType = "Customer", EntityId = customer.Id
        });
        _fixture.DbContext.ProtocolSessions.Add(new ProtocolSession { Id = Guid.NewGuid(), LinkedCartId = basket.Id, AgentId = "agent", StateJson = $"{{\"email\":\"{email}\"}}" });
        AddRecordsWithoutHistory(builder, customer, product, marker, email);
        FillErasedColumns(marker, email);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var deleted = await _fixture.GetService<ICustomerService>().DeleteAsync(customer.Id);

        deleted.Success.ShouldBeTrue(string.Join("; ", deleted.Messages.Select(m => m.Message)));
        await using var verifyDb = _fixture.CreateDbContext();
        (await FindColumnsContainingAsync(verifyDb, marker)).ShouldBeEmpty();
    }

    /// <summary>One row for every table in the manifest that the test above does not fill itself.</summary>
    private void AddRemainingRecords(
        TestDataBuilder builder,
        Customer customer,
        Invoice invoice,
        Order order,
        Product product,
        Basket basket,
        string marker,
        string email)
    {
        var db = _fixture.DbContext;
        AddRecordsWithoutHistory(builder, customer, product, marker, email);
        customer.ExtendedData["source"] = $"Met {email}";
        order.CancellationReason = $"Asked by {email}";
        order.FulfilmentErrorMessage = $"No such address: {email}";
        order.CustomPropertiesJson = $"{{\"Engraving\":\"For {marker}\"}}";
        order.ProtectedExtendedDataJson = $"{{\"Review\":\"{email}\"}}";
        invoice.TagsJson = $"[\"{marker}\"]";
        basket.CustomPropertiesJson = $"{{\"Engraving\":\"For {marker}\"}}";
        basket.LineItems.Add(new LineItem { Name = "Watch", Sku = "W-1", Quantity = 1, CustomPropertiesJson = $"{{\"Engraving\":\"{marker}\"}}" });

        var line = builder.CreateLineItem(order, name: "Watch", quantity: 1, amount: 5m, isTaxable: false, taxRate: 0m);
        line.CustomPropertiesJson = $"{{\"Engraving\":\"{marker}\"}}";
        line.ProtectedExtendedDataJson = $"{{\"Proof\":\"{email}\"}}";
        order.Shipments!.Single().LineItems.Add(new LineItem { Name = "Watch", Sku = "W-1", Quantity = 1, CustomPropertiesJson = $"{{\"Engraving\":\"{marker}\"}}" });

        db.Add(new DownloadLink { Id = Guid.NewGuid(), CustomerId = customer.Id, InvoiceId = invoice.Id, LineItemId = line.Id, MediaId = "1", FileName = "manual.pdf" });
        db.Add(new ProtocolSession { Id = Guid.NewGuid(), InvoiceId = invoice.Id, AgentId = "agent", StateJson = $"{{\"email\":\"{email}\"}}" });

        db.Add(new DiscountUsage { CustomerId = customer.Id, InvoiceId = invoice.Id, Discount = new Discount { Name = "Used" } });
        db.Add(new DiscountCouponCode { Code = "ONCE", RedeemedByCustomerId = customer.Id, Discount = new Discount { Name = "Coupon" } });
        db.Add(new UpsellEvent { Id = Guid.NewGuid(), CustomerId = customer.Id, UpsellRule = new UpsellRule { Name = "Seen" } });

        var card = new GiftCard { Code = "GC-1", IssuedToCustomerId = customer.Id };
        db.Add(card);
        db.Add(new GiftCardTransaction { GiftCardId = card.Id, Amount = 5m, BalanceAfter = 5m });

        var draft = new DraftOrder { DraftNumber = "D-1", CustomerId = customer.Id, LineItems = [new DraftOrderLineItem { Name = "Watch" }] };
        FillAddress(draft.BillingAddress, marker, email);
        FillAddress(draft.ShippingAddress, marker, email);
        db.Add(draft);

    }

    /// <summary>Records that do not stop a hard delete.</summary>
    private void AddRecordsWithoutHistory(TestDataBuilder builder, Customer customer, Product product, string marker, string email)
    {
        var db = _fixture.DbContext;
        var mappings = $"[{{\"columnIndex\":0,\"sourceHeader\":\"Email\",\"targetField\":\"Email\",\"sampleValues\":[\"{email}\"]}}]";

        db.Add(new SavedPaymentMethod { CustomerId = customer.Id, ProviderAlias = "manual" });
        db.Add(new BackInStockSubscription
        {
            CustomerId = customer.Id, ProductId = product.Id, ProductRootId = product.ProductRootId, Email = email, NormalizedEmail = email
        });
        db.Add(new ProtocolIdempotencyRecord { CompositeKeyHash = "hash", AgentId = "agent", ResponseBody = $"{{\"email\":\"{email}\"}}" });
        db.Add(new AuditTrailEntry { EntityType = "Customer", EntityId = customer.Id, ChangesJson = $"[\"{marker}\"]" });
        db.Add(new FulfilmentWebhookLog
        {
            ProviderConfigurationId = builder.CreateFulfilmentProviderConfiguration().Id, MessageId = "message", Payload = $"{{\"email\":\"{email}\"}}"
        });
        db.Add(new McpActionProposal
        {
            TargetIdsJson = $"[\"{customer.Id}\"]",
            PayloadJson = $"{{\"email\":\"{email}\"}}",
            PreviewJson = $"{{\"email\":\"{email}\"}}",
            ResultJson = $"{{\"email\":\"{email}\"}}",
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1)
        });

        db.Add(new Discount { Name = $"10% for {email}", Description = $"Promised to {email}" });
        db.Add(new UpsellRule { Name = $"Offer for {email}", Description = $"Promised to {email}" });
        builder.CreateAutomatedSegment(
            $"Only {email}",
            [new SegmentCriteria { Field = "Email", Operator = SegmentCriteriaOperator.Equals, Value = email }],
            description: $"Asked by {email}");

        db.Add(new DataSyncMappingPreset { Name = "Preset", EntityType = DataSyncEntityType.Customers, ColumnMappingsJson = mappings });
        db.Add(new DataSyncSession
        {
            EntityType = DataSyncEntityType.Customers,
            Status = DataSyncSessionStatus.Validated,
            HeadersJson = $"[\"{email}\"]",
            ColumnMappingsJson = mappings,
            CellOverridesJson = $"[{{\"rowNumber\":2,\"field\":\"Email\",\"value\":\"{email}\"}}]",
            TransformsJson = $"[{{\"value\":\"{email}\"}}]",
            OptionsJson = $"{{\"note\":\"{email}\"}}",
            FileHealthJson = $"{{\"note\":\"{email}\"}}",
            LastValidationJson = $"{{\"note\":\"{email}\"}}",
            DryRunPreviewJson = $"{{\"note\":\"{email}\"}}"
        });
        db.Add(new DataSyncRun
        {
            EntityType = DataSyncEntityType.Customers,
            Direction = DataSyncDirection.Import,
            Status = DataSyncRunStatus.Completed,
            OptionsJson = $"{{\"isSnapshot\":true,\"columnMappings\":{mappings},\"cellOverrides\":[{{\"rowNumber\":2,\"field\":\"Email\",\"value\":\"{email}\"}}]}}",
            SummaryJson = $"{{\"note\":\"{email}\"}}",
            Records = [new DataSyncRunRecord { EntityKind = "Customer", EntityId = customer.Id }],
            Issues = [new DataSyncIssue { Code = "phone" }]
        });
    }

    /// <summary>Puts the customer's address in every erased column of the new rows that does not hold it yet.</summary>
    private void FillErasedColumns(string marker, string email)
    {
        foreach (var entry in _fixture.DbContext.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
        {
            if (entry.Metadata.GetTableName() is not { } table ||
                !GdprDataManifest.ErasedColumns.TryGetValue(table, out var erased) ||
                entry.Metadata.IsOwned() ||
                entry.Entity is Core.Customers.Models.CustomerSegment or Discount or UpsellRule)
            {
                continue;
            }

            var columns = erased.Split(' ');
            foreach (var property in entry.Properties.Where(
                         p => columns.Contains(p.Metadata.GetColumnName(StoreObjectIdentifier.Table(table)))))
            {
                if (property.CurrentValue is Dictionary<string, object> data)
                {
                    data["remark"] = $"Mentions {email}";
                }
                else if (property.Metadata.ClrType == typeof(string) &&
                         !(property.CurrentValue?.ToString() ?? string.Empty).Contains(marker, StringComparison.Ordinal))
                {
                    property.CurrentValue = property.Metadata.GetMaxLength() < email.Length ? marker : email;
                }
            }
        }
    }

    private static void FillAddress(Address address, string marker, string email)
    {
        address.Name = $"Mark{marker} {marker}";
        address.Company = $"{marker} Ltd";
        address.AddressOne = $"1 {marker} Road";
        address.AddressTwo = $"Flat {marker}";
        address.TownCity = $"{marker} Town";
        address.PostalCode = marker;
        address.Country = "United Kingdom";
        address.CountryCode = "GB";
        address.Phone = $"+44 {marker}";
        address.Email = email;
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
                        hits.Add($"{table.Name}.{column.Name}");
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
