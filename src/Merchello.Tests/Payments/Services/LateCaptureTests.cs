using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// The answer to a capture gets lost, and the gateway only finishes it much later. Its webhook can name the authorization,
/// the capture, or both. The order must show what the gateway took, no more and no less.
/// </summary>
[Collection("Integration Tests")]
public class LateCaptureTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Alias = "late";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private readonly LateGateway _gateway = new();
    private Invoice _invoice = null!;
    private Payment _payment = null!;

    public async Task InitializeAsync()
    {
        _harness.Use(_gateway);
        _invoice = await _harness.CreateInvoiceAsync();
        _payment = await _harness.RecordAsync(_invoice, Alias, "auth_1", PaymentCaptureStatus.Authorized);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("auth_1", null)]
    [InlineData("cap_1", "auth_1")]
    public async Task CaptureThatGoesThroughAfterANewerOne_IsAdded(string transactionId, string? originalId)
    {
        await CaptureTwiceAsync();

        (await WebhookAsync(40m, transactionId, originalId, "evt_1")).ShouldBe(200);
        (await WebhookAsync(40m, transactionId, originalId, "evt_2")).ShouldBe(200);

        _gateway.Taken.ShouldBe(80m);
        (await _harness.DescribeAsync(_invoice)).ShouldBe("auth_1 Captured 80");
        (await NotesAsync("An earlier capture went through after all")).ShouldBe(1);
    }

    [Fact]
    public async Task EventOfTheNewerCapture_AddsNothing()
    {
        await CaptureTwiceAsync(finishFirst: false);

        (await WebhookAsync(40m, "cap_2", "auth_1", "evt_1")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("auth_1 Captured 40");
    }

    [Fact]
    public async Task GatewayThatCannotSay_SendsTheEventAgain()
    {
        await CaptureTwiceAsync();
        _gateway.IsDown = true;
        (await WebhookAsync(40m, "auth_1", null, "evt_1")).ShouldBe(500);
        (await _harness.DescribeAsync(_invoice)).ShouldBe("auth_1 Captured 40");

        _gateway.IsDown = false;
        (await WebhookAsync(40m, "auth_1", null, "evt_1")).ShouldBe(200);
        (await _harness.DescribeAsync(_invoice)).ShouldBe("auth_1 Captured 80");
    }

    /// <summary>PayPal: refunds need the ID of the capture, so every capture is a payment of its own.</summary>
    [Fact]
    public async Task PaymentWithTheIdOfTheNewerCapture_KeepsItsAmount()
    {
        _gateway.ReplacesId = true;
        await CaptureTwiceAsync();

        (await WebhookAsync(40m, "cap_1", "auth_1", "evt_1")).ShouldBe(200);
        (await WebhookAsync(40m, "cap_2", "auth_1", "evt_2")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("cap_1 Captured 40, cap_2 Captured 40");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(40)]
    public async Task CaptureThatAWebhookRecordedByItsOwnId_IsNotRecordedAgain(int amount)
    {
        (await CaptureAsync(amount)).Success.ShouldBeFalse();
        _gateway.FinishFirst();
        (await WebhookAsync(amount, "cap_1", null, "evt_1")).ShouldBe(200);

        var result = await CaptureAsync(amount);
        await CaptureAsync(amount);

        result.Success.ShouldBeTrue();
        result.ResultObject!.TransactionId.ShouldBe("cap_1");
        _gateway.Taken.ShouldBe(amount);
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"auth_1 Voided 100, cap_1 Captured {amount}");
        (await NotesAsync("is on record as payment cap_1")).ShouldBe(1);
    }

    [Fact]
    public async Task RestOfWhatTheGatewayTook_IsRecordedBesideTheKnownCapture()
    {
        (await CaptureAsync(100m)).Success.ShouldBeFalse();
        _gateway.FinishFirst();
        (await WebhookAsync(40m, "cap_1", null, "evt_1")).ShouldBe(200);

        (await CaptureAsync(null)).Success.ShouldBeTrue();

        (await _harness.DescribeAsync(_invoice)).ShouldBe("auth_1 Captured 60, cap_1 Captured 40");
    }

    /// <summary>The answer to the first capture is lost, "nothing taken" closes it after 16 minutes, and a second one succeeds.</summary>
    private async Task CaptureTwiceAsync(bool finishFirst = true)
    {
        (await CaptureAsync(40m)).Success.ShouldBeFalse();
        await using (var db = fixture.CreateDbContext())
        {
            var invoice = await db.Invoices.SingleAsync(i => i.Id == _invoice.Id);
            var open = CaptureAttempts.FindOpen(invoice, _payment)!;
            CaptureAttempts.Save(invoice, open with { SentUtc = open.SentUtc.AddMinutes(-16), StartedUtc = open.StartedUtc.AddMinutes(-16) });
            await db.SaveChangesAsync();
        }

        (await CaptureAsync(40m)).Success.ShouldBeTrue();
        if (finishFirst)
        {
            _gateway.FinishFirst();
        }
    }

    private async Task<CrudResult<Payment>> CaptureAsync(decimal? amount)
    {
        var result = await _harness.Payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = _payment.Id, Amount = amount });
        fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private Task<int> WebhookAsync(decimal amount, string transactionId, string? originalId, string eventId)
    {
        _gateway.Event = new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.PaymentCompleted,
            EventId = eventId,
            TransactionId = transactionId,
            OriginalTransactionId = originalId,
            InvoiceId = _invoice.Id,
            Amount = amount,
            CurrencyCode = "GBP"
        };
        return _harness.PostAsync(Alias, "{}");
    }

    private async Task<int> NotesAsync(string text) =>
        (await _harness.LoadAsync(_invoice)).Notes!.Count(n => n.Description!.Contains(text, StringComparison.Ordinal));

    private sealed class LateGateway : PaymentProviderBase, IPaymentCaptureProvider
    {
        private decimal? _first;
        private int _captures;

        public decimal Taken { get; private set; }

        public bool IsDown { get; set; }

        public bool ReplacesId { get; set; }

        public WebhookProcessingResult Event { get; set; } = null!;

        public override PaymentProviderMetadata Metadata => new() { Alias = Alias, DisplayName = "Late", SupportsAuthAndCapture = true };

        public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);

        public void FinishFirst() => Taken += _first!.Value;

        public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];

        public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
        {
            var amount = request.Amount ?? request.AuthorizedAmount!.Value;
            _captures++;
            if (_first == null)
            {
                _first = amount;
                throw new TimeoutException("lost");
            }

            Taken += amount;
            return Task.FromResult(PaymentCaptureResult.Successful($"cap_{_captures}", amount, ReplacesId));
        }

        public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsDown
                ? PaymentCaptureLookup.Unknown
                : Taken > 0m ? PaymentCaptureLookup.Captured(Taken, "cap_1") : PaymentCaptureLookup.Nothing);

        public override Task<bool> ValidateWebhookAsync(string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public override Task<WebhookProcessingResult> ProcessWebhookAsync(string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default) =>
            Task.FromResult(Event);
    }
}
