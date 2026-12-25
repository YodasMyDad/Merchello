using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>What happens to an unsent order afterwards: shipments by hand, refunds that fail, holds and closing.</summary>
public partial class UnsentPaidOrderTests
{
    public enum Route { Retry, AutomaticRetry, Job, NextPayment, Automation, HoldEnds }

    /// <summary>Staff packed the goods themselves. The provider would send all of them once more.</summary>
    [Theory]
    [InlineData(Route.Retry)]
    [InlineData(Route.AutomaticRetry)]
    [InlineData(Route.Job)]
    [InlineData(Route.NextPayment)]
    [InlineData(Route.Automation)]
    [InlineData(Route.HoldEnds)]
    public async Task OrderHasAShipmentMadeByHand_OnlyAManualReleaseSendsItToTheProvider(Route route)
    {
        var orderId = route == Route.Automation
            ? await CreateOrderAsync(waiting: Waiting.ManualRelease)
            : await CreateUnsentOrderAsync();
        var before = await ReadAsync(orderId);
        await AddShipmentAsync(orderId);

        var message = await SendAsync(orderId, route);

        _provider.SubmittedOrders.ShouldBeEmpty();
        var after = await ReadAsync(orderId);
        (after.Status, after.FulfilmentErrorMessage, after.FulfilmentRetryCount)
            .ShouldBe((before.Status, before.FulfilmentErrorMessage, before.FulfilmentRetryCount));
        if (route is Route.Retry or Route.Automation)
        {
            message.ShouldNotBeNull().ShouldContain("already has a shipment");
        }

        await _fixture.DbContext.Shipments.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ShipmentStatus.Cancelled));
        await SendAsync(orderId, route);
        _provider.SubmittedOrders.Count.ShouldBe(1, "the shipment was cancelled");
    }

    /// <summary>Staff see the shipment and decide themselves, also after the provider refused the order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderHasAShipment_StaffReleaseIt_ItIsSentOnce_WithoutASecondShipment(bool wasRefusedBefore)
    {
        var orderId = await CreateOrderAsync(waiting: Waiting.ManualRelease);
        if (wasRefusedBefore)
        {
            _provider.NextSubmitOrderResult = FulfilmentOrderResult.Refused("Try again later");
            (await ReleaseAsync(orderId)).Success.ShouldBeFalse();
            _provider.NextSubmitOrderResult = null;
            _provider.SubmittedOrders.Clear();
        }

        await AddShipmentAsync(orderId);

        (await ReleaseAsync(orderId)).Success.ShouldBeTrue();
        await ReleaseAsync(orderId);

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await _fixture.DbContext.Shipments.CountAsync(s => s.OrderId == orderId)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedOrderHasAShipment_StaffReleaseIt_TheyHaveToAskFirst(bool recognisesRepeatedOrders)
    {
        _provider.RecognisesRepeatedOrders = recognisesRepeatedOrders;
        var orderId = await CreateInterruptedOrderAsync(Waiting.ManualRelease);
        await AddShipmentAsync(orderId);

        (await ReleaseAsync(orderId)).Messages.Single().Message.ShouldNotBeNull().ShouldContain("not certain");
        (await ReleaseAsync(orderId)).Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();

        (await ReleaseAsync(orderId, isConfirmed: true)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>20 paid and 5 paid back, then another payment. Only the one that completes the order sends it.</summary>
    [Theory]
    [InlineData(25, false, 1)]
    [InlineData(20, false, 0)]
    [InlineData(25, true, 0)]
    public async Task PaymentAfterAPartialRefund_SendsTheOrderWhenNothingIsLeftToPay(int amount, bool isDisputed, int expected)
    {
        var orderId = await CreateOrderAsync();
        var first = await PaymentOfAsync(orderId);
        await _fixture.DbContext.Payments.Where(p => p.Id == first.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 20m).SetProperty(p => p.IsDisputed, isDisputed));
        await RefundAsync(orderId, 5m);
        var data = _fixture.CreateDataBuilder();
        var second = data.CreatePayment(await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == first.InvoiceId), amount);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await Handler().HandleAsync(new PaymentCreatedNotification(second), CancellationToken.None);

        _provider.SubmittedOrders.Count.ShouldBe(expected);
    }

    [Fact]
    public async Task OneOfTwoItemsWasShippedByHand_RetryOrdersNothing()
    {
        var orderId = await CreateUnsentOrderAsync();
        await _fixture.DbContext.LineItems.Where(l => l.OrderId == orderId).ExecuteUpdateAsync(s => s.SetProperty(l => l.Quantity, 2));
        await ShipByHandAsync(orderId, quantity: 1);

        var result = await _submissions.RetryOrderAsync(orderId);

        result.Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();
        (await ReadAsync(orderId)).Status.ShouldBe(OrderStatus.PartiallyShipped);
    }

    /// <summary>The provider refused the order, so staff sent it themselves.</summary>
    [Fact]
    public async Task RefusedOrderHasAShipmentMadeByHand_IsNotRetried()
    {
        var orderId = await CreateRefusedOrderAsync();
        await AddShipmentAsync(orderId);

        (await _fulfilment.GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeFalse();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldBe("Try again later");
    }

    /// <summary>
    /// An attempt was interrupted and staff made a shipment since. Even a provider that recognises the order must not get it
    /// again, and staff have to know that it may be there.
    /// </summary>
    [Fact]
    public async Task InterruptedOrderHasAShipmentMadeByHand_StaffAreTold_AndItIsNeverSent()
    {
        _provider.RecognisesRepeatedOrders = true;
        var orderId = await CreateInterruptedOrderAsync();
        await AddShipmentAsync(orderId);
        await MakeOlderAsync(orderId);

        await RunJobAsync();

        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("not certain");
        (await _fulfilment.GetOrdersReadyForRetryAsync()).ShouldBeEmpty();
        var confirmed = await _submissions.RetryOrderAsync(
            new RetryFulfilmentOrderParameters { OrderId = orderId, IsConfirmedNotReceived = true });
        confirmed.Messages.Single().Message.ShouldNotBeNull().ShouldContain("already has a shipment");
        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    /// <summary>The bank sends the refund back, so the customer has paid and waits for the goods.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FullRefundFailsLater_OrderIsSentOnce(bool failedAtTheProvider, bool jobRanBeforeTheRefundFailed)
    {
        var orderId = failedAtTheProvider ? await CreateRefusedOrderAsync() : await CreateUnsentOrderAsync();
        var text = (await ReadAsync(orderId)).FulfilmentErrorMessage;
        await RefundAsync(orderId, 15m);
        await RefundAsync(orderId, 25m);
        await MakeOlderAsync(orderId);
        if (jobRanBeforeTheRefundFailed)
        {
            await RunJobAsync();
            (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("refunded in full");
        }

        await FailRefundsAsync(orderId, InvoicePaymentStatus.Paid);

        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldBe(text, "it says again what it said before the refund");
        for (var i = 0; i < 2; i++)
        {
            await MakeOlderAsync(orderId);
            await RunJobAsync();
        }

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldBeNull();
    }

    /// <summary>Staff started to pack the refunded order themselves. A failed refund must not send it to the provider as well.</summary>
    [Fact]
    public async Task FullRefundFailsLater_StaffStartedToProcessTheOrder_JobLeavesIt()
    {
        var orderId = await CreateUnsentOrderAsync();
        await RefundAsync(orderId, 40m);
        await RunJobAsync();
        await SetStatusAsync(orderId, OrderStatus.Processing);

        await FailRefundsAsync(orderId, InvoicePaymentStatus.Paid);
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task FullRefundFailsLater_OrderMayBeAtTheProvider_StaffStillHaveToAskFirst()
    {
        var orderId = await CreateInterruptedOrderAsync();
        await RefundAsync(orderId, 40m);
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        await FailRefundsAsync(orderId, InvoicePaymentStatus.Paid);
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("not certain");
        order.FulfilmentErrorMessage.ShouldNotContain("refunded");
        (await ShowToStaffAsync(order.InvoiceId)).FulfilmentNeedsConfirmation.ShouldBeTrue();
        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeFalse();
        (await _submissions.RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId, IsConfirmedNotReceived = true }))
            .Success.ShouldBeTrue();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>Only one of two refunds came back. The rest is money that staff gave back.</summary>
    [Fact]
    public async Task OneOfTwoRefundsFailsLater_OrderIsSent()
    {
        var orderId = await CreateUnsentOrderAsync();
        await RefundAsync(orderId, 15m);
        await RefundAsync(orderId, 25m);
        await RunJobAsync();

        await FailRefundsAsync(orderId, InvoicePaymentStatus.PartiallyRefunded, count: 1);
        await MakeOlderAsync(orderId);
        await RunJobAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>The job read that the invoice is refunded, and the refund fails before the job stops the order.</summary>
    [Fact]
    public async Task FullRefundFailsWhileTheJobStopsTheOrder_OrderIsNotStoppedForEver()
    {
        var orderId = await CreateUnsentOrderAsync();
        await RefundAsync(orderId, 40m);
        var seen = await ReadAsync(orderId);
        await FailRefundsAsync(orderId, InvoicePaymentStatus.Paid);

        var stopped = await UnsentOrder.StopAfterRefundAsync(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), _fixture.GetService<IPaymentService>(), seen, "Belts Co", CancellationToken.None);

        stopped.ShouldBeNull();
        await RunJobAsync();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>Nothing may still say that Merchello tries again. What the provider answered stays.</summary>
    [Theory]
    [InlineData(OrderStatus.Cancelled, false, false)]
    [InlineData(OrderStatus.Cancelled, false, true)]
    [InlineData(OrderStatus.Cancelled, true, true)]
    [InlineData(OrderStatus.Shipped, false, false)]
    [InlineData(OrderStatus.Shipped, false, true)]
    [InlineData(OrderStatus.Shipped, true, true)]
    [InlineData(OrderStatus.Completed, false, false)]
    public async Task OrderIsClosed_TextAboutSendingItGoesAway(OrderStatus status, bool failedAtTheProvider, bool isRefunded)
    {
        var orderId = failedAtTheProvider ? await CreateRefusedOrderAsync() : await CreateUnsentOrderAsync();
        if (isRefunded)
        {
            await RefundAsync(orderId, 40m);
            await MakeOlderAsync(orderId);
            await RunJobAsync();
            (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("refunded in full");
        }

        if (status == OrderStatus.Cancelled)
        {
            await SetStatusAsync(orderId, status);
        }
        else
        {
            var shipmentId = await ShipByHandAsync(orderId, quantity: 1);
            if (status == OrderStatus.Completed)
            {
                (await _fixture.GetService<IShipmentService>().UpdateShipmentStatusAsync(
                    new UpdateShipmentStatusParameters { ShipmentId = shipmentId, NewStatus = ShipmentStatus.Delivered })).Success.ShouldBeTrue();
            }
        }

        var order = await ReadAsync(orderId);
        (order.Status, (await ShowToStaffAsync(order.InvoiceId)).FulfilmentErrorMessage)
            .ShouldBe((status, failedAtTheProvider ? "Try again later" : null));
        order.ExtendedData.ShouldNotContainKey("Fulfilment:NotSent");
        order.FulfilmentRetryCount.ShouldBe(failedAtTheProvider ? 1 : 0);
    }

    /// <summary>The provider was deleted after the stop. Staff asked it and confirm that it does not have the order.</summary>
    [Fact]
    public async Task ProviderIsDeletedAfterTheStop_ConfirmationOfStaffCounts()
    {
        var orderId = await CreateInterruptedOrderAsync();
        await RefundAsync(orderId, 40m);
        await MakeOlderAsync(orderId);
        await RunJobAsync();
        // Deleting a provider does this. Another one serves the warehouse now.
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FulfilmentProviderConfigurationId, (Guid?)null));

        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeFalse();
        _provider.SubmittedOrders.ShouldBeEmpty();
        var result = await _submissions.RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId, IsConfirmedNotReceived = true });

        result.Success.ShouldBeTrue(string.Join("|", result.Messages.Select(m => m.Message)));
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>Staff send a refunded order and the provider fails for a moment. They have to see why.</summary>
    [Fact]
    public async Task StaffSendARefundedOrder_ProviderFails_ItsErrorStays()
    {
        var orderId = await CreateUnsentOrderAsync();
        await RefundAsync(orderId, 40m);
        await RunJobAsync();
        _provider.NextSubmitOrderResult = FulfilmentOrderResult.Refused("Try again later");
        (await _submissions.RetryOrderAsync(orderId)).Success.ShouldBeFalse();
        _provider.NextSubmitOrderResult = null;
        _provider.SubmittedOrders.Clear();

        for (var i = 0; i < 2; i++)
        {
            await MakeOlderAsync(orderId);
            await RunJobAsync();
            await _submissions.RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId, IsAutomatic = true });
        }

        _provider.SubmittedOrders.ShouldBeEmpty();
        var text = (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull();
        text.ShouldStartWith("Try again later");
        text.Split("refunded in full").Length.ShouldBe(2, "it is said once");
    }

    /// <summary>Stock arrives for a paid backorder of which staff paid back a part.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task BackorderIsPromoted_ItIsSent(int refunded)
    {
        var orderId = await CreateOrderAsync(waiting: Waiting.WaitingForStock);
        var data = _fixture.CreateDataBuilder();
        var order = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == orderId);
        var product = data.CreateProduct("Belt", data.CreateProductRoot("Belt"), 40m);
        data.CreateProductWarehouse(product, await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == order.WarehouseId), stock: 5);
        order.LineItems!.Single().ProductId = product.Id;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        if (refunded > 0)
        {
            await RefundAsync(orderId, refunded);
        }

        (await _fixture.GetService<IBackorderPromotionService>().PromoteAwaitingStockOrdersAsync(product.Id, order.WarehouseId)).ShouldBe(1);

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(orderId)).Status.ShouldBe(OrderStatus.Processing);
    }

    public enum Refund { OnlyMoney, GoodsTakenOff, OneOfTwoTakenOff, NothingPaidBackYet, Disputed, AfterALatePayment, AfterALatePaymentSettled, Everything }

    /// <summary>
    /// Staff end a hold after they paid back a part. The order goes to the provider when it is settled and there is
    /// something to send, and the button says so before.
    /// </summary>
    [Theory]
    [InlineData(Refund.OnlyMoney, 1)]
    [InlineData(Refund.OneOfTwoTakenOff, 1)]
    [InlineData(Refund.AfterALatePaymentSettled, 1)]
    [InlineData(Refund.GoodsTakenOff, 0)]
    [InlineData(Refund.NothingPaidBackYet, 0)]
    [InlineData(Refund.Disputed, 0)]
    [InlineData(Refund.AfterALatePayment, 0)]
    [InlineData(Refund.Everything, 0)]
    public async Task HoldEndsAfterARefund_OrderIsSentOnlyWhenItIsSettled(Refund refund, int expected)
    {
        var orderId = await CreateOrderAsync(waiting: Waiting.OnHold);
        var invoiceId = (await ReadAsync(orderId)).InvoiceId;
        await ChangeAsync(refund, orderId, invoiceId);
        var holds = _fixture.GetService<IOrderHoldService>();
        var hold = (await holds.GetHoldsAsync(invoiceId)).Single();
        var shown = await ShowToStaffAsync(invoiceId, [hold]);

        var release = await holds.ReleaseAsync(new ReleaseOrderHoldParameters
        {
            OrderId = orderId, HoldVersion = hold.Version, AcknowledgedWarnings = [.. hold.Warnings], Reason = "Agreed with the customer"
        });

        release.Success.ShouldBeTrue(string.Join("|", release.Messages.Select(m => m.Message)));
        _provider.SubmittedOrders.SelectMany(o => o.LineItems).Sum(l => l.Quantity).ShouldBe(expected);
        _provider.SubmittedOrders.Count.ShouldBe(expected);
        shown.Hold.ShouldNotBeNull().SubmitsToFulfilmentProvider.ShouldBe(expected == 1);
    }

    /// <summary>The order went on hold again before the end of the first hold was handled.</summary>
    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    public async Task HoldEndsAfterARefund_OrderWaitsAgain_IsNotSent(OrderStatus status)
    {
        var orderId = await CreateOrderAsync();
        await RefundAsync(orderId, 5m);
        var released = await ReadAsync(orderId);
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status));

        await SendAfterHoldAsync(released);

        _provider.SubmittedOrders.ShouldBeEmpty();
    }

    [Fact]
    public async Task HoldEndsAfterARefund_DatabaseFails_JobSendsTheOrder()
    {
        var orderId = await CreateOrderAsync();
        await RefundAsync(orderId, 5m);
        _failure.FailOrderUpdates();
        await SendAfterHoldAsync(await ReadAsync(orderId));
        _failure.End();
        (await ReadAsync(orderId)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("was not sent");
        await MakeOlderAsync(orderId);

        await RunJobAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>Claims, failed claims, the job, staff and payments on two servers.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task EverythingAtTheSameMoment_OrderGoesOutOnce(int seed)
    {
        var random = new Random(seed);
        var orderId = await CreateUnsentOrderAsync();
        var payment = await PaymentOfAsync(orderId);
        Route[] routes = [Route.Retry, Route.AutomaticRetry, Route.Job, Route.NextPayment];
        for (var round = 0; round < 4; round++)
        {
            _failure.FailOrderUpdates(random.Next(4), random.Next(3));
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => routes[random.Next(routes.Length)]).Select(route => Task.Run(async () =>
            {
                try
                {
                    await (route == Route.NextPayment
                        ? Handler().HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None)
                        : SendAsync(orderId, route));
                }
                catch (Exception ex) when (ex.GetBaseException().Message.Contains("connection to the database"))
                {
                }
            })));
            _failure.End();
            await MakeOlderAsync(orderId);
        }

        await RunJobAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
        var order = await ReadAsync(orderId);
        order.FulfilmentProviderReference.ShouldNotBeNull();
        order.FulfilmentErrorMessage.ShouldBeNull();
        order.ExtendedData.ShouldNotContainKey("Fulfilment:NotSent");
    }

    private async Task ChangeAsync(Refund refund, Guid orderId, Guid invoiceId)
    {
        var lines = _fixture.DbContext.LineItems.Where(l => l.OrderId == orderId);
        var invoices = _fixture.DbContext.Invoices.Where(i => i.Id == invoiceId);
        if (refund != Refund.NothingPaidBackYet)
        {
            await RefundAsync(orderId, refund == Refund.Everything ? 40m : 5m);
        }

        switch (refund)
        {
            case Refund.GoodsTakenOff:
                // What is left of the invoice belongs to another order.
                await lines.ExecuteDeleteAsync();
                await invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, 35m));
                break;
            case Refund.OneOfTwoTakenOff:
                // The line had two items before the edit, and one is left.
                await invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, 35m));
                break;
            case Refund.NothingPaidBackYet:
                await invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, 60m));
                break;
            case Refund.Disputed:
                await _fixture.DbContext.Payments.Where(p => p.InvoiceId == invoiceId && p.Amount > 0m && p.PaymentType == PaymentType.Payment)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDisputed, true));
                break;
            case Refund.AfterALatePayment:
            case Refund.AfterALatePaymentSettled:
                var order = await _fixture.DbContext.Orders.SingleAsync(o => o.Id == orderId);
                order.ExtendedData["LatePaymentHold"] = true;
                await _fixture.DbContext.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                if (refund == Refund.AfterALatePaymentSettled)
                {
                    await invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, 35m));
                }

                break;
        }
    }

    private async Task<string?> SendAsync(Guid orderId, Route route)
    {
        switch (route)
        {
            case Route.Retry:
                return (await _submissions.RetryOrderAsync(orderId)).Messages.FirstOrDefault()?.Message;
            case Route.AutomaticRetry:
                return (await _submissions.RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId, IsAutomatic = true }))
                    .Messages.FirstOrDefault()?.Message;
            case Route.Automation:
                return (await ReleaseAsync(orderId, isAutomatic: true)).Messages.FirstOrDefault()?.Message;
            case Route.NextPayment:
                await PayAsync(orderId);
                return null;
            case Route.HoldEnds:
                await SendAfterHoldAsync(await ReadAsync(orderId));
                return null;
            default:
                await RunJobAsync();
                return null;
        }
    }

    private Task<CrudResult<Order>> ReleaseAsync(Guid orderId, bool isAutomatic = false, bool isConfirmed = false) =>
        _submissions.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = orderId,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = true,
            IsAutomatic = isAutomatic,
            IsConfirmedNotReceived = isConfirmed
        });

    private Task SendAfterHoldAsync(Order released) =>
        ActivatorUtilities.CreateInstance<FulfilmentHoldReleaseHandler>(_fixture.ServiceProvider, _submissions).HandleAsync(
            new OrderStatusChangedNotification(released, OrderStatus.OnHold, OrderStatus.ReadyToFulfill, null), CancellationToken.None);

    private async Task<Guid> CreateRefusedOrderAsync()
    {
        var orderId = await CreateOrderAsync();
        _provider.NextSubmitOrderResult = FulfilmentOrderResult.Refused("Try again later");
        await PayAsync(orderId);
        _provider.NextSubmitOrderResult = null;
        _provider.SubmittedOrders.Clear();
        await MakeOlderAsync(orderId);
        return orderId;
    }

    /// <summary>The site stopped while the order was being sent to a provider that does not recognise it.</summary>
    private async Task<Guid> CreateInterruptedOrderAsync(Waiting? waiting = null)
    {
        var orderId = await CreateOrderAsync(waiting: waiting);
        var warehouseId = (await ReadAsync(orderId)).WarehouseId;
        var configId = await _fixture.DbContext.Warehouses.Where(w => w.Id == warehouseId).Select(w => w.FulfilmentProviderConfigurationId).SingleAsync();
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Status, OrderStatus.Processing)
            .SetProperty(o => o.FulfilmentProviderConfigurationId, configId));
        return orderId;
    }

    private async Task AddShipmentAsync(Guid orderId)
    {
        var data = _fixture.CreateDataBuilder();
        var order = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == orderId);
        data.CreateShipment(order, await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == order.WarehouseId));
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await MakeOlderAsync(orderId);
    }

    private async Task<Guid> ShipByHandAsync(Guid orderId, int quantity)
    {
        var lineId = await _fixture.DbContext.LineItems.Where(l => l.OrderId == orderId).Select(l => l.Id).SingleAsync();
        var result = await _fixture.GetService<IShipmentService>().CreateShipmentAsync(
            new CreateShipmentParameters { OrderId = orderId, LineItems = { [lineId] = quantity }, MarkAsShipped = true });
        result.Success.ShouldBeTrue(string.Join("|", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!.Id;
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        var changed = await _fixture.GetService<IInvoiceService>()
            .UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status });
        changed.Success.ShouldBeTrue(string.Join("|", changed.Messages.Select(m => m.Message)));
    }

    private async Task FailRefundsAsync(Guid orderId, InvoicePaymentStatus expected, int count = int.MaxValue)
    {
        var invoiceId = (await ReadAsync(orderId)).InvoiceId;
        var payments = _fixture.GetService<IPaymentService>();
        (await payments.GetInvoicePaymentStatusAsync(invoiceId)).ShouldBe(InvoicePaymentStatus.Refunded);
        var refunds = await _fixture.DbContext.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoiceId && p.ParentPaymentId != null)
            .ToListAsync();
        foreach (var refund in refunds.Take(count))
        {
            var failed = await payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
            {
                ProviderAlias = refund.PaymentProviderAlias!, RefundTransactionId = refund.TransactionId!
            });
            failed.Success.ShouldBeTrue(string.Join("|", failed.Messages.Select(m => m.Message)));
        }

        (await payments.GetInvoicePaymentStatusAsync(invoiceId)).ShouldBe(expected);
    }
}
