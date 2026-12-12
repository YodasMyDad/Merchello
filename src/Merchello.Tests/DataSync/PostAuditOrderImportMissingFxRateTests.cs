using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Post-audit M-04 (importer): a foreign-currency order must never be imported without a locked
/// PricingExchangeRate, otherwise reporting later counts e.g. ¥10,000 as 10,000 in the store currency.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditOrderImportMissingFxRateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditOrderImportMissingFxRateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task M04_ForeignCurrencyOrder_WithoutExchangeRate_IsRejectedWithRowIssue()
    {
        var (warehouse, storeCurrency) = await SeedWarehouseAsync();
        _fixture.SetExchangeRateUnavailable("JPY", storeCurrency);

        var result = await ImportAsync(warehouse, CreateOrderRow(2, "#JPY-1001", "JPY", "10000", "jpy-buyer@example.com"));

        result.ItemsCreated.ShouldBe(0);
        result.ItemsSkipped.ShouldBe(1);
        var issue = result.Issues.ShouldHaveSingleItem();
        issue.Severity.ShouldBe(DataSyncIssueSeverity.Error);
        issue.Code.ShouldBe("missing_exchange_rate");
        issue.RowNumber.ShouldBe(2);
        issue.Field.ShouldBe("Currency");
        issue.RawValue.ShouldBe("JPY");
        issue.Message.ShouldContain("JPY");
        issue.Message.ShouldContain(storeCurrency);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Invoices.AsNoTracking().CountAsync()).ShouldBe(0);

        // The rejected row must not leave an auto-created customer behind.
        (await _fixture.DbContext.Customers.AsNoTracking().CountAsync(c => c.Email == "jpy-buyer@example.com")).ShouldBe(0);
    }

    [Fact]
    public async Task M04_ForeignCurrencyOrder_WithExchangeRate_IsImportedWithLockedPricingExchangeRate()
    {
        var (warehouse, storeCurrency) = await SeedWarehouseAsync();
        _fixture.SetExchangeRate("JPY", storeCurrency, 0.0067m);

        var result = await ImportAsync(warehouse, CreateOrderRow(2, "#JPY-2001", "JPY", "10000", "jpy-rate@example.com"));

        result.ItemsCreated.ShouldBe(1);
        result.Issues.ShouldBeEmpty();

        _fixture.DbContext.ChangeTracker.Clear();
        var invoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync();
        invoice.CurrencyCode.ShouldBe("JPY");
        invoice.StoreCurrencyCode.ShouldBe(storeCurrency);
        invoice.PricingExchangeRate.ShouldBe(0.0067m);
        invoice.Total.ShouldBe(10000m);
        invoice.TotalInStoreCurrency.ShouldBe(67.00m);
    }

    [Fact]
    public async Task M04_StoreCurrencyOrder_IsImportedEvenWhenNoExchangeRatesAreAvailable()
    {
        var (warehouse, storeCurrency) = await SeedWarehouseAsync();
        _fixture.SetExchangeRateUnavailable("JPY", storeCurrency);

        var result = await ImportAsync(
            warehouse,
            CreateOrderRow(2, "#HOME-3001", storeCurrency, "80.00", "home-buyer@example.com"),
            CreateOrderRow(3, "#JPY-3002", "JPY", "10000", "jpy-mixed@example.com"));

        result.ItemsCreated.ShouldBe(1);
        result.ItemsSkipped.ShouldBe(1);
        result.Issues.ShouldHaveSingleItem().RowNumber.ShouldBe(3);

        _fixture.DbContext.ChangeTracker.Clear();
        var invoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync();
        invoice.CurrencyCode.ShouldBe(storeCurrency);
        invoice.Total.ShouldBe(80.00m);
        invoice.TotalInStoreCurrency.ShouldBe(80.00m);
    }

    private async Task<(Warehouse Warehouse, string StoreCurrency)> SeedWarehouseAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Import Warehouse");
        await builder.SaveChangesAsync();

        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        return (warehouse, runtime.Merchello.StoreCurrencyCode);
    }

    private async Task<DataSyncProcessingResult> ImportAsync(Warehouse warehouse, params DataSyncTableRow[] rows)
    {
        var orderProcessor = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>()
            .OfType<OrderDataSyncProcessor>()
            .Single();

        var targetMap = rows[0].Values.Keys.ToDictionary(k => k switch
        {
            "Name" => "OrderNumber",
            "Financial Status" => "FinancialStatus",
            "Fulfillment Status" => "FulfillmentStatus",
            "Lineitem quantity" => "LineitemQuantity",
            "Lineitem name" => "LineitemName",
            "Lineitem price" => "LineitemPrice",
            "Billing Name" => "BillingName",
            "Billing Address1" => "BillingAddress1",
            "Billing City" => "BillingCity",
            "Billing Zip" => "BillingZip",
            "Billing Country" => "BillingCountry",
            _ => k
        }, k => k, StringComparer.OrdinalIgnoreCase);

        var context = new DataSyncProcessingContext
        {
            Run = new DataSyncRun
            {
                Id = Guid.NewGuid(),
                EntityType = DataSyncEntityType.Orders,
                Direction = DataSyncDirection.Import,
                Status = DataSyncRunStatus.Running
            },
            Document = new DataSyncTableDocument
            {
                Headers = rows[0].Values.Keys.ToList(),
                Rows = rows.ToList()
            },
            TargetToSourceMap = targetMap,
            Options = new DataSyncImportOptionsDto
            {
                DefaultWarehouseId = warehouse.Id
            }
        };

        return await orderProcessor.ImportAsync(context);
    }

    private static DataSyncTableRow CreateOrderRow(
        int rowNumber,
        string orderNumber,
        string currency,
        string amount,
        string email) =>
        new(
            rowNumber,
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Name"] = orderNumber,
                ["Email"] = email,
                ["Currency"] = currency,
                ["Financial Status"] = "paid",
                ["Fulfillment Status"] = "unfulfilled",
                ["Subtotal"] = amount,
                ["Shipping"] = "0",
                ["Taxes"] = "0",
                ["Total"] = amount,
                ["Lineitem quantity"] = "1",
                ["Lineitem name"] = "Imported Item",
                ["Lineitem price"] = amount,
                ["Billing Name"] = "Test Buyer",
                ["Billing Address1"] = "1 Main St",
                ["Billing City"] = "Tokyo",
                ["Billing Zip"] = "100-0001",
                ["Billing Country"] = "JP"
            });
}
