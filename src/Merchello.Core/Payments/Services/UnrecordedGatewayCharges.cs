using System.Collections.Concurrent;
using Merchello.Core.Payments.Services.Parameters;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Charges a gateway took that could not be saved, for example because the database was down. A retry with the same
/// idempotency key then saves the charge instead of taking the money again. This is memory of one server only: after a
/// restart the gateway's webhook, or the logged transaction, is what is left.
/// </summary>
internal static class UnrecordedGatewayCharges
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private static readonly ConcurrentDictionary<string, (RecordPaymentParameters Charge, DateTime ExpiresUtc)> Charges = new(StringComparer.Ordinal);

    internal static void Remember(string idempotencyKey, RecordPaymentParameters charge)
    {
        var nowUtc = DateTime.UtcNow;
        foreach (var expired in Charges.Where(c => c.Value.ExpiresUtc <= nowUtc))
        {
            Charges.TryRemove(expired);
        }

        Charges[idempotencyKey] = (charge, nowUtc.Add(Retention));
    }

    internal static void Forget(string idempotencyKey) => Charges.TryRemove(idempotencyKey, out _);

    internal static RecordPaymentParameters? Find(string? idempotencyKey) =>
        !string.IsNullOrEmpty(idempotencyKey) &&
        Charges.TryGetValue(idempotencyKey, out var entry) &&
        entry.ExpiresUtc > DateTime.UtcNow
            ? entry.Charge
            : null;
}
