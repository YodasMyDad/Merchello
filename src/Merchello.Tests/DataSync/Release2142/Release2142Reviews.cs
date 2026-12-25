using System.Globalization;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The review file of release 2.14.2.
/// </summary>
internal static class Release2142Reviews
{
    private static readonly string[] Headers =
    [
        "product_handle", "sku", "rating", "title", "body", "reviewer_name", "reviewer_email", "location", "variant_summary",
        "review_date", "status", "curated", "verified_buyer", "reply", "reply_date", "picture_urls", "external_review_id"
    ];

    public static async Task<string> ExportAsync(ServiceTestFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var reviews = await db.ProductReviews
            .AsNoTracking()
            .OrderBy(r => r.Id)
            .Select(r => new
            {
                Review = r,
                ProductHandle = r.ProductRoot != null ? r.ProductRoot.RootUrl : null,
                DefaultSku = r.ProductRoot != null ? r.ProductRoot.Products.OrderByDescending(p => p.Default).Select(p => p.Sku).FirstOrDefault() : null
            })
            .ToListAsync();
        var photos = fixture.GetService<IReviewPhotoService>();
        return Release2142Csv.Write(Headers, reviews.Select(r => Map(r.Review, r.ProductHandle, r.DefaultSku, photos)));
    }

    private static Dictionary<string, string?> Map(ProductReview r, string? productHandle, string? sku, IReviewPhotoService photos)
    {
        var photoUrls = photos.ParsePhotosJson(r.PhotosJson).Select(p => p.Url).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        return new Dictionary<string, string?>
        {
            ["product_handle"] = NormalizeHandle(productHandle),
            ["sku"] = sku,
            ["rating"] = r.Rating.ToString(CultureInfo.InvariantCulture),
            ["title"] = r.Title,
            ["body"] = r.Body,
            ["reviewer_name"] = r.AuthorName,
            ["reviewer_email"] = r.IsAnonymized ? null : r.AuthorEmail,
            ["location"] = r.ReviewerLocation,
            ["variant_summary"] = r.VariantSummary,
            ["review_date"] = Date(r.DateReviewedUtc),
            ["status"] = r.Status switch
            {
                ReviewStatus.Approved => "Published",
                ReviewStatus.Spam => "Spam",
                ReviewStatus.Rejected => "Hidden",
                _ => "Pending"
            },
            ["curated"] = r.Status == ReviewStatus.Spam ? "spam" : "ok",
            ["verified_buyer"] = r.IsVerifiedBuyer ? "true" : "false",
            ["reply"] = r.MerchantReply,
            ["reply_date"] = r.MerchantReplyDateUtc is { } replied ? Date(replied) : null,
            ["picture_urls"] = photoUrls.Count > 0 ? string.Join(", ", photoUrls) : null,
            ["external_review_id"] = r.ExternalReviewId ?? r.Id.ToString("N")
        };
    }

    private static string Date(DateTime date) => date.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static string NormalizeHandle(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim().Trim('/');
        if (trimmed.StartsWith("products/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["products/".Length..];
        }

        return trimmed.Trim('/').ToLowerInvariant();
    }
}
