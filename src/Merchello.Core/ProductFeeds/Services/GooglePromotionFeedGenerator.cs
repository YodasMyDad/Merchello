using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.ProductFeeds.Services;

public class GooglePromotionFeedGenerator(
    IHttpContextAccessor httpContextAccessor,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<GooglePromotionFeedGenerator> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IExchangeRateCache? exchangeRateCache = null) : IGooglePromotionFeedGenerator
{
    private const int GoogleMaxPromotionDurationDays = 183;
    private const int DefaultPromotionDurationDays = 180;
    private const int GoogleMaxLongTitleLength = 60;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    public async Task<ProductPromotionFeedGenerationResult> GenerateAsync(
        ProductFeed feed,
        ProductFeedGenerationResult productFeedResult,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var warnings = new List<string>();
        var effectiveMerchello = await ResolveEffectiveMerchelloSettingsAsync(cancellationToken);
        var effectiveStore = effectiveMerchello.Store ?? settings.Value.Store ?? new StoreSettings();
        var baseUrl = ResolveBaseUrl(effectiveStore);
        var storeCurrency = effectiveMerchello.StoreCurrencyCode.Trim().ToUpperInvariant();
        var feedCurrency = feed.CurrencyCode.Trim().ToUpperInvariant();
        var storeName = ResolveStoreName(effectiveStore);
        var feedOptions = ProductFeedCatalogPipeline.Deserialize(feed.OptionsJson, new ProductFeedOptions());
        var destinations = (feedOptions.Google?.PromotionDestinations ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (destinations.Count == 0)
        {
            destinations = ["Shopping_ads", "Free_listings"];
        }

        var conversionRate = 1m;
        if (!string.Equals(storeCurrency, feedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            if (exchangeRateCache == null)
            {
                throw new InvalidOperationException(
                    $"Exchange rate cache is unavailable to convert {storeCurrency} to {feedCurrency} for promotions feed '{feed.Name}'.");
            }

            conversionRate = await exchangeRateCache.GetRateAsync(storeCurrency, feedCurrency, cancellationToken) ?? 0m;
            if (conversionRate <= 0m)
            {
                throw new InvalidOperationException(
                    $"Missing exchange rate from {storeCurrency} to {feedCurrency} for promotions feed '{feed.Name}'.");
            }
        }

        XNamespace g = "http://base.google.com/ns/1.0";
        var channel = new XElement("channel",
            new XElement("title", SanitizeXmlText($"{storeName} Promotions Feed")),
            new XElement("link", SanitizeXmlText(baseUrl)),
            new XElement("description", SanitizeXmlText($"{storeName} Google Promotions Feed")));

        var promotions = productFeedResult.ReferencedPromotions
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.EndsAtUtc ?? DateTime.MaxValue)
            .ThenBy(x => x.PromotionId)
            .ToList();

        var created = 0;

        foreach (var promotion in promotions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(promotion.PromotionId) || string.IsNullOrWhiteSpace(promotion.Name))
            {
                warnings.Add("Promotion skipped because promotionId or name was missing.");
                continue;
            }

            var isCouponOffer = promotion.RequiresCouponCode;
            if (isCouponOffer && string.IsNullOrWhiteSpace(promotion.CouponCode))
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' requires a coupon code and was skipped.");
                continue;
            }

            var hasPercentOff = promotion.PercentOff.HasValue && promotion.PercentOff.Value > 0m;
            var hasAmountOff = promotion.AmountOff.HasValue && promotion.AmountOff.Value > 0m;

            if (!hasPercentOff && !hasAmountOff)
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' has no supported discount value and was skipped.");
                continue;
            }

            if (hasPercentOff && promotion.PercentOff!.Value > 100m)
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' percent off exceeded 100 and was skipped.");
                continue;
            }

            var startsAtUtc = promotion.StartsAtUtc ?? DateTime.UtcNow;
            var endsAtUtc = promotion.EndsAtUtc ?? startsAtUtc.AddDays(DefaultPromotionDurationDays);
            if (endsAtUtc <= startsAtUtc)
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' had an invalid date range and was normalized.");
                endsAtUtc = startsAtUtc.AddMinutes(1);
            }
            else if ((endsAtUtc - startsAtUtc).TotalDays > GoogleMaxPromotionDurationDays)
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' exceeded Google's 6-month (183-day) maximum duration and was clamped to 183 days.");
                endsAtUtc = startsAtUtc.AddDays(GoogleMaxPromotionDurationDays);
            }

            var longTitle = promotion.Name.Trim();
            if (longTitle.Length > GoogleMaxLongTitleLength)
            {
                warnings.Add($"Promotion '{promotion.PromotionId}' long_title exceeded {GoogleMaxLongTitleLength} characters and was truncated.");
                longTitle = ProductFeedValueHelpers.TruncateText(longTitle, GoogleMaxLongTitleLength);
            }

            var item = new XElement("item",
                new XElement(g + "promotion_id", SanitizeXmlText(promotion.PromotionId)),
                new XElement(g + "product_applicability", "SPECIFIC_PRODUCTS"),
                new XElement(g + "offer_type", isCouponOffer ? "GENERIC_CODE" : "NO_CODE"),
                new XElement(g + "long_title", SanitizeXmlText(longTitle)),
                new XElement(g + "promotion_effective_dates", $"{FormatUtc(startsAtUtc)}/{FormatUtc(endsAtUtc)}"),
                new XElement(g + "redemption_channel", "ONLINE"),
                new XElement(g + "country_code", feed.CountryCode.Trim().ToUpperInvariant()),
                new XElement(g + "language_code", feed.LanguageCode.Trim().ToLowerInvariant()),
                new XElement(g + "currency_code", feedCurrency));

            foreach (var destination in destinations)
            {
                item.Add(new XElement(g + "promotion_destination", SanitizeXmlText(destination)));
            }

            if (isCouponOffer)
            {
                // Google Merchant Center Promotions XML spec requires <g:generic_redemption_code>
                item.Add(new XElement(g + "generic_redemption_code", SanitizeXmlText(promotion.CouponCode!.Trim())));
            }

            if (hasPercentOff)
            {
                item.Add(new XElement(g + "percent_off", promotion.PercentOff!.Value.ToString("0.##", CultureInfo.InvariantCulture)));
            }
            else
            {
                var convertedAmount = currencyService.Round(promotion.AmountOff!.Value * conversionRate, feedCurrency);
                var decimalPlaces = currencyService.GetDecimalPlaces(feedCurrency);
                item.Add(new XElement(g + "money_off_amount", $"{convertedAmount.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)} {feedCurrency}"));
            }

            if (promotion.MinimumPurchaseAmount is > 0m)
            {
                var convertedMin = currencyService.Round(promotion.MinimumPurchaseAmount.Value * conversionRate, feedCurrency);
                var decimalPlaces = currencyService.GetDecimalPlaces(feedCurrency);
                item.Add(new XElement(g + "minimum_purchase_amount", $"{convertedMin.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)} {feedCurrency}"));
            }
            else if (promotion.MinimumPurchaseQuantity is > 0)
            {
                item.Add(new XElement(g + "minimum_purchase_quantity", promotion.MinimumPurchaseQuantity.Value.ToString(CultureInfo.InvariantCulture)));
            }

            channel.Add(item);
            created++;
        }

        var rss = new XElement("rss",
            new XAttribute("version", "2.0"),
            new XAttribute(XNamespace.Xmlns + "g", g),
            channel);

        var document = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), rss);

        logger.LogDebug(
            "Generated Google promotions feed for {FeedId} with {PromotionCount} promotions and {WarningCount} warnings",
            feed.Id,
            created,
            warnings.Count);

        return new ProductPromotionFeedGenerationResult
        {
            Xml = document.ToString(),
            PromotionCount = created,
            Warnings = warnings
        };
    }

    private string ResolveBaseUrl(StoreSettings effectiveStore)
    {
        if (TryNormalizeHttpUrl(effectiveStore.WebsiteUrl, out var configuredStoreUrl))
        {
            return configuredStoreUrl;
        }

        if (TryNormalizeHttpUrl(settings.Value.Store?.WebsiteUrl, out var appSettingsUrl))
        {
            return appSettingsUrl;
        }

        // Never persist an unvalidated public Host header into shared promotion feed artifacts (S09-09).
        var request = httpContextAccessor.HttpContext?.Request;
        if (request != null && request.Host.HasValue && IsTrustedLocalHost(request.Host.Host))
        {
            return $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
        }

        logger.LogWarning(
            "Store WebsiteUrl is not configured for Google promotions feed generation; refusing to persist untrusted request Host header into shared feed artifacts.");
        return "https://localhost";
    }

    private static bool IsTrustedLocalHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
         string.Equals(host, "::1", StringComparison.Ordinal) ||
         string.Equals(host, "[::1]", StringComparison.Ordinal));

    private async Task<MerchelloSettings> ResolveEffectiveMerchelloSettingsAsync(CancellationToken cancellationToken)
    {
        var fallback = settings.Value;
        if (_storeSettingsService == null)
        {
            return fallback;
        }

        try
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            return runtime.Merchello ?? fallback;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve DB-backed store settings for promotion feed generator; falling back to appsettings.");
            return fallback;
        }
    }

    private string ResolveStoreName(StoreSettings effectiveStore) =>
        !string.IsNullOrWhiteSpace(effectiveStore.Name)
            ? effectiveStore.Name.Trim()
            : !string.IsNullOrWhiteSpace(settings.Value.Store?.Name)
                ? settings.Value.Store!.Name.Trim()
                : "Merchello";

    private static bool TryNormalizeHttpUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalized = uri.ToString().TrimEnd('/');
            return true;
        }

        return false;
    }

    private static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) &&
                i + 1 < value.Length &&
                char.IsLowSurrogate(value[i + 1]) &&
                XmlConvert.IsXmlSurrogatePair(value[i + 1], c))
            {
                builder?.Append(c);
                builder?.Append(value[i + 1]);
                i++;
                continue;
            }

            if (XmlConvert.IsXmlChar(c))
            {
                builder?.Append(c);
                continue;
            }

            builder ??= new StringBuilder(value, 0, i, value.Length);
        }

        return builder?.ToString() ?? value;
    }

    private static string FormatUtc(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
        return utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }
}
