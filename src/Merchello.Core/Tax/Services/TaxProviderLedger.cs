using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// The one request of an invoice that the tax provider has not answered. It is stored before it is sent, so every server
/// sees it, and it stays until there is an answer. Without one it is not known whether the provider recorded it, so nothing
/// else is sent for the invoice before exactly the same request was sent again and answered.
/// </summary>
/// <remarks>Works on the extended data of an invoice. Read and write that in one transaction, with the invoice row locked.</remarks>
internal static class TaxProviderLedger
{
    /// <summary>
    /// When the retry job looks at a request whose server stopped before the answer. Longer than a provider may take.
    /// </summary>
    private static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(5);

    private static readonly string[] AnswerKeys =
    [
        Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc,
        Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId,
        Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc,
        Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds,
        TaxLifecycleExtendedDataKeys.CommittedFingerprint,
        TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId
    ];

    public static TaxProviderRequest? GetOpenRequest(IReadOnlyDictionary<string, object>? data)
    {
        if (GetText(data, TaxLifecycleExtendedDataKeys.OpenRequest) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TaxProviderRequest>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What the provider has answered so far, as text to compare.</summary>
    public static string GetAnswers(IReadOnlyDictionary<string, object>? data) =>
        string.Join('\n', AnswerKeys.Select(key => GetText(data, key)));

    /// <summary>
    /// Stores a request before it is sent.
    /// </summary>
    /// <param name="answers">What <see cref="GetAnswers"/> returned for the data that the request was made from.</param>
    /// <returns>False when another server has sent something since. The request must not be sent then, and a retry is set.</returns>
    public static bool TryOpen(Dictionary<string, object> data, string answers, TaxProviderRequest request, DateTime nowUtc)
    {
        if (!IsCurrent(data, answers, nowUtc))
        {
            return false;
        }

        Write(data, request with { HasOrderChanged = TaxTransactionRetrySchedule.IsPending(data) });
        TaxTransactionRetrySchedule.SetNext(data, nowUtc + AnswerTime);
        return true;
    }

    /// <summary>
    /// Whether nothing was sent since <paramref name="answers"/> were read. If something was, a retry is set.
    /// </summary>
    public static bool IsCurrent(Dictionary<string, object> data, string answers, DateTime nowUtc)
    {
        if (TryLeaveToOpenRequest(data, nowUtc))
        {
            return false;
        }

        if (GetAnswers(data) == answers)
        {
            return true;
        }

        TaxTransactionRetrySchedule.SetNext(data, nowUtc + AnswerTime);
        return false;
    }

    /// <summary>
    /// Makes whoever waits for the answer to the open request look at the order again. Does nothing without such a request.
    /// </summary>
    public static bool TryLeaveToOpenRequest(Dictionary<string, object> data, DateTime nowUtc)
    {
        if (GetOpenRequest(data) is not { } open)
        {
            return false;
        }

        Write(data, open with { HasOrderChanged = true });
        if (!TaxTransactionRetrySchedule.IsPending(data))
        {
            // Merchello had stopped trying
            TaxTransactionRetrySchedule.SetNext(data, nowUtc);
        }

        return true;
    }

    /// <summary>
    /// Part of a refund failed and got a record of its own, while the return for the whole refund has no answer.
    /// </summary>
    public static void AddFailedPart(Dictionary<string, object> data, string returnKey, string failedPartKey)
    {
        if (GetOpenRequest(data) is { } open && open.ReturnKey == returnKey)
        {
            Write(data, open with { FailedPartKeys = [.. open.FailedPartKeys, failedPartKey] });
        }
    }

    /// <summary>
    /// Removes a request that was answered.
    /// </summary>
    /// <param name="closed">
    /// The request as it was stored, with what was added to it while it was open. The retry stays set when the order changed.
    /// </param>
    /// <returns>False when the request is not open any more: another server has had the answer.</returns>
    public static bool TryClose(Dictionary<string, object> data, Guid requestId, [NotNullWhen(true)] out TaxProviderRequest? closed)
    {
        closed = GetOpenRequest(data);
        if (closed?.Id != requestId)
        {
            closed = null;
            return false;
        }

        data.Remove(TaxLifecycleExtendedDataKeys.OpenRequest);
        if (closed.HasOrderChanged)
        {
            // The attempts were for this request
            data.Remove(TaxLifecycleExtendedDataKeys.RetryAttempts);
        }
        else
        {
            TaxTransactionRetrySchedule.Clear(data);
        }

        return true;
    }

    private static void Write(Dictionary<string, object> data, TaxProviderRequest request) =>
        data[TaxLifecycleExtendedDataKeys.OpenRequest] = JsonSerializer.Serialize(request);

    private static string? GetText(IReadOnlyDictionary<string, object>? data, string key) =>
        data != null && data.TryGetValue(key, out var raw) ? raw.UnwrapJsonElement()?.ToString() : null;
}
