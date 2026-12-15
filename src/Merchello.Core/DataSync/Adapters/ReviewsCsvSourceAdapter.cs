using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Adapters;

/// <summary>
/// Auto-detecting CSV adapter for Judge.me (2026 17-column &amp; legacy schemas), REVIEWS.io, Feefo, Trustpilot,
/// Yotpo, and Merchello Reviews CSV exports. Explicitly leaves <c>ip_address</c> unmapped so raw IP PII is never persisted.
/// </summary>
public class ReviewsCsvSourceAdapter : IImportSourceAdapter
{
    public const string AdapterAlias = "reviews-csv";

    private static readonly HashSet<string> IgnoredPiiHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ip_address",
        "ipaddress",
        "ip",
        "reviewer_ip",
        "client_ip"
    };

    private static readonly Dictionary<string, string> HeaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Product identifiers
        ["product_handle"] = "ProductHandle",
        ["product handle"] = "ProductHandle",
        ["handle"] = "ProductHandle",
        ["product_slug"] = "ProductHandle",
        ["slug"] = "ProductHandle",
        ["sku"] = "ProductSku",
        ["product_sku"] = "ProductSku",
        ["product sku"] = "ProductSku",
        ["variant_sku"] = "ProductSku",
        ["productsearchcode"] = "ProductSku",
        ["product_id"] = "ExternalProductId",
        ["product id"] = "ExternalProductId",
        ["external_product_id"] = "ExternalProductId",

        // Rating & content
        ["rating"] = "Rating",
        ["stars"] = "Rating",
        ["score"] = "Rating",
        ["review_score"] = "Rating",
        ["title"] = "Title",
        ["review_title"] = "Title",
        ["summary"] = "Title",
        ["headline"] = "Title",
        ["body"] = "Body",
        ["review"] = "Body",
        ["review_content"] = "Body",
        ["comments"] = "Body",
        ["content"] = "Body",
        ["text"] = "Body",

        // Author
        ["reviewer_name"] = "AuthorName",
        ["reviewer name"] = "AuthorName",
        ["author"] = "AuthorName",
        ["author_name"] = "AuthorName",
        ["author name"] = "AuthorName",
        ["display_name"] = "AuthorName",
        ["customer_name"] = "AuthorName",
        ["name"] = "AuthorName",
        ["reviewer_email"] = "AuthorEmail",
        ["reviewer email"] = "AuthorEmail",
        ["author_email"] = "AuthorEmail",
        ["author email"] = "AuthorEmail",
        ["email"] = "AuthorEmail",
        ["location"] = "ReviewerLocation",
        ["reviewer_location"] = "ReviewerLocation",
        ["country"] = "ReviewerLocation",
        ["variant"] = "VariantSummary",
        ["variant_summary"] = "VariantSummary",
        ["product_variant"] = "VariantSummary",

        // Timestamps & status / moderation
        ["review_date"] = "DateReviewedUtc",
        ["review date"] = "DateReviewedUtc",
        ["date_reviewed"] = "DateReviewedUtc",
        ["date_created"] = "DateReviewedUtc",
        ["created_at"] = "DateReviewedUtc",
        ["created at"] = "DateReviewedUtc",
        ["date"] = "DateReviewedUtc",
        ["source"] = "Source",
        ["source_provider"] = "Source",
        ["curated"] = "Curated",
        ["status"] = "Status",
        ["state"] = "Status",
        ["verified"] = "IsVerifiedBuyer",
        ["verified_buyer"] = "IsVerifiedBuyer",
        ["is_verified_buyer"] = "IsVerifiedBuyer",
        ["is verified buyer"] = "IsVerifiedBuyer",

        // Merchant reply
        ["reply"] = "MerchantReply",
        ["merchant_reply"] = "MerchantReply",
        ["merchant reply"] = "MerchantReply",
        ["reply_content"] = "MerchantReply",
        ["response"] = "MerchantReply",
        ["reply_date"] = "MerchantReplyDateUtc",
        ["reply date"] = "MerchantReplyDateUtc",
        ["merchant_reply_date"] = "MerchantReplyDateUtc",
        ["replied_at"] = "MerchantReplyDateUtc",

        // Photos & deduplication key
        ["picture_urls"] = "PictureUrls",
        ["picture urls"] = "PictureUrls",
        ["photo_urls"] = "PictureUrls",
        ["photos"] = "PictureUrls",
        ["images"] = "PictureUrls",
        ["image_urls"] = "PictureUrls",
        ["metaobject_handle"] = "ExternalReviewId",
        ["external_review_id"] = "ExternalReviewId",
        ["review_id"] = "ExternalReviewId",
        ["id"] = "ExternalReviewId"
    };

    public string Alias => AdapterAlias;

    public string DisplayName => "Reviews CSV (Judge.me / REVIEWS.io / Feefo / Trustpilot)";

    public string Description => "Auto-detects Judge.me (including 2026 17-column schema), REVIEWS.io, Feefo, Trustpilot, Yotpo, and Merchello Reviews CSV exports.";

    public IReadOnlyList<DataSyncEntityType> SupportedEntities => [DataSyncEntityType.Reviews];

    public bool SupportsApiPull => false;

    public bool SupportsExport => true;

    public bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        detectedEntityType = null;
        confidence = 0;

        if (headers.Count == 0)
        {
            return false;
        }

        var set = headers
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Judge.me 2026 / legacy schema
        var hasRating = set.Contains("rating") || set.Contains("stars") || set.Contains("score");
        var hasBody = set.Contains("body") || set.Contains("review") || set.Contains("comments") || set.Contains("review_content");

        if (hasRating && hasBody &&
            (set.Contains("product_handle") || set.Contains("curated") || set.Contains("picture_urls") ||
             set.Contains("metaobject_handle") || set.Contains("reviewer_name") || set.Contains("reviewer_email")))
        {
            detectedEntityType = DataSyncEntityType.Reviews;
            confidence = 0.99;
            return true;
        }

        // REVIEWS.io CSV
        if (hasRating && (set.Contains("sku") || set.Contains("product_sku")) &&
            (set.Contains("review") || set.Contains("comments")) &&
            (set.Contains("author") || set.Contains("date_created") || set.Contains("email")))
        {
            detectedEntityType = DataSyncEntityType.Reviews;
            confidence = 0.97;
            return true;
        }

        // Feefo / Trustpilot / Yotpo / Merchello Reviews CSV
        if (hasRating && hasBody &&
            (set.Contains("product_sku") || set.Contains("productsearchcode") || set.Contains("merchant_reply") ||
             set.Contains("reply") || set.Contains("review_date") || set.Contains("verified_buyer") ||
             set.Contains("is_verified_buyer") || set.Contains("author") || set.Contains("author_name")))
        {
            detectedEntityType = DataSyncEntityType.Reviews;
            confidence = 0.95;
            return true;
        }

        return false;
    }

    public List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        List<DataSyncColumnMappingDto> mappings = new(headers.Count);
        HashSet<string> usedTargets = new(StringComparer.OrdinalIgnoreCase);

        foreach (var header in headers)
        {
            var trimmed = header.Trim();
            string? target = null;
            string confidence = "unmapped";

            if (!IgnoredPiiHeaders.Contains(trimmed) &&
                HeaderMap.TryGetValue(trimmed, out var candidate) &&
                usedTargets.Add(candidate))
            {
                target = candidate;
                confidence = "exact";
            }

            List<string> samples = [];
            foreach (var row in sampleRows)
            {
                if (samples.Count >= 3)
                {
                    break;
                }

                if (row.Values.TryGetValue(header, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    var s = val.Trim();
                    samples.Add(s.Length > 80 ? s[..80] + "…" : s);
                }
            }

            mappings.Add(new DataSyncColumnMappingDto
            {
                SourceHeader = header,
                TargetField = target,
                Confidence = confidence,
                SampleValues = samples
            });
        }

        return mappings;
    }

    public Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<DataSyncTableDocument?>(null);
}
