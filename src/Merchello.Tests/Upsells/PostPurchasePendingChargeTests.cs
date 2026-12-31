using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// A post-purchase charge the gateway has accepted but not settled is not a failure: the shopper must not be able to
/// pay again, and the order must end up with the item and exactly the right amount paid when the payment settles.
/// </summary>
[Collection("Integration Tests")]
public class PostPurchasePendingChargeTests : IClassFixture<ServiceTestFixture>
{
    private const string TransactionId = "pi_pending_upsell";

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly Mock<ISavedPaymentMethodService> _savedMethods = new();
    private readonly List<decimal> _charges = [];
    private Func<Task>? _duringCharge;
    private string? _idempotencyKey;
    private PaymentResult _chargeOutcome = PaymentResult.Pending(TransactionId, 0m);

    public PostPurchasePendingChargeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddToOrder_ChargeNotSettled_IsReportedAsProcessingAndKeepsTheOrderHeld(bool outcomeUnknown)
    {
        var scenario = await CreateScenarioAsync();
        if (outcomeUnknown)
            _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");

        var result = await AddAsync(scenario);

        AssertProcessing(result);
        var invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        invoice.Payments!.Count.ShouldBe(1);
        invoice.Notes.ShouldContain(n => n.Description!.Contains("has not been confirmed yet") && !n.VisibleToCustomer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddToOrder_AgainWhileChargeIsNotSettled_DoesNotChargeAgain(bool outcomeUnknown)
    {
        var scenario = await CreateScenarioAsync();
        if (outcomeUnknown)
            _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        await AddAsync(scenario);

        AssertProcessing(await AddAsync(scenario));
        AssertProcessing(await AddAsync(scenario, quantity: 2));

        _charges.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Release_WhileChargeIsNotSettled_KeepsTheOrderHeld()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        await ExpireWindowAsync(scenario);

        (await Service().SkipUpsellsAsync(scenario.InvoiceId)).Success.ShouldBeFalse();
        await Service().ReleaseExpiredHoldsAsync();
        await Service().GetAvailableUpsellsAsync(scenario.InvoiceId);

        (await GetInvoiceAsync(scenario)).Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentSettles_AddsTheItemReleasesTheOrderAndDoesNotOverpay(bool outcomeUnknown)
    {
        var scenario = await CreateScenarioAsync();
        if (outcomeUnknown)
            _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        await AddAsync(scenario);

        await SettleAsync(scenario);

        await AssertItemAddedOnceAsync(scenario);
    }

    [Fact]
    public async Task PaymentSettles_ReportedTwice_AddsTheItemOnce()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);

        await SettleAsync(scenario);
        await SettleAsync(scenario);
        await Service().ReleaseExpiredHoldsAsync();

        await AssertItemAddedOnceAsync(scenario);
    }

    [Fact]
    public async Task PaymentSettled_NotificationMissed_JobAddsTheItem()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        await SettleAsync(scenario, deferNotification: true);

        await Service().ReleaseExpiredHoldsAsync();

        await AssertItemAddedOnceAsync(scenario);
    }

    [Fact]
    public async Task PaymentSettles_AfterThePriceChanged_LeavesTheOrderHeldForStaff()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        await _fixture.DbContext.Products
            .Where(p => p.Id == scenario.ProductId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, 30m));

        await SettleAsync(scenario);
        await ExpireWindowAsync(scenario);
        await Service().ReleaseExpiredHoldsAsync();

        var invoice = await GetInvoiceAsync(scenario);
        var order = invoice.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        order.LineItems!.ShouldNotContain(li => li.ProductId == scenario.ProductId);
        invoice.Notes.ShouldContain(n => n.Description!.Contains("could not be added") && !n.VisibleToCustomer);
    }

    [Fact]
    public async Task PaymentSettles_WhileTheTaxProviderIsDown_LeavesTheOrderHeldForStaff()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(new JurisdictionTaxProvider { IsDown = true }, null, null));

        await SettleAsync(scenario);

        var invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        CountItems(invoice, scenario).ShouldBe(0);
        invoice.ExtendedData.ShouldContainKey("PostPurchaseNeedsReview");
        var note = invoice.Notes.Single(n => n.Description!.Contains("could not be added"));
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain("tax is not known");
    }

    [Fact]
    public async Task PaymentSettles_WhileStaffAlsoHoldTheOrder_AddsTheItemAndKeepsTheHold()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        await SetStatusAsync(scenario, OrderStatus.OnHold);

        await SettleAsync(scenario);

        await AssertItemAddedOnceAsync(scenario, OrderStatus.OnHold);
    }

    [Fact]
    public async Task PaymentSettles_AfterStaffSentTheOrder_DoesNotChangeTheOrder()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        await SetStatusAsync(scenario, OrderStatus.ReadyToFulfill);
        await SetStatusAsync(scenario, OrderStatus.Shipped);

        await SettleAsync(scenario);

        var invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.Single().LineItems!.ShouldNotContain(li => li.ProductId == scenario.ProductId);
        invoice.Notes.ShouldContain(n => n.Description!.Contains("could not be added"));
    }

    [Fact]
    public async Task PaymentFails_OrderIsReleasedWithoutTheItem()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);

        await PublishFailureAsync(scenario, TransactionId);
        await ExpireWindowAsync(scenario);
        await Service().ReleaseExpiredHoldsAsync();

        var invoice = await GetInvoiceAsync(scenario);
        var order = invoice.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        order.LineItems!.ShouldNotContain(li => li.ProductId == scenario.ProductId);
        invoice.ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PaymentFails_ReportedBeforeTheChargeIsSaved_OrderIsNotLeftWaiting()
    {
        var scenario = await CreateScenarioAsync();
        _duringCharge = () => PublishFailureAsync(scenario, TransactionId);

        (await AddAsync(scenario)).Success.ShouldBeFalse();

        var invoice = await GetInvoiceAsync(scenario);
        invoice.Notes.ShouldContain(n => n.Description!.Contains("failed. The extra item was not added."));
        await ExpireWindowAsync(scenario);
        await Service().ReleaseExpiredHoldsAsync();
        invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
        invoice.ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    /// <summary>
    /// The first offer was declined and the second one, at the same price, has not been confirmed. A failure that could be
    /// about either of them must not clear the second charge, or the shopper is charged again.
    /// </summary>
    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(null, false, true)]
    [InlineData("pi_declined_first", true, false)]
    [InlineData("pi_declined_first", true, true)]
    [InlineData("pi_declined_first", false, false)]
    [InlineData("pi_declined_first", false, true)]
    public async Task PaymentFails_NotCertainlyThePendingOne_ChargeIsKeptAndStaffAreTold(
        string? failedTransactionId,
        bool outcomeUnknown,
        bool reportedDuringTheCharge)
    {
        var scenario = await CreateScenarioAsync();
        _chargeOutcome = PaymentResult.Failed("Card declined");
        await AddAsync(scenario);
        _chargeOutcome = outcomeUnknown
            ? PaymentResult.TransientFailure("Gateway timeout")
            : PaymentResult.Pending(TransactionId, 0m);
        if (reportedDuringTheCharge)
            _duringCharge = () => PublishFailureAsync(scenario, failedTransactionId);

        AssertProcessing(await AddAsync(scenario));
        if (!reportedDuringTheCharge)
            await PublishFailureAsync(scenario, failedTransactionId);

        AssertProcessing(await AddAsync(scenario, quantity: 2));
        _charges.Count.ShouldBe(2);
        (await GetInvoiceAsync(scenario)).Notes
            .Count(n => n.Description!.Contains("reported a failed payment") && !n.VisibleToCustomer)
            .ShouldBe(1);

        _charges.RemoveAt(0);
        await SettleAsync(scenario);
        await AssertItemAddedOnceAsync(scenario);
    }

    [Fact]
    public async Task AnotherPaymentFails_BeforeTheChargeIsSaved_ChargeIsStillPending()
    {
        var scenario = await CreateScenarioAsync();
        _duringCharge = () => PublishFailureAsync(scenario, "pi_other");

        AssertProcessing(await AddAsync(scenario));
    }

    [Fact]
    public async Task EarlierAttemptFailed_SameAmountTriedAgain_NewChargeIsStillPending()
    {
        var scenario = await CreateScenarioAsync();
        _chargeOutcome = PaymentResult.Failed("Card declined");
        await AddAsync(scenario);
        await PublishFailureAsync(scenario, transactionId: null);
        _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");

        AssertProcessing(await AddAsync(scenario));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentSettles_AfterStaffReleasedTheOrder_AddsTheItemAndLeavesNoWindowState(bool outcomeUnknown)
    {
        var scenario = await CreateScenarioAsync();
        if (outcomeUnknown)
            _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        await AddAsync(scenario);
        await SetStatusAsync(scenario, OrderStatus.ReadyToFulfill);

        await SettleAsync(scenario);

        await AssertItemAddedOnceAsync(scenario);
        (await GetInvoiceAsync(scenario)).ExtendedData.Keys
            .ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    /// <summary>
    /// The gateway never answered. Staff add the item by hand and the shopper pays for it, at the same price and with the
    /// same provider. That payment is not the charge, but a second one can only be.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.Shipped)]
    public async Task OutcomeUnknown_StaffSellTheItemByHand_ItsPaymentIsNotTakenForTheCharge(OrderStatus status)
    {
        var scenario = await CreateScenarioAsync();
        _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        await AddAsync(scenario);
        await AddItemByHandAsync(scenario);
        if (status != OrderStatus.OnHold)
            await SetStatusAsync(scenario, OrderStatus.ReadyToFulfill);
        if (status == OrderStatus.Shipped)
            await SetStatusAsync(scenario, OrderStatus.Shipped);

        await RecordPaymentAsync(scenario, "pi_payment_link", _charges.Single());
        await Service().ReleaseExpiredHoldsAsync();

        var invoice = await GetInvoiceAsync(scenario);
        CountItems(invoice, scenario).ShouldBe(1);
        invoice.Orders!.Single().Status.ShouldBe(status);
        invoice.Payments!.Sum(p => p.Amount).ShouldBe(invoice.Total);
        invoice.ExtendedData.ShouldNotContainKey("PostPurchaseNeedsReview");
        invoice.Notes.ShouldNotContain(n => n.Description!.Contains("could not be added"));

        await SettleAsync(scenario);
        await Service().ReleaseExpiredHoldsAsync();

        invoice = await GetInvoiceAsync(scenario);
        CountItems(invoice, scenario).ShouldBe(1);
        invoice.Payments!.Count.ShouldBe(3);
        AssertLeftForStaff(invoice);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task PaymentSettles_AfterStaffChangedTheOrder_IsLeftForStaff(bool outcomeUnknown, int quantityAddedByHand)
    {
        var scenario = await CreateScenarioAsync();
        if (outcomeUnknown)
            _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        await AddAsync(scenario);
        await SetStatusAsync(scenario, OrderStatus.ReadyToFulfill);
        await AddItemByHandAsync(scenario, quantityAddedByHand);

        await SettleAsync(scenario);

        var invoice = await GetInvoiceAsync(scenario);
        CountItems(invoice, scenario).ShouldBe(quantityAddedByHand);
        AssertLeftForStaff(invoice);
    }

    [Theory]
    [InlineData(20, 0, "GBP")]
    [InlineData(48, 10, "GBP")]
    [InlineData(48, 48, "GBP")]
    [InlineData(48, 0, "EUR")]
    public async Task OutcomeUnknown_PaymentSettles_OrderPartlyPaidRefundedOrInAnotherCurrency_AddsTheItem(
        int paid,
        int refunded,
        string currencyCode)
    {
        var scenario = await CreateScenarioAsync();
        await _fixture.DbContext.Payments.ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, (decimal)paid));
        if (currencyCode != "GBP")
        {
            await _fixture.DbContext.Invoices.ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CurrencyCode, currencyCode)
                .SetProperty(i => i.StoreCurrencyCode, "GBP")
                .SetProperty(i => i.PricingExchangeRate, 0.8547m));
        }

        _fixture.DbContext.ChangeTracker.Clear();
        _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        AssertProcessing(await AddAsync(scenario));
        if (refunded > 0)
        {
            var payment = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync();
            (await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
            {
                PaymentId = payment.Id,
                Amount = refunded,
                Reason = "Goodwill"
            })).Success.ShouldBeTrue();
            _fixture.DbContext.ChangeTracker.Clear();
        }

        await SettleAsync(scenario);

        var invoice = await GetInvoiceAsync(scenario);
        CountItems(invoice, scenario).ShouldBe(1);
        invoice.Total.ShouldBe(48m + _charges.Single());
        invoice.ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherPaymentArrives_AfterTheWindowEnded_OrderIsStillReleased()
    {
        // The job has not run yet when the second payment opens a new window over the first one.
        var scenario = await CreateScenarioAsync();
        await ExpireWindowAsync(scenario);
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            TransactionId = "pi_second",
            Amount = 1m
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await Service().SkipUpsellsAsync(scenario.InvoiceId)).Success.ShouldBeTrue();

        (await GetInvoiceAsync(scenario)).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task Initialize_SecondOrderCannotBeHeld_PutsTheFirstOneBack()
    {
        var scenario = await CreateScenarioAsync();
        (await Service().SkipUpsellsAsync(scenario.InvoiceId)).Success.ShouldBeTrue();
        await AddSecondOrderAsync(scenario);

        var holds = 0;
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(x => x.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => _invoiceService.GetInvoiceAsync(id, ct));
        invoices.Setup(x => x.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()))
            .Returns((UpdateOrderStatusParameters p, CancellationToken ct) =>
            {
                if (p.NewStatus != OrderStatus.OnHold || ++holds < 2)
                    return _invoiceService.UpdateOrderStatusAsync(p, ct);

                // What the real service returns when the order changed in the meantime: a warning, not an error.
                var changed = new CrudResult<bool>();
                changed.AddWarningMessage("Order status changed concurrently");
                return Task.FromResult(changed);
            });

        var result = await Service(invoices.Object).InitializePostPurchaseAsync(new InitializePostPurchaseParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            SavedPaymentMethodId = scenario.SavedMethodId
        });

        result.Success.ShouldBeFalse();
        holds.ShouldBe(2);
        var invoice = await GetInvoiceAsync(scenario);
        invoice.Orders!.ShouldAllBe(o => o.Status == OrderStatus.ReadyToFulfill);
        invoice.ExtendedData.Keys.ShouldNotContain(key => key.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherPaymentFails_PendingChargeIsKept()
    {
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);

        await PublishFailureAsync(scenario, "pi_something_else");

        AssertProcessing(await AddAsync(scenario));
        _charges.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AddToOrder_RepeatOfACompletedCharge_IsNotReportedAsProcessing()
    {
        // A stored result of a completed charge is replayed as successful but without its status.
        var scenario = await CreateScenarioAsync();
        await AddAsync(scenario);
        var key = _idempotencyKey;
        await UpdateExtendedDataAsync(scenario, data =>
        {
            data.Remove("PostPurchasePendingCharge");
            data["PostPurchaseEligible"] = true;
        });
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            TransactionId = TransactionId,
            Amount = _charges.Single(),
            IdempotencyKey = key,
            DeferCreatedNotification = true
        })).Success.ShouldBeTrue();

        var result = await AddAsync(scenario);

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("already been paid for");
    }

    [Fact]
    public async Task AddToOrder_ChargeDeclined_IsStillReportedAsFailed()
    {
        var scenario = await CreateScenarioAsync();
        _chargeOutcome = PaymentResult.Failed("Your card was declined.");

        var result = await AddAsync(scenario);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Your card was declined.");
        (await Service().SkipUpsellsAsync(scenario.InvoiceId)).Success.ShouldBeTrue();
        (await GetInvoiceAsync(scenario)).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    private static void AssertProcessing(OperationResult<PostPurchaseResultDto> result)
    {
        result.Success.ShouldBeTrue();
        result.Data!.Success.ShouldBeFalse();
        result.Data.IsPending.ShouldBeTrue();
        result.Data.ErrorMessage!.ShouldContain("still being processed");
        result.Data.AmountCharged.ShouldBe(0m);
    }

    private async Task AssertItemAddedOnceAsync(Scenario scenario, OrderStatus expectedStatus = OrderStatus.ReadyToFulfill)
    {
        var invoice = await GetInvoiceAsync(scenario);
        var order = invoice.Orders!.Single();
        order.LineItems!.Count(li => li.ProductId == scenario.ProductId).ShouldBe(1);
        order.Status.ShouldBe(expectedStatus);
        invoice.Payments!.Sum(p => p.Amount).ShouldBe(invoice.Total);
        _charges.ShouldBe([invoice.Payments!.OrderBy(p => p.DateCreated).Last().Amount]);
        invoice.ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    private static void AssertLeftForStaff(Invoice invoice)
    {
        invoice.ExtendedData.ShouldContainKey("PostPurchaseNeedsReview");
        invoice.ExtendedData.ShouldNotContainKey("PostPurchasePendingCharge");
        invoice.Notes.Count(n => n.Description!.Contains("may already be on it") && !n.VisibleToCustomer).ShouldBe(1);
    }

    private static int CountItems(Invoice invoice, Scenario scenario) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Where(li => li.ProductId == scenario.ProductId).Sum(li => li.Quantity);

    private async Task AddItemByHandAsync(Scenario scenario, int quantity = 1)
    {
        var order = (await GetInvoiceAsync(scenario)).Orders!.Single();
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = scenario.InvoiceId,
            Request = new EditInvoiceDto
            {
                ProductsToAdd =
                [
                    new AddProductToOrderDto
                    {
                        ProductId = scenario.ProductId,
                        Quantity = quantity,
                        WarehouseId = order.WarehouseId,
                        ShippingOptionId = order.ShippingOptionId
                    }
                ]
            },
            AuthorName = "Staff"
        });
        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task RecordPaymentAsync(Scenario scenario, string transactionId, decimal amount)
    {
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = amount
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<OperationResult<PostPurchaseResultDto>> AddAsync(Scenario scenario, int quantity = 1)
    {
        var result = await Service().AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProductId = scenario.ProductId,
            UpsellRuleId = scenario.UpsellRuleId,
            SavedPaymentMethodId = scenario.SavedMethodId,
            Quantity = quantity
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    /// <summary>Records the payment the way the payment webhook does.</summary>
    private async Task SettleAsync(Scenario scenario, bool deferNotification = false)
    {
        var result = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            TransactionId = TransactionId,
            Amount = _charges.Single(),
            Description = "Payment via stripe webhook",
            DeferCreatedNotification = deferNotification
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task PublishFailureAsync(Scenario scenario, string? transactionId) =>
        _fixture.GetService<IMerchelloNotificationPublisher>().PublishAsync(
            new PaymentFailedNotification(
                scenario.InvoiceId, "stripe", transactionId, isCancelled: false, amount: _charges.Last()));

    private async Task SetStatusAsync(Scenario scenario, OrderStatus status)
    {
        var result = await _invoiceService.UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = scenario.OrderId, NewStatus = status });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task ExpireWindowAsync(Scenario scenario) =>
        UpdateExtendedDataAsync(scenario, data =>
            data["PostPurchaseWindowEndsUtc"] = DateTime.UtcNow.AddMinutes(-1).ToString("O"));

    private async Task UpdateExtendedDataAsync(Scenario scenario, Action<Dictionary<string, object>> mutate)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == scenario.InvoiceId);
        mutate(invoice.ExtendedData);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> GetInvoiceAsync(Scenario scenario) =>
        (await _invoiceService.GetInvoiceAsync(scenario.InvoiceId))!;

    private async Task AddSecondOrderAsync(Scenario scenario)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == scenario.InvoiceId);
        var warehouse = await _fixture.DbContext.Warehouses.FirstAsync();
        var builder = _fixture.CreateDataBuilder();
        builder.CreateOrder(invoice, warehouse, status: OrderStatus.ReadyToFulfill);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private PostPurchaseUpsellService Service(IInvoiceService? invoiceService = null) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        invoiceService ?? _invoiceService,
        _fixture.GetService<IInvoiceEditService>(),
        _fixture.GetService<LineItemFactory>(),
        _fixture.GetService<BasketFactory>(),
        _savedMethods.Object,
        _paymentService,
        _fixture.GetService<IPaymentProviderManager>(),
        _fixture.GetService<IUpsellEngine>(),
        _fixture.GetService<IUpsellAnalyticsService>(),
        _fixture.GetService<ICurrencyService>(),
        _fixture.GetService<IShippingService>(),
        _fixture.GetService<IOrderGroupingStrategyResolver>(),
        _fixture.GetService<IUpsellContextBuilder>(),
        _fixture.GetService<IInventoryService>(),
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        _fixture.GetService<IOptions<UpsellSettings>>(),
        NullLogger<PostPurchaseUpsellService>.Instance);

    /// <summary>A paid order inside an open post-purchase window, held by the real service.</summary>
    private async Task<Scenario> CreateScenarioAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Post Purchase Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 0m);
        shippingOption.SetShippingCosts(
            [new ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = "GB", Cost = 0m }]);
        builder.AddServiceRegion(warehouse, "GB");
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);

        var baseRoot = builder.CreateProductRoot("Base Product", taxGroup);
        var baseProduct = builder.CreateProduct("Base Product Variant", baseRoot, price: 40m);
        builder.AddWarehouseToProductRoot(baseRoot, warehouse);
        builder.CreateProductWarehouse(baseProduct, warehouse, stock: 100);

        var upsellRoot = builder.CreateProductRoot("Upsell Product", taxGroup);
        var upsellProduct = builder.CreateProduct("Upsell Product Variant", upsellRoot, price: 12m);
        builder.AddWarehouseToProductRoot(upsellRoot, warehouse);
        builder.CreateProductWarehouse(upsellProduct, warehouse, stock: 100);

        var customer = builder.CreateCustomer("pending@example.com");
        var savedMethod = builder.CreateSavedPaymentMethod(customer, expiryYear: DateTime.UtcNow.Year + 2, isDefault: true);
        var invoice = builder.CreateInvoice(customerEmail: customer.Email, total: 48m, customer: customer);
        invoice.SubTotal = 40m;
        invoice.Tax = 8m;
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, product: baseProduct, name: "Base Product", quantity: 1, amount: 40m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        _savedMethods.Setup(x => x.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);
        _savedMethods.Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (ChargeSavedMethodParameters p, CancellationToken _) =>
            {
                _charges.Add(p.Amount!.Value);
                if (_duringCharge != null)
                    await _duringCharge();
                _idempotencyKey = p.IdempotencyKey;
                var result = new CrudResult<PaymentResult> { ResultObject = _chargeOutcome };
                if (!_chargeOutcome.Success)
                    result.AddErrorMessage(_chargeOutcome.ErrorMessage!);
                return result;
            });

        var upsells = _fixture.GetService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Post-Purchase Offer",
            Heading = "Add this to your order",
            DisplayLocation = UpsellDisplayLocation.Confirmation,
            CheckoutMode = CheckoutUpsellMode.PostPurchase,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.SpecificProducts,
                    TriggerIds = [baseRoot.Id]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.SpecificProducts,
                    RecommendationIds = [upsellRoot.Id]
                }
            ]
        });
        rule.Success.ShouldBeTrue();
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();

        // Paying the order opens the window and holds the order, exactly as it does for a webhook payment.
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_checkout",
            Amount = 48m
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var opened = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        opened.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        opened.ExtendedData.ShouldContainKey("PostPurchaseEligible");

        return new Scenario(invoice.Id, order.Id, upsellProduct.Id, rule.ResultObject.Id, savedMethod.Id);
    }

    private sealed record Scenario(Guid InvoiceId, Guid OrderId, Guid ProductId, Guid UpsellRuleId, Guid SavedMethodId);
}
