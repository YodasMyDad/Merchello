using Merchello.Core.GiftCards.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// The record on a card of the refunds and lost disputes that staff were asked about, and then of the ones they knew when
/// they activated or issued the card. The same refunds do not take the card back again. Another one can, also when it has
/// the amount of a refund that failed.
/// </summary>
internal static class GiftCardRefundDecision
{
    /// <summary>
    /// Key in <see cref="GiftCard.ExtendedData"/>: the ids of the refunds and chargebacks, separated by commas.
    /// </summary>
    public const string Key = "DecidedRefunds";

    public static bool Covers(GiftCard card, IEnumerable<Guid> refundIds) =>
        card.ExtendedData.TryGetValue(Key, out var value) &&
        value.UnwrapJsonElement() is string ids &&
        !refundIds.Except(ids.Split(',').Select(id => Guid.TryParse(id, out var refundId) ? refundId : Guid.Empty)).Any();

    /// <summary>
    /// Whether staff were asked about this card, or decided about it.
    /// </summary>
    public static bool Exists(GiftCard card) => card.ExtendedData.ContainsKey(Key);

    public static void Write(IDictionary<string, object> extendedData, IReadOnlyCollection<Guid> refundIds)
    {
        if (refundIds.Count == 0)
        {
            extendedData.Remove(Key);
            return;
        }

        extendedData[Key] = string.Join(',', refundIds);
    }
}
