using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Net sales of invoices in another currency than the store's are the invoice's own amounts, converted once.
/// </summary>
[Collection("Integration Tests")]
public class ForeignCurrencyNetSalesTests : IClassFixture<ServiceTestFixture>
{
    private static readonly DateTime SaleDate = new(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
    private readonly ServiceTestFixture _fixture;

    public ForeignCurrencyNetSalesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ManyUnits_AreConvertedAsOneAmount()
    {
        // 73.63 EUR and 7.36 EUR of tax at 1.0871. A unit is 2.16 USD, and 37 of those are 79.92 USD.
        await SeedAsync(1.0871m, 10m, (1.99m, 37));

        var tax = await CreateService().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = SaleDate.AddDays(-1), EndDate = SaleDate.AddDays(1) });
        tax.TotalNetSales.ShouldBe(80.04m);
        tax.TotalTaxCollected.ShouldBe(8.00m);

        var products = await CreateService().GetProductPerformanceReportAsync(new ProductPerformanceReportParameters { StartDate = SaleDate.AddDays(-1), EndDate = SaleDate.AddDays(1) });
        products.TotalNetRevenue.ShouldBe(80.04m);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task GeneratedInvoices_NetAndTaxAddUpToTheTotal(int seed)
    {
        var random = new Random(seed);
        var expectedNet = 0m;
        for (var i = 0; i < 6; i++)
        {
            var lines = Enumerable.Range(0, random.Next(1, 6)).Select(_ => (random.Next(1, 9999) / 100m, random.Next(1, 60))).ToArray();
            var invoice = await SeedAsync(random.Next(5000, 20000) / 10000m, random.Next(0, 28), lines);
            expectedNet += invoice.TotalInStoreCurrency!.Value - invoice.TaxInStoreCurrency!.Value;
        }

        var tax = await CreateService().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = SaleDate.AddDays(-1), EndDate = SaleDate.AddDays(1) });

        tax.TotalNetSales.ShouldBe(expectedNet);
    }

    private async Task<Invoice> SeedAsync(decimal eurToUsd, decimal taxRate, params (decimal Price, int Quantity)[] lines)
    {
        var currencies = _fixture.GetService<ICurrencyService>();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: $"{Guid.NewGuid():N}@example.com");
        var order = builder.CreateOrder(invoice, status: OrderStatus.Completed);
        foreach (var (price, quantity) in lines)
        {
            var product = builder.CreateProduct($"Product {price}", price: price);
            var line = builder.CreateLineItem(order, product, quantity: quantity, amount: price, taxRate: taxRate);
            line.AmountInStoreCurrency = currencies.Round(price * eurToUsd, "USD");
        }

        invoice.DateCreated = SaleDate;
        invoice.CurrencyCode = "EUR";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = eurToUsd;
        invoice.SubTotal = invoice.AdjustedSubTotal = lines.Sum(l => l.Price * l.Quantity);
        invoice.Tax = lines.Sum(l => currencies.Round(l.Price * l.Quantity * taxRate / 100m, "EUR"));
        invoice.Total = invoice.SubTotal + invoice.Tax;
        invoice.SubTotalInStoreCurrency = currencies.Round(invoice.SubTotal * eurToUsd, "USD");
        invoice.TaxInStoreCurrency = currencies.Round(invoice.Tax * eurToUsd, "USD");
        invoice.TotalInStoreCurrency = currencies.Round(invoice.Total * eurToUsd, "USD");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private FinancialReportingService CreateService() =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            storeSettingsService: null,
            storeContext: null);
}
