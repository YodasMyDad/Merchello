using Merchello.Core.Accounting.Models;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Gift cards of one invoice line that are paid for and not issued yet.
/// </summary>
/// <param name="Line">The invoice line.</param>
/// <param name="Slots">One free <c>IssuanceIndex</c> for each card to issue.</param>
internal sealed record PurchasedGiftCard(LineItem Line, IReadOnlyList<int> Slots);
