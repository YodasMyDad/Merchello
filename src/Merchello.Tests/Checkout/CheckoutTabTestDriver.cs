using Merchello.Core.Payments.Dtos;

namespace Merchello.Tests.Checkout;

/// <summary>
/// One browser tab. Keeps and drops idempotency keys as payment-attempts.ts does, which has its own tests.
/// </summary>
internal sealed class CheckoutTabTestDriver(string name)
{
    private readonly Dictionary<string, string> _keys = [];

    internal string Name => name;

    internal Guid? InvoiceId { get; set; }

    /// <summary>The tab shows the confirmation page.</summary>
    internal bool IsDone { get; private set; }

    /// <summary>3D Secure that waits for the shopper.</summary>
    internal (string Fingerprint, string Key, string PaymentIntentId, Guid InvoiceId)? Challenge { get; set; }

    internal string GetKey(string fingerprint) =>
        _keys.TryGetValue(fingerprint, out var key) ? key : $"pay_{Guid.NewGuid():N}";

    internal void OnSent(string fingerprint, string key) => _keys[fingerprint] = key;

    internal void OnAnswered(string fingerprint, ProcessPaymentResultDto answer)
    {
        if (answer.InvoiceId != Guid.Empty)
        {
            InvoiceId = answer.InvoiceId;
        }

        switch (answer)
        {
            case { Success: true, Status: "pending" }:
            case { Status: "notCharged" or "unconfirmed" }:
                break;
            case { Status: "requiresAction" }:
                _keys.Remove(fingerprint); // Kept again when the shopper has passed 3D Secure
                break;
            case { Success: true }:
                IsDone = true;
                break;
            default:
                if (answer.IsPaymentAttemptOver)
                {
                    _keys.Remove(fingerprint);
                }

                break;
        }
    }

    internal void KeepOnly(List<string>? openKeys)
    {
        foreach (var fingerprint in _keys.Where(k => openKeys?.Contains(k.Value) == false).Select(k => k.Key).ToList())
        {
            _keys.Remove(fingerprint);
        }
    }
}
