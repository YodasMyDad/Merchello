using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// MG-4: erasure must not leave address/phone data in finished MCP proposals or DataSync issue cell values (token
/// redaction only catches the exact email and "First Last"), and must not redact unrelated fulfilment webhook logs
/// whose payload merely contains the customer's short fulfilment reference inside a longer value.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditErasureRedactionScopeTests
{
    private const string Email = "mg4.subject@example.com";
    private const string Street = "77 Juniper Mews";
    private const string Phone = "+44 7700 900123";

    private readonly ServiceTestFixture _fixture;

    public PostAuditErasureRedactionScopeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task FinishedProposals_LoseTheirJson_WhilePendingProposalsStayTokenRedactedAndExecutable()
    {
        var customerId = await SeedCustomerAsync();
        var executedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        var addressPayload = $"{{\"customerId\":\"{customerId:D}\",\"address\":\"{Street}\",\"phone\":\"{Phone}\",\"email\":\"{Email}\"}}";

        await using (var db = _fixture.CreateDbContext())
        {
            db.McpActionProposals.Add(new McpActionProposal
            {
                Id = executedId,
                ActionKind = McpActionKind.Discount,
                Status = McpProposalStatus.Executed,
                Title = "Staged order",
                Summary = "Executed",
                TargetIdsJson = $"[\"{customerId:D}\"]",
                PayloadJson = addressPayload,
                PreviewJson = $"{{\"shipTo\":\"{Street}\",\"phone\":\"{Phone}\"}}",
                ResultJson = $"{{\"deliveredTo\":\"{Street}\"}}",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            db.McpActionProposals.Add(new McpActionProposal
            {
                Id = pendingId,
                ActionKind = McpActionKind.Discount,
                Status = McpProposalStatus.Pending,
                Title = "Staged order",
                Summary = "Pending",
                TargetIdsJson = $"[\"{customerId:D}\"]",
                PayloadJson = addressPayload,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await db.SaveChangesAsync();
        }

        await EraseAsync(customerId);

        await using (var db = _fixture.CreateDbContext())
        {
            var executed = await db.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == executedId);
            executed.PayloadJson.ShouldBeNull();
            executed.PreviewJson.ShouldBeNull();
            executed.ResultJson.ShouldBeNull();

            // S10-04: Pending proposals targeting an erased customer are cancelled and have their JSON cleared
            // so street/phone PII cannot survive in PayloadJson and stale proposals cannot execute post-erasure.
            var pending = await db.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == pendingId);
            pending.Status.ShouldBe(McpProposalStatus.Cancelled);
            pending.ErrorCode.ShouldBe("gdpr_customer_erased");
            pending.PayloadJson.ShouldBeNull();
            pending.PreviewJson.ShouldBeNull();
            pending.ResultJson.ShouldBeNull();
        }
    }

    [Fact]
    public async Task MatchedDataSyncIssues_HaveTheirRawAndSuggestedValuesCleared()
    {
        var customerId = await SeedCustomerAsync();
        var issueId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            var run = new DataSyncRun
            {
                Id = Guid.NewGuid(),
                EntityType = DataSyncEntityType.Customers,
                Direction = DataSyncDirection.Import,
                Status = DataSyncRunStatus.Completed
            };
            db.DataSyncRuns.Add(run);
            db.DataSyncIssues.Add(new DataSyncIssue
            {
                Id = issueId,
                RunId = run.Id,
                Severity = DataSyncIssueSeverity.Warning,
                Code = "invalid_address",
                Message = $"Address for {Email} could not be parsed",
                EntityKey = Email,
                RawValue = $"{Street}, {Phone}",
                SuggestedValue = $"{Street}, London"
            });
            await db.SaveChangesAsync();
        }

        await EraseAsync(customerId);

        await using (var db = _fixture.CreateDbContext())
        {
            var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.Id == issueId);
            issue.RawValue.ShouldBeNull();
            issue.SuggestedValue.ShouldBeNull();
            (issue.EntityKey ?? string.Empty).ShouldNotContain(Email);
        }
    }

    [Fact]
    public async Task FulfilmentWebhookLogs_AreMatchedByDelimitedReference_NotByBareSubstring()
    {
        var customerId = await SeedCustomerAsync(fulfilmentReference: "1001");
        var ownLogId = Guid.NewGuid();
        var unrelatedLogId = Guid.NewGuid();
        const string unrelatedPayload = "{\"orderRef\":\"21001\",\"tracking\":\"1001234\",\"recipient\":\"Someone Else\"}";

        await using (var db = _fixture.CreateDbContext())
        {
            var config = new FulfilmentProviderConfiguration
            {
                Id = Guid.NewGuid(),
                ProviderKey = "shipbob",
                DisplayName = "ShipBob MG-4",
                IsEnabled = true
            };
            db.Set<FulfilmentProviderConfiguration>().Add(config);
            db.FulfilmentWebhookLogs.Add(new FulfilmentWebhookLog
            {
                Id = ownLogId,
                ProviderConfigurationId = config.Id,
                MessageId = "msg-own",
                EventType = "shipment.updated",
                Payload = $"{{\"orderRef\":\"1001\",\"shipTo\":\"{Street}\"}}"
            });
            db.FulfilmentWebhookLogs.Add(new FulfilmentWebhookLog
            {
                Id = unrelatedLogId,
                ProviderConfigurationId = config.Id,
                MessageId = "msg-unrelated",
                EventType = "shipment.updated",
                Payload = unrelatedPayload
            });
            await db.SaveChangesAsync();
        }

        await EraseAsync(customerId);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.FulfilmentWebhookLogs.AsNoTracking().SingleAsync(l => l.Id == ownLogId)).Payload.ShouldBe("[Redacted]");
            (await db.FulfilmentWebhookLogs.AsNoTracking().SingleAsync(l => l.Id == unrelatedLogId)).Payload.ShouldBe(unrelatedPayload);
        }
    }

    private async Task<Guid> SeedCustomerAsync(string? fulfilmentReference = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Mona", "Gee");
        if (fulfilmentReference != null)
        {
            var warehouse = builder.CreateWarehouse("Main Warehouse");
            var shippingOption = builder.CreateShippingOption("Standard", warehouse, 5m);
            var invoice = builder.CreateInvoice(Email, 50m, customer);
            var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
            order.FulfilmentProviderReference = fulfilmentReference;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer.Id;
    }

    private async Task EraseAsync(Guid customerId)
    {
        var result = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId,
            Reason = "GDPR Art. 17 request",
            ActorUserName = "DPO"
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }
}
