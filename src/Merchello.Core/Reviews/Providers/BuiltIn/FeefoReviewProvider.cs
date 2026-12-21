using System.Globalization;
using System.Text.Json;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Reviews.Providers.BuiltIn;

/// <summary>
/// Built-in Feefo review provider (v20 REST API summary/reviews reads + entersaleremotely invitation dispatch).
/// </summary>
public class FeefoReviewProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<FeefoReviewProvider> logger) : ReviewProviderBase
{
    public const string HttpClientName = "MerchelloFeefo";

    public override ReviewProviderMetadata Metadata => new()
    {
        Alias = Constants.ReviewProviders.Aliases.Feefo,
        DisplayName = "Feefo",
        Icon = "icon-rate",
        Description = "Display verified Feefo product & service reviews using Feefo API v20 and push multi-line orders to Feefo via entersaleremotely.",
        SupportsNativeReviews = false,
        SupportsProductReviews = true,
        SupportsStoreReviews = true,
        SupportsInvitations = true,
        SupportsPhotoUploads = false,
        SetupInstructions = "Enter your Feefo Merchant Identifier from the Feefo Hub (Settings → Business Details). Add your API Key if required by your Feefo plan for entersaleremotely."
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ProviderConfigurationField> fields =
        [
            new ProviderConfigurationField
            {
                Key = "merchantIdentifier",
                Label = "Merchant Identifier",
                Description = "Your Feefo Merchant Identifier.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "example-retail-merchant"
            },
            new ProviderConfigurationField
            {
                Key = "apiKey",
                Label = "API Key",
                Description = "Optional Feefo API Key for entersaleremotely (stored encrypted).",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = false,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "feedbackDelayDays",
                Label = "Feedback Delay (days)",
                Description = "Days after order date to schedule Feefo feedback invitations.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "7"
            },
            new ProviderConfigurationField
            {
                Key = "salesTags",
                Label = "Sales Tags",
                Description = "Optional comma-separated Feefo tags (e.g. channel=web,region=uk).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "channel=web"
            },
            new ProviderConfigurationField
            {
                Key = "cacheTtlMinutes",
                Label = "Cache TTL (minutes)",
                Description = "How long to cache fetched Feefo reviews.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "30"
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
        var merchantId = GetConfigValue("merchantIdentifier");
        var sku = !string.IsNullOrWhiteSpace(productSku) ? productSku : productSlug;
        if (string.IsNullOrWhiteSpace(merchantId) || string.IsNullOrWhiteSpace(sku))
        {
            return EmptySummary(productRootId);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.feefo.com/api/20/reviews/summary/product?merchant_identifier={Uri.EscapeDataString(merchantId.Trim())}&product_sku={Uri.EscapeDataString(sku.Trim())}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return EmptySummary(productRootId);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var summary = EmptySummary(productRootId);
            if (root.TryGetProperty("rating", out var ratingObj) && ratingObj.ValueKind == JsonValueKind.Object)
            {
                summary.AverageRating = TryReadDouble(ratingObj, "rating");
                if (ratingObj.TryGetProperty("product", out var prodRating) && prodRating.ValueKind == JsonValueKind.Object)
                {
                    summary.RatingCounts[1] = TryReadInt(prodRating, "one_star");
                    summary.RatingCounts[2] = TryReadInt(prodRating, "two_star");
                    summary.RatingCounts[3] = TryReadInt(prodRating, "three_star");
                    summary.RatingCounts[4] = TryReadInt(prodRating, "four_star");
                    summary.RatingCounts[5] = TryReadInt(prodRating, "five_star");
                }
            }

            if (root.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                summary.TotalReviews = TryReadInt(meta, "count");
            }

            if (summary.TotalReviews == 0 &&
                root.TryGetProperty("rating", out var rObj) &&
                rObj.ValueKind == JsonValueKind.Object &&
                rObj.TryGetProperty("product", out var pObj) &&
                pObj.ValueKind == JsonValueKind.Object)
            {
                summary.TotalReviews = TryReadInt(pObj, "count");
            }

            if (summary.TotalReviews == 0)
            {
                summary.TotalReviews = summary.RatingCounts.Values.Sum();
            }

            return summary;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feefo product summary lookup failed for {ProductRootId}.", productRootId);
            return EmptySummary(productRootId);
        }
    }

    public override async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default)
    {
        var merchantId = GetConfigValue("merchantIdentifier");
        var sku = !string.IsNullOrWhiteSpace(query.ProductSku) ? query.ProductSku : query.ProductSlug;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50);

        if (string.IsNullOrWhiteSpace(merchantId) || string.IsNullOrWhiteSpace(sku))
        {
            return new ProductReviewPageDto([], 0, page, pageSize);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.feefo.com/api/20/reviews/product?merchant_identifier={Uri.EscapeDataString(merchantId.Trim())}&product_sku={Uri.EscapeDataString(sku.Trim())}&page={page}&page_size={pageSize}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProductReviewPageDto([], 0, page, pageSize);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var total = 0;
            if (root.TryGetProperty("summary", out var summaryEl) &&
                summaryEl.TryGetProperty("meta", out var metaEl))
            {
                total = TryReadInt(metaEl, "count");
            }

            List<ProductReviewDto> items = [];
            if (root.TryGetProperty("reviews", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var author = "Verified Customer";
                    if (el.TryGetProperty("customer", out var cust) && cust.ValueKind == JsonValueKind.Object)
                    {
                        author = TryReadString(cust, "display_name") ?? author;
                    }

                    if (el.TryGetProperty("products", out var prods) && prods.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var prod in prods.EnumerateArray())
                        {
                            var rating = 5;
                            if (prod.TryGetProperty("rating", out var rEl) && rEl.ValueKind == JsonValueKind.Object)
                            {
                                rating = Math.Clamp(TryReadInt(rEl, "rating", 5), 1, 5);
                            }

                            if (query.Rating.HasValue && rating != query.Rating.Value)
                            {
                                continue;
                            }

                            items.Add(new ProductReviewDto
                            {
                                Id = Guid.NewGuid(),
                                ProductRootId = query.ProductRootId,
                                AuthorName = author,
                                Rating = rating,
                                Body = TryReadString(prod, "review") ?? string.Empty,
                                IsVerifiedBuyer = true,
                                SourceProvider = Metadata.Alias,
                                DateReviewedUtc = TryReadDateUtc(prod, "created_at")
                            });
                        }
                    }
                }
            }

            return new ProductReviewPageDto(items, total > 0 ? total : items.Count, page, pageSize);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feefo product reviews fetch failed for {ProductRootId}.", query.ProductRootId);
            return new ProductReviewPageDto([], 0, page, pageSize);
        }
    }

    public override async Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default)
    {
        var merchantId = GetConfigValue("merchantIdentifier");
        if (string.IsNullOrWhiteSpace(merchantId))
        {
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var take = Math.Clamp(count, 1, 24);
            var result = new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };

            var summaryUrl = $"https://api.feefo.com/api/20/reviews/summary/all?merchant_identifier={Uri.EscapeDataString(merchantId.Trim())}";
            using (var sumResp = await client.GetAsync(summaryUrl, cancellationToken))
            {
                if (sumResp.IsSuccessStatusCode)
                {
                    await using var s = await sumResp.Content.ReadAsStreamAsync(cancellationToken);
                    using var doc = await JsonDocument.ParseAsync(s, cancellationToken: cancellationToken);
                    if (doc.RootElement.TryGetProperty("rating", out var rObj))
                    {
                        result.AverageRating = TryReadDouble(rObj, "rating");
                    }

                    if (doc.RootElement.TryGetProperty("meta", out var mObj))
                    {
                        result.TotalReviews = TryReadInt(mObj, "count");
                    }
                }
            }

            var revUrl = $"https://api.feefo.com/api/20/reviews/all?merchant_identifier={Uri.EscapeDataString(merchantId.Trim())}&page_size={take}";
            using var revResp = await client.GetAsync(revUrl, cancellationToken);
            if (revResp.IsSuccessStatusCode)
            {
                await using var s = await revResp.Content.ReadAsStreamAsync(cancellationToken);
                using var doc = await JsonDocument.ParseAsync(s, cancellationToken: cancellationToken);
                if (doc.RootElement.TryGetProperty("reviews", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var author = "Verified Customer";
                        if (el.TryGetProperty("customer", out var cust) && cust.ValueKind == JsonValueKind.Object)
                        {
                            author = TryReadString(cust, "display_name") ?? author;
                        }

                        var rating = 5;
                        var body = string.Empty;
                        var createdAt = DateTime.UtcNow;
                        if (el.TryGetProperty("service", out var svc) && svc.ValueKind == JsonValueKind.Object)
                        {
                            if (svc.TryGetProperty("rating", out var sr))
                            {
                                rating = Math.Clamp(TryReadInt(sr, "rating", 5), 1, 5);
                            }

                            body = TryReadString(svc, "review") ?? string.Empty;
                            createdAt = TryReadDateUtc(svc, "created_at");
                        }

                        if (rating < minRating || string.IsNullOrWhiteSpace(body))
                        {
                            continue;
                        }

                        result.Reviews.Add(new StoreReviewCarouselItemDto
                        {
                            Id = Guid.NewGuid(),
                            AuthorName = author,
                            Rating = rating,
                            Body = body,
                            IsVerifiedBuyer = true,
                            DateReviewedUtc = createdAt
                        });
                    }
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feefo store reviews fetch failed.");
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }
    }

    public override async Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        var merchantId = GetConfigValue("merchantIdentifier");
        if (string.IsNullOrWhiteSpace(merchantId))
        {
            return ReviewInvitationDispatchResult.Failed("Feefo Merchant Identifier is required.");
        }

        var apiKey = GetConfigValue("apiKey");
        var delayDays = Math.Clamp(GetConfigInt("feedbackDelayDays", request.FeedbackDelayDays > 0 ? request.FeedbackDelayDays : 7), 0, 90);
        var orderDate = request.OrderDateUtc == default ? DateTime.UtcNow : request.OrderDateUtc;
        var feedbackDate = orderDate.AddDays(delayDays);
        var tags = GetConfigValue("salesTags");
        var orderRef = string.IsNullOrWhiteSpace(request.InvoiceNumber)
            ? request.Invitation.InvoiceId.ToString("N")
            : request.InvoiceNumber;

        var itemsToSend = request.Items.Count > 0
            ? request.Items
            : [new ReviewInvitationProductItem { ProductRootId = Guid.Empty, ProductName = request.StoreName, Sku = "ORDER" }];

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);

            foreach (var item in itemsToSend)
            {
                List<KeyValuePair<string, string>> formFields =
                [
                    new("merchantidentifier", merchantId.Trim()),
                    new("name", request.Invitation.CustomerName),
                    new("email", request.Invitation.CustomerEmail),
                    new("orderref", orderRef),
                    new("description", item.ProductName),
                    new("productsearchcode", item.Sku ?? item.ProductRootId.ToString("N")),
                    new("date", orderDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    new("feedbackdate", feedbackDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                ];

                if (request.Invitation.CustomerId.HasValue)
                {
                    formFields.Add(new("customerref", request.Invitation.CustomerId.Value.ToString("N")));
                }

                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    formFields.Add(new("apikey", apiKey.Trim()));
                }

                if (!string.IsNullOrWhiteSpace(tags))
                {
                    formFields.Add(new("tags", tags.Trim()));
                }

                using var response = await client.PostAsync(
                    "https://api.feefo.com/api/20/entersaleremotely",
                    new FormUrlEncodedContent(formFields),
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    return ReviewInvitationDispatchResult.Failed($"Feefo entersaleremotely returned {(int)response.StatusCode}: {Truncate(body, 250)}");
                }
            }

            return ReviewInvitationDispatchResult.Ok(orderRef);
        }
        catch (Exception ex)
        {
            return ReviewInvitationDispatchResult.Failed(ex.Message);
        }
    }

    public override async Task<ReviewProviderValidationResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        var merchantId = GetConfigValue("merchantIdentifier");
        if (string.IsNullOrWhiteSpace(merchantId))
        {
            return ReviewProviderValidationResult.Invalid("Feefo Merchant Identifier is required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.feefo.com/api/20/reviews/summary/all?merchant_identifier={Uri.EscapeDataString(merchantId.Trim())}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ReviewProviderValidationResult.Invalid($"Feefo API responded with HTTP {(int)response.StatusCode}.");
            }

            return ReviewProviderValidationResult.Valid(new Dictionary<string, string>
            {
                ["merchantIdentifier"] = merchantId.Trim()
            });
        }
        catch (Exception ex)
        {
            return ReviewProviderValidationResult.Invalid($"Connection error: {ex.Message}");
        }
    }

    private ReviewSummaryDto EmptySummary(Guid productRootId) =>
        new()
        {
            ProductRootId = productRootId,
            ProviderAlias = Metadata.Alias,
            AllowsSubmissions = false,
            AllowsPhotoUploads = false
        };

    private static string? TryReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int TryReadInt(JsonElement el, string prop, int fallback = 0) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;

    private static double TryReadDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? Math.Round(d, 2) : 0d;

    private static DateTime TryReadDateUtc(JsonElement el, string prop)
    {
        var str = TryReadString(el, prop);
        if (!string.IsNullOrWhiteSpace(str) &&
            DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return dt;
        }

        return DateTime.UtcNow;
    }

    private static string Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Length <= max ? value : value[..max];
}
