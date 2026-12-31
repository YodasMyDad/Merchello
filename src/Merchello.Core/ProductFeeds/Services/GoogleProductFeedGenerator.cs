using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

public class GoogleProductFeedGenerator(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IExchangeRateCache exchangeRateCache,
    ITaxService taxService,
    IProductFeedResolverRegistry resolverRegistry,
    IProductFeedMediaUrlResolver mediaUrlResolver,
    IShippingOptionEligibilityService shippingOptionEligibilityService,
    IShippingProviderManager shippingProviderManager,
    IHttpContextAccessor httpContextAccessor,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<GoogleProductFeedGenerator> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxProviderManager? taxProviderManager = null,
    IStoreContext? storeContext = null,
    IPriceResolutionService? priceResolutionService = null,
    IMarketService? marketService = null) : IGoogleProductFeedGenerator
{
    private const string GoogleNamespace = "http://base.google.com/ns/1.0";
    private const int MaxAdditionalImageLinks = 10;

    private readonly ProductFeedCatalogPipeline _pipeline = new(
        efCoreScopeProvider,
        exchangeRateCache,
        taxService,
        resolverRegistry,
        mediaUrlResolver,
        shippingOptionEligibilityService,
        shippingProviderManager,
        httpContextAccessor,
        currencyService,
        settings,
        logger,
        storeSettingsService,
        shippingCostResolver,
        taxProviderManager,
        priceResolutionService,
        marketService);

    internal int BatchSize { get; set; } = 500;

    public async Task<ProductFeedGenerationResult> GenerateAsync(ProductFeed feed, CancellationToken cancellationToken = default)
    {
        await using var buffer = new MemoryStream();
        var result = await GenerateToStreamAsync(feed, buffer, cancellationToken);
        result.Content = Encoding.UTF8.GetString(buffer.ToArray());
        return result;
    }

    public async Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        logger.LogDebug("Generating Google product feed for {FeedId} ({FeedSlug})", feed.Id, feed.Slug);

        var run = await _pipeline.PrepareRunAsync(feed, warnings, cancellationToken);
        var manualPromotions = ProductFeedCatalogPipeline.Deserialize(feed.ManualPromotionsJson, new List<ProductFeedManualPromotion>());
        var promotionCatalog = await LoadPromotionCatalogAsync(manualPromotions, warnings, cancellationToken);
        var usedPromotionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var generatedItems = new List<ProductFeedGeneratedItem>();
        var batchSize = Math.Max(1, BatchSize);

        var xmlSettings = new XmlWriterSettings
        {
            Async = true,
            Indent = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            CloseOutput = false
        };

        await using var writer = XmlWriter.Create(outputStream, xmlSettings);
        await writer.WriteStartDocumentAsync(standalone: true);
        await writer.WriteStartElementAsync(null, "rss", null);
        await writer.WriteAttributeStringAsync(null, "version", null, "2.0");
        await writer.WriteAttributeStringAsync("xmlns", "g", null, GoogleNamespace);
        await writer.WriteStartElementAsync(null, "channel", null);
        await WriteElementAsync(writer, "title", SanitizeXmlText(run.StoreName));
        await WriteElementAsync(writer, "link", SanitizeXmlText(run.BaseUrl));
        await WriteElementAsync(writer, "description", SanitizeXmlText($"{run.StoreName} Google Shopping Feed"));

        Guid? lastProductId = null;
        var itemCount = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = await _pipeline.QueryProductBatchAsync(
                run.FilterConfig,
                lastProductId,
                batchSize,
                cancellationToken,
                run.AllowedProductRootIds,
                run.AllowedWarehouseIds,
                run.RestrictedCatalogStoreId);

            if (batch.Count == 0)
            {
                break;
            }

            _pipeline.PreloadBatchMediaUrls(run, batch);
            await _pipeline.PreloadBatchPricesAsync(run, batch, cancellationToken);

            foreach (var product in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var item = await _pipeline.BuildResolvedItemAsync(
                    run,
                    product,
                    warnings,
                    forcePlainTextDescription: false,
                    cancellationToken);

                if (item == null)
                {
                    continue;
                }

                // Collect single-value custom field overrides so core elements are never emitted twice.
                var singleOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var repeatableCustomFields = new List<ProductFeedResolvedCustomField>();
                var extraSingleFields = new List<ProductFeedResolvedCustomField>();

                foreach (var cf in item.CustomFields)
                {
                    if (ProductFeedChannelCatalog.IsRepeatableAttribute(Constants.ProductFeedChannels.GoogleShopping, cf.Attribute))
                    {
                        repeatableCustomFields.Add(cf);
                    }
                    else
                    {
                        singleOverrides[cf.Attribute] = cf.Value;
                    }
                }

                string? ConsumeOverride(string attr, string? fallback)
                {
                    if (singleOverrides.Remove(attr, out var overridden))
                    {
                        return overridden;
                    }

                    return fallback;
                }

                await writer.WriteStartElementAsync(null, "item", null);
                await WriteGoogleElementAsync(writer, "id", SanitizeXmlText(item.ItemId));
                await WriteGoogleElementAsync(writer, "title", SanitizeXmlText(item.Title));
                await WriteGoogleElementAsync(writer, "description", SanitizeXmlText(item.Description));
                await WriteGoogleElementAsync(writer, "link", SanitizeXmlText(item.Link));

                if (!string.IsNullOrWhiteSpace(item.ImageLink))
                {
                    await WriteGoogleElementAsync(writer, "image_link", SanitizeXmlText(item.ImageLink));
                }

                // Merge auto additional images with any custom additional_image_link fields (capped at 10, deduped)
                var emittedAdditionalImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(item.ImageLink))
                {
                    emittedAdditionalImages.Add(item.ImageLink);
                }

                var additionalImageCount = 0;
                foreach (var additionalImageLink in item.AdditionalImageLinks)
                {
                    if (additionalImageCount >= MaxAdditionalImageLinks)
                    {
                        break;
                    }

                    if (emittedAdditionalImages.Add(additionalImageLink))
                    {
                        await WriteGoogleElementAsync(writer, "additional_image_link", SanitizeXmlText(additionalImageLink));
                        additionalImageCount++;
                    }
                }

                await WriteGoogleElementAsync(writer, "availability", item.Availability);
                await WriteOptionalGoogleElementAsync(
                    writer,
                    "availability_date",
                    ConsumeOverride("availability_date", item.AvailabilityDate));
                await WriteGoogleElementAsync(writer, "price", item.RegularPriceFormatted);

                var condition = ConsumeOverride("condition", item.Condition) ?? "new";
                await WriteGoogleElementAsync(writer, "condition", SanitizeXmlText(condition));

                if (item.HasValidSale && !string.IsNullOrWhiteSpace(item.SalePriceFormatted))
                {
                    await WriteGoogleElementAsync(writer, "sale_price", item.SalePriceFormatted);
                    if (!string.IsNullOrWhiteSpace(item.SalePriceEffectiveDate))
                    {
                        await WriteGoogleElementAsync(writer, "sale_price_effective_date", item.SalePriceEffectiveDate);
                    }
                }

                var cogs = ConsumeOverride("cost_of_goods_sold", item.CostOfGoodsFormatted);
                await WriteOptionalGoogleElementAsync(writer, "cost_of_goods_sold", cogs);

                var autoPricingMin = ConsumeOverride("auto_pricing_min_price", item.AutoPricingMinPriceFormatted);
                await WriteOptionalGoogleElementAsync(writer, "auto_pricing_min_price", autoPricingMin);

                var gtin = ConsumeOverride("gtin", item.Gtin);
                await WriteOptionalGoogleElementAsync(writer, "gtin", gtin);

                var mpn = ConsumeOverride("mpn", item.Mpn);
                await WriteOptionalGoogleElementAsync(writer, "mpn", mpn);

                var brand = ConsumeOverride("brand", item.Brand);
                await WriteOptionalGoogleElementAsync(writer, "brand", brand);

                var identifierExists = ResolveIdentifierExists(
                    run.Options.Google.IdentifierExistsMode,
                    ConsumeOverride("identifier_exists", null),
                    gtin,
                    mpn,
                    brand);
                await WriteOptionalGoogleElementAsync(writer, "identifier_exists", identifierExists);

                var googleCategory = ConsumeOverride("google_product_category", item.ProductCategory);
                await WriteOptionalGoogleElementAsync(writer, "google_product_category", googleCategory);

                var productType = ConsumeOverride(
                    "product_type",
                    run.Options.Google.IncludeProductType ? item.ProductTypePath : null);
                await WriteOptionalGoogleElementAsync(writer, "product_type", productType);

                var itemGroupId = ConsumeOverride("item_group_id", item.GroupId);
                await WriteOptionalGoogleElementAsync(writer, "item_group_id", itemGroupId);

                await WriteOptionalGoogleElementAsync(writer, "color", ConsumeOverride("color", item.Color));
                await WriteOptionalGoogleElementAsync(writer, "material", ConsumeOverride("material", item.Material));
                await WriteOptionalGoogleElementAsync(writer, "size", ConsumeOverride("size", item.Size));

                // Physical product dimensions (spec-compliant g:product_width & g:product_height instead of invalid g:width/g:height)
                await WriteOptionalGoogleElementAsync(writer, "product_width", ConsumeOverride("product_width", item.ProductWidthRaw));
                await WriteOptionalGoogleElementAsync(writer, "product_height", ConsumeOverride("product_height", item.ProductHeightRaw));
                await WriteOptionalGoogleElementAsync(writer, "product_length", ConsumeOverride("product_length", null));
                await WriteOptionalGoogleElementAsync(writer, "product_weight", ConsumeOverride("product_weight", null));

                // Packaged shipping weight & dimensions
                var defaultShippingWeight = item.WeightConverted.HasValue
                    ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.WeightConverted.Value)} {item.WeightUnit}"
                    : null;
                await WriteOptionalGoogleElementAsync(writer, "shipping_weight", ConsumeOverride("shipping_weight", defaultShippingWeight));

                var defaultShippingLength = item.PackageLengthConverted.HasValue
                    ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageLengthConverted.Value)} {item.DimensionUnit}"
                    : null;
                var defaultShippingWidth = item.PackageWidthConverted.HasValue
                    ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageWidthConverted.Value)} {item.DimensionUnit}"
                    : null;
                var defaultShippingHeight = item.PackageHeightConverted.HasValue
                    ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageHeightConverted.Value)} {item.DimensionUnit}"
                    : null;
                await WriteOptionalGoogleElementAsync(writer, "shipping_length", ConsumeOverride("shipping_length", defaultShippingLength));
                await WriteOptionalGoogleElementAsync(writer, "shipping_width", ConsumeOverride("shipping_width", defaultShippingWidth));
                await WriteOptionalGoogleElementAsync(writer, "shipping_height", ConsumeOverride("shipping_height", defaultShippingHeight));

                await WriteOptionalGoogleElementAsync(writer, "shipping_label", ConsumeOverride("shipping_label", item.ShippingLabel));

                // Structured <g:shipping> elements when flat-rate shipping rates are enabled
                foreach (var rate in item.ShippingRates)
                {
                    await WriteShippingElementAsync(
                        writer,
                        rate,
                        run.Options.DefaultMinHandlingDays,
                        run.Options.DefaultMaxHandlingDays);
                }

                // Product-level handling & return policy options (including 2026 g:handling_cutoff_time)
                var minHandling = ConsumeOverride(
                    "min_handling_time",
                    run.Options.DefaultMinHandlingDays?.ToString(CultureInfo.InvariantCulture));
                var maxHandling = ConsumeOverride(
                    "max_handling_time",
                    run.Options.DefaultMaxHandlingDays?.ToString(CultureInfo.InvariantCulture));
                var handlingCutoff = ConsumeOverride("handling_cutoff_time", run.Options.HandlingCutoffTime);
                var returnPolicyLabel = ConsumeOverride("return_policy_label", run.Options.Google.ReturnPolicyLabel);

                await WriteOptionalGoogleElementAsync(writer, "min_handling_time", minHandling);
                await WriteOptionalGoogleElementAsync(writer, "max_handling_time", maxHandling);
                await WriteOptionalGoogleElementAsync(writer, "handling_cutoff_time", handlingCutoff);
                await WriteOptionalGoogleElementAsync(writer, "return_policy_label", returnPolicyLabel);

                // Custom labels (custom_label_0..4)
                foreach (var label in item.CustomLabels.OrderBy(l => l.Slot))
                {
                    await WriteOptionalGoogleElementAsync(writer, $"custom_label_{label.Slot}", label.Value);
                }

                // Remaining single-value custom fields (not already consumed as core overrides)
                foreach (var (attribute, value) in singleOverrides)
                {
                    extraSingleFields.Add(new ProductFeedResolvedCustomField { Attribute = attribute, Value = value });
                }

                foreach (var field in extraSingleFields)
                {
                    await WriteOptionalGoogleElementAsync(writer, field.Attribute, field.Value);
                }

                // Repeatable & structured custom fields (product_highlight, product_detail, additional_image_link, etc.)
                foreach (var field in repeatableCustomFields)
                {
                    if (string.Equals(field.Attribute, "product_detail", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteProductDetailElementsAsync(writer, field.Value);
                    }
                    else if (string.Equals(field.Attribute, "additional_image_link", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var candidateUrl in SplitMultiValues(field.Value))
                        {
                            if (additionalImageCount >= MaxAdditionalImageLinks)
                            {
                                break;
                            }

                            var absolute = ProductFeedCatalogPipeline.ToAbsoluteImageUrl(run.BaseUrl, candidateUrl);
                            if (!string.IsNullOrWhiteSpace(absolute) && emittedAdditionalImages.Add(absolute))
                            {
                                await WriteGoogleElementAsync(writer, "additional_image_link", SanitizeXmlText(absolute));
                                additionalImageCount++;
                            }
                        }
                    }
                    else
                    {
                        foreach (var value in SplitMultiValues(field.Value))
                        {
                            await WriteOptionalGoogleElementAsync(writer, field.Attribute, value);
                        }
                    }
                }

                var promotionIds = EvaluateProductPromotions(product, promotionCatalog);
                foreach (var promotionId in promotionIds)
                {
                    usedPromotionIds.Add(promotionId);
                    await WriteGoogleElementAsync(writer, "promotion_id", SanitizeXmlText(promotionId));
                }

                await writer.WriteEndElementAsync(); // </item>

                generatedItems.Add(new ProductFeedGeneratedItem
                {
                    ProductId = product.Id,
                    ProductRootId = product.ProductRootId,
                    ItemId = item.ItemId,
                    Name = item.Title,
                    Sku = product.Sku,
                    PromotionIds = promotionIds
                });
                itemCount++;
            }

            await writer.FlushAsync();

            lastProductId = batch[^1].Id;
            if (batch.Count < batchSize)
            {
                break;
            }
        }

        await writer.WriteEndElementAsync(); // </channel>
        await writer.WriteEndElementAsync(); // </rss>
        await writer.WriteEndDocumentAsync();
        await writer.FlushAsync();

        var referencedPromotions = promotionCatalog.Definitions.Values
            .Where(x => usedPromotionIds.Contains(x.PromotionId))
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.EndsAtUtc ?? DateTime.MaxValue)
            .ThenBy(x => x.PromotionId)
            .ToList();

        logger.LogDebug(
            "Generated Google product feed for {FeedId} with {ItemCount} items and {WarningCount} warnings",
            feed.Id,
            itemCount,
            warnings.Count);

        return new ProductFeedGenerationResult
        {
            Format = Constants.ProductFeedFormats.Xml,
            ContentType = "application/xml; charset=utf-8",
            FileExtension = "xml",
            ItemCount = itemCount,
            Warnings = warnings,
            Items = generatedItems,
            ReferencedPromotions = referencedPromotions
        };
    }

    private static string? ResolveIdentifierExists(
        string? mode,
        string? explicitOverride,
        string? gtin,
        string? mpn,
        string? brand)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return explicitOverride;
        }

        var normalizedMode = mode?.Trim().ToLowerInvariant() ?? "auto";
        if (normalizedMode == "omit")
        {
            return null;
        }

        if (normalizedMode == "alwaysno")
        {
            return "no";
        }

        var hasGtin = !string.IsNullOrWhiteSpace(gtin);
        var hasBrandAndMpn = !string.IsNullOrWhiteSpace(brand) && !string.IsNullOrWhiteSpace(mpn);
        return (!hasGtin && !hasBrandAndMpn) ? "no" : null;
    }

    private static async Task WriteShippingElementAsync(
        XmlWriter writer,
        ProductFeedResolvedShippingRate rate,
        int? minHandlingDays,
        int? maxHandlingDays)
    {
        await writer.WriteStartElementAsync("g", "shipping", GoogleNamespace);
        await WriteGoogleElementAsync(writer, "country", SanitizeXmlText(rate.CountryCode));
        if (!string.IsNullOrWhiteSpace(rate.ServiceName))
        {
            await WriteGoogleElementAsync(writer, "service", SanitizeXmlText(rate.ServiceName));
        }

        await WriteGoogleElementAsync(writer, "price", SanitizeXmlText(rate.CostFormatted));

        if (minHandlingDays is >= 0)
        {
            await WriteGoogleElementAsync(writer, "min_handling_time", minHandlingDays.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (maxHandlingDays is >= 0)
        {
            await WriteGoogleElementAsync(writer, "max_handling_time", maxHandlingDays.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (rate.MinTransitDays is >= 0)
        {
            await WriteGoogleElementAsync(writer, "min_transit_time", rate.MinTransitDays.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (rate.MaxTransitDays is >= 0)
        {
            await WriteGoogleElementAsync(writer, "max_transit_time", rate.MaxTransitDays.Value.ToString(CultureInfo.InvariantCulture));
        }

        await writer.WriteEndElementAsync();
    }

    /// <summary>
    /// Writes structured Google XML <c>&lt;g:product_detail&gt;</c> elements containing
    /// <c>section_name</c>, <c>attribute_name</c>, and <c>attribute_value</c>.
    /// Supports JSON objects/arrays or line-delimited <c>Section:Name:Value</c> / <c>Name:Value</c> pairs.
    /// </summary>
    private static async Task WriteProductDetailElementsAsync(XmlWriter writer, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        await WriteProductDetailFromJsonAsync(writer, el);
                    }
                    return;
                }

                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    await WriteProductDetailFromJsonAsync(writer, doc.RootElement);
                    return;
                }
            }
            catch (JsonException)
            {
                // Fall back to line-delimited colon syntax.
            }
        }

        foreach (var entry in SplitMultiValues(trimmed))
        {
            var parts = entry.Split(':', 3, StringSplitOptions.TrimEntries);
            string? sectionName = null;
            string? attrName = null;
            string? attrValue = null;

            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[1]) && !string.IsNullOrWhiteSpace(parts[2]))
            {
                sectionName = string.IsNullOrWhiteSpace(parts[0]) ? null : parts[0];
                attrName = parts[1];
                attrValue = parts[2];
            }
            else if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                attrName = parts[0];
                attrValue = parts[1];
            }

            if (string.IsNullOrWhiteSpace(attrName) || string.IsNullOrWhiteSpace(attrValue))
            {
                continue;
            }

            await WriteProductDetailNodeAsync(writer, sectionName, attrName, attrValue);
        }
    }

    private static async Task WriteProductDetailFromJsonAsync(XmlWriter writer, JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var section = GetJsonString(obj, "section_name") ?? GetJsonString(obj, "sectionName");
        var name = GetJsonString(obj, "attribute_name") ?? GetJsonString(obj, "attributeName") ?? GetJsonString(obj, "name");
        var value = GetJsonString(obj, "attribute_value") ?? GetJsonString(obj, "attributeValue") ?? GetJsonString(obj, "value");

        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
        {
            await WriteProductDetailNodeAsync(writer, section, name, value);
        }
    }

    private static async Task WriteProductDetailNodeAsync(
        XmlWriter writer,
        string? sectionName,
        string attributeName,
        string attributeValue)
    {
        await writer.WriteStartElementAsync("g", "product_detail", GoogleNamespace);
        if (!string.IsNullOrWhiteSpace(sectionName))
        {
            await WriteGoogleElementAsync(writer, "section_name", SanitizeXmlText(sectionName.Trim()));
        }

        await WriteGoogleElementAsync(writer, "attribute_name", SanitizeXmlText(attributeName.Trim()));
        await WriteGoogleElementAsync(writer, "attribute_value", SanitizeXmlText(attributeValue.Trim()));
        await writer.WriteEndElementAsync();
    }

    private static string? GetJsonString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static IEnumerable<string> SplitMultiValues(string raw)
    {
        if (raw.Contains("||", StringComparison.Ordinal))
        {
            return raw.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task WriteElementAsync(XmlWriter writer, string localName, string value)
    {
        await writer.WriteStartElementAsync(null, localName, null);
        await writer.WriteStringAsync(value);
        await writer.WriteEndElementAsync();
    }

    private static async Task WriteGoogleElementAsync(XmlWriter writer, string localName, string value)
    {
        await writer.WriteStartElementAsync("g", localName, GoogleNamespace);
        await writer.WriteStringAsync(value);
        await writer.WriteEndElementAsync();
    }

    private static async Task WriteOptionalGoogleElementAsync(XmlWriter writer, string localName, string? value)
    {
        var sanitized = SanitizeXmlText(value)?.Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return;
        }

        await WriteGoogleElementAsync(writer, localName, sanitized);
    }

    private sealed record PromotionCatalog(
        Dictionary<string, ProductFeedPromotionDefinition> Definitions,
        List<(string PromotionId, Discount Discount)> EligibleDiscounts,
        List<(string PromotionId, ProductFeedManualPromotion Manual)> EligibleManualPromotions);

    private async Task<PromotionCatalog> LoadPromotionCatalogAsync(
        List<ProductFeedManualPromotion> manualPromotions,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var definitions = new Dictionary<string, ProductFeedPromotionDefinition>(StringComparer.OrdinalIgnoreCase);
        var eligibleDiscounts = new List<(string PromotionId, Discount Discount)>();
        var eligibleManualPromotions = new List<(string PromotionId, ProductFeedManualPromotion Manual)>();

        List<Discount> discounts;
        Dictionary<Guid, int> usageCountsByDiscountId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (discounts, usageCountsByDiscountId) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedDiscounts = await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.ShowInFeed)
                    .ToListAsync(cancellationToken);

                var limitedIds = loadedDiscounts
                    .Where(d => d.TotalUsageLimit.HasValue)
                    .Select(d => d.Id)
                    .Distinct()
                    .ToList();

                var counts = new Dictionary<Guid, int>();
                foreach (var chunk in limitedIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var batchCounts = await db.DiscountUsages
                        .AsNoTracking()
                        .Where(u => chunkIds.Contains(u.DiscountId) &&
                                    !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                        .GroupBy(u => u.DiscountId)
                        .Select(g => new { DiscountId = g.Key, Count = g.Count() })
                        .ToListAsync(cancellationToken);

                    foreach (var entry in batchCounts)
                    {
                        counts[entry.DiscountId] = entry.Count;
                    }
                }

                return (loadedDiscounts, counts);
            });
            scope.Complete();
        }

        foreach (var discount in discounts)
        {
            if (discount.Status is DiscountStatus.Draft or DiscountStatus.Disabled or DiscountStatus.Expired)
            {
                continue;
            }

            if (discount.StartsAt > now)
            {
                continue;
            }

            if (discount.EndsAt.HasValue && discount.EndsAt.Value < now)
            {
                continue;
            }

            if (discount.TotalUsageLimit.HasValue &&
                usageCountsByDiscountId.GetValueOrDefault(discount.Id, 0) >= discount.TotalUsageLimit.Value)
            {
                continue;
            }

            if (discount.EligibilityRules.Any(r => r.EligibilityType != DiscountEligibilityType.AllCustomers))
            {
                continue;
            }

            // Exclude first-order-only, non-web-channel, and market-restricted promotions from public Google Merchant Center feeds
            if (discount.FirstOrderOnly)
            {
                continue;
            }

            var allowedChannels = discount.AllowedChannels;
            if (allowedChannels.Count > 0 &&
                !allowedChannels.Any(c => string.Equals(c, Constants.InvoiceSources.Web, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var allowedMarkets = discount.AllowedMarketIds;
            if (allowedMarkets.Count > 0)
            {
                continue;
            }

            if (discount.Category is not (DiscountCategory.AmountOffProducts or DiscountCategory.AmountOffOrder))
            {
                continue;
            }

            if (discount.Method is not (DiscountMethod.Automatic or DiscountMethod.Code))
            {
                continue;
            }

            if (discount.ValueType is not (DiscountValueType.Percentage or DiscountValueType.FixedAmount))
            {
                continue;
            }

            var promotionId = $"discount-{discount.Id:N}";
            definitions[promotionId] = new ProductFeedPromotionDefinition
            {
                PromotionId = promotionId,
                Name = ProductFeedCatalogPipeline.FirstNonEmpty(discount.FeedPromotionName, discount.Name) ?? promotionId,
                Description = discount.Description,
                RequiresCouponCode = discount.Method == DiscountMethod.Code,
                CouponCode = discount.Code,
                StartsAtUtc = discount.StartsAt,
                EndsAtUtc = discount.EndsAt,
                Priority = discount.Priority,
                PercentOff = discount.ValueType == DiscountValueType.Percentage ? discount.Value : null,
                AmountOff = discount.ValueType == DiscountValueType.FixedAmount ? discount.Value : null,
                MinimumPurchaseAmount = discount.RequirementType == DiscountRequirementType.MinimumPurchaseAmount &&
                                        discount.RequirementValue is > 0m
                    ? discount.RequirementValue
                    : null,
                MinimumPurchaseQuantity = discount.RequirementType == DiscountRequirementType.MinimumQuantity &&
                                          discount.RequirementValue is > 0m
                    ? (int)Math.Ceiling(discount.RequirementValue.Value)
                    : null
            };
            eligibleDiscounts.Add((promotionId, discount));
        }

        foreach (var manual in manualPromotions)
        {
            if (string.IsNullOrWhiteSpace(manual.PromotionId) || string.IsNullOrWhiteSpace(manual.Name))
            {
                warnings.Add("Manual promotion skipped because promotionId or name was missing.");
                continue;
            }

            if (manual.StartsAtUtc.HasValue && manual.StartsAtUtc.Value > now)
            {
                continue;
            }

            if (manual.EndsAtUtc.HasValue && manual.EndsAtUtc.Value < now)
            {
                continue;
            }

            definitions[manual.PromotionId] = new ProductFeedPromotionDefinition
            {
                PromotionId = manual.PromotionId,
                Name = manual.Name,
                Description = manual.Description,
                RequiresCouponCode = manual.RequiresCouponCode,
                CouponCode = manual.CouponCode,
                StartsAtUtc = manual.StartsAtUtc,
                EndsAtUtc = manual.EndsAtUtc,
                Priority = manual.Priority,
                PercentOff = manual.PercentOff,
                AmountOff = manual.AmountOff
            };
            eligibleManualPromotions.Add((manual.PromotionId, manual));
        }

        return new PromotionCatalog(definitions, eligibleDiscounts, eligibleManualPromotions);
    }

    private static List<string> EvaluateProductPromotions(Product product, PromotionCatalog catalog)
    {
        if (catalog.EligibleDiscounts.Count == 0 && catalog.EligibleManualPromotions.Count == 0)
        {
            return [];
        }

        var matched = new List<string>();
        DiscountContextLineItem? contextLineItem = null;

        foreach (var (promotionId, discount) in catalog.EligibleDiscounts)
        {
            contextLineItem ??= BuildDiscountContextLineItem(product);
            if (DiscountTargetMatcher.DoesLineItemMatchTargetRules(contextLineItem, discount.TargetRules))
            {
                matched.Add(promotionId);
            }
        }

        foreach (var (promotionId, manual) in catalog.EligibleManualPromotions)
        {
            if (MatchesFeedFilters(product, manual.FilterConfig ?? new ProductFeedFilterConfig()))
            {
                matched.Add(promotionId);
            }
        }

        if (matched.Count == 0)
        {
            return matched;
        }

        return matched
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => catalog.Definitions.TryGetValue(id, out var def) ? def.Priority : int.MaxValue)
            .ThenBy(id => catalog.Definitions.TryGetValue(id, out var def) ? def.EndsAtUtc ?? DateTime.MaxValue : DateTime.MaxValue)
            .ThenBy(id => id)
            .Take(10)
            .ToList();
    }

    private static DiscountContextLineItem BuildDiscountContextLineItem(Product product)
    {
        var root = product.ProductRoot;
        var prioritizedWarehouse = root.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .FirstOrDefault();

        var effectiveUnitPrice = product.GetEffectiveSalePricing().EffectivePrice;
        return new DiscountContextLineItem
        {
            LineItemId = product.Id,
            ProductId = product.Id,
            ProductRootId = root.Id,
            CollectionIds = root.Collections.Select(c => c.Id).ToList(),
            ProductFilterIds = product.Filters.Select(f => f.Id).ToList(),
            ProductTypeId = root.ProductTypeId,
            SupplierId = prioritizedWarehouse?.Warehouse?.SupplierId,
            WarehouseId = prioritizedWarehouse?.WarehouseId,
            Sku = product.Sku ?? string.Empty,
            Quantity = 1,
            UnitPrice = effectiveUnitPrice,
            LineTotal = effectiveUnitPrice,
            IsTaxable = true,
            TaxRate = 0m,
            IsAddon = false,
            ParentLineItemId = null
        };
    }

    private static bool MatchesFeedFilters(Product product, ProductFeedFilterConfig filterConfig)
    {
        var root = product.ProductRoot;

        if (filterConfig.ProductTypeIds.Count > 0 && !filterConfig.ProductTypeIds.Contains(root.ProductTypeId))
        {
            return false;
        }

        if (filterConfig.CollectionIds.Count > 0 && !root.Collections.Any(c => filterConfig.CollectionIds.Contains(c.Id)))
        {
            return false;
        }

        if (filterConfig.WarehouseIds.Count > 0 && !root.ProductRootWarehouses.Any(w => filterConfig.WarehouseIds.Contains(w.WarehouseId)))
        {
            return false;
        }

        if (filterConfig.ExcludeDigitalProducts && root.IsDigitalProduct)
        {
            return false;
        }

        if (filterConfig.ExcludeHiddenFromSearch && root.NoIndex)
        {
            return false;
        }

        if (filterConfig.OnlyOnSale && !ProductFeedValueHelpers.HasValidSale(product))
        {
            return false;
        }

        var effectiveFilterPrice = product.GetEffectiveSalePricing().EffectivePrice;
        if (filterConfig.MinPrice.HasValue && effectiveFilterPrice < filterConfig.MinPrice.Value)
        {
            return false;
        }

        if (filterConfig.MaxPrice.HasValue && effectiveFilterPrice > filterConfig.MaxPrice.Value)
        {
            return false;
        }

        foreach (var group in filterConfig.FilterValueGroups)
        {
            if (group.FilterIds.Count == 0)
            {
                continue;
            }

            var matchesGroup = product.Filters.Any(f =>
                f.ProductFilterGroupId == group.FilterGroupId &&
                group.FilterIds.Contains(f.Id));

            if (!matchesGroup)
            {
                return false;
            }
        }

        return true;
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
}
