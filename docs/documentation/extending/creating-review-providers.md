---
title: Creating Custom Review Providers
description: Build a custom Merchello product and store review provider extending ReviewProviderBase (IReviewProvider), handle cached reads, invitations, AFS snippets, and multi-store credential isolation.
---

# Creating Custom Review Providers

Merchello's review subsystem uses a pluggable provider architecture discovered via [Extension Manager](extension-manager.md). Only one review provider is active per store at a time (`IReviewProviderManager` under **Merchello → Configuration → Providers → Reviews**), automatically falling back to the built-in native provider if no external provider is activated.

## Built-In Review Providers (4)

<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-reviews/edit/reviews</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice Review Providers Management](../assets/screenshots/backoffice-providers-reviews.png)

  <figcaption><strong>Providers &rarr; Reviews</strong> — Activate, configure encrypted credentials, and test connection for built-in or custom <code>IReviewProvider</code> implementations.</figcaption>
</figure>

Before writing a custom provider, check the four built-in providers shipped in `Merchello.Core`:

| Alias | Class | Description |
| --- | --- | --- |
| `merchello` | [`MerchelloReviewsProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/MerchelloReviewsProvider.cs) | Default native SQLite / SQL Server reviews with verified buyer badges, photo uploads, merchant replies, moderation, and post-purchase email invitations |
| `trustpilot` | [`TrustpilotReviewProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/TrustpilotReviewProvider.cs) | Trustpilot Business API (OAuth 2.0 product/service reviews + invitations) and zero-cost Automatic Feedback Service (AFS) email BCC + JSON-LD snippet |
| `reviews-io` | [`ReviewsIoReviewProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/ReviewsIoReviewProvider.cs) | REVIEWS.io UK/EU (`api.reviews.co.uk`) and US/Global (`api.reviews.io`) cached product/merchant reviews and invitation dispatch |
| `feefo` | [`FeefoReviewProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/FeefoReviewProvider.cs) | Feefo API v20 product/service summaries, paginated reviews, and multi-line order invitation dispatch via `entersaleremotely` |

Build a custom provider to integrate platforms such as **Yotpo**, **Judge.me**, **Okendo**, **Bazaarvoice**, or a proprietary enterprise review service.

## `ReviewProviderBase` & `IReviewProvider` Contract

Extend [`ReviewProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/ReviewProviderBase.cs) (`Merchello.Core.Reviews.Providers`), which implements [`IReviewProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/Interfaces/IReviewProvider.cs) (`Merchello.Core.Reviews.Providers.Interfaces`) with safe defaults and configuration helpers.

| Member | Required | Purpose |
| --- | --- | --- |
| `ReviewProviderMetadata Metadata` | Yes | `Alias` (immutable), `DisplayName`, `Icon`, `IconSvg`, `Description`, `SupportsNativeReviews`, `SupportsProductReviews`, `SupportsStoreReviews`, `SupportsInvitations`, `SupportsPhotoUploads`, `SetupInstructions` |
| `ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(ct)` | Optional | Declares Backoffice settings fields (`IsSensitive = true` fields are encrypted at rest via `IProviderSettingsProtector`) |
| `ValueTask ConfigureAsync(ReviewProviderConfiguration? configuration, ct)` | Optional | Stores the decrypted `ReviewProviderConfiguration` in `Configuration` (stored in a `volatile` field on `ReviewProviderBase`) |
| `Task<ReviewSummaryDto> GetProductSummaryAsync(productRootId, productSku, productSlug, ct)` | Yes | Returns aggregate star rating, total count, rating breakdown histogram (`1..5`), and submission/photo capabilities |
| `Task<ProductReviewPageDto> GetProductReviewsAsync(StorefrontReviewQueryParameters query, ct)` | Yes | Returns paginated storefront-safe `ProductReviewDto` records honoring `Page`, `PageSize`, `Rating`, `VerifiedOnly`, `WithPhotosOnly`, and `SortBy` |
| `Task<StoreReviewCarouselDto> GetStoreReviewsAsync(int count, int minRating, ct)` | Yes | Returns overall store rating summary and featured `StoreReviewCarouselItemDto` cards |
| `Task<ReviewInvitationDispatchResult> SendInvitationAsync(ReviewInvitationDispatchRequest request, ct)` | Optional | Dispatches a post-purchase review invitation (default returns `.Failed(...)`). A failed dispatch is tried again later; return `.Failed("...") with { ShouldRetry = false }` when another attempt cannot help |
| `Task<ReviewProviderValidationResult> TestConnectionAsync(ct)` | Optional | Validates credentials and API connectivity for the Backoffice **Test** button (default returns `.Valid()`) |
| `string? GetAfsBccAddress()` | Optional | Optional BCC email address for email-based Automatic Feedback Service (AFS) triggers on transactional emails |
| `string? BuildAfsEmailSnippet(referenceId, recipientName, recipientEmail, items)` | Optional | Optional structured JSON-LD / `<script>` payload embedded in transactional emails for AFS providers |

**Protected helpers on `ReviewProviderBase`:**

- `Configuration` — current `ReviewProviderConfiguration?`
- `GetConfigValue(string key)`, `GetConfigBool(string key, bool defaultValue = false)`, `GetConfigInt(string key, int defaultValue = 0)`
- `GetCacheTtl(int defaultMinutes = 30)` — reads `"cacheTtlMinutes"` and clamps between `1` and `1440` minutes (`TimeSpan`)

## Example: Custom Review Provider

Always obtain `HttpClient` per request via `IHttpClientFactory` using a hardened named client (configured with `SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) }`) rather than caching `HttpClient` in a field:

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Providers;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace MyStore.Reviews;

public sealed class AcmeReviewProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<AcmeReviewProvider> logger) : ReviewProviderBase
{
    public const string HttpClientName = "AcmeReviews";

    public override ReviewProviderMetadata Metadata => new()
    {
        Alias = "acme-reviews",
        DisplayName = "Acme Reviews",
        Icon = "icon-rate",
        Description = "Display verified Acme product & store reviews and send post-purchase review invitations.",
        SupportsNativeReviews = false,
        SupportsProductReviews = true,
        SupportsStoreReviews = true,
        SupportsInvitations = true,
        SupportsPhotoUploads = false,
        SetupInstructions = "Enter your Acme Reviews Store Key and API Token from the Acme dashboard."
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ProviderConfigurationField> fields =
        [
            new ProviderConfigurationField
            {
                Key = "storeKey",
                Label = "Store Key",
                Description = "Your Acme Reviews store identifier.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = "apiToken",
                Label = "API Token",
                Description = "Private Acme Reviews API token (stored encrypted).",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "cacheTtlMinutes",
                Label = "Cache TTL (minutes)",
                Description = "How long to cache fetched reviews before refreshing.",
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
        var storeKey = GetConfigValue("storeKey");
        var lookupKey = !string.IsNullOrWhiteSpace(productSku) ? productSku : productSlug;
        if (string.IsNullOrWhiteSpace(storeKey) || string.IsNullOrWhiteSpace(lookupKey))
        {
            return EmptySummary(productRootId);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.acme-reviews.example/v1/stores/{Uri.EscapeDataString(storeKey)}/products/{Uri.EscapeDataString(lookupKey)}/summary";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return EmptySummary(productRootId);
            }

            var data = await response.Content.ReadFromJsonAsync<AcmeSummaryResponse>(cancellationToken);
            if (data is null)
            {
                return EmptySummary(productRootId);
            }

            return new ReviewSummaryDto
            {
                ProductRootId = productRootId,
                AverageRating = Math.Round(data.AverageRating, 2),
                TotalReviews = data.TotalReviews,
                ProviderAlias = Metadata.Alias,
                AllowsSubmissions = false,
                AllowsPhotoUploads = false
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Acme product review summary lookup failed for {ProductRootId}.", productRootId);
            return EmptySummary(productRootId);
        }
    }

    public override async Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default)
    {
        var storeKey = GetConfigValue("storeKey");
        var lookupKey = !string.IsNullOrWhiteSpace(query.ProductSku) ? query.ProductSku : query.ProductSlug;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50);

        if (string.IsNullOrWhiteSpace(storeKey) || string.IsNullOrWhiteSpace(lookupKey))
        {
            return new ProductReviewPageDto([], 0, page, pageSize);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.acme-reviews.example/v1/stores/{Uri.EscapeDataString(storeKey)}/products/{Uri.EscapeDataString(lookupKey)}/reviews?page={page}&pageSize={pageSize}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProductReviewPageDto([], 0, page, pageSize);
            }

            var data = await response.Content.ReadFromJsonAsync<AcmeReviewsResponse>(cancellationToken);
            var items = (data?.Reviews ?? [])
                .Where(r => !query.Rating.HasValue || r.Rating == query.Rating.Value)
                .Select(r => new ProductReviewDto
                {
                    Id = Guid.NewGuid(),
                    ProductRootId = query.ProductRootId,
                    AuthorName = r.AuthorName,
                    Rating = Math.Clamp(r.Rating, 1, 5),
                    Title = r.Title,
                    Body = r.Body,
                    IsVerifiedBuyer = r.Verified,
                    SourceProvider = Metadata.Alias,
                    DateReviewedUtc = r.CreatedAtUtc
                })
                .ToList();

            return new ProductReviewPageDto(items, data?.Total ?? items.Count, page, pageSize);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Acme product reviews lookup failed for {ProductRootId}.", query.ProductRootId);
            return new ProductReviewPageDto([], 0, page, pageSize);
        }
    }

    public override async Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default)
    {
        var storeKey = GetConfigValue("storeKey");
        if (string.IsNullOrWhiteSpace(storeKey))
        {
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }

        try
        {
            var take = Math.Clamp(count, 1, 24);
            var client = httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://api.acme-reviews.example/v1/stores/{Uri.EscapeDataString(storeKey)}/reviews?limit={take}&minRating={Math.Clamp(minRating, 1, 5)}";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
            }

            var data = await response.Content.ReadFromJsonAsync<AcmeStoreReviewsResponse>(cancellationToken);
            return new StoreReviewCarouselDto
            {
                AverageRating = Math.Round(data?.AverageRating ?? 0d, 2),
                TotalReviews = data?.TotalReviews ?? 0,
                ProviderAlias = Metadata.Alias,
                Reviews = (data?.Reviews ?? []).Select(r => new StoreReviewCarouselItemDto
                {
                    Id = Guid.NewGuid(),
                    AuthorName = r.AuthorName,
                    Rating = Math.Clamp(r.Rating, 1, 5),
                    Title = r.Title,
                    Body = r.Body,
                    IsVerifiedBuyer = r.Verified,
                    DateReviewedUtc = r.CreatedAtUtc
                }).ToList()
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Acme store reviews lookup failed.");
            return new StoreReviewCarouselDto { ProviderAlias = Metadata.Alias };
        }
    }

    public override async Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        var storeKey = GetConfigValue("storeKey");
        var apiToken = GetConfigValue("apiToken");
        if (string.IsNullOrWhiteSpace(storeKey) || string.IsNullOrWhiteSpace(apiToken))
        {
            return ReviewInvitationDispatchResult.Failed("Acme Reviews Store Key and API Token are required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://api.acme-reviews.example/v1/stores/{Uri.EscapeDataString(storeKey)}/invitations");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());
            message.Content = JsonContent.Create(new
            {
                orderRef = string.IsNullOrWhiteSpace(request.InvoiceNumber)
                    ? request.Invitation.InvoiceId.ToString("N")
                    : request.InvoiceNumber,
                customerName = request.Invitation.CustomerName,
                customerEmail = request.Invitation.CustomerEmail,
                items = request.Items.Select(i => new
                {
                    sku = i.Sku ?? i.ProductRootId.ToString("N"),
                    name = i.ProductName,
                    url = i.ProductUrl
                })
            });

            using var response = await client.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ReviewInvitationDispatchResult.Failed($"Acme API returned HTTP {(int)response.StatusCode}.");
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
        var storeKey = GetConfigValue("storeKey");
        var apiToken = GetConfigValue("apiToken");
        if (string.IsNullOrWhiteSpace(storeKey) || string.IsNullOrWhiteSpace(apiToken))
        {
            return ReviewProviderValidationResult.Invalid("Store Key and API Token are required.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.acme-reviews.example/v1/stores/{Uri.EscapeDataString(storeKey)}/ping");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());

            using var response = await client.SendAsync(message, cancellationToken);
            return response.IsSuccessStatusCode
                ? ReviewProviderValidationResult.Valid(new Dictionary<string, string> { ["storeKey"] = storeKey })
                : ReviewProviderValidationResult.Invalid($"Acme API responded with HTTP {(int)response.StatusCode}.");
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

    private sealed record AcmeSummaryResponse(double AverageRating, int TotalReviews);
    private sealed record AcmeReviewItem(string AuthorName, int Rating, string? Title, string Body, bool Verified, DateTime CreatedAtUtc);
    private sealed record AcmeReviewsResponse(int Total, List<AcmeReviewItem> Reviews);
    private sealed record AcmeStoreReviewsResponse(double AverageRating, int TotalReviews, List<AcmeReviewItem> Reviews);
}
```

## Multi-Store Isolation, Discovery & Backoffice Setup

- **Multi-Store Credential Isolation:** [`ReviewProviderManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/ReviewProviderManager.cs) partitions its provider cache by `storeId` (`Guid.Empty` for Global Defaults) and calls `extensionManager.GetInstances<IReviewProvider>(predicate: null, useCaching: cacheKey == Guid.Empty, serviceProvider: ...)` so every Store Override receives an isolated provider instance (`useCaching: false`). Credentials never leak across stores, and saving settings invalidates `Constants.CacheTags.Reviews`.
- **Assembly Discovery:** Providers in your main web project are discovered automatically. If your provider lives in a class library or NuGet package, pass its assembly to `AddMerchello([typeof(AcmeReviewProvider).Assembly])` in `Program.cs`, or call `AssemblyManager.AddAssembly(typeof(AcmeReviewProvider).Assembly)` inside a companion `IComposer` (safe regardless of composer execution order).
- **Backoffice Configuration:**
  1. Navigate to **Merchello → Configuration → Providers → Reviews** (`/umbraco/section/merchello/workspace/merchello-provider-reviews/edit/reviews`).
  2. Click **Configure** on your provider, enter settings, and run **Test Connection** (`TestConnectionAsync`).
  3. Click **Activate** to make it the active review provider for the current store (or configure a Store Override in multi-store setups).
  4. Configure invitation timing, trigger (`OrderPaid`, `ShipmentCreated`, `OrderDelivered`), and moderation rules under **Merchello → Configuration → Store Settings → Returns & Reviews → Product Reviews**.

## Reference & Related Guides

- **Built-in providers:** [MerchelloReviewsProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/MerchelloReviewsProvider.cs) · [TrustpilotReviewProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/TrustpilotReviewProvider.cs) · [ReviewsIoReviewProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/ReviewsIoReviewProvider.cs) · [FeefoReviewProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/BuiltIn/FeefoReviewProvider.cs)
- **Contracts:** [IReviewProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/Interfaces/IReviewProvider.cs) · [ReviewProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/ReviewProviderBase.cs) · [ReviewProviderManager.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/ReviewProviderManager.cs)
- **Related:** [Product Reviews & Moderation](../products/product-reviews.md) · [Extension Manager](extension-manager.md) · [Caching](../caching/caching.md)
