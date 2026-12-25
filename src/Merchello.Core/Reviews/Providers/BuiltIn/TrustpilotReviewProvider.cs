using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Reviews.Providers.BuiltIn;

/// <summary>
/// Built-in Trustpilot review provider supporting both Business API (OAuth 2.0 + product/service reviews)
/// and zero-cost Automatic Feedback Service (AFS) email BCC + structured JSON-LD snippet.
/// </summary>
public class TrustpilotReviewProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<TrustpilotReviewProvider> logger) : ReviewProviderBase
{
    public const string HttpClientName = "MerchelloTrustpilot";

    public override ReviewProviderMetadata Metadata => new()
    {
        Alias = Constants.ReviewProviders.Aliases.Trustpilot,
        DisplayName = "Trustpilot",
        Icon = "icon-rate",
        Description = "Display cached Trustpilot product & service reviews and send verified invitations via Trustpilot's Business API or zero-cost Automatic Feedback Service (AFS).",
        SupportsNativeReviews = false,
        SupportsProductReviews = true,
        SupportsStoreReviews = true,
        SupportsInvitations = true,
        SupportsPhotoUploads = false,
        SetupInstructions = "Configure your Trustpilot Business Unit ID and API Key. Use 'AFS (Email BCC)' mode for free/standard Trustpilot plans, or add your API Secret and choose 'Business API' / 'Both' for direct OAuth 2.0 invitation dispatch."
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ProviderConfigurationField> fields =
        [
            new ProviderConfigurationField
            {
                Key = "businessUnitId",
                Label = "Business Unit ID",
                Description = "Your Trustpilot Business Unit ID.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = "apiKey",
                Label = "API Key",
                Description = "Trustpilot API Key (stored encrypted).",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "apiSecret",
                Label = "API Secret",
                Description = "Trustpilot API Secret for OAuth 2.0 invitations (stored encrypted; optional in AFS-only mode).",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = false,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "afsEmail",
                Label = "AFS Invitation Email",
                Description = "Your unique Trustpilot AFS email address (e.g., yourstore.com+xxxx@invite.trustpilot.com).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "store@invitations.trustpilot.com"
            },
            new ProviderConfigurationField
            {
                Key = "invitationMode",
                Label = "Invitation Mode",
                Description = "Choose how invitations are sent to Trustpilot.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "Afs",
                Options =
                [
                    new SelectOption { Value = "Afs", Label = "AFS (Email BCC + JSON-LD)" },
                    new SelectOption { Value = "Api", Label = "Business API (OAuth 2.0)" },
                    new SelectOption { Value = "Both", Label = "Both (API + AFS)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = "templateId",
                Label = "Invitation Template ID",
                Description = "Optional Trustpilot invitation email template ID (API mode).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false
            },
            new ProviderConfigurationField
            {
                Key = "locale",
                Label = "Locale",
                Description = "Invitation locale (e.g. en-US, en-GB).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "en-US"
            },
            new ProviderConfigurationField
            {
                Key = "cacheTtlMinutes",
                Label = "Cache TTL (minutes)",
                Description = "How long to cache fetched Trustpilot reviews.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "30"
            }
        ];

        return ValueTask.FromResult(fields);
    }

    public override string? GetAfsBccAddress()
    {
        var mode = GetConfigValue("invitationMode") ?? "Afs";
        if (!mode.Equals("Afs", StringComparison.OrdinalIgnoreCase) &&
            !mode.Equals("Both", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var email = GetConfigValue("afsEmail")?.Trim();
        return string.IsNullOrWhiteSpace(email) ? null : email;
    }

    public override string? BuildAfsEmailSnippet(
        string referenceId,
        string recipientName,
        string recipientEmail,
        IReadOnlyList<ReviewInvitationProductItem> items)
    {
        if (string.IsNullOrWhiteSpace(GetAfsBccAddress()))
        {
            return null;
        }

        var payload = new
        {
            recipientName,
            recipientEmail,
            referenceId,
            products = items.Select(item => new
            {
                productUrl = item.ProductUrl ?? string.Empty,
                imageUrl = item.ImageUrl ?? string.Empty,
                name = item.ProductName,
                sku = item.Sku ?? item.ProductRootId.ToString("N")
            }).ToList()
        };

        var json = JsonSerializer.Serialize(payload).Replace("</", "<\\/", StringComparison.Ordinal);
        return $"<script type=\"application/json+trustpilot\">{json}</script>";
    }

    public override async Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        string? productSku,
        string? productSlug,
        CancellationToken cancellationToken = default)
    {
        var businessUnitId = GetConfigValue("businessUnitId");
        var apiKey = GetConfigValue("apiKey");
        var sku = !string.IsNullOrWhiteSpace(productSku) ? productSku : productSlug;

        if (string.IsNullOrWhiteSpace(businessUnitId) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(sku))
        {
            return EmptySummary(productRootId);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.trustpilot.com/v1/product-reviews/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}?apikey={Uri.EscapeDataString(apiKey.Trim())}&sku={Uri.EscapeDataString(sku.Trim())}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return EmptySummary(productRootId);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var summary = EmptySummary(productRootId);
            summary.TotalReviews = TryReadInt(root, "numberOfReviews");
            if (root.TryGetProperty("starsAverage", out var avg) && avg.ValueKind == JsonValueKind.Number)
            {
                summary.AverageRating = Math.Round(avg.GetDouble(), 2);
            }

            if (root.TryGetProperty("numberOfReviewsByStars", out var dist) && dist.ValueKind == JsonValueKind.Object)
            {
                summary.RatingCounts[1] = TryReadInt(dist, "oneStar");
                summary.RatingCounts[2] = TryReadInt(dist, "twoStars");
                summary.RatingCounts[3] = TryReadInt(dist, "threeStars");
                summary.RatingCounts[4] = TryReadInt(dist, "fourStars");
                summary.RatingCounts[5] = TryReadInt(dist, "fiveStars");
            }

            return summary;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Trustpilot product summary fetch failed for {ProductRootId}.", productRootId);
            return EmptySummary(productRootId);
        }
    }

    public override async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default)
    {
        var businessUnitId = GetConfigValue("businessUnitId");
        var apiKey = GetConfigValue("apiKey");
        var sku = !string.IsNullOrWhiteSpace(query.ProductSku) ? query.ProductSku : query.ProductSlug;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50);

        if (string.IsNullOrWhiteSpace(businessUnitId) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(sku))
        {
            return new ProductReviewPageDto([], 0, page, pageSize);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.trustpilot.com/v1/product-reviews/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}/reviews?apikey={Uri.EscapeDataString(apiKey.Trim())}&sku={Uri.EscapeDataString(sku.Trim())}&page={page}&perPage={pageSize}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProductReviewPageDto([], 0, page, pageSize);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            List<ProductReviewDto> items = [];
            if (root.TryGetProperty("productReviews", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var rating = Math.Clamp(TryReadInt(el, "stars", 5), 1, 5);
                    if (query.Rating.HasValue && rating != query.Rating.Value)
                    {
                        continue;
                    }

                    var authorName = "Trustpilot Reviewer";
                    if (el.TryGetProperty("consumer", out var consumer) && consumer.ValueKind == JsonValueKind.Object)
                    {
                        authorName = TryReadString(consumer, "displayName") ?? authorName;
                    }

                    items.Add(new ProductReviewDto
                    {
                        Id = Guid.NewGuid(),
                        ProductRootId = query.ProductRootId,
                        AuthorName = authorName,
                        Rating = rating,
                        Body = TryReadString(el, "content") ?? string.Empty,
                        IsVerifiedBuyer = true,
                        SourceProvider = Metadata.Alias,
                        DateReviewedUtc = TryReadDateUtc(el, "createdAt")
                    });
                }
            }

            var total = TryReadInt(root, "total", items.Count);
            return new ProductReviewPageDto(items, total, page, pageSize);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Trustpilot product reviews fetch failed for {ProductRootId}.", query.ProductRootId);
            return new ProductReviewPageDto([], 0, page, pageSize);
        }
    }

    public override async Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default)
    {
        var businessUnitId = GetConfigValue("businessUnitId");
        var apiKey = GetConfigValue("apiKey");
        if (string.IsNullOrWhiteSpace(businessUnitId) || string.IsNullOrWhiteSpace(apiKey))
        {
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var take = Math.Clamp(count, 1, 24);
            var result = new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };

            var buUrl = $"https://api.trustpilot.com/v1/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}?apikey={Uri.EscapeDataString(apiKey.Trim())}";
            using (var buResp = await client.GetAsync(buUrl, cancellationToken))
            {
                if (buResp.IsSuccessStatusCode)
                {
                    await using var s = await buResp.Content.ReadAsStreamAsync(cancellationToken);
                    using var buDoc = await JsonDocument.ParseAsync(s, cancellationToken: cancellationToken);
                    if (buDoc.RootElement.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Object)
                    {
                        result.AverageRating = TryReadDouble(score, "stars");
                    }

                    if (buDoc.RootElement.TryGetProperty("numberOfReviews", out var nr) && nr.ValueKind == JsonValueKind.Object)
                    {
                        result.TotalReviews = TryReadInt(nr, "total");
                    }
                }
            }

            var starsParam = string.Join(",", Enumerable.Range(Math.Clamp(minRating, 1, 5), 6 - Math.Clamp(minRating, 1, 5)));
            var revUrl = $"https://api.trustpilot.com/v1/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}/reviews?apikey={Uri.EscapeDataString(apiKey.Trim())}&perPage={take}&stars={Uri.EscapeDataString(starsParam)}";
            using var revResp = await client.GetAsync(revUrl, cancellationToken);
            if (revResp.IsSuccessStatusCode)
            {
                await using var s = await revResp.Content.ReadAsStreamAsync(cancellationToken);
                using var revDoc = await JsonDocument.ParseAsync(s, cancellationToken: cancellationToken);
                if (revDoc.RootElement.TryGetProperty("reviews", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var authorName = "Trustpilot Reviewer";
                        if (el.TryGetProperty("consumer", out var consumer) && consumer.ValueKind == JsonValueKind.Object)
                        {
                            authorName = TryReadString(consumer, "displayName") ?? authorName;
                        }

                        result.Reviews.Add(new StoreReviewCarouselItemDto
                        {
                            Id = Guid.NewGuid(),
                            AuthorName = authorName,
                            Rating = Math.Clamp(TryReadInt(el, "stars", 5), 1, 5),
                            Title = TryReadString(el, "title"),
                            Body = TryReadString(el, "text") ?? string.Empty,
                            IsVerifiedBuyer = true,
                            DateReviewedUtc = TryReadDateUtc(el, "createdAt")
                        });
                    }
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Trustpilot store reviews fetch failed.");
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }
    }

    public override async Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        var mode = GetConfigValue("invitationMode") ?? "Afs";
        if (mode.Equals("Afs", StringComparison.OrdinalIgnoreCase))
        {
            var afs = GetAfsBccAddress();
            if (string.IsNullOrWhiteSpace(afs))
            {
                return ReviewInvitationDispatchResult.Failed("Trustpilot AFS email is not configured.");
            }

            return ReviewInvitationDispatchResult.Ok($"afs:{afs}");
        }

        var businessUnitId = GetConfigValue("businessUnitId");
        var apiKey = GetConfigValue("apiKey");
        var apiSecret = GetConfigValue("apiSecret");
        if (string.IsNullOrWhiteSpace(businessUnitId) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
        {
            return ReviewInvitationDispatchResult.Failed("Trustpilot Business Unit ID, API Key, and API Secret are required for API invitations.");
        }

        try
        {
            var accessToken = await AcquireOAuthTokenAsync(apiKey.Trim(), apiSecret.Trim(), cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return ReviewInvitationDispatchResult.Failed("Failed to acquire Trustpilot OAuth 2.0 access token.");
            }

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var msg = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://invitations-api.trustpilot.com/v1/private/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}/email-invitations");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var payload = new
            {
                consumerName = request.Invitation.CustomerName,
                consumerEmail = request.Invitation.CustomerEmail,
                referenceNumber = string.IsNullOrWhiteSpace(request.InvoiceNumber)
                    ? request.Invitation.InvoiceId.ToString("N")
                    : request.InvoiceNumber,
                locale = GetConfigValue("locale") ?? "en-US",
                templateId = GetConfigValue("templateId"),
                products = request.Items.Select(item => new
                {
                    productUrl = item.ProductUrl ?? request.StoreWebsiteUrl ?? string.Empty,
                    imageUrl = item.ImageUrl ?? string.Empty,
                    name = item.ProductName,
                    sku = item.Sku ?? item.ProductRootId.ToString("N")
                }).ToList()
            };

            msg.Content = JsonContent.Create(payload);
            using var response = await client.SendAsync(msg, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync(cancellationToken);
                return ReviewInvitationDispatchResult.Failed($"Trustpilot invitation API returned {(int)response.StatusCode}: {Truncate(err, 250)}");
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
        var businessUnitId = GetConfigValue("businessUnitId");
        var apiKey = GetConfigValue("apiKey");
        if (string.IsNullOrWhiteSpace(businessUnitId) || string.IsNullOrWhiteSpace(apiKey))
        {
            return ReviewProviderValidationResult.Invalid("Trustpilot Business Unit ID and API Key are required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.trustpilot.com/v1/business-units/{Uri.EscapeDataString(businessUnitId.Trim())}?apikey={Uri.EscapeDataString(apiKey.Trim())}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ReviewProviderValidationResult.Invalid($"Trustpilot API responded with HTTP {(int)response.StatusCode}.");
            }

            return ReviewProviderValidationResult.Valid(new Dictionary<string, string>
            {
                ["businessUnitId"] = businessUnitId.Trim(),
                ["invitationMode"] = GetConfigValue("invitationMode") ?? "Afs"
            });
        }
        catch (Exception ex)
        {
            return ReviewProviderValidationResult.Invalid($"Connection error: {ex.Message}");
        }
    }

    private async Task<string?> AcquireOAuthTokenAsync(string apiKey, string apiSecret, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.trustpilot.com/v1/oauth/oauth-business-users-for-applications/accesstoken");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        req.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("grant_type", "client_credentials")]);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return TryReadString(doc.RootElement, "access_token");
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

    private static int TryReadInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v))
        {
            return fallback;
        }

        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;
    }

    private static double TryReadDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
        {
            return 0d;
        }

        return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? Math.Round(d, 2) : 0d;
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
