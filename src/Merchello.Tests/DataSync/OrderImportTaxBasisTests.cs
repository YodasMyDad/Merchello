using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The amounts of an order in a file can include tax or not. An imported order keeps what it was in the other shop, so its
/// report, its returns and an edit show what the buyer paid.
/// </summary>
[Collection("Integration Tests")]
public class OrderImportTaxBasisTests : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Header =
        "Name,Email,Created at,Financial Status,Fulfillment Status,Currency,Subtotal,Shipping,Taxes,Total,Discount Amount,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Lineitem taxable,Billing Name,Billing Country,Shipping Name,Shipping Country";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public OrderImportTaxBasisTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    public async Task InitializeAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        await builder.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await SetStoreAsync(pricesIncludeTax: false);

    /// <summary>
    /// 2 pieces for 100.00 without tax, 20 % tax and 5.00 delivery. With taxed delivery, the 5.00 is what the file says.
    /// </summary>
    [Theory]
    [InlineData("60.00", "120.00", "20.00", "125.00", true, false)]
    [InlineData("60.00", "120.00", "20.00", "125.00", true, true)]
    [InlineData("60.00", "120.00", "20.83", "125.00", true, false)]
    [InlineData("60.00", "120.00", "20.83", "125.00", true, true)]
    [InlineData("50.00", "100.00", "20.00", "125.00", false, false)]
    [InlineData("50.00", "100.00", "20.00", "125.00", false, true)]
    [InlineData("50.00", "100.00", "21.00", "126.00", false, false)]
    public async Task AnImportedOrder_KeepsWhatTheBuyerPaid(
        string price, string subtotal, string taxes, string total, bool expectedBasis, bool shopIncludesTax)
    {
        await SetStoreAsync(shopIncludesTax);

        await _runner.ImportAsync(DataSyncEntityType.Orders, OneOrder(price, subtotal, taxes, total));

        var invoice = await LoadAsync("#1");
        invoice.PricesIncludeTax.ShouldBe(expectedBasis);
        invoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride].ToString().ShouldBe(expectedBasis.ToString(), StringCompareShould.IgnoreCase);
        var line = invoice.Orders!.Single().LineItems!.Single();
        (line.TaxRate, line.GetOwnPricesIncludeTax()).ShouldBe((20m, expectedBasis));

        var (start, end) = (new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc));
        var report = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(start, end);
        (report.TotalSales, report.NetSales, report.Taxes).ShouldBe((invoice.Total, 100m, invoice.Tax));

        var returns = await _fixture.GetService<IReturnService>().GetReturnEligibilityAsync(invoice.Id);
        returns.LineItems.Single().EffectiveRefundableUnitAmount.ShouldBe(60m, returns.IneligibleReason);
    }

    /// <summary>
    /// This store taxes delivery, and an edit follows its rules. That adds nothing to a delivery cost that includes tax.
    /// </summary>
    [Theory]
    [InlineData("60.00", "120.00", "20.00", "125.00", false, 20.83)]
    [InlineData("60.00", "120.00", "20.00", "125.00", true, 20.83)]
    [InlineData("60.00", "120.00", "20.83", "125.00", false, 20.83)]
    [InlineData("60.00", "120.00", "20.83", "125.00", true, 20.83)]
    [InlineData("50.00", "100.00", "21.00", "126.00", false, 21)]
    [InlineData("50.00", "100.00", "21.00", "126.00", true, 21)]
    public async Task AnEditThatChangesNothing_KeepsTheTotal(
        string price, string subtotal, string taxes, string total, bool shopIncludesTax, decimal expectedTax)
    {
        await SetStoreAsync(shopIncludesTax);
        await _runner.ImportAsync(DataSyncEntityType.Orders, OneOrder(price, subtotal, taxes, total, fulfilment: "unfulfilled"));
        var invoice = await LoadAsync("#1");

        var preview = await _fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto());

        preview.ShouldNotBeNull();
        (preview.Total, preview.Tax).ShouldBe((invoice.Total, expectedTax));
    }

    [Theory]
    [InlineData("true", DataSyncTaxPriceMode.AutoDetect, true)] // The totals say nothing without tax
    [InlineData("false", DataSyncTaxPriceMode.AutoDetect, false)]
    [InlineData("", DataSyncTaxPriceMode.AutoDetect, false)]
    [InlineData("false", DataSyncTaxPriceMode.GrossIncludingTax, true)] // What staff choose comes first
    [InlineData("true", DataSyncTaxPriceMode.NetExcludingTax, false)]
    public async Task TheFileOrStaff_CanSayWhatTheAmountsAre(string cell, DataSyncTaxPriceMode chosen, bool expected)
    {
        var csv = $"{Header},Taxes included\n{Row("#1", "60.00", "120.00", "0.00", "125.00")},{cell}\n";

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.OrderTaxMode = chosen);

        (await LoadAsync("#1")).PricesIncludeTax.ShouldBe(expected);
    }

    [Fact]
    public async Task AnOrderWithADiscount_IsRecognised_AndKeepsItsRate()
    {
        var csv = $"{Header}\n" +
            $"{Row("#1", "60.00", "108.00", "18.00", "113.00", discount: "12.00")}\n" +
            $"{Row("#2", "50.00", "90.00", "18.00", "113.00", discount: "10.00")}\n";

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var (withTax, withoutTax) = (await LoadAsync("#1"), await LoadAsync("#2"));
        (withTax.PricesIncludeTax, withTax.Orders!.Single().LineItems!.First(l => l.LineItemType == LineItemType.Product).TaxRate).ShouldBe((true, 20m));
        (withoutTax.PricesIncludeTax, withoutTax.Orders!.Single().LineItems!.First(l => l.LineItemType == LineItemType.Product).TaxRate).ShouldBe((false, 20m));
    }

    [Fact]
    public async Task TheRate_IsWorkedOutOverTaxableLinesOnly()
    {
        var csv = $"{Header}\n" +
            $"{Row("#1", "60.00", "150.00", "20.00", "155.00")}\n" +
            "#1,,,,,,,,,,,1,Book,30.00,BOOK,false,,,,\n";

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        (await LoadAsync("#1")).Orders!.Single().LineItems!.Select(l => (l.Sku, l.TaxRate)).ShouldBe([("BELT", 20m), ("BOOK", 0m)], ignoreOrder: true);
    }

    [Fact]
    public async Task ThePreview_CountsTheKindsOfOrders()
    {
        var csv = $"{Header}\n" +
            $"{Row("#1", "60.00", "120.00", "20.00", "125.00")}\n" +
            $"{Row("#2", "60.00", "120.00", "20.83", "125.00")}\n" +
            $"{Row("#3", "50.00", "100.00", "20.00", "125.00")}\n" +
            $"{Row("#4", "50.00", "100.00", "0.00", "105.00")}\n";

        var preview = (await _runner.PreviewAsync(DataSyncEntityType.Orders, csv)).DryRunPreview!;
        var chosen = (await _runner.PreviewAsync(DataSyncEntityType.Orders, csv, o => o.OrderTaxMode = DataSyncTaxPriceMode.NetExcludingTax)).DryRunPreview!;

        (preview.TaxInclusiveOrderCount, preview.TaxExclusiveOrderCount, preview.UntaxedOrderCount).ShouldBe((2, 1, 1));
        (chosen.TaxInclusiveOrderCount, chosen.TaxExclusiveOrderCount, chosen.UntaxedOrderCount).ShouldBe((0, 3, 1));
    }

    [Theory]
    [InlineData(true, true, 20.83, 125)]
    [InlineData(true, false, 21, 126)]
    [InlineData(false, false, 21, 126)]
    [InlineData(false, true, 20.83, 125)]
    public async Task AnExportedOrder_ComesBackWithTheSameTaxBasis(bool pricesIncludeTax, bool deliveryIncludesTax, decimal tax, decimal total)
    {
        await SetStoreAsync(pricesIncludeTax: !pricesIncludeTax);
        var before = await SeedOrderAsync(pricesIncludeTax, deliveryIncludesTax, tax, total);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Orders), "Name", "#1", "Name", "#2");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var after = await LoadAsync("#2");
        (after.PricesIncludeTax, after.SubTotal, after.Tax, after.Total).ShouldBe((pricesIncludeTax, before.SubTotal, tax, total));
        after.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride].ToString().ShouldBe(deliveryIncludesTax.ToString(), StringCompareShould.IgnoreCase);
        after.Orders!.Single().LineItems!.Single().TaxRate.ShouldBe(20m);
    }

    private static string OneOrder(string price, string subtotal, string taxes, string total, string fulfilment = "fulfilled") =>
        $"{Header}\n{Row("#1", price, subtotal, taxes, total, fulfilment: fulfilment)}\n";

    private static string Row(string number, string price, string subtotal, string taxes, string total, string discount = "0.00", string fulfilment = "fulfilled") =>
        $"{number},buyer@example.com,2026-10-15T10:00:00Z,paid,{fulfilment},GBP,{subtotal},5.00,{taxes},{total},{discount},2,Belt,{price},BELT,true,Buyer,GB,Buyer,GB";

    private async Task SetStoreAsync(bool pricesIncludeTax)
    {
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        settings.PricesIncludeTax = pricesIncludeTax;
        settings.ShippingPricesIncludeTax = pricesIncludeTax;
    }

    private async Task<Invoice> SeedOrderAsync(bool pricesIncludeTax, bool deliveryIncludesTax, decimal tax, decimal total)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Second");
        var customer = builder.CreateCustomer("buyer@example.com");
        var goods = pricesIncludeTax ? 120m : 100m;
        var invoice = builder.CreateInvoice(customer.Email, total, customer);
        (invoice.InvoiceNumber, invoice.PricesIncludeTax, invoice.SubTotal, invoice.AdjustedSubTotal, invoice.Tax) = ("#1", pricesIncludeTax, goods, goods, tax);
        invoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = deliveryIncludesTax;
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse), OrderStatus.Shipped);
        order.ShippingCost = 5m;
        builder.CreateLineItem(order, name: "Belt", quantity: 2, amount: goods / 2m).TaxRate = 20m;
        builder.CreatePayment(invoice, total, invoice.CurrencyCode);
        await builder.SaveChangesAsync();
        return invoice;
    }

    private async Task<Invoice> LoadAsync(string number)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking()
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .SingleAsync(i => i.InvoiceNumber == number);
    }
}
