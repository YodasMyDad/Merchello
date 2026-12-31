using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>
/// The site stops between saving a payment and sending its order to the fulfilment provider. The order is sent later, once,
/// and only when it would have been sent at that moment.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedPaidOrderTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly InterruptedSite _site;
    private readonly PaymentService _payments;
    private readonly TestFulfilmentProvider _provider = new();

    public InterruptedPaidOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _site = new InterruptedSite(fixture);
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _site, _site.ScopeProvider);
    }

    public enum PaidBy { Gateway, CaptureReportedByGateway, CaptureByStaff, Staff, StaffForSeveral, Edit }

    public enum Waiting
    {
        OnHold, ForStock, Cancelled, InvoiceCancelled, Pickup, OnlyDigital, ManualRelease, NotFullyPaid, NoProvider, Processing, InParcel
    }

    [Theory]
    [InlineData(PaidBy.Gateway)]
    [InlineData(PaidBy.CaptureReportedByGateway)]
    [InlineData(PaidBy.CaptureByStaff)]
    [InlineData(PaidBy.Staff)]
    [InlineData(PaidBy.StaffForSeveral)]
    [InlineData(PaidBy.Edit)]
    public async Task TheSiteStopsAfterThePayment_TheJobSendsTheOrder_Once(PaidBy paidBy)
    {
        var order = await CreateOrderAsync();

        await PayAsync(order, paidBy, isInterrupted: true);
        (await StatusAsync(order)).ShouldBe(InvoicePaymentStatus.Paid);
        await RunJobAsync();
        _provider.SubmittedOrders.ShouldBeEmpty("the site that took the payment can still be busy with it");

        await RunJobLaterAsync();
        await RunJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(order)).Status.ShouldBe(OrderStatus.Processing);
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PaidBy.Gateway)]
    [InlineData(PaidBy.CaptureReportedByGateway)]
    [InlineData(PaidBy.CaptureByStaff)]
    [InlineData(PaidBy.Staff)]
    [InlineData(PaidBy.StaffForSeveral)]
    [InlineData(PaidBy.Edit)]
    public async Task NothingStops_TheOrderIsSentAtOnce_AndNotAgain(PaidBy paidBy)
    {
        var order = await CreateOrderAsync();

        await PayAsync(order, paidBy, isInterrupted: false);

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
        await RunJobLaterAsync();
        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheSiteStopsAfterSendingTheOrder_ItIsNotSentAgain()
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        await _fixture.GetService<IFulfilmentSubmissionService>().SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        });

        await RunJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    [Fact]
    public async Task TwoServersFindTheOrder_ItIsSentOnce()
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        await _site.LetTimePassAsync();

        await InterruptedSite.RunAtOnceAsync(RunJobAsync, RunJobAsync);

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    [Theory]
    [CombinatorialWaiting]
    public async Task TheOrderWaitsForAReason_ItIsNotSent(Waiting waiting)
    {
        var order = await CreateOrderAsync(waiting);
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true, amount: waiting == Waiting.NotFullyPaid ? 10m : 40m);
        await ChangeAsync(order, waiting);
        var before = (await ReadAsync(order)).Status;

        await RunJobLaterAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await ReadAsync(order)).Status.ShouldBe(before);
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("refunded", "Retry Fulfilment")]
    [InlineData("partly refunded", "put the order on hold")]
    [InlineData("changed by staff", "put the order on hold")]
    public async Task RefundedOrChangedInTheMeantime_IsLeftAlone_AndStaffAreTold(string change, string howToSend)
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        if (change == "changed by staff")
        {
            var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == order.InvoiceId);
            invoice.Notes.Add(new InvoiceNote { DateCreated = DateTime.UtcNow, AuthorId = Guid.NewGuid(), Author = "Staff", Description = "Wait" });
        }
        else
        {
            await RefundAsync(order, change == "refunded" ? 40m : 5m);
        }

        await _fixture.DbContext.SaveChangesAsync();

        await RunJobLaterAsync();
        await RunJobLaterAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).Single().ShouldContain(howToSend);
        if (change == "refunded")
        {
            (await _fixture.GetService<IFulfilmentSubmissionService>().RetryOrderAsync(order.Id)).Success.ShouldBeTrue("the note says so");
            _provider.SubmittedOrders.Count.ShouldBe(1);
        }
    }

    /// <summary>20 of 40 paid, 5 paid back, and then the site stops at the last payment. The payment itself has the same rule.</summary>
    [Theory]
    [InlineData(25, 1)]
    [InlineData(20, 0)]
    public async Task LastPaymentAfterAPartialRefund_IsSentWhenNothingIsLeftToPay(int last, int expected)
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true, amount: 20m);
        await RefundAsync(order, 5m);
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true, amount: last);

        await RunJobLaterAsync();
        await RunJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(expected);
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).Count.ShouldBe(1 - expected);
    }

    /// <summary>What the note of a partly refunded order tells staff to do.</summary>
    [Fact]
    public async Task PartlyRefunded_StaffHoldTheOrderAndEndTheHold_ItIsSentOnce()
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        await RefundAsync(order, 5m);
        await RunJobLaterAsync();
        _provider.SubmittedOrders.ShouldBeEmpty();

        await HoldAsync(order);
        await EndHoldAsync(order);
        await RunJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
    }

    /// <summary>An edit makes the order paid while it is on hold or waits for stock. It goes out once, when that ends.</summary>
    [Theory]
    [InlineData(Waiting.OnHold, false)]
    [InlineData(Waiting.OnHold, true)]
    [InlineData(Waiting.ForStock, false)]
    [InlineData(Waiting.ForStock, true)]
    public async Task PaidByAnEditWhileItWaits_IsSentOnceWhenTheWaitEnds(Waiting waiting, bool isInterrupted)
    {
        var order = await CreateOrderAsync();
        var productId = await AddProductInStockAsync(order);
        await (waiting == Waiting.OnHold ? HoldAsync(order) : ChangeAsync(order, waiting));
        await PayAsync(order, PaidBy.Edit, isInterrupted);
        await RunJobLaterAsync();
        _provider.SubmittedOrders.ShouldBeEmpty();
        (await HasMarkAsync(order)).ShouldBeFalse();

        if (waiting == Waiting.OnHold)
        {
            await EndHoldAsync(order);
        }
        else
        {
            (await _fixture.GetService<IBackorderPromotionService>().PromoteAwaitingStockOrdersAsync(productId, order.WarehouseId)).ShouldBe(1);
        }

        await RunJobLaterAsync();
        await RunRetryJobLaterAsync();
        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    /// <summary>The order was paid before, and the site stops just when it no longer has to wait.</summary>
    [Theory]
    [InlineData(Waiting.OnHold, 1)]
    [InlineData(Waiting.OnHold, 60)]
    [InlineData(Waiting.ForStock, 1)]
    public async Task TheSiteStopsWhenTheWaitEnds_TheJobSendsTheOrder_Once(Waiting waiting, int daysOld)
    {
        var order = await CreateOrderAsync();
        var productId = await AddProductInStockAsync(order);
        await (waiting == Waiting.OnHold ? HoldAsync(order) : ChangeAsync(order, waiting));
        await PayAsync(order, PaidBy.Gateway, isInterrupted: false);
        (await HasMarkAsync(order)).ShouldBeFalse("an order that waits is not sent yet");
        var then = DateTime.UtcNow.AddDays(-daysOld);
        await _fixture.DbContext.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.DateUpdated, then));

        _site.StopsBefore = typeof(OrderStatusChangedNotification);
        await EndWaitAsync(order, waiting, productId, _site.Invoices);
        _site.Start();
        (await ReadAsync(order)).Status.ShouldBe(OrderStatus.ReadyToFulfill);
        await RunJobAsync();
        _provider.SubmittedOrders.ShouldBeEmpty("the site that ended the wait can still be busy with it");

        await RunJobLaterAsync();
        await RunJobLaterAsync();
        await RunRetryJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Waiting.OnHold, true)]
    [InlineData(Waiting.OnHold, false)]
    [InlineData(Waiting.ForStock, true)] // An unpaid order goes on waiting
    public async Task TheWaitEndsAndNothingStops_ThereIsNoMarkLeft(Waiting waiting, bool isPaid)
    {
        var order = await CreateOrderAsync();
        var productId = await AddProductInStockAsync(order);
        await (waiting == Waiting.OnHold ? HoldAsync(order) : ChangeAsync(order, waiting));
        if (isPaid)
        {
            await PayAsync(order, PaidBy.Gateway, isInterrupted: false);
        }

        await EndWaitAsync(order, waiting, productId, _fixture.GetService<IInvoiceService>());

        _provider.SubmittedOrders.Count.ShouldBe(isPaid ? 1 : 0);
        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    private async Task EndWaitAsync(Order order, Waiting waiting, Guid productId, IInvoiceService invoices)
    {
        if (waiting == Waiting.OnHold)
        {
            await EndHoldAsync(order, invoices);
        }
        else
        {
            (await ActivatorUtilities.CreateInstance<BackorderPromotionService>(_fixture.ServiceProvider, invoices)
                .PromoteAwaitingStockOrdersAsync(productId, order.WarehouseId)).ShouldBe(1);
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// 45 of 50 paid and 5 paid back, and then an edit leaves 40. An edit starts nothing after a refund, so staff decide.
    /// When only 40 was paid, 5 is still due, so ending a hold does not send it.
    /// </summary>
    [Theory]
    [InlineData(45, 1)]
    [InlineData(40, 0)]
    public async Task EditAfterAPartialRefundLeavesNothingToPay_IsSentWhenStaffEndAHold(int paid, int expected)
    {
        var order = await CreateOrderAsync();
        var removal = await AddUnpaidLineAsync(order, 40m);
        await PayAsync(order, PaidBy.Gateway, isInterrupted: false, amount: paid);
        await RefundAsync(order, 5m);
        (await EditAsync(order, removal)).ShouldBeTrue();
        (await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == order.InvoiceId)).Total.ShouldBe(40m);
        await RunJobLaterAsync();
        _provider.SubmittedOrders.ShouldBeEmpty();

        await HoldAsync(order);
        await EndHoldAsync(order);

        _provider.SubmittedOrders.Count.ShouldBe(expected);
    }

    /// <summary>The refund fails before or after the job has looked. The customer has paid, so the order goes out once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullRefundFailsLater_TheOrderIsSentOnce(bool jobRanBefore)
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        var refund = await RefundAsync(order, 40m);
        if (jobRanBefore)
        {
            await RunJobLaterAsync();
            (await ReadAsync(order)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("refunded in full");
            (await RunRetryJobLaterAsync()).ShouldBe(0);
        }

        (await _fixture.GetService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = refund.PaymentProviderAlias!, RefundTransactionId = refund.TransactionId!
        })).Success.ShouldBeTrue();
        (await StatusAsync(order)).ShouldBe(InvoicePaymentStatus.Paid);
        for (var i = 0; i < 2; i++)
        {
            await RunJobLaterAsync();
            await RunRetryJobLaterAsync();
        }

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await ReadAsync(order)).FulfilmentErrorMessage.ShouldBeNull();
        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    /// <summary>The database fails when the job sends the order. From then on the record on the order counts, not the mark.</summary>
    [Theory]
    [InlineData(PaidBy.Gateway)]
    [InlineData(PaidBy.Edit)]
    public async Task SendingFailsAndIsRecorded_OnlyTheRetryJobGoesOn_WithoutANote(PaidBy paidBy)
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, paidBy, isInterrupted: true);
        var failure = new OrderDatabaseFailure();
        var database = _fixture.CreateScopeProvider(failure);
        var submissions = ActivatorUtilities.CreateInstance<FulfilmentSubmissionService>(
            _fixture.ServiceProvider, database, ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, database));
        failure.FailOrderUpdates();
        await _site.LetTimePassAsync();
        await _site.RunJobAsync(fulfilment: submissions);
        failure.End();

        (await HasMarkAsync(order)).ShouldBeFalse();
        (await ReadAsync(order)).FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("was not sent");
        await RunJobLaterAsync();
        _provider.SubmittedOrders.ShouldBeEmpty("one job has the order, not two");
        (await RunRetryJobLaterAsync()).ShouldBe(1);
        (await RunRetryJobLaterAsync()).ShouldBe(0);

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheJobAndStaffSendTheOrderAtTheSameMoment_ItIsSentOnce()
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        await _site.LetTimePassAsync();

        await InterruptedSite.RunAtOnceAsync(RunJobAsync, () => _fixture.GetService<IFulfilmentSubmissionService>().SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters { OrderId = order.Id, Source = FulfilmentSubmissionSource.PaymentCreated }));

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await ReadAsync(order)).FulfilmentErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task PaidBeforeTheUpgrade_IsNeverSent()
    {
        var order = await CreateOrderAsync();
        _fixture.DbContext.Payments.Add(_fixture.GetService<PaymentFactory>().CreateManualPayment(order.InvoiceId, 40m, "GBP", "GBP", null, "Cash", null));
        await _fixture.DbContext.SaveChangesAsync();

        await RunJobLaterAsync();

        _provider.SubmittedOrders.ShouldBeEmpty();
        (await StaffNotesAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ShopWithoutAFulfilmentProvider_GetsNoMark()
    {
        var order = await CreateOrderAsync();
        await _fixture.DbContext.ProviderConfigurations.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, false));

        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);

        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    /// <summary>The handler could not read the payment status, so the order was not sent although the site kept running.</summary>
    [Fact]
    public async Task TheHandlerFails_TheJobSendsTheOrder()
    {
        var order = await CreateOrderAsync();
        var unreadable = new Mock<IPaymentService>();
        unreadable
            .Setup(p => p.GetInvoicePaymentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is not available."));

        await PayAsync(order, PaidBy.Gateway, isInterrupted: false, status: unreadable.Object);
        _provider.SubmittedOrders.ShouldBeEmpty();
        await RunJobLaterAsync();

        _provider.SubmittedOrders.Count.ShouldBe(1);
        (await HasMarkAsync(order)).ShouldBeFalse();
    }

    [Fact]
    public async Task SendingKeepsFailing_ItStopsAfterThreeTries_AndStaffAreTold()
    {
        var order = await CreateOrderAsync();
        await PayAsync(order, PaidBy.Gateway, isInterrupted: true);
        var failing = new Mock<IFulfilmentSubmissionService>();
        failing
            .Setup(f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is not available."));

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await _site.LetTimePassAsync();
            await _site.RunJobAsync(fulfilment: failing.Object, expectedErrors: attempt < 3 ? 1 : 0);
        }

        failing.Verify(
            f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        (await HasMarkAsync(order)).ShouldBeFalse();
        (await StaffNotesAsync(order)).Single().ShouldContain("several times");
    }

    private async Task<Payment> RefundAsync(Order order, decimal amount)
    {
        var payment = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.InvoiceId == order.InvoiceId);
        var refund = _fixture.GetService<PaymentFactory>().CreateRefund(
            payment, amount, "Customer asked", $"refund-{Guid.NewGuid():N}", "GBP", "GBP", null, isPartialRefund: amount < payment.Amount);
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == order.InvoiceId);
        await RefundedMoney.KeepAsync(_fixture.DbContext, _payments, invoice, refund, CancellationToken.None);
        _fixture.DbContext.Payments.Add(refund);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return refund;
    }

    private async Task<bool> EditAsync(Order order, EditInvoiceDto request) =>
        (await ActivatorUtilities.CreateInstance<InvoiceEditService>(_fixture.ServiceProvider, _payments, _site, _site.ScopeProvider)
            .EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = order.InvoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request
            })).Success;

    private async Task HoldAsync(Order order) =>
        (await _fixture.GetService<IOrderHoldService>().PlaceAsync(
            new PlaceOrderHoldParameters { OrderId = order.Id, Reason = "Staff look at it" })).Success.ShouldBeTrue();

    private async Task EndHoldAsync(Order order, IInvoiceService? invoices = null)
    {
        var holds = invoices == null
            ? _fixture.GetService<IOrderHoldService>()
            : ActivatorUtilities.CreateInstance<OrderHoldService>(_fixture.ServiceProvider, invoices);
        var hold = (await holds.GetHoldsAsync(order.InvoiceId)).Single();
        (await holds.ReleaseAsync(new ReleaseOrderHoldParameters
        {
            OrderId = order.Id, HoldVersion = hold.Version, AcknowledgedWarnings = [.. hold.Warnings], Reason = "Staff looked at it"
        })).Success.ShouldBeTrue();
    }

    private async Task<Guid> AddProductInStockAsync(Order order)
    {
        var data = _fixture.CreateDataBuilder();
        var product = data.CreateProduct("Belt", data.CreateProductRoot("Belt"), 40m);
        data.CreateProductWarehouse(product, await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == order.WarehouseId), stock: 5);
        (await _fixture.DbContext.LineItems.SingleAsync(l => l.OrderId == order.Id)).ProductId = product.Id;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product.Id;
    }

    /// <summary>What the retry job of fulfilment does after its waiting time. Returns the number of orders it took.</summary>
    private async Task<int> RunRetryJobLaterAsync()
    {
        var then = DateTime.UtcNow.AddDays(-1);
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.DateUpdated, then));
        var orders = await _fixture.GetService<IFulfilmentService>().GetOrdersReadyForRetryAsync();
        foreach (var order in orders)
        {
            await _fixture.GetService<IFulfilmentSubmissionService>().RetryOrderAsync(
                new RetryFulfilmentOrderParameters { OrderId = order.Id, IsAutomatic = true });
        }

        return orders.Count;
    }

    private async Task PayAsync(Order order, PaidBy paidBy, bool isInterrupted, decimal amount = 40m, IPaymentService? status = null)
    {
        var isCapture = paidBy is PaidBy.CaptureReportedByGateway or PaidBy.CaptureByStaff;
        var transactionId = $"txn-{Guid.NewGuid():N}";
        Payment? authorized = null;
        if (isCapture)
        {
            authorized = (await RecordAsync(PaymentCaptureStatus.Authorized)).ResultObject;
            await HandleAsync(new PaymentCreatedNotification(authorized!));
            _provider.SubmittedOrders.ShouldBeEmpty("an authorization is no payment yet");
        }

        EditInvoiceDto? removal = null;
        if (paidBy == PaidBy.Edit)
        {
            removal = await AddUnpaidLineAsync(order, amount);
            _site.OnPublishing = HandleAsync;
            (await RecordAsync(PaymentCaptureStatus.Captured)).Success.ShouldBeTrue();
            _site.OnPublishing = null;
            _provider.SubmittedOrders.ShouldBeEmpty("a part is still to be paid");
            (await HasMarkAsync(order)).ShouldBeFalse();
        }

        if (isInterrupted)
        {
            _site.StopsBefore = paidBy == PaidBy.Edit
                ? typeof(InvoicePaidByEditNotification)
                : isCapture ? typeof(PaymentCapturedNotification) : typeof(PaymentCreatedNotification);
        }
        else
        {
            _site.OnPublishing = HandleAsync;
        }

        var isPaid = paidBy switch
        {
            PaidBy.Staff => (await _payments.RecordManualPaymentAsync(
                new RecordManualPaymentParameters { InvoiceId = order.InvoiceId, Amount = amount, PaymentMethod = "Cash" })).Success,
            PaidBy.StaffForSeveral => (await _payments.BatchMarkAsPaidAsync(
                new BatchMarkAsPaidParameters { InvoiceIds = [order.InvoiceId], PaymentMethod = "Cash" })).Success,
            PaidBy.Edit => await EditAsync(order, removal!),
            PaidBy.CaptureByStaff => (await _payments.CapturePaymentAsync(
                new CapturePaymentParameters { PaymentId = authorized!.Id, IsManualCapture = true })).Success,
            _ => (await RecordAsync(PaymentCaptureStatus.Captured)).Success
        };
        isPaid.ShouldBeTrue();
        _site.OnPublishing = null;
        _site.Start();

        Task<Merchello.Core.Shared.Models.CrudResult<Payment>> RecordAsync(PaymentCaptureStatus captureStatus) =>
            _payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = order.InvoiceId,
                ProviderAlias = "stripe",
                TransactionId = transactionId,
                Amount = amount,
                CaptureStatus = captureStatus
            });

        async Task HandleAsync(Umbraco.Cms.Core.Notifications.INotification notification)
        {
            var handler = status == null
                ? ActivatorUtilities.CreateInstance<FulfilmentOrderSubmissionHandler>(_fixture.ServiceProvider)
                : ActivatorUtilities.CreateInstance<FulfilmentOrderSubmissionHandler>(_fixture.ServiceProvider, status);
            await (notification switch
            {
                PaymentCreatedNotification created => handler.HandleAsync(created, CancellationToken.None),
                PaymentCapturedNotification captured => handler.HandleAsync(captured, CancellationToken.None),
                InvoicePaidByEditNotification paid => handler.HandleAsync(paid, CancellationToken.None),
                _ => Task.CompletedTask
            });
        }
    }

    /// <summary>Adds a line to the order. The edit that takes it off again leaves an order of <paramref name="paid"/>.</summary>
    private async Task<EditInvoiceDto> AddUnpaidLineAsync(Order order, decimal paid)
    {
        var data = _fixture.CreateDataBuilder();
        var saved = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == order.Id);
        var line = data.CreateLineItem(saved, name: "Cap", amount: 10m, isTaxable: false, taxRate: 0m);
        saved.LineItems!.Single(l => l.Name == "Belt").IsTaxable = false;
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == order.InvoiceId);
        invoice.SubTotal = invoice.Total = paid + 10m;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return new EditInvoiceDto { EditReason = "Not in stock", RemovedLineItems = [new RemoveLineItemDto { Id = line.Id }] };
    }

    private async Task<Order> CreateOrderAsync(Waiting? waiting = null)
    {
        var data = _fixture.CreateDataBuilder();
        var supplier = data.CreateSupplier();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            SubmissionTrigger = waiting == Waiting.ManualRelease
                ? SupplierDirectSubmissionTrigger.ExplicitRelease
                : SupplierDirectSubmissionTrigger.OnPaid
        }.ToJson();
        var config = data.CreateFulfilmentProviderConfiguration(SupplierDirectProviderDefaults.ProviderKey, "Belts Co");
        var warehouse = data.CreateWarehouse(supplier: supplier);
        if (waiting != Waiting.NoProvider)
        {
            data.AssignFulfilmentProviderToWarehouse(warehouse, config);
        }

        var order = data.CreateOrder(
            data.CreateInvoice(total: 40m), warehouse, data.CreateShippingOption(warehouse: warehouse), OrderStatus.ReadyToFulfill);
        order.FulfillmentType = waiting == Waiting.Pickup ? ShipmentType.LocalPickup : order.FulfillmentType;
        var line = data.CreateLineItem(order, name: "Belt", amount: 40m);
        if (waiting == Waiting.OnlyDigital)
        {
            line.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _fixture.FulfilmentProviderManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(_provider, config));
        return order;
    }

    /// <summary>What happens to the order between the payment and the job.</summary>
    private async Task ChangeAsync(Order order, Waiting waiting)
    {
        var status = waiting switch
        {
            Waiting.OnHold => OrderStatus.OnHold,
            Waiting.ForStock => OrderStatus.AwaitingStock,
            Waiting.Cancelled => OrderStatus.Cancelled,
            Waiting.Processing => OrderStatus.Processing,
            _ => OrderStatus.ReadyToFulfill
        };
        await _fixture.DbContext.Orders.Where(o => o.Id == order.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status));
        if (waiting == Waiting.InvoiceCancelled)
        {
            await _fixture.DbContext.Invoices.Where(i => i.Id == order.InvoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.IsCancelled, true));
        }

        if (waiting == Waiting.InParcel)
        {
            var data = _fixture.CreateDataBuilder();
            data.CreateShipment(await _fixture.DbContext.Orders.Include(o => o.Invoice).SingleAsync(o => o.Id == order.Id));
            await data.SaveChangesAsync();
        }
    }

    private Task RunJobAsync() => _site.RunJobAsync(fulfilment: _fixture.GetService<IFulfilmentSubmissionService>());

    private async Task RunJobLaterAsync()
    {
        await _site.LetTimePassAsync();
        await RunJobAsync();
    }

    private Task<Order> ReadAsync(Order order) => _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);

    private Task<Invoice> ReadInvoiceAsync(Order order) =>
        _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == order.InvoiceId);

    private async Task<bool> HasMarkAsync(Order order) =>
        (await ReadInvoiceAsync(order)).ExtendedData.ContainsKey(UnfinishedWork.SubmissionKey);

    private async Task<List<string>> StaffNotesAsync(Order order) =>
        (await ReadInvoiceAsync(order)).Notes
            .Where(n => n.Description?.Contains("to its fulfilment provider", StringComparison.Ordinal) == true)
            .Select(n => n.Description!)
            .ToList();

    private Task<InvoicePaymentStatus> StatusAsync(Order order) => _payments.GetInvoicePaymentStatusAsync(order.InvoiceId);

    private sealed class CombinatorialWaitingAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            Enum.GetValues<Waiting>().Select(waiting => new object[] { waiting });
    }
}
