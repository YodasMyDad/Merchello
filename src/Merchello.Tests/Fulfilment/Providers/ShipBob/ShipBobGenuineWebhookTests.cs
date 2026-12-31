using System.Net;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment.Providers.ShipBob;

/// <summary>
/// Events signed the way https://developer.shipbob.com/2026-01/webhooks describes are accepted and applied.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobGenuineWebhookTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShipBobGenuineWebhookTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    /// <summary>
    /// The published example of the Standard Webhooks format. ShipBob's page shows the same signature.
    /// </summary>
    [Fact]
    public void Signature_OfThePublishedExample_Matches()
    {
        var key = ShipBobWebhookSignature.GetKeys("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw")[0];

        var signature = ShipBobWebhookSignature.Compute(
            "msg_p5jXN8AQM9LWM0D4loKWxJek", "1614265330", """{"test": 2432232314}""", key);

        Convert.ToBase64String(signature).ShouldBe("g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=");
    }

    [Fact]
    public async Task EventSignedWithTheDecodedSecret_IsAcceptedAndShipsTheOrder()
    {
        var scenario = await CreateShippedAsync();

        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Shipped);
        order.Shipments.ShouldHaveSingleItem().TrackingNumber.ShouldBe("T1");
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
    }

    /// <summary>
    /// Earlier versions used the saved text as the key. A store can have made genuine events work by saving the secret
    /// decoded, or can sign its own events with the saved text.
    /// </summary>
    [Theory]
    [InlineData("a-plain-text-secret!", "a-plain-text-secret!")]
    [InlineData(ShipBobOrderScenario.Secret, ShipBobOrderScenario.Secret)]
    [InlineData("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", null)]
    public async Task StoreThatSavedTheSecretInAnotherForm_KeepsWorking(string savedSecret, string? signedWithText)
    {
        var scenario = await CreateShippedAsync();

        (await scenario.SendEventAsync(
            "order.shipped", 1, savedSecret, signedWithText == null ? null : Encoding.UTF8.GetBytes(signedWithText))).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Fact]
    public async Task EventSignedWithAnotherKey_IsRefusedAndChangesNothing()
    {
        var scenario = await CreateShippedAsync();

        (await scenario.SendEventAsync("order.shipped", 1, signingKey: Encoding.UTF8.GetBytes("someone else"))).ShouldBe(400);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
        scenario.Api.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ShipBobCannotBeRead_EventFailsAndItsRetryIsProcessed()
    {
        var scenario = await CreateShippedAsync();
        scenario.Api.Outage = HttpStatusCode.ServiceUnavailable;
        (await scenario.SendEventAsync("order.shipped", 1, messageId: "msg_retry")).ShouldBe(500);
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Processing);

        scenario.Api.Outage = null;
        (await scenario.SendEventAsync("order.shipped", 1, messageId: "msg_retry")).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Fact]
    public async Task OlderEventArrivesLate_TheCurrentStateIsKept()
    {
        var scenario = await CreateShippedAsync();
        await scenario.SendEventAsync("order.shipped", 1);

        (await scenario.SendEventAsync("order.shipment.on_hold", 1)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Theory]
    [InlineData("return.completed")]
    [InlineData("wro.completed")]
    [InlineData("billing.invoice.created")]
    public async Task EventThatIsNotAboutAnOrder_IsAcceptedWithoutReadingAnything(string topic)
    {
        var scenario = await CreateShippedAsync();

        (await scenario.SendEventAsync(topic, 1)).ShouldBe(200);

        scenario.Api.Calls.ShouldBeEmpty();
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
    }

    [Fact]
    public async Task OrderFromAnotherSalesChannel_IsAcceptedAndIgnored()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, "SHOPIFY-1001", "Fulfilled", ShipBobOrderScenario.Ordered,
            Parcel(1, "Completed", ShipBobOrderScenario.Ordered));

        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Shipments.ShouldBeEmpty();
    }

    /// <summary>
    /// ShipBob does not document its payloads, so an event may name the order, its reference or only the parcel.
    /// </summary>
    [Theory]
    [InlineData("order.shipped", """{"id":777,"status":"Fulfilled"}""")]
    [InlineData("order.shipped", """{"data":{"order_id":777}}""")]
    [InlineData("order.shipped", """{"reference_id":"{ref}"}""")]
    [InlineData("order.shipment.delivered", """{"id":1,"status":"Completed"}""")]
    [InlineData("order.shipment.delivered", """{"data":{"shipment":{"id":1}}}""")]
    [InlineData("order_shipped", """{"order_id":"777"}""")]
    public async Task EventNamesTheOrderInAnyWay_OrderIsFound(string topic, string payload)
    {
        var orderId = Guid.NewGuid();
        var api = new FakeShipBobApi();
        api.SetOrder(777, orderId, "Fulfilled", [("A", 1)], Parcel(1, "Completed", [("A", 1)]));
        using var provider = await api.CreateProviderAsync();

        var result = await provider.ProcessWebhookAsync(ShipBobRequests.Create(
            payload.Replace("{ref}", orderId.ToString()),
            [new KeyValuePair<string, string>(topic.Contains('_') ? "shipbob-topic" : "x-webhook-topic", topic)]));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.StatusUpdates.ShouldHaveSingleItem().ProviderReference.ShouldBe("777");
        result.ShipmentUpdates.ShouldHaveSingleItem().ProviderShipmentId.ShouldBe("1");
    }

    private async Task<ShipBobOrderScenario> CreateShippedAsync()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, "Fulfilled", ShipBobOrderScenario.Ordered,
            Parcel(1, "Completed", ShipBobOrderScenario.Ordered, trackingNumber: "T1"));
        return scenario;
    }
}
