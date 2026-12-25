using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reporting;

[Collection("Integration Tests")]
public class DraftOrderChannelTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DraftOrderChannelTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    /// <summary>The source of an order from a draft has the number of that draft, which is not the name of the channel.</summary>
    [Fact]
    public async Task SalesByChannel_ShowsAllDraftOrdersUnderOneName()
    {
        var data = _fixture.CreateDataBuilder();
        foreach (var number in new[] { "D-1001", "D-1002" })
        {
            data.CreateInvoice(total: 50m).Source = new InvoiceSource
            {
                Type = Constants.InvoiceSources.Draft,
                DisplayName = $"Draft Order {number}",
                SourceName = number
            };
        }

        await data.SaveChangesAsync();
        var reports = ActivatorUtilities.CreateInstance<FinancialReportingService>(_fixture.GetService<IServiceProvider>());

        var report = await reports.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = DateTime.UtcNow.AddDays(-1),
            EndDate = DateTime.UtcNow.AddDays(1),
            Dimension = SalesDimension.Channel
        });

        var row = report.Items.ShouldHaveSingleItem();
        row.Label.ShouldBe("Draft Order");
        row.SecondaryLabel.ShouldBeNull();
        row.OrderCount.ShouldBe(2);
    }
}
