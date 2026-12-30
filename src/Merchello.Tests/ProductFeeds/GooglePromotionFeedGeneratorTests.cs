using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

public class GooglePromotionFeedGeneratorTests
{
    private static readonly XNamespace GoogleNs = "http://base.google.com/ns/1.0";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task GenerateAsync_CouponPromotion_EmitsGenericRedemptionCodeNotCouponCode()
    {
        var generator = CreateGenerator();
        var starts = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var ends = starts.AddDays(30);

        var feed = CreateFeed();
        var productResult = new ProductFeedGenerationResult
        {
            ReferencedPromotions =
            [
                new ProductFeedPromotionDefinition
                {
                    PromotionId = "SUMMER20",
                    Name = "20% Off Summer Apparel",
                    RequiresCouponCode = true,
                    CouponCode = "SAVE20",
                    PercentOff = 20m,
                    StartsAtUtc = starts,
                    EndsAtUtc = ends
                }
            ]
        };

        var result = await generator.GenerateAsync(feed, productResult);

        result.PromotionCount.ShouldBe(1);
        result.Warnings.ShouldBeEmpty();

        var doc = XDocument.Parse(result.Xml);
        var item = doc.Descendants("item").Single();

        // Must emit spec-compliant <g:generic_redemption_code>, never invalid <g:coupon_code>
        item.Element(GoogleNs + "coupon_code").ShouldBeNull();
        item.Element(GoogleNs + "generic_redemption_code").ShouldNotBeNull().Value.ShouldBe("SAVE20");
        item.Element(GoogleNs + "offer_type").ShouldNotBeNull().Value.ShouldBe("GENERIC_CODE");
        item.Element(GoogleNs + "product_applicability").ShouldNotBeNull().Value.ShouldBe("SPECIFIC_PRODUCTS");
        item.Element(GoogleNs + "redemption_channel").ShouldNotBeNull().Value.ShouldBe("ONLINE");
        item.Element(GoogleNs + "percent_off").ShouldNotBeNull().Value.ShouldBe("20");

        var destinations = item.Elements(GoogleNs + "promotion_destination").Select(x => x.Value).ToList();
        destinations.ShouldBe(["Shopping_ads", "Free_listings"]);
    }

    [Fact]
    public async Task GenerateAsync_DurationExceeding183Days_ClampsToGoogleSixMonthLimitWithWarning()
    {
        var generator = CreateGenerator();
        var starts = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ends = starts.AddDays(365);

        var feed = CreateFeed();
        var productResult = new ProductFeedGenerationResult
        {
            ReferencedPromotions =
            [
                new ProductFeedPromotionDefinition
                {
                    PromotionId = "YEARLONG",
                    Name = "Year Long Promo",
                    RequiresCouponCode = false,
                    PercentOff = 10m,
                    StartsAtUtc = starts,
                    EndsAtUtc = ends
                }
            ]
        };

        var result = await generator.GenerateAsync(feed, productResult);

        result.PromotionCount.ShouldBe(1);
        result.Warnings.ShouldContain(w => w.Contains("183", StringComparison.Ordinal));

        var doc = XDocument.Parse(result.Xml);
        var item = doc.Descendants("item").Single();
        var effectiveDates = item.Element(GoogleNs + "promotion_effective_dates")?.Value;
        effectiveDates.ShouldNotBeNull();

        var parts = effectiveDates!.Split('/');
        parts.Length.ShouldBe(2);
        var parsedStart = DateTime.Parse(parts[0]).ToUniversalTime();
        var parsedEnd = DateTime.Parse(parts[1]).ToUniversalTime();
        (parsedEnd - parsedStart).TotalDays.ShouldBe(183);
        item.Element(GoogleNs + "offer_type").ShouldNotBeNull().Value.ShouldBe("NO_CODE");
    }

    [Fact]
    public async Task GenerateAsync_NullEndDate_DefaultsTo180DaysWithinGoogleLimit()
    {
        var generator = CreateGenerator();
        var starts = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        var feed = CreateFeed();
        var productResult = new ProductFeedGenerationResult
        {
            ReferencedPromotions =
            [
                new ProductFeedPromotionDefinition
                {
                    PromotionId = "OPENEND",
                    Name = "Open Ended Promo",
                    RequiresCouponCode = false,
                    AmountOff = 15m,
                    StartsAtUtc = starts,
                    EndsAtUtc = null
                }
            ]
        };

        var result = await generator.GenerateAsync(feed, productResult);
        result.Warnings.ShouldBeEmpty();

        var doc = XDocument.Parse(result.Xml);
        var item = doc.Descendants("item").Single();
        var parts = item.Element(GoogleNs + "promotion_effective_dates")!.Value.Split('/');
        var parsedStart = DateTime.Parse(parts[0]).ToUniversalTime();
        var parsedEnd = DateTime.Parse(parts[1]).ToUniversalTime();
        (parsedEnd - parsedStart).TotalDays.ShouldBe(180);
        item.Element(GoogleNs + "money_off_amount").ShouldNotBeNull().Value.ShouldBe("15.00 USD");
    }

    [Fact]
    public async Task GenerateAsync_LongTitleOver60Chars_TruncatesAndEmitsWarning()
    {
        var generator = CreateGenerator();
        var feed = CreateFeed();
        var veryLongTitle = "Save an extraordinary twenty-five percent off all winter outerwear collections sitewide today";
        veryLongTitle.Length.ShouldBeGreaterThan(60);

        var productResult = new ProductFeedGenerationResult
        {
            ReferencedPromotions =
            [
                new ProductFeedPromotionDefinition
                {
                    PromotionId = "LONGTITLE",
                    Name = veryLongTitle,
                    RequiresCouponCode = false,
                    PercentOff = 25m,
                    StartsAtUtc = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                    EndsAtUtc = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc)
                }
            ]
        };

        var result = await generator.GenerateAsync(feed, productResult);

        result.PromotionCount.ShouldBe(1);
        result.Warnings.ShouldContain(w => w.Contains("long_title", StringComparison.OrdinalIgnoreCase));

        var doc = XDocument.Parse(result.Xml);
        var title = doc.Descendants("item").Single().Element(GoogleNs + "long_title")?.Value;
        title.ShouldNotBeNull();
        title!.Length.ShouldBeLessThanOrEqualTo(60);
    }

    [Fact]
    public async Task GenerateAsync_CustomDestinationsCurrencyConversionAndMinimumPurchase_EmitsAllFields()
    {
        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("USD", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.8m);

        var generator = CreateGenerator(exchangeRateCache: exchangeRateCacheMock.Object);
        var feed = CreateFeed(countryCode: "GB", currencyCode: "GBP");
        feed.OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions
        {
            Google = new ProductFeedGoogleOptions
            {
                PromotionDestinations = ["Shopping_ads", "Free_listings", "Local_inventory_ads"]
            }
        }, JsonOptions);

        var productResult = new ProductFeedGenerationResult
        {
            ReferencedPromotions =
            [
                new ProductFeedPromotionDefinition
                {
                    PromotionId = "UKDEAL",
                    Name = "Save on UK Orders",
                    RequiresCouponCode = false,
                    AmountOff = 20m, // 20 USD * 0.8 = 16.00 GBP
                    MinimumPurchaseAmount = 100m, // 100 USD * 0.8 = 80.00 GBP
                    StartsAtUtc = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
                    EndsAtUtc = new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc)
                }
            ]
        };

        var result = await generator.GenerateAsync(feed, productResult);
        result.PromotionCount.ShouldBe(1);

        var doc = XDocument.Parse(result.Xml);
        var item = doc.Descendants("item").Single();

        item.Element(GoogleNs + "money_off_amount").ShouldNotBeNull().Value.ShouldBe("16.00 GBP");
        item.Element(GoogleNs + "minimum_purchase_amount").ShouldNotBeNull().Value.ShouldBe("80.00 GBP");
        item.Element(GoogleNs + "country_code").ShouldNotBeNull().Value.ShouldBe("GB");
        item.Element(GoogleNs + "currency_code").ShouldNotBeNull().Value.ShouldBe("GBP");
        item.Elements(GoogleNs + "promotion_destination").Select(x => x.Value).ShouldBe(
        [
            "Shopping_ads",
            "Free_listings",
            "Local_inventory_ads"
        ]);
    }

    private static GooglePromotionFeedGenerator CreateGenerator(IExchangeRateCache? exchangeRateCache = null)
    {
        var settings = Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            Store = new StoreSettings
            {
                Name = "Test Store",
                WebsiteUrl = "https://store.example.com"
            }
        });

        return new GooglePromotionFeedGenerator(
            new HttpContextAccessor(),
            new CurrencyService(settings),
            settings,
            NullLogger<GooglePromotionFeedGenerator>.Instance,
            exchangeRateCache: exchangeRateCache);
    }

    private static ProductFeed CreateFeed(string countryCode = "US", string currencyCode = "USD") =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Google Promotions Feed",
            Slug = "google-promo-feed",
            CountryCode = countryCode,
            CurrencyCode = currencyCode,
            LanguageCode = "en",
            IsEnabled = true
        };
}
