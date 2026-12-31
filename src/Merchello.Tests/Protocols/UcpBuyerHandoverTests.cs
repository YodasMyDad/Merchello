using System.Net;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The agent and the buyer behind its link share one checkout. Only one of them pays it, and the agent hears of an order
/// that the buyer placed.
/// </summary>
[Collection("Integration Tests")]
public class UcpBuyerHandoverTests : UcpAgentTestBase
{
    private const string OrderEvents = "/ucp/orders";

    // A public address, so that no name lookup is needed.
    private static readonly AgentIdentity AgentWithWebhook = new()
    {
        AgentId = "https://93.184.216.34/profile",
        ProfileUri = "https://93.184.216.34/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = Agent.Capabilities
    };

    private readonly MockHttpMessageHandler _agentServer;

    public UcpBuyerHandoverTests(ServiceTestFixture fixture) : base(fixture)
    {
        fixture.CacheServiceMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<UcpAgentProfile?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<UcpAgentProfile?>> read, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => read(ct));
        _agentServer = fixture.GetService<MockHttpMessageHandler>();
        _agentServer.Reset();
        _agentServer.CustomResponder = (request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get
                ? """
                  {"name":"Shopper","ucp":{"version":"2026-08-25","capabilities":{"dev.ucp.shopping.order":[
                  {"version":"2026-08-25","config":{"webhook_url":"https://93.184.216.34/ucp/orders"}}]}}}
                  """
                : "{}")
        });
    }

    public override void Dispose()
    {
        _agentServer.Reset();
        base.Dispose();
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("invoice")]
    public async Task WhileTheBuyerPaysOnThePage_TheAgentCannotPayOrChangeTheCheckout(string method)
    {
        var product = await SeedProductAsync();
        var session = await CreateAsync(product);
        var id = session["id"]!.GetValue<string>();
        (await BuyerStartsToPayAsync(Guid.Parse(id))).Success.ShouldBeTrue();

        List<JsonNode> answers =
        [
            Json(await CompleteAsync(id, method)),
            Json(await CompleteAsync(id, method)),
            Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 3)] }, Agent)),
            Json(await Adapter.GetSessionAsync(id, Agent))
        ];
        var canceled = await Adapter.CancelSessionAsync(id, Agent);

        Charges.ShouldBeEmpty("the buyer is at the gateway for the same basket");
        foreach (var answer in answers)
        {
            answer["status"]!.GetValue<string>().ShouldBe("requires_escalation");
            Codes(answer).ShouldContain("buyer_is_paying");
            answer["line_items"]![0]!["quantity"]!.GetValue<int>().ShouldBe(1);
            ShouldBeAWorkingLink(answer["continue_url"]?.GetValue<string>());
        }

        canceled.StatusCode.ShouldBe(409);
        (await ReadBasketAsync(Guid.Parse(id))).ShouldNotBeNull();
        (await CountInvoicesAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData("terms", "terms_required")]
    [InlineData("account", "account_required")]
    public async Task StepForTheBuyer_StaysRequired_AfterTheBuyerStartedToPay(string rule, string expectedCode)
    {
        if (rule == "terms")
        {
            CheckoutSettings.OrderTerms = new OrderTermsSettings { ShowCheckbox = true, CheckboxRequired = true };
        }
        else
        {
            CheckoutSettings.GuestCheckoutPolicy = GuestCheckoutPolicy.RequireAccount;
        }

        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await BuyerStartsToPayAsync(Guid.Parse(id));

        var completed = Json(await CompleteAsync(id, "plain"));

        completed["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(completed).ShouldContain(expectedCode);
        Charges.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The connection to the gateway broke off
    public async Task PaymentWithoutAnAnswer_KeepsTheSession(bool isBrokenOff)
    {
        GatewayAnswer = _ => isBrokenOff
            ? throw new HttpRequestException("The connection was closed.")
            : Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var first = await CompleteAsync(id, "plain");
        GatewayAnswer = null;
        var second = await CompleteAsync(id, "plain");

        if (first.Success)
        {
            Json(first)["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
        }

        second.StatusCode.ShouldBe(409);
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
        (await Adapter.CancelSessionAsync(id, Agent)).StatusCode.ShouldBe(409);
        (await BuyerStartsToPayAsync(Guid.Parse(id))).Success.ShouldBeFalse("the first payment may have arrived");
        Charges.Count.ShouldBe(1);
        (await CountInvoicesAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaymentThatTurnsOutToHaveFailed_CanBePaidAgain(bool isPaidByTheAgent)
    {
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain");
        GatewayAnswer = null;
        var invoice = await ReadInvoiceAsync();
        await Fixture.GetService<IPaymentService>().RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = Gateway,
            InvoiceId = invoice.Id,
            IdempotencyKey = Charges.Single().IdempotencyKey,
            Reason = "Declined"
        });

        if (isPaidByTheAgent)
        {
            Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
            Charges.Count.ShouldBe(2);
        }
        else
        {
            (await BuyerStartsToPayAsync(Guid.Parse(id))).Success.ShouldBeTrue();
            Codes(Json(await CompleteAsync(id, "plain"))).ShouldContain("buyer_is_paying");
            Charges.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task PaymentThatArrivesLater_CompletesTheSession()
    {
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync(), agent: AgentWithWebhook))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain", AgentWithWebhook);

        await PaymentArrivesAsync(await ReadInvoiceAsync());

        await ShouldBeCompletedAndReportedOnceAsync(id);
    }

    [Fact]
    public async Task OrderThatTheBuyerPlacedOnThePage_IsKnownToTheAgent()
    {
        var id = (await CreateAsync(await SeedProductAsync(), agent: AgentWithWebhook))["id"]!.GetValue<string>();
        var invoice = (await BuyerStartsToPayAsync(Guid.Parse(id))).ResultObject!;
        SentEvents().ShouldBeEmpty("nothing is paid yet");

        await PaymentArrivesAsync(invoice);

        await ShouldBeCompletedAndReportedOnceAsync(id);
        Charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task OrderThatTheAgentPaid_IsReportedOnce()
    {
        var id = (await CreateAsync(await SeedProductAsync(), agent: AgentWithWebhook))["id"]!.GetValue<string>();

        Json(await CompleteAsync(id, "plain", AgentWithWebhook))["status"]!.GetValue<string>().ShouldBe("completed");

        await ShouldBeCompletedAndReportedOnceAsync(id);
    }

    [Fact]
    public async Task BuyerWhoCannotStartToPay_LeavesTheSessionToTheAgent()
    {
        var product = await SeedProductAsync();
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        await SetStockAsync(product.Id, 0);
        (await BuyerStartsToPayAsync(Guid.Parse(id))).Success.ShouldBeFalse();
        await SetStockAsync(product.Id, 10);

        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        Charges.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AgentAndBuyerAtTheSameMoment_OnlyOneOfThemPays()
    {
        GatewayAnswer = async request =>
        {
            await Task.Delay(50);
            return PaymentResult.Completed($"tx-{Guid.NewGuid():N}", request.Amount ?? 0m);
        };
        var product = await SeedProductAsync();
        List<string> wrong = [];
        var paidByAgent = 0;
        for (var run = 0; run < 12; run++)
        {
            Charges.Clear();
            var id = (await CreateAsync(product))["id"]!.GetValue<string>();
            var basketId = Guid.Parse(id);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var agent = Task.Run(async () =>
            {
                await start.Task;
                Fixture.MockHttpContext.StartOwnRequest();
                await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>()
                    .CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);
            });
            var buyer = Task.Run(async () =>
            {
                await start.Task;
                await Task.Delay(run * 8);
                Fixture.MockHttpContext.StartOwnRequest();
                await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
                return await BuyerStartsToPayAsync(basketId, scope.ServiceProvider);
            });
            start.SetResult();
            var hasBuyerStarted = (await buyer).Success;
            await agent;

            paidByAgent += Charges.Count;
            await using var db = Fixture.CreateDbContext();
            var invoices = await db.Invoices.CountAsync(i => i.BasketId == basketId && !i.IsCancelled);
            if (Charges.Count + (hasBuyerStarted ? 1 : 0) != 1 || invoices != 1)
            {
                wrong.Add($"run {run}: charges={Charges.Count} buyer={hasBuyerStarted} invoices={invoices}");
            }
        }

        wrong.ShouldBeEmpty($"{paidByAgent} runs were paid by the agent");
    }

    /// <summary>What the checkout page does first when the buyer behind the link pays, with any gateway.</summary>
    private async Task<CrudResult<Invoice>> BuyerStartsToPayAsync(Guid sessionId, IServiceProvider? services = null)
    {
        services ??= Fixture.ServiceProvider;
        var sessions = services.GetRequiredService<ICheckoutSessionService>();
        var basket = await services.GetRequiredService<ICheckoutService>()
            .GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = sessionId });
        if (basket == null)
        {
            var gone = new CrudResult<Invoice>();
            gone.AddErrorMessage("The basket is gone.");
            return gone;
        }

        CheckoutSession chosen;
        using (ProtocolExecutionContext.BeginScope())
        {
            chosen = await sessions.GetSessionAsync(sessionId);
        }

        return await services.GetRequiredService<IInvoiceService>()
            .CreateOrderFromBasketAsync(basket, chosen, source: null, CancellationToken.None, suppressNotifications: true);
    }

    /// <summary>What the webhook of a gateway does with a payment that succeeded.</summary>
    private async Task PaymentArrivesAsync(Invoice invoice)
    {
        var recorded = await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = Gateway,
            TransactionId = $"tx-{Guid.NewGuid():N}",
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        recorded.Success.ShouldBeTrue(string.Join("; ", recorded.Messages.Select(m => m.Message)));
        await Fixture.GetService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoice.Id);
    }

    private async Task ShouldBeCompletedAndReportedOnceAsync(string id)
    {
        var invoice = await ReadInvoiceAsync();
        for (var read = 0; read < 2; read++)
        {
            var session = Json(await Adapter.GetSessionAsync(id, AgentWithWebhook));
            session["status"]!.GetValue<string>().ShouldBe("completed");
            session["order"]!["id"]!.GetValue<string>().ShouldBe(invoice.Id.ToString());
            Amount(session, "total").ShouldBe((long)(invoice.Total * 100));
        }

        (await CompleteAsync(id, "plain", AgentWithWebhook)).StatusCode.ShouldBe(409, "it is paid already");
        await using var db = Fixture.CreateDbContext();
        var reported = await db.OutboundDeliveries.AsNoTracking().Where(d => d.Topic == "order.created").ToListAsync();
        invoice.Source!.Metadata.ShouldNotBeNull().ShouldContainKey(Constants.UcpMetadataKeys.WebhookUrl);
        var created = reported.ShouldHaveSingleItem();
        created.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        created.RequestBody!.ShouldContain(invoice.Id.ToString());
        SentEvents().ShouldNotBeEmpty();
    }

    private List<JsonNode> SentEvents() =>
        [.. _agentServer.ReceivedRequests
            .Where(r => r.Method == HttpMethod.Post)
            .Zip(_agentServer.CapturedRequestBodies, (request, body) => (request, body))
            .Where(sent => sent.request.RequestUri!.AbsolutePath == OrderEvents)
            .Select(sent => JsonNode.Parse(sent.body)!)];

    private async Task<Invoice> ReadInvoiceAsync()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync();
    }

    private async Task<int> CountInvoicesAsync()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Invoices.CountAsync();
    }

    private Task<Basket?> ReadBasketAsync(Guid id) =>
        Fixture.GetService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = id });

    private async Task SetStockAsync(Guid productId, int stock)
    {
        await using var db = Fixture.CreateDbContext();
        await db.ProductWarehouses.Where(w => w.ProductId == productId).ExecuteUpdateAsync(w => w.SetProperty(x => x.Stock, stock));
    }
}
