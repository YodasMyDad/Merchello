using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// A payment that is saved ends in one announced order and one completed session, also when the process stops halfway and
/// the agent never asks again.
/// </summary>
[Collection("Integration Tests")]
public class UcpLatePaidOrderTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    /// <summary>The process stops after the charge, and before or after the payment and the session are saved.</summary>
    [Theory]
    [InlineData("before the payment is saved")]
    [InlineData("before the order is announced")]
    [InlineData("before the session is completed")]
    public async Task ProcessThatStopsAfterTheCharge_IsFinishedByTheJob(string stopsAt)
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        Func<Task> stop = () => throw new InvalidOperationException("The process stopped.");
        object broken = stopsAt switch
        {
            "before the payment is saved" => InterruptedService<IPaymentService>.CreateAfter(
                Fixture.GetService<IPaymentService>(), stop, nameof(IPaymentService.ProcessPaymentAsync)),
            "before the order is announced" => InterruptedService<IInvoiceService>.Create(
                Fixture.GetService<IInvoiceService>(), stop, nameof(IInvoiceService.PublishDeferredInvoiceNotificationsAsync)),
            _ => InterruptedService<IProtocolSessionStore>.Create(
                Fixture.GetService<IProtocolSessionStore>(), stop, nameof(IProtocolSessionStore.TryCompleteAsync))
        };
        if (stopsAt == "before the payment is saved")
        {
            // The gateway took the money, and its webhook tells so later
            GatewayAnswer = _ => throw new HttpRequestException("The connection was closed.");
        }

        await ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(Fixture.ServiceProvider, broken)
            .CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);
        Charges.Count.ShouldBe(1);
        (await CompleteAsync(id, "plain")).StatusCode.ShouldBe(409);
        Charges.Count.ShouldBe(1);

        if (stopsAt == "before the payment is saved")
        {
            (await StatusAsync(id)).ShouldBe("complete_in_progress");
            await RecordTheMoneyAsync();
        }

        await RunJobAsync();
        await RunJobAsync();

        (await StatusAsync(id)).ShouldBe("completed");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
        Json(await Adapter.GetSessionAsync(id, Agent))["order"].ShouldNotBeNull();
    }

    /// <summary>Gateways send a webhook more than once, and to more than one server.</summary>
    [Fact]
    public async Task ManyWebhooksAndReadsAtOnce_AnnounceTheOrderOnce()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        GatewayAnswer = request => Task.FromResult(PaymentResult.Pending("tx-1", request.Amount ?? 0m));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain");
        await using var db = Fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
        {
            Fixture.MockHttpContext.StartOwnRequest();
            await using var server = Fixture.ServiceProvider.CreateAsyncScope();
            var services = server.ServiceProvider;
            if (n % 3 == 0)
            {
                await services.GetRequiredService<ICommerceProtocolAdapter>().GetSessionAsync(id, Agent);
                return;
            }

            await services.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id, ProviderAlias = Gateway, TransactionId = "tx-1", Amount = invoice.Total,
                CurrencyCode = invoice.CurrencyCode, WebhookEventId = "evt-1"
            });
            await services.GetRequiredService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoice.Id);
        })));
        await RunJobAsync();

        (await db.Payments.CountAsync(p => p.PaymentSuccess)).ShouldBe(1);
        (await StatusAsync(id)).ShouldBe("completed");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
    }

    [Fact]
    public async Task SessionWithoutAPayment_IsLeftAlone()
    {
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain");

        await RunJobAsync();

        (await StatusAsync(id)).ShouldBe("complete_in_progress");
        (await Adapter.CancelSessionAsync(id, Agent)).StatusCode.ShouldBe(409);
    }

    private async Task RunJobAsync()
    {
        await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<UcpLatePaidOrders>(scope.ServiceProvider).FinishAsync(CancellationToken.None);
    }

    private async Task<string> StatusAsync(string id)
    {
        await using var db = Fixture.CreateDbContext();
        var sessionId = Guid.Parse(id);
        return await db.ProtocolSessions.Where(s => s.Id == sessionId).Select(s => s.Status).SingleAsync();
    }
}
