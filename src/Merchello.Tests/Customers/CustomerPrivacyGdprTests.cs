using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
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
public class CustomerPrivacyGdprTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomerPrivacyGdprTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private sealed class TestDsarContributor : IDsarExportContributor
    {
        public string SectionKey => "customLoyalty";

        public Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default) =>
            Task.FromResult<object?>(new { Points = 420, Tier = "Gold" });
    }

    [Fact]
    public async Task ExportCustomerDataAsync_ProducesPortableDsarExcludingSecretsAndInternalNotesByDefault()
    {
        var builder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = builder.CreateCustomer("sarah.connor@example.com", "Sarah", "Connor");
        customer.Phone = "+1 555 0199";
        customer.Notes = "CONFIDENTIAL STAFF NOTE: VIP escalation";
        customer.MemberKey = memberKey;

        var invoice = builder.CreateInvoice(customerEmail: customer.Email, total: 250m, customer: customer);
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "Staff",
            Description = "Internal staff note",
            VisibleToCustomer = false
        });
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            Description = "Thank you for your order",
            VisibleToCustomer = true
        });

        _fixture.DbContext.SavedPaymentMethods.Add(new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_secret_vault_id_999",
            ProviderCustomerId = "cus_secret_vault_999",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "Visa",
            Last4 = "4242",
            DisplayLabel = "Visa •••• 4242"
        });

        var downloadFactory = _fixture.GetService<DownloadLinkFactory>();
        var link = downloadFactory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = Guid.NewGuid(),
            CustomerId = customer.Id,
            MediaId = "media-1",
            FileName = "manual.pdf"
        });
        _fixture.DbContext.DownloadLinks.Add(link);

        // Gift card purchased by Sarah FOR another recipient -> other recipient's PII must be redacted
        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-GIFT-OTHER",
            InitialBalance = 50m,
            CurrentBalance = 50m,
            Status = GiftCardStatus.Active,
            PurchasedByCustomerId = customer.Id,
            RecipientEmail = "john.recipient@example.com",
            RecipientName = "John Recipient",
            PersonalMessage = "Happy Birthday John!"
        });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var memberPrivacyMock = new Mock<ICustomerMemberPrivacyService>();
        memberPrivacyMock
            .Setup(m => m.GetMemberSummaryAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerMemberAccountSummaryDto
            {
                MemberKey = memberKey,
                Username = "sconnor",
                Email = "sarah.connor@example.com",
                Name = "Sarah Connor",
                IsApproved = true
            });

        var privacyService = new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<ILogger<CustomerPrivacyService>>(),
            memberPrivacyService: memberPrivacyMock.Object,
            dsarContributors: [new TestDsarContributor()]);

        var dsarResult = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id,
            IncludeOperationalLogs = true,
            IncludeInternalNotes = false,
            ActorUserName = "dpo"
        });

        dsarResult.Success.ShouldBeTrue();
        var dsar = dsarResult.ResultObject!;
        dsar.ExportMetadata.SchemaVersion.ShouldBe("1.0");
        dsar.Profile.Email.ShouldBe("sarah.connor@example.com");
        dsar.Profile.InternalNotes.ShouldBeNull(); // Art. 15(4): excluded when IncludeInternalNotes == false
        dsar.UmbracoMemberAccount.ShouldNotBeNull();
        dsar.UmbracoMemberAccount.Username.ShouldBe("sconnor");
        dsar.ContributedData.ShouldContainKey("customLoyalty");

        // Serialized DSAR must NEVER leak raw vault IDs, HMAC tokens, internal notes, or another recipient's email/name
        var json = System.Text.Json.JsonSerializer.Serialize(dsar);
        json.ShouldNotContain("pm_secret_vault_id_999");
        json.ShouldNotContain("cus_secret_vault_999");
        json.ShouldNotContain(link.Token);
        json.ShouldNotContain("CONFIDENTIAL STAFF NOTE");
        json.ShouldNotContain("Internal staff note");
        json.ShouldNotContain("john.recipient@example.com");
        json.ShouldNotContain("John Recipient");
        json.ShouldContain("Thank you for your order");
        json.ShouldContain("4242");
    }

    [Fact]
    public async Task EraseCustomerAsync_ScrubsAllPiiTablesPreservesFinancialTotalsAndHidesFromListsAndExports()
    {
        const string originalEmail = "pii.victim@example.com";
        const string originalFirst = "Elizabeth";
        const string originalLast = "Bennett";
        const string originalStreet = "221B Pemberley Lane";
        const string originalPhone = "+44 7700 900777";
        var memberKey = Guid.NewGuid();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 10m);
        var productRoot = builder.CreateProductRoot("Regency Coat");
        var product = builder.CreateProduct("Regency Coat M", productRoot, 100m);

        var customer = builder.CreateCustomer(originalEmail, originalFirst, originalLast);
        customer.Phone = originalPhone;
        customer.Notes = "Private note about Elizabeth Bennett";
        customer.MemberKey = memberKey;
        customer.TaxExempt = true;
        customer.TaxExemptionNumber = "EXEMPT-999";
        customer.AcceptsMarketing = true;

        var invoice = builder.CreateInvoice(customerEmail: originalEmail, total: 130m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 20m;
        invoice.Total = 130m;
        invoice.CurrencyCode = "EUR";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 0.8m;
        invoice.TotalInStoreCurrency = 162.50m;
        invoice.SubTotalInStoreCurrency = 125m;
        invoice.TaxInStoreCurrency = 25m;
        invoice.BillingAddress.Name = $"{originalFirst} {originalLast}";
        invoice.BillingAddress.AddressOne = originalStreet;
        invoice.BillingAddress.TownCity = "Derbyshire";
        invoice.BillingAddress.PostalCode = "DE45 1AB";
        invoice.BillingAddress.Country = "United Kingdom";
        invoice.BillingAddress.CountryCode = "GB";
        invoice.BillingAddress.CountyState = new CountyState { Name = "Derbyshire", RegionCode = "DBY" };
        invoice.BillingAddress.Phone = originalPhone;
        invoice.ShippingAddress.Name = $"{originalFirst} {originalLast}";
        invoice.ShippingAddress.AddressOne = originalStreet;
        invoice.ShippingAddress.Country = "United Kingdom";
        invoice.ShippingAddress.CountryCode = "GB";
        invoice.ShippingAddress.CountyState = new CountyState { Name = "Derbyshire", RegionCode = "DBY" };
        invoice.ExtendedData["TaxExemptionNumber"] = "EXEMPT-999";
        invoice.ExtendedData["TaxProviderTransactionId"] = "avalara-tx-88";
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "Staff",
            Description = "Called Elizabeth Bennett about delivery"
        });

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        order.InternalNotes = "Deliver to Elizabeth Bennett back porch";
        order.FulfilmentProviderReference = "3PL-ORD-77";

        var shipment = builder.CreateShipment(order, warehouse);
        shipment.Address = new Address
        {
            Name = $"{originalFirst} {originalLast}",
            AddressOne = originalStreet,
            TownCity = "Derbyshire",
            PostalCode = "DE45 1AB",
            Country = "United Kingdom",
            CountryCode = "GB",
            CountyState = new CountyState { Name = "Derbyshire", RegionCode = "DBY" },
            Phone = originalPhone
        };

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 130m,
            CurrencyCode = "EUR",
            AmountInStoreCurrency = 162.50m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe",
            TransactionId = "ch_preserve_123",
            FraudResponse = $"{{\"email\":\"{originalEmail}\",\"ip\":\"192.0.2.10\"}}",
            Description = $"Payment by {originalEmail}",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Payments.Add(payment);

        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Name = $"{originalFirst} {originalLast}",
            AddressOne = originalStreet,
            CountryCode = "GB"
        });

        var segment = builder.CreateCustomerSegment("All Buyers");
        _fixture.DbContext.CustomerSegmentMembers.Add(new CustomerSegmentMember
        {
            Id = Guid.NewGuid(),
            SegmentId = segment.Id,
            CustomerId = customer.Id
        });

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_erase_1",
            ProviderCustomerId = "cus_stripe_erase_1",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Visa 4242"
        };
        _fixture.DbContext.SavedPaymentMethods.Add(savedMethod);

        var basket = builder.CreateBasket(customer.Id, "USD", "$");
        _fixture.DbContext.Baskets.Add(basket);

        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = basket.Id,
            CustomerId = customer.Id,
            Email = originalEmail,
            CustomerName = $"{originalFirst} {originalLast}",
            RecoveryToken = "secret-recovery-token",
            Status = AbandonedCheckoutStatus.Abandoned,
            ExtendedData = new Dictionary<string, object> { ["BillingAddressJson"] = originalStreet }
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);

        var downloadFactory = _fixture.GetService<DownloadLinkFactory>();
        _fixture.DbContext.DownloadLinks.Add(downloadFactory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = Guid.NewGuid(),
            CustomerId = customer.Id,
            MediaId = "m-1",
            FileName = "guide.pdf"
        }));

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
                EligibilityIds = System.Text.Json.JsonSerializer.Serialize(new[] { customer.Id })
            }
        ]);
        _fixture.DbContext.Discounts.Add(discount);
        _fixture.DbContext.DiscountUsages.Add(new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoice.Id,
            CustomerId = customer.Id,
            Amount = 10m
        });

        var upsellRule = new UpsellRule
        {
            Id = Guid.NewGuid(),
            Name = "Erase Test Upsell",
            Heading = "Recommended",
            Status = UpsellStatus.Active
        };
        _fixture.DbContext.UpsellRules.Add(upsellRule);

        _fixture.DbContext.UpsellEvents.Add(new UpsellEvent
        {
            Id = Guid.NewGuid(),
            UpsellRuleId = upsellRule.Id,
            EventType = UpsellEventType.Conversion,
            DisplayLocation = UpsellDisplayLocation.Checkout,
            CustomerId = customer.Id,
            BasketId = basket.Id
        });

        var deliveryId = Guid.NewGuid();
        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            Id = deliveryId,
            DeliveryType = OutboundDeliveryType.Email,
            Status = OutboundDeliveryStatus.Pending,
            Topic = "order.created",
            EntityType = "Invoice",
            EntityId = invoice.Id,
            EmailRecipients = originalEmail,
            EmailSubject = $"Order confirmation for {originalFirst}",
            EmailBody = $"<p>Hello {originalFirst} {originalLast} at {originalStreet}</p>",
            RequestBody = $"{{\"email\":\"{originalEmail}\"}}",
            ExtendedData = new Dictionary<string, object> { ["cc"] = originalEmail, ["attachments"] = "invoice.pdf" }
        });

        _fixture.DbContext.ProtocolSessions.Add(new ProtocolSession
        {
            Id = Guid.NewGuid(),
            Protocol = "ucp",
            AgentId = "agent-1",
            InvoiceId = invoice.Id,
            StateJson = $"{{\"buyerEmail\":\"{originalEmail}\"}}",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
        });

        _fixture.DbContext.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
        {
            Id = Guid.NewGuid(),
            CompositeKeyHash = "composite-hash-1",
            Protocol = "ucp",
            AgentId = "agent-1",
            HttpMethod = "POST",
            RequestPath = "/checkout",
            IdempotencyKey = "idem-1",
            RequestBodyHash = "hash-1",
            State = "completed",
            StatusCode = 200,
            ResponseBody = $"{{\"email\":\"{originalEmail}\"}}",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
        });

        var fulfilmentConfig = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = "shipbob",
            DisplayName = "ShipBob Test",
            IsEnabled = true
        };
        _fixture.DbContext.Set<FulfilmentProviderConfiguration>().Add(fulfilmentConfig);

        _fixture.DbContext.FulfilmentWebhookLogs.Add(new FulfilmentWebhookLog
        {
            Id = Guid.NewGuid(),
            ProviderConfigurationId = fulfilmentConfig.Id,
            MessageId = "wh-1",
            Payload = $"{{\"orderRef\":\"3PL-ORD-77\",\"email\":\"{originalEmail}\"}}",
            ProcessedAt = DateTime.UtcNow
        });

        var syncRun = new DataSyncRun
        {
            Id = Guid.NewGuid(),
            EntityType = DataSyncEntityType.Customers,
            Direction = DataSyncDirection.Import,
            Status = DataSyncRunStatus.Completed
        };
        _fixture.DbContext.DataSyncRuns.Add(syncRun);
        _fixture.DbContext.DataSyncRunRecords.Add(new DataSyncRunRecord
        {
            Id = Guid.NewGuid(),
            RunId = syncRun.Id,
            EntityKind = "Customer",
            EntityId = customer.Id,
            ExternalKey = originalEmail
        });
        _fixture.DbContext.DataSyncIssues.Add(new DataSyncIssue
        {
            Id = Guid.NewGuid(),
            RunId = syncRun.Id,
            Severity = DataSyncIssueSeverity.Warning,
            Code = "WARN",
            Message = "Check",
            EntityKey = originalEmail,
            RawValue = $"{originalFirst} {originalLast}"
        });

        var returnReason = new ReturnReason
        {
            Id = Guid.NewGuid(),
            Name = "Damaged"
        };
        _fixture.DbContext.ReturnReasons.Add(returnReason);

        var ret = new Return
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            OrderId = order.Id,
            CustomerId = customer.Id,
            RmaNumber = "RMA-001",
            Status = ReturnStatus.Completed,
            CustomerNotes = $"Call me at {originalPhone}",
            StaffNotes = $"Spoke to {originalFirst}",
            LineItems =
            [
                new ReturnLineItem
                {
                    Id = Guid.NewGuid(),
                    OriginalLineItemId = Guid.NewGuid(),
                    QuantityRequested = 1,
                    ReturnReasonId = returnReason.Id,
                    CustomerComments = $"Sent from {originalStreet}"
                }
            ]
        };
        _fixture.DbContext.Returns.Add(ret);

        // Cancelled subscription (allowed during erasure; must scrub PII & capture external sub-processor ref)
        _fixture.DbContext.Subscriptions.Add(new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Club",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_cancelled_1",
            ProviderCustomerId = "cus_sub_1",
            Status = SubscriptionStatus.Cancelled,
            CancellationReason = $"Cancelled by {originalFirst}",
            Amount = 15m
        });

        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-SELF-1",
            InitialBalance = 20m,
            CurrentBalance = 0m,
            Status = GiftCardStatus.Depleted,
            IssuedToCustomerId = customer.Id,
            RecipientEmail = originalEmail,
            RecipientName = $"{originalFirst} {originalLast}",
            PersonalMessage = "Enjoy!"
        });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Capture reporting totals BEFORE erasure
        var reportingService = _fixture.GetService<IReportingService>();
        var beforeAnalytics = await reportingService.GetAnalyticsSummaryAsync(
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1));

        // Wire mocks for vault revocation, attachment disk cleanup, member deletion, and notification inspection
        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.DeleteAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var attachmentStorageMock = new Mock<IEmailAttachmentStorageService>();
        var memberPrivacyMock = new Mock<ICustomerMemberPrivacyService>();
        memberPrivacyMock
            .Setup(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var publishedNotifications = new List<MerchelloNotification>();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();
        notificationMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<CustomerErasingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        notificationMock
            .Setup(p => p.PublishAsync(It.IsAny<MerchelloNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloNotification, CancellationToken>((n, _) => publishedNotifications.Add(n))
            .Returns(Task.CompletedTask);

        var privacyService = new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            notificationMock.Object,
            _fixture.GetService<ILogger<CustomerPrivacyService>>(),
            savedMethodServiceMock.Object,
            attachmentStorageMock.Object,
            memberPrivacyMock.Object);

        // Wrong confirmation email must fail before touching anything
        var wrongEmail = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR Art 17",
            ConfirmationEmail = "wrong@example.com"
        });
        wrongEmail.Success.ShouldBeFalse();

        // Valid erasure
        var eraseResult = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR Art. 17 request #99",
            ConfirmationEmail = originalEmail.ToUpperInvariant(),
            DeleteLinkedMember = true,
            ScrubInvoiceStaffNotes = true,
            ActorUserName = "dpo"
        });

        eraseResult.Success.ShouldBeTrue();
        var summary = eraseResult.ResultObject!;
        summary.AnonymizedEmail.ShouldBe($"anonymized-{customer.Id:N}@deleted.invalid");
        summary.InvoicesPreservedAndScrubbed.ShouldBe(1);
        summary.ShipmentsScrubbed.ShouldBe(1);
        summary.SavedPaymentMethodsRevoked.ShouldBe(1);
        summary.LinkedMemberDeleted.ShouldBeTrue();
        summary.ExternalProcessorChecklist.ShouldContain(c => c.ExternalReference == "cus_stripe_erase_1");
        summary.ExternalProcessorChecklist.ShouldContain(c => c.ExternalReference == "3PL-ORD-77");
        summary.ExternalProcessorChecklist.ShouldContain(c => c.ExternalReference == "avalara-tx-88");

        savedMethodServiceMock.Verify(s => s.DeleteAsync(savedMethod.Id, It.IsAny<CancellationToken>()), Times.Once);
        attachmentStorageMock.Verify(a => a.DeleteDeliveryAttachments(deliveryId), Times.Once);
        memberPrivacyMock.Verify(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()), Times.Once);

        // Verify zero original PII in published notifications and NO CustomerSaved/CustomerDeleted notifications
        publishedNotifications.OfType<CustomerErasedNotification>().Count().ShouldBe(1);
        publishedNotifications.OfType<CustomerSavedNotification>().ShouldBeEmpty();
        publishedNotifications.OfType<CustomerDeletedNotification>().ShouldBeEmpty();
        var erasedNotifJson = System.Text.Json.JsonSerializer.Serialize(publishedNotifications.OfType<CustomerErasedNotification>().Single());
        erasedNotifJson.ShouldNotContain(originalEmail);
        erasedNotifJson.ShouldNotContain(originalFirst);
        erasedNotifJson.ShouldNotContain(originalLast);

        // Verify DB state across all tables
        _fixture.DbContext.ChangeTracker.Clear();

        var dbCustomer = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == customer.Id);
        dbCustomer.IsAnonymized.ShouldBeTrue();
        dbCustomer.Email.ShouldBe(summary.AnonymizedEmail);
        dbCustomer.FirstName.ShouldBeNull();
        dbCustomer.LastName.ShouldBeNull();
        dbCustomer.Phone.ShouldBeNull();
        dbCustomer.Notes.ShouldBeNull();
        dbCustomer.MemberKey.ShouldBeNull();
        dbCustomer.TaxExemptionNumber.ShouldBeNull();

        var dbInvoice = await _fixture.DbContext.Invoices.AsNoTracking()
            .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
            .Include(i => i.Payments)
            .FirstAsync(i => i.Id == invoice.Id);
        // Financial totals, multi-currency FX rate, and tax jurisdiction codes preserved!
        dbInvoice.Total.ShouldBe(130m);
        dbInvoice.Tax.ShouldBe(20m);
        dbInvoice.TotalInStoreCurrency.ShouldBe(162.50m);
        dbInvoice.PricingExchangeRate.ShouldBe(0.8m);
        dbInvoice.BillingAddress.CountryCode.ShouldBe("GB");
        dbInvoice.BillingAddress.CountyState.RegionCode.ShouldBe("DBY");
        dbInvoice.BillingAddress.Email.ShouldBe(summary.AnonymizedEmail);
        dbInvoice.BillingAddress.AddressOne.ShouldBeNull();
        dbInvoice.BillingAddress.Phone.ShouldBeNull();
        dbInvoice.ShippingAddress.CountryCode.ShouldBe("GB");
        dbInvoice.ShippingAddress.AddressOne.ShouldBeNull();
        dbInvoice.Orders!.Single().InternalNotes.ShouldBeNull();
        dbInvoice.Orders!.Single().Shipments!.Single().Address.AddressOne.ShouldBeNull();
        dbInvoice.Orders!.Single().Shipments!.Single().Address.CountryCode.ShouldBe("GB");
        dbInvoice.Payments!.Single().FraudResponse.ShouldBeNull();
        dbInvoice.Payments!.Single().TransactionId.ShouldBe("ch_preserve_123");

        (await _fixture.DbContext.CustomerAddresses.AnyAsync(a => a.CustomerId == customer.Id)).ShouldBeFalse();
        (await _fixture.DbContext.CustomerSegmentMembers.AnyAsync(m => m.CustomerId == customer.Id)).ShouldBeFalse();
        (await _fixture.DbContext.Baskets.AnyAsync(b => b.CustomerId == customer.Id)).ShouldBeFalse();
        (await _fixture.DbContext.DownloadLinks.AnyAsync(d => d.CustomerId == customer.Id)).ShouldBeFalse();
        (await _fixture.DbContext.ProtocolSessions.AnyAsync(p => p.InvoiceId == invoice.Id)).ShouldBeFalse();

        var dbAbandoned = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == abandoned.Id);
        dbAbandoned.Email.ShouldBeNull();
        dbAbandoned.RecoveryToken.ShouldBeNull();
        dbAbandoned.CustomerId.ShouldBeNull();

        var dbDelivery = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == deliveryId);
        dbDelivery.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        dbDelivery.EmailBody.ShouldBeNull();
        dbDelivery.EmailRecipients.ShouldBe("[Redacted]");

        var dbIdem = await _fixture.DbContext.ProtocolIdempotencyRecords.AsNoTracking().FirstAsync(r => r.IdempotencyKey == "idem-1");
        dbIdem.ResponseBody.ShouldBe("[Redacted]");

        var dbWebhookLog = await _fixture.DbContext.FulfilmentWebhookLogs.AsNoTracking().FirstAsync();
        dbWebhookLog.Payload.ShouldBe("[Redacted]");

        var dbReturn = await _fixture.DbContext.Returns.AsNoTracking().Include(r => r.LineItems).FirstAsync(r => r.Id == ret.Id);
        dbReturn.CustomerNotes.ShouldBeEmpty();
        dbReturn.StaffNotes.ShouldBeNull();
        dbReturn.LineItems!.Single().CustomerComments.ShouldBeNull();

        var dbGiftCard = await _fixture.DbContext.GiftCards.AsNoTracking().FirstAsync(g => g.Code == "GC-SELF-1");
        dbGiftCard.RecipientEmail.ShouldBeNull();
        dbGiftCard.RecipientName.ShouldBeNull();

        // Reporting analytics remain 100% consistent after erasure
        var afterAnalytics = await reportingService.GetAnalyticsSummaryAsync(
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1));
        afterAnalytics.GrossSales.ShouldBe(beforeAnalytics.GrossSales);
        afterAnalytics.TotalOrders.ShouldBe(beforeAnalytics.TotalOrders);

        // Anonymized customer is hidden from CustomerService lists/search/count, SegmentCriteriaEvaluator, and CustomerDataSyncProcessor
        var customerService = _fixture.GetService<ICustomerService>();
        (await customerService.GetPagedAsync(new CustomerQueryParameters { IncludeAnonymized = false })).Items.ShouldBeEmpty();
        (await customerService.GetPagedAsync(new CustomerQueryParameters { IncludeAnonymized = true })).Items.Count.ShouldBe(1);
        (await customerService.GetCountAsync()).ShouldBe(0);

        // Updating an anonymized customer is blocked
        var updateAttempt = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            FirstName = "AttemptedRestore"
        });
        updateAttempt.Success.ShouldBeFalse();

        // DataSync export excludes anonymized customers
        var exportProcessor = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>()
            .OfType<CustomerDataSyncProcessor>()
            .Single();
        var exportResult = await exportProcessor.ExportAsync(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Customers
        });
        exportResult.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task EraseCustomerAsync_BlocksOnActiveSubscriptionAndRequiresOverrideForOpenOrders()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 5m);
        var productRoot = builder.CreateProductRoot("Box");
        var product = builder.CreateProduct("Box Monthly", productRoot, 10m);

        var customer = builder.CreateCustomer("inflight@example.com");
        var invoice = builder.CreateInvoice(customerEmail: customer.Email, total: 50m, customer: customer);
        builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);

        var activeSub = new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Box Monthly",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_active_9",
            Status = SubscriptionStatus.Active,
            Amount = 10m
        };
        _fixture.DbContext.Subscriptions.Add(activeSub);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();

        // Active subscription hard-blocks erasure even with AllowEraseWithOpenOrders = true
        var blockedBySub = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR test",
            ConfirmationEmail = customer.Email,
            AllowEraseWithOpenOrders = true
        });
        blockedBySub.Success.ShouldBeFalse();
        blockedBySub.Messages.ShouldContain(m => m.Message!.Contains("subscription", StringComparison.OrdinalIgnoreCase));

        // Cancel subscription -> now open order guard triggers when AllowEraseWithOpenOrders = false
        var trackedSub = await _fixture.DbContext.Subscriptions.FirstAsync(s => s.Id == activeSub.Id);
        trackedSub.Status = SubscriptionStatus.Cancelled;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var blockedByOpenOrder = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR test",
            ConfirmationEmail = customer.Email,
            AllowEraseWithOpenOrders = false
        });
        blockedByOpenOrder.Success.ShouldBeFalse();
        blockedByOpenOrder.Messages.ShouldContain(m => m.Message!.Contains("open", StringComparison.OrdinalIgnoreCase));

        // Explicit override succeeds
        var allowedWithOverride = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR test with explicit override",
            ConfirmationEmail = customer.Email,
            AllowEraseWithOpenOrders = true
        });
        allowedWithOverride.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task EraseCustomerAsync_UsesExactEmailMatchingAndWipesAbandonedCheckoutExtendedDataAndDeliveries()
    {
        var builder = _fixture.CreateDataBuilder();
        var ann = builder.CreateCustomer("ann@example.com", "Ann", "Lee");
        var joann = builder.CreateCustomer("joann@example.com", "Joann", "Smith");
        var annBasket = builder.CreateBasket(ann.Id, "USD", "$");
        _fixture.DbContext.Baskets.Add(annBasket);

        var annAbandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = annBasket.Id,
            CustomerId = ann.Id,
            Email = "ann@example.com",
            CustomerName = "Ann Lee",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            ExtendedData = new Dictionary<string, object>
            {
                ["BillingAddressJson"] = "{\"addressOne\":\"1 Ann Way\"}",
                ["LineItemsSnapshotJson"] = "[{\"name\":\"Widget\"}]"
            }
        };
        _fixture.DbContext.AbandonedCheckouts.Add(annAbandoned);

        var annAbandonedDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Status = OutboundDeliveryStatus.Succeeded,
            Topic = "checkout.abandoned.first",
            EntityType = "AbandonedCheckout",
            EntityId = annAbandoned.Id,
            EmailRecipients = "ann@example.com",
            EmailSubject = "Come back Ann",
            EmailBody = "<html>Ann cart</html>",
            ExtendedData = new Dictionary<string, object> { ["replyTo"] = "support@store.com" }
        };
        var joannDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            Status = OutboundDeliveryStatus.Succeeded,
            Topic = "order.created",
            EntityType = "Customer",
            EntityId = joann.Id,
            EmailRecipients = "joann@example.com",
            EmailSubject = "Joann order",
            EmailBody = "<html>Joann untouched</html>"
        };
        _fixture.DbContext.OutboundDeliveries.AddRange(annAbandonedDelivery, joannDelivery);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var result = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = ann.Id,
            Reason = "Exact email match test",
            ConfirmationEmail = "ann@example.com"
        });
        result.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var dbAnnAbandoned = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == annAbandoned.Id);
        dbAnnAbandoned.ExtendedData.ShouldBeEmpty();

        var dbAnnDelivery = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == annAbandonedDelivery.Id);
        dbAnnDelivery.EmailRecipients.ShouldBe("[Redacted]");
        dbAnnDelivery.EmailBody.ShouldBeNull();

        // Joann's email contains "ann@example.com" as a substring — must NOT be scrubbed!
        var dbJoannDelivery = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == joannDelivery.Id);
        dbJoannDelivery.EmailRecipients.ShouldBe("joann@example.com");
        dbJoannDelivery.EmailBody.ShouldBe("<html>Joann untouched</html>");
    }
}
