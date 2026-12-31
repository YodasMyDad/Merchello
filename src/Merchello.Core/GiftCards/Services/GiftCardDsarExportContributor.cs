using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Contributes detailed gift card transaction ledger entries across ALL stores to GDPR Art. 15/20 DSAR exports
/// without exposing raw redemption codes, PIN hashes, or third-party recipient PII.
/// </summary>
public class GiftCardDsarExportContributor(
    IGiftCardService giftCardService,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IDsarExportContributor
{
    public string SectionKey => "giftCardTransactions";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        var normalizedEmail = (customerEmail ?? string.Empty).Trim().ToLowerInvariant();
        List<GiftCard> cards;

        if (efCoreScopeProvider != null)
        {
            // Query across all stores (bypassing active store filter) so DSAR export is legally complete.
            using var scope = efCoreScopeProvider.CreateScope();
            cards = await scope.ExecuteWithContextAsync(async db =>
                await db.GiftCards
                    .AsNoTracking()
                    .Include(gc => gc.Transactions)
                    .AsSplitQuery()
                    .Where(gc =>
                        gc.PurchasedByCustomerId == customerId ||
                        gc.IssuedToCustomerId == customerId ||
                        (gc.IssuedToCustomerId == null &&
                         !string.IsNullOrEmpty(normalizedEmail) &&
                         gc.RecipientEmail != null &&
                         gc.RecipientEmail.ToLower() == normalizedEmail))
                    .OrderByDescending(gc => gc.DateCreated)
                    .ToListAsync(ct));
            scope.Complete();

            // SQL Server compares text by its collation, where straße is strasse. That can be the address of somebody else.
            cards = cards
                .Where(gc => gc.PurchasedByCustomerId == customerId || gc.IssuedToCustomerId == customerId ||
                             string.Equals(gc.RecipientEmail?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            cards = await giftCardService.GetGiftCardsForCustomerAsync(customerId, customerEmail ?? string.Empty, ct);
        }

        if (cards.Count == 0)
        {
            return null;
        }

        var results = new List<object>(cards.Count);
        foreach (var card in cards)
        {
            var isRecipient = card.IssuedToCustomerId == customerId ||
                              (card.IssuedToCustomerId == null &&
                               !string.IsNullOrEmpty(normalizedEmail) &&
                               string.Equals(card.RecipientEmail?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase));
            var isPurchaser = card.PurchasedByCustomerId == customerId;
            var role = isPurchaser && isRecipient ? "PurchaserAndRecipient" : isRecipient ? "Recipient" : "Purchaser";

            var transactions = efCoreScopeProvider != null
                ? (card.Transactions ?? []).OrderByDescending(t => t.DateCreated).ToList()
                : await giftCardService.GetTransactionsAsync(card.Id, ct);

            results.Add(new
            {
                giftCardId = card.Id,
                role,
                maskedCode = giftCardService.MaskCode(card.Code),
                currencyCode = card.CurrencyCode,
                status = card.Status.ToString(),
                currentBalance = card.CurrentBalance,
                recipientEmail = isRecipient ? card.RecipientEmail : null,
                recipientName = isRecipient ? card.RecipientName : null,
                transactions = transactions.Select(t => new
                {
                    id = t.Id,
                    type = t.TransactionType.ToString(),
                    amount = t.Amount,
                    balanceAfter = t.BalanceAfter,
                    invoiceId = t.InvoiceId,
                    description = isRecipient ? t.Description : null,
                    dateCreated = t.DateCreated
                }).ToList()
            });
        }

        return results;
    }
}
