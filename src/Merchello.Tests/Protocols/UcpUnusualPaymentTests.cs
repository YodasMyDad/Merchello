using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Payments of agents in shops and moments that are out of the ordinary.
/// </summary>
[Collection("Integration Tests")]
public class UcpUnusualPaymentTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    /// <summary>A session from 2.14.2 has no record of what was shown.</summary>
    [Theory]
    [InlineData("USD")]
    [InlineData("JPY")]
    public async Task OpenSessionOfTheOldVersion_CanStillBePaid(string currency)
    {
        Fixture.SetExchangeRate("USD", "JPY", 157.33m);
        Fixture.SetExchangeRate("JPY", "USD", 1m / 157.33m);
        Currency = currency;
        var session = await CreateAsync(await SeedProductAsync());
        var id = Guid.Parse(session["id"]!.GetValue<string>());
        await using var db = Fixture.CreateDbContext();
        var row = await db.ProtocolSessions.SingleAsync(s => s.Id == id);
        var state = JsonNode.Parse(row.StateJson)!.AsObject();
        state.Remove("shown").ShouldBeTrue();
        row.StateJson = state.ToJsonString();
        await db.SaveChangesAsync();

        Json(await CompleteAsync(id.ToString(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        Charges.ShouldHaveSingleItem().Amount.ShouldBe(Amount(session, "total") / (currency == "JPY" ? 1m : 100m));
    }

    /// <summary>The declined payment holds the last one, so the agent must still be able to pay it.</summary>
    [Fact]
    public async Task LastOneInStock_CanBePaidAfterADecline()
    {
        var product = await SeedProductAsync();
        await using var db = Fixture.CreateDbContext();
        await db.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, 1));
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));
        (await CompleteAsync(id, "plain")).Success.ShouldBeFalse();
        GatewayAnswer = null;
        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
    }

    /// <summary>The webhook of the gateway arrives before its answer.</summary>
    [Fact]
    public async Task WebhookBeforeTheAnswer_OnePaymentOneAnnouncement()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        Task? webhook = null;
        GatewayAnswer = async request =>
        {
            webhook = Task.Run(async () =>
            {
                Fixture.MockHttpContext.StartOwnRequest();
                await using var server = Fixture.ServiceProvider.CreateAsyncScope();
                await server.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = request.InvoiceId, ProviderAlias = Gateway, TransactionId = "tx-1", Amount = request.Amount!.Value,
                    CurrencyCode = request.CurrencyCode, WebhookEventId = "evt"
                });
                await server.ServiceProvider.GetRequiredService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(request.InvoiceId);
            });
            await Task.Delay(150);
            return PaymentResult.Completed("tx-1", request.Amount ?? 0m);
        };
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain");
        await webhook!;
        await RunJobAsync();
        await using var db = Fixture.CreateDbContext();
        (await db.Payments.CountAsync(p => p.PaymentSuccess)).ShouldBe(1);
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("completed");
        (await db.OutboundDeliveries.CountAsync(d => d.Topic == "order.created" && d.EntityType == "Invoice")).ShouldBeLessThanOrEqualTo(2);
    }

    /// <summary>Shops with several tax rates and an amount off, also in the shop's own currency.</summary>
    [Theory]
    [InlineData("USD", 1, 100)]
    [InlineData("EUR", 0.8537, 100)]
    [InlineData("JPY", 157.33, 1)]
    [InlineData("KWD", 0.30719, 1000)]
    public async Task MixedTaxAndAmountOff_ShownIsCharged(string currency, double rate, int minor)
    {
        Currency = currency;
        var random = new Random(77);
        List<string> wrong = [];
        for (var shop = 0; shop < 25; shop++)
        {
            Fixture.ResetDatabase();
            if (currency != "USD")
            {
                Fixture.SetExchangeRate("USD", currency, (decimal)rate);
                Fixture.SetExchangeRate(currency, "USD", 1m / (decimal)rate);
            }
            Charges.Clear();
            Settings.PricesIncludeTax = random.Next(2) == 0;
            Settings.ShippingPricesIncludeTax = Settings.PricesIncludeTax && random.Next(2) == 0;
            SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, random.Next(0, 300) / 100m));
            var products = await SeedMixedAsync(random);
            if (random.Next(3) > 0)
            {
                await SeedAmountOffAsync(random.Next(100, 900) / 100m);
            }
            var id = (await CreateAsync(products[0], Payment("invoice")))["id"]!.GetValue<string>();
            var session = Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto
            {
                LineItems = [.. products.Select(p => Line(p, random.Next(1, 6)))]
            }, Agent));
            var shown = Amount(session, "total");
            var parts = session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() != "total").Sum(t => t!["amount"]!.GetValue<long>());
            var lines = session["line_items"]!.AsArray().Count;
            var answer = Json(await CompleteAsync(id, "invoice"));
            var charged = string.Join(",", Charges.Select(c => (long)(c.Amount!.Value * minor)));
            if (charged != shown.ToString() || parts != shown || answer["status"]!.GetValue<string>() != "completed")
            {
                wrong.Add($"shop {shop} gross={Settings.PricesIncludeTax}/{Settings.ShippingPricesIncludeTax} lines={lines} shown={shown} parts={parts} charged={charged} {answer["status"]} {string.Join(",", Codes(answer))} now={Amount(answer, "total")}");
            }
        }
        wrong.ShouldBeEmpty();
    }

    private async Task<List<Product>> SeedMixedAsync(Random random)
    {
        var builder = Fixture.CreateDataBuilder();
        var taxes = new[] { 0m, 5m, 20m }.Select(t => builder.CreateTaxGroup($"T{t}", t)).ToList();
        var warehouse = builder.CreateWarehouse("W", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: random.Next(1, 1200) / 100m);
        List<Product> products = [];
        for (var i = 0; i < 3; i++)
        {
            var root = builder.CreateProductRoot($"P{i}", taxes[random.Next(3)]);
            var product = builder.CreateProduct($"P{i}", root, random.Next(100, 9000) / 100m);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 500, trackStock: true);
            products.Add(product);
        }
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return products;
    }

    private async Task SeedAmountOffAsync(decimal amount)
    {
        var service = Fixture.GetService<Core.Discounts.Services.Interfaces.IDiscountService>();
        var result = await service.CreateAsync(new Core.Discounts.Services.Parameters.CreateDiscountParameters
        {
            Name = "Off", Category = Core.Discounts.Models.DiscountCategory.AmountOffOrder, Method = Core.Discounts.Models.DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount, Value = amount, StartsAt = DateTime.UtcNow.AddDays(-1)
        });
        result.Success.ShouldBeTrue();
        await service.ActivateAsync(result.ResultObject!.Id);
    }

    private async Task RunJobAsync()
    {
        await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<UcpLatePaidOrders>(scope.ServiceProvider).FinishAsync(CancellationToken.None);
    }
}
