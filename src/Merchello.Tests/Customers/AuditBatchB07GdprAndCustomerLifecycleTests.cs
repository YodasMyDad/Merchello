using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class AuditBatchB07GdprAndCustomerLifecycleTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerPrivacyService _privacyService;
    private readonly ICustomerService _customerService;

    public AuditBatchB07GdprAndCustomerLifecycleTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _privacyService = fixture.GetService<ICustomerPrivacyService>();
        _customerService = fixture.GetService<ICustomerService>();
    }

    [Fact]
    public async Task S10_02_And_S10_09_EraseCustomerAsync_ScrubsAllResidualPiiAndHistoricalEmailsAcrossAllTables()
    {
        const string oldMergedEmail = "old.merged+tag@example.com";
        const string primaryEmail = "new.primary@example.com";
        const string fullName = "Clara Vance";
        const string adminEmail = "staff.admin@merchant.test";
        const string customerIp = "203.0.113.42";

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse);

        var customer = dataBuilder.CreateCustomer(email: primaryEmail, firstName: "Clara", lastName: "Vance");
        var invoice = dataBuilder.CreateInvoice(customerEmail: oldMergedEmail, total: 100m, customer: customer);
        invoice.BillingAddress.Email = oldMergedEmail;
        invoice.ExtendedData["TaxProviderAlias"] = "avalara";
        invoice.ExtendedData["TaxProviderTransactionId"] = "tx_avalara_keep_123";
        invoice.ExtendedData["CustomMerchantMemo"] = $"VIP contact {oldMergedEmail} ({fullName})";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var shipment = dataBuilder.CreateShipment(order, warehouse);
        shipment.ExtendedData["DeliveryInstructions"] = $"Call {fullName} or email {oldMergedEmail}";

        await dataBuilder.SaveChangesAsync();

        var abandonedId = Guid.NewGuid();
        var giftCardId = Guid.NewGuid();
        var protocolSessionId = Guid.NewGuid();
        var protocolIdempId = Guid.NewGuid();
        var fulfilmentLogId = Guid.NewGuid();
        var dataSyncIssueId = Guid.NewGuid();
        var dataSyncSessionId = Guid.NewGuid();
        var orderAuditId = Guid.NewGuid();
        var extendedAuditId = Guid.NewGuid();
        var mcpByIdProposalId = Guid.NewGuid();
        var mcpByOldEmailProposalId = Guid.NewGuid();
        var ccDeliveryId = Guid.NewGuid();
        var unrelatedDeliveryId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            db.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Id = abandonedId,
                Email = oldMergedEmail,
                CustomerName = fullName,
                Status = AbandonedCheckoutStatus.Abandoned,
                DateCreated = DateTime.UtcNow
            });

            db.GiftCards.Add(new GiftCard
            {
                Id = giftCardId,
                Code = $"GC-{Guid.NewGuid():N}"[..16],
                InitialBalance = 25m,
                CurrentBalance = 0m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Depleted,
                RecipientEmail = oldMergedEmail,
                RecipientName = fullName,
                PersonalMessage = $"Happy birthday {fullName}"
            });

            db.ProtocolSessions.Add(new ProtocolSession
            {
                Id = protocolSessionId,
                Protocol = "ucp",
                AgentId = "agent-b07",
                StateJson = $"{{\"email\":\"{oldMergedEmail}\"}}",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            });

            db.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
            {
                Id = protocolIdempId,
                CompositeKeyHash = $"hash_{Guid.NewGuid():N}",
                Protocol = "ucp",
                AgentId = "agent-b07",
                HttpMethod = "POST",
                RequestPath = "/checkout",
                IdempotencyKey = $"idemp_{Guid.NewGuid():N}",
                RequestBodyHash = "abc123",
                State = "completed",
                StatusCode = 200,
                ResponseBody = $"{{\"buyer\":\"{oldMergedEmail}\"}}",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            });

            var fulfilmentConfig = new FulfilmentProviderConfiguration
            {
                Id = Guid.NewGuid(),
                ProviderKey = "shipbob",
                DisplayName = "ShipBob B07",
                IsEnabled = true
            };
            db.Set<FulfilmentProviderConfiguration>().Add(fulfilmentConfig);

            db.FulfilmentWebhookLogs.Add(new FulfilmentWebhookLog
            {
                Id = fulfilmentLogId,
                ProviderConfigurationId = fulfilmentConfig.Id,
                MessageId = $"msg_{Guid.NewGuid():N}",
                EventType = "shipment.updated",
                Payload = $"{{\"recipientEmail\":\"{oldMergedEmail}\"}}",
                ProcessedAt = DateTime.UtcNow
            });

            var syncRun = new DataSyncRun
            {
                Id = Guid.NewGuid(),
                EntityType = DataSyncEntityType.Customers,
                Direction = DataSyncDirection.Import,
                Status = DataSyncRunStatus.Completed
            };
            db.DataSyncRuns.Add(syncRun);

            db.DataSyncIssues.Add(new DataSyncIssue
            {
                Id = dataSyncIssueId,
                RunId = syncRun.Id,
                Severity = DataSyncIssueSeverity.Warning,
                Code = "duplicate_email",
                Message = "Duplicate customer",
                EntityKey = oldMergedEmail,
                RawValue = oldMergedEmail,
                SuggestedValue = primaryEmail
            });

            db.DataSyncSessions.Add(new DataSyncSession
            {
                Id = dataSyncSessionId,
                EntityType = DataSyncEntityType.Customers,
                DryRunPreviewJson = $"{{\"rows\":[{{\"email\":\"{oldMergedEmail}\",\"name\":\"{fullName}\"}}]}}",
                CellOverridesJson = $"{{\"1:email\":\"{oldMergedEmail}\"}}",
                LastValidationJson = $"{{\"warnings\":[\"Issue for {oldMergedEmail}\"]}}",
                DateCreatedUtc = DateTime.UtcNow,
                DateUpdatedUtc = DateTime.UtcNow
            });

            var auditFactory = _fixture.GetService<AuditTrailEntryFactory>();
            var orderAudit = auditFactory.Create(new CreateAuditTrailEntryParameters
            {
                EntityType = "Order",
                EntityId = order.Id,
                EntityReference = invoice.InvoiceNumber,
                Action = AuditAction.Updated,
                ActionDescription = $"Order updated for {oldMergedEmail}",
                UserEmail = adminEmail,
                UserName = "Store Admin",
                ExtendedData = new Dictionary<string, object>
                {
                    ["contactNote"] = $"Verified {oldMergedEmail} ({fullName})"
                }
            });
            orderAudit.Id = orderAuditId;
            orderAudit.IpAddress = customerIp;
            orderAudit.UserAgent = "TestBrowser/1.0";
            db.AuditTrailEntries.Add(orderAudit);

            var extendedAudit = auditFactory.Create(new CreateAuditTrailEntryParameters
            {
                EntityType = "CustomNote",
                EntityId = Guid.NewGuid(),
                Action = AuditAction.Updated,
                ActionDescription = "Support touchpoint",
                UserEmail = oldMergedEmail,
                UserName = fullName,
                ExtendedData = new Dictionary<string, object>
                {
                    ["caller"] = oldMergedEmail
                }
            });
            extendedAudit.Id = extendedAuditId;
            extendedAudit.IpAddress = customerIp;
            extendedAudit.UserAgent = "TestBrowser/1.0";
            db.AuditTrailEntries.Add(extendedAudit);

            db.McpActionProposals.Add(new McpActionProposal
            {
                Id = mcpByIdProposalId,
                ActionKind = McpActionKind.Discount,
                Title = $"Update customer {fullName}",
                Summary = $"Customer {fullName} record",
                TargetIdsJson = $"[\"{customer.Id:D}\"]",
                PayloadJson = $"{{\"customerId\":\"{customer.Id:D}\",\"name\":\"{fullName}\"}}",
                PreviewJson = $"{{\"target\":\"{fullName}\"}}",
                ResultJson = $"{{\"updated\":\"{fullName}\"}}",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });

            db.McpActionProposals.Add(new McpActionProposal
            {
                Id = mcpByOldEmailProposalId,
                ActionKind = McpActionKind.Discount,
                Title = $"Coupon for {oldMergedEmail}",
                Summary = $"Send to {oldMergedEmail}",
                PayloadJson = $"{{\"email\":\"{oldMergedEmail}\"}}",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });

            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = ccDeliveryId,
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "order.created",
                EmailRecipients = "someoneelse@example.com",
                EmailSubject = "Order Copy",
                EmailBody = $"Hello {fullName}",
                Status = OutboundDeliveryStatus.Succeeded,
                ExtendedData = new Dictionary<string, object>
                {
                    ["cc"] = oldMergedEmail
                },
                DateCreated = DateTime.UtcNow
            });

            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = unrelatedDeliveryId,
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "order.created",
                EmailRecipients = "unrelated@example.com",
                EmailSubject = "Unrelated Order",
                EmailBody = "Keep me intact",
                Status = OutboundDeliveryStatus.Succeeded,
                ExtendedData = new Dictionary<string, object>
                {
                    ["cc"] = "other@example.com"
                },
                DateCreated = DateTime.UtcNow
            });

            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var eraseResult = await _privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ConfirmationEmail = primaryEmail,
            Reason = $"GDPR request from {oldMergedEmail}",
            ActorUserName = "DPO",
            ActorUserEmail = adminEmail
        });

        // Assert
        eraseResult.Success.ShouldBeTrue(string.Join("; ", eraseResult.Messages.Select(m => m.Message)));

        await using var verifyDb = _fixture.CreateDbContext();

        var reloadedInvoice = await verifyDb.Invoices.AsNoTracking().FirstAsync(i => i.Id == invoice.Id);
        reloadedInvoice.ExtendedData["TaxProviderAlias"].ShouldNotBeNull().ToString().ShouldBe("avalara");
        reloadedInvoice.ExtendedData["TaxProviderTransactionId"].ShouldNotBeNull().ToString().ShouldBe("tx_avalara_keep_123");
        (reloadedInvoice.ExtendedData["CustomMerchantMemo"]?.ToString() ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedInvoice.ExtendedData["CustomMerchantMemo"]?.ToString() ?? string.Empty).ShouldNotContain(fullName);

        var reloadedShipment = await verifyDb.Shipments.AsNoTracking().FirstAsync(s => s.Id == shipment.Id);
        (reloadedShipment.ExtendedData["DeliveryInstructions"]?.ToString() ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedShipment.ExtendedData["DeliveryInstructions"]?.ToString() ?? string.Empty).ShouldNotContain(fullName);

        var reloadedAbandoned = await verifyDb.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == abandonedId);
        reloadedAbandoned.Email.ShouldBeNull();
        reloadedAbandoned.CustomerName.ShouldBeNull();

        var reloadedGiftCard = await verifyDb.GiftCards.AsNoTracking().FirstAsync(g => g.Id == giftCardId);
        reloadedGiftCard.RecipientEmail.ShouldBeNull();
        reloadedGiftCard.RecipientName.ShouldBeNull();
        reloadedGiftCard.PersonalMessage.ShouldBeNull();

        (await verifyDb.ProtocolSessions.AsNoTracking().AnyAsync(ps => ps.Id == protocolSessionId)).ShouldBeFalse();

        var reloadedIdemp = await verifyDb.ProtocolIdempotencyRecords.AsNoTracking().FirstAsync(r => r.Id == protocolIdempId);
        (reloadedIdemp.ResponseBody ?? string.Empty).ShouldNotContain(oldMergedEmail);

        var reloadedLog = await verifyDb.FulfilmentWebhookLogs.AsNoTracking().FirstAsync(l => l.Id == fulfilmentLogId);
        (reloadedLog.Payload ?? string.Empty).ShouldNotContain(oldMergedEmail);

        var reloadedIssue = await verifyDb.DataSyncIssues.AsNoTracking().FirstAsync(i => i.Id == dataSyncIssueId);
        (reloadedIssue.EntityKey ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedIssue.RawValue ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedIssue.SuggestedValue ?? string.Empty).ShouldNotContain(primaryEmail);

        var reloadedSession = await verifyDb.DataSyncSessions.AsNoTracking().FirstAsync(s => s.Id == dataSyncSessionId);
        (reloadedSession.DryRunPreviewJson ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedSession.DryRunPreviewJson ?? string.Empty).ShouldNotContain(fullName);
        (reloadedSession.CellOverridesJson ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedSession.LastValidationJson ?? string.Empty).ShouldNotContain(oldMergedEmail);

        var reloadedOrderAudit = await verifyDb.AuditTrailEntries.AsNoTracking().FirstAsync(e => e.Id == orderAuditId);
        (reloadedOrderAudit.ActionDescription ?? string.Empty).ShouldNotContain(oldMergedEmail);
        reloadedOrderAudit.IpAddress.ShouldBeNull();
        reloadedOrderAudit.UserAgent.ShouldBeNull();
        reloadedOrderAudit.UserEmail.ShouldBe(adminEmail); // Staff admin email preserved
        (reloadedOrderAudit.ExtendedData["contactNote"]?.ToString() ?? string.Empty).ShouldNotContain(oldMergedEmail);

        var reloadedExtAudit = await verifyDb.AuditTrailEntries.AsNoTracking().FirstAsync(e => e.Id == extendedAuditId);
        (reloadedExtAudit.UserEmail ?? string.Empty).ShouldNotContain(oldMergedEmail);
        (reloadedExtAudit.UserName ?? string.Empty).ShouldNotContain(fullName);
        reloadedExtAudit.IpAddress.ShouldBeNull();
        (reloadedExtAudit.ExtendedData["caller"]?.ToString() ?? string.Empty).ShouldNotContain(oldMergedEmail);

        var reloadedMcpById = await verifyDb.McpActionProposals.AsNoTracking().FirstAsync(p => p.Id == mcpByIdProposalId);
        reloadedMcpById.Title.ShouldNotContain(fullName);
        (reloadedMcpById.PayloadJson ?? string.Empty).ShouldNotContain(fullName);

        var reloadedMcpByOldEmail = await verifyDb.McpActionProposals.AsNoTracking().FirstAsync(p => p.Id == mcpByOldEmailProposalId);
        reloadedMcpByOldEmail.Title.ShouldNotContain(oldMergedEmail);
        (reloadedMcpByOldEmail.PayloadJson ?? string.Empty).ShouldNotContain(oldMergedEmail);

        // S10-09: CC email with '+' (JSON-escaped \u002b) matched & scrubbed, unrelated untouched
        var reloadedCcDelivery = await verifyDb.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == ccDeliveryId);
        reloadedCcDelivery.EmailBody.ShouldBeNull();
        reloadedCcDelivery.ExtendedData.ContainsKey("cc").ShouldBeFalse();

        var reloadedUnrelated = await verifyDb.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == unrelatedDeliveryId);
        reloadedUnrelated.EmailRecipients.ShouldBe("unrelated@example.com");
        reloadedUnrelated.EmailBody.ShouldBe("Keep me intact");
    }

    [Fact]
    public async Task S10_07_DeleteAsync_DoesNotRevokeVaultedMethods_WhenBlockerArrivesBeforeRevocation_AndScrubsUnlinkedZeroBalanceGiftCard()
    {
        // Part 1: Concurrent invoice arrives during CustomerDeletingNotification -> vault must NOT be revoked
        var dataBuilder = _fixture.CreateDataBuilder();
        var racingCustomer = dataBuilder.CreateCustomer(email: "race@example.com");
        dataBuilder.CreateSavedPaymentMethod(racingCustomer, providerAlias: "stripe");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        notificationPublisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<CustomerDeletingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // Simulate concurrent checkout creating an invoice after initial read check
                var concurrentBuilder = _fixture.CreateDataBuilder();
                var loadedCustomer = await _fixture.DbContext.Customers.FirstAsync(c => c.Id == racingCustomer.Id);
                concurrentBuilder.CreateInvoice(customerEmail: loadedCustomer.Email, total: 50m, customer: loadedCustomer);
                await concurrentBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                return false;
            });

        var sp = new ServiceCollection()
            .AddSingleton(savedMethodServiceMock.Object)
            .BuildServiceProvider();

        var customerService = new CustomerService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerFactory>(),
            notificationPublisherMock.Object,
            NullLogger<CustomerService>.Instance,
            sp);

        var blockedResult = await customerService.DeleteAsync(racingCustomer.Id);
        blockedResult.Success.ShouldBeFalse();
        savedMethodServiceMock.Verify(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        // Part 2: Unlinked zero-balance gift card matched by RecipientEmail is scrubbed on delete
        var deletableBuilder = _fixture.CreateDataBuilder();
        var deletableCustomer = deletableBuilder.CreateCustomer(email: "unlinked.gc@example.com");
        await deletableBuilder.SaveChangesAsync();

        var giftCardId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(new GiftCard
            {
                Id = giftCardId,
                Code = $"GC-{Guid.NewGuid():N}"[..16],
                InitialBalance = 50m,
                CurrentBalance = 0m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Depleted,
                IssuedToCustomerId = null,
                RecipientEmail = "unlinked.gc@example.com",
                RecipientName = "Zero Balance Recipient",
                PersonalMessage = "Enjoy!"
            });
            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        var deleteResult = await _customerService.DeleteAsync(deletableCustomer.Id);
        deleteResult.Success.ShouldBeTrue();

        await using var verifyDb = _fixture.CreateDbContext();
        var reloadedCard = await verifyDb.GiftCards.AsNoTracking().FirstAsync(g => g.Id == giftCardId);
        reloadedCard.RecipientEmail.ShouldBeNull();
        reloadedCard.RecipientName.ShouldBeNull();
        reloadedCard.PersonalMessage.ShouldBeNull();
    }

    [Fact]
    public async Task XB_09_HasCustomerHistoryAsync_ReturnsTrue_ForGiftCardsAndDraftOrders()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var cleanGuest = dataBuilder.CreateCustomer(email: "clean.guest@example.com");
        var giftCardGuest = dataBuilder.CreateCustomer(email: "gc.guest@example.com");
        var emailGiftCardGuest = dataBuilder.CreateCustomer(email: "gc.email.guest@example.com");
        var draftOrderGuest = dataBuilder.CreateCustomer(email: "draft.guest@example.com");
        await dataBuilder.SaveChangesAsync();

        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = $"GC-{Guid.NewGuid():N}"[..16],
                InitialBalance = 50m,
                CurrentBalance = 50m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Active,
                IssuedToCustomerId = giftCardGuest.Id
            });

            db.GiftCards.Add(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = $"GC-{Guid.NewGuid():N}"[..16],
                InitialBalance = 25m,
                CurrentBalance = 25m,
                CurrencyCode = "GBP",
                Status = GiftCardStatus.Active,
                RecipientEmail = "gc.email.guest@example.com"
            });

            db.DraftOrders.Add(new DraftOrder
            {
                Id = Guid.NewGuid(),
                DraftNumber = $"DRF-{Guid.NewGuid():N}"[..16],
                CustomerId = draftOrderGuest.Id,
                CustomerEmail = draftOrderGuest.Email,
                Status = DraftOrderStatus.Open,
                CurrencyCode = "GBP",
                StoreCurrencyCode = "GBP"
            });

            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        (await _customerService.HasCustomerHistoryAsync(cleanGuest.Id)).ShouldBeFalse();
        (await _customerService.HasCustomerHistoryAsync(giftCardGuest.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(emailGiftCardGuest.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(draftOrderGuest.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task HasCustomerHistoryOutsideCheckoutAsync_IgnoresOnlyTheUnpaidInvoiceOfTheCheckoutInProgress()
    {
        var checkoutBasketId = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();
        var midCheckoutGuest = dataBuilder.CreateCustomer(email: "mid.checkout@example.com");
        var otherBasketGuest = dataBuilder.CreateCustomer(email: "other.basket@example.com");
        var noBasketGuest = dataBuilder.CreateCustomer(email: "no.basket@example.com");
        var paidGuest = dataBuilder.CreateCustomer(email: "paid.same.basket@example.com");

        // The checkout in progress: the card form loaded, so its unpaid invoice already exists.
        dataBuilder.CreateInvoice(total: 45m, customer: midCheckoutGuest).BasketId = checkoutBasketId;
        // Earlier activity in a different basket, or with no basket at all, is real history.
        dataBuilder.CreateInvoice(total: 45m, customer: otherBasketGuest).BasketId = Guid.NewGuid();
        dataBuilder.CreateInvoice(total: 45m, customer: noBasketGuest).BasketId = null;
        // The same basket once any payment has been recorded against it.
        var paidInvoice = dataBuilder.CreateInvoice(total: 45m, customer: paidGuest);
        paidInvoice.BasketId = checkoutBasketId;
        dataBuilder.CreatePayment(paidInvoice);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await _customerService.HasCustomerHistoryOutsideCheckoutAsync(midCheckoutGuest.Id, checkoutBasketId)).ShouldBeFalse();
        (await _customerService.HasCustomerHistoryOutsideCheckoutAsync(otherBasketGuest.Id, checkoutBasketId)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryOutsideCheckoutAsync(noBasketGuest.Id, checkoutBasketId)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryOutsideCheckoutAsync(paidGuest.Id, checkoutBasketId)).ShouldBeTrue();

        // The strict check is unchanged, and an empty basket id never relaxes it.
        (await _customerService.HasCustomerHistoryAsync(midCheckoutGuest.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryOutsideCheckoutAsync(midCheckoutGuest.Id, Guid.Empty)).ShouldBeTrue();
    }
}
