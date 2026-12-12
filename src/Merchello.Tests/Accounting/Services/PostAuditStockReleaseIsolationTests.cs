using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// CC-3: superseded unpaid checkout invoices are committed as cancelled before their reservations are
/// released, so that release must run on <see cref="CancellationToken.None"/> and be isolated per item.
/// The expiry job skips cancelled invoices, so anything skipped here leaks permanently.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditStockReleaseIsolationTests : IClassFixture<ServiceTestFixture>
{
    private const int QuantityA = 2;
    private const int QuantityB = 3;

    private readonly ServiceTestFixture _fixture;

    public PostAuditStockReleaseIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC3_CreateOrderFromBasket_WhenRequestAbortsDuringSupersededRelease_ReleasesEveryLineAndReturnsNewInvoice()
    {
        var seed = await SeedCheckoutAsync(stockA: 50, stockB: 50);
        var firstInvoice = await CreateFirstInvoiceAsync(seed);
        await AssertReservedAsync(seed, QuantityA, QuantityB);
        await TouchBasketAsync(seed.Basket);

        using var requestCts = new CancellationTokenSource();
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>())
        {
            BeforeCall = operation =>
            {
                if (operation == nameof(IInventoryService.ReleaseReservationAsync))
                {
                    requestCts.Cancel();
                }
            }
        };
        var service = CreateInvoiceService(inventory);

        CrudResult<Invoice>? retry = null;
        var exception = await Record.ExceptionAsync(async () =>
            retry = await service.CreateOrderFromBasketAsync(seed.Basket, seed.Session, cancellationToken: requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the new invoice is already committed, so the aborted request must not surface or skip the release");
        retry.ShouldNotBeNull();
        retry!.Success.ShouldBeTrue(string.Join("; ", retry.Messages.Select(m => m.Message)));
        retry.ResultObject.ShouldNotBeNull();
        retry.ResultObject!.Id.ShouldNotBe(firstInvoice.Id);

        (await LoadInvoiceAsync(firstInvoice.Id)).IsCancelled.ShouldBeTrue();

        // Only the live replacement invoice may still hold reservations.
        await AssertReservedAsync(seed, QuantityA, QuantityB);
        inventory.CountOf(nameof(IInventoryService.ReleaseReservationAsync)).ShouldBe(2);
        inventory.Calls
            .Where(c => c.Operation == nameof(IInventoryService.ReleaseReservationAsync))
            .ShouldAllBe(c => !c.Token.CanBeCanceled);
    }

    [Fact]
    public async Task CC3_CreateOrderFromBasket_WhenOneSupersededReleaseThrows_StillReleasesTheOtherLineAndReturnsNewInvoice()
    {
        var seed = await SeedCheckoutAsync(stockA: 50, stockB: 50);
        var firstInvoice = await CreateFirstInvoiceAsync(seed);
        await TouchBasketAsync(seed.Basket);

        var failNextRelease = true;
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>())
        {
            BeforeCall = operation =>
            {
                if (operation == nameof(IInventoryService.ReleaseReservationAsync) && failNextRelease)
                {
                    failNextRelease = false;
                    throw new InvalidOperationException("Simulated transient failure releasing the first superseded line");
                }
            }
        };
        var service = CreateInvoiceService(inventory);

        CrudResult<Invoice>? retry = null;
        var exception = await Record.ExceptionAsync(async () =>
            retry = await service.CreateOrderFromBasketAsync(seed.Basket, seed.Session));

        exception.ShouldBeNull("one failing release must not abort the remaining releases or hide the committed invoice");
        retry.ShouldNotBeNull();
        retry!.ResultObject.ShouldNotBeNull();
        retry.ResultObject!.Id.ShouldNotBe(firstInvoice.Id);

        var releaseCalls = inventory.Calls
            .Where(c => c.Operation == nameof(IInventoryService.ReleaseReservationAsync))
            .ToList();
        releaseCalls.Count.ShouldBe(2);

        // The line whose release failed keeps its superseded reservation; the other line is back to the live invoice's hold.
        var failedProductId = releaseCalls[0].ProductId;
        await AssertReservedAsync(
            seed,
            failedProductId == seed.ProductA.Id ? QuantityA * 2 : QuantityA,
            failedProductId == seed.ProductB.Id ? QuantityB * 2 : QuantityB);
    }

    [Fact]
    public async Task CC3_EarlySupersede_WhenRequestAbortsDuringRelease_ReleasesEverySupersededLine()
    {
        // Stock exactly equals the basket, so the retry can only reserve after its own stale invoice is superseded early.
        var seed = await SeedCheckoutAsync(stockA: QuantityA, stockB: QuantityB);
        var firstInvoice = await CreateFirstInvoiceAsync(seed);
        await AssertReservedAsync(seed, QuantityA, QuantityB);
        await TouchBasketAsync(seed.Basket);

        using var requestCts = new CancellationTokenSource();
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>())
        {
            BeforeCall = operation =>
            {
                if (operation == nameof(IInventoryService.ReleaseReservationAsync))
                {
                    requestCts.Cancel();
                }
            }
        };
        var service = CreateInvoiceService(inventory);

        // The request is aborted mid-flight, so the (still cancellable) re-reservation that follows may throw.
        var exception = await Record.ExceptionAsync(() =>
            service.CreateOrderFromBasketAsync(seed.Basket, seed.Session, cancellationToken: requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        (await LoadInvoiceAsync(firstInvoice.Id)).IsCancelled.ShouldBeTrue();

        // The superseded invoice is committed as cancelled: none of its reservations may be stranded.
        await AssertReservedAsync(seed, 0, 0);
        inventory.CountOf(nameof(IInventoryService.ReleaseReservationAsync)).ShouldBe(2);
        inventory.Calls
            .Where(c => c.Operation == nameof(IInventoryService.ReleaseReservationAsync))
            .ShouldAllBe(c => !c.Token.CanBeCanceled);
        exception.ShouldBeOfType<OperationCanceledException>();
    }

    private InvoiceService CreateInvoiceService(IInventoryService inventoryService) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            inventoryService,
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceService>.Instance,
            taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            taxService: _fixture.GetService<ITaxService>());

    private async Task<Invoice> CreateFirstInvoiceAsync(SeededCheckout seed)
    {
        var first = await _fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(seed.Basket, seed.Session);
        first.Success.ShouldBeTrue(string.Join("; ", first.Messages.Select(m => m.Message)));
        return first.ResultObject!;
    }

    private async Task TouchBasketAsync(Basket basket)
    {
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await _fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
    }

    private async Task<SeededCheckout> SeedCheckoutAsync(int stockA, int stockB)
    {
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("CC3 WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var rootA = builder.CreateProductRoot("CC3 Root A", taxGroup);
        var productA = builder.CreateProduct("CC3 Product A", rootA, 100m);
        var rootB = builder.CreateProductRoot("CC3 Root B", taxGroup);
        var productB = builder.CreateProduct("CC3 Product B", rootB, 50m);
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: stockA, trackStock: true);
        builder.CreateProductWarehouse(productB, warehouse, stock: stockB, trackStock: true);
        await builder.SaveChangesAsync();

        const string email = "cc3-buyer@example.com";
        var basket = checkoutService.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(productA, QuantityA), "GB");
        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(productB, QuantityB), "GB");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var init = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = email
        });
        init.Success.ShouldBeTrue(string.Join("; ", init.Messages.Select(m => m.Message)));

        var initialisedBasket = init.ResultObject!.Basket;
        var session = new CheckoutSession
        {
            BasketId = initialisedBasket.Id,
            BillingAddress = initialisedBasket.BillingAddress,
            ShippingAddress = initialisedBasket.ShippingAddress,
            SelectedShippingOptions = init.ResultObject.GroupingResult.Groups.ToDictionary(
                group => group.GroupId,
                group => group.AvailableShippingOptions.First().SelectionKey)
        };

        _fixture.DbContext.ChangeTracker.Clear();
        return new SeededCheckout(initialisedBasket, session, productA, productB, warehouse);
    }

    private async Task<Invoice> LoadInvoiceAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
    }

    private async Task AssertReservedAsync(SeededCheckout seed, int expectedReservedA, int expectedReservedB)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var rows = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .Where(pw => pw.WarehouseId == seed.Warehouse.Id)
            .ToDictionaryAsync(pw => pw.ProductId, pw => pw.ReservedStock);
        rows[seed.ProductA.Id].ShouldBe(expectedReservedA, "ReservedStock of product A");
        rows[seed.ProductB.Id].ShouldBe(expectedReservedB, "ReservedStock of product B");
    }

    private sealed record SeededCheckout(
        Basket Basket,
        CheckoutSession Session,
        Product ProductA,
        Product ProductB,
        Warehouse Warehouse);
}
