using System.Data.Common;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Everything that changes an order's status locks the invoice first and the order second, the same as an invoice edit.
/// SQLite allows one writer at a time, so only SQL Server can show a deadlock or a lost hold here.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerOrderHoldTests(SqlServerFixture fixture)
{
    private const string Reference = "3PL-LOCK-1";

    public static TheoryData<OrderStatusWriter> AllWriters => new(Enum.GetValues<OrderStatusWriter>());

    [SqlServerTheory]
    [MemberData(nameof(AllWriters))]
    public async Task StatusChange_DuringAnInvoiceEdit_WaitsInsteadOfDeadlocking(OrderStatusWriter writer)
    {
        var services = fixture.ResetServices();
        var seed = await SeedAsync(services);
        await using var edit = services.CreateDbContext();
        await using var transaction = await edit.Database.BeginTransactionAsync();
        await edit.Invoices.Where(i => i.Id == seed.InvoiceId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.DateUpdated, DateTime.UtcNow));

        var write = Task.Run(() => WriteAsync(services, writer, seed));
        await Task.Delay(1500);
        write.IsCompleted.ShouldBeFalse("the status change must wait for the invoice row");

        await edit.Orders.Where(o => o.Id == seed.OrderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.DateUpdated, DateTime.UtcNow));
        await transaction.CommitAsync();
        await write;
    }

    [SqlServerFact]
    public async Task InvoiceEditsAndProviderUpdates_RunningTogether_NeverFailWithADeadlock()
    {
        var services = fixture.ResetServices();
        var seed = await SeedAsync(services);
        await DeleteShipmentAsync(services, seed.ShipmentId); // staged shipments block an invoice edit
        using var stop = new CancellationTokenSource();
        var updates = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var scope = services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IFulfilmentService>()
                    .ProcessStatusUpdateAsync(StatusUpdate(OrderStatus.Processing));
            }
        })).ToArray();

        var edited = 0;
        for (var i = 0; i < 60; i++)
        {
            using var scope = services.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = seed.InvoiceId,
                Request = new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = seed.LineId, Quantity = 3 + (i % 2) }] },
                AuthorName = "Staff"
            });
            if (result.Success)
                edited++;
            else
                result.ErrorMessage.ShouldNotBeNull().ShouldContain("modified concurrently"); // staff reload and try again
        }

        await stop.CancelAsync();
        await Task.WhenAll(updates);
        edited.ShouldBeGreaterThan(0);
    }

    [SqlServerTheory]
    [InlineData(OrderStatusWriter.OrderCancelled)]
    [InlineData(OrderStatusWriter.InvoiceCancelled)]
    public async Task Cancellation_WhileAProviderUpdateHoldsTheInvoice_BothSucceed(OrderStatusWriter writer)
    {
        var services = fixture.ResetServices();
        var seed = await SeedAsync(services);
        Task? cancel = null;
        var pause = new AfterFirstInvoiceLock(async () =>
        {
            cancel = Task.Run(() => WriteAsync(services, writer, seed));
            await Task.Delay(1500);
        });
        var fulfilment = ActivatorUtilities.CreateInstance<FulfilmentService>(
            services.ServiceProvider, InterceptedScopeProviderFactory.Create(services, pause));

        (await fulfilment.ProcessStatusUpdateAsync(StatusUpdate(OrderStatus.Processing))).Success.ShouldBeTrue();
        await cancel.ShouldNotBeNull();

        (await services.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.OrderId))
            .Status.ShouldBe(OrderStatus.Cancelled);
    }

    /// <summary>
    /// A new payment waits for the invoice while its own row is locked, so a release that waited for the payment
    /// would deadlock with it.
    /// </summary>
    [SqlServerFact]
    public async Task ProviderEndsItsHold_WhileAPaymentIsBeingSaved_DoesNotWaitForThePayment()
    {
        var services = fixture.ResetServices();
        var seed = await SeedAsync(services);
        using (var scope = services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            { InvoiceId = seed.InvoiceId, ProviderAlias = "manual", TransactionId = "txn-1", Amount = 5m })).Success.ShouldBeTrue();
        }

        await ReportStatusAsync(services, OrderStatus.OnHold);
        await using var paying = services.CreateDbContext();
        await using var transaction = await paying.Database.BeginTransactionAsync();
        await paying.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.Description, "Saving"));

        await using var update = services.CreateDbContext();
        await using var updateTransaction = await update.Database.BeginTransactionAsync();
        var order = await update.Orders.Include(o => o.Invoice).SingleAsync(o => o.Id == seed.OrderId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        (await OrderHoldState.CanReleaseAsync(update, order, OrderHoldOwner.FulfilmentProvider, timeout.Token)).ShouldBeTrue();
    }

    [SqlServerFact]
    public async Task StaffHoldAndProviderUpdate_AtTheSameMoment_StaffHoldAlwaysWins()
    {
        var services = fixture.ResetServices();
        var seed = await SeedAsync(services);
        for (var i = 0; i < 25; i++)
        {
            await services.DbContext.Orders.Where(o => o.Id == seed.OrderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OrderStatus.Processing)
                .SetProperty(o => o.ProtectedExtendedDataJson, (string?)null));

            await Task.WhenAll(
                Task.Run(() => ReportStatusAsync(services, OrderStatus.OnHold)),
                Task.Run(() => SetStatusAsync(services, seed.OrderId, OrderStatus.OnHold)));
            await ReportStatusAsync(services, OrderStatus.Processing);

            services.DbContext.ChangeTracker.Clear();
            (await services.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.OrderId))
                .Status.ShouldBe(OrderStatus.OnHold);
        }
    }

    private static Task WriteAsync(ServiceTestFixture services, OrderStatusWriter writer, Seed seed) => writer switch
    {
        OrderStatusWriter.ProviderStatus => ReportStatusAsync(services, OrderStatus.Processing),
        OrderStatusWriter.ProviderShipment => ReportShipmentAsync(services),
        OrderStatusWriter.StaffStatus => SetStatusAsync(services, seed.OrderId, OrderStatus.OnHold),
        OrderStatusWriter.ShipmentCancelled => CancelShipmentAsync(services, seed.ShipmentId),
        OrderStatusWriter.OrderCancelled => CancelOrderAsync(services, seed.OrderId),
        OrderStatusWriter.InvoiceCancelled => CancelInvoiceAsync(services, seed.InvoiceId),
        _ => DeleteShipmentAsync(services, seed.ShipmentId)
    };

    private static async Task ReportStatusAsync(ServiceTestFixture services, OrderStatus status)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IFulfilmentService>().ProcessStatusUpdateAsync(StatusUpdate(status)))
            .Success.ShouldBeTrue();
    }

    private static async Task ReportShipmentAsync(ServiceTestFixture services)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IFulfilmentService>().ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = Reference,
            ProviderShipmentId = "SHIP-1",
            TrackingNumber = "TRACK-1",
            ShippedDate = DateTime.UtcNow
        })).Success.ShouldBeTrue();
    }

    private static async Task SetStatusAsync(ServiceTestFixture services, Guid orderId, OrderStatus status)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status })).ResultObject.ShouldBeTrue();
    }

    private static async Task CancelOrderAsync(ServiceTestFixture services, Guid orderId)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IInvoiceService>().CancelOrderAsync(orderId, "Changed mind"))
            .Success.ShouldBeTrue();
    }

    private static async Task CancelInvoiceAsync(ServiceTestFixture services, Guid invoiceId)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IInvoiceService>().CancelInvoiceAsync(
            new CancelInvoiceParameters { InvoiceId = invoiceId, Reason = "Changed mind" })).Success.ShouldBeTrue();
    }

    private static async Task CancelShipmentAsync(ServiceTestFixture services, Guid shipmentId)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IShipmentService>().UpdateShipmentStatusAsync(
            new UpdateShipmentStatusParameters { ShipmentId = shipmentId, NewStatus = ShipmentStatus.Cancelled })).Success.ShouldBeTrue();
    }

    private static async Task DeleteShipmentAsync(ServiceTestFixture services, Guid shipmentId)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IShipmentService>().DeleteShipmentAsync(shipmentId)).ShouldBeTrue();
    }

    private static FulfilmentStatusUpdate StatusUpdate(OrderStatus status) => new()
    {
        ProviderReference = Reference,
        ProviderStatus = Guid.NewGuid().ToString("N"),
        MappedStatus = status,
        StatusDate = DateTime.UtcNow
    };

    private static async Task<Seed> SeedAsync(ServiceTestFixture services)
    {
        var builder = services.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Warehouse", "GB");
        var root = builder.CreateProductRoot("Held Product");
        var product = builder.CreateProduct("Held Variant", root, price: 10m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 1000).ReservedStock = 2;
        var config = builder.CreateFulfilmentProviderConfiguration();
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(total: 20m);
        var order = builder.CreateOrder(invoice, warehouse, option, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        var line = builder.CreateLineItem(order, product: product, name: "Held Product", quantity: 2, amount: 10m);
        var shipment = new Shipment
        {
            OrderId = order.Id,
            WarehouseId = warehouse.Id,
            Status = ShipmentStatus.Preparing
        };
        services.DbContext.Shipments.Add(shipment);
        await builder.SaveChangesAsync();
        services.DbContext.ChangeTracker.Clear();
        return new Seed(invoice.Id, order.Id, line.Id, shipment.Id);
    }

    /// <summary>Runs the action once, right after the invoice has been locked.</summary>
    private sealed class AfterFirstInvoiceLock(Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDLOCK") &&
                command.CommandText.Contains("[merchelloInvoices]") &&
                Interlocked.Exchange(ref _done, 1) == 0)
            {
                await action();
            }

            return result;
        }
    }

    private sealed record Seed(Guid InvoiceId, Guid OrderId, Guid LineId, Guid ShipmentId);
}
