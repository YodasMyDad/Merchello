using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Handlers;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class AuditBatchB14GdprDsarAndMemberKeyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB14GdprDsarAndMemberKeyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =========================================================================
    // S10-01: Hard-delete emits zero PII on CustomerDeletedNotification and
    //         achieves cleanup parity across Member, guest baskets, Protocol*,
    //         CC/BCC deliveries, AuditTrail.ExtendedData, DataSync*, MCP*, GiftCard*, DraftOrder*
    // =========================================================================

    [Fact]
    public async Task S10_01_HardDelete_EmitsZeroPiiNotificationsAndScrubsAllRelatedTables()
    {
        const string email = "harddel.parity@example.com";
        const string fullName = "Elena Vance";
        var memberKey = Guid.NewGuid();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email, "Elena", "Vance");
        customer.MemberKey = memberKey;
        await builder.SaveChangesAsync();

        var guestBasket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = null,
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = new Address { Name = fullName, Email = email }
        };
        var protocolSession = new ProtocolSession
        {
            Id = Guid.NewGuid(),
            Protocol = "ucp",
            AgentId = "ucp-agent",
            LinkedCartId = guestBasket.Id,
            StateJson = $$$"""{"buyer":{"email":"{{{email}}}"}}""",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var idempotencyRec = new ProtocolIdempotencyRecord
        {
            Id = Guid.NewGuid(),
            Protocol = "ucp",
            CompositeKeyHash = "hash-harddel-1",
            IdempotencyKey = "idem-harddel-1",
            StatusCode = 200,
            ResponseBody = $$"""{"email":"{{email}}"}""",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var ccDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.OrderCreated,
            Status = OutboundDeliveryStatus.Succeeded,
            EmailRecipients = "someoneelse@example.com",
            EmailSubject = "Order Copy",
            EmailBody = "Copy",
            ExtendedData = new Dictionary<string, object> { ["cc"] = email }
        };
        var auditFactory = new AuditTrailEntryFactory();
        var extAudit = auditFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "System",
            EntityId = Guid.NewGuid(),
            EntityReference = "batch-job",
            Action = AuditAction.Updated,
            ActionDescription = "Processed record",
            ExtendedData = new Dictionary<string, object> { ["contactEmail"] = email }
        });
        var syncRun = new DataSyncRun
        {
            Id = Guid.NewGuid(),
            EntityType = DataSyncEntityType.Customers,
            Direction = DataSyncDirection.Import,
            SourceAdapterAlias = "shopify-csv",
            Status = DataSyncRunStatus.Completed,
            InputFilePath = "sync-input.csv"
        };
        var syncIssue = new DataSyncIssue
        {
            Id = Guid.NewGuid(),
            RunId = syncRun.Id,
            Severity = DataSyncIssueSeverity.Warning,
            EntityKey = email,
            RawValue = "123 Secret St",
            Message = $"Duplicate email {email}"
        };
        var syncSession = new DataSyncSession
        {
            Id = Guid.NewGuid(),
            EntityType = DataSyncEntityType.Customers,
            SourceAdapterAlias = "shopify-csv",
            DryRunPreviewJson = $$"""[{"email":"{{email}}"}]"""
        };
        var pendingProposal = new McpActionProposal
        {
            Id = Guid.NewGuid(),
            ActionKind = McpActionKind.CreateManualOrder,
            Status = McpProposalStatus.Pending,
            Title = $"Order for {fullName}",
            Summary = $"Manual order for {email}",
            PayloadJson = """{"phone":"555-0199","address":"42 Maple St"}""",
            PreviewJson = $$"""{"email":"{{email}}"}""",
            TargetIdsJson = $$"""["{{customer.Id:D}}"]""",
            SnapshotHash = "abc",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var zeroGiftCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-ZERO-1",
            CardType = GiftCardType.Digital,
            Status = GiftCardStatus.Depleted,
            InitialBalance = 25m,
            CurrentBalance = 0m,
            CurrencyCode = "USD",
            IssuedToCustomerId = customer.Id,
            RecipientEmail = email,
            RecipientName = fullName,
            ExtendedData = new Dictionary<string, object> { ["note"] = email }
        };
        var giftCardTxn = new GiftCardTransaction
        {
            Id = Guid.NewGuid(),
            GiftCardId = zeroGiftCard.Id,
            TransactionType = GiftCardTransactionType.Activation,
            Amount = 25m,
            BalanceAfter = 25m,
            Description = $"Issued to {fullName} ({email})"
        };
        var closedDraft = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-CLOSED-1",
            Status = DraftOrderStatus.Cancelled,
            CustomerId = customer.Id,
            CustomerEmail = email,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            ExtendedData = new Dictionary<string, object> { ["buyerEmail"] = email },
            LineItems =
            [
                new DraftOrderLineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Monogrammed Bag",
                    Quantity = 1,
                    UnitPrice = 50m,
                    ExtendedData = new Dictionary<string, object> { ["engraving"] = fullName }
                }
            ]
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.Baskets.Add(guestBasket);
            db.ProtocolSessions.Add(protocolSession);
            db.ProtocolIdempotencyRecords.Add(idempotencyRec);
            db.OutboundDeliveries.Add(ccDelivery);
            db.AuditTrailEntries.Add(extAudit);
            db.DataSyncRuns.Add(syncRun);
            db.DataSyncIssues.Add(syncIssue);
            db.DataSyncSessions.Add(syncSession);
            db.McpActionProposals.Add(pendingProposal);
            db.GiftCards.Add(zeroGiftCard);
            db.GiftCardTransactions.Add(giftCardTxn);
            db.DraftOrders.Add(closedDraft);
            await db.SaveChangesAsync();
        }

        CustomerDeletedNotification? capturedDeletedNotification = null;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<CustomerDeletingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CustomerDeletedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CustomerDeletedNotification, CancellationToken>((n, _) => capturedDeletedNotification = n)
            .Returns(Task.CompletedTask);

        var memberPrivacyMock = new Mock<ICustomerMemberPrivacyService>();
        memberPrivacyMock.Setup(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(s => s.GetService(typeof(ICustomerMemberPrivacyService))).Returns(memberPrivacyMock.Object);

        var customerService = new CustomerService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerFactory>(),
            publisherMock.Object,
            NullLogger<CustomerService>.Instance,
            serviceProvider: spMock.Object);

        var deleteRes = await customerService.DeleteAsync(customer.Id);
        deleteRes.Success.ShouldBeTrue(string.Join("; ", deleteRes.Messages.Select(m => m.Message)));

        // 1. Linked Umbraco Member deleted
        memberPrivacyMock.Verify(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()), Times.Once);

        // 2. CustomerDeletedNotification carries zero PII, and both AuditTrailHandler & WebhookNotificationHandler emit zero PII
        capturedDeletedNotification.ShouldNotBeNull();
        capturedDeletedNotification!.Customer.Id.ShouldBe(customer.Id);
        capturedDeletedNotification.Customer.Email.ShouldNotContain(email);
        capturedDeletedNotification.Customer.FirstName.ShouldBeNull();
        capturedDeletedNotification.Customer.LastName.ShouldBeNull();

        // Invoke real AuditTrailHandler & WebhookNotificationHandler on a notification even if constructed with raw customer
        var rawNotification = new CustomerDeletedNotification(customer);
        var auditHandler = new AuditTrailHandler(
            _fixture.GetService<IAuditTrailService>(),
            NullLogger<AuditTrailHandler>.Instance);
        await auditHandler.HandleAsync(rawNotification, CancellationToken.None);

        object? capturedWebhookPayload = null;
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(w => w.QueueDeliveryAsync(
                Constants.WebhookTopics.CustomerDeleted,
                It.IsAny<object>(),
                customer.Id,
                "Customer",
                It.IsAny<CancellationToken>()))
            .Callback<string, object, Guid?, string?, CancellationToken>((_, payload, _, _, _) => capturedWebhookPayload = payload)
            .ReturnsAsync(Guid.NewGuid());

        var webhookHandler = new WebhookNotificationHandler(
            webhookServiceMock.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance);
        await webhookHandler.HandleAsync(rawNotification, CancellationToken.None);

        capturedWebhookPayload.ShouldNotBeNull();
        var webhookJson = JsonSerializer.Serialize(capturedWebhookPayload);
        webhookJson.ShouldNotContain(email);
        webhookJson.ShouldNotContain("Elena");
        webhookJson.ShouldNotContain("Vance");

        // 3. Verify DB tables are 100% clean
        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Baskets.AnyAsync(b => b.Id == guestBasket.Id)).ShouldBeFalse();
        (await verifyDb.ProtocolSessions.AnyAsync(p => p.Id == protocolSession.Id)).ShouldBeFalse();
        (await verifyDb.ProtocolIdempotencyRecords.SingleAsync(r => r.Id == idempotencyRec.Id)).ResponseBody.ShouldBe("[Redacted]");
        (await verifyDb.OutboundDeliveries.AnyAsync(d => d.Id == ccDelivery.Id)).ShouldBeFalse();

        var allAudits = await verifyDb.AuditTrailEntries.AsNoTracking().ToListAsync();
        foreach (var audit in allAudits)
        {
            (audit.EntityReference ?? string.Empty).ShouldNotContain(email);
            (audit.ActionDescription ?? string.Empty).ShouldNotContain(email);
            JsonSerializer.Serialize(audit.ExtendedData).ShouldNotContain(email);
        }

        var reloadedIssue = await verifyDb.DataSyncIssues.AsNoTracking().SingleAsync(i => i.Id == syncIssue.Id);
        (reloadedIssue.EntityKey ?? string.Empty).ShouldNotContain(email);
        reloadedIssue.RawValue.ShouldBeNull();
        reloadedIssue.Message.ShouldNotContain(email);

        var reloadedSession = await verifyDb.DataSyncSessions.AsNoTracking().SingleAsync(s => s.Id == syncSession.Id);
        (reloadedSession.DryRunPreviewJson ?? string.Empty).ShouldNotContain(email);

        var reloadedProposal = await verifyDb.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == pendingProposal.Id);
        reloadedProposal.Status.ShouldBe(McpProposalStatus.Cancelled);
        reloadedProposal.PayloadJson.ShouldBeNull();
        reloadedProposal.PreviewJson.ShouldBeNull();
        reloadedProposal.ResultJson.ShouldBeNull();
        reloadedProposal.Summary.ShouldNotContain(email);

        var reloadedGc = await verifyDb.GiftCards.AsNoTracking().SingleAsync(g => g.Id == zeroGiftCard.Id);
        reloadedGc.ExtendedData.ShouldBeEmpty();
        var reloadedGcTxn = await verifyDb.GiftCardTransactions.AsNoTracking().SingleAsync(t => t.Id == giftCardTxn.Id);
        (reloadedGcTxn.Description ?? string.Empty).ShouldNotContain(email);
        (reloadedGcTxn.Description ?? string.Empty).ShouldNotContain(fullName);

        var reloadedDraft = await verifyDb.DraftOrders.AsNoTracking().Include(d => d.LineItems).SingleAsync(d => d.Id == closedDraft.Id);
        reloadedDraft.ExtendedData.ShouldBeEmpty();
        reloadedDraft.LineItems.Single().ExtendedData.ShouldBeEmpty();
    }

    // =========================================================================
    // S10-04: Art. 17 erasure harvests non-invoice historical emails, cancels
    //         Pending MCP proposals, CustomerMerge cleans deleted-basket artifacts,
    //         and CreateManualOrderProposalHandler hashes payload
    // =========================================================================

    [Fact]
    public async Task S10_04_EraseCustomer_HarvestsNonInvoiceEmails_CancelsPendingMcp_AndCleansMergedBasketArtifacts()
    {
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var customerService = _fixture.GetService<ICustomerService>();

        // --- Part A: Pre-change non-invoice email harvesting + Pending MCP cancellation ---
        var builderA = _fixture.CreateDataBuilder();
        var cust = builderA.CreateCustomer("prechange.old@example.com", "Alice", "Prechange");
        await builderA.SaveChangesAsync();

        var abandonedOld = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            CustomerId = cust.Id,
            Email = "prechange.old@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddDays(-2)
        };
        var oldEmailDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
            Status = OutboundDeliveryStatus.Succeeded,
            EmailRecipients = "prechange.old@example.com",
            EmailSubject = "Old email cart",
            EmailBody = "Hello prechange.old@example.com"
        };
        var oldEmailAudit = new AuditTrailEntryFactory().Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "System",
            EntityId = Guid.NewGuid(),
            EntityReference = "prechange.old@example.com",
            Action = AuditAction.Updated,
            ActionDescription = "Legacy event for prechange.old@example.com"
        });
        var pendingProposal = new McpActionProposal
        {
            Id = Guid.NewGuid(),
            ActionKind = McpActionKind.CreateManualOrder,
            Status = McpProposalStatus.Pending,
            Title = "Pending order for Alice Prechange",
            Summary = "Create order for postchange.new@example.com",
            PayloadJson = """{"billingAddress":{"addressOne":"99 Hidden Lane","phone":"555-8888"}}""",
            PreviewJson = """{"changes":[{"newValue":"99 Hidden Lane"}]}""",
            TargetIdsJson = $$"""["{{cust.Id:D}}"]""",
            SnapshotHash = "hash1",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.AbandonedCheckouts.Add(abandonedOld);
            db.OutboundDeliveries.Add(oldEmailDelivery);
            db.AuditTrailEntries.Add(oldEmailAudit);
            db.McpActionProposals.Add(pendingProposal);
            await db.SaveChangesAsync();
        }

        // Customer changes email to a brand-new address with zero invoices under old address
        var updRes = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = cust.Id,
            Email = "postchange.new@example.com"
        });
        updRes.Success.ShouldBeTrue();

        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = cust.Id,
            ConfirmationEmail = "postchange.new@example.com",
            Reason = "GDPR erasure request",
            ActorUserName = "dpo"
        });
        eraseRes.Success.ShouldBeTrue(string.Join("; ", eraseRes.Messages.Select(m => m.Message)));

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var deliveryAfter = await verifyDb.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == oldEmailDelivery.Id);
            (deliveryAfter.EmailRecipients ?? string.Empty).ShouldNotContain("prechange.old@example.com");
            (deliveryAfter.EmailBody ?? string.Empty).ShouldNotContain("prechange.old@example.com");

            var auditAfter = await verifyDb.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.Id == oldEmailAudit.Id);
            (auditAfter.EntityReference ?? string.Empty).ShouldNotContain("prechange.old@example.com");
            (auditAfter.ActionDescription ?? string.Empty).ShouldNotContain("prechange.old@example.com");

            var proposalAfter = await verifyDb.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == pendingProposal.Id);
            proposalAfter.Status.ShouldBe(McpProposalStatus.Cancelled);
            proposalAfter.PayloadJson.ShouldBeNull();
            proposalAfter.PreviewJson.ShouldBeNull();
            proposalAfter.ResultJson.ShouldBeNull();
        }

        // --- Part B: Merge duplicate source basket cleans ProtocolSession & reassigns Basket webhook delivery ---
        var sourceMemberKey = Guid.NewGuid();
        var builderB = _fixture.CreateDataBuilder();
        var sourceCust = builderB.CreateCustomer("merge.src@example.com", "Src", "User");
        sourceCust.MemberKey = sourceMemberKey;
        var targetCust = builderB.CreateCustomer("merge.tgt@example.com", "Tgt", "User");
        targetCust.MemberKey = null;
        await builderB.SaveChangesAsync();

        var basketA = new Basket { Id = Guid.NewGuid(), CustomerId = sourceCust.Id, Currency = "USD", CurrencySymbol = "$" };
        var basketB = new Basket { Id = Guid.NewGuid(), CustomerId = targetCust.Id, Currency = "USD", CurrencySymbol = "$" };
        var basketAProtocolSession = new ProtocolSession
        {
            Id = Guid.NewGuid(),
            Protocol = "ucp",
            AgentId = "ucp-agent",
            LinkedCartId = basketA.Id,
            StateJson = """{"opaque":"no-email-here"}""",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var basketAWebhook = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = Guid.NewGuid(),
            Topic = "basket.updated",
            EntityType = "Basket",
            EntityId = basketA.Id,
            Status = OutboundDeliveryStatus.Succeeded,
            RequestBody = """{"secretBasketPii":"123 Oak Ave"}"""
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.Baskets.AddRange(basketA, basketB);
            db.ProtocolSessions.Add(basketAProtocolSession);
            db.OutboundDeliveries.Add(basketAWebhook);
            await db.SaveChangesAsync();
        }

        // Merge Source -> Target (also verifies unique MemberKey transfers cleanly without constraint collision!)
        var mergeRes = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = sourceCust.Id,
            TargetCustomerId = targetCust.Id,
            ActorUserName = "admin"
        });
        mergeRes.Success.ShouldBeTrue(string.Join("; ", mergeRes.Messages.Select(m => m.Message)));

        await using (var afterMergeDb = _fixture.CreateDbContext())
        {
            (await afterMergeDb.ProtocolSessions.AnyAsync(p => p.Id == basketAProtocolSession.Id)).ShouldBeFalse();
            var survivingTarget = await afterMergeDb.Customers.AsNoTracking().SingleAsync(c => c.Id == targetCust.Id);
            survivingTarget.MemberKey.ShouldBe(sourceMemberKey);
        }

        var eraseTarget = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = targetCust.Id,
            ConfirmationEmail = "merge.tgt@example.com",
            Reason = "GDPR erasure request",
            ActorUserName = "dpo"
        });
        eraseTarget.Success.ShouldBeTrue(string.Join("; ", eraseTarget.Messages.Select(m => m.Message)));

        await using (var afterEraseDb = _fixture.CreateDbContext())
        {
            var scrubbedWebhook = await afterEraseDb.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == basketAWebhook.Id);
            scrubbedWebhook.RequestBody.ShouldBe("[Redacted]");
        }

        // --- Part C: CreateManualOrderProposalHandler.ComputeSnapshotHashAsync hashes payload ---
        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" }
            });
        var handler = new CreateManualOrderProposalHandler(
            Mock.Of<IInvoiceService>(),
            Mock.Of<ITaxService>(),
            Mock.Of<IWarehouseService>(),
            settingsMock.Object);

        using var doc1 = JsonDocument.Parse("""{"billingAddress":{"email":"a@example.com"}}""");
        using var doc2 = JsonDocument.Parse("""{"billingAddress":{"email":"b@example.com"}}""");
        var hash1 = await handler.ComputeSnapshotHashAsync(doc1.RootElement, [], CancellationToken.None);
        var hash2 = await handler.ComputeSnapshotHashAsync(doc2.RootElement, [], CancellationToken.None);
        hash1.ShouldNotBe(hash2);
    }

    // =========================================================================
    // S10-05: Unique filtered MemberKey constraint, UpdateAsync validation parity,
    //         and concurrent IsAnonymized re-check inside write scope
    // =========================================================================

    [Fact]
    public async Task S10_05_CustomerService_EnforcesUniqueMemberKey_ValidationParity_AndConcurrentAnonymizationRecheck()
    {
        var customerService = _fixture.GetService<ICustomerService>();
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var sharedMemberKey = Guid.NewGuid();

        // 1. Unique MemberKey across CreateAsync and UpdateAsync
        var createA = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "member-a@example.com",
            FirstName = "Member",
            LastName = "A",
            MemberKey = sharedMemberKey
        });
        createA.Success.ShouldBeTrue();

        var dupCreate = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "member-b@example.com",
            MemberKey = sharedMemberKey
        });
        dupCreate.Success.ShouldBeFalse();

        var createB = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "member-b@example.com"
        });
        createB.Success.ShouldBeTrue();
        var customerB = createB.ResultObject!;

        var dupUpdate = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            MemberKey = sharedMemberKey
        });
        dupUpdate.Success.ShouldBeFalse();

        // 2. DB-level filtered unique index rejects duplicate MemberKey directly (while allowing multiple NULL MemberKeys)
        var createC = await customerService.CreateAsync(new CreateCustomerParameters { Email = "null-member@example.com" });
        createC.Success.ShouldBeTrue();

        await using (var rawDb = _fixture.CreateDbContext())
        {
            rawDb.Customers.Add(new Customer
            {
                Id = Guid.NewGuid(),
                Email = "raw-dup-member@example.com",
                MemberKey = sharedMemberKey
            });
            await Should.ThrowAsync<DbUpdateException>(() => rawDb.SaveChangesAsync());
        }

        // 3. UpdateAsync input validation parity with CreateAsync
        (await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            Email = "invalid\r\nBcc:evil@example.com"
        })).Success.ShouldBeFalse();

        (await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            PaymentTermsDays = 0
        })).Success.ShouldBeFalse();

        (await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            PaymentTermsDays = 366
        })).Success.ShouldBeFalse();

        (await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            CreditLimit = -1m
        })).Success.ShouldBeFalse();

        // 4. Concurrent GDPR erasure during CustomerSavingNotification must NOT be overwritten by UpdateAsync
        var racingPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        racingPublisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<CustomerSavingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (CustomerSavingNotification _, CancellationToken ct) =>
            {
                // Simulate concurrent compliance officer erasing customerB before UpdateAsync opens its write scope
                var erase = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
                {
                    CustomerId = customerB.Id,
                    ConfirmationEmail = "member-b@example.com",
                    Reason = "GDPR erasure request",
                    ActorUserName = "dpo"
                }, ct);
                erase.Success.ShouldBeTrue();
                return false;
            });

        var racingCustomerService = new CustomerService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerFactory>(),
            racingPublisherMock.Object,
            NullLogger<CustomerService>.Instance);

        var raceUpdate = await racingCustomerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerB.Id,
            FirstName = "Resurrected",
            LastName = "PII"
        });
        raceUpdate.Success.ShouldBeFalse();

        await using var verifyDb = _fixture.CreateDbContext();
        var persistedB = await verifyDb.Customers.AsNoTracking().SingleAsync(c => c.Id == customerB.Id);
        persistedB.IsAnonymized.ShouldBeTrue();
        persistedB.FirstName.ShouldBeNull();
        persistedB.Email.ShouldEndWith("@deleted.invalid");
    }

    // =========================================================================
    // S10-06: DSAR Export includes MarketingConsentHistory, AuditTrail,
    //         PreferredCulture, Basket LineItems/CustomProperties, Guest Baskets,
    //         historical-email communications, and InvoiceId-linked reviews
    // =========================================================================

    [Fact]
    public async Task S10_06_DsarExport_IncludesAllPersonalDataAcrossConsentTrailCultureBasketsEmailsAndReviews()
    {
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var customerService = _fixture.GetService<ICustomerService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productRoot = builder.CreateProductRoot("Custom Mug", taxGroup);
        var customer = builder.CreateCustomer("dsar.current@example.com", "Clara", "Oswald");
        customer.PreferredCulture = "en-GB";
        customer.AcceptsMarketing = true;
        var invoice = builder.CreateInvoice("dsar.historical@example.com", 45m, customer);
        invoice.BillingAddress.Email = "dsar.historical@example.com";
        await builder.SaveChangesAsync();

        // Update marketing consent so a MarketingConsent AuditTrailEntry is written
        await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            AcceptsMarketing = false,
            MarketingConsentSource = "AccountPortal"
        });

        var ownedBasket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Currency = "GBP",
            CurrencySymbol = "£",
            CustomPropertiesJson = """{"giftWrap":"Gold"}""",
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Sku = "MUG-1",
                    Name = "Custom Mug",
                    Quantity = 2,
                    Amount = 15m,
                    LineItemType = LineItemType.Product,
                    CustomPropertiesJson = """{"engraving":"C.O."}"""
                }
            ]
        };
        var guestBasket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = null,
            Currency = "GBP",
            CurrencySymbol = "£",
            BillingAddress = new Address { Name = "Clara Oswald", Email = "dsar.current@example.com" }
        };
        var historicalEmailDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.OrderCreated,
            Status = OutboundDeliveryStatus.Succeeded,
            EmailRecipients = "dsar.historical@example.com",
            EmailSubject = "Historical Receipt",
            EmailBody = "Receipt"
        };

        var reviewFactory = _fixture.GetService<ReviewFactory>();
        var altEmailReview = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Clara Alt",
            rating: 5,
            body: "Great mug!",
            title: "Love it",
            authorEmail: "clara.alt-review@example.com",
            customerId: null,
            invoiceId: invoice.Id,
            status: ReviewStatus.Approved);
        var (altEmailInvitation, _) = reviewFactory.CreateInvitation(
            invoiceId: invoice.Id,
            customerEmail: "clara.alt-review@example.com",
            customerName: "Clara Alt",
            scheduledForUtc: DateTime.UtcNow.AddDays(1),
            providerAlias: Constants.ReviewProviders.Aliases.Merchello,
            customerId: null);

        await using (var db = _fixture.CreateDbContext())
        {
            db.Baskets.AddRange(ownedBasket, guestBasket);
            db.OutboundDeliveries.Add(historicalEmailDelivery);
            db.ProductReviews.Add(altEmailReview);
            db.ReviewInvitations.Add(altEmailInvitation);
            await db.SaveChangesAsync();
        }

        var exportRes = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id,
            IncludeOperationalLogs = true,
            IncludeInternalNotes = false
        });
        exportRes.Success.ShouldBeTrue(string.Join("; ", exportRes.Messages.Select(m => m.Message)));

        var export = exportRes.ResultObject!;
        export.Profile.PreferredCulture.ShouldBe("en-GB");
        export.MarketingConsentHistory.ShouldNotBeEmpty();
        export.AuditTrail.ShouldNotBeEmpty();

        // ActiveBaskets includes BOTH owned basket (with LineItems + CustomProperties) and guest basket
        export.BasketsAndAbandonedCheckouts.ActiveBaskets.Select(b => b.Id).ShouldContain(ownedBasket.Id);
        export.BasketsAndAbandonedCheckouts.ActiveBaskets.Select(b => b.Id).ShouldContain(guestBasket.Id);

        var exportedOwnedBasket = export.BasketsAndAbandonedCheckouts.ActiveBaskets.Single(b => b.Id == ownedBasket.Id);
        exportedOwnedBasket.CustomProperties.ShouldNotBeNull();
        exportedOwnedBasket.CustomProperties!["giftWrap"].ShouldBe("Gold");
        exportedOwnedBasket.LineItems.Count.ShouldBe(1);
        exportedOwnedBasket.LineItems[0].CustomProperties.ShouldNotBeNull();
        exportedOwnedBasket.LineItems[0].CustomProperties!["engraving"].ShouldBe("C.O.");

        // OutboundCommunications includes email sent to historical invoice billing email
        export.OutboundCommunications.Select(c => c.Id).ShouldContain(historicalEmailDelivery.Id);

        // ReviewsDsarExportContributor includes InvoiceId-linked review & invitation under alternate email
        var contributor = new ReviewsDsarExportContributor(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        var reviewSection = await contributor.CollectAsync(customer.Id, customer.Email, CancellationToken.None);
        reviewSection.ShouldNotBeNull();
        var reviewJson = JsonSerializer.Serialize(reviewSection);
        reviewJson.ShouldContain(altEmailReview.Id.ToString());
        reviewJson.ShouldContain(altEmailInvitation.Id.ToString());
    }
}
