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
        var reviews = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductReviews
                .AsNoTracking()
                .Where(r => !r.IsAnonymized &&
                            (r.CustomerId == customerId ||
                             (normalizedEmail != null && r.AuthorEmail != null && r.AuthorEmail.ToLower() == normalizedEmail)))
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
                    Status = r.Status.ToString(),
                    r.IsVerifiedBuyer,
                    r.MerchantReply,
                    r.MerchantReplyDateUtc,
                    r.DateReviewedUtc,
                    r.DateCreatedUtc
                })
                .ToListAsync(ct));
        scope.Complete();

        return reviews.Count == 0 ? null : reviews;
    }
}
