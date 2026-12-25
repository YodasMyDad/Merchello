using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Remembers when a payment request arrived. Its body can come much later, and it can wait for another payment.
/// </summary>
internal static class PaymentArrival
{
    private static readonly object ItemKey = new();

    internal static void Record(HttpContext context) => context.Items.TryAdd(ItemKey, DateTime.UtcNow);

    internal static DateTime? Get(HttpContext? context) =>
        context?.Items.TryGetValue(ItemKey, out var arrived) == true ? arrived as DateTime? : null;
}
