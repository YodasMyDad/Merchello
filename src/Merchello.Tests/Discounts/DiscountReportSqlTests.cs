using System.Data.Common;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

/// <summary>
/// The reports on the discount pages. On SQLite a site has a connection without the functions that EF Core adds for
/// decimals, such as ef_compare, so their queries may not need them.
/// </summary>
[Collection("Integration Tests")]
public class DiscountReportSqlTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DiscountReportSqlTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task Reports_NeedNoDecimalFunctionsOfEfCore()
    {
        var data = _fixture.CreateDataBuilder();
        var discount = new Discount { Name = "Autumn", Code = "AUTUMN" };
        _fixture.DbContext.Discounts.Add(discount);
        foreach (var amount in new[] { -5.25m, 2.5m })
        {
            var invoice = data.CreateInvoice(total: 40m);
            _fixture.DbContext.DiscountUsages.Add(new DiscountUsage { Discount = discount, InvoiceId = invoice.Id, CustomerId = invoice.CustomerId, Amount = amount });
        }

        await data.SaveChangesAsync();
        var sql = new SqlRecorder();
        var discounts = ActivatorUtilities.CreateInstance<DiscountService>(
            _fixture.GetService<IServiceProvider>(), InterceptedScopeProviderFactory.Create(_fixture, sql));

        var performance = await discounts.GetPerformanceAsync(new GetDiscountPerformanceParameters { DiscountId = discount.Id });
        var summary = (await discounts.GetUsageSummaryAsync(new DiscountReportParameters())).ShouldHaveSingleItem();

        performance.ShouldNotBeNull();
        performance.TotalUsageCount.ShouldBe(2);
        performance.TotalDiscountAmount.ShouldBe(7.75m);
        performance.TotalOrderRevenue.ShouldBe(80m);
        performance.UsageByDate.Sum(day => day.DiscountAmount).ShouldBe(7.75m);
        summary.TotalUsageCount.ShouldBe(2);
        summary.TotalDiscountAmount.ShouldBe(7.75m);
        sql.Texts.ShouldNotBeEmpty();
        sql.Texts.ShouldAllBe(text => !text.Contains("ef_", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SqlRecorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
