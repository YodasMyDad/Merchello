using Merchello.Core.GiftCards.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// The record on a suspended card of the disputes that suspended it. A suspended card without it was suspended by staff,
/// by a refund, or before this record existed, and no dispute may make it usable again.
/// </summary>
internal static class GiftCardDisputeSuspension
{
    /// <summary>
    /// Key in <see cref="GiftCard.ExtendedData"/>: the ids of the disputed payments, separated by commas.
    /// </summary>
    public const string Key = "SuspendedByDisputes";

    public static bool IsSuspendedByDispute(GiftCard card) =>
        card.Status == GiftCardStatus.Suspended && Read(card).Count > 0;

    public static List<Guid> Read(GiftCard card) =>
        card.ExtendedData.TryGetValue(Key, out var value) && value.UnwrapJsonElement() is string ids
            ? ids.Split(',').Select(id => Guid.TryParse(id, out var paymentId) ? paymentId : Guid.Empty).Where(id => id != Guid.Empty).ToList()
            : [];

    public static void Write(GiftCard card, IReadOnlyCollection<Guid> paymentIds)
    {
        if (paymentIds.Count == 0)
        {
            Clear(card);
            return;
        }

        card.ExtendedData[Key] = string.Join(',', paymentIds);
    }

    public static void Clear(GiftCard card) => card.ExtendedData.Remove(Key);
}
