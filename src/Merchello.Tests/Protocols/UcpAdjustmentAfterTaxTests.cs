using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// A shop can change the total after tax, for example round it up for charity or take a credit off. The agent sees that
/// amount in a row of its own, and the total is what is charged.
/// </summary>
[Collection("Integration Tests")]
public class UcpAdjustmentAfterTaxTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    public override void Dispose()
    {
        Fixture.AmountAfterTax = 0m;
        base.Dispose();
    }

    [Theory]
    [InlineData(3, false, 20)]
    [InlineData(-4, false, 20)]
    [InlineData(3, true, 20)]
    [InlineData(-4, true, 20)]
    [InlineData(0.01, false, 20)]
    [InlineData(-0.02, true, 20)]
    [InlineData(3, false, 0)]
    [InlineData(-4, false, 0)]
    public async Task Adjustment_HasItsOwnRow_AndTheTotalIsWhatIsCharged(decimal adjustment, bool pricesIncludeTax, decimal taxRate)
    {
        Settings.PricesIncludeTax = Settings.ShippingPricesIncludeTax = pricesIncludeTax;
        var without = await BuyAsync(0m, taxRate);
        var with = await BuyAsync(adjustment, taxRate);

        var minor = (long)(adjustment * 100m);
        foreach (var (before, after) in without.Zip(with))
        {
            Describe(after).ShouldBe([.. Describe(before).Where(r => !r.StartsWith("total ")), $"adjustment {minor}", $"total {Total(before) + minor}"]);
            after.Single(r => r!["type"]!.GetValue<string>() == "adjustment")!["display_text"]!.GetValue<string>().ShouldNotBeEmpty();
        }

        Charges.ShouldHaveSingleItem().Amount.ShouldBe(Total(with[0]) / 100m);
    }

    /// <summary>The first answer has the adjustment already, so the agent pays at once instead of after a changed total.</summary>
    [Theory]
    [InlineData(3, 256, false)]
    [InlineData(-4, -341, false)]
    [InlineData(3, 256, true)]
    [InlineData(-4, -341, true)]
    public async Task AgentInAnotherCurrency_SeesTheAdjustmentFromTheStart(decimal adjustment, long shown, bool pricesIncludeTax)
    {
        Settings.PricesIncludeTax = Settings.ShippingPricesIncludeTax = pricesIncludeTax;
        Currency = "EUR";
        Fixture.SetExchangeRate("USD", "EUR", 0.8537m);
        Fixture.SetExchangeRate("EUR", "USD", 1m / 0.8537m);

        foreach (var rows in await BuyAsync(adjustment, 20m))
        {
            Describe(rows).ShouldContain($"adjustment {shown}");
            rows.Where(r => r!["type"]!.GetValue<string>() != "total").Sum(r => r!["amount"]!.GetValue<long>()).ShouldBe(Total(rows));
            Charges.ShouldHaveSingleItem().Amount.ShouldBe(Total(rows) / 100m);
        }
    }

    /// <summary>A credit that is larger than the order takes off no more than the order costs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreditAboveTheTotal_LeavesNothingToPay(bool pricesIncludeTax)
    {
        Settings.PricesIncludeTax = Settings.ShippingPricesIncludeTax = pricesIncludeTax;
        Fixture.AmountAfterTax = -1_000m;

        var rows = (await CreateAsync(await SeedProductAsync(taxRate: 20m)))["totals"]!.AsArray();

        Total(rows).ShouldBe(0);
        rows.Sum(r => r!["amount"]!.GetValue<long>()).ShouldBe(0);
        Describe(rows).ShouldContain(r => r.StartsWith("tax "));
        Describe(rows).ShouldNotContain(r => r.StartsWith("discount "));
    }

    /// <returns>The totals of the open checkout, of the completed one and of the order.</returns>
    private async Task<List<JsonArray>> BuyAsync(decimal adjustment, decimal taxRate)
    {
        Fixture.ResetDatabase();
        Charges.Clear();
        Fixture.AmountAfterTax = adjustment;
        SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, 0m));

        var open = await CreateAsync(await SeedProductAsync(taxRate: taxRate));
        var completed = Json(await CompleteAsync(open["id"]!.GetValue<string>(), "invoice"));
        completed["status"]!.GetValue<string>().ShouldBe("completed", string.Join(",", Codes(completed)));

        await using var db = Fixture.CreateDbContext();
        var invoiceId = await db.Invoices.Select(i => i.Id).SingleAsync();
        var invoice = await Fixture.GetService<IInvoiceService>().GetInvoiceAsync(invoiceId);
        var order = Fixture.GetService<IUcpOrderMapper>().MapInvoiceToUcpOrder(invoice.ShouldNotBeNull(), "2026-08-25", "https://shop.example");
        return [open["totals"]!.AsArray(), completed["totals"]!.AsArray(), order["totals"]!.AsArray()];
    }

    private static List<string> Describe(JsonArray rows) =>
        [.. rows.Select(r => $"{r!["type"]!.GetValue<string>()} {r["amount"]!.GetValue<long>()}")];

    private static long Total(JsonArray rows) =>
        rows.Single(r => r!["type"]!.GetValue<string>() == "total")!["amount"]!.GetValue<long>();
}
