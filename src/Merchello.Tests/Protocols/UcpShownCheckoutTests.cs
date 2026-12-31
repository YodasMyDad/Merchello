using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent pays what it was shown, for the products and the delivery that it was shown. Anything else is refused before
/// the charge and shown first.
/// </summary>
[Collection("Integration Tests")]
public class UcpShownCheckoutTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Fact]
    public async Task OnlyDeliveryOption_IsInTheFirstTotal()
    {
        var session = await CreateWithoutDeliveryAsync(await SeedProductAsync());

        session["status"]!.GetValue<string>().ShouldBe("ready_for_complete");
        Amount(session, "fulfillment").ShouldBe(500);
        Amount(session, "total").ShouldBe(3000);

        Json(await CompleteAsync(session["id"]!.GetValue<string>(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        await ShouldBeInvoicedAndChargedAsync(30m);
    }

    [Theory]
    [InlineData(9, 34)]
    [InlineData(0, 25)]
    public async Task DeliveryPriceThatChanged_IsShownBeforeItIsCharged(int newPrice, int expectedTotal)
    {
        var id = (await CreateWithoutDeliveryAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await using (var db = Fixture.CreateDbContext())
        {
            await db.ShippingOptions.ExecuteUpdateAsync(s => s.SetProperty(o => o.FixedCost, (decimal)newPrice));
        }

        var first = Json(await CompleteAsync(id, "plain"));
        Charges.ShouldBeEmpty();
        Codes(first).ShouldBe(["total_changed"]);
        Amount(first, "total").ShouldBe(expectedTotal * 100);

        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        await ShouldBeInvoicedAndChargedAsync(expectedTotal);
    }

    /// <summary>The total stays the same, but it is another delivery than the agent agreed to.</summary>
    [Fact]
    public async Task DeliveryOptionThatWasReplaced_IsNotPaidUnseen()
    {
        var id = (await CreateWithoutDeliveryAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await using (var db = Fixture.CreateDbContext())
        {
            await db.ShippingOptions.ExecuteUpdateAsync(s => s.SetProperty(o => o.IsEnabled, false));
            var builder = Fixture.CreateDataBuilder();
            builder.CreateShippingOption("Slow boat", await Fixture.DbContext.Warehouses.SingleAsync(), fixedCost: 5m);
            await builder.SaveChangesAsync();
            Fixture.DbContext.ChangeTracker.Clear();
        }

        var first = await CompleteAsync(id, "plain");

        Charges.ShouldBeEmpty();
        if (first.Success)
        {
            Json(first)["status"]!.GetValue<string>().ShouldNotBe("completed");
            Codes(Json(first)).ShouldNotBeEmpty();
        }

        await using var after = Fixture.CreateDbContext();
        (await after.Invoices.CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData(10_001, false)]
    [InlineData(9_000, true)] // Twice the same product in one request
    public async Task MoreThanTheMaximumQuantity_IsRefusedInAnUpdate(int quantity, bool isSentTwice)
    {
        var (first, second) = await SeedTwoProductsAsync(isSecondAvailable: true);
        await using (var db = Fixture.CreateDbContext())
        {
            await db.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, 100_000));
        }

        var id = (await CreateAsync(first))["id"]!.GetValue<string>();

        var session = Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto
        {
            LineItems = isSentTwice ? [Line(second, quantity), Line(second, quantity)] : [Line(first, quantity)]
        }, Agent));

        Codes(session).ShouldContain("quantity_limit_exceeded");
        session["line_items"]!.AsArray().Sum(l => l!["quantity"]!.GetValue<int>()).ShouldBeLessThanOrEqualTo(Constants.Basket.MaxLineItemQuantity);
    }

    /// <summary>A gift card, or a gateway that takes less than was asked.</summary>
    [Fact]
    public async Task PartOfTheTotal_IsNotAPaidOrder()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Completed("tx-part", 10m));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var answer = Json(await CompleteAsync(id, "plain"));

        answer["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
        Codes(answer).ShouldBe(["payment_incomplete"]);
        answer["order"].ShouldBeNull();
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(0);
        (await CompleteAsync(id, "plain")).StatusCode.ShouldBe(409);
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
        Charges.Count.ShouldBe(1);
    }

    /// <summary>Another request of the agent, on another server, right before this one takes the session.</summary>
    [Fact]
    public async Task ChangeRightBeforeTheClaim_IsNotChargedUnseen()
    {
        var product = await SeedProductAsync();
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        var adapter = CreateInterruptedAdapter(
            async () => Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 3)] }, Agent)),
            nameof(IProtocolSessionStore.TryClaimForCompletionAsync));

        var answer = Json(await adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent));

        Charges.ShouldBeEmpty();
        Codes(answer).ShouldBe(["total_changed"]);
        Amount(answer, "total").ShouldBe(8000);
        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        await ShouldBeInvoicedAndChargedAsync(80m);
    }

    /// <summary>The first payment left an unpaid invoice for one product.</summary>
    [Fact]
    public async Task ChangeAfterADeclinedPayment_IsPaidAtItsNewTotal()
    {
        var product = await SeedProductAsync();
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));
        (await CompleteAsync(id, "plain")).Success.ShouldBeFalse();
        GatewayAnswer = null;
        Charges.Clear();

        var session = Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 3)] }, Agent));
        Amount(session, "total").ShouldBe(8000);

        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        Charges.ShouldHaveSingleItem().Amount.ShouldBe(80m);
    }

    [Fact]
    public async Task ChangeDuringTheCharge_IsRefused()
    {
        var product = await SeedProductAsync();
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        JsonNode? update = null;
        GatewayAnswer = async request =>
        {
            Fixture.MockHttpContext.StartOwnRequest();
            await using var otherServer = Fixture.ServiceProvider.CreateAsyncScope();
            update = Json(await otherServer.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>()
                .UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 3)] }, Agent));
            return PaymentResult.Completed("tx-1", request.Amount ?? 0m);
        };

        var answer = Json(await CompleteAsync(id, "plain"));

        answer["status"]!.GetValue<string>().ShouldBe("completed");
        update.ShouldNotBeNull()["line_items"]![0]!["quantity"]!.GetValue<int>().ShouldBe(1);
        update["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
        await ShouldBeInvoicedAndChargedAsync(30m);
    }

    /// <summary>
    /// Three agents pay and two change the quantity, all at once. Some payments get no answer. Whatever wins, one payment at
    /// most, for the products and the total that the session has afterwards, and never a second one after an unclear one.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AgentsThatPayAndChangeAtOnce_PayOnceForWhatTheSessionShows(int seed, bool isOnSeveralServers)
    {
        // The lock in the memory of one server does not stop another one.
        var locks = (SemaphoreSlim[])typeof(UCPProtocolAdapter)
            .GetField("CompletionSessionLocks", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var original = locks.ToArray();
        if (isOnSeveralServers)
        {
            for (var i = 0; i < locks.Length; i++)
            {
                locks[i] = new SemaphoreSlim(100);
            }
        }

        try
        {
            await PayAndChangeAtOnceAsync(new Random(seed));
        }
        finally
        {
            original.CopyTo(locks, 0);
        }
    }

    private async Task PayAndChangeAtOnceAsync(Random random)
    {
        var product = await SeedProductAsync();
        List<string> wrong = [];
        for (var run = 0; run < 10; run++)
        {
            Charges.Clear();
            var isUnclear = run % 3 == 0;
            GatewayAnswer = async request =>
            {
                await Task.Delay(30);
                return isUnclear ? PaymentResult.TransientFailure("No answer") : PaymentResult.Completed($"tx-{Guid.NewGuid():N}", request.Amount ?? 0m);
            };
            var id = (await CreateAsync(product))["id"]!.GetValue<string>();
            async Task OnItsOwnAsync(Func<ICommerceProtocolAdapter, Task> call, int delay)
            {
                await Task.Delay(delay);
                Fixture.MockHttpContext.StartOwnRequest();
                await using var server = Fixture.ServiceProvider.CreateAsyncScope();
                await call(server.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>());
            }

            var calls = Enumerable.Range(0, 5).Select(n => (Number: n, Delay: random.Next(120))).ToList();
            await Task.WhenAll(calls.Select(c => Task.Run(() => OnItsOwnAsync(
                adapter => c.Number < 3
                    ? adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent)
                    : adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, c.Number)] }, Agent),
                c.Delay))));

            for (var again = 0; again < 3 && Charges.IsEmpty; again++)
            {
                await CompleteAsync(id, "plain");
            }

            await CompleteAsync(id, "plain");
            var end = Json(await Adapter.GetSessionAsync(id, Agent));
            var quantity = end["line_items"]!.AsArray().Sum(l => l!["quantity"]!.GetValue<int>());
            var charged = string.Join(",", Charges.Select(c => c.Amount));
            if (Charges.Count != 1 ||
                Charges.Single().Amount != 5m + 25m * quantity ||
                Amount(end, "total") != (long)(Charges.Single().Amount!.Value * 100) ||
                end["status"]!.GetValue<string>() != (isUnclear ? "complete_in_progress" : "completed"))
            {
                wrong.Add($"run {run}: charged={charged} quantity={quantity} total={Amount(end, "total")} status={end["status"]}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>The buyer signed an amount and a currency (AP2). Those are charged, or nothing is.</summary>
    [Theory]
    [InlineData("unchanged")]
    [InlineData("changed before")]
    [InlineData("changed meanwhile")]
    public async Task SignedTotal_IsWhatIsCharged(string change)
    {
        using var buyerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var settings = Fixture.GetService<IOptions<ProtocolSettings>>().Value.Ucp.Extensions;
        settings.Ap2Mandates = true;
        try
        {
            var agent = new AgentIdentity
            {
                AgentId = Agent.AgentId, ProfileUri = Agent.ProfileUri, Protocol = Agent.Protocol, ProtocolVersion = Agent.ProtocolVersion,
                Capabilities = [.. Agent.Capabilities, UcpExtensionNames.Ap2Mandates]
            };
            var product = await SeedProductAsync();
            var session = await CreateAsync(product, agent: agent);
            var id = session["id"]!.GetValue<string>();
            Task ChangeAsync() => Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 3)] }, agent);
            if (change == "changed before")
            {
                await ChangeAsync();
            }

            var store = Fixture.GetService<IProtocolSessionStore>();
            var adapter = ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(
                Fixture.ServiceProvider,
                ProfileWith(buyerKey),
                change == "changed meanwhile"
                    ? InterruptedService<IProtocolSessionStore>.Create(store, ChangeAsync, nameof(IProtocolSessionStore.TryClaimForCompletionAsync))
                    : store);

            var answer = await adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto
            {
                Payment = Payment("plain"),
                Ap2 = new UcpAp2RequestDto { CheckoutMandate = Sign(session.AsObject(), buyerKey) }
            }, agent);

            if (change == "unchanged")
            {
                Json(answer)["status"]!.GetValue<string>().ShouldBe("completed");
                await ShouldBeInvoicedAndChargedAsync(30m);
            }
            else
            {
                Charges.ShouldBeEmpty();
                (answer.Success && Json(answer)["status"]!.GetValue<string>() == "completed").ShouldBeFalse();
            }
        }
        finally
        {
            settings.Ap2Mandates = false;
        }
    }

    private ICommerceProtocolAdapter CreateInterruptedAdapter(Func<Task> interruption, params string[] methods) =>
        ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(
            Fixture.ServiceProvider,
            InterruptedService<IProtocolSessionStore>.Create(Fixture.GetService<IProtocolSessionStore>(), interruption, methods));

    private static IUcpAgentProfileService ProfileWith(ECDsa key)
    {
        var point = key.ExportParameters(includePrivateParameters: false).Q;
        var profiles = new Mock<IUcpAgentProfileService>();
        profiles.Setup(p => p.GetProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UcpAgentProfile
        {
            Keys =
            [
                new UcpSigningKey
                {
                    Kid = "buyer", Kty = "EC", Crv = "P-256", Use = "sig", Alg = "ES256",
                    X = JwkThumbprintHelper.Base64UrlEncode(point.X!), Y = JwkThumbprintHelper.Base64UrlEncode(point.Y!)
                }
            ]
        });
        return profiles.Object;
    }

    /// <summary>A mandate over the checkout as the shop signed it.</summary>
    private static string Sign(JsonObject checkout, ECDsa key)
    {
        var payload = new JsonObject
        {
            ["iss"] = "https://agent.example.com",
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
            ["checkout"] = checkout.DeepClone()
        };
        var header = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"ES256","kid":"buyer","typ":"vc+sd-jwt"}"""));
        var body = JwkThumbprintHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{body}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{body}.{JwkThumbprintHelper.Base64UrlEncode(signature)}";
    }
}
