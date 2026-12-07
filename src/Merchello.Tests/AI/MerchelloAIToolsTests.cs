using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.AI.Tools.Scopes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.AI.Core.Tools;
using Umbraco.AI.Core.Tools.Scopes;
using Xunit;

namespace Merchello.Tests.AI;

public class MerchelloAIToolsTests
{
    private static IMerchelloAIToolAuthorizer CreateAuthorizer(bool allowed)
    {
        var mock = new Mock<IMerchelloAIToolAuthorizer>();
        mock.Setup(a => a.CanAccessMerchello()).Returns(allowed);
        mock.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(allowed);
        return mock.Object;
    }

    private static (ServiceProvider Provider, IServiceScopeFactory ScopeFactory) CreateScopeFactory(
        bool allowed,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CreateAuthorizer(allowed));
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        return (provider, provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static JsonElement SerializeResult(object result)
        => JsonSerializer.SerializeToElement(result);

    [Fact]
    public void AllToolsAndAdapters_CanBeConstructedAsSingletons_WithValidateScopesEnabled()
    {
        var services = new ServiceCollection();

        // Register all Merchello services and authorizer with their real production Scoped lifetime
        services.AddScoped(_ => CreateAuthorizer(true));
        services.AddScoped(_ => new Mock<IMerchelloStoreSettingsService>().Object);
        services.AddScoped(_ => new Mock<IProductService>().Object);
        services.AddScoped(_ => new Mock<IProductTypeService>().Object);
        services.AddScoped(_ => new Mock<ICustomerService>().Object);
        services.AddScoped(_ => new Mock<IWarehouseService>().Object);
        services.AddScoped(_ => new Mock<IDiscountService>().Object);
        services.AddScoped(_ => new Mock<IReportingService>().Object);
        services.AddScoped(_ => new Mock<IInvoiceService>().Object);
        services.AddScoped(_ => new Mock<IPaymentService>().Object);
        services.AddScoped(_ => new Mock<IAbandonedCheckoutService>().Object);
        services.AddSingleton(Options.Create(new MerchelloSettings()));

        // Discover every IAITool and IAIEntityAdapter in Merchello.AI and register as Singleton
        // (matching Umbraco.AI's WeightedCollectionBuilderBase lifetime).
        var aiAssembly = typeof(GetStoreOverviewTool).Assembly;
        var toolTypes = aiAssembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAITool).IsAssignableFrom(t))
            .ToList();
        var adapterTypes = aiAssembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAIEntityAdapter).IsAssignableFrom(t))
            .ToList();

        toolTypes.Count.ShouldBe(11);
        adapterTypes.Count.ShouldBe(6);

        foreach (var type in toolTypes.Concat(adapterTypes))
        {
            services.AddSingleton(type);
        }

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        foreach (var type in toolTypes.Concat(adapterTypes))
        {
            provider.GetRequiredService(type).ShouldNotBeNull();
        }
    }

    [Fact]
    public void ToolScopes_HaveExpectedIdsNonDestructiveAndGlobalAvailability()
    {
        IAIToolScope[] scopes =
        [
            new MerchelloCatalogReadScope(),
            new MerchelloOrdersReadScope(),
            new MerchelloCustomersReadScope(),
            new MerchelloAnalyticsReadScope(),
            new MerchelloDiscountsReadScope()
        ];

        scopes.Select(s => s.Id).ShouldBe(
        [
            MerchelloAIConstants.ToolScopes.CatalogRead,
            MerchelloAIConstants.ToolScopes.OrdersRead,
            MerchelloAIConstants.ToolScopes.CustomersRead,
            MerchelloAIConstants.ToolScopes.AnalyticsRead,
            MerchelloAIConstants.ToolScopes.DiscountsRead
        ]);

        foreach (var scope in scopes)
        {
            scope.Domain.ShouldBe(MerchelloAIConstants.ToolDomain);
            scope.IsDestructive.ShouldBeFalse();
            scope.ForEntityTypes.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AllTools_DenyAccessAndSkipServices_WhenUserIsUnauthorized()
    {
        var storeSettings = new Mock<IMerchelloStoreSettingsService>(MockBehavior.Strict);
        var products = new Mock<IProductService>(MockBehavior.Strict);
        var customers = new Mock<ICustomerService>(MockBehavior.Strict);
        var warehouses = new Mock<IWarehouseService>(MockBehavior.Strict);
        var discounts = new Mock<IDiscountService>(MockBehavior.Strict);
        var reporting = new Mock<IReportingService>(MockBehavior.Strict);
        var invoices = new Mock<IInvoiceService>(MockBehavior.Strict);
        var payments = new Mock<IPaymentService>(MockBehavior.Strict);
        var abandoned = new Mock<IAbandonedCheckoutService>(MockBehavior.Strict);

        var (provider, scopeFactory) = CreateScopeFactory(false, services =>
        {
            services.AddScoped(_ => storeSettings.Object);
            services.AddScoped(_ => products.Object);
            services.AddScoped(_ => customers.Object);
            services.AddScoped(_ => warehouses.Object);
            services.AddScoped(_ => discounts.Object);
            services.AddScoped(_ => reporting.Object);
            services.AddScoped(_ => invoices.Object);
            services.AddScoped(_ => payments.Object);
            services.AddScoped(_ => abandoned.Object);
        });
        await using var _ = provider;

        (IAITool Tool, object? Args)[] invocations =
        [
            (new GetStoreOverviewTool(scopeFactory), null),
            (new GetSalesAnalyticsTool(scopeFactory), new GetSalesAnalyticsArgs()),
            (new SearchProductsTool(scopeFactory), new SearchProductsArgs()),
            (new GetProductTool(scopeFactory), new GetProductArgs(Guid.NewGuid())),
            (new GetStockAlertsTool(scopeFactory), new GetStockAlertsArgs()),
            (new SearchOrdersTool(scopeFactory), new SearchOrdersArgs()),
            (new GetOrderTool(scopeFactory), new GetOrderArgs(Guid.NewGuid())),
            (new SearchCustomersTool(scopeFactory), new SearchCustomersArgs()),
            (new GetCustomerTool(scopeFactory), new GetCustomerArgs(Email: "a@b.com")),
            (new GetDiscountsTool(scopeFactory), new GetDiscountsArgs()),
            (new GetAbandonedCheckoutsTool(scopeFactory), new GetAbandonedCheckoutsArgs())
        ];

        foreach (var (tool, args) in invocations)
        {
            tool.IsDestructive.ShouldBeFalse();
            var rawResult = await tool.ExecuteAsync(args, CancellationToken.None);
            var json = SerializeResult(rawResult);
            var error = json.GetProperty("error").GetString();
            error.ShouldNotBeNull();
            error.ShouldContain("Unauthorized");
        }
    }

    [Fact]
    public async Task GetStoreOverviewTool_ReturnsStoreMetricsSnapshot()
    {
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto
            {
                Store = new StoreConfigurationStorePanelDto
                {
                    Name = "Merchello Demo",
                    DisplayPricesIncTax = true,
                    LowStockThreshold = 5
                }
            });
        storeSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "GBP", DefaultShippingCountry = "GB" }
            });

        var products = new Mock<IProductService>();
        products.Setup(s => s.GetProductCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(42);

        var customers = new Mock<ICustomerService>();
        customers.Setup(s => s.GetCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(15);

        var warehouses = new Mock<IWarehouseService>();
        warehouses.Setup(s => s.GetWarehouses(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Warehouse { Id = Guid.NewGuid(), Name = "UK Main", Code = "UK-1" }]);
        warehouses.Setup(s => s.GetLowStockProducts(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WarehouseInventoryItem { ProductId = Guid.NewGuid(), Stock = 2, TrackStock = true, ReorderPoint = 5 }]);

        var discounts = new Mock<IDiscountService>();
        discounts.Setup(s => s.QueryAsync(It.IsAny<DiscountQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Discount>([], 3, 1, 1));

        var (provider, scopeFactory) = CreateScopeFactory(true, services =>
        {
            services.AddScoped(_ => storeSettings.Object);
            services.AddScoped(_ => products.Object);
            services.AddScoped(_ => customers.Object);
            services.AddScoped(_ => warehouses.Object);
            services.AddScoped(_ => discounts.Object);
        });
        await using var _ = provider;

        IAITool tool = new GetStoreOverviewTool(scopeFactory);

        var json = SerializeResult(await tool.ExecuteAsync(null, CancellationToken.None));

        json.GetProperty("storeName").GetString().ShouldBe("Merchello Demo");
        json.GetProperty("storeCurrencyCode").GetString().ShouldBe("GBP");
        json.GetProperty("counts").GetProperty("products").GetInt32().ShouldBe(42);
        json.GetProperty("counts").GetProperty("customers").GetInt32().ShouldBe(15);
        json.GetProperty("counts").GetProperty("lowStockVariants").GetInt32().ShouldBe(1);
        json.GetProperty("counts").GetProperty("activeDiscounts").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task SearchProductsTool_ClampsPageSizeAndValidatesFilters()
    {
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD", LowStockThreshold = 8 }
            });

        ProductQueryParameters? captured = null;
        var products = new Mock<IProductService>();
        products.Setup(s => s.QueryProductsSummary(It.IsAny<ProductQueryParameters>(), It.IsAny<CancellationToken>()))
            .Callback<ProductQueryParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new PaginatedList<ProductListItemDto>(
                [new ProductListItemDto { ProductRootId = Guid.NewGuid(), RootName = "Chair", Sku = "CHR-1", Price = 199m }],
                1,
                1,
                50));

        var (provider, scopeFactory) = CreateScopeFactory(true, services =>
        {
            services.AddScoped(_ => products.Object);
            services.AddScoped(_ => storeSettings.Object);
        });
        await using var _ = provider;

        IAITool tool = new SearchProductsTool(scopeFactory);

        var badJson = SerializeResult(await tool.ExecuteAsync(new SearchProductsArgs(StockStatus: "Bogus"), CancellationToken.None));
        var badError = badJson.GetProperty("error").GetString();
        badError.ShouldNotBeNull();
        badError.ShouldContain("Invalid stockStatus");

        var okJson = SerializeResult(await tool.ExecuteAsync(
            new SearchProductsArgs(Search: "Chair", StockStatus: "LowStock", PageSize: 500),
            CancellationToken.None));

        captured.ShouldNotBeNull();
        captured.AmountPerPage.ShouldBe(50);
        captured.StockStatusFilter.ShouldBe(ProductStockStatusFilter.LowStock);
        captured.LowStockThreshold.ShouldBe(8);
        okJson.GetProperty("totalItems").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task GetSalesAnalyticsTool_RejectsInvalidDatesAndReturnsBreakdown()
    {
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "EUR" }
            });

        var reporting = new Mock<IReportingService>();
        reporting.Setup(r => r.GetAnalyticsSummaryAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalyticsSummaryDto(5000m, 12.5m, 34m, 2m, 40, 10m, 45, 8m, [], [], [], []));
        reporting.Setup(r => r.GetSalesBreakdownAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesBreakdownDto(5000m, 0m, 250m, 0m, 100m, 0m, 4650m, 0m, 300m, 0m, 0m, 0m, 800m, 0m, 5750m, 0m, 2000m, 0m, 2650m, 0m, 57m, 0m));

        var (provider, scopeFactory) = CreateScopeFactory(true, services =>
        {
            services.AddScoped(_ => reporting.Object);
            services.AddScoped(_ => storeSettings.Object);
        });
        await using var _ = provider;

        IAITool tool = new GetSalesAnalyticsTool(scopeFactory);

        var invalid = SerializeResult(await tool.ExecuteAsync(
            new GetSalesAnalyticsArgs(StartDate: "2026-05-10", EndDate: "2026-05-01"),
            CancellationToken.None));
        var invalidError = invalid.GetProperty("error").GetString();
        invalidError.ShouldNotBeNull();
        invalidError.ShouldContain("startDate");

        var valid = SerializeResult(await tool.ExecuteAsync(
            new GetSalesAnalyticsArgs(StartDate: "2026-05-01", EndDate: "2026-05-10"),
            CancellationToken.None));

        valid.GetProperty("currencyCode").GetString().ShouldBe("EUR");
        valid.GetProperty("summary").GetProperty("grossSales").GetDecimal().ShouldBe(5000m);
        valid.GetProperty("breakdown").GetProperty("netSales").GetDecimal().ShouldBe(4650m);
    }

    [Fact]
    public async Task SearchOrdersAndGetOrderTools_UsePaymentServiceAsSingleSourceOfTruth()
    {
        var invoiceId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-2026-01",
            CurrencyCode = "GBP",
            StoreCurrencyCode = "GBP",
            Total = 150m,
            BillingAddress = new Address { Name = "Ada Lovelace", Email = "ada@example.com", Country = "UK", CountryCode = "GB" },
            Orders = [new Order { Status = OrderStatus.Shipped }]
        };

        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.QueryInvoices(It.IsAny<InvoiceQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Invoice>([invoice], 1, 1, 20));
        invoices.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Paid,
                StatusDisplay = "Paid",
                TotalPaid = 150m,
                BalanceDue = 0m
            });

        var (provider, scopeFactory) = CreateScopeFactory(true, services =>
        {
            services.AddScoped(_ => invoices.Object);
            services.AddScoped(_ => payments.Object);
        });
        await using var _ = provider;

        IAITool searchTool = new SearchOrdersTool(scopeFactory);
        var searchJson = SerializeResult(await searchTool.ExecuteAsync(new SearchOrdersArgs(Search: "INV-2026"), CancellationToken.None));
        searchJson.GetProperty("items")[0].GetProperty("paymentStatus").GetString().ShouldBe("Paid");

        IAITool getTool = new GetOrderTool(scopeFactory);
        var detailJson = SerializeResult(await getTool.ExecuteAsync(new GetOrderArgs(invoiceId), CancellationToken.None));
        detailJson.GetProperty("invoiceNumber").GetString().ShouldBe("INV-2026-01");
        detailJson.GetProperty("payment").GetProperty("status").GetString().ShouldBe("Paid");

        payments.Verify(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CustomerDiscountAndAbandonedTools_ReturnExpectedPayloads()
    {
        var customerId = Guid.NewGuid();
        var customers = new Mock<ICustomerService>();
        customers.Setup(s => s.GetPagedAsync(It.IsAny<CustomerQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerPageDto
            {
                Page = 1,
                TotalPages = 1,
                TotalItems = 1,
                Items = [new CustomerListItemDto { Id = customerId, Email = "ada@example.com", FirstName = "Ada", OrderCount = 4 }]
            });
        customers.Setup(s => s.GetByEmailAsync("ada@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, Email = "ada@example.com", FirstName = "Ada" });

        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.QueryInvoices(It.IsAny<InvoiceQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Invoice>([], 0, 1, 10));

        var payments = new Mock<IPaymentService>();

        var discounts = new Mock<IDiscountService>();
        discounts.Setup(d => d.QueryAsync(It.IsAny<DiscountQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Discount>(
                [new Discount { Name = "WELCOME10", Code = "WELCOME10", Status = DiscountStatus.Active, Value = 10m }],
                1,
                1,
                20));

        var abandoned = new Mock<IAbandonedCheckoutService>();
        abandoned.Setup(a => a.GetPagedAsync(It.IsAny<AbandonedCheckoutQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AbandonedCheckoutPageDto
            {
                CurrentPage = 1,
                TotalPages = 1,
                TotalItems = 1,
                Items = [new AbandonedCheckoutListItemDto { Id = Guid.NewGuid(), CustomerEmail = "cart@example.com", BasketTotal = 85m, StatusDisplay = "Abandoned" }]
            });

        var (provider, scopeFactory) = CreateScopeFactory(true, services =>
        {
            services.AddScoped(_ => customers.Object);
            services.AddScoped(_ => invoices.Object);
            services.AddScoped(_ => payments.Object);
            services.AddScoped(_ => discounts.Object);
            services.AddScoped(_ => abandoned.Object);
        });
        await using var _ = provider;

        IAITool searchCustomers = new SearchCustomersTool(scopeFactory);
        var custListJson = SerializeResult(await searchCustomers.ExecuteAsync(new SearchCustomersArgs(Search: "ada"), CancellationToken.None));
        custListJson.GetProperty("items")[0].GetProperty("email").GetString().ShouldBe("ada@example.com");

        IAITool getCustomer = new GetCustomerTool(scopeFactory);
        var custJson = SerializeResult(await getCustomer.ExecuteAsync(new GetCustomerArgs(Email: "ada@example.com"), CancellationToken.None));
        custJson.GetProperty("email").GetString().ShouldBe("ada@example.com");

        IAITool discountsTool = new GetDiscountsTool(scopeFactory);
        var discountsJson = SerializeResult(await discountsTool.ExecuteAsync(new GetDiscountsArgs(Status: "Active"), CancellationToken.None));
        discountsJson.GetProperty("items")[0].GetProperty("code").GetString().ShouldBe("WELCOME10");

        IAITool abandonedTool = new GetAbandonedCheckoutsTool(scopeFactory);
        var abandonedJson = SerializeResult(await abandonedTool.ExecuteAsync(new GetAbandonedCheckoutsArgs(Status: "Abandoned"), CancellationToken.None));
        abandonedJson.GetProperty("items")[0].GetProperty("customerEmail").GetString().ShouldBe("cart@example.com");
    }

    [Fact]
    public async Task GranularPermissions_DenyUnauthorizedTool_AndOmitRecentOrdersOnCustomerTool()
    {
        var customerId = Guid.NewGuid();
        var customers = new Mock<ICustomerService>();
        customers.Setup(s => s.GetByEmailAsync("ada@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, Email = "ada@example.com", FirstName = "Ada" });

        var invoices = new Mock<IInvoiceService>();

        // User has Merchello section + Customers.Read ONLY (no Orders.Read, no Catalog.Read)
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(false);
        authorizer.Setup(a => a.HasPermission(Merchello.Core.Authorization.MerchelloPermissions.Customers.Read)).Returns(true);

        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        services.AddScoped(_ => customers.Object);
        services.AddScoped(_ => invoices.Object);
        services.AddScoped(_ => new Mock<IPaymentService>().Object);
        services.AddScoped(_ => new Mock<IProductService>().Object);

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        // SearchProductsTool must be denied without Catalog.Read
        IAITool searchProducts = new SearchProductsTool(scopeFactory);
        var deniedJson = SerializeResult(await searchProducts.ExecuteAsync(new SearchProductsArgs("shirt"), CancellationToken.None));
        deniedJson.GetProperty("error").GetString().ShouldNotBeNullOrWhiteSpace();

        // GetCustomerTool succeeds with Customers.Read, but omits recentOrders and never queries invoices without Orders.Read
        IAITool getCustomer = new GetCustomerTool(scopeFactory);
        var custJson = SerializeResult(await getCustomer.ExecuteAsync(new GetCustomerArgs(Email: "ada@example.com"), CancellationToken.None));
        custJson.GetProperty("email").GetString().ShouldBe("ada@example.com");
        custJson.TryGetProperty("recentOrders", out var recentOrders).ShouldBeTrue();
        recentOrders.GetArrayLength().ShouldBe(0);
        invoices.Verify(i => i.QueryInvoices(It.IsAny<InvoiceQueryParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
