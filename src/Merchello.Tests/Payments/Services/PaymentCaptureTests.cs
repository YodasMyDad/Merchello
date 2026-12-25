using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A capture takes no more than the invoice owes, and a retry never takes it twice.
/// </summary>
[Collection("Integration Tests")]
public class PaymentCaptureTests : IClassFixture<ServiceTestFixture>
{
    private const string Alias = "capturetest";
    private readonly ServiceTestFixture _fixture;
    private readonly CaptureGateway _gateway = new();

    public PaymentCaptureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        UseProvider(new KeyedProvider(_gateway));
    }

    [Fact]
    public async Task CapturingAnAuthorizationInFull_TakesTheAuthorizedAmount()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(Text(result));
        result.Messages.ShouldBeEmpty();
        _gateway.Requests.ShouldHaveSingleItem().Amount.ShouldBeNull("a full capture leaves the amount to the gateway");
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    [Fact]
    public async Task BulkCaptureAfterAnEdit_TakesTheNewTotal()
    {
        var invoice = await CreateInvoiceAsync(100m, ("Keep", 60m), ("Gone", 40m));
        await AuthorizeAsync(invoice, 100m);
        await using var db = _fixture.CreateDbContext();
        var gone = await db.LineItems.AsNoTracking().SingleAsync(l => l.Name == "Gone");
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = gone.Id }] }
        });
        edit.Success.ShouldBeTrue();

        var item = await BulkCaptureAsync(invoice);

        item.Succeeded.ShouldBeTrue(item.Message);
        item.Message.ShouldNotBeNull().ShouldContain("released");
        (await CapturedAsync(invoice)).ShouldBe(60m);
        _gateway.Taken.ShouldBe(60m);
        _gateway.Released.ShouldBe(40m);
        (await ReadInvoiceAsync(invoice)).Notes.ShouldContain(n => n.Description!.Contains("60.00") && n.Description.Contains("released"));
    }

    [Fact]
    public async Task CapturingAfterTheOrderWasMarkedPaid_TakesNothing()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);

        var marked = await _fixture.GetService<IPaymentService>().BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters
        {
            InvoiceIds = [invoice.Id],
            PaymentMethod = "Bank Transfer"
        });

        marked.Success.ShouldBeTrue(Text(marked));
        Text(marked).ShouldContain("Void the authorization");
        var bulk = await BulkCaptureAsync(invoice);
        bulk.Skipped.ShouldBeTrue();
        bulk.Message.ShouldNotBeNull().ShouldContain("nothing left to pay");
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        (await CaptureAsync(payment, 10m)).Success.ShouldBeFalse();
        _gateway.Requests.ShouldBeEmpty();
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    [Fact]
    public async Task TwoAuthorizations_TogetherTakeWhatIsOwed()
    {
        var invoice = await CreateInvoiceAsync(100m);
        await AuthorizeAsync(invoice, 70m, "auth_1");
        await AuthorizeAsync(invoice, 70m, "auth_2");

        var item = await BulkCaptureAsync(invoice);

        item.Succeeded.ShouldBeTrue(item.Message);
        (await CapturedAsync(invoice)).ShouldBe(100m);
        _gateway.Taken.ShouldBe(100m);
    }

    [Fact]
    public async Task AnUnclearCaptureOfAnotherAuthorization_CountsAsTaken()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var first = await AuthorizeAsync(invoice, 70m, "auth_1");
        var second = await AuthorizeAsync(invoice, 70m, "auth_2");
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        (await CaptureAsync(first)).Success.ShouldBeFalse();

        var result = await CaptureAsync(second);

        result.Success.ShouldBeTrue(Text(result));
        _gateway.Taken.ShouldBe(100m);
    }

    [Fact]
    public async Task OtherPaymentsAndGiftCards_AreTakenOffTheCapture()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        await RecordAsync(invoice, 25m, "giftcard", "gc_1");
        await RecordAsync(invoice, 15m, "manual", "bank_1");

        var tooMuch = await CaptureAsync(payment, 61m);
        var result = await CaptureAsync(payment);

        Text(tooMuch).ShouldContain("only owes");
        result.Success.ShouldBeTrue(Text(result));
        _gateway.Taken.ShouldBe(60m);
    }

    [Fact]
    public async Task RefundedMoney_IsOnlyAskedForAgainWhenStaffEnterTheAmount()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var paid = await RecordAsync(invoice, 100m, "manual", "bank_1");
        (await _fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = paid.Id,
            Amount = 30m,
            Reason = "Damaged"
        })).Success.ShouldBeTrue();
        var payment = await AuthorizeAsync(invoice, 100m);

        var automatic = await CaptureAsync(payment);
        var typed = await CaptureAsync(payment, 30m);

        Text(automatic).ShouldContain("refunded");
        typed.Success.ShouldBeTrue(Text(typed));
        _gateway.Taken.ShouldBe(30m);
    }

    [Fact]
    public async Task ForeignCurrency_IsComparedInTheCurrencyOfTheInvoice()
    {
        var invoice = await CreateInvoiceAsync(200m, currency: "EUR", rate: 1.25m);
        var payment = await AuthorizeAsync(invoice, 250m, currency: "EUR");

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(Text(result));
        _gateway.Taken.ShouldBe(200m);
        var saved = await ReadPaymentAsync(payment);
        saved.Amount.ShouldBe(200m);
        saved.AmountInStoreCurrency.ShouldBe(250m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledOrDeletedOrder_IsNotCaptured(bool isDeleted)
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            tracked.IsDeleted = isDeleted;
            tracked.IsCancelled = !isDeleted;
            await db.SaveChangesAsync();
        }

        var result = await CaptureAsync(payment);

        Text(result).ShouldContain("Void the authorization");
        _gateway.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheSameKeyAfterSuccess_ReturnsThePayment()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);

        var first = await CaptureAsync(payment, key: "run-1");
        var second = await CaptureAsync(payment, key: "run-1");
        var other = await CaptureAsync(payment, key: "run-2");

        first.Success.ShouldBeTrue(Text(first));
        second.Success.ShouldBeTrue(Text(second));
        second.ResultObject!.Id.ShouldBe(payment.Id);
        Text(other).ShouldContain("already been captured");
        _gateway.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheSameKeyWhilePending_DoesNotCallTheGatewayTwice()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.IsPending = true;

        var first = await CaptureAsync(payment, key: "run-1");
        var second = await CaptureAsync(payment, key: "run-1");
        var other = await CaptureAsync(payment);

        first.Success.ShouldBeTrue(Text(first));
        second.Success.ShouldBeTrue(Text(second));
        Text(second).ShouldContain("pending");
        other.Success.ShouldBeFalse();
        _gateway.Requests.Count.ShouldBe(1);
        (await ReadPaymentAsync(payment)).CaptureStatus.ShouldBe(PaymentCaptureStatus.Authorized);

        // The webhook that confirms it is lost, so staff ask again
        _gateway.IsPending = false;
        var confirmed = await CaptureAsync(payment);
        confirmed.Success.ShouldBeTrue(Text(confirmed));
        _gateway.Requests.Count.ShouldBe(1);
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    [Fact]
    public async Task APartialCaptureWithALostAnswer_IsFoundAtTheGateway()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;

        var result = await CaptureAsync(payment, 40m);

        result.Success.ShouldBeTrue(Text(result));
        _gateway.Taken.ShouldBe(40m);
        (await ReadPaymentAsync(payment)).Amount.ShouldBe(40m);
    }

    [Fact]
    public async Task ARetryOfAnUnclearPartialCapture_LooksItUpFirst()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        var first = await CaptureAsync(payment, 40m);
        _gateway.CanLookUp = true;

        // Another amount, as somebody would do who thinks that the first one failed
        var second = await CaptureAsync(payment, 50m);

        first.Success.ShouldBeFalse();
        Text(first).ShouldContain("not known yet");
        second.Success.ShouldBeTrue(Text(second));
        _gateway.Taken.ShouldBe(40m);
        _gateway.Requests.Count.ShouldBe(1);
        (await ReadPaymentAsync(payment)).Amount.ShouldBe(40m);
        (await ReadInvoiceAsync(invoice)).Notes.ShouldContain(n => n.Description!.Contains("no clear answer"));
    }

    [Fact]
    public async Task ARetryWithTheSameAmount_SendsTheSameKey()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        (await CaptureAsync(payment, 40m)).Success.ShouldBeFalse();

        var second = await CaptureAsync(payment, 40m);

        second.Success.ShouldBeTrue(Text(second));
        _gateway.Requests.Count.ShouldBe(2);
        _gateway.Requests.Select(r => r.IdempotencyKey).Distinct().ShouldHaveSingleItem().ShouldNotBeNull().Length.ShouldBe(32);
        _gateway.Taken.ShouldBe(40m);
    }

    [Fact]
    public async Task WithoutAKeyAndWithoutAnAnswer_NothingIsSentAgain()
    {
        UseProvider(new UnkeyedProvider(_gateway));
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        await AgeAttemptsAsync(invoice);

        var retry = await CaptureAsync(payment);

        retry.Success.ShouldBeFalse();
        Text(retry).ShouldContain("not known yet");
        _gateway.Requests.Count.ShouldBe(1);

        // Staff find it at the gateway and record it
        (await CaptureAsync(payment, isManual: true)).Success.ShouldBeTrue();
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    [Fact]
    public async Task WhenTheGatewaySaysNothingWasCaptured_ItIsSentAgainLater()
    {
        UseProvider(new UnkeyedProvider(_gateway));
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.FailNextRequest = true;
        (await CaptureAsync(payment)).Success.ShouldBeFalse();

        var tooEarly = await CaptureAsync(payment);
        await AgeAttemptsAsync(invoice);
        var later = await CaptureAsync(payment);

        Text(tooEarly).ShouldContain("Try again in 15 minutes");
        later.Success.ShouldBeTrue(Text(later));
        _gateway.Taken.ShouldBe(100m);
    }

    [Fact]
    public async Task AProviderThatOnlyHasTheOldMethod_StillCaptures()
    {
        UseProvider(new PlainProvider(_gateway));
        var invoice = await CreateInvoiceAsync(60m);
        var payment = await AuthorizeAsync(invoice, 100m);

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(Text(result));
        Text(result).ShouldContain("can stay reserved");
        _gateway.Taken.ShouldBe(60m);
    }

    [Fact]
    public async Task ARefusedCapture_CanBeTriedAgainWithAnotherKey()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.RefuseNextRequest = true;
        (await CaptureAsync(payment, key: "run-1")).Success.ShouldBeFalse();

        var second = await CaptureAsync(payment, key: "run-1");

        second.Success.ShouldBeTrue(Text(second));
        _gateway.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task AnUnclearCapture_BlocksTheVoid_UntilStaffSayNothingWasCaptured()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        await CaptureAsync(payment);
        var payments = _fixture.GetService<IPaymentService>();

        var refused = await payments.VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });
        var manual = await payments.VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id, IsManualVoid = true });

        refused.Success.ShouldBeFalse();
        Text(refused).ShouldContain("may have gone through");
        manual.Success.ShouldBeTrue(Text(manual));
    }

    [Fact]
    public async Task AnUnclearCaptureOfAnOrderThatIsPaidSince_IsStillLookedUp()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);
        _gateway.LoseNextAnswer = true;
        _gateway.CanLookUp = false;
        await CaptureAsync(payment);
        await RecordAsync(invoice, 100m, "manual", "bank_1");
        _gateway.CanLookUp = true;

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(Text(result));
        _gateway.Requests.Count.ShouldBe(1);
        (await CapturedAsync(invoice)).ShouldBe(200m, "money that the gateway took is recorded");
    }

    [Fact]
    public async Task ConcurrentCaptures_ReachTheGatewayOnce()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await AuthorizeAsync(invoice, 100m);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            return await ((IPaymentService)scope.ServiceProvider.GetService(typeof(IPaymentService))!)
                .CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });
        })));

        _gateway.Requests.Count.ShouldBe(1);
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    [Fact]
    public async Task ManualCaptureOfMoreThanIsOwed_IsRecordedWithAWarning()
    {
        var invoice = await CreateInvoiceAsync(60m);
        var payment = await AuthorizeAsync(invoice, 100m);

        var result = await CaptureAsync(payment, isManual: true);

        result.Success.ShouldBeTrue(Text(result));
        Text(result).ShouldContain("Refund the difference");
        (await CapturedAsync(invoice)).ShouldBe(100m);
    }

    private void UseProvider(IPaymentProvider provider) =>
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(Alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider, new PaymentProviderSetting { ProviderAlias = Alias, IsEnabled = true }));

    private async Task<Invoice> CreateInvoiceAsync(decimal total, params (string Name, decimal Amount)[] lines) =>
        await CreateInvoiceAsync(total, "USD", null, lines);

    private async Task<Invoice> CreateInvoiceAsync(decimal total, string currency, decimal? rate, params (string Name, decimal Amount)[] lines)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice("capture@example.com", total: total);
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = rate;
        if (lines.Length > 0)
        {
            var warehouse = data.CreateWarehouse("Main", "GB");
            var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Pending);
            foreach (var (name, amount) in lines)
            {
                data.CreateLineItem(order, name: name, quantity: 1, amount: amount, isTaxable: false, taxRate: 0m);
            }
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private Task<Payment> AuthorizeAsync(Invoice invoice, decimal amount, string transactionId = "auth_1", string? currency = null) =>
        RecordAsync(invoice, amount, Alias, transactionId, PaymentCaptureStatus.Authorized, currency);

    private async Task<Payment> RecordAsync(
        Invoice invoice,
        decimal amount,
        string alias,
        string transactionId,
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured,
        string? currency = null)
    {
        var result = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = alias,
            TransactionId = transactionId,
            Amount = amount,
            CurrencyCode = currency ?? invoice.CurrencyCode,
            CaptureStatus = status
        });
        result.Success.ShouldBeTrue(Text(result));
        return result.ResultObject!;
    }

    private Task<CrudResult<Payment>> CaptureAsync(Payment payment, decimal? amount = null, string? key = null, bool isManual = false) =>
        _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = payment.Id,
            Amount = amount,
            IdempotencyKey = key,
            IsManualCapture = isManual
        });

    private async Task<BulkOrderActionItemResultDto> BulkCaptureAsync(Invoice invoice)
    {
        var result = await _fixture.GetService<IOrderOpsService>().BulkCaptureAsync(new BulkOrderCaptureParameters { InvoiceIds = [invoice.Id] });
        result.Success.ShouldBeTrue(Text(result));
        return result.ResultObject!.Items.ShouldHaveSingleItem();
    }

    private async Task<decimal> CapturedAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync())
            .Where(p => p is { PaymentSuccess: true, CaptureStatus: PaymentCaptureStatus.Captured, PaymentType: PaymentType.Payment })
            .Sum(p => p.Amount);
    }

    private async Task<Payment> ReadPaymentAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
    }

    private async Task<Invoice> ReadInvoiceAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
    }

    /// <summary>As if the last request was sent an hour ago.</summary>
    private async Task AgeAttemptsAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        foreach (var payment in tracked.Payments!)
        {
            if (CaptureAttempts.FindOpen(tracked, payment) is { } open)
            {
                CaptureAttempts.Save(tracked, open with { SentUtc = open.SentUtc.AddHours(-1), StartedUtc = open.StartedUtc.AddHours(-1) });
            }
        }

        await db.SaveChangesAsync();
    }

    private static string Text<T>(CrudResult<T> result) => string.Join(" ", result.Messages.Select(m => m.Message));

    /// <summary>
    /// A gateway that remembers what it took, and can lose its answer.
    /// </summary>
    private sealed class CaptureGateway
    {
        private readonly Dictionary<string, PaymentCaptureResult> _answers = [];
        private readonly Dictionary<string, decimal> _captured = [];

        public List<PaymentCaptureRequest> Requests { get; } = [];
        public bool LoseNextAnswer { get; set; }
        public bool FailNextRequest { get; set; }
        public bool RefuseNextRequest { get; set; }
        public bool IsPending { get; set; }
        public bool CanLookUp { get; set; } = true;
        public decimal Released { get; set; }
        public decimal Taken => _captured.Values.Sum();

        public PaymentCaptureResult Capture(PaymentCaptureRequest request)
        {
            lock (_captured)
            {
                Requests.Add(request);
                if (request.IdempotencyKey is { } key && _answers.TryGetValue(key, out var answer))
                {
                    return answer;
                }

                if (RefuseNextRequest)
                {
                    RefuseNextRequest = false;
                    return PaymentCaptureResult.Failure("Not allowed now.", "refused");
                }

                if (FailNextRequest)
                {
                    FailNextRequest = false;
                    throw new TimeoutException("No answer.");
                }

                var amount = request.Amount ?? request.AuthorizedAmount ?? 100m;
                _captured[request.TransactionId] = _captured.GetValueOrDefault(request.TransactionId) + amount;
                var result = IsPending
                    ? PaymentCaptureResult.Pending($"cap_{Requests.Count}", amount)
                    : PaymentCaptureResult.Successful($"cap_{Requests.Count}", amount);
                _answers[request.IdempotencyKey ?? Guid.NewGuid().ToString()] = result;
                if (LoseNextAnswer)
                {
                    LoseNextAnswer = false;
                    throw new TimeoutException("No answer.");
                }

                return result;
            }
        }

        public PaymentCaptureLookup LookUp(string transactionId) =>
            !CanLookUp
                ? PaymentCaptureLookup.Unknown
                : _captured.TryGetValue(transactionId, out var amount)
                    ? PaymentCaptureLookup.Captured(amount, "cap_found", IsPending)
                    : PaymentCaptureLookup.Nothing;
    }

    /// <summary>A provider that has only what <see cref="IPaymentProvider"/> asks for.</summary>
    private class PlainProvider(CaptureGateway gateway) : PaymentProviderBase
    {
        protected CaptureGateway Gateway { get; } = gateway;

        public override PaymentProviderMetadata Metadata => new() { Alias = Alias, DisplayName = "Capture test", SupportsAuthAndCapture = true };

        public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];

        public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override Task<PaymentCaptureResult> CapturePaymentAsync(string transactionId, decimal? amount, string? currencyCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gateway.Capture(new PaymentCaptureRequest { TransactionId = transactionId, Amount = amount, CurrencyCode = currencyCode }));
    }

    private class UnkeyedProvider(CaptureGateway gateway) : PlainProvider(gateway), IPaymentCaptureProvider
    {
        public virtual TimeSpan? CaptureKeyLifetime => null;

        public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gateway.Capture(request));

        public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Gateway.LookUp(request.TransactionId));

        public Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
        {
            Gateway.Released += request.AuthorizedAmount!.Value - request.Amount!.Value;
            return Task.FromResult(true);
        }
    }

    private sealed class KeyedProvider(CaptureGateway gateway) : UnkeyedProvider(gateway)
    {
        public override TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);
    }
}
