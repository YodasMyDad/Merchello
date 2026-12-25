using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent that asks for another currency than that of the shop sees the exact total that is invoiced and charged, in
/// currencies with 0, 2 and 3 decimals.
/// </summary>
[Collection("Integration Tests")]
public class UcpForeignTotalTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private const int Shops = 40;

    [Theory]
    [InlineData("EUR", 0.8537, 100)]
    [InlineData("JPY", 157.33, 1)]
    [InlineData("KWD", 0.30719, 1000)]
    public async Task ManyShops_TheTotalThatTheAgentReads_IsInvoicedAndCharged(string currency, double exchangeRate, int minorUnits)
    {
        Currency = currency;
        var random = new Random(612);
        List<string> wrong = [];
        for (var shop = 0; shop < Shops; shop++)
        {
            Fixture.ResetDatabase();
            Fixture.SetExchangeRate("USD", currency, (decimal)exchangeRate);
            Fixture.SetExchangeRate(currency, "USD", 1m / (decimal)exchangeRate);
            Charges.Clear();
            Settings.PricesIncludeTax = random.Next(2) == 0;
            Settings.ShippingPricesIncludeTax = Settings.PricesIncludeTax && random.Next(2) == 0;
            var taxRate = new[] { 0m, 5m, 8.875m, 20m, 21m }[random.Next(5)];
            var fee = random.Next(4) == 0 ? 0m : random.Next(1, 999) / 100m;
            SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, fee));
            var products = await SeedShopAsync(random, taxRate);
            var hasDiscount = random.Next(2) == 0;
            if (hasDiscount)
            {
                await SeedAutomaticDiscountAsync(2, random.Next(1, 60));
            }

            var id = (await CreateAsync(products[0], random.Next(3) == 0 ? null : Payment("invoice")))["id"]!.GetValue<string>();
            var session = await SelectDeliveryAsync(Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto
            {
                LineItems = [.. products.Select(p => Line(p, random.Next(1, 7)))]
            }, Agent)));
            var completed = Json(await CompleteAsync(id, "invoice"));
            if (Codes(completed).Contains("total_changed"))
            {
                // The agent did not say before how it pays, so the fee of that method is new to it.
                session = Json(await Adapter.GetSessionAsync(id, Agent));
                Amount(completed, "total").ShouldBe(Amount(session, "total"));
                completed = Json(await CompleteAsync(id, "invoice"));
            }

            var shown = Amount(session, "total");
            var parts = session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() != "total").Sum(t => t!["amount"]!.GetValue<long>());
            await using var db = Fixture.CreateDbContext();
            var invoices = await db.Invoices.AsNoTracking().Select(i => i.Total * minorUnits).ToListAsync();
            var charges = Charges.Select(c => c.Amount * minorUnits).ToList();
            if (completed["status"]!.GetValue<string>() != "completed" ||
                charges is not [{ } charged] || charged != shown ||
                invoices is not [var invoiced] || invoiced != shown ||
                parts != shown ||
                Amount(completed, "total") != shown)
            {
                wrong.Add($"shop {shop}: gross={Settings.PricesIncludeTax}/{Settings.ShippingPricesIncludeTax} tax={taxRate} fee={fee} discount={hasDiscount} " +
                          $"products={products.Count} shown={shown} parts={parts} charged={string.Join(",", charges)} invoiced={string.Join(",", invoices)} " +
                          $"{completed["status"]} {string.Join(",", Codes(completed))}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>One to three warehouses, so one to three orders with a delivery each.</summary>
    private async Task<List<Product>> SeedShopAsync(Random random, decimal taxRate)
    {
        var builder = Fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Tax", taxRate);
        List<Product> products = [];
        for (var w = 0; w < random.Next(1, 4); w++)
        {
            var warehouse = builder.CreateWarehouse($"W{w}", "US");
            builder.AddServiceRegion(warehouse, "US");
            builder.CreateShippingOption("Standard", warehouse, fixedCost: random.Next(0, 1500) / 100m);
            for (var i = 0; i < random.Next(1, 3); i++)
            {
                var root = builder.CreateProductRoot($"P{w}{i}", tax);
                var product = builder.CreateProduct($"P{w}{i}", root, random.Next(1, 20000) / 100m);
                builder.AddWarehouseToProductRoot(root, warehouse);
                builder.CreateProductWarehouse(product, warehouse, stock: 500, trackStock: true);
                products.Add(product);
            }
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return products;
    }
}
