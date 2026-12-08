using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Contributes detailed gift card transaction ledger entries to GDPR Art. 15/20 DSAR exports
/// without exposing raw redemption codes or PIN hashes.
/// </summary>
public class GiftCardDsarExportContributor(IGiftCardService giftCardService) : IDsarExportContributor
{
    public string SectionKey => "giftCardTransactions";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        var cards = await giftCardService.GetGiftCardsForCustomerAsync(customerId, customerEmail, ct);
        if (cards.Count == 0)
        {
            return null;
        }

        var results = new List<object>(cards.Count);
        foreach (var card in cards)
        {
            var transactions = await giftCardService.GetTransactionsAsync(card.Id, ct);
            results.Add(new
            {
                giftCardId = card.Id,
                maskedCode = giftCardService.MaskCode(card.Code),
                currencyCode = card.CurrencyCode,
                status = card.Status.ToString(),
                currentBalance = card.CurrentBalance,
                transactions = transactions.Select(t => new
                {
                    id = t.Id,
                    type = t.TransactionType.ToString(),
                    amount = t.Amount,
                    balanceAfter = t.BalanceAfter,
                    invoiceId = t.InvoiceId,
                    description = t.Description,
                    dateCreated = t.DateCreated
                }).ToList()
            });
        }

        return results;
    }
}
