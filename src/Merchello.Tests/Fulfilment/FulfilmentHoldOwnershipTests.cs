using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// Whose hold an order is on when the 3PL, staff and the post-purchase window act at the same time or one after another.
/// </summary>
[Collection("Integration Tests")]
public class FulfilmentHoldOwnershipTests : IClassFixture<ServiceTestFixture>
{
    private const string Reference = "3PL-HELD-1";

    private readonly ServiceTestFixture _fixture;
    private readonly IFulfilmentService _fulfilment;
    private readonly IInvoiceService _invoices;

    public FulfilmentHoldOwnershipTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fulfilment = fixture.GetService<IFulfilmentService>();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Fact]
    public async Task Submission_RejectedWhileStaffHoldTheOrder_StaysOnHoldAndKeepsTheError()
    {
        var (order, service) = await CreateSubmittableAsync(
            async id => await SetStatusAsync(id, OrderStatus.OnHold),
            new FulfilmentOrderResult { Success = false, ErrorCode = "INVALID_ADDRESS", ErrorMessage = "Bad address" });

        await service.SubmitOrderAsync(order.Id);
        _fixture.DbContext.ChangeTracker.Clear();

        var held = await GetOrderAsync(order.Id);
        held.Status.ShouldBe(OrderStatus.OnHold);
        held.FulfilmentErrorMessage.ShouldBe("Bad address");
    }

    [Fact]
    public async Task Submission_RejectedWhileOnlyTheWindowHoldsTheOrder_FailsTheOrder()
    {
        var (order, service) = await CreateSubmittableAsync(
            id => PlaceWindowHoldAsync(id, OrderStatus.Processing),
            new FulfilmentOrderResult { Success = false, ErrorCode = "INVALID_ADDRESS", ErrorMessage = "Bad address" });

        await service.SubmitOrderAsync(order.Id);
        _fixture.DbContext.ChangeTracker.Clear();
        await _fixture.GetService<IPostPurchaseUpsellService>().ReleaseExpiredHoldsAsync();

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.FulfilmentFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowHold_ProviderReportsProgress_OrderContinues(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        await PlaceWindowHoldAsync(order.Id, OrderStatus.Processing);

        await ReportProgressAsync(viaShipment);
        await _fixture.GetService<IPostPurchaseUpsellService>().ReleaseExpiredHoldsAsync();

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Fact]
    public async Task WindowHold_ProviderReportsAHoldToo_OnlyTheProviderEndsIt()
    {
        var order = await CreateSubmittedOrderAsync();
        await PlaceWindowHoldAsync(order.Id, OrderStatus.Processing);
        await ReportStatusAsync(OrderStatus.OnHold);

        await _fixture.GetService<IPostPurchaseUpsellService>().ReleaseExpiredHoldsAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);

        await ReportStatusAsync(OrderStatus.Processing);
        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Processing);
    }

    [Fact]
    public async Task HoldWithoutARecord_IsAStaffHold()
    {
        var order = await CreateSubmittedOrderAsync();
        await _fixture.DbContext.Orders.Where(o => o.Id == order.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.OnHold));

        await ReportStatusAsync(OrderStatus.OnHold);
        await ReportStatusAsync(OrderStatus.Shipped);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task HoldRecord_FollowsTheStatus()
    {
        var order = await CreateSubmittedOrderAsync();

        await PlaceWindowHoldAsync(order.Id, OrderStatus.Processing);
        (await GetHoldRecordAsync(order.Id)).ShouldBe("PostPurchase");
        await ReportStatusAsync(OrderStatus.OnHold);
        (await GetHoldRecordAsync(order.Id)).ShouldBe("FulfilmentProvider");
        await SetStatusAsync(order.Id, OrderStatus.OnHold);
        (await GetHoldRecordAsync(order.Id)).ShouldBe("Staff");
        await SetStatusAsync(order.Id, OrderStatus.Processing);
        (await GetHoldRecordAsync(order.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task PreUpgradeWindowHold_OrderReachesTheProviderMeanwhile_WindowStillReleasesIt()
    {
        var (order, service) = await CreateSubmittableAsync(
            async id =>
            {
                await _fixture.DbContext.Orders.Where(o => o.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.OnHold));
                var invoice = await _fixture.DbContext.Invoices.SingleAsync();
                invoice.ExtendedData["PostPurchaseEligible"] = true;
                invoice.ExtendedData["PostPurchaseWindowEndsUtc"] = DateTime.UtcNow.AddMinutes(-1).ToString("O");
                invoice.ExtendedData["PostPurchaseOriginalOrderStatus"] =
                    JsonSerializer.Serialize(new Dictionary<Guid, OrderStatus> { [id] = OrderStatus.Processing });
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
            },
            new FulfilmentOrderResult { Success = true, ProviderReference = Reference });

        (await service.SubmitOrderAsync(order.Id)).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await _fixture.GetService<IPostPurchaseUpsellService>().ReleaseExpiredHoldsAsync();
        await ReportStatusAsync(OrderStatus.Shipped);

        (await GetOrderAsync(order.Id)).Status.ShouldNotBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderHold_AfterAnEarlierDisputeWasWon_ProviderEndsIt(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        var payments = _fixture.GetService<IPaymentService>();
        (await payments.RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = order.InvoiceId, ProviderAlias = "manual", TransactionId = "txn_d", Amount = 20m })).Success.ShouldBeTrue();
        (await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        { ProviderAlias = "manual", DisputeId = "dp_1", OriginalTransactionId = "txn_d", InvoiceId = order.InvoiceId })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await SetStatusAsync(order.Id, OrderStatus.OnHold); // PaymentDisputeOrderHoldHandler does this on a real site
        (await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        { ProviderAlias = "manual", DisputeId = "dp_1", OriginalTransactionId = "txn_d", InvoiceId = order.InvoiceId, IsResolved = true, Outcome = "won" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Payments.AsNoTracking().SingleAsync()).IsDisputed.ShouldBeFalse();
        await SetStatusAsync(order.Id, OrderStatus.Processing); // the staff decision
        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Processing);

        await ReportStatusAsync(OrderStatus.OnHold);
        await ReportProgressAsync(viaShipment);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Fact]
    public async Task ProviderHold_CustomHoldStatusStillAttachedFromBefore_ProviderEndsIt()
    {
        var order = await CreateSubmittedOrderAsync();
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var fraudReview = await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "fraud-review", Name = "Fraud review", MappedOrderStatus = OrderStatus.OnHold });
        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        { OrderId = order.Id, CustomOrderStatusId = fraudReview.ResultObject!.Id, SyncMappedOrderStatus = true })).Success.ShouldBeTrue();
        await SetStatusAsync(order.Id, OrderStatus.Processing);

        await ReportStatusAsync(OrderStatus.OnHold);
        await ReportStatusAsync(OrderStatus.Shipped);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Fact]
    public async Task StaffHold_ProviderReportsAHoldWhileItIsBeingWritten_BelongsToStaff()
    {
        var order = await CreateSubmittedOrderAsync();
        var publisher = new AfterCancelablePublisher(
            _fixture.GetService<IMerchelloNotificationPublisher>(), () => ReportStatusAsync(OrderStatus.OnHold));
        var invoices = ActivatorUtilities.CreateInstance<InvoiceService>(_fixture.ServiceProvider, (IMerchelloNotificationPublisher)publisher);
        (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.OnHold, Reason = "fraud" }))
            .Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        await ReportStatusAsync(OrderStatus.Processing);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);
    }

    private sealed class AfterCancelablePublisher(IMerchelloNotificationPublisher inner, Func<Task> after) : IMerchelloNotificationPublisher
    {
        private bool _done;
        public Task PublishAsync<T>(T notification, CancellationToken cancellationToken = default) where T : INotification =>
            inner.PublishAsync(notification, cancellationToken);
        public async Task<bool> PublishCancelableAsync<T>(T notification, CancellationToken cancellationToken = default) where T : ICancelableNotification
        {
            var cancelled = await inner.PublishCancelableAsync(notification, cancellationToken);
            if (!_done) { _done = true; await after(); }
            return cancelled;
        }
    }

    private async Task<(Order Order, FulfilmentService Service)> CreateSubmittableAsync(Func<Guid, Task> during, FulfilmentOrderResult outcome)
    {
        var order = await CreateSubmittedOrderAsync();
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Status, OrderStatus.ReadyToFulfill)
            .SetProperty(o => o.FulfilmentProviderConfigurationId, (Guid?)null)
            .SetProperty(o => o.FulfilmentProviderReference, (string?)null));
        var warehouse = await _fixture.DbContext.Warehouses.SingleAsync();
        warehouse.FulfilmentProviderConfigurationId = order.FulfilmentProviderConfigurationId;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var config = order.FulfilmentProviderConfiguration
            ?? await _fixture.DbContext.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().AsNoTracking().SingleAsync();

        var provider = new Mock<IFulfilmentProvider>();
        provider.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob", SupportsOrderSubmission = true });
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { await during(order.Id); return outcome; });
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, config));
        return (order, new FulfilmentService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), manager.Object, new ShipmentFactory(),
            Options.Create(new FulfilmentSettings { MaxRetryAttempts = 1 }), NullLogger<FulfilmentService>.Instance));
    }

    /// <summary>A hold placed by a window that has already run out, so the next job run releases it.</summary>
    private async Task PlaceWindowHoldAsync(Guid orderId, OrderStatus returnTo)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync();
        PostPurchaseInvoiceState.WriteHeldOrders(invoice.ExtendedData, new Dictionary<Guid, OrderStatus> { [orderId] = returnTo });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orderId,
            NewStatus = OrderStatus.OnHold,
            RequestedBy = OrderHoldOwner.PostPurchase
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<string?> GetHoldRecordAsync(Guid orderId) =>
        (await GetOrderAsync(orderId)).GetProtectedExtendedData().GetValueOrDefault("HoldPlacedBy");

    private Task ReportProgressAsync(bool viaShipment) =>
        viaShipment ? ReportShipmentAsync() : ReportStatusAsync(OrderStatus.Shipped);

    private async Task ReportStatusAsync(OrderStatus status)
    {
        var result = await _fulfilment.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = Reference,
            ProviderStatus = status.ToString(),
            MappedStatus = status,
            StatusDate = DateTime.UtcNow
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ReportShipmentAsync()
    {
        var result = await _fulfilment.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = Reference,
            ProviderShipmentId = "SHIP-1",
            TrackingNumber = "TRACK-1",
            ShippedDate = DateTime.UtcNow
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Order> CreateSubmittedOrderAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Warehouse", "GB");
        var root = builder.CreateProductRoot("Held Product");
        var product = builder.CreateProduct("Held Variant", root, price: 10m);
        var stock = builder.CreateProductWarehouse(product, warehouse, stock: 10);
        stock.ReservedStock = 2;
        var config = builder.CreateFulfilmentProviderConfiguration();
        var invoice = builder.CreateInvoice(total: 20m);
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        builder.CreateLineItem(order, product: product, name: "Held Product", quantity: 2, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status }))
            .Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Order> GetOrderAsync(Guid orderId) =>
        await _fixture.DbContext.Orders.AsNoTracking().Include(o => o.Shipments).SingleAsync(o => o.Id == orderId);
}
