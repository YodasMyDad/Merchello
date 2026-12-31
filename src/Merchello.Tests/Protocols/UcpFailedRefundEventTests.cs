using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Returns.Models;
using Merchello.Tests.Payments;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent hears what became of a refund, also when the gateway changes its mind later.
/// </summary>
[Collection("Integration Tests")]
public class UcpFailedRefundEventTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private readonly GatewayWebhookHarness _harness = new(fixture);
    private FakeRefundGateway _gateway = null!;
    private Payment _payment = null!;

    public async Task InitializeAsync()
    {
        fixture.GetService<MockHttpMessageHandler>().Reset();
        _gateway = FakeRefundGateway.Register(fixture, "card");
        var invoice = await _harness.CreateInvoiceAsync();
        await using (var db = fixture.CreateDbContext())
        {
            UcpTestAgent.MakeUcp(await db.Invoices.SingleAsync(i => i.Id == invoice.Id));
            await db.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        _payment = await _harness.RecordAsync(invoice, "card", "pay_1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RefundThatFailed_IsToldOnce()
    {
        var reference = await RefundAsync(40m);

        await FailAsync(reference);
        await FailAsync(reference);

        (await GetToldAsync()).ShouldBe(["completed 4000", "failed 4000"]);
    }

    [Fact]
    public async Task PartOfASplitRefund_ThatFailed_IsToldApartFromTheRest()
    {
        await ReportMadeAsync("re_1,re_2", 40m);

        await FailAsync("re_2", 15m);
        await FailAsync("re_2", 15m);
        await FailAsync("re_1", 25m);

        (await GetToldAsync()).ShouldBe(["completed 4000", "failed 1500, completed 2500", "failed 1500, failed 2500"]);
    }

    [Fact]
    public async Task RefundThatWasMadeAfterAll_IsToldOnce()
    {
        var reference = await RefundAsync(40m);
        await FailAsync(reference);

        await ReportMadeAsync(reference, 40m);
        await ReportMadeAsync(reference, 40m);

        (await GetToldAsync()).ShouldBe(["completed 4000", "failed 4000", "completed 4000"]);
    }

    [Fact]
    public async Task PartThatWasMadeAfterAll_IsToldOnce()
    {
        await ReportMadeAsync("re_1,re_2", 40m);
        await FailAsync("re_2", 15m);

        await ReportMadeAsync("re_2", 15m);
        await ReportMadeAsync("re_2", 15m);

        (await GetToldAsync()).ShouldBe(["completed 4000", "failed 1500, completed 2500", "completed 1500, completed 2500"]);
    }

    /// <summary>The gateway was not clear. The refund counts as made until staff say that it was not.</summary>
    [Theory]
    [InlineData(UnconfirmedRefundAction.TreatAsNotRefunded, new[] { "completed 4000", "failed 4000" })]
    [InlineData(UnconfirmedRefundAction.RecordAsRefunded, new[] { "completed 4000" })]
    public async Task AnswerOfStaff_IsTold(UnconfirmedRefundAction answer, string[] expected)
    {
        await FailAsync(await RefundAsync(40m), 40m, isOutcomeUnknown: true);
        var question = (await _harness.Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = _payment.Id }))
            .ResultObject!.UnconfirmedRefunds.ShouldHaveSingleItem();

        var result = await ActivatorUtilities
            .CreateInstance<UnconfirmedRefundService>(fixture.ServiceProvider, _harness.Payments, _harness.Published)
            .ResolveAsync(new ResolveUnconfirmedRefundParameters { PaymentId = question.PaymentId, RefundId = question.Id, Action = answer });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await GetToldAsync()).ShouldBe(expected);
    }

    /// <summary>The tests find the handlers by themselves; the shop needs a line for each notification.</summary>
    [Fact]
    public void EveryNotificationOfTheHandler_IsRegisteredAtStartup()
    {
        var handled = typeof(UcpOrderWebhookHandler).GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
            .Select(i => i.GetGenericArguments()[0].Name);
        var registered = Regex.Matches(
                StartupSourceReader.ReadAllRegistrationSources(),
                @"AddNotificationAsyncHandler<\s*(?:[\w.]+\.)?(\w+)\s*,\s*UcpOrderWebhookHandler\s*>")
            .Select(m => m.Groups[1].Value);

        registered.ShouldBe(handled, ignoreOrder: true);
    }

    /// <returns>The ID of the refund at the gateway.</returns>
    private async Task<string> RefundAsync(decimal amount)
    {
        var result = await _harness.Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = _payment.Id, Amount = amount, Reason = "Damaged", IdempotencyKey = "first"
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
        return _gateway.ReferenceOf("first");
    }

    private async Task FailAsync(string reference, decimal? amount = null, bool isOutcomeUnknown = false)
    {
        (await _harness.Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = reference,
            OriginalTransactionId = "pay_1",
            Amount = amount,
            IsOutcomeUnknown = isOutcomeUnknown,
            Reason = "account closed"
        })).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ReportMadeAsync(string reference, decimal amount)
    {
        (await _harness.Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = reference,
            OriginalTransactionId = "pay_1",
            Amount = amount,
            CurrencyCode = "GBP",
            WebhookEventId = $"evt_{reference}"
        })).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>What each event said about the refunds of the order, the smallest refund first.</summary>
    private async Task<List<string>> GetToldAsync()
    {
        await using var db = fixture.CreateDbContext();
        var events = await db.OutboundDeliveries.AsNoTracking()
            .Where(d => d.Topic == "order.adjusted")
            .OrderBy(d => d.DateCreated)
            .ToListAsync();
        return events.ConvertAll(e => string.Join(", ", JsonNode.Parse(e.RequestBody!)!["adjustments"]!.AsArray()
            .Select(a => (Status: a!["status"]!.GetValue<string>(), Amount: -a["totals"]![0]!["amount"]!.GetValue<long>()))
            .OrderBy(a => a.Amount)
            .Select(a => $"{a.Status} {a.Amount}")));
    }
}
