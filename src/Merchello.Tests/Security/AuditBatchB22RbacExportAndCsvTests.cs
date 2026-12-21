using System.Reflection;
using System.Text;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB22RbacExportAndCsvTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB22RbacExportAndCsvTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void S02_07_RevokeCustomerPaymentMethod_MatchesSavedPaymentMethodsDelete_CustomersErasePolicy()
    {
        var revokeMethod = typeof(CustomersApiController).GetMethod(nameof(CustomersApiController.RevokeCustomerPaymentMethod));
        revokeMethod.ShouldNotBeNull();
        var revokePolicy = revokeMethod!.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).ToList();
        revokePolicy.ShouldContain(MerchelloAuthorizationPolicies.CustomersErase);

        var deleteMethod = typeof(SavedPaymentMethodsApiController).GetMethod(nameof(SavedPaymentMethodsApiController.DeletePaymentMethod));
        deleteMethod.ShouldNotBeNull();
        var deletePolicy = deleteMethod!.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).ToList();
        deletePolicy.ShouldContain(MerchelloAuthorizationPolicies.CustomersErase);
    }

    [Fact]
    public async Task S07_09_OrdersExport_EnforcesMaxDateRangeAndScopesOrdersToActiveStore()
    {
        var reportingMock = new Mock<IReportingService>();
        var controller = new OrdersApiController(
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<IInvoiceEditService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IFulfilmentSubmissionService>(),
            Mock.Of<IShipmentService>(),
            reportingMock.Object,
            Mock.Of<IStatementService>(),
            Mock.Of<IProductService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IOrdersDtoMapper>(),
            Mock.Of<IOrdersRequestMapper>(),
            Mock.Of<IBackOfficeSecurityAccessor>());

        // Over 730 days must fail with 400 BadRequest without calling ReportingService
        var badResult = await controller.ExportOrders(new ExportOrderDto
        {
            FromDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ToDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, CancellationToken.None);

        badResult.ShouldBeOfType<BadRequestObjectResult>();
        reportingMock.Verify(
            r => r.GetOrdersForExportAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Verify ReportingService.GetOrdersForExportAsync returns only active-store orders & shipping
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var reportingService = _fixture.GetService<IReportingService>();

        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-export",
            DisplayName = "Store B Export"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var wh = builder.CreateWarehouse("WH", "US");
        var cust = builder.CreateCustomer("export@example.com", "Alex", "Export");

        var invA = builder.CreateInvoice("export@example.com", 100m, cust);
        invA.StoreId = defaultStore.Id;
        var ordA = builder.CreateOrder(invA, wh);
        ordA.ShippingCost = 10m;

        var invB = builder.CreateInvoice("export@example.com", 200m, cust);
        invB.StoreId = storeB.Id;
        var ordB = builder.CreateOrder(invB, wh);
        ordB.ShippingCost = 25m;
        await builder.SaveChangesAsync();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var items = await reportingService.GetOrdersForExportAsync(
                DateTime.UtcNow.AddDays(-2),
                DateTime.UtcNow.AddDays(2),
                CancellationToken.None);

            items.ShouldHaveSingleItem();
            items[0].InvoiceNumber.ShouldBe(invB.InvoiceNumber);
            items[0].Shipping.ShouldBe(25m);
        }
    }

    [Fact]
    public async Task S09_10_CsvGenerators_NeutralizeLeadingWhitespaceAndNewlineFormulas_WhilePreservingPlainDecimals()
    {
        // 1. DataSyncCsvEngine
        var engine = new DataSyncCsvEngine();
        await using var dataSyncMs = new MemoryStream();
        string[] headers = ["FormulaSpace", "FormulaNewline", "FormulaAt", "FormulaPlus", "PlainNegative"];
        var rows = new List<IReadOnlyDictionary<string, string?>>
        {
            new Dictionary<string, string?>
            {
                ["FormulaSpace"] = " =1+1",
                ["FormulaNewline"] = "\n=1+1",
                ["FormulaAt"] = "  @SUM(A1)",
                ["FormulaPlus"] = " +cmd|'/c calc'!A0",
                ["PlainNegative"] = "-12.50"
            }
        };
        await engine.WriteCsvAsync(dataSyncMs, headers, rows, sanitizeFormulas: true);
        var dataSyncCsv = Encoding.UTF8.GetString(dataSyncMs.ToArray());

        dataSyncCsv.ShouldContain("' =1+1");
        dataSyncCsv.ShouldContain("\"'\n=1+1\"");
        dataSyncCsv.ShouldContain("'  @SUM(A1)");
        dataSyncCsv.ShouldContain("' +cmd|'/c calc'!A0");
        dataSyncCsv.ShouldContain(",-12.50");
        dataSyncCsv.ShouldNotContain("'-12.50");

        // 2. ShopifyCsvMapper
        var shopifyMapper = new ShopifyCsvMapper();
        await using var shopifyMs = new MemoryStream();
        var shopifyRows = new List<ProductSyncCsvRow>
        {
            new(2, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Handle"] = "test-handle",
                ["Title"] = " =HYPERLINK(\"https://evil.example\")",
                ["Body (HTML)"] = "\n=CMD|'/C calc'!A0",
                ["Vendor"] = "  @SUM(1,1)",
                ["Type"] = " +1+1",
                ["Variant Price"] = "-12.50"
            })
        };
        await shopifyMapper.WriteAsync(shopifyMs, ProductSyncProfile.ShopifyStrict, shopifyRows);
        var shopifyCsv = Encoding.UTF8.GetString(shopifyMs.ToArray());

        shopifyCsv.ShouldContain("' =HYPERLINK(\"\"https://evil.example\"\")");
        shopifyCsv.ShouldContain("\"'\n=CMD|'/C calc'!A0\"");
        shopifyCsv.ShouldContain("'  @SUM(1,1)");
        shopifyCsv.ShouldContain("' +1+1");
        shopifyCsv.ShouldContain(",-12.50");
        shopifyCsv.ShouldNotContain("'-12.50");

        // 3. OpenAiProductFeedGenerator.ShouldNeutralizeFormula
        var openAiMethod = typeof(OpenAiProductFeedGenerator).GetMethod(
            "ShouldNeutralizeFormula",
            BindingFlags.NonPublic | BindingFlags.Static);
        openAiMethod.ShouldNotBeNull();

        ((bool)openAiMethod!.Invoke(null, [" =1+1"])!).ShouldBeTrue();
        ((bool)openAiMethod.Invoke(null, ["\n=1+1"])!).ShouldBeTrue();
        ((bool)openAiMethod.Invoke(null, ["  @SUM(A1)"])!).ShouldBeTrue();
        ((bool)openAiMethod.Invoke(null, [" +cmd|'/c calc'!A0"])!).ShouldBeTrue();
        ((bool)openAiMethod.Invoke(null, ["-12.50"])!).ShouldBeFalse();
        ((bool)openAiMethod.Invoke(null, [" -12.50"])!).ShouldBeFalse();
    }
}
