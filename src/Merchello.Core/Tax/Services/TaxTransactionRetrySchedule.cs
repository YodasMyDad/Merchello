using System.Globalization;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// The state, kept in the extended data of an invoice, of a change that the tax provider did not record: when to try
/// again and how often it was tried.
/// </summary>
internal static class TaxTransactionRetrySchedule
{
    /// <summary>
    /// The last attempt is more than a week after the first. Stripe repeats the answer to a request, also a failure, for at
    /// least 24 hours, so attempts must go on for longer than that.
    /// </summary>
    public const int MaxAttempts = 12;

    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(4),
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(24)
    ];

    /// <summary>
    /// When to look again at a change that cannot be sent now, because the order is on hold or the provider is switched off.
    /// </summary>
    private static readonly TimeSpan PostponeDelay = TimeSpan.FromHours(1);

    public static bool IsPending(IReadOnlyDictionary<string, object>? extendedData) => GetRetryAtUtc(extendedData) != null;

    public static DateTime? GetRetryAtUtc(IReadOnlyDictionary<string, object>? extendedData) =>
        extendedData != null &&
        extendedData.TryGetValue(TaxLifecycleExtendedDataKeys.RetryAtUtc, out var raw) &&
        DateTime.TryParse(
            Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var retryAtUtc)
            ? retryAtUtc
            : null;

    /// <summary>
    /// Counts a failed attempt and sets the time of the next one.
    /// </summary>
    /// <returns>The number of failed attempts. No further attempt is set once it is <see cref="MaxAttempts"/>.</returns>
    public static int RecordFailure(Dictionary<string, object> extendedData, DateTime nowUtc)
    {
        var attempts = IsPending(extendedData) &&
                       extendedData.TryGetValue(TaxLifecycleExtendedDataKeys.RetryAttempts, out var raw) &&
                       int.TryParse(
                           Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture),
                           NumberStyles.Integer,
                           CultureInfo.InvariantCulture,
                           out var earlierAttempts)
            ? earlierAttempts + 1
            : 1;

        extendedData[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true;
        if (attempts >= MaxAttempts)
        {
            Clear(extendedData);
            return attempts;
        }

        extendedData[TaxLifecycleExtendedDataKeys.RetryAttempts] = attempts;
        extendedData[TaxLifecycleExtendedDataKeys.RetryAtUtc] =
            (nowUtc + Delays[Math.Min(attempts, Delays.Length) - 1]).ToString("O", CultureInfo.InvariantCulture);
        return attempts;
    }

    /// <summary>
    /// Sets the time of the next attempt without counting this one: the provider was not asked.
    /// </summary>
    public static void Postpone(Dictionary<string, object> extendedData, DateTime nowUtc) =>
        SetNext(extendedData, nowUtc + PostponeDelay);

    public static void SetNext(Dictionary<string, object> extendedData, DateTime retryAtUtc) =>
        extendedData[TaxLifecycleExtendedDataKeys.RetryAtUtc] = retryAtUtc.ToString("O", CultureInfo.InvariantCulture);

    public static void Clear(Dictionary<string, object> extendedData)
    {
        extendedData.Remove(TaxLifecycleExtendedDataKeys.RetryAtUtc);
        extendedData.Remove(TaxLifecycleExtendedDataKeys.RetryAttempts);
    }
}
