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
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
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
/// Whoever starts to pay a session keeps it until the outcome is known. When the process stops before anything is charged,
/// the session can be paid again after a while; when a charge may have started, time alone never releases it.
/// </summary>
[Collection("Integration Tests")]
public class UcpPaymentClaimTests : UcpAgentTestBase
{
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

    public UcpPaymentClaimTests(ServiceTestFixture fixture) : base(fixture)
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

    /// <summary>The site stops during the agent's payment or cancellation, before the gateway is asked.</summary>
    [Theory]
    [InlineData("claim")]
    [InlineData("invoice")]
    [InlineData("canceled invoice")]
    public async Task ProcessThatStopsBeforeTheCharge_LetsTheBuyerPayLater(string stopsAfter)
    {
        var id = await StopBeforeTheChargeAsync(stopsAfter);
        (await BuyerStartsToPayAsync(id)).Success.ShouldBeFalse("the agent may be about to pay");

        await PassTimeAsync(id, TimeSpan.FromMinutes(16));
        var buyer = await BuyerStartsToPayAsync(id);

        Charges.ShouldBeEmpty();
        buyer.Success.ShouldBeTrue(string.Join("; ", buyer.Messages.Select(m => m.Message)));
        Codes(Json(await CompleteAsync(id.ToString(), "plain"))).ShouldContain("buyer_is_paying");
        Charges.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessThatStopsBeforeTheCharge_LetsTheAgentGoOnLater(bool isPaidNext)
    {
        var id = await StopBeforeTheChargeAsync("invoice");
        (await Adapter.GetSessionAsync(id.ToString(), Agent)).Success.ShouldBeTrue();
        (await CompleteAsync(id.ToString(), "plain")).StatusCode.ShouldBe(409, "the first request may be about to pay");
        (await Adapter.CancelSessionAsync(id.ToString(), Agent)).StatusCode.ShouldBe(409);

        await PassTimeAsync(id, TimeSpan.FromMinutes(16));

        if (isPaidNext)
        {
            Json(await CompleteAsync(id.ToString(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
            Charges.Count.ShouldBe(1);
        }
        else
        {
            Json(await Adapter.CancelSessionAsync(id.ToString(), Agent))["status"]!.GetValue<string>().ShouldBe("canceled");
            Charges.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AgentThatKeepsAsking_DoesNotKeepADeadClaimAlive()
    {
        var id = await StopBeforeTheChargeAsync("claim");
        var store = Fixture.GetService<IProtocolSessionStore>();
        await PassTimeAsync(id, TimeSpan.FromMinutes(14));
        var claimedAt = (await store.GetByIdAsync(id))!.UpdatedAtUtc;

        var read = (await store.GetByIdAsync(id))!;
        await store.UpsertAsync(read);

        (await store.GetByIdAsync(id))!.UpdatedAtUtc.ShouldBe(claimedAt);
    }

    [Fact]
    public async Task DeadClaim_IsTakenOverOnce()
    {
        var id = await StopBeforeTheChargeAsync("claim");
        await PassTimeAsync(id, TimeSpan.FromMinutes(16));
        GatewayAnswer = async request =>
        {
            await Task.Delay(40);
            return PaymentResult.Completed($"tx-{Guid.NewGuid():N}", request.Amount ?? 0m);
        };

        var agents = Enumerable.Range(0, 3).Select(_ => OnItsOwnAsync(async services =>
            (await services.GetRequiredService<ICommerceProtocolAdapter>().CompleteSessionAsync(
                id.ToString(),
                new UcpCompleteSessionRequestDto { Payment = Payment("plain"), IdempotencyKey = Guid.NewGuid().ToString() },
                Agent)).Data is { } data && Json(ProtocolResponse.Ok(data))["status"]!.GetValue<string>() == "completed"));
        var buyer = OnItsOwnAsync(async services => (await BuyerStartsToPayAsync(id, services)).Success);
        var paidByTheAgent = (await Task.WhenAll(agents)).Count(isPaid => isPaid);
        var isWithTheBuyer = await buyer;

        Charges.Count.ShouldBe(paidByTheAgent);
        (paidByTheAgent + (isWithTheBuyer ? 1 : 0)).ShouldBe(1);
    }

    /// <summary>The first request was only slow. When it goes on, somebody else has the session.</summary>
    [Fact]
    public async Task OwnerOfAClaimThatWasTakenOver_NoLongerHasIt()
    {
        var id = await StopBeforeTheChargeAsync("claim");
        var store = Fixture.GetService<IProtocolSessionStore>();
        await PassTimeAsync(id, TimeSpan.FromMinutes(16));
        var slow = (await store.GetByIdAsync(id))!;
        (await store.TryReleaseClaimAsync(slow)).ShouldBeTrue();
        (await store.TryReleaseClaimAsync(slow)).ShouldBeFalse();
        (await store.TryRenewCompletionClaimAsync(slow)).ShouldBeFalse("nobody has it");

        (await store.TryClaimForCompletionAsync(id)).ShouldBeTrue();
        var next = (await store.GetByIdAsync(id))!;
        (await store.TryRenewCompletionClaimAsync(slow)).ShouldBeFalse("another request has it");
        await store.UpsertAsync((await store.GetByIdAsync(id))!);

        (await store.TryRenewCompletionClaimAsync(next)).ShouldBeTrue("the agent only asked how it is going");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The process stopped before it stored the invoice on the session
    public async Task PaymentThatMayHaveBeenCharged_IsNeverReleasedByTime(bool isInvoiceKnown)
    {
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        await CompleteAsync(id.ToString(), "plain");
        GatewayAnswer = null;
        await using (var db = Fixture.CreateDbContext())
        {
            if (!isInvoiceKnown)
            {
                await db.ProtocolSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.InvoiceId, (Guid?)null));
            }

            var invoice = await db.Invoices.SingleAsync();
            invoice.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddDays(-60).ToString("O");
            db.Entry(invoice).Property(i => i.ExtendedData).IsModified = true;
            await db.SaveChangesAsync();
        }

        await PassTimeAsync(id, TimeSpan.FromDays(60));

        (await Fixture.GetService<IInvoiceService>().ShouldBeAssignableTo<ICheckoutInvoiceService>()!.GetPaymentHoldAsync(id))
            .ShouldBeNull("a shopper's own checkout forgets it after some weeks");
        (await CompleteAsync(id.ToString(), "plain")).StatusCode.ShouldBe(409);
        (await BuyerStartsToPayAsync(id)).Success.ShouldBeFalse();
        Charges.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // Their browser may still have the page of the gateway open
    public async Task BuyerWhoStartedToPayAndLeft_LeavesItToTheAgentOnlyWithoutAnInvoice(bool hasInvoice, bool isReleased)
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        if (hasInvoice)
        {
            (await BuyerStartsToPayAsync(id)).Success.ShouldBeTrue();
        }
        else
        {
            (await Fixture.GetService<IProtocolSessionStore>().TryClaimForBuyerAsync(id)).ShouldNotBeNull();
        }

        Codes(Json(await CompleteAsync(id.ToString(), "plain"))).ShouldContain("buyer_is_paying");
        await PassTimeAsync(id, TimeSpan.FromMinutes(16));
        var completed = Json(await CompleteAsync(id.ToString(), "plain"));

        (completed["status"]!.GetValue<string>() == "completed").ShouldBe(isReleased);
        Charges.Count.ShouldBe(isReleased ? 1 : 0);
    }

    /// <summary>A bank debit takes longer than the agent's session is kept.</summary>
    [Fact]
    public async Task PaymentOfTheBuyerPendingForDays_IsNotPaidAgainAndIsReported()
    {
        var product = await SeedProductAsync();
        var id = (await CreateAsync(product, agent: AgentWithWebhook))["id"]!.GetValue<string>();
        var invoice = (await BuyerStartsToPayAsync(Guid.Parse(id))).ResultObject!;
        await using (var db = Fixture.CreateDbContext())
        {
            var old = DateTimeOffset.UtcNow.AddDays(-8);
            await db.ProtocolSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc, old));
        }

        await Fixture.GetService<IProtocolSessionStore>().PruneExpiredAsync();
        await Adapter.GetSessionAsync(id, AgentWithWebhook);
        await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 1)] }, AgentWithWebhook);
        await CompleteAsync(id, "plain", AgentWithWebhook);
        await CompleteAsync(id, "plain", AgentWithWebhook);
        Charges.ShouldBeEmpty("the bank still works on the buyer's payment");

        await PaymentArrivesAsync(invoice);
        await using var after = Fixture.CreateDbContext();
        (await after.OutboundDeliveries.CountAsync(d => d.Topic == "order.created")).ShouldBe(1, "the agent hears of the order");
    }

    [Fact]
    public async Task SessionThatNobodyPays_IsStillRemovedWhenItIsOld()
    {
        var dead = await StopBeforeTheChargeAsync("claim");
        await using (var db = Fixture.CreateDbContext())
        {
            var old = DateTimeOffset.UtcNow.AddDays(-8);
            await db.ProtocolSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc, old));
        }

        (await Fixture.GetService<IProtocolSessionStore>().PruneExpiredAsync()).ShouldBe(1);
        (await Fixture.GetService<IProtocolSessionStore>().GetByIdAsync(dead)).ShouldBeNull();
    }

    /// <summary>A server stands still while it cancels. Meanwhile another one finds the claim abandoned, and the agent pays.</summary>
    [Fact]
    public async Task CancelThatStoodStill_DoesNotCancelWhatWasPaidMeanwhile()
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        var slowServer = CreateInterruptedAdapter(
            async () =>
            {
                await PassTimeAsync(id, TimeSpan.FromMinutes(16));
                Json(await CompleteAsync(id.ToString(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
            },
            nameof(IProtocolSessionStore.UpsertAsync), "TryCancelAsync");

        var canceled = await slowServer.CancelSessionAsync(id.ToString(), Agent);

        canceled.StatusCode.ShouldBe(409);
        Charges.Count.ShouldBe(1);
        Json(await Adapter.GetSessionAsync(id.ToString(), Agent))["status"]!.GetValue<string>().ShouldBe("completed");
    }

    /// <summary>A member presses Pay between two steps of a request of the agent.</summary>
    [Theory]
    [InlineData(false)] // Right before the agent's request
    [InlineData(true)] // After that request has read the session
    public async Task MemberWhoPressesPay_IsNotTakenOffByTheAgent(bool isDuringTheRequest)
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync(taxRate: 20m)))["id"]!.GetValue<string>());
        var builder = Fixture.CreateDataBuilder();
        var member = builder.CreateCustomer("member@example.com");
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        var adapter = Adapter;
        if (isDuringTheRequest)
        {
            adapter = ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(
                Fixture.ServiceProvider,
                InterruptedService<IProtocolSessionStore>.CreateAfter(
                    Fixture.GetService<IProtocolSessionStore>(), PressPayAsync, nameof(IProtocolSessionStore.GetByIdAsync)));
        }
        else
        {
            await PressPayAsync();
        }

        var read = Json(await adapter.GetSessionAsync(id.ToString(), Agent));

        read["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(read).ShouldContain("buyer_is_paying");
        await using var db = Fixture.CreateDbContext();
        (await db.ProtocolSessions.SingleAsync(s => s.Id == id)).Status.ShouldBe(ProtocolSessionStatuses.BuyerIsPaying);
        (await db.Baskets.SingleAsync(b => b.Id == id)).CustomerId.ShouldBe(member.Id);

        async Task PressPayAsync()
        {
            (await Fixture.GetService<IProtocolSessionStore>().TryClaimForBuyerAsync(id)).ShouldNotBeNull();
            await using var write = Fixture.CreateDbContext();
            (await write.Baskets.Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.CustomerId, member.Id))).ShouldBe(1);
        }
    }

    /// <summary>Another request saves the basket at the moment that it is removed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BasketThatCannotBeRemoved_DoesNotHideHowTheSessionEnded(bool isCanceling)
    {
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        var adapter = ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(
            Fixture.ServiceProvider,
            InterruptedService<ICheckoutService>.Create(
                Fixture.GetService<ICheckoutService>(),
                () => throw new DbUpdateConcurrencyException("The basket was changed."),
                nameof(ICheckoutService.DeleteBasket)));

        var answer = isCanceling
            ? await adapter.CancelSessionAsync(id, Agent)
            : await adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);

        var expected = isCanceling ? "canceled" : "completed";
        Json(answer)["status"]!.GetValue<string>().ShouldBe(expected);
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe(expected);
        Charges.Count.ShouldBe(isCanceling ? 0 : 1);
    }

    /// <summary>Whoever took over an abandoned claim keeps it, also when its first owner fails after all.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldOwnerThatFails_LeavesTheClaimOfTheNextOne(bool isCanceling)
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        var store = Fixture.GetService<IProtocolSessionStore>();
        var slowServer = CreateInterruptedAdapter(
            async () =>
            {
                await PassTimeAsync(id, TimeSpan.FromMinutes(16));
                (await store.TryReleaseClaimAsync((await store.GetByIdAsync(id))!)).ShouldBeTrue();
                (await store.TryClaimForCompletionAsync(id)).ShouldBeTrue();
                throw new TimeoutException("The database did not answer.");
            },
            nameof(IProtocolSessionStore.TryRenewCompletionClaimAsync), "TryCancelAsync");

        var answer = isCanceling
            ? await slowServer.CancelSessionAsync(id.ToString(), Agent)
            : await slowServer.CompleteSessionAsync(id.ToString(), new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);

        answer.StatusCode.ShouldBe(500);
        Charges.ShouldBeEmpty();
        (await store.GetByIdAsync(id))!.Status.ShouldBe(ProtocolSessionStatuses.CompleteInProgress);
    }

    /// <summary>
    /// A payment without a clear answer keeps the session, with the buyer's details, only while it can still arrive.
    /// </summary>
    [Theory]
    [InlineData("unknown", 10, true)]
    [InlineData("unknown", 60, false)]
    [InlineData("pending", 10, true)]
    [InlineData("pending", 60, false)]
    public async Task UnclearPaymentOfACancelledInvoice_KeepsTheSessionForAWhile(string answer, int days, bool isKept)
    {
        GatewayAnswer = request => Task.FromResult(answer == "unknown"
            ? PaymentResult.TransientFailure("No answer")
            : PaymentResult.Pending("tx-1", request.Amount ?? 0m));
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        await CompleteAsync(id.ToString(), "plain");
        await using (var db = Fixture.CreateDbContext())
        {
            var paidAt = DateTimeOffset.UtcNow.AddDays(-days);
            await db.ProtocolSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc, paidAt).SetProperty(x => x.UpdatedAtUtc, paidAt));
            var invoice = await db.Invoices.SingleAsync();
            invoice.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = paidAt.UtcDateTime.ToString("O");
            db.Entry(invoice).Property(i => i.ExtendedData).IsModified = true;
            invoice.IsCancelled = true;
            await db.SaveChangesAsync();
        }

        var store = Fixture.GetService<IProtocolSessionStore>();
        (await store.PruneExpiredAsync()).ShouldBe(isKept ? 0 : 1);
        (await store.GetByIdAsync(id) != null).ShouldBe(isKept);
    }

    [Fact]
    public async Task TwoAgentCallsAndACancelAtOnce_ChargeAtMostOnce()
    {
        GatewayAnswer = async request =>
        {
            await Task.Delay(40);
            return PaymentResult.Completed($"tx-{Guid.NewGuid():N}", request.Amount ?? 0m);
        };
        var product = await SeedProductAsync();
        List<string> wrong = [];
        for (var run = 0; run < 12; run++)
        {
            Charges.Clear();
            var id = (await CreateAsync(product))["id"]!.GetValue<string>();
            async Task<ProtocolResponse> OnItsOwn(Func<ICommerceProtocolAdapter, Task<ProtocolResponse>> call, int delay)
            {
                await Task.Yield();
                await Task.Delay(delay);
                Fixture.MockHttpContext.StartOwnRequest();
                await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
                return await call(scope.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>());
            }

            UcpCompleteSessionRequestDto Pay() => new() { Payment = Payment("plain"), IdempotencyKey = Guid.NewGuid().ToString() };
            var a = OnItsOwn(x => x.CompleteSessionAsync(id, Pay(), Agent), 0);
            var b = OnItsOwn(x => x.CompleteSessionAsync(id, Pay(), Agent), run % 4 * 5);
            var c = OnItsOwn(x => x.CancelSessionAsync(id, Agent), run * 6);
            var answers = new[] { await a, await b, await c };
            var isCanceled = answers[2].Success;
            await using var db = Fixture.CreateDbContext();
            var basketId = Guid.Parse(id);
            var status = await db.ProtocolSessions.Where(s => s.Id == basketId).Select(s => s.Status).SingleAsync();
            if (Charges.Count + (isCanceled ? 1 : 0) != 1 || status != (isCanceled ? "canceled" : "completed"))
            {
                wrong.Add($"run {run}: charges={Charges.Count} canceled={isCanceled} status={status} answers={string.Join(",", answers.Select(x => x.StatusCode))}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>The buyer closes the page of the gateway, and comes back for it twice.</summary>
    [Fact]
    public async Task BuyerWhoGaveUp_CanStartAgain()
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        for (var time = 0; time < 3; time++)
        {
            var started = await BuyerStartsToPayAsync(id);
            started.Success.ShouldBeTrue(string.Join("; ", started.Messages.Select(m => m.Message)));
        }

        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.CountAsync(i => !i.IsCancelled)).ShouldBe(1);
    }

    /// <summary>The adapter on a server that stands still right before one of these calls of the session store.</summary>
    private ICommerceProtocolAdapter CreateInterruptedAdapter(Func<Task> interruption, params string[] methods) =>
        ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(
            Fixture.ServiceProvider,
            InterruptedService<IProtocolSessionStore>.Create(Fixture.GetService<IProtocolSessionStore>(), interruption, methods));

    private async Task<Guid> StopBeforeTheChargeAsync(string stopsAfter)
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        (await Fixture.GetService<IProtocolSessionStore>().TryClaimForCompletionAsync(id)).ShouldBeTrue();
        if (stopsAfter == "claim")
        {
            return id;
        }

        using var protocol = ProtocolExecutionContext.BeginScope();
        var basket = await Fixture.GetService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = id });
        var chosen = await Fixture.GetService<ICheckoutSessionService>().GetSessionAsync(id);
        var created = await Fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket!, chosen, new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp, SessionId = id.ToString(), DisplayName = "Agent"
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        if (stopsAfter == "canceled invoice")
        {
            await Fixture.GetService<IInvoiceService>().ShouldBeAssignableTo<ICheckoutInvoiceService>()!
                .CancelUnpaidInvoiceAsync(created.ResultObject!.Id, "Stopped");
        }

        return id;
    }

    private async Task PassTimeAsync(Guid id, TimeSpan time)
    {
        var store = Fixture.GetService<IProtocolSessionStore>();
        var earlier = (await store.GetByIdAsync(id))!.UpdatedAtUtc - time;
        await using var db = Fixture.CreateDbContext();
        await db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAtUtc, earlier));
    }

    private async Task<T> OnItsOwnAsync<T>(Func<IServiceProvider, Task<T>> call)
    {
        await Task.Yield();
        Fixture.MockHttpContext.StartOwnRequest();
        await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
        return await call(scope.ServiceProvider);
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
}
