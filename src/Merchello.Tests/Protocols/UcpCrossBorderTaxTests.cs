using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// A shop whose prices hold the tax of the United States, with cross-border VAT on: an agent abroad sees prices with the tax
/// of the buyer's country, and they are what is invoiced and charged. A buyer in the United States pays the shop's price.
/// </summary>
[Collection("Integration Tests")]
public class UcpCrossBorderTaxTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private const int Shops = 40;

    public override void Dispose()
    {
        Settings.EnableCrossBorderDynamicVat = false;
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("USD", 1, 100)]
    [InlineData("EUR", 0.8537, 100)]
    [InlineData("JPY", 157.33, 1)]
    public async Task ManyShops_TheTotalThatTheAgentReads_IsInvoicedAndCharged(string currency, double exchangeRate, int minorUnits)
    {
        Currency = currency;
        var random = new Random(26);
        List<string> wrong = [];
        for (var shop = 0; shop < Shops; shop++)
        {
            Fixture.ResetDatabase();
            SetExchangeRate((decimal)exchangeRate);
            Charges.Clear();
            Settings.EnableCrossBorderDynamicVat = Settings.PricesIncludeTax = true;
            Settings.ShippingPricesIncludeTax = random.Next(2) == 0;
            var rates = new[] { 0m, 5m, 8.875m, 20m, 27m };
            var (home, destination) = (rates[random.Next(5)], rates[random.Next(5)]);
            var isAbroad = random.Next(3) > 0;
            var fee = random.Next(4) == 0 ? 0m : random.Next(1, 999) / 100m;
            SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, fee));
            var products = await SeedShopAsync(home, destination, isAbroad, delivery: random.Next(0, 1500) / 100m, random.Next(1, 20000) / 100m, random.Next(1, 20000) / 100m);
            var hasDiscount = random.Next(2) == 0;
            if (hasDiscount)
            {
                await SeedAutomaticDiscountAsync(2, random.Next(1, 60));
            }

            var session = await FillAsync(products, isAbroad, random.Next(1, 7), random.Next(1, 7));
            var completed = Json(await CompleteAsync(session["id"]!.GetValue<string>(), "invoice"));

            var shown = Amount(session, "total");
            var parts = session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() != "total").Sum(t => t!["amount"]!.GetValue<long>());
            await using var db = Fixture.CreateDbContext();
            var invoices = await db.Invoices.AsNoTracking().Select(i => i.Total * minorUnits).ToListAsync();
            var charges = Charges.Select(c => c.Amount * minorUnits).ToList();
            if (completed["status"]!.GetValue<string>() != "completed" ||
                charges is not [{ } charged] || charged != shown ||
                invoices is not [var invoiced] || invoiced != shown ||
                parts != shown)
            {
                wrong.Add($"shop {shop}: abroad={isAbroad} home={home} destination={destination} grossDelivery={Settings.ShippingPricesIncludeTax} fee={fee} " +
                          $"discount={hasDiscount} shown={shown} parts={parts} charged={string.Join(",", charges)} invoiced={string.Join(",", invoices)} " +
                          $"{completed["status"]} {string.Join(",", Codes(completed))}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>Two at 60.00 and one at 24.00, delivery is free.</summary>
    [Theory]
    [InlineData("USD", true, 20, 25, 0, 15_000)]
    [InlineData("USD", true, 25, 20, 0, 13_824)]
    [InlineData("USD", true, 25, 20, 10, 12_442)]
    [InlineData("USD", true, 0, 25, 10, 16_200)]
    [InlineData("USD", false, 5, 20, 10, 12_960)]
    [InlineData("EUR", true, 20, 25, 0, 7_500)]
    [InlineData("EUR", true, 25, 20, 10, 6_221)]
    [InlineData("EUR", false, 5, 20, 0, 7_200)]
    public async Task Lines_LessTheDiscount_AddUpToTheTotal(string currency, bool isAbroad, int home, int destination, int discount, long expected)
    {
        Currency = currency;
        SetExchangeRate(0.5m);
        Settings.EnableCrossBorderDynamicVat = Settings.PricesIncludeTax = true;
        SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, 0m));
        var products = await SeedShopAsync(home, destination, isAbroad, delivery: 0m, 60m, 24m);
        if (discount > 0)
        {
            await SeedAutomaticDiscountAsync(2, discount);
        }

        var session = await FillAsync(products, isAbroad, 2, 1);

        Amount(session, "total").ShouldBe(expected);
        var lines = session["line_items"]!.AsArray().Sum(line => Amount(line!, "subtotal"));
        var takenOff = (session["discounts"]?["applied"]?.AsArray() ?? []).Sum(d => d!["amount"]!.GetValue<long>());
        (lines - takenOff).ShouldBe(expected);
        (Amount(session, "items_discount") + Amount(session, "discount")).ShouldBe(-takenOff);
        Json(await CompleteAsync(session["id"]!.GetValue<string>(), "invoice"))["status"]!.GetValue<string>().ShouldBe("completed");
        await ShouldBeInvoicedAndChargedAsync(expected / 100m);
    }

    private void SetExchangeRate(decimal rate)
    {
        if (Currency != "USD")
        {
            Fixture.SetExchangeRate("USD", Currency, rate);
            Fixture.SetExchangeRate(Currency, "USD", 1m / rate);
        }
    }

    private Task<JsonNode> FillAsync(List<Product> products, bool isAbroad, int first, int second) =>
        CreateAsync(products[0], Payment("invoice"), request =>
        {
            request.LineItems = [Line(products[0], first), Line(products[1], second)];
            if (isAbroad)
            {
                var home = request.Fulfillment!.Methods![0].Destinations![0];
                (home.AddressLocality, home.AddressRegion, home.PostalCode, home.AddressCountry) = ("Budapest", null, "1051", "HU");
            }
        });

    /// <summary>The destination's rate is that of Hungary, or that of New York for a buyer in the shop's own country.</summary>
    private async Task<List<Product>> SeedShopAsync(decimal home, decimal destination, bool isAbroad, decimal delivery, params decimal[] prices)
    {
        var builder = Fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Tax", home);
        Fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate
        {
            TaxGroupId = tax.Id, CountryCode = isAbroad ? "HU" : "US", RegionCode = isAbroad ? null : "NY", TaxPercentage = destination
        });
        var warehouse = builder.CreateWarehouse("Main", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.AddServiceRegion(warehouse, "HU");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: delivery);
        List<Product> products = [];
        foreach (var price in prices)
        {
            var root = builder.CreateProductRoot($"P{products.Count}", tax);
            var product = builder.CreateProduct($"P{products.Count}", root, price);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 500, trackStock: true);
            products.Add(product);
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return products;
    }
}
