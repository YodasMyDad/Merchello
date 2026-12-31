using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A gateway that gives a repeat with the same key the first answer, "including 500 errors", as Stripe and Nexi do:
/// https://docs.stripe.com/api/idempotent_requests, https://developer.nexigroup.com/nexi-checkout/en-EU/api/
/// The first key always gets a 500, and takes nothing.
/// </summary>
internal sealed class ReplayingCaptureGateway : PaymentProviderBase, IPaymentCaptureProvider
{
    public List<string> Keys { get; } = [];
    public decimal Taken { get; private set; }
    public bool CanLookUp { get; set; } = true;
    public bool IsVoided { get; private set; }
    public Func<Task>? OnLookUp { get; set; }

    public override PaymentProviderMetadata Metadata => new() { Alias = "slow", DisplayName = "Slow", SupportsAuthAndCapture = true };
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];
    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        lock (Keys)
        {
            Keys.Add(request.IdempotencyKey!);
            if (request.IdempotencyKey == Keys[0])
            {
                return Task.FromResult(PaymentCaptureResult.Failure("500", PaymentCaptureErrorCodes.OutcomeUnknown));
            }

            Taken += request.Amount ?? request.AuthorizedAmount!.Value;
            return Task.FromResult(PaymentCaptureResult.Successful("cap", Taken));
        }
    }

    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (OnLookUp != null)
        {
            await OnLookUp();
        }

        return !CanLookUp ? PaymentCaptureLookup.Unknown : Taken > 0m ? PaymentCaptureLookup.Captured(Taken, "cap") : PaymentCaptureLookup.Nothing;
    }

    public override Task<PaymentVoidResult> VoidPaymentAsync(string transactionId, CancellationToken cancellationToken = default)
    {
        IsVoided = true;
        return Task.FromResult(PaymentVoidResult.Successful(transactionId));
    }
}
