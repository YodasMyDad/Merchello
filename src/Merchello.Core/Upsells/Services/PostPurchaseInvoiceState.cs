using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Post-purchase state kept in <see cref="Invoice.ExtendedData"/>: the status to return each held order to, and any
/// charge that has not settled. Being listed here does not give the window the hold: <see cref="OrderHoldState"/>
/// decides who owns it.
/// </summary>
internal static class PostPurchaseInvoiceState
{
    public const string HeldOrdersKey = "PostPurchaseOriginalOrderStatus";
    public const string EligibleKey = "PostPurchaseEligible";
    public const string PendingChargeKey = "PostPurchasePendingCharge";
    public const string NeedsReviewKey = "PostPurchaseNeedsReview";
    public const string EarlyFailuresKey = "PostPurchaseEarlyChargeFailures";

    private const int MaxEarlyFailures = 5;

    /// <summary>
    /// Orders held by the post-purchase window, with the status each one had before.
    /// </summary>
    public static Dictionary<Guid, OrderStatus> ReadHeldOrders(Dictionary<string, object> extendedData) =>
        ReadJson<Dictionary<Guid, OrderStatus>>(extendedData, HeldOrdersKey) ?? [];

    public static void WriteHeldOrders(Dictionary<string, object> extendedData, Dictionary<Guid, OrderStatus> heldOrders)
    {
        if (heldOrders.Count == 0)
        {
            extendedData.Remove(HeldOrdersKey);
            return;
        }

        extendedData[HeldOrdersKey] = JsonSerializer.Serialize(heldOrders);
    }

    /// <summary>
    /// Whether money was taken for an offer although the item is not on the order.
    /// </summary>
    public static bool NeedsReview(Dictionary<string, object> extendedData) =>
        extendedData.TryGetValue(NeedsReviewKey, out var flag) &&
        flag != null &&
        Convert.ToBoolean(flag.UnwrapJsonElement(), CultureInfo.InvariantCulture);

    public static PostPurchasePendingCharge? ReadPendingCharge(Dictionary<string, object> extendedData) =>
        ReadJson<PostPurchasePendingCharge>(extendedData, PendingChargeKey);

    public static void WritePendingCharge(Dictionary<string, object> extendedData, PostPurchasePendingCharge charge) =>
        extendedData[PendingChargeKey] = JsonSerializer.Serialize(charge);

    /// <summary>
    /// Remembers a failed payment that matches no saved charge. The gateway can report the failure before the charge
    /// result has been saved, and it reports it only once.
    /// </summary>
    public static void AddEarlyFailure(Dictionary<string, object> extendedData, PostPurchaseChargeFailure failure)
    {
        var failures = ReadEarlyFailures(extendedData);
        failures.Add(failure);
        extendedData[EarlyFailuresKey] = JsonSerializer.Serialize(failures.TakeLast(MaxEarlyFailures));
    }

    public static List<PostPurchaseChargeFailure> ReadEarlyFailures(Dictionary<string, object> extendedData) =>
        ReadJson<List<PostPurchaseChargeFailure>>(extendedData, EarlyFailuresKey) ?? [];

    /// <summary>
    /// Whether the gateway already reported that this charge failed, before its result was saved.
    /// </summary>
    public static bool HasEarlyFailure(Dictionary<string, object> extendedData, PostPurchasePendingCharge charge) =>
        ReadEarlyFailures(extendedData).Any(failure => IsForCharge(failure, charge));

    /// <summary>
    /// Whether a failure was reported while this charge was running that may, or may not, be about it.
    /// </summary>
    public static bool HasUnclearEarlyFailure(Dictionary<string, object> extendedData, PostPurchasePendingCharge charge) =>
        ReadEarlyFailures(extendedData).Any(failure =>
            failure.ReceivedUtc >= charge.StartedUtc && IsSameProvider(failure, charge) && !IsForCharge(failure, charge));

    /// <summary>
    /// Whether a reported failure is certainly about this charge. Only the transaction ID can tell: an earlier declined
    /// offer has the same provider and can have the same amount. Dropping the wrong charge would let the shopper pay twice.
    /// </summary>
    public static bool IsForCharge(PostPurchaseChargeFailure failure, PostPurchasePendingCharge charge) =>
        IsSameProvider(failure, charge) &&
        !string.IsNullOrWhiteSpace(charge.TransactionId) &&
        string.Equals(failure.TransactionId, charge.TransactionId, StringComparison.Ordinal);

    public static bool IsSameProvider(PostPurchaseChargeFailure failure, PostPurchasePendingCharge charge) =>
        string.Equals(failure.ProviderAlias, charge.ProviderAlias, StringComparison.OrdinalIgnoreCase);

    private static T? ReadJson<T>(Dictionary<string, object> extendedData, string key)
        where T : class
    {
        if (!extendedData.TryGetValue(key, out var value) ||
            value?.UnwrapJsonElement()?.ToString() is not { } json ||
            string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
