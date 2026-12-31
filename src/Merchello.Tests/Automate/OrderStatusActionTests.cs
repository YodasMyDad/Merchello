using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Actions.Subscriptions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Factories;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Testing;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// The reason for an order status goes to customers, suppliers and webhooks, and a hold only ends when somebody
/// releases it.
/// </summary>
[Collection("Integration Tests")]
public class OrderStatusActionTests : IAsyncLifetime
{
    private const string AutomationName = "Hold risky buyers";

    private readonly ServiceTestFixture _fixture;
    private readonly RecordingNotificationPublisher _publisher;
    private readonly IInvoiceService _invoices;
    private readonly IOrderHoldService _holds;
    private Guid _invoiceId;
    private Guid _orderId;

    public OrderStatusActionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var services = fixture.CreateScope().ServiceProvider;
        _publisher = new RecordingNotificationPublisher(services.GetRequiredService<IMerchelloNotificationPublisher>());
        _invoices = ActivatorUtilities.CreateInstance<InvoiceService>(services, _publisher);
        _holds = ActivatorUtilities.CreateInstance<OrderHoldService>(services, _invoices);
    }

    public async Task InitializeAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, 10);
        var invoice = data.CreateInvoice(total: 100m);
        var order = data.CreateOrder(invoice, warehouse, status: OrderStatus.ReadyToFulfill);
        data.CreateLineItem(order, product: product, quantity: 1, amount: 100m, taxRate: 0m);
        data.CreatePayment(invoice, 100m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (_invoiceId, _orderId) = (invoice.Id, order.Id);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task UpdateStatus_WithoutAReason_TellsOnlyStaffWhichAutomationDidIt(OrderStatus target)
    {
        var result = await UpdateStatusAsync(target, reason: null);

        result.Status.ShouldBe(ActionResultStatus.Success);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(target);
        order.InternalNotes.ShouldBeNull();
        order.CancellationReason.ShouldBeNull();
        _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem().Reason.ShouldBeNull();
        var note = order.Invoice!.Notes.Single(n => n.Author == $"Automate: {AutomationName}");
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain(target == OrderStatus.Processing ? "Processing" : "Cancelled");
    }

    /// <summary>
    /// As when staff cancel the last order. An invoice that stays open sends reminders, uses the customer's credit and
    /// counts as a sale.
    /// </summary>
    [Theory]
    [InlineData(null, "All orders cancelled")]
    [InlineData("The supplier has none left", "All orders cancelled. Last reason: The supplier has none left")]
    public async Task UpdateStatus_CancelsTheLastOrder_ClosesTheInvoice(string? reason, string expected)
    {
        var codeId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Payments.ExecuteDeleteAsync();
            var discount = _fixture.GetService<DiscountFactory>().Create(new CreateDiscountParameters
            {
                Name = "Ten off", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Code, Code = "TEN", IsBulkCodePool = true
            });
            db.Discounts.Add(discount);
            db.DiscountCouponCodes.Add(new DiscountCouponCode
            {
                Id = codeId, DiscountId = discount.Id, Code = "ONCE", MaxRedemptions = 1, RedemptionCount = 1,
                RedeemedInvoiceId = _invoiceId
            });
            await db.SaveChangesAsync();
        }

        (await UpdateStatusAsync(OrderStatus.Cancelled, reason)).Status.ShouldBe(ActionResultStatus.Success);

        var order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.Cancelled);
        order.CancellationReason.ShouldBe(reason);
        order.Invoice!.IsCancelled.ShouldBeTrue();
        order.Invoice.DateCancelled.ShouldNotBeNull();
        order.Invoice.CancellationReason.ShouldBe(expected);
        _publisher.Published.OfType<InvoiceCancelledNotification>().ShouldHaveSingleItem().Reason.ShouldBe(expected);
        _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem().Reason.ShouldBe(reason);
        await using var after = _fixture.CreateDbContext();
        (await after.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == codeId)).RedemptionCount.ShouldBe(0);
    }

    [Fact]
    public async Task UpdateStatus_CancelsOneOfTwoOrders_KeepsTheInvoice()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            var first = await db.Orders.AsNoTracking().SingleAsync();
            db.Orders.Add(new Order
            {
                InvoiceId = _invoiceId, WarehouseId = first.WarehouseId, ShippingOptionId = first.ShippingOptionId,
                Status = OrderStatus.Processing
            });
            await db.SaveChangesAsync();
        }

        (await UpdateStatusAsync(OrderStatus.Cancelled, reason: null)).Status.ShouldBe(ActionResultStatus.Success);

        (await LoadOrderAsync()).Invoice!.IsCancelled.ShouldBeFalse();
        _publisher.Published.OfType<InvoiceCancelledNotification>().ShouldBeEmpty();
    }

    /// <summary>An automation decided to cancel an order as it was a moment ago.</summary>
    [Fact]
    public async Task Cancelling_AnOrderThatChangedInTheMeantime_ChangesNothing()
    {
        var result = await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = _orderId, NewStatus = OrderStatus.Cancelled, ExpectedCurrentStatus = OrderStatus.Processing
        });

        result.ResultObject.ShouldBeFalse();
        result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("changed concurrently");
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.ReadyToFulfill);
        _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldBeEmpty();
    }

    [Fact]
    public async Task UpdateStatus_Shipped_TakesTheGoodsFromStock()
    {
        await _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(w => w.ReservedStock, 1));

        (await UpdateStatusAsync(OrderStatus.Processing, reason: null)).Status.ShouldBe(ActionResultStatus.Success);
        (await UpdateStatusAsync(OrderStatus.Shipped, reason: null)).Status.ShouldBe(ActionResultStatus.Success);

        var stock = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync();
        (stock.Stock, stock.ReservedStock).ShouldBe((9, 0));
    }

    [Fact]
    public async Task UpdateStatus_WithAReason_SendsTheWordsOfTheMerchant()
    {
        await UpdateStatusAsync(OrderStatus.Processing, reason: " We are packing it now ");

        _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem()
            .Reason.ShouldBe("We are packing it now");
    }

    [Theory]
    [InlineData("Looks like fraud", "Looks like fraud")]
    [InlineData(null, "Put on hold by an automation")]
    public async Task UpdateStatus_OnHold_KeepsTheReasonWithTheHold(string? reason, string expected)
    {
        var result = await UpdateStatusAsync(OrderStatus.OnHold, reason);

        result.Status.ShouldBe(ActionResultStatus.Success);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.OnHold);
        order.InternalNotes.ShouldBeNull();
        _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem().Reason.ShouldBeNull();
        var hold = (await _holds.GetHoldsAsync(_invoiceId)).ShouldHaveSingleItem();
        hold.Reason.ShouldBe(expected);
        hold.PlacedByName.ShouldBe($"Automate: {AutomationName}");
        order.Invoice!.Notes.ShouldAllBe(n => !n.VisibleToCustomer);
    }

    [Fact]
    public async Task UpdateStatus_OnHoldWithAVeryLongReason_StillHoldsTheOrder()
    {
        var result = await UpdateStatusAsync(OrderStatus.OnHold, new string('x', OrderHoldService.MaxReasonLength + 1));

        result.Status.ShouldBe(ActionResultStatus.Success);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task UpdateStatus_RefusedWithOnlyAWarning_DoesNotReportAChange()
    {
        var order = await LoadOrderAsync();
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetOrderWithDetailsAsync(_orderId, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        var refused = new CrudResult<bool>();
        refused.AddWarningMessage("The hold on this order changed");
        invoices.Setup(s => s.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refused);

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: null, invoices.Object);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.Exception!.Message.ShouldBe("The hold on this order changed");
        invoices.Verify(s => s.AddNoteAsync(It.IsAny<AddInvoiceNoteParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateStatus_HoldWithoutAWarning_ReleasesIt()
    {
        await PlaceHoldAsync();

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: "We are packing it now");

        result.Status.ShouldBe(ActionResultStatus.Success);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.Processing);
        _publisher.Published.OfType<OrderStatusChangedNotification>().Last().Reason.ShouldBe("We are packing it now");
        order.Invoice!.Notes.Single(n => n.Description!.StartsWith("Hold released")).Author.ShouldBe($"Automate: {AutomationName}");
    }

    [Fact]
    public async Task UpdateStatus_HoldReleasedWithoutAReason_TellsOnlyStaff()
    {
        await PlaceHoldAsync();

        await UpdateStatusAsync(OrderStatus.ReadyToFulfill, reason: null);

        (await LoadOrderAsync()).Invoice!.Notes.ShouldAllBe(n => !n.VisibleToCustomer);
        _publisher.Published.OfType<OrderStatusChangedNotification>().Last().Reason.ShouldBeNull();
    }

    [Theory]
    [InlineData(OrderHoldWarning.OpenDispute)]
    [InlineData(OrderHoldWarning.NotFullyPaid)]
    [InlineData(OrderHoldWarning.Refunded)]
    [InlineData(OrderHoldWarning.MissingStock)]
    public async Task UpdateStatus_HoldWithAWarning_StaysUnlessTheMerchantAcceptsWarnings(OrderHoldWarning warning)
    {
        await PlaceHoldAsync();
        await CauseWarningAsync(warning);

        var refused = await UpdateStatusAsync(OrderStatus.ReadyToFulfill, reason: null);

        refused.Status.ShouldBe(ActionResultStatus.Failed);
        refused.Exception!.Message.ShouldContain(warning.ToString());
        refused.Exception.Message.ShouldContain("stays on hold");
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);

        var accepted = await UpdateStatusAsync(OrderStatus.ReadyToFulfill, reason: null, acceptHoldWarnings: true);

        accepted.Status.ShouldBe(ActionResultStatus.Success);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>
    /// The hold service lists no holds for a cancelled invoice, so there are no warnings to show either.
    /// </summary>
    [Fact]
    public async Task UpdateStatus_OrderStillOnHoldOnACancelledInvoice_StaysOnHold()
    {
        await PlaceHoldAsync();
        await _fixture.DbContext.Invoices.Where(i => i.Id == _invoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.IsCancelled, true));
        await CauseWarningAsync(OrderHoldWarning.OpenDispute);

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: null);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.Exception!.Message.ShouldContain("stays on hold");
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task UpdateStatus_CancelAnOrderOnHoldWithAWarning_IsAllowed()
    {
        await PlaceHoldAsync();
        await CauseWarningAsync(OrderHoldWarning.OpenDispute);

        var result = await UpdateStatusAsync(OrderStatus.Cancelled, reason: null);

        result.Status.ShouldBe(ActionResultStatus.Success);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task UpdateStatus_DisputeOpensDuringTheRelease_KeepsTheHold()
    {
        await PlaceHoldAsync();
        var holds = new Mock<IOrderHoldService>();
        holds.Setup(s => s.GetHoldsAsync(_invoiceId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            var seen = await _holds.GetHoldsAsync(_invoiceId);
            await CauseWarningAsync(OrderHoldWarning.OpenDispute);
            return seen;
        });
        holds.Setup(s => s.ReleaseAsync(It.IsAny<ReleaseOrderHoldParameters>(), It.IsAny<CancellationToken>()))
            .Returns<ReleaseOrderHoldParameters, CancellationToken>(_holds.ReleaseAsync);

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: null, holds: holds.Object);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task UpdateStatus_HoldPlacedAfterTheOrderWasRead_KeepsTheHold()
    {
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetOrderWithDetailsAsync(_orderId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            var seen = await LoadOrderAsync();
            await PlaceHoldAsync();
            return seen;
        });
        invoices.Setup(s => s.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()))
            .Returns<UpdateOrderStatusParameters, CancellationToken>(_invoices.UpdateOrderStatusAsync);

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: null, invoices.Object);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task UpdateStatus_NoteCannotBeSaved_StepStillSucceeds()
    {
        var order = await LoadOrderAsync();
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetOrderWithDetailsAsync(_orderId, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        invoices.Setup(s => s.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });
        invoices.Setup(s => s.AddNoteAsync(It.IsAny<AddInvoiceNoteParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("busy"));

        var result = await UpdateStatusAsync(OrderStatus.Processing, reason: null, invoices.Object);

        result.Status.ShouldBe(ActionResultStatus.Success);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(" Payment method expired ", "Payment method expired")]
    public async Task CancelSubscription_SendsOnlyTheWordsOfTheMerchant(string? reason, string? expected)
    {
        var subscriptionId = Guid.NewGuid();
        var subscriptions = new Mock<ISubscriptionService>();
        subscriptions.Setup(s => s.CancelAsync(subscriptionId, true, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription { Id = subscriptionId } });

        var result = await ActionTestHarness.For<CancelSubscriptionAction>()
            .WithService(subscriptions.Object)
            .WithExecutionContext(CreateExecutionContext())
            .WithSettings(new CancelSubscriptionActionSettings { SubscriptionId = subscriptionId.ToString(), Reason = reason })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        subscriptions.Verify(s => s.CancelAsync(subscriptionId, true, expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(OrderStatus.Processing, true, OrderStatus.OnHold, true)]
    [InlineData(OrderStatus.Processing, false, OrderStatus.OnHold, true)]
    [InlineData(OrderStatus.OnHold, true, OrderStatus.OnHold, false)]
    [InlineData(OrderStatus.Cancelled, true, OrderStatus.Cancelled, false)]
    public async Task SetCustomStatus_OrderIsOnHold_SaysWhetherOnlyTheLabelChanged(
        OrderStatus mapped, bool syncStatus, OrderStatus expectedStatus, bool stayedOnHold)
    {
        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = "Open dispute" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var output = await SetCustomStatusAsync(mapped, syncStatus);

        output.OrderStayedOnHold.ShouldBe(stayedOnHold);
        output.CoreOrderStatus.ShouldBe(expectedStatus.ToString());
        output.CustomOrderStatusAlias.ShouldBe("packing");
        (await LoadOrderAsync()).Status.ShouldBe(expectedStatus);
    }

    [Theory]
    [InlineData(OrderHoldSource.Unknown)]
    [InlineData(OrderHoldSource.Staff)]
    [InlineData(OrderHoldSource.Dispute)]
    [InlineData(OrderHoldSource.LatePayment)]
    [InlineData(OrderHoldSource.FulfilmentProvider)]
    [InlineData(OrderHoldSource.PostPurchase)]
    [InlineData(OrderHoldSource.System)]
    public async Task SetCustomStatus_AnyKindOfHold_ChangesOnlyTheLabelAndSaysSo(OrderHoldSource source)
    {
        await PlaceHoldFromAsync(source);
        var hold = (await _holds.GetHoldsAsync(_invoiceId)).ShouldHaveSingleItem();
        hold.Source.ShouldBe(source);

        var output = await SetCustomStatusAsync(OrderStatus.Processing, syncStatus: true);

        output.OrderStayedOnHold.ShouldBeTrue();
        output.CoreOrderStatus.ShouldBe(nameof(OrderStatus.OnHold));
        output.CustomOrderStatusAlias.ShouldBe("packing");
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
        var holdAfterwards = (await _holds.GetHoldsAsync(_invoiceId)).ShouldHaveSingleItem();
        holdAfterwards.Source.ShouldBe(source);
        holdAfterwards.Reason.ShouldBe(hold.Reason);
    }

    private async Task PlaceHoldFromAsync(OrderHoldSource source)
    {
        if (source == OrderHoldSource.Staff)
        {
            await PlaceHoldAsync();
            return;
        }

        if (source == OrderHoldSource.Dispute)
        {
            await CauseWarningAsync(OrderHoldWarning.OpenDispute);
        }

        var order = await _fixture.DbContext.Orders.Include(o => o.Invoice).SingleAsync(o => o.Id == _orderId);
        if (source == OrderHoldSource.Unknown)
        {
            // As it was before Merchello kept a record of holds.
            order.Status = OrderStatus.OnHold;
        }
        else
        {
            var owner = source switch
            {
                OrderHoldSource.PostPurchase => OrderHoldOwner.PostPurchase,
                OrderHoldSource.FulfilmentProvider => OrderHoldOwner.FulfilmentProvider,
                _ => OrderHoldOwner.Staff
            };
            order.Status = source == OrderHoldSource.LatePayment ? OrderStatus.Cancelled : order.Status;
            OrderHoldState.SetStatus(
                order, OrderStatus.OnHold, owner, source == OrderHoldSource.System ? new OrderHoldDetails("Fraud review", StaffName: null) : null);
            if (source == OrderHoldSource.LatePayment)
            {
                order.ExtendedData["LatePaymentHold"] = true;
            }
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// The custom status webhook sends the reason in the notification.
    /// </summary>
    [Theory]
    [InlineData(null, AutomationName)]
    [InlineData("Looks like fraud", "Looks like fraud")]
    public async Task SetCustomStatus_ShowsTheReasonOnlyOnTheTimeline(string? reason, string expectedOnTimeline)
    {
        var services = _fixture.CreateScope().ServiceProvider;
        var customStatuses = ActivatorUtilities.CreateInstance<CustomOrderStatusService>(services, _publisher, _invoices);
        (await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "review", Name = "Review", MappedOrderStatus = OrderStatus.Processing })).Success.ShouldBeTrue();

        var result = await ActionTestHarness.For<SetOrderCustomStatusAction>()
            .WithService<ICustomOrderStatusService>(customStatuses)
            .WithExecutionContext(CreateExecutionContext())
            .WithSettings(new SetOrderCustomStatusActionSettings
            {
                OrderId = _orderId.ToString(),
                CustomStatusAliasOrId = "review",
                Reason = reason
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var sent = _publisher.Published.OfType<OrderCustomStatusChangedNotification>().ShouldHaveSingleItem();
        sent.Reason.ShouldBeNull();
        await ActivatorUtilities.CreateInstance<InvoiceTimelineHandler>(services).HandleAsync(sent, CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        var invoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoiceId);
        invoice.Notes!.Where(n => n.Description!.Contains(expectedOnTimeline)).ShouldNotBeEmpty();
        invoice.Notes!.ShouldAllBe(n => !n.VisibleToCustomer);
    }

    [Fact]
    public async Task SetCustomStatus_OrderIsNotOnHold_ChangesTheOrderStatusToo()
    {
        var output = await SetCustomStatusAsync(OrderStatus.Processing, syncStatus: true);

        output.OrderStayedOnHold.ShouldBeFalse();
        output.CoreOrderStatus.ShouldBe(nameof(OrderStatus.Processing));
    }

    private async Task PlaceHoldAsync()
    {
        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = "Check the address" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task CauseWarningAsync(OrderHoldWarning warning)
    {
        var db = _fixture.DbContext;
        switch (warning)
        {
            case OrderHoldWarning.OpenDispute:
                await db.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDisputed, true));
                break;
            case OrderHoldWarning.NotFullyPaid:
                await db.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.PaymentSuccess, false));
                break;
            case OrderHoldWarning.Refunded:
                var invoice = await db.Invoices.SingleAsync(i => i.Id == _invoiceId);
                _fixture.CreateDataBuilder().CreatePayment(invoice, -100m).PaymentType = PaymentType.Refund;
                await db.SaveChangesAsync();
                break;
            case OrderHoldWarning.MissingStock:
                await db.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(w => w.Stock, 0));
                break;
        }

        db.ChangeTracker.Clear();
    }

    private async Task<ActionResult> UpdateStatusAsync(
        OrderStatus status,
        string? reason,
        IInvoiceService? invoices = null,
        IOrderHoldService? holds = null,
        bool acceptHoldWarnings = false)
    {
        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(invoices ?? _invoices)
            .WithService(holds ?? _holds)
            .WithExecutionContext(CreateExecutionContext())
            .WithSettings(new UpdateOrderStatusActionSettings
            {
                OrderId = _orderId.ToString(),
                NewStatus = status.ToString(),
                Reason = reason,
                AcceptHoldWarnings = acceptHoldWarnings
            })
            .ExecuteAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<SetOrderCustomStatusActionOutput> SetCustomStatusAsync(OrderStatus mapped, bool syncStatus)
    {
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        (await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "packing", Name = "Packing", MappedOrderStatus = mapped })).Success.ShouldBeTrue();

        var result = await ActionTestHarness.For<SetOrderCustomStatusAction>()
            .WithService(customStatuses)
            .WithExecutionContext(CreateExecutionContext())
            .WithSettings(new SetOrderCustomStatusActionSettings
            {
                OrderId = _orderId.ToString(),
                CustomStatusAliasOrId = "packing",
                SyncMappedOrderStatus = syncStatus
            })
            .ExecuteAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        result.Status.ShouldBe(ActionResultStatus.Success);
        return result.OutputData.ShouldBeOfType<SetOrderCustomStatusActionOutput>();
    }

    private Task<Order> LoadOrderAsync() =>
        _fixture.DbContext.Orders.AsNoTracking().Include(o => o.Invoice).SingleAsync(o => o.Id == _orderId);

    private static AutomationExecutionContext CreateExecutionContext() => new()
    {
        ServiceAccountKey = Guid.NewGuid(),
        WorkspaceId = Guid.NewGuid(),
        WorkspaceName = "Orders",
        AutomationId = Guid.NewGuid(),
        AutomationName = AutomationName,
        RunId = Guid.NewGuid(),
        InitiatorType = "user",
        AllowedConnections = []
    };
}
