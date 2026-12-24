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
    public static void Record(Order order, Order before, bool wasInterrupted, bool isRefused)
    {
        var hadEarlierAttempt =
            before.FulfilmentRetryCount > 0 ||
            !string.IsNullOrWhiteSpace(before.FulfilmentErrorMessage) ||
            before.ExtendedData.ContainsKey(ExtendedDataKey);
        order.ExtendedData[ExtendedDataKey] =
            !wasInterrupted &&
            isRefused &&
            (!hadEarlierAttempt || IsCertain(before.FulfilmentErrorMessage, before.FulfilmentRetryCount, before.ExtendedData));
    }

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
