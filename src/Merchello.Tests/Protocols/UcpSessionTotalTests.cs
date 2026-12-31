using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The total that the session shows is what the agent pays and what the invoice says.
/// </summary>
[Collection("Integration Tests")]
public class UcpSessionTotalTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Fact]
    public async Task ChangedTotal_IsReportedOnce_WhenEachCompleteSendsTheBuyerAndABillingAddress()
    {
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var first = Json(await PayAsync());
        var second = Json(await PayAsync());

        first["status"]!.GetValue<string>().ShouldNotBe("completed");
        Codes(first).ShouldBe(["total_changed"]);
        Amount(first, "total").ShouldBe(3250);
        second["status"]!.GetValue<string>().ShouldBe("completed");
        await ShouldBeInvoicedAndChargedAsync(32.50m);

        Task<ProtocolResponse> PayAsync()
        {
            var payment = Payment("invoice");
            payment.Instruments![0].BillingAddress = new UcpAddressDto
            {
                FirstName = "Jane", LastName = "Doe", StreetAddress = "9 Bill St", AddressLocality = "Albany",
                AddressRegion = "NY", PostalCode = "12207", AddressCountry = "US"
            };
            return Adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto
            {
                Payment = payment,
                Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com" }
            }, Agent);
        }
    }

    [Fact]
    public async Task SessionPaymentAndInvoice_HaveTheSameTotal_InManyShops()
    {
        const int runs = 60;
        var random = new Random(2512);
        List<string> wrong = [];
        for (var run = 0; run < runs; run++)
        {
            Fixture.ResetDatabase();
            Charges.Clear();
            Settings.PricesIncludeTax = random.Next(2) == 0;
            Settings.ShippingPricesIncludeTax = Settings.PricesIncludeTax && random.Next(2) == 0;
            var rate = new[] { 0m, 5m, 8.875m, 20m, 21m }[random.Next(5)];
            var fee = random.Next(4) == 0 ? 0m : random.Next(1, 999) / 100m;
            SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, fee));
            var products = await SeedShopAsync(random, rate);
            var hasDiscount = random.Next(2) == 0;
            if (hasDiscount)
            {
                await SeedAutomaticDiscountAsync(2, random.Next(1, 60));
            }

            // One in three agents chooses the payment method only when it pays.
            var first = await CreateAsync(products[0], random.Next(3) == 0 ? null : Payment("invoice"));
            var id = first["id"]!.GetValue<string>();
            var session = await SelectDeliveryAsync(Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto
            {
                LineItems = [.. products.Select(p => Line(p, random.Next(1, 7)))]
            }, Agent)));
            var completed = Json(await CompleteAsync(id, "invoice"));
            if (Codes(completed).Contains("total_changed"))
            {
                session = completed;
                completed = Json(await CompleteAsync(id, "invoice"));
            }

            var shown = Amount(session, "total") / 100m;
            var parts = session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() != "total").Sum(t => t!["amount"]!.GetValue<long>()) / 100m;
            await using var db = Fixture.CreateDbContext();
            var invoices = await db.Invoices.AsNoTracking().Select(i => i.Total).ToListAsync();
            List<decimal> charges = [.. Charges.Select(c => c.Amount ?? 0m)];
            if (completed["status"]!.GetValue<string>() != "completed" || parts != shown || !charges.SequenceEqual([shown]) || !invoices.SequenceEqual([shown]))
            {
                wrong.Add($"run {run}: gross={Settings.PricesIncludeTax}/{Settings.ShippingPricesIncludeTax} rate={rate} fee={fee} discount={hasDiscount} " +
                          $"products={products.Count} session={shown} parts={parts} charge={string.Join(",", charges)} invoice={string.Join(",", invoices)} {completed["status"]}");
            }
        }

        wrong.ShouldBeEmpty();
    }

    private async Task<List<Product>> SeedShopAsync(Random random, decimal taxRate)
    {
        var builder = Fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Tax", taxRate);
        List<Product> products = [];
        var warehouses = random.Next(1, 4);
        for (var w = 0; w < warehouses; w++)
        {
            var warehouse = builder.CreateWarehouse($"W{w}", "US");
            builder.AddServiceRegion(warehouse, "US");
            builder.CreateShippingOption("Standard", warehouse, fixedCost: random.Next(0, 1500) / 100m);
            var count = random.Next(1, 3);
            for (var i = 0; i < count; i++)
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
