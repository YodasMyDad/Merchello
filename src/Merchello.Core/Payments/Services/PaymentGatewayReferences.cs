using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Remembers on the invoice which payment belongs to which gateway reference. Some gateways identify a payment in their
/// webhooks by another ID than the one we store to capture and refund it. Without this, a webhook for a second charge
/// looks like news about the first one. See "Gateway references" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal static class PaymentGatewayReferences
{
    internal const string Key = "PaymentGatewayReferences";

    /// <summary>
    /// The payment known by this reference, or null.
    /// </summary>
    internal static Payment? Find(Invoice invoice, IReadOnlyCollection<Payment> payments, string gatewayReference) =>
        Read(invoice).TryGetValue(gatewayReference.Trim(), out var paymentId)
            ? payments.FirstOrDefault(p => p.Id == paymentId)
            : null;

    internal static bool IsKnown(Invoice invoice, string gatewayReference) => Read(invoice).ContainsKey(gatewayReference.Trim());

    /// <summary>
    /// The payment a webhook is about when the reference is new and a payment was recorded without one, for example by an
    /// older version. A payment that is known by another reference is another charge, and never returned.
    /// </summary>
    internal static Payment? FindWithoutReference(Invoice invoice, IEnumerable<Payment> payments, decimal amount)
    {
        var known = Read(invoice).Values.ToHashSet();
        return payments
            .Where(p => p.PaymentSuccess && !known.Contains(p.Id))
            .OrderByDescending(p => p.Amount == amount || p.AuthorizedAmount == amount)
            .ThenByDescending(p => p.CaptureStatus == PaymentCaptureStatus.Authorized)
            .ThenBy(p => p.DateCreated)
            .FirstOrDefault();
    }

    /// <summary>
    /// A payment of the same amount that only a webhook has told us about, stored under the webhook's reference. The
    /// amount does not prove that it is the payment that checkout now has the answer to, so never treat the two as one.
    /// </summary>
    internal static Payment? FindPossibleDuplicate(Invoice invoice, IEnumerable<Payment> payments, decimal amount)
    {
        var references = Read(invoice);
        return payments
            .Where(p => p.PaymentSuccess &&
                        p.Amount == amount &&
                        p.WebhookEventId != null &&
                        p.IdempotencyKey == null &&
                        references.ContainsValue(p.Id))
            .OrderBy(p => p.DateCreated)
            .FirstOrDefault();
    }

    /// <summary>
    /// How the reference is written in the invoice's extended data in the database: as JSON inside a JSON text.
    /// </summary>
    internal static string ToStoredText(string gatewayReference) =>
        JsonEncodedText.Encode(JsonEncodedText.Encode(gatewayReference.Trim()).ToString()).ToString();

    internal static void Save(Invoice invoice, string gatewayReference, Guid paymentId)
    {
        var references = Read(invoice);
        references[gatewayReference.Trim()] = paymentId;
        invoice.ExtendedData[Key] = JsonSerializer.Serialize(references);
    }

    private static Dictionary<string, Guid> Read(Invoice invoice)
    {
        if (!invoice.ExtendedData.TryGetValue(Key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Guid>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
