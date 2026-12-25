using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Staff see why an order is on hold and release it themselves. A release must fit the hold they looked at, and
/// everything that waits for it must start exactly once.
/// </summary>
[Collection("Integration Tests")]
public class OrderHoldServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;
    private readonly IOrderHoldService _holds;
    private Guid _invoiceId;
    private Guid _orderId;

    public OrderHoldServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoices = fixture.GetService<IInvoiceService>();
        _holds = fixture.GetService<IOrderHoldService>();
    }

    [Fact]
    public async Task Release_StaffHold_ReturnsTheOrderAndRecordsWhoReleasedIt()
    {
        await SeedAsync();
        await PlaceAsync("Address looks wrong");
        var hold = await GetHoldAsync();
        hold.Source.ShouldBe(OrderHoldSource.Staff);
        hold.PlacedByName.ShouldBe("Sam Placer");
        hold.Reason.ShouldBe("Address looks wrong");
        hold.PlacedAtUtc!.Value.ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        hold.ReleaseStatus.ShouldBe(OrderStatus.ReadyToFulfill);
        hold.Warnings.ShouldBeEmpty();

        var result = await ReleaseAsync(hold);

        result.ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        order.ProtectedExtendedDataJson.ShouldBeNull();
        var note = order.Invoice!.Notes.Single(n => n.Description!.StartsWith("Hold released"));
        note.Author.ShouldBe("Alex Releaser");
        note.AuthorId.ShouldNotBeNull();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain("Checked with the bank");
        order.Invoice.Notes.ShouldContain(n => n.Description!.StartsWith("Order put on hold") && n.Author == "Sam Placer");
        (await _holds.GetHoldsAsync(_invoiceId)).ShouldBeEmpty();
    }

    /// <summary>A status reason reaches customer emails and webhooks, and internal notes go to suppliers.</summary>
    [Fact]
    public async Task WhatStaffWrite_NeverLeavesTheBackoffice()
    {
        await SeedAsync();
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var holds = CreateService(publisher);
        (await holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = "Looks like fraud", AuthorName = "Sam" }))
            .ResultObject.ShouldBe(OrderStatus.OnHold);
        _fixture.DbContext.ChangeTracker.Clear();
        (await holds.ReleaseAsync(Parameters(await GetHoldAsync()))).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);

        var changes = publisher.Published.OfType<OrderStatusChangedNotification>().ToList();
        changes.Count.ShouldBe(2);
        changes.ShouldAllBe(c => c.Reason == null);
        (await LoadOrderAsync()).InternalNotes.ShouldBeNull();
    }

    [Fact]
    public async Task Release_TwoPeopleAtOnce_OneReleasesAndTheOtherIsTold()
    {
        await SeedAsync();
        await PlaceAsync();
        var hold = await GetHoldAsync();
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());

        var results = await ConcurrentTestHelper.RunConcurrentlyAsync(4, _ => CreateService(publisher).ReleaseAsync(Parameters(hold)));
        _fixture.DbContext.ChangeTracker.Clear();

        results.Count(r => r.ResultObject == OrderStatus.ReadyToFulfill).ShouldBe(1);
        results.Where(r => r.ResultObject == null).ShouldAllBe(r => r.Success && r.Messages.Count == 1);
        publisher.Published.OfType<OrderStatusChangedNotification>().Count().ShouldBe(1);
        (await LoadOrderAsync()).Invoice!.Notes.Count(n => n.Description!.StartsWith("Hold released")).ShouldBe(1);
    }

    [Fact]
    public async Task Release_HoldPlacedAgainSinceThePageWasOpened_LeavesTheNewHold()
    {
        await SeedAsync();
        await PlaceAsync();
        var seen = await GetHoldAsync();
        (await ReleaseAsync(seen)).ResultObject.ShouldNotBeNull();
        await PlaceAsync("A second look");

        var stale = await ReleaseAsync(seen);

        AssertRefused(stale);
        (await GetHoldAsync()).Reason.ShouldBe("A second look");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_HoldPlacedAgainWhileItIsBeingReleased_LeavesTheNewHold(bool wasPlacedBeforeTheUpgrade)
    {
        await SeedAsync();
        await PlaceAsync();
        if (wasPlacedBeforeTheUpgrade)
        {
            await RemoveRecordAsync();
        }

        var publisher = new RunOncePublisher(_fixture.GetService<IMerchelloNotificationPublisher>(), async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == _orderId);
            OrderHoldState.SetStatus(order, OrderStatus.OnHold, details: new OrderHoldDetails("Payment disputed", null));
        }, _fixture);

        var result = await CreateService(publisher).ReleaseAsync(Parameters(await GetHoldAsync()));
        _fixture.DbContext.ChangeTracker.Clear();

        AssertRefused(result);
        (await GetHoldAsync()).Reason.ShouldBe("Payment disputed");
    }

    [Fact]
    public async Task Release_DisputeOpenedSinceThePageWasOpened_AsksToLookAgain()
    {
        await SeedAsync();
        await PlaceAsync();
        var seen = await GetHoldAsync();
        await _fixture.DbContext.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDisputed, true));

        AssertRefused(await ReleaseAsync(seen));

        var hold = await GetHoldAsync();
        hold.Warnings.ShouldBe([OrderHoldWarning.OpenDispute]);
        (await ReleaseAsync(hold)).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>
    /// Nothing about the hold itself changes here, so only a second look at the warnings under the lock can stop it.
    /// </summary>
    [Theory]
    [InlineData(OrderHoldWarning.OpenDispute)]
    [InlineData(OrderHoldWarning.NotFullyPaid)]
    [InlineData(OrderHoldWarning.Refunded)]
    [InlineData(OrderHoldWarning.MissingStock)]
    [InlineData(OrderHoldWarning.PendingPostPurchaseCharge)]
    [InlineData(OrderHoldWarning.PostPurchaseItemMissing)]
    public async Task Release_SomethingToCheckAppearsWhileItIsBeingReleased_IsRefused(OrderHoldWarning warning)
    {
        await SeedAsync();
        await PlaceAsync();
        var seen = await GetHoldAsync();
        var publisher = new RunOncePublisher(
            _fixture.GetService<IMerchelloNotificationPublisher>(), db => CauseAsync(db, warning), _fixture);

        var result = await CreateService(publisher).ReleaseAsync(Parameters(seen));
        _fixture.DbContext.ChangeTracker.Clear();

        AssertRefused(result);
        var hold = await GetHoldAsync();
        hold.Version.ShouldBe(seen.Version);
        hold.Warnings.ShouldBe([warning]);
        (await ReleaseAsync(hold)).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>
    /// The dispute webhook holds the invoice lock while the release waits for it.
    /// </summary>
    [Fact]
    public async Task Release_WaitsWhileADisputeIsRecorded_IsRefused()
    {
        await SeedAsync();
        await PlaceAsync();
        var hold = await GetHoldAsync();

        Task<CrudResult<OrderStatus?>> release = null!;
        await InvoicePaymentLocks.ExecuteLockedAsync(_invoiceId, async () =>
        {
            using (ExecutionContext.SuppressFlow())
            {
                release = Task.Run(async () =>
                {
                    using var scope = _fixture.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IOrderHoldService>().ReleaseAsync(Parameters(hold));
                });
            }

            await Task.Delay(1000);
            (await _fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
            { ProviderAlias = "manual", DisputeId = "dp_1", InvoiceId = _invoiceId, Reason = "fraudulent" })).Success.ShouldBeTrue();
        });
        _fixture.DbContext.ChangeTracker.Clear();

        AssertRefused(await release);
        (await GetHoldAsync()).Warnings.ShouldBe([OrderHoldWarning.OpenDispute]);
    }

    [Fact]
    public async Task Release_OrderThatIsNotOnHold_ChangesNothing()
    {
        await SeedAsync();

        AssertRefused(await _holds.ReleaseAsync(new ReleaseOrderHoldParameters { OrderId = _orderId, HoldVersion = "", Reason = "x" }));

        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task Release_ToAStatusTheCallerNames_KeepsTheStaffReasonInside()
    {
        await SeedAsync();
        await PlaceAsync();
        var hold = await GetHoldAsync();
        ReleaseOrderHoldParameters To(OrderStatus status) => new()
        {
            OrderId = _orderId,
            HoldVersion = hold.Version,
            AcknowledgedWarnings = hold.Warnings,
            NewStatus = status,
            Reason = "Buyer called back",
            PublicReason = "We are packing it now"
        };

        AssertRefusedWithoutChange(await _holds.ReleaseAsync(To(OrderStatus.OnHold)));
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);

        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        (await CreateService(publisher).ReleaseAsync(To(OrderStatus.Processing))).ResultObject.ShouldBe(OrderStatus.Processing);

        _fixture.DbContext.ChangeTracker.Clear();
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
        publisher.Published.OfType<OrderStatusChangedNotification>().Single().Reason.ShouldBe("We are packing it now");
    }

    private static void AssertRefusedWithoutChange(CrudResult<OrderStatus?> result)
    {
        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ReleaseAndPlace_NeedAReason(string reason)
    {
        await SeedAsync();
        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = reason })).Success.ShouldBeFalse();
        await PlaceAsync();

        (await _holds.ReleaseAsync(new ReleaseOrderHoldParameters
        { OrderId = _orderId, HoldVersion = (await GetHoldAsync()).Version, Reason = reason })).Success.ShouldBeFalse();

        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false, OrderHoldSource.Unknown)]
    [InlineData(true, OrderHoldSource.Dispute)]
    public async Task HoldFromBeforeTheUpgrade_IsShownAndCanBeReleased(bool isDisputed, OrderHoldSource expected)
    {
        await SeedAsync();
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.OnHold));
        await _fixture.DbContext.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDisputed, isDisputed));

        var hold = await GetHoldAsync();

        hold.Source.ShouldBe(expected);
        hold.PlacedAtUtc.ShouldBeNull();
        (await ReleaseAsync(hold)).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task Source_FollowsWhoHoldsTheOrder()
    {
        await SeedAsync();

        await HoldAsync(OrderHoldOwner.PostPurchase);
        (await GetHoldAsync()).Source.ShouldBe(OrderHoldSource.PostPurchase);
        await HoldAsync(OrderHoldOwner.FulfilmentProvider);
        (await GetHoldAsync()).Source.ShouldBe(OrderHoldSource.FulfilmentProvider);
        await HoldAsync(OrderHoldOwner.Staff, "Custom status assigned: Fraud review");
        var automatic = await GetHoldAsync();
        automatic.Source.ShouldBe(OrderHoldSource.System);
        automatic.Reason.ShouldBe("Custom status assigned: Fraud review");
    }

    /// <summary>
    /// A late payment leaves a mark on the order for good. It explains the hold it placed, not a later one.
    /// </summary>
    [Fact]
    public async Task LatePaymentHold_ItemsHaveNoStock_WaitsForStockAndGoesOnOnceItArrives()
    {
        await SeedAsync(stock: 0);
        await EditOrderAsync(order =>
        {
            order.Status = OrderStatus.Cancelled;
            OrderHoldState.SetStatus(order, OrderStatus.OnHold);
            order.ExtendedData["LatePaymentHold"] = true;
            UnreservedStock.Set(order, order.LineItems!.Select(li => KeyValuePair.Create(li.Id, li.Quantity)));
        });
        var hold = await GetHoldAsync();
        hold.Source.ShouldBe(OrderHoldSource.LatePayment);
        hold.Warnings.ShouldBe([OrderHoldWarning.MissingStock]);
        hold.ReleaseStatus.ShouldBe(OrderStatus.AwaitingStock);

        (await ReleaseAsync(hold)).ResultObject.ShouldBe(OrderStatus.AwaitingStock);

        await PlaceAsync("Called the customer");
        (await GetHoldAsync()).Source.ShouldBe(OrderHoldSource.Staff);

        // Stock that arrives during a hold promotes nothing, so the release has to look for it.
        await _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(pw => pw.Stock, 5));
        (await ReleaseAsync(await GetHoldAsync())).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>A subscription renewal that finds no stock is held without a backorder or late payment mark.</summary>
    [Fact]
    public async Task Hold_WarehouseHasTooFewItems_WarnsAboutStock()
    {
        await SeedAsync(stock: 1, quantity: 2);
        await PlaceAsync();

        var hold = await GetHoldAsync();

        hold.Warnings.ShouldBe([OrderHoldWarning.MissingStock]);
        hold.ReleaseStatus.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Theory]
    [InlineData(null, OrderHoldWarning.NotFullyPaid)]
    [InlineData(40, OrderHoldWarning.NotFullyPaid)]
    [InlineData(100, null)]
    public async Task Hold_WarnsWhenTheOrderIsNotPaidInFull(int? paid, OrderHoldWarning? expected)
    {
        await SeedAsync(paid: paid);
        await PlaceAsync();

        var hold = await GetHoldAsync();

        hold.IsPaid.ShouldBe(expected == null);
        hold.Warnings.ShouldBe(expected is { } warning ? [warning] : []);
    }

    [Fact]
    public async Task Hold_MoneyWasRefunded_Warns()
    {
        await SeedAsync();
        var refund = _fixture.CreateDataBuilder().CreatePayment(await _fixture.DbContext.Invoices.SingleAsync(), -100m);
        refund.PaymentType = PaymentType.Refund;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await PlaceAsync();

        (await GetHoldAsync()).Warnings.ShouldBe([OrderHoldWarning.Refunded]);
    }

    [Fact]
    public async Task Hold_PostPurchasePaymentIsUnsettledOrHasNoItem_Warns()
    {
        await SeedAsync();
        await PlaceAsync();
        var invoice = await _fixture.DbContext.Invoices.SingleAsync();
        PostPurchaseInvoiceState.WritePendingCharge(invoice.ExtendedData, CreatePendingCharge(invoice));
        invoice.ExtendedData[PostPurchaseInvoiceState.NeedsReviewKey] = true;
        await _fixture.DbContext.SaveChangesAsync();

        (await GetHoldAsync()).Warnings.ShouldBe(
            [OrderHoldWarning.PendingPostPurchaseCharge, OrderHoldWarning.PostPurchaseItemMissing]);
    }

    /// <summary>A custom status that means "on hold" would keep showing a released order as held.</summary>
    [Theory]
    [InlineData(OrderStatus.OnHold, true)]
    [InlineData(OrderStatus.ReadyToFulfill, false)]
    public async Task Release_RemovesOnlyALabelThatMeansOnHold(OrderStatus mappedStatus, bool isRemoved)
    {
        await SeedAsync();
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var label = (await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "label", Name = "Label", MappedOrderStatus = mappedStatus })).ResultObject!;
        await PlaceAsync();
        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters { OrderId = _orderId, CustomOrderStatusId = label.Id }))
            .Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await ReleaseAsync(await GetHoldAsync())).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);

        (await LoadOrderAsync()).CustomOrderStatusId.ShouldBe(isRemoved ? null : label.Id);
    }

    /// <summary>The order page offers to change the real status too. Without the hold on screen it must not end it.</summary>
    [Fact]
    public async Task CustomStatus_OrderWasHeldSinceThePageWasOpened_LeavesTheHold()
    {
        await SeedAsync();
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var label = (await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "packing", Name = "Packing", MappedOrderStatus = OrderStatus.Processing })).ResultObject!;
        await PlaceAsync();
        AssignCustomOrderStatusParameters Assign(OrderStatus seen) => new()
        { OrderId = _orderId, CustomOrderStatusId = label.Id, SyncMappedOrderStatus = true, ExpectedOrderStatus = seen };

        var stale = await customStatuses.AssignToOrderAsync(Assign(OrderStatus.ReadyToFulfill));

        stale.Success.ShouldBeFalse();
        stale.Messages.ShouldHaveSingleItem().Message!.ShouldContain("On Hold");
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.OnHold);
        order.CustomOrderStatusId.ShouldBeNull();

        (await customStatuses.AssignToOrderAsync(Assign(OrderStatus.OnHold))).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        order = await LoadOrderAsync();
        order.Status.ShouldBe(OrderStatus.OnHold);
        order.CustomOrderStatusId.ShouldBe(label.Id);
    }

    /// <summary>
    /// Every caller goes through this service, so none of them can end a hold with a label. Cancelling still works.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Processing, OrderStatus.OnHold, true)]
    [InlineData(OrderStatus.OnHold, OrderStatus.OnHold, false)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Cancelled, false)]
    public async Task CustomStatus_OrderIsOnHold_ChangesOnlyTheLabelUnlessItCancels(
        OrderStatus mapped, OrderStatus expected, bool isReported)
    {
        await SeedAsync();
        await PlaceAsync();
        var label = await CreateCustomStatusAsync("Internal label", mapped);

        var result = await _fixture.GetService<ICustomOrderStatusService>().AssignToOrderAsync(new AssignCustomOrderStatusParameters
        { OrderId = _orderId, CustomOrderStatusId = label.Id, SyncMappedOrderStatus = true });
        _fixture.DbContext.ChangeTracker.Clear();

        result.Success.ShouldBeTrue();
        result.ResultObject!.IsHeldDespiteCustomStatus().ShouldBe(isReported);
        result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Warning).ShouldBe(isReported);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(expected);
        order.CustomOrderStatusId.ShouldBe(label.Id);
    }

    [Fact]
    public async Task CustomStatus_BulkActionOnAHeldAndAReadyOrder_SaysHowManyStayedOnHold()
    {
        await SeedAsync();
        await PlaceAsync();
        var heldInvoiceId = _invoiceId;
        await SeedAsync();
        var label = await CreateCustomStatusAsync("Packing", OrderStatus.Processing);

        var result = (await _fixture.GetService<IOrderOpsService>().BulkAssignCustomStatusAsync(new BulkOrderCustomStatusParameters
        { InvoiceIds = [heldInvoiceId, _invoiceId], CustomOrderStatusId = label.Id })).ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        result.SucceededCount.ShouldBe(2);
        result.StayedOnHoldCount.ShouldBe(1);
        result.Items.Single(i => i.StayedOnHold).InvoiceId.ShouldBe(heldInvoiceId);
        (await LoadOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == heldInvoiceId)).Status.ShouldBe(OrderStatus.OnHold);
    }

    /// <summary>
    /// The reason for an order status is printed in the customer's email, and the internal notes go to suppliers.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.OnHold, null)]
    [InlineData(OrderStatus.OnHold, "Address on a fraud list")]
    [InlineData(OrderStatus.Processing, "Address on a fraud list")]
    [InlineData(OrderStatus.Cancelled, "Address on a fraud list")]
    public async Task CustomStatus_NameAndReasonStayInTheBackoffice(OrderStatus mapped, string? reason)
    {
        await SeedAsync();
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var services = _fixture.CreateScope().ServiceProvider;
        var customStatuses = ActivatorUtilities.CreateInstance<CustomOrderStatusService>(
            services, publisher, ActivatorUtilities.CreateInstance<InvoiceService>(services, publisher));
        var label = await CreateCustomStatusAsync("Fraud review", mapped);

        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        { OrderId = _orderId, CustomOrderStatusId = label.Id, SyncMappedOrderStatus = true, Reason = reason })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var change = publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem();
        (change.Reason ?? "").ShouldNotContain("fraud", Case.Insensitive);
        var order = await LoadOrderAsync();
        order.Status.ShouldBe(mapped);
        order.InternalNotes.ShouldBeNull();
        $"{order.CancellationReason} {order.Invoice!.CancellationReason}".ShouldNotContain("fraud", Case.Insensitive);
        if (mapped == OrderStatus.OnHold)
        {
            (await GetHoldAsync()).Reason.ShouldBe(reason ?? "Custom status assigned: Fraud review");
        }
    }

    [Fact]
    public async Task Dispute_ItsTextStaysInTheBackoffice()
    {
        await SeedAsync();
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var handler = new PaymentDisputeOrderHoldHandler(
            ActivatorUtilities.CreateInstance<InvoiceService>(_fixture.CreateScope().ServiceProvider, publisher),
            NullLogger<PaymentDisputeOrderHoldHandler>.Instance);

        await handler.HandleAsync(
            new PaymentDisputeOpenedNotification(await _fixture.DbContext.Payments.AsNoTracking().SingleAsync(), "dp_1", "fraudulent"), default);
        _fixture.DbContext.ChangeTracker.Clear();

        publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem().Reason.ShouldBeNull();
        (await LoadOrderAsync()).InternalNotes.ShouldBeNull();
        (await GetHoldAsync()).Reason.ShouldBe("Payment disputed (dp_1): fraudulent");
    }

    [Theory]
    [InlineData(nameof(OrderHoldOwner.PostPurchase))]
    [InlineData(nameof(OrderHoldOwner.FulfilmentProvider))]
    public async Task Place_OrderIsHeldForAShortTime_TakesTheHoldOver(string owner)
    {
        await SeedAsync(status: OrderStatus.AwaitingStock);
        await HoldAsync(Enum.Parse<OrderHoldOwner>(owner));
        (await LoadOrderAsync()).CanBePutOnHold().ShouldBeTrue();

        await PlaceAsync("Fraud check");

        var order = await LoadOrderAsync();
        order.IsOnTemporaryHold().ShouldBeFalse();
        order.CanBePutOnHold().ShouldBeFalse();
        var hold = await GetHoldAsync();
        hold.Source.ShouldBe(OrderHoldSource.Staff);
        hold.ReleaseStatus.ShouldBe(OrderStatus.AwaitingStock);
    }

    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.OnHold)]
    public async Task Place_OrderCannotBeStopped_IsRefused(OrderStatus status)
    {
        await SeedAsync(status: status);

        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = "x" })).Success.ShouldBeFalse();

        (await LoadOrderAsync()).Status.ShouldBe(status);
    }

    private async Task<CustomOrderStatus> CreateCustomStatusAsync(string name, OrderStatus mapped) =>
        (await _fixture.GetService<ICustomOrderStatusService>().CreateAsync(new CreateCustomOrderStatusParameters
        { Alias = "custom", Name = name, MappedOrderStatus = mapped })).ResultObject!;

    private static async Task CauseAsync(Merchello.Core.Data.MerchelloDbContext db, OrderHoldWarning warning)
    {
        var payment = await db.Payments.SingleAsync();
        var invoice = await db.Invoices.SingleAsync();
        switch (warning)
        {
            case OrderHoldWarning.OpenDispute:
                payment.IsDisputed = true;
                break;
            case OrderHoldWarning.NotFullyPaid:
                payment.Amount = 40m;
                break;
            case OrderHoldWarning.Refunded:
                payment.PaymentType = PaymentType.Payment;
                db.Payments.Add(new Payment
                {
                    InvoiceId = invoice.Id,
                    Amount = -100m,
                    CurrencyCode = payment.CurrencyCode,
                    PaymentType = PaymentType.Refund,
                    PaymentSuccess = true,
                    ParentPaymentId = payment.Id
                });
                break;
            case OrderHoldWarning.MissingStock:
                (await db.ProductWarehouses.SingleAsync()).Stock = 0;
                break;
            case OrderHoldWarning.PendingPostPurchaseCharge:
                PostPurchaseInvoiceState.WritePendingCharge(invoice.ExtendedData, CreatePendingCharge(invoice));
                break;
            case OrderHoldWarning.PostPurchaseItemMissing:
                invoice.ExtendedData[PostPurchaseInvoiceState.NeedsReviewKey] = true;
                break;
        }
    }

    private static PostPurchasePendingCharge CreatePendingCharge(Invoice invoice) => new()
    {
        ProviderAlias = "stripe",
        Amount = 20m,
        InvoiceTotal = invoice.Total,
        StartedUtc = DateTime.UtcNow,
        UpsellRuleId = Guid.NewGuid(),
        ProductId = Guid.NewGuid(),
        Quantity = 1
    };

    private IOrderHoldService CreateService(IMerchelloNotificationPublisher publisher)
    {
        var services = _fixture.CreateScope().ServiceProvider;
        return ActivatorUtilities.CreateInstance<OrderHoldService>(
            services, ActivatorUtilities.CreateInstance<InvoiceService>(services, publisher));
    }

    private static ReleaseOrderHoldParameters Parameters(OrderHold hold) => new()
    {
        OrderId = hold.OrderId,
        HoldVersion = hold.Version,
        AcknowledgedWarnings = hold.Warnings,
        Reason = "Checked with the bank",
        AuthorId = Guid.NewGuid(),
        AuthorName = "Alex Releaser"
    };

    private async Task<CrudResult<OrderStatus?>> ReleaseAsync(OrderHold hold)
    {
        var result = await _holds.ReleaseAsync(Parameters(hold));
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task PlaceAsync(string reason = "Check first")
    {
        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = _orderId, Reason = reason, AuthorName = "Sam Placer" }))
            .ResultObject.ShouldBe(OrderStatus.OnHold);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task HoldAsync(OrderHoldOwner owner, string? reason = null)
    {
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        { OrderId = _orderId, NewStatus = OrderStatus.OnHold, RequestedBy = owner, Reason = reason })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static void AssertRefused(CrudResult<OrderStatus?> result)
    {
        result.ResultObject.ShouldBeNull();
        result.Messages.ShouldHaveSingleItem().ResultMessageType.ShouldBe(ResultMessageType.Warning);
    }

    private async Task<OrderHold> GetHoldAsync() => (await _holds.GetHoldsAsync(_invoiceId)).ShouldHaveSingleItem();

    private async Task<Order> LoadOrderAsync() =>
        await _fixture.DbContext.Orders.AsNoTracking().Include(o => o.Invoice).SingleAsync(o => o.Id == _orderId);

    private Task RemoveRecordAsync() =>
        _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ProtectedExtendedDataJson, (string?)null));

    private async Task EditOrderAsync(Action<Order> edit)
    {
        edit(await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync());
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SeedAsync(OrderStatus status = OrderStatus.ReadyToFulfill, int stock = 10, int quantity = 1, int? paid = 100)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock);
        var invoice = data.CreateInvoice(total: 100m);
        var order = data.CreateOrder(invoice, warehouse, status: status);
        data.CreateLineItem(order, product: product, quantity: quantity, amount: 100m, taxRate: 0m);
        if (paid is { } amount)
        {
            data.CreatePayment(invoice, amount);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (_invoiceId, _orderId) = (invoice.Id, order.Id);
    }

    /// <summary>Changes the order after the checks of a release, just before it is written.</summary>
    private sealed class RunOncePublisher(
        IMerchelloNotificationPublisher inner,
        Func<Merchello.Core.Data.MerchelloDbContext, Task> change,
        ServiceTestFixture fixture) : IMerchelloNotificationPublisher
    {
        private bool _done;

        public Task PublishAsync<T>(T notification, CancellationToken cancellationToken = default) where T : INotification =>
            inner.PublishAsync(notification, cancellationToken);

        public async Task<bool> PublishCancelableAsync<T>(T notification, CancellationToken cancellationToken = default)
            where T : ICancelableNotification
        {
            if (!_done)
            {
                _done = true;
                await using var db = fixture.CreateDbContext();
                await change(db);
                await db.SaveChangesAsync(cancellationToken);
            }

            return await inner.PublishCancelableAsync(notification, cancellationToken);
        }
    }
}
