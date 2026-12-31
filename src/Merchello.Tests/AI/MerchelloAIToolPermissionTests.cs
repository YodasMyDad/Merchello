using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.AI;

/// <summary>
/// Details that need another permission than the tool itself are left empty, and the tool says so. A zero would read as
/// "there are none".
/// </summary>
[Collection("Integration Tests")]
public class MerchelloAIToolPermissionTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private Guid _invoiceId;
    private Guid _customerId;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "US");
        var customer = data.CreateCustomer("alice@secret.example", "Alice", "Secret");
        foreach (var number in new[] { "INV-1", "INV-2" })
        {
            Invoice invoice = data.CreateInvoice("alice@secret.example", total: 40m, customer: customer);
            invoice.InvoiceNumber = number;
            invoice.BillingAddress.Name = "Alice Billing";
            invoice.BillingAddress.Company = "Billing Company";
            invoice.ShippingAddress.Name = "Alice Shipping";
            invoice.ShippingAddress.Company = "Shipping Company";
            data.CreateOrder(invoice, warehouse);
            _invoiceId = invoice.Id;
        }

        await data.SaveChangesAsync();
        _customerId = customer.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetOrder_NeedsTheCustomersPermissionForNamesAndCompanies()
    {
        var args = new GetOrderArgs(_invoiceId);
        string[] personal = ["Alice Billing", "Billing Company", "Alice Shipping", "Shipping Company"];

        var restricted = await RunAsync(sf => new GetOrderTool(sf), args, MerchelloPermissions.Orders.Read);
        personal.ShouldAllBe(text => !restricted.GetRawText().Contains(text));
        restricted.GetProperty("invoiceNumber").GetString().ShouldBe("INV-2");
        restricted.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Customers.Read);

        var full = await RunAsync(sf => new GetOrderTool(sf), args, MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read);
        personal.ShouldAllBe(text => full.GetRawText().Contains(text));
        full.GetProperty("withheld").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task GetCustomer_NeedsTheOrdersPermissionForTheNumberOfOrders()
    {
        var restricted = await RunAsync(sf => new GetCustomerTool(sf), new GetCustomerArgs(_customerId), MerchelloPermissions.Customers.Read);
        restricted.GetProperty("totalOrders").ValueKind.ShouldBe(JsonValueKind.Null);
        restricted.GetProperty("recentOrders").GetArrayLength().ShouldBe(0);
        restricted.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Orders.Read);

        foreach (var (limit, listed) in new[] { (10, 2), (1, 1), (0, 0) })
        {
            var full = await RunAsync(
                sf => new GetCustomerTool(sf), new GetCustomerArgs(_customerId, RecentOrdersLimit: limit),
                MerchelloPermissions.Customers.Read, MerchelloPermissions.Orders.Read);
            full.GetProperty("totalOrders").GetInt32().ShouldBe(2);
            full.GetProperty("recentOrders").GetArrayLength().ShouldBe(listed);
            full.GetProperty("withheld").ValueKind.ShouldBe(JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task SearchCustomers_NeedsTheOrdersPermissionForTheNumberOfOrders()
    {
        var restricted = await RunAsync(sf => new SearchCustomersTool(sf), new SearchCustomersArgs(), MerchelloPermissions.Customers.Read);
        restricted.GetProperty("items")[0].GetProperty("orderCount").ValueKind.ShouldBe(JsonValueKind.Null);
        restricted.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Orders.Read);

        var full = await RunAsync(
            sf => new SearchCustomersTool(sf), new SearchCustomersArgs(),
            MerchelloPermissions.Customers.Read, MerchelloPermissions.Orders.Read);
        full.GetProperty("items")[0].GetProperty("orderCount").GetInt32().ShouldBe(2);
        full.GetProperty("withheld").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task GetDataSyncOverview_LeavesNumbersOfOtherAreasEmpty()
    {
        var overview = new DataSyncMigrationOverviewDto
        {
            ProductRootCount = 12,
            CustomerCount = 5,
            CustomerAddressCount = 6,
            TotalInvoiceCount = 7,
            ImportedInvoiceCount = 8,
            ShippingOptionCount = 9,
            ReviewCount = 10
        };
        var dataSync = new Mock<IDataSyncService>();
        dataSync.Setup(d => d.GetOverviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(overview);
        dataSync.Setup(d => d.GetAdapters()).Returns([]);
        void Register(IServiceCollection services) => services.AddScoped(_ => dataSync.Object);
        string[] other = ["CustomerCount", "CustomerAddressCount", "TotalInvoiceCount", "ImportedInvoiceCount", "ShippingOptionCount", "ReviewCount"];

        var restrictedResult = await RunAsync(
            sf => new GetDataSyncOverviewTool(sf), new StoreScopedToolArgs(), Register, MerchelloPermissions.Catalog.Read);
        var withheld = restrictedResult.GetProperty("withheld").GetString()!;
        withheld.ShouldContain(MerchelloPermissions.Customers.Read);
        withheld.ShouldContain(MerchelloPermissions.Orders.Read);
        withheld.ShouldContain(MerchelloPermissions.Settings.Read);
        withheld.ShouldContain(MerchelloPermissions.Reviews.Read);
        var restricted = restrictedResult.GetProperty("overview");
        restricted.GetProperty("ProductRootCount").GetInt32().ShouldBe(12);
        other.ShouldAllBe(name => restricted.GetProperty(name).ValueKind == JsonValueKind.Null);

        var fullResult = await RunAsync(
            sf => new GetDataSyncOverviewTool(sf), new StoreScopedToolArgs(), Register, [.. MerchelloPermissions.All]);
        fullResult.GetProperty("withheld").ValueKind.ShouldBe(JsonValueKind.Null);
        var full = fullResult.GetProperty("overview");
        other.Select(name => full.GetProperty(name).GetInt32()).ShouldBe([5, 6, 7, 8, 9, 10]);
    }

    [Fact]
    public async Task GetStoreOverview_WithOnlySettings_LeavesNumbersOfOtherAreasEmpty()
    {
        string[] names = ["products", "customers", "lowStockVariants", "activeDiscounts"];

        var restrictedResult = await RunStoreOverviewAsync(MerchelloPermissions.Settings.Read);
        restrictedResult.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Discounts.Read);
        var restricted = restrictedResult.GetProperty("counts");
        names.ShouldAllBe(name => restricted.GetProperty(name).ValueKind == JsonValueKind.Null);
        restricted.GetProperty("warehouses").GetInt32().ShouldBe(0);

        var withCustomersResult = await RunStoreOverviewAsync(MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Read);
        withCustomersResult.GetProperty("withheld").GetString()!.ShouldNotContain(MerchelloPermissions.Customers.Read);
        var withCustomers = withCustomersResult.GetProperty("counts");
        withCustomers.GetProperty("customers").GetInt32().ShouldBe(15);
        withCustomers.GetProperty("products").ValueKind.ShouldBe(JsonValueKind.Null);

        var reportsResult = await RunStoreOverviewAsync(MerchelloPermissions.Reports.Read);
        reportsResult.GetProperty("withheld").ValueKind.ShouldBe(JsonValueKind.Null);
        var reports = reportsResult.GetProperty("counts");
        names.Select(name => reports.GetProperty(name).GetInt32()).ShouldBe([42, 15, 0, 3]);
    }

    private async Task<JsonElement> RunStoreOverviewAsync(params string[] permissions)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new StoreConfigurationDto());
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings());
        var products = new Mock<IProductService>();
        products.Setup(s => s.GetProductCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(42);
        var customers = new Mock<ICustomerService>();
        customers.Setup(s => s.GetCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(15);
        var warehouses = new Mock<IWarehouseService>();
        warehouses.Setup(s => s.GetWarehouses(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        warehouses.Setup(s => s.GetLowStockProducts(null, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var discounts = new Mock<IDiscountService>();
        discounts.Setup(s => s.QueryAsync(It.IsAny<DiscountQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Discount>([], 3, 1, 1));

        return await RunAsync(
            sf => new GetStoreOverviewTool(sf),
            new StoreScopedToolArgs(),
            services =>
            {
                services.AddScoped(_ => settings.Object);
                services.AddScoped(_ => products.Object);
                services.AddScoped(_ => customers.Object);
                services.AddScoped(_ => warehouses.Object);
                services.AddScoped(_ => discounts.Object);
            },
            permissions);
    }

    private Task<JsonElement> RunAsync(Func<IServiceScopeFactory, IAITool> createTool, object args, params string[] permissions) =>
        RunAsync(
            createTool,
            args,
            services =>
            {
                services.AddScoped(_ => fixture.GetService<IInvoiceService>());
                services.AddScoped(_ => fixture.GetService<IPaymentService>());
                services.AddScoped(_ => fixture.GetService<ICustomerService>());
            },
            permissions);

    private static async Task<JsonElement> RunAsync(
        Func<IServiceScopeFactory, IAITool> createTool,
        object args,
        Action<IServiceCollection> register,
        params string[] permissions)
    {
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns<string>(permissions.Contains);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        register(services);
        await using var provider = services.BuildServiceProvider();
        var tool = createTool(provider.GetRequiredService<IServiceScopeFactory>());
        return JsonSerializer.SerializeToElement(await tool.ExecuteAsync(args, CancellationToken.None));
    }
}
