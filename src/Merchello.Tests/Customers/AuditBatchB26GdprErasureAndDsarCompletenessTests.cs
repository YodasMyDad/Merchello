using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class AuditBatchB26GdprErasureAndDsarCompletenessTests(ServiceTestFixture fixture)
{
    private readonly ServiceTestFixture _fixture = fixture;

    [Fact]
    public async Task S10_04_EraseCustomerAsync_ScrubsShipmentLineItemsJsonSnapshot()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse);
        var customer = dataBuilder.CreateCustomer(email: "engrave.buyer@example.com", firstName: "Elena", lastName: "Sterling");
        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 100m, customer: customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var shipment = dataBuilder.CreateShipment(order, warehouse);
        shipment.LineItems =
        [
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Name = "Engraved Watch",
                Sku = "WTC-1",
                Quantity = 1,
                Amount = 100m,
                CustomPropertiesJson = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Engraving"] = "Elena Sterling - 555-0142"
                }),
                ProtectedExtendedDataJson = "{\"secretToken\":\"private\"}",
                ExtendedData = new Dictionary<string, object>
                {
                    ["RecipientEmail"] = "engrave.buyer@example.com",
                    ["PersonalMessage"] = "Happy Birthday Elena Sterling",
                    ["CustomNote"] = "Contact engrave.buyer@example.com"
                }
            }
        ];
        await dataBuilder.SaveChangesAsync();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ConfirmationEmail = customer.Email,
            Reason = "GDPR Art. 17"
        });
        eraseRes.Success.ShouldBeTrue();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using var scope = scopeProvider.CreateScope();
        var reloaded = await scope.ExecuteWithContextAsync(async db =>
            await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == shipment.Id));
        scope.Complete();

        reloaded.LineItems.Count.ShouldBe(1);
        var item = reloaded.LineItems[0];
        item.CustomPropertiesJson.ShouldBeNull();
        item.ProtectedExtendedDataJson.ShouldBeNull();
        item.ExtendedData.ContainsKey("RecipientEmail").ShouldBeFalse();
        item.ExtendedData.ContainsKey("PersonalMessage").ShouldBeFalse();
        var serialized = JsonSerializer.Serialize(reloaded.LineItems);
        serialized.ShouldNotContain("engrave.buyer@example.com");
        serialized.ShouldNotContain("Elena Sterling");
    }

    [Fact]
    public async Task S10_05_EraseCustomerAsync_ScrubsLegacyPaymentEntityTypeWithInvoiceId_AndReplyToHeader()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse);
        var customer = dataBuilder.CreateCustomer(email: "pay.audit@example.com", firstName: "Marcus", lastName: "Vane");
        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 75m, customer: customer);
        dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        await dataBuilder.SaveChangesAsync();

        var webhookDeliveryId = Guid.NewGuid();
        var emailDeliveryId = Guid.NewGuid();
        var replyToDeliveryId = Guid.NewGuid();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                // Historical invoice.paid webhook stamped with EntityType="Payment" and EntityId=invoice.Id
                db.OutboundDeliveries.Add(new OutboundDelivery
                {
                    Id = webhookDeliveryId,
                    DeliveryType = OutboundDeliveryType.Webhook,
                    Topic = Constants.WebhookTopics.InvoicePaid,
                    EntityType = "Payment",
                    EntityId = invoice.Id,
                    TargetUrl = "https://erp.example.com/hook",
                    RequestBody = "{\"customer\":\"Marcus Vane\",\"email\":\"pay.audit@example.com\"}",
                    Status = OutboundDeliveryStatus.Succeeded
                });

                // Historical internal finance payment.created email stamped with EntityType="Payment" and EntityId=invoice.Id
                db.OutboundDeliveries.Add(new OutboundDelivery
                {
                    Id = emailDeliveryId,
                    DeliveryType = OutboundDeliveryType.Email,
                    Topic = Constants.EmailTopics.PaymentCreated,
                    EntityType = "Payment",
                    EntityId = invoice.Id,
                    EmailRecipients = "finance@merchant.test",
                    EmailSubject = "Payment received from Marcus Vane",
                    EmailBody = "<p>Paid by pay.audit@example.com</p>",
                    Status = OutboundDeliveryStatus.Succeeded
                });

                // Email where customer appears ONLY in ExtendedData["replyTo"]
                db.OutboundDeliveries.Add(new OutboundDelivery
                {
                    Id = replyToDeliveryId,
                    DeliveryType = OutboundDeliveryType.Email,
                    Topic = "custom.contact",
                    EmailRecipients = "support@merchant.test",
                    EmailSubject = "Inquiry",
                    EmailBody = "<p>Hello from Marcus Vane</p>",
                    ExtendedData = new Dictionary<string, object> { ["replyTo"] = "pay.audit@example.com" },
                    Status = OutboundDeliveryStatus.Succeeded
                });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var res = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ConfirmationEmail = customer.Email,
            Reason = "GDPR Art. 17"
        });
        res.Success.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            var deliveries = await scope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries.AsNoTracking()
                    .Where(d => d.Id == webhookDeliveryId || d.Id == emailDeliveryId || d.Id == replyToDeliveryId)
                    .ToDictionaryAsync(d => d.Id));
            scope.Complete();

            deliveries[webhookDeliveryId].RequestBody.ShouldBe("[Redacted]");
            deliveries[emailDeliveryId].EmailBody.ShouldBeNull();
            deliveries[emailDeliveryId].EmailSubject.ShouldBe("[Redacted]");
            deliveries[replyToDeliveryId].EmailBody.ShouldBeNull();
            deliveries[replyToDeliveryId].ExtendedData.ContainsKey("replyTo").ShouldBeFalse();
        }
    }

    [Fact]
    public async Task S10_06_EraseCustomerAsync_ScrubsJsonEscapedPii_DataSyncMessageAndCsv_GuestBasket_LinkedCartId_CrossCustomerDraftBilling()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();

        const string plusEmail = "alice+vip@example.com";
        const string quoteFirstName = "Sarah";
        const string quoteLastName = "O'Connor";
        const string fullName = "Sarah O'Connor";

        var erasedCustomer = dataBuilder.CreateCustomer(email: plusEmail, firstName: quoteFirstName, lastName: quoteLastName);
        var otherCustomer = dataBuilder.CreateCustomer(email: "bob.owner@example.com", firstName: "Bob", lastName: "Owner");
        await dataBuilder.SaveChangesAsync();

        var artifactService = _fixture.GetService<IDataSyncArtifactService>();
        var csvContent = $"Email,First Name,Last Name\n{plusEmail},{quoteFirstName},{quoteLastName}\n";
        await using var csvStream = new MemoryStream(Encoding.UTF8.GetBytes(csvContent));
        var (_, savedCsvPath, _) = await artifactService.SaveSessionArtifactAsync("customers.csv", csvStream, 1024 * 1024);

        var guestBasketId = Guid.NewGuid();
        var linkedCartSessionId = Guid.NewGuid();
        var jsonEscapedSessionId = Guid.NewGuid();
        var idempId = Guid.NewGuid();
        var fulfilmentLogId = Guid.NewGuid();
        var dataSyncRunId = Guid.NewGuid();
        var dataSyncIssueId = Guid.NewGuid();
        var dataSyncSessionId = Guid.NewGuid();
        var mcpProposalId = Guid.NewGuid();
        var crossDraftId = Guid.NewGuid();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                // Unlinked guest basket (CustomerId == null) containing plusEmail in BillingAddress JSON
                db.Baskets.Add(new Basket
                {
                    Id = guestBasketId,
                    CustomerId = null,
                    Currency = "USD",
                    BillingAddress = new Address { Name = fullName, Email = plusEmail, CountryCode = "US" },
                    ShippingAddress = new Address { Name = fullName, CountryCode = "US" }
                });

                // ProtocolSession linked via LinkedCartId (no email in StateJson!)
                db.ProtocolSessions.Add(new ProtocolSession
                {
                    Id = linkedCartSessionId,
                    Protocol = "ucp",
                    AgentId = "agent-b26",
                    LinkedCartId = guestBasketId,
                    StateJson = "{\"status\":\"open\"}",
                    Status = "open",
                    ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
                });

                // JSON-serialized records using default System.Text.Json escaping ('+' -> \u002B, '\'' -> \u0027)
                var escapedPayload = JsonSerializer.Serialize(new { email = plusEmail, name = fullName });

                db.ProtocolSessions.Add(new ProtocolSession
                {
                    Id = jsonEscapedSessionId,
                    Protocol = "ucp",
                    AgentId = "agent-b26",
                    StateJson = escapedPayload,
                    Status = "open",
                    ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
                });

                db.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
                {
                    Id = idempId,
                    CompositeKeyHash = "hash-" + Guid.NewGuid().ToString("N"),
                    Protocol = "ucp",
                    AgentId = "agent-b26",
                    HttpMethod = "POST",
                    RequestPath = "/checkout",
                    IdempotencyKey = "idem-" + Guid.NewGuid().ToString("N")[..8],
                    RequestBodyHash = "hash",
                    State = "completed",
                    StatusCode = 200,
                    ResponseBody = escapedPayload,
                    ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1)
                });

                var fulfilmentConfig = new FulfilmentProviderConfiguration
                {
                    Id = Guid.NewGuid(),
                    ProviderKey = "shipbob",
                    DisplayName = "ShipBob B26",
                    IsEnabled = true
                };
                db.Set<FulfilmentProviderConfiguration>().Add(fulfilmentConfig);

                db.FulfilmentWebhookLogs.Add(new FulfilmentWebhookLog
                {
                    Id = fulfilmentLogId,
                    ProviderConfigurationId = fulfilmentConfig.Id,
                    MessageId = "msg-" + Guid.NewGuid().ToString("N")[..8],
                    EventType = "order.shipped",
                    Payload = escapedPayload,
                    ProcessedAt = DateTime.UtcNow
                });

                db.DataSyncRuns.Add(new DataSyncRun
                {
                    Id = dataSyncRunId,
                    EntityType = DataSyncEntityType.Customers,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Completed,
                    InputFilePath = savedCsvPath
                });

                db.DataSyncIssues.Add(new DataSyncIssue
                {
                    Id = dataSyncIssueId,
                    RunId = dataSyncRunId,
                    Severity = DataSyncIssueSeverity.Error,
                    Stage = DataSyncStage.Validation,
                    Code = "invalid_customer_email",
                    Message = $"Row 2 skipped: invalid email '{plusEmail}' for {fullName}.",
                    RowNumber = 2,
                    EntityKey = "row-2"
                });

                db.DataSyncSessions.Add(new DataSyncSession
                {
                    Id = dataSyncSessionId,
                    EntityType = DataSyncEntityType.Customers,
                    ArtifactFilePath = savedCsvPath,
                    DryRunPreviewJson = escapedPayload,
                    DateCreatedUtc = DateTime.UtcNow,
                    DateUpdatedUtc = DateTime.UtcNow
                });

                db.McpActionProposals.Add(new McpActionProposal
                {
                    Id = mcpProposalId,
                    ActionKind = McpActionKind.Discount,
                    Title = "Update customer",
                    Summary = "Pending change",
                    PayloadJson = escapedPayload,
                    Status = McpProposalStatus.Pending,
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
                });

                // Cross-customer DraftOrder owned by Bob, where Alice is BillingAddress.Email (NOT ShippingAddress.Email)
                db.DraftOrders.Add(new DraftOrder
                {
                    Id = crossDraftId,
                    DraftNumber = "DRF-CROSS-1",
                    CustomerId = otherCustomer.Id,
                    CustomerEmail = plusEmail,
                    CurrencyCode = "USD",
                    Status = DraftOrderStatus.Open,
                    BillingAddress = new Address
                    {
                        Name = fullName,
                        AddressOne = "12 Billing Ln",
                        Email = plusEmail,
                        CountryCode = "US"
                    },
                    ShippingAddress = new Address
                    {
                        Name = "Bob Owner",
                        AddressOne = "99 Bob St",
                        Email = otherCustomer.Email,
                        CountryCode = "US"
                    }
                });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var res = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = erasedCustomer.Id,
            ConfirmationEmail = plusEmail,
            Reason = "GDPR Art. 17"
        });
        res.Success.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                (await db.Baskets.AsNoTracking().AnyAsync(b => b.Id == guestBasketId)).ShouldBeFalse();
                (await db.ProtocolSessions.AsNoTracking().AnyAsync(ps => ps.Id == linkedCartSessionId)).ShouldBeFalse();
                (await db.ProtocolSessions.AsNoTracking().AnyAsync(ps => ps.Id == jsonEscapedSessionId)).ShouldBeFalse();

                var idemp = await db.ProtocolIdempotencyRecords.AsNoTracking().SingleAsync(r => r.Id == idempId);
                idemp.ResponseBody.ShouldBe("[Redacted]");

                var log = await db.FulfilmentWebhookLogs.AsNoTracking().SingleAsync(l => l.Id == fulfilmentLogId);
                log.Payload.ShouldBe("[Redacted]");

                var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.Id == dataSyncIssueId);
                issue.Message.ShouldNotContain(plusEmail);
                issue.Message.ShouldNotContain(fullName);

                var dsSession = await db.DataSyncSessions.AsNoTracking().SingleAsync(s => s.Id == dataSyncSessionId);
                (dsSession.DryRunPreviewJson ?? string.Empty).ShouldNotContain("alice");
                (dsSession.DryRunPreviewJson ?? string.Empty).ShouldNotContain("Connor");
                dsSession.ArtifactFilePath.ShouldBeNull();

                var dsRun = await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == dataSyncRunId);
                dsRun.InputFilePath.ShouldBeNull();

                var proposal = await db.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == mcpProposalId);
                proposal.Status.ShouldBe(McpProposalStatus.Cancelled);
                proposal.PayloadJson.ShouldBeNull();
                proposal.PreviewJson.ShouldBeNull();
                proposal.ResultJson.ShouldBeNull();

                var crossDraft = await db.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == crossDraftId);
                crossDraft.Status.ShouldBe(DraftOrderStatus.Open); // Bob's draft NOT cancelled
                crossDraft.CustomerEmail.ShouldBeNull();
                crossDraft.BillingAddress.Email.ShouldBeNull();
                crossDraft.BillingAddress.Name.ShouldBe("Anonymized");
                crossDraft.ShippingAddress.Name.ShouldBe("Bob Owner"); // Bob's own shipping preserved

                return true;
            });
            scope.Complete();
        }

        // Verify CSV artifact was deleted from disk
        await using var reopened = await artifactService.OpenReadAsync(savedCsvPath);
        reopened.ShouldBeNull();
    }

    [Fact]
    public async Task S10_06_ChainedCustomerMerges_PreserveTransitiveLineageAndEraseZeroInvoiceSourceEmail()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var custA = dataBuilder.CreateCustomer(email: "chain.a@example.com", firstName: "A", lastName: "One");
        var custB = dataBuilder.CreateCustomer(email: "chain.b@example.com", firstName: "B", lastName: "Two");
        var custC = dataBuilder.CreateCustomer(email: "chain.c@example.com", firstName: "C", lastName: "Three");
        var custD = dataBuilder.CreateCustomer(email: "chain.d@example.com", firstName: "D", lastName: "Four");
        await dataBuilder.SaveChangesAsync();

        var mergeService = _fixture.GetService<ICustomerMergeService>();
        // Chain: A -> B, C -> D, then B -> D (zero invoices on any customer!)
        (await mergeService.MergeAsync(new MergeCustomersParameters { SourceCustomerId = custA.Id, TargetCustomerId = custB.Id })).Success.ShouldBeTrue();
        (await mergeService.MergeAsync(new MergeCustomersParameters { SourceCustomerId = custC.Id, TargetCustomerId = custD.Id })).Success.ShouldBeTrue();
        (await mergeService.MergeAsync(new MergeCustomersParameters { SourceCustomerId = custB.Id, TargetCustomerId = custD.Id })).Success.ShouldBeTrue();

        var auditForCustAId = Guid.NewGuid();
        var issueForEmailAId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.AuditTrailEntries.Add(new AuditTrailEntry
                {
                    Id = auditForCustAId,
                    EntityType = "Customer",
                    EntityId = custA.Id,
                    EntityReference = "chain.a@example.com",
                    Action = AuditAction.Updated,
                    ActionDescription = "Legacy profile edit",
                    IpAddress = "198.51.100.10"
                });

                db.DataSyncRuns.Add(new DataSyncRun
                {
                    Id = runId,
                    EntityType = DataSyncEntityType.Customers,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Completed
                });

                db.DataSyncIssues.Add(new DataSyncIssue
                {
                    Id = issueForEmailAId,
                    RunId = runId,
                    Severity = DataSyncIssueSeverity.Warning,
                    Stage = DataSyncStage.Import,
                    Code = "note",
                    Message = "Historical source chain.a@example.com",
                    RowNumber = 1,
                    EntityKey = "chain.a@example.com"
                });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = custD.Id,
            ConfirmationEmail = custD.Email,
            Reason = "GDPR Art. 17"
        });
        eraseRes.Success.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var auditA = await db.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.Id == auditForCustAId);
                (auditA.EntityReference ?? string.Empty).ShouldNotContain("chain.a@example.com");
                auditA.IpAddress.ShouldBeNull();

                var issueA = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.Id == issueForEmailAId);
                issueA.EntityKey!.ShouldNotContain("chain.a@example.com");
                issueA.Message.ShouldNotContain("chain.a@example.com");
                return true;
            });
            scope.Complete();
        }
    }

    [Fact]
    public async Task S10_06_SqlLikeUnderscoreEscaping_DoesNotCorruptUnrelatedAuditEntries_AndCommittedCsvCleanupWorks()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var erasedCustomer = dataBuilder.CreateCustomer(email: "a_b@example.com", firstName: "Alpha", lastName: "Underscore");
        await dataBuilder.SaveChangesAsync();

        var unrelatedOrderAuditId = Guid.NewGuid();
        var matchingOrderAuditId = Guid.NewGuid();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.AuditTrailEntries.Add(new AuditTrailEntry
                {
                    Id = unrelatedOrderAuditId,
                    EntityType = "Order",
                    EntityId = Guid.NewGuid(),
                    Action = AuditAction.Updated,
                    ActionDescription = "Unrelated order update",
                    IpAddress = "203.0.113.77",
                    UserAgent = "Mozilla/5.0 Unrelated",
                    ExtendedData = new Dictionary<string, object> { ["contact"] = "axb@example.com" }
                });

                db.AuditTrailEntries.Add(new AuditTrailEntry
                {
                    Id = matchingOrderAuditId,
                    EntityType = "Order",
                    EntityId = Guid.NewGuid(),
                    Action = AuditAction.Updated,
                    ActionDescription = "Matching order update",
                    IpAddress = "203.0.113.88",
                    UserAgent = "Mozilla/5.0 Matching",
                    ExtendedData = new Dictionary<string, object> { ["contact"] = "a_b@example.com" }
                });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        (await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = erasedCustomer.Id,
            ConfirmationEmail = erasedCustomer.Email,
            Reason = "GDPR Art. 17"
        })).Success.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            var unrelated = await scope.ExecuteWithContextAsync(async db =>
                await db.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.Id == unrelatedOrderAuditId));
            var matching = await scope.ExecuteWithContextAsync(async db =>
                await db.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.Id == matchingOrderAuditId));
            scope.Complete();

            unrelated.IpAddress.ShouldBe("203.0.113.77");
            unrelated.UserAgent.ShouldBe("Mozilla/5.0 Unrelated");
            matching.IpAddress.ShouldBeNull();
            matching.UserAgent.ShouldBeNull();
        }

        // Committed DataSync session past retention has its CSV artifact purged by CleanupExpiredAsync
        var artifactService = _fixture.GetService<IDataSyncArtifactService>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Email\nold@example.com\n"));
        var (_, committedCsvPath, _) = await artifactService.SaveSessionArtifactAsync("committed.csv", stream, 1024 * 1024);

        var oldCommittedSessionId = Guid.NewGuid();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncSessions.Add(new DataSyncSession
                {
                    Id = oldCommittedSessionId,
                    EntityType = DataSyncEntityType.Customers,
                    Status = DataSyncSessionStatus.Committed,
                    ArtifactFilePath = committedCsvPath,
                    DateCreatedUtc = DateTime.UtcNow.AddDays(-5),
                    DateUpdatedUtc = DateTime.UtcNow.AddDays(-5)
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        await dataSyncService.CleanupExpiredAsync();

        await using var afterCleanup = await artifactService.OpenReadAsync(committedCsvPath);
        afterCleanup.ShouldBeNull();
    }

    [Fact]
    public async Task S10_07_DraftOrderDsarExportContributor_OmitsThirdPartyShippingPiiOnCrossCustomerDrafts()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customerA = dataBuilder.CreateCustomer(email: "ap.contact@company.test", firstName: "Alice", lastName: "Accounts");
        var customerB = dataBuilder.CreateCustomer(email: "owner.b@company.test", firstName: "Bob", lastName: "Buyer");
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.DraftOrders.Add(new DraftOrder
                {
                    Id = Guid.NewGuid(),
                    DraftNumber = "DRF-DSAR-1",
                    CustomerId = customerB.Id,
                    CustomerEmail = customerB.Email,
                    CurrencyCode = "USD",
                    Status = DraftOrderStatus.Open,
                    BillingAddress = new Address
                    {
                        Name = "Alice Accounts",
                        AddressOne = "1 Finance Way",
                        Email = customerA.Email,
                        CountryCode = "US"
                    },
                    ShippingAddress = new Address
                    {
                        Name = "Charlie ThirdParty",
                        AddressOne = "777 Private Home Rd",
                        Email = "charlie@other.test",
                        Phone = "+1-555-0199",
                        CountryCode = "US"
                    }
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var exportRes = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customerA.Id
        });
        exportRes.Success.ShouldBeTrue();
        var json = JsonSerializer.Serialize(exportRes.ResultObject);

        json.ShouldContain("Alice Accounts");
        json.ShouldNotContain("Charlie ThirdParty");
        json.ShouldNotContain("charlie@other.test");
        json.ShouldNotContain("+1-555-0199");
        json.ShouldNotContain("777 Private Home Rd");
    }
}
