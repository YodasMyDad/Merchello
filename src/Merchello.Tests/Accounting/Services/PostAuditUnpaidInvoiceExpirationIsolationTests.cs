using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// CC-4: the unpaid-invoice expiry job commits each cancellation inside its loop, so each invoice's reserved
/// stock must be released as soon as that invoice is committed. A later failure (or job shutdown) must never
/// discard the releases of invoices that are already cancelled - the next run no longer sees them.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditUnpaidInvoiceExpirationIsolationTests : IClassFixture<ServiceTestFixture>
{
    private const int InitialStock = 20;

    private readonly ServiceTestFixture _fixture;

    public PostAuditUnpaidInvoiceExpirationIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC4_Expire_WhenOneInvoiceThrows_ReleasesAndCancelsTheOthers_AndLeavesTheFailedInvoiceForTheNextRun()
    {
        var seed = await SeedThreeStaleInvoicesAsync();
        var statusHandler = CreateStatusHandler(
            seed.Second.Invoice.Id,
            _ => Task.FromException<bool>(new InvalidOperationException("SQLite Error 5: 'database is locked'.")));
        var service = CreateService(_fixture.GetService<IInventoryService>(), statusHandler.Object);

        var expiredCount = 0;
        var exception = await Record.ExceptionAsync(async () =>
            expiredCount = await service.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(1)));

        // The first invoice was committed as cancelled before the second one failed: its stock must be back.
        (await IsCancelledAsync(seed.First.Invoice.Id)).ShouldBeTrue();
        await AssertReservedAsync(seed.First, 0);

        // The failed invoice is untouched so the next run picks it up again.
        (await IsCancelledAsync(seed.Second.Invoice.Id)).ShouldBeFalse();
        await AssertReservedAsync(seed.Second, seed.Second.Quantity);

        // One failing invoice must not abort the rest of the batch.
        exception.ShouldBeNull();
        (await IsCancelledAsync(seed.Third.Invoice.Id)).ShouldBeTrue();
        await AssertReservedAsync(seed.Third, 0);
        expiredCount.ShouldBe(2);
    }

    [Fact]
    public async Task CC4_Expire_WhenJobIsCancelledMidBatch_ReleasesAlreadyCancelledInvoicesAndStopsPromptly()
    {
        var seed = await SeedThreeStaleInvoicesAsync();
        using var jobCts = new CancellationTokenSource();
        var statusHandler = CreateStatusHandler(
            seed.Second.Invoice.Id,
            token =>
            {
                jobCts.Cancel();
                return Task.FromCanceled<bool>(token);
            });
        var service = CreateService(_fixture.GetService<IInventoryService>(), statusHandler.Object);

        var exception = await Record.ExceptionAsync(() =>
            service.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(1), jobCts.Token));

        // Shutdown must still stop the loop promptly...
        exception.ShouldBeAssignableTo<OperationCanceledException>();
        (await IsCancelledAsync(seed.Second.Invoice.Id)).ShouldBeFalse();
        (await IsCancelledAsync(seed.Third.Invoice.Id)).ShouldBeFalse();
        await AssertReservedAsync(seed.Second, seed.Second.Quantity);
        await AssertReservedAsync(seed.Third, seed.Third.Quantity);

        // ...but only after releasing what was already durably cancelled.
        (await IsCancelledAsync(seed.First.Invoice.Id)).ShouldBeTrue();
        await AssertReservedAsync(seed.First, 0);
    }

    [Fact]
    public async Task CC4_Expire_WhenOneStockReleaseThrows_StillReleasesTheRemainingInvoices()
    {
        var seed = await SeedThreeStaleInvoicesAsync();
        var failNextRelease = true;
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>())
        {
            BeforeCall = operation =>
            {
                if (operation == nameof(IInventoryService.ReleaseReservationAsync) && failNextRelease)
                {
                    failNextRelease = false;
                    throw new InvalidOperationException("Simulated transient failure releasing the first expired line");
                }
            }
        };
        var service = CreateService(inventory, _fixture.GetService<IOrderStatusHandler>());

        var expiredCount = 0;
        var exception = await Record.ExceptionAsync(async () =>
            expiredCount = await service.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(1)));

        exception.ShouldBeNull("one failing release must not discard the releases of the other cancelled invoices");
        expiredCount.ShouldBe(3);
        inventory.CountOf(nameof(IInventoryService.ReleaseReservationAsync)).ShouldBe(3);
        await AssertReservedAsync(seed.Second, 0);
        await AssertReservedAsync(seed.Third, 0);
    }

    private UnpaidInvoiceExpirationService CreateService(IInventoryService inventoryService, IOrderStatusHandler statusHandler) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            inventoryService,
            statusHandler,
            NullLogger<UnpaidInvoiceExpirationService>.Instance);

    /// <summary>
    /// Real status handler, except that the pre-cancellation check for <paramref name="failingInvoiceId"/>
    /// is replaced by <paramref name="onFailingInvoice"/> (handed the token the service passed in).
    /// </summary>
    private Mock<IOrderStatusHandler> CreateStatusHandler(Guid failingInvoiceId, Func<CancellationToken, Task<bool>> onFailingInvoice)
    {
        var real = _fixture.GetService<IOrderStatusHandler>();
        var handler = new Mock<IOrderStatusHandler>();
        handler
            .Setup(h => h.CanTransitionAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns((Order order, OrderStatus newStatus, CancellationToken token) =>
                order.InvoiceId == failingInvoiceId
                    ? onFailingInvoice(token)
                    : real.CanTransitionAsync(order, newStatus, token));
        handler
            .Setup(h => h.OnStatusChangingAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns((Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken token) =>
                real.OnStatusChangingAsync(order, oldStatus, newStatus, token));
        handler
            .Setup(h => h.OnStatusChangedAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns((Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken token) =>
                real.OnStatusChangedAsync(order, oldStatus, newStatus, token));
        return handler;
    }

    private async Task<SeededInvoices> SeedThreeStaleInvoicesAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("CC4 WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");

        StaleInvoice Seed(string name, int quantity, int ageHours)
        {
            var root = builder.CreateProductRoot($"CC4 Root {name}", taxGroup, productType);
            var product = builder.CreateProduct($"CC4 Product {name}", root, 10m);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: InitialStock, trackStock: true, reservedStock: 0);

            var invoice = builder.CreateInvoice(customerEmail: $"cc4-{name}@example.com", total: quantity * 10m);
            invoice.BasketId = Guid.NewGuid();
            invoice.DateCreated = DateTime.UtcNow.AddHours(-ageHours);
            var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
            builder.CreateLineItem(order, product, quantity: quantity, amount: 10m);
            return new StaleInvoice(invoice, product, warehouse, quantity);
        }

        // Oldest first: the expiry job processes candidates ordered by DateCreated.
        var first = Seed("first", quantity: 2, ageHours: 72);
        var second = Seed("second", quantity: 3, ageHours: 48);
        var third = Seed("third", quantity: 4, ageHours: 24);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var inventoryService = _fixture.GetService<IInventoryService>();
        foreach (var stale in new[] { first, second, third })
        {
            (await inventoryService.ReserveStockAsync(stale.Product.Id, stale.Warehouse.Id, stale.Quantity)).ResultObject.ShouldBeTrue();
            await AssertReservedAsync(stale, stale.Quantity);
        }

        return new SeededInvoices(first, second, third);
    }

    private async Task<bool> IsCancelledAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == invoiceId)
            .Select(i => i.IsCancelled)
            .SingleAsync();
    }

    private async Task AssertReservedAsync(StaleInvoice stale, int expectedReserved)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var row = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(pw => pw.ProductId == stale.Product.Id && pw.WarehouseId == stale.Warehouse.Id);
        row.ReservedStock.ShouldBe(expectedReserved, $"ReservedStock of {stale.Product.Name}");
        row.Stock.ShouldBe(InitialStock, $"Stock of {stale.Product.Name}");
    }

    private sealed record StaleInvoice(Invoice Invoice, Product Product, Warehouse Warehouse, int Quantity);

    private sealed record SeededInvoices(StaleInvoice First, StaleInvoice Second, StaleInvoice Third);
}
