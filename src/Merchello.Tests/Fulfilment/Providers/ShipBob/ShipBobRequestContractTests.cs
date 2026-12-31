using System.Net;
using System.Text.Json.Nodes;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment.Providers.ShipBob;

/// <summary>
/// What Merchello sends to ShipBob and expects back matches https://developer.shipbob.com/2026-01/api.
/// </summary>
public class ShipBobRequestContractTests
{
    private readonly FakeShipBobApi _api = new();

    [Fact]
    public async Task SubmitOrder_SendsTheRequiredFieldsAndNoEmptyOnes()
    {
        _api.Respond(HttpMethod.Post, "/order", new { id = 777, reference_id = "x", status = "Processing" }, HttpStatusCode.Created);
        var request = CreateOrder();
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderReference.ShouldBe("777");
        var sent = JsonNode.Parse(_api.Bodies.Single())!.AsObject();
        ((string)sent["reference_id"]!).ShouldBe(request.OrderId.ToString());
        ((string)sent["type"]!).ShouldBe("DTC");
        ((string)sent["shipping_method"]!).ShouldBe("Standard");
        ((DateTime)sent["purchase_date"]!).ToUniversalTime().ShouldBe(new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc));
        // ShipBob matches the product on this field. The line's own ID made it create a new product for every order.
        ((string)sent["products"]![0]!["reference_id"]!).ShouldBe("SKU-A");
        sent.ShouldNotContain(field => field.Value == null);
    }

    [Fact]
    public async Task SubmitOrder_AlreadyReceivedByShipBob_ReturnsThatOrder()
    {
        var request = CreateOrder();
        _api.SetOrder(777, request.OrderId, "Processing", [("SKU-A", 1)], Parcel(1, "Processing", [("SKU-A", 1)]));
        _api.Respond(HttpMethod.Post, "/order", new { message = "Order already exists" }, HttpStatusCode.UnprocessableEntity);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderReference.ShouldBe("777");
    }

    [Fact]
    public async Task SubmitOrder_CancelledAtShipBobBefore_FailsInsteadOfReturningTheCancelledOrder()
    {
        var request = CreateOrder();
        _api.SetOrder(777, request.OrderId, "Cancelled", [("SKU-A", 1)], Parcel(1, "Cancelled", [("SKU-A", 1)]));
        _api.Respond(HttpMethod.Post, "/order", new { message = "Order already exists" }, HttpStatusCode.UnprocessableEntity);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("cancelled there");
    }

    [Fact]
    public async Task SubmitOrder_RefusedForAnotherReason_ShowsWhatShipBobSaid()
    {
        _api.Respond(HttpMethod.Post, "/order", new { ZipCode = new[] { "Postal code is invalid" } }, HttpStatusCode.UnprocessableEntity);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(CreateOrder());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("Postal code is invalid");
    }

    // A store may only leave the account when ShipBob certainly does not have its failed orders.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.GatewayTimeout, false)]
    public async Task SubmitOrder_Failed_SaysWhetherShipBobCanHaveTheOrder(HttpStatusCode status, bool isRefused)
    {
        _api.Respond(HttpMethod.Post, "/order", new { message = "No" }, status);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(CreateOrder());

        result.Success.ShouldBeFalse();
        result.IsRefused.ShouldBe(isRefused);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task SubmitOrder_WithoutAnAnswer_MayHaveArrived(Type exception)
    {
        _api.LoseAnswer(HttpMethod.Post, "/order", (Exception)Activator.CreateInstance(exception)!);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SubmitOrderAsync(CreateOrder());

        result.Success.ShouldBeFalse();
        result.IsRefused.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelOrder_SkipsParcelsThatAreAlreadyCancelled()
    {
        _api.SetOrder(777, Guid.NewGuid(), "Processing", [("A", 2)],
            Parcel(1, "Cancelled", [("A", 1)]),
            Parcel(2, "Processing", [("A", 1)]));
        _api.Respond(HttpMethod.Post, "/shipment/2:cancel", new { });
        using var provider = await _api.CreateProviderAsync();

        (await provider.CancelOrderAsync("777")).Success.ShouldBeTrue();

        _api.Calls.ShouldBe(["GET /2026-01/order/777", "POST /2026-01/shipment/2:cancel"]);
    }

    [Fact]
    public async Task Poll_MoreOrdersThanFitInOneCall_AsksInBatches()
    {
        using var provider = await _api.CreateProviderAsync();

        await provider.PollOrderStatusAsync([.. Enumerable.Range(1, 150).Select(i => i.ToString())]);

        _api.Calls.Count.ShouldBe(2);
        _api.Calls.ShouldAllBe(call => call.EndsWith("&Limit=100"));
    }

    [Fact]
    public async Task SyncProduct_SimilarSkuOnly_CreatesTheProduct()
    {
        _api.Respond(HttpMethod.Get, "/product?SKU=SHIRT", ProductPage(5, 50, "SHIRT-RED"));
        _api.Respond(HttpMethod.Post, "/product", new { id = 6 }, HttpStatusCode.Created);
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SyncProductsAsync([CreateProduct("SHIRT")]);

        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        ((string)JsonNode.Parse(_api.Bodies[1])!["variants"]![0]!["sku"]!).ShouldBe("SHIRT");
    }

    [Fact]
    public async Task SyncProduct_KnownSku_UpdatesItsVariant()
    {
        _api.Respond(HttpMethod.Get, "/product?SKU=SHIRT", ProductPage(5, 50, "SHIRT"));
        _api.Respond(HttpMethod.Patch, "/product/5", new { id = 5 });
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SyncProductsAsync([CreateProduct("SHIRT")]);

        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        ((int)JsonNode.Parse(_api.Bodies[1])!["variants"]![0]!["id"]!).ShouldBe(50);
    }

    [Fact]
    public async Task SyncProduct_LookupFails_CreatesNothing()
    {
        _api.Outage = HttpStatusCode.ServiceUnavailable;
        using var provider = await _api.CreateProviderAsync();

        var result = await provider.SyncProductsAsync([CreateProduct("SHIRT")]);

        result.ItemsFailed.ShouldBe(1);
        _api.Calls.ShouldBe(["GET /2026-01/product?SKU=SHIRT"]);
    }

    [Fact]
    public async Task Inventory_IsReadPageByPageFromShipBobOnly()
    {
        _api.Respond(HttpMethod.Get, "/inventory-level/locations?PageSize=250",
            InventoryPage("SKU-1", 3, "https://elsewhere.example.com/2026-01/inventory-level/locations?cursor=2"));
        _api.Respond(HttpMethod.Get, "/inventory-level/locations?cursor=2", InventoryPage("SKU-2", 8, next: null));
        using var provider = await _api.CreateProviderAsync();

        var levels = await provider.GetInventoryLevelsAsync();

        levels.Select(l => (l.Sku, l.WarehouseCode, l.AvailableQuantity)).ShouldBe([("SKU-1", "Cicero", 3), ("SKU-2", "Cicero", 8)]);
    }

    [Fact]
    public async Task Inventory_ThatCannotBeRead_IsNotAnEmptyList()
    {
        _api.Outage = HttpStatusCode.ServiceUnavailable;
        using var provider = await _api.CreateProviderAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => provider.GetInventoryLevelsAsync()))
            .Message.ShouldStartWith("The ShipBob inventory could not be read.");
    }

    [Fact]
    public async Task RateLimited_TellsHowLongToWait()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        response.Headers.Add("x-retry-after", "12");
        using var client = new ShipBobApiClient(
            new HttpClient(new FixedResponseHandler(response)) { BaseAddress = new Uri("https://api.shipbob.test") },
            new ShipBobSettings { PersonalAccessToken = "pat_test", ChannelId = 1 });

        var result = await client.GetOrderAsync(1);

        result.Error.ShouldNotBeNull().IsRateLimited.ShouldBeTrue();
        result.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(12));
    }

    private static object ProductPage(int productId, int variantId, string sku) => new
    {
        items = new[] { new { id = productId, name = sku, variants = new[] { new { id = variantId, sku, name = sku } } } },
        next = (string?)null
    };

    private static object InventoryPage(string sku, int available, string? next) => new
    {
        items = new[]
        {
            new { inventory_id = 1, sku, name = sku, locations = new[] { new { id = 7, name = "Cicero", fulfillable_quantity = available } } }
        },
        next
    };

    private static FulfilmentProduct CreateProduct(string sku) => new() { ProductId = Guid.NewGuid(), Sku = sku, Name = "Shirt" };

    private static FulfilmentOrderRequest CreateOrder() => new()
    {
        OrderId = Guid.NewGuid(),
        OrderNumber = "1001",
        OrderDateUtc = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc),
        CustomerEmail = "buyer@example.com",
        ShippingAddress = new FulfilmentAddress
        {
            Name = "Test Buyer",
            AddressOne = "1 Test Street",
            TownCity = "Chicago",
            PostalCode = "60601",
            CountryCode = "US"
        },
        LineItems = [new FulfilmentLineItem { LineItemId = Guid.NewGuid(), Sku = "SKU-A", Name = "A", Quantity = 1, UnitPrice = 10m }]
    };

    private sealed class FixedResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response);
    }
}
