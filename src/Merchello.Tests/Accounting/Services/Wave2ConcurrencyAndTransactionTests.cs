using System.Collections.Concurrent;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Wave 2 regression tests covering:
/// - FIN-02: Atomic discount usage enforcement under concurrent checkout (TotalUsageLimit &amp; PerCustomerUsageLimit)
/// - ASYNC-01: Stock reservation serialization, zero notifications on failed checkouts, and multi-line / edit rollback
/// - ASYNC-03: Concurrent invoice number allocation without UNIQUE constraint failures on SQLite
/// </summary>
[Collection("Integration Tests")]
public class Wave2ConcurrencyAndTransactionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceEditService _invoiceEditService;
    private readonly IShippingService _shippingService;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutDiscountService _checkoutDiscountService;
    private readonly IDiscountService _discountService;

    public Wave2ConcurrencyAndTransactionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _invoiceEditService = fixture.GetService<IInvoiceEditService>();
        _shippingService = fixture.GetService<IShippingService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutDiscountService = fixture.GetService<ICheckoutDiscountService>();
        _discountService = fixture.GetService<IDiscountService>();
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_ConcurrentSingleUseCoupon_TotalUsageLimitOne_CreatesExactlyOneInvoice()
    {
        // Arrange
        var (warehouse, _, product) = await SeedProductAsync(stock: 50, price: 40m);

        var discountResult = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Single Use Total Limit",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "ONCEONLY",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            TotalUsageLimit = 1
        });
        discountResult.Success.ShouldBeTrue();
        var discount = discountResult.ResultObject!;

        const int concurrency = 5;
        var attempts = new List<(Basket Basket, CheckoutSession Session)>(concurrency);
        for (var i = 0; i < concurrency; i++)
        {
            var email = $"total-limit-{i}@example.com";
            var (basket, session) = await PrepareCheckoutAsync(
                email,
                discountCode: "ONCEONLY",
                items: (product, 1));
            attempts.Add((basket, session));
        }

        // Act - Fire all 5 checkouts simultaneously
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = attempts.Select(attempt => Task.Run(async () =>
        {
            await startGate.Task;
            using var scope = _fixture.CreateScope();
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            return await invoiceService.CreateOrderFromBasketAsync(attempt.Basket, attempt.Session);
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert - Exactly one invoice succeeds; all others fail cleanly with a CrudResult error
        results.Count(r => r.Success && r.ResultObject != null).ShouldBe(1);
        var failures = results.Where(r => !r.Success).ToList();
        failures.Count.ShouldBe(concurrency - 1);
        failures.All(f => f.Messages.Any()).ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedInvoices = await _fixture.DbContext.Invoices.AsNoTracking().ToListAsync();
        persistedInvoices.Count.ShouldBe(1);

        var usageCount = await _fixture.DbContext.DiscountUsages
            .AsNoTracking()
            .CountAsync(u => u.DiscountId == discount.Id);
        usageCount.ShouldBe(1);

        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(1);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_ConcurrentSingleUsePerCustomerCoupon_CreatesExactlyOneInvoice()
    {
        // Arrange
        var (warehouse, _, product) = await SeedProductAsync(stock: 50, price: 40m);

        var discountResult = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Single Use Per Customer",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "ONEPERCUST",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            TotalUsageLimit = 10,
            PerCustomerUsageLimit = 1
        });
        discountResult.Success.ShouldBeTrue();
        var discount = discountResult.ResultObject!;

        const int concurrency = 5;
        const string sharedCustomerEmail = "same-customer@example.com";
        var attempts = new List<(Basket Basket, CheckoutSession Session)>(concurrency);
        for (var i = 0; i < concurrency; i++)
        {
            var (basket, session) = await PrepareCheckoutAsync(
                sharedCustomerEmail,
                discountCode: "ONEPERCUST",
                items: (product, 1));
            attempts.Add((basket, session));
        }

        // Act
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = attempts.Select(attempt => Task.Run(async () =>
        {
            await startGate.Task;
            using var scope = _fixture.CreateScope();
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            return await invoiceService.CreateOrderFromBasketAsync(attempt.Basket, attempt.Session);
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert - Exactly one invoice succeeds for this customer; all others fail cleanly
        results.Count(r => r.Success && r.ResultObject != null).ShouldBe(1);
        var failures = results.Where(r => !r.Success).ToList();
        failures.Count.ShouldBe(concurrency - 1);
        failures.All(f => f.Messages.Any()).ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedInvoices = await _fixture.DbContext.Invoices.AsNoTracking().ToListAsync();
        persistedInvoices.Count.ShouldBe(1);

        var usageCount = await _fixture.DbContext.DiscountUsages
            .AsNoTracking()
            .CountAsync(u => u.DiscountId == discount.Id);
        usageCount.ShouldBe(1);

        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(1);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_ConcurrentLastUnitInStock_CreatesExactlyOneInvoiceAndSingleStockNotification()
    {
        // Arrange - Only 1 unit in stock
        var (warehouse, _, product) = await SeedProductAsync(stock: 1, price: 30m);

        const int concurrency = 5;
        var attempts = new List<(Basket Basket, CheckoutSession Session)>(concurrency);
        for (var i = 0; i < concurrency; i++)
        {
            var (basket, session) = await PrepareCheckoutAsync(
                $"stock-race-{i}@example.com",
                discountCode: null,
                items: (product, 1));
            attempts.Add((basket, session));
        }

        var spyPublisher = new CapturingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());

        // Act - Fire all 5 checkouts simultaneously using real InventoryService wired to spy publisher
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = attempts.Select(attempt => Task.Run(async () =>
        {
            await startGate.Task;
            using var scope = _fixture.CreateScope();
            var sp = scope.ServiceProvider;
            var inventoryService = new InventoryService(
                sp.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                spyPublisher,
                sp.GetRequiredService<IProductService>(),
                sp.GetRequiredService<ILogger<InventoryService>>(),
                sp.GetService<IMerchelloStoreSettingsService>());
            var invoiceService = ActivatorUtilities.CreateInstance<InvoiceService>(sp, inventoryService);
            return await invoiceService.CreateOrderFromBasketAsync(attempt.Basket, attempt.Session);
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert - Exactly 1 checkout succeeds, ReservedStock == 1, Stock == 1, and exactly 1 StockReservedNotification fired
        results.Count(r => r.Success && r.ResultObject != null).ShouldBe(1);
        results.Count(r => !r.Success).ShouldBe(concurrency - 1);

        _fixture.DbContext.ChangeTracker.Clear();
        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.Stock.ShouldBe(1);
        pw.ReservedStock.ShouldBe(1);

        var persistedInvoices = await _fixture.DbContext.Invoices.AsNoTracking().ToListAsync();
        persistedInvoices.Count.ShouldBe(1);

        // Zero StockReservedNotification fired for any of the 4 failed checkouts
        spyPublisher.StockReservedNotifications.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_MultiLineBasketSecondLineOutOfStock_RollsBackFirstLineReservation()
    {
        // Arrange - Line 1 has 5 in stock; Line 2 has 1 in stock, basket requests 2 of Line 2
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = CreateUkWarehouseWithShipping(dataBuilder, out _);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);

        var rootA = dataBuilder.CreateProductRoot("Product A", taxGroup);
        var productA = dataBuilder.CreateProduct("Variant A", rootA, price: 20m);
        productA.Sku = "SKU-A";
        dataBuilder.AddWarehouseToProductRoot(rootA, warehouse);
        dataBuilder.CreateProductWarehouse(productA, warehouse, stock: 5, trackStock: true);

        var rootB = dataBuilder.CreateProductRoot("Product B", taxGroup);
        var productB = dataBuilder.CreateProduct("Variant B", rootB, price: 30m);
        productB.Sku = "SKU-B";
        dataBuilder.AddWarehouseToProductRoot(rootB, warehouse);
        dataBuilder.CreateProductWarehouse(productB, warehouse, stock: 1, trackStock: true);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var (basket, session) = await PrepareCheckoutAsync(
            "multiline-rollback@example.com",
            discountCode: null,
            items: [(productA, 2), (productB, 2)]);

        // Act
        var result = await _invoiceService.CreateOrderFromBasketAsync(basket, session);

        // Assert - Order creation failed and Line 1's pre-scope reservation was fully rolled back
        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull();

        _fixture.DbContext.ChangeTracker.Clear();
        var pwA = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == productA.Id && x.WarehouseId == warehouse.Id);
        var pwB = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == productB.Id && x.WarehouseId == warehouse.Id);

        pwA.ReservedStock.ShouldBe(0);
        pwB.ReservedStock.ShouldBe(0);

        var invoiceCount = await _fixture.DbContext.Invoices.AsNoTracking().CountAsync();
        invoiceCount.ShouldBe(0);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_FiveParallelOrdersOnSqlite_AllSucceedWithDistinctSequentialInvoiceNumbers()
    {
        // Arrange
        var (_, _, product) = await SeedProductAsync(stock: 100, price: 25m);

        const int concurrency = 5;
        var attempts = new List<(Basket Basket, CheckoutSession Session)>(concurrency);
        for (var i = 0; i < concurrency; i++)
        {
            var (basket, session) = await PrepareCheckoutAsync(
                $"parallel-inv-{i}@example.com",
                discountCode: null,
                items: (product, 1));
            attempts.Add((basket, session));
        }

        // Act
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = attempts.Select(attempt => Task.Run(async () =>
        {
            await startGate.Task;
            using var scope = _fixture.CreateScope();
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            return await invoiceService.CreateOrderFromBasketAsync(attempt.Basket, attempt.Session);
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert
        results.All(r => r.Success && r.ResultObject != null).ShouldBeTrue(
            string.Join(" | ", results.Where(r => !r.Success).SelectMany(r => r.Messages.Select(m => m.Message))));

        var invoiceNumbers = results
            .Select(r => r.ResultObject!.InvoiceNumber)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        invoiceNumbers.Distinct(StringComparer.Ordinal).Count().ShouldBe(concurrency);
        AssertSequentialInvoiceNumbers(invoiceNumbers);
    }

    [Fact]
    public async Task CreateManualOrderAsync_FiveParallelManualOrdersOnSqlite_AllSucceedWithDistinctSequentialInvoiceNumbers()
    {
        // Arrange
        var (warehouse, shippingOption, _) = await SeedProductAsync(stock: 10, price: 15m);

        const int concurrency = 5;
        var requests = Enumerable.Range(0, concurrency).Select(i => new CreateManualOrderDto
        {
            BillingAddress = new AddressDto
            {
                Name = $"Manual Customer {i}",
                Email = $"manual-{i}@example.com",
                AddressOne = "10 High Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB",
                Country = "United Kingdom"
            },
            CustomItems =
            [
                new AddCustomItemDto
                {
                    Name = $"Custom Service {i}",
                    Sku = $"MANUAL-{i}",
                    Price = 50m,
                    Cost = 10m,
                    Quantity = 1,
                    IsPhysicalProduct = true,
                    WarehouseId = warehouse.Id,
                    ShippingOptionId = shippingOption.Id
                }
            ]
        }).ToList();

        // Act
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = requests.Select(req => Task.Run(async () =>
        {
            await startGate.Task;
            using var scope = _fixture.CreateScope();
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            return await invoiceService.CreateManualOrderAsync(req, authorId: null, authorName: "TestAdmin");
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert
        results.All(r => r.Success && r.Data != null).ShouldBeTrue(
            string.Join(" | ", results.Where(r => !r.Success).Select(r => r.ErrorMessage)));

        var invoiceNumbers = results
            .Select(r => r.Data!.InvoiceNumber!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        invoiceNumbers.Distinct(StringComparer.Ordinal).Count().ShouldBe(concurrency);
        AssertSequentialInvoiceNumbers(invoiceNumbers);
    }

    [Fact]
    public async Task EditInvoiceAsync_WhenWriteScopeFails_CompensatesPreScopeStockReservation()
    {
        // Arrange - Create an unpaid invoice with 1 unit reserved out of 5 in stock
        var (warehouse, _, product) = await SeedProductAsync(stock: 5, price: 25m);
        var (basket, session) = await PrepareCheckoutAsync(
            "edit-rollback@example.com",
            discountCode: null,
            items: (product, 1));

        var createResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);
        createResult.Success.ShouldBeTrue();
        var invoice = createResult.ResultObject!;
        var lineItemId = invoice.Orders!.Single().LineItems!.First(li => li.ProductId == product.Id).Id;

        // Act - Request quantity increase (+2 units) alongside an invalid discount code so the write scope fails
        var editResult = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            AuthorName = "TestAdmin",
            Request = new EditInvoiceDto
            {
                LineItems =
                [
                    new EditLineItemDto
                    {
                        Id = lineItemId,
                        Quantity = 3
                    }
                ],
                OrderDiscountCodes = ["DEFINITELY_INVALID_COUPON_CODE"]
            }
        });

        // Assert - Edit failed and the pre-scope +2 reservation was rolled back so ReservedStock stays 1
        editResult.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(1);
    }

    private async Task<(Warehouse Warehouse, ShippingOption ShippingOption, Product Product)> SeedProductAsync(
        int stock,
        decimal price)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = CreateUkWarehouseWithShipping(dataBuilder, out var shippingOption);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Concurrency Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Concurrency Widget Standard", productRoot, price: price);
        product.Sku = $"WIDGET-{Guid.NewGuid():N}"[..16];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: true);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (warehouse, shippingOption, product);
    }

    private static Warehouse CreateUkWarehouseWithShipping(TestDataBuilder dataBuilder, out ShippingOption shippingOption)
    {
        var warehouse = dataBuilder.CreateWarehouse("UK Warehouse", "GB");
        shippingOption = dataBuilder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 5.00m);
        shippingOption.SetShippingCosts(
        [
            new ShippingCost
            {
                ShippingOptionId = shippingOption.Id,
                CountryCode = "GB",
                Cost = 5.00m
            }
        ]);

        var regions = warehouse.ServiceRegions;
        regions.Add(new WarehouseServiceRegion
        {
            CountryCode = "GB",
            IsExcluded = false
        });
        warehouse.SetServiceRegions(regions);
        warehouse.ShippingOptions.Add(shippingOption);
        return warehouse;
    }

    private async Task<(Basket Basket, CheckoutSession Session)> PrepareCheckoutAsync(
        string email,
        string? discountCode,
        params (Product Product, int Quantity)[] items)
    {
        var basket = _checkoutService.CreateBasket("GBP");
        foreach (var (product, quantity) in items)
        {
            var lineItem = _checkoutService.CreateLineItem(product, quantity);
            await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
        }

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB"
        });

        var billingAddress = _fixture.CreateDataBuilder().CreateTestAddress(email: email, countryCode: "GB");
        var shippingAddress = _fixture.CreateDataBuilder().CreateTestAddress(email: email, countryCode: "GB");
        basket.BillingAddress = billingAddress;
        basket.ShippingAddress = shippingAddress;

        if (!string.IsNullOrWhiteSpace(discountCode))
        {
            var applyResult = await _checkoutDiscountService.ApplyDiscountCodeAsync(basket, discountCode, "GB");
            applyResult.Success.ShouldBeTrue(
                string.Join(" | ", applyResult.Messages.Select(m => m.Message)));
        }

        var shippingResult = await _shippingService.GetShippingOptionsForBasket(
            new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = shippingAddress
            });

        var selections = new Dictionary<Guid, string>();
        foreach (var group in shippingResult.WarehouseGroups)
        {
            var option = group.AvailableShippingOptions.First();
            selections[group.GroupId] = SelectionKeyExtensions.ForShippingOption(option.ShippingOptionId);
        }

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress,
            SelectedShippingOptions = selections
        };

        return (basket, session);
    }

    private static void AssertSequentialInvoiceNumbers(List<string> invoiceNumbers)
    {
        var parsedSuffixes = invoiceNumbers
            .Select(n =>
            {
                var dashIndex = n.LastIndexOf('-');
                dashIndex.ShouldBeGreaterThan(-1, $"Unexpected invoice number format: {n}");
                return int.Parse(n[(dashIndex + 1)..]);
            })
            .OrderBy(x => x)
            .ToList();

        for (var i = 1; i < parsedSuffixes.Count; i++)
        {
            parsedSuffixes[i].ShouldBe(parsedSuffixes[i - 1] + 1);
        }
    }

    private sealed class CapturingNotificationPublisher(IMerchelloNotificationPublisher inner) : IMerchelloNotificationPublisher
    {
        public ConcurrentBag<StockReservedNotification> StockReservedNotifications { get; } = [];

        public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            if (notification is StockReservedNotification reserved)
            {
                StockReservedNotifications.Add(reserved);
            }

            return inner.PublishAsync(notification, cancellationToken);
        }

        public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification
            => inner.PublishCancelableAsync(notification, cancellationToken);
    }
}
