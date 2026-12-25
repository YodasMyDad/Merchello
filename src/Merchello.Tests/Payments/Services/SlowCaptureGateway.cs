using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A gateway that remembers keys. The first request gets no answer and is processed until the test ends that. A repeat is
/// refused meanwhile, and a look-up lists only what is finished.
/// </summary>
internal sealed class SlowCaptureGateway : PaymentProviderBase, IPaymentCaptureProvider
{
    private readonly Dictionary<string, decimal> _done = [];
    private (string Key, decimal Amount)? _processing;

    public bool IsSlow { get; set; } = true;

    /// <summary>What it took is not final yet.</summary>
    public bool IsPending { get; set; }

    public List<string> Keys { get; } = [];
    public decimal Taken => _done.Values.Sum();
    public void CompleteTheFirst() { _done[_processing!.Value.Key] = _processing.Value.Amount; _processing = null; }

    /// <summary>Took money for a capture that this test did not send.</summary>
    public void TakeElsewhere(decimal amount) => _done["elsewhere"] = amount;

    public override PaymentProviderMetadata Metadata => new() { Alias = "slow", DisplayName = "Slow", SupportsAuthAndCapture = true };
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];
    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        Keys.Add(request.IdempotencyKey!);
        if (_done.TryGetValue(request.IdempotencyKey!, out var amount))
        {
            return Task.FromResult(PaymentCaptureResult.Successful("cap", amount));
        }

        if (_processing?.Key == request.IdempotencyKey)
        {
            return Task.FromResult(PaymentCaptureResult.Failure("409 Conflict: a request with this key is being processed.", "409"));
        }

        if (IsSlow)
        {
            IsSlow = false;
            _processing = (request.IdempotencyKey!, request.Amount ?? request.AuthorizedAmount!.Value);
            throw new TimeoutException("No answer.");
        }

        _done[request.IdempotencyKey!] = request.Amount ?? request.AuthorizedAmount!.Value;
        return Task.FromResult(PaymentCaptureResult.Successful("cap", request.Amount ?? request.AuthorizedAmount!.Value));
    }

    public override Task<PaymentVoidResult> VoidPaymentAsync(string transactionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Taken > 0m ? PaymentVoidResult.Failure("Captured already") : PaymentVoidResult.Successful(transactionId));

    // It lists only what is finished
    public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(Taken > 0m ? PaymentCaptureLookup.Captured(Taken, "cap", IsPending) : PaymentCaptureLookup.Nothing);
}
