using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Reviews.Providers.BuiltIn;

/// <summary>
/// Built-in REVIEWS.io review provider (cached REST API reads + post-purchase invitation dispatch).
/// </summary>
public class ReviewsIoReviewProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<ReviewsIoReviewProvider> logger) : ReviewProviderBase
{
    public const string HttpClientName = "MerchelloReviewsIo";

    public override ReviewProviderMetadata Metadata => new()
    {
        Alias = Constants.ReviewProviders.Aliases.ReviewsIo,
        DisplayName = "REVIEWS.io",
        Icon = "icon-rate",
        Description = "Connect your REVIEWS.io account to display cached product & merchant reviews and automatically queue verified post-purchase review invitations.",
        SupportsNativeReviews = false,
        SupportsProductReviews = true,
        SupportsStoreReviews = true,
        SupportsInvitations = true,
        SupportsPhotoUploads = false,
        SetupInstructions = "Enter your REVIEWS.io Store ID and API Key from REVIEWS.io Dashboard → Integrations → API. Select your account region (UK or US)."
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ProviderConfigurationField> fields =
        [
            new ProviderConfigurationField
            {
                Key = "storeId",
                Label = "Store ID",
                Description = "Your REVIEWS.io store identifier (slug or numeric store ID).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "my-store-uk"
            },
            new ProviderConfigurationField
            {
                Key = "apiKey",
                Label = "API Key",
                Description = "Your private REVIEWS.io API key (stored encrypted).",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "region",
                Label = "Region",
                Description = "REVIEWS.io API region endpoint.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "uk",
                Options =
                [
                    new SelectOption { Value = "uk", Label = "UK / EU (api.reviews.co.uk)" },
                    new SelectOption { Value = "us", Label = "US / Global (api.reviews.io)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = "cacheTtlMinutes",
                Label = "Cache TTL (minutes)",
                Description = "How long to cache fetched reviews before refreshing from REVIEWS.io.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "30"
            },
            new ProviderConfigurationField
            {
                Key = "enableInvitations",
                Label = "Send Invitations to REVIEWS.io",
                Description = "Automatically push order review invitations to REVIEWS.io.",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "true"
            }
        ];

        return ValueTask.FromResult(fields);
    }

    public override async Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        string? productSku,
        string? productSlug,
        CancellationToken cancellationToken = default)
    {
        var storeId = GetConfigValue("storeId");
        var lookupKey = !string.IsNullOrWhiteSpace(productSku) ? productSku : productSlug;
        if (string.IsNullOrWhiteSpace(storeId) || string.IsNullOrWhiteSpace(lookupKey))
        {
            return EmptySummary(productRootId);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"{GetBaseUrl()}/product/review?store={Uri.EscapeDataString(storeId)}&sku={Uri.EscapeDataString(lookupKey)}&per_page=1";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return EmptySummary(productRootId);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var summary = EmptySummary(productRootId);
            if (root.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
            {
                summary.AverageRating = TryReadDouble(stats, "average");
                summary.TotalReviews = TryReadInt(stats, "count");
            }
            else if (root.TryGetProperty("reviews", out var reviewsObj) && reviewsObj.ValueKind == JsonValueKind.Object)
            {
                summary.TotalReviews = TryReadInt(reviewsObj, "total");
            }

            if (root.TryGetProperty("rating_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
            {
                for (var star = 1; star <= 5; star++)
                {
                    summary.RatingCounts[star] = TryReadInt(breakdown, star.ToString());
                }
            }

            return summary;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "REVIEWS.io product summary lookup failed for {ProductRootId}.", productRootId);
            return EmptySummary(productRootId);
        }
    }

    public override async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default)
    {
        var storeId = GetConfigValue("storeId");
        var lookupKey = !string.IsNullOrWhiteSpace(query.ProductSku) ? query.ProductSku : query.ProductSlug;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50);

        if (string.IsNullOrWhiteSpace(storeId) || string.IsNullOrWhiteSpace(lookupKey))
        {
            return new ProductReviewPageDto([], 0, page, pageSize);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"{GetBaseUrl()}/product/review?store={Uri.EscapeDataString(storeId)}&sku={Uri.EscapeDataString(lookupKey)}&page={page}&per_page={pageSize}";
            if (query.Rating is >= 1 and <= 5)
            {
                url += $"&min_rating={query.Rating.Value}&max_rating={query.Rating.Value}";
            }

            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProductReviewPageDto([], 0, page, pageSize);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var total = 0;
            List<ProductReviewDto> items = [];

            if (root.TryGetProperty("reviews", out var reviewsObj) && reviewsObj.ValueKind == JsonValueKind.Object)
            {
                total = TryReadInt(reviewsObj, "total");
                if (reviewsObj.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in dataArr.EnumerateArray())
                    {
                        items.Add(MapReviewElement(el, query.ProductRootId));
                    }
                }
            }

            if (query.VerifiedOnly)
            {
                items = items.Where(x => x.IsVerifiedBuyer).ToList();
            }

            if (query.WithPhotosOnly)
            {
                items = items.Where(x => x.Photos.Count > 0).ToList();
            }

            return new ProductReviewPageDto(items, total > 0 ? total : items.Count, page, pageSize);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "REVIEWS.io product reviews fetch failed for {ProductRootId}.", query.ProductRootId);
            return new ProductReviewPageDto([], 0, page, pageSize);
        }
    }

    public override async Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default)
    {
        var storeId = GetConfigValue("storeId");
        if (string.IsNullOrWhiteSpace(storeId))
        {
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var take = Math.Clamp(count, 1, 24);
            var url = $"{GetBaseUrl()}/merchant/reviews?store={Uri.EscapeDataString(storeId)}&per_page={take}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var result = new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
            if (root.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
            {
                result.AverageRating = TryReadDouble(stats, "average_rating");
                if (result.AverageRating <= 0)
                {
                    result.AverageRating = TryReadDouble(stats, "average");
                }

                result.TotalReviews = TryReadInt(stats, "total_reviews");
                if (result.TotalReviews <= 0)
                {
                    result.TotalReviews = TryReadInt(stats, "count");
                }
            }

            if (root.TryGetProperty("reviews", out var reviewsArr) && reviewsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in reviewsArr.EnumerateArray())
                {
                    var rating = Math.Clamp(TryReadInt(el, "rating", 5), 1, 5);
                    if (rating < minRating)
                    {
                        continue;
                    }

                    result.Reviews.Add(new StoreReviewCarouselItemDto
                    {
                        Id = Guid.NewGuid(),
                        AuthorName = ReadReviewerName(el),
                        Rating = rating,
                        Title = TryReadString(el, "title"),
                        Body = TryReadString(el, "comments") ?? TryReadString(el, "review") ?? string.Empty,
                        IsVerifiedBuyer = true,
                        DateReviewedUtc = TryReadDateUtc(el, "date_created")
                    });
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "REVIEWS.io merchant reviews fetch failed.");
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }
    }

    public override async Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!GetConfigBool("enableInvitations", true))
        {
            return ReviewInvitationDispatchResult.Ok("invitations-disabled");
        }

        var storeId = GetConfigValue("storeId");
        var apiKey = GetConfigValue("apiKey");
        if (string.IsNullOrWhiteSpace(storeId) || string.IsNullOrWhiteSpace(apiKey))
        {
            return ReviewInvitationDispatchResult.Failed("REVIEWS.io Store ID and API Key are required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/invitation");
            message.Headers.TryAddWithoutValidation("store", storeId.Trim());
            message.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

            var payload = new
            {
                name = request.Invitation.CustomerName,
                email = request.Invitation.CustomerEmail,
                order_id = string.IsNullOrWhiteSpace(request.InvoiceNumber)
                    ? request.Invitation.InvoiceId.ToString("N")
                    : request.InvoiceNumber,
                products = request.Items.Select(item => new
                {
                    sku = item.Sku ?? item.ProductRootId.ToString("N"),
                    name = item.ProductName,
                    pageUrl = item.ProductUrl,
                    imageUrl = item.ImageUrl
                }).ToList()
            };

            message.Content = JsonContent.Create(payload);
            using var response = await client.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                return ReviewInvitationDispatchResult.Failed($"REVIEWS.io returned {(int)response.StatusCode}: {Truncate(body, 250)}");
            }

            return ReviewInvitationDispatchResult.Ok(request.InvoiceNumber);
        }
        catch (Exception ex)
        {
            return ReviewInvitationDispatchResult.Failed(ex.Message);
        }
    }

    public override async Task<ReviewProviderValidationResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        var storeId = GetConfigValue("storeId");
        var apiKey = GetConfigValue("apiKey");

        if (string.IsNullOrWhiteSpace(storeId))
        {
            return ReviewProviderValidationResult.Invalid("REVIEWS.io Store ID is required.");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return ReviewProviderValidationResult.Invalid("REVIEWS.io API Key is required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(
                HttpMethod.Get,
                $"{GetBaseUrl()}/merchant/reviews?store={Uri.EscapeDataString(storeId.Trim())}&per_page=1");
            message.Headers.TryAddWithoutValidation("store", storeId.Trim());
            message.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

            using var response = await client.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ReviewProviderValidationResult.Invalid($"REVIEWS.io API responded with HTTP {(int)response.StatusCode}.");
            }

            return ReviewProviderValidationResult.Valid(new Dictionary<string, string>
            {
                ["storeId"] = storeId.Trim(),
                ["region"] = GetConfigValue("region") ?? "uk"
            });
        }
        catch (Exception ex)
        {
            return ReviewProviderValidationResult.Invalid($"Connection error: {ex.Message}");
        }
    }

    private static string? TryNormalizeSafePhotoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith('/'))
        {
            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/\\", StringComparison.Ordinal) ||
                trimmed.Contains('\\'))
            {
                return null;
            }

            foreach (var ch in trimmed)
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    return null;
                }
            }

            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.AbsoluteUri;
        }

        return null;
    }

    private string GetBaseUrl()
    {
        var region = GetConfigValue("region")?.Trim().ToLowerInvariant();
        return region == "us" ? "https://api.reviews.io" : "https://api.reviews.co.uk";
    }

    private ReviewSummaryDto EmptySummary(Guid productRootId) =>
        new()
        {
            ProductRootId = productRootId,
            ProviderAlias = Metadata.Alias,
            AllowsSubmissions = false,
            AllowsPhotoUploads = false
        };

    private ProductReviewDto MapReviewElement(JsonElement el, Guid productRootId)
    {
        List<ReviewPhotoDto> photos = [];
        if (el.TryGetProperty("images", out var imagesArr) && imagesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var img in imagesArr.EnumerateArray())
            {
                var url = img.ValueKind == JsonValueKind.String
                    ? img.GetString()
                    : TryReadString(img, "image") ?? TryReadString(img, "url");
                var safeUrl = TryNormalizeSafePhotoUrl(url);
                if (safeUrl != null)
                {
                    photos.Add(new ReviewPhotoDto { Id = Guid.NewGuid().ToString("N"), Url = safeUrl });
                }
            }
        }

        string? reply = null;
        if (el.TryGetProperty("replies", out var repliesArr) && repliesArr.ValueKind == JsonValueKind.Array)
        {
            var firstReply = repliesArr.EnumerateArray().FirstOrDefault();
            if (firstReply.ValueKind == JsonValueKind.Object)
            {
                reply = TryReadString(firstReply, "comments") ?? TryReadString(firstReply, "reply");
            }
        }

        return new ProductReviewDto
        {
            Id = Guid.NewGuid(),
            ProductRootId = productRootId,
            AuthorName = ReadReviewerName(el),
            Rating = Math.Clamp(TryReadInt(el, "rating", 5), 1, 5),
            Title = TryReadString(el, "title"),
            Body = TryReadString(el, "review") ?? TryReadString(el, "comments") ?? string.Empty,
            IsVerifiedBuyer = true,
            MerchantReply = reply,
            Photos = photos,
            SourceProvider = Metadata.Alias,
            DateReviewedUtc = TryReadDateUtc(el, "date_created")
        };
    }

    private static string ReadReviewerName(JsonElement el)
    {
        if (el.TryGetProperty("reviewer", out var reviewer) && reviewer.ValueKind == JsonValueKind.Object)
        {
            var first = TryReadString(reviewer, "first_name") ?? string.Empty;
            var last = TryReadString(reviewer, "last_name") ?? string.Empty;
            var combined = $"{first} {last}".Trim();
            if (!string.IsNullOrWhiteSpace(combined))
            {
                return combined;
            }
        }

        return TryReadString(el, "author") ?? "Verified Customer";
    }

    private static string? TryReadString(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }

        return null;
    }

    private static int TryReadInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v))
        {
            return fallback;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
        {
            return i;
        }

        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static double TryReadDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
        {
            return 0d;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d))
        {
            return Math.Round(d, 2);
        }

        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Round(parsed, 2);
        }

        return 0d;
    }

    private static DateTime TryReadDateUtc(JsonElement el, string prop)
    {
        var str = TryReadString(el, prop);
        if (!string.IsNullOrWhiteSpace(str) &&
            DateTime.TryParse(str, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return dt;
        }

        return DateTime.UtcNow;
    }

    private static string Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Length <= max ? value : value[..max];
}
