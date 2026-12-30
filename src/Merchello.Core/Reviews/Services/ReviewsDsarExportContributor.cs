using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Services;

/// <summary>
/// Exports a customer's submitted product reviews (and merchant replies) into GDPR DSAR JSON packages.
/// </summary>
public class ReviewsDsarExportContributor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IDsarExportContributor
{
    public string SectionKey => "reviews";

    public async Task<object?> CollectAsync(
        Guid customerId,
        string customerEmail,
        CancellationToken ct = default)
    {
        var normalizedEmail = customerEmail?.Trim().ToLowerInvariant();

        using var scope = efCoreScopeProvider.CreateScope();
        var (reviews, invitations) = await scope.ExecuteWithContextAsync(async db =>
        {
            var customerInvoiceIds = await db.Invoices
                .AsNoTracking()
                .Where(i => i.CustomerId == customerId)
                .Select(i => i.Id)
                .ToListAsync(ct);

            var matchedReviews = await db.ProductReviews
                .AsNoTracking()
                .Where(r => !r.IsAnonymized &&
                            (r.CustomerId == customerId ||
                             (r.CustomerId == null && normalizedEmail != null && r.AuthorEmail != null && r.AuthorEmail.ToLower() == normalizedEmail) ||
                             (customerInvoiceIds.Count > 0 && r.InvoiceId.HasValue && customerInvoiceIds.Contains(r.InvoiceId.Value))))
                .OrderByDescending(r => r.DateReviewedUtc)
                .Select(r => new
                {
                    r.Id,
                    r.ProductRootId,
                    ProductName = r.ProductRoot != null ? r.ProductRoot.RootName : string.Empty,
                    r.AuthorName,
                    r.AuthorEmail,
                    r.ReviewerLocation,
                    r.VariantSummary,
                    r.Rating,
                    r.Title,
                    r.Body,
                    r.PhotosJson,
                    Status = r.Status.ToString(),
                    r.IsVerifiedBuyer,
                    r.MerchantReply,
                    r.MerchantReplyDateUtc,
                    r.DateReviewedUtc,
                    r.DateCreatedUtc
                })
                .ToListAsync(ct);

            var matchedInvitations = await db.ReviewInvitations
                .AsNoTracking()
                .Where(i => i.CustomerId == customerId ||
                            (i.CustomerId == null && normalizedEmail != null && i.CustomerEmail.ToLower() == normalizedEmail) ||
                            (customerInvoiceIds.Count > 0 && customerInvoiceIds.Contains(i.InvoiceId)))
                .OrderByDescending(i => i.DateCreatedUtc)
                .Select(i => new
                {
                    i.Id,
                    i.InvoiceId,
                    i.OrderId,
                    i.CustomerEmail,
                    i.CustomerName,
                    Status = i.Status.ToString(),
                    i.ScheduledForUtc,
                    i.SentAtUtc,
                    i.CompletedAtUtc,
                    i.ReminderSentAtUtc,
                    i.DateCreatedUtc
                })
                .ToListAsync(ct);

            return (matchedReviews, matchedInvitations);
        });
        scope.Complete();

        if (reviews.Count == 0 && invitations.Count == 0)
        {
            return null;
        }

        return new
        {
            Reviews = reviews,
            Invitations = invitations
        };
    }
}
