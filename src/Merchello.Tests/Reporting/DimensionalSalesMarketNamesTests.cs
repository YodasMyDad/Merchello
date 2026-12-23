using System.Data.Common;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reporting;

[Collection("Integration Tests")]
public class DimensionalSalesMarketNamesTests
{
    private readonly ServiceTestFixture _fixture;

    public DimensionalSalesMarketNamesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task MarketReport_ReadsOnlyTheMarketsOfItsInvoices()
    {
        var sold = new MarketFactory().CreateMarket("Sold market", null, "USD");
        var unused = new MarketFactory().CreateMarket("Market of another store", null, "USD");
        _fixture.DbContext.Markets.AddRange(sold, unused);
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        invoice.MarketId = sold.Id;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        await data.SaveChangesAsync();
        var marketRows = new MarketRowCounter();
        var service = new FinancialReportingService(
            InterceptedScopeProviderFactory.Create(_fixture, marketRows),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            storeSettingsService: null,
            storeContext: null);

        var report = await service.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = invoice.DateCreated.AddDays(-1),
            EndDate = invoice.DateCreated.AddDays(1),
            Dimension = SalesDimension.Market
        });

        report.Items.ShouldHaveSingleItem().Label.ShouldBe("Sold market");
        marketRows.Count.ShouldBe(1);
    }

    /// <summary>Counts the rows that a query on the markets table returned.</summary>
    private sealed class MarketRowCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override InterceptionResult DataReaderClosing(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("FROM \"merchelloMarkets\"") || command.CommandText.Contains("FROM [merchelloMarkets]"))
            {
                // ReadCount includes the last call, which finds no more rows.
                Count += eventData.ReadCount - 1;
            }

            return result;
        }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result) =>
            ValueTask.FromResult(DataReaderClosing(command, eventData, result));
    }
}
