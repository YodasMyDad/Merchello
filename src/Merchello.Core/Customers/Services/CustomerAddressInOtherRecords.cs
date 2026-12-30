using Merchello.Core.Data;
using Merchello.Core.Reviews.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Takes the address of a customer who is erased or deleted, and the name next to it, out of records that belong to another
/// customer, for example the recipient of a gift card. The records stay with their owner. The caller saves.
/// </summary>
internal static class CustomerAddressInOtherRecords
{
    /// <param name="db">The database.</param>
    /// <param name="customerId">The customer who is erased or deleted.</param>
    /// <param name="ownEmails">Their own addresses, in lower case.</param>
    /// <param name="replacementEmail">Stands in where a record needs an address.</param>
    /// <param name="nowUtc">The time of the change.</param>
    /// <param name="ct">A token to cancel the change.</param>
    public static async Task RemoveAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<string> ownEmails,
        string replacementEmail,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (ownEmails.Count == 0)
        {
            return;
        }

        bool IsOwn(string? email) => !string.IsNullOrWhiteSpace(email) && ownEmails.Contains(email.Trim().ToLowerInvariant());

        foreach (var checkout in (await db.AbandonedCheckouts
                     .Where(a => a.CustomerId != null && a.CustomerId != customerId && a.Email != null && ownEmails.Contains(a.Email.ToLower()))
                     .ToListAsync(ct)).Where(a => IsOwn(a.Email)))
        {
            checkout.Email = null; // The name is the one of the shopper, who is the other customer
            checkout.ExtendedData = CustomerPrivacyService.ScrubPiiExtendedData(checkout.ExtendedData, ownEmails, string.Empty);
        }

        foreach (var card in (await db.GiftCards
                     .Where(g => g.IssuedToCustomerId != null && g.IssuedToCustomerId != customerId && g.RecipientEmail != null && ownEmails.Contains(g.RecipientEmail.ToLower()))
                     .ToListAsync(ct)).Where(g => IsOwn(g.RecipientEmail)))
        {
            card.RecipientEmail = null;
            card.RecipientName = null;
            card.DateUpdated = nowUtc;
        }

        foreach (var draft in await db.DraftOrders
                     .Where(d => d.CustomerId != null && d.CustomerId != customerId &&
                                 ((d.CustomerEmail != null && ownEmails.Contains(d.CustomerEmail.ToLower())) ||
                                  (d.BillingAddress.Email != null && ownEmails.Contains(d.BillingAddress.Email.ToLower())) ||
                                  (d.ShippingAddress.Email != null && ownEmails.Contains(d.ShippingAddress.Email.ToLower()))))
                     .ToListAsync(ct))
        {
            // The name and street next to the address are this customer's too
            foreach (var address in new[] { draft.BillingAddress, draft.ShippingAddress }.Where(a => IsOwn(a.Email)))
            {
                CustomerPrivacyService.ScrubOwnedAddressInPlace(address, emailReplacement: null);
                draft.DateUpdated = nowUtc;
            }

            if (IsOwn(draft.CustomerEmail))
            {
                draft.CustomerEmail = null;
                draft.DateUpdated = nowUtc;
            }
        }

        foreach (var review in (await db.ProductReviews
                     .Where(r => r.CustomerId != null && r.CustomerId != customerId && r.AuthorEmail != null && ownEmails.Contains(r.AuthorEmail.ToLower()))
                     .ToListAsync(ct)).Where(r => IsOwn(r.AuthorEmail)))
        {
            review.AuthorEmail = null;
            review.AuthorName = "Anonymous";
            review.DateUpdatedUtc = nowUtc;
        }

        foreach (var invitation in (await db.ReviewInvitations
                     .Where(i => i.CustomerId != null && i.CustomerId != customerId && ownEmails.Contains(i.CustomerEmail.ToLower()))
                     .ToListAsync(ct)).Where(i => IsOwn(i.CustomerEmail)))
        {
            invitation.CustomerEmail = replacementEmail;
            invitation.CustomerName = "Anonymous";
            if (invitation.Status is ReviewInvitationStatus.Scheduled)
            {
                invitation.Status = ReviewInvitationStatus.Cancelled;
            }
        }

        // Without the address there is nobody to write to
        db.BackInStockSubscriptions.RemoveRange((await db.BackInStockSubscriptions
            .Where(b => b.CustomerId != null && b.CustomerId != customerId && ownEmails.Contains(b.NormalizedEmail))
            .ToListAsync(ct)).Where(b => IsOwn(b.NormalizedEmail)));
    }
}
