using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Remembers on an order whether it is certain that the fulfilment provider does not have it. A submission that timed out
/// may have arrived, so one unclear attempt counts until the provider gives a reference.
/// </summary>
internal static partial class FulfilmentRefusal
{
    internal const string ExtendedDataKey = "Fulfilment:EveryAttemptRefused";

    /// <param name="order">The order that gets the outcome of a failed attempt.</param>
    /// <param name="before">The same order as it was before the attempt.</param>
    /// <param name="wasInterrupted">An earlier attempt was started and its outcome was never recorded.</param>
    /// <param name="isRefused">
    /// What the provider said about this attempt. Its error text proves nothing: the order can have arrived before a later
    /// call was refused.
    /// </param>
    /// <param name="isConfirmed">A person confirmed that no earlier attempt arrived.</param>
    public static void Record(Order order, Order before, bool wasInterrupted, bool isRefused, bool isConfirmed = false)
    {
        order.ExtendedData[ExtendedDataKey] =
            isRefused &&
            (isConfirmed || (!wasInterrupted && !HasUncertainAttempt(before)));
    }

    /// <summary>Whether an earlier attempt failed without it being certain that the provider does not have the order.</summary>
    public static bool HasUncertainAttempt(Order order) =>
        (order.FulfilmentRetryCount > 0 ||
         !string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) ||
         order.ExtendedData.ContainsKey(ExtendedDataKey)) &&
        !IsCertain(order.FulfilmentErrorMessage, order.FulfilmentRetryCount, order.ExtendedData);

    /// <summary>
    /// True when an order without a provider reference is certainly not at the provider. An order without an error is still
    /// being sent.
    /// </summary>
    public static bool IsCertain(string? error, int attempts, IReadOnlyDictionary<string, object> extendedData)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        // Older versions only kept the last error, so it says nothing about the attempts before it.
        return extendedData.TryGetValue(ExtendedDataKey, out var recorded)
            ? recorded.UnwrapJsonElement() is true
            : attempts == 1 && RefusedSignInRegex().IsMatch(error);
    }

    [GeneratedRegex(@"^\s*(Unauthori[sz]ed|Forbidden)\s*\.?\s*$|\b401\W{1,3}Unauthori[sz]ed\b|\b403\W{1,3}Forbidden\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RefusedSignInRegex();
}
