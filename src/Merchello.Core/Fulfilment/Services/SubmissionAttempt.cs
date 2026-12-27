using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Remembers on an order which attempt to send it is running. An attempt that hangs is given up after a while and another
/// one can start. When the first one ends after all, its failure says nothing about the newer one.
/// </summary>
internal static class SubmissionAttempt
{
    private const string Key = "Fulfilment:SubmissionAttempt";

    public static void Start(Order order, Guid attemptId)
    {
        order.ExtendedData[Key] = attemptId.ToString("N");
        // From now on this mark means that an older attempt ended without a clear answer while this one was running.
        order.ExtendedData.Remove(UnclearSubmission.ExtendedDataKey);
        order.ExtendedData.Remove(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
        UnsentOrder.Forget(order);
    }

    /// <summary>
    /// Whether this is the last attempt that was started. Without a record it is, unless another one saved its outcome.
    /// </summary>
    public static bool IsCurrent(Order order, Guid attemptId) =>
        Get(order) is { } running ? running == attemptId.ToString("N") : UnclearSubmission.IsUnfinished(order);

    public static bool IsAnyRunning(Order order) => Get(order) != null;

    public static void Finish(Order order) => order.ExtendedData.Remove(Key);

    private static string? Get(Order order) =>
        order.ExtendedData.TryGetValue(Key, out var recorded) ? recorded.UnwrapJsonElement()?.ToString() : null;
}
