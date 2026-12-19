using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Models;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Channel-aware feed output validator and product preview extractor supporting
/// Google Shopping XML (RSS 2.0) and OpenAI Commerce (JSONL, JSON, CSV, TSV).
/// </summary>
internal static class ProductFeedValidator
{
    private static readonly XNamespace GoogleNs = "http://base.google.com/ns/1.0";

    private static readonly HashSet<string> GoogleAvailabilityValues =
        new(["in_stock", "out_of_stock", "preorder", "backorder"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OpenAiAvailabilityValues =
        new(["in_stock", "out_of_stock", "pre_order", "backorder", "unknown"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MetaAvailabilityValues =
        new(["in stock", "out of stock", "preorder", "available for order", "discontinued"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TikTokAvailabilityValues =
        new(["in stock", "out of stock", "preorder"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PinterestAvailabilityValues =
        new(["in stock", "out of stock", "preorder"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedSocialConditions =
        new(["new", "refurbished", "used"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> DisallowedOpenAiBrandPlaceholders =
        new(["n/a", "na", "unknown", "none", "null", "unbranded", "generic", "-"], StringComparer.OrdinalIgnoreCase);

    public static ProductFeedValidationDto Validate(
        ProductFeed feed,
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult,
        List<string> requestedPreviewProductIds,
        int maxIssues)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(productResult.Content ?? string.Empty));
        return ValidateStreamAsync(
            feed,
            stream,
            productResult,
            promotionResult,
            requestedPreviewProductIds,
            maxIssues,
            CancellationToken.None).GetAwaiter().GetResult();
    }

    public static async Task<ProductFeedValidationDto> ValidateStreamAsync(
        ProductFeed feed,
        Stream contentStream,
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult,
        List<string> requestedPreviewProductIds,
        int maxIssues,
        CancellationToken cancellationToken = default)
    {
        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
        var warnings = new List<string>();
        warnings.AddRange(productResult.Warnings);
        if (promotionResult != null)
        {
            warnings.AddRange(promotionResult.Warnings);
        }

        // Build lookup from internal ProductId GUID -> emitted ItemId (supports SKU-based item IDs)
        var emittedIdByProductGuid = productResult.Items
            .Where(x => x.ProductId != Guid.Empty && !string.IsNullOrWhiteSpace(x.ItemId))
            .GroupBy(x => x.ProductId.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ItemId!, StringComparer.OrdinalIgnoreCase);

        var validation = channel == Constants.ProductFeedChannels.OpenAi
            ? await ValidateOpenAiStreamAsync(
                feed,
                format,
                contentStream,
                productResult,
                warnings,
                emittedIdByProductGuid,
                requestedPreviewProductIds,
                maxIssues,
                cancellationToken)
            : ProductFeedChannelCatalog.IsSocialChannel(channel)
                ? ValidateSocialStream(
                    channel,
                    format,
                    contentStream,
                    productResult,
                    warnings,
                    emittedIdByProductGuid,
                    requestedPreviewProductIds,
                    maxIssues,
                    cancellationToken)
                : ValidateGoogleStream(
                    feed,
                    format,
                    contentStream,
                    productResult,
                    promotionResult,
                    warnings,
                    emittedIdByProductGuid,
                    requestedPreviewProductIds,
                    maxIssues,
                    cancellationToken);

        HydrateIssueProductRootIds(validation.Issues, productResult.Items);
        return validation;
    }

    private static void HydrateIssueProductRootIds(
        List<ProductFeedValidationIssueDto> issues,
        List<ProductFeedGeneratedItem> items)
    {
        if (issues.Count == 0 || items.Count == 0)
        {
            return;
        }

        var rootIdByKey = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.ProductRootId == Guid.Empty)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.ItemId))
            {
                rootIdByKey.TryAdd(item.ItemId, item.ProductRootId);
            }

            if (item.ProductId != Guid.Empty)
            {
                rootIdByKey.TryAdd(item.ProductId.ToString(), item.ProductRootId);
            }
        }

        foreach (var issue in issues)
        {
            if (issue.ProductRootId.HasValue || string.IsNullOrWhiteSpace(issue.ProductId))
            {
                continue;
            }

            if (rootIdByKey.TryGetValue(issue.ProductId, out var rootId))
            {
                issue.ProductRootId = rootId;
            }
        }
    }

    private static ProductFeedValidationDto ValidateGoogleStream(
        ProductFeed feed,
        string format,
        Stream contentStream,
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult,
        List<string> warnings,
        Dictionary<string, string> emittedIdByProductGuid,
        List<string> requestedPreviewProductIds,
        int maxIssues,
        CancellationToken cancellationToken)
    {
        var expectedByCountry = GetDefaultIncludeTaxInPrice(feed.CountryCode);
        var actualTaxMode = feed.IncludeTaxInPrice ?? expectedByCountry;
        if (actualTaxMode != expectedByCountry)
        {
            warnings.Add(
                $"Tax mode differs from Google default for {feed.CountryCode}. " +
                $"Expected {(expectedByCountry ? "tax-inclusive" : "tax-exclusive")} " +
                $"but feed is set to {(actualTaxMode ? "tax-inclusive" : "tax-exclusive")}.");
        }

        var autoDiscountConfig = ProductFeedCatalogPipeline.Deserialize(feed.AutoDiscountConfigJson, new ProductFeedAutoDiscountConfig());
        var issues = new List<ProductFeedValidationIssueDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Build small target key set (<= 20 requested preview IDs) so streaming only retains requested preview items.
        var requestedLookupKeys = BuildRequestedLookupKeys(requestedPreviewProductIds, emittedIdByProductGuid);
        var itemsById = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ReadXmlItems(contentStream))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var productId = GetXmlValue(item, "id");
            if (!string.IsNullOrWhiteSpace(productId) &&
                requestedLookupKeys.Contains(productId) &&
                !itemsById.ContainsKey(productId))
            {
                itemsById[productId] = item;
            }

            if (issues.Count >= maxIssues)
            {
                if (itemsById.Count >= requestedLookupKeys.Count)
                {
                    break;
                }

                continue;
            }

            var productName = GetXmlValue(item, "title");

            ValidateXmlRequired(item, "id", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "title", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "description", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "link", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "image_link", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "availability", productId, productName, issues, maxIssues);
            ValidateXmlRequired(item, "price", productId, productName, issues, maxIssues);

            if (!string.IsNullOrWhiteSpace(productId) && !seenIds.Add(productId))
            {
                AddIssue(issues, maxIssues, "error", "duplicate_id", $"Duplicate item id '{productId}' found in feed.", productId, productName, "id");
            }

            if (!string.IsNullOrWhiteSpace(productName) && productName.Length > 150)
            {
                AddIssue(issues, maxIssues, "warning", "title_too_long", $"Title length ({productName.Length}) exceeds Google's 150-character maximum.", productId, productName, "title");
            }

            var description = GetXmlValue(item, "description");
            if (!string.IsNullOrWhiteSpace(description))
            {
                if (description.Length > 5000)
                {
                    AddIssue(issues, maxIssues, "warning", "description_too_long", $"Description length ({description.Length}) exceeds Google's 5,000-character maximum.", productId, productName, "description");
                }

                if (ProductFeedValueHelpers.ContainsHtmlTags(description))
                {
                    AddIssue(issues, maxIssues, "warning", "html_in_description", "Description contains raw HTML tags; Google recommends plain text.", productId, productName, "description");
                }
            }

            var availability = GetXmlValue(item, "availability");
            if (!string.IsNullOrWhiteSpace(availability) && !GoogleAvailabilityValues.Contains(availability))
            {
                AddIssue(issues, maxIssues, "error", "invalid_availability", $"Unsupported availability value '{availability}'.", productId, productName, "availability");
            }

            var price = GetXmlValue(item, "price");
            decimal? parsedPrice = null;
            if (!string.IsNullOrWhiteSpace(price))
            {
                if (!TryParseMoney(price, out var p, out _))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_price_format", $"Price '{price}' does not match '<amount> <ISO currency>' format.", productId, productName, "price");
                }
                else
                {
                    parsedPrice = p;
                }
            }

            var salePrice = GetXmlValue(item, "sale_price");
            if (!string.IsNullOrWhiteSpace(salePrice))
            {
                if (!TryParseMoney(salePrice, out var sp, out _))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_sale_price_format", $"Sale price '{salePrice}' does not match '<amount> <ISO currency>' format.", productId, productName, "sale_price");
                }
                else if (parsedPrice.HasValue && sp >= parsedPrice.Value)
                {
                    AddIssue(issues, maxIssues, "error", "sale_price_not_lower", $"Sale price '{salePrice}' must be lower than regular price '{price}'.", productId, productName, "sale_price");
                }
            }

            ValidateAbsoluteHttpUrl(GetXmlValue(item, "link"), "link", productId, productName, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetXmlValue(item, "image_link"), "image_link", productId, productName, issues, maxIssues);

            var gtin = GetXmlValue(item, "gtin");
            var mpn = GetXmlValue(item, "mpn");
            var brand = GetXmlValue(item, "brand");
            var identifierExists = GetXmlValue(item, "identifier_exists");

            if (!string.IsNullOrWhiteSpace(gtin) && !ProductFeedValueHelpers.IsValidGtin(gtin))
            {
                AddIssue(issues, maxIssues, "warning", "invalid_gtin", $"GTIN '{gtin}' is not a valid 8/12/13/14-digit GS1 barcode with check digit.", productId, productName, "gtin");
            }

            var hasValidIdentifiers = !string.IsNullOrWhiteSpace(gtin) ||
                                      (!string.IsNullOrWhiteSpace(brand) && !string.IsNullOrWhiteSpace(mpn));
            if (!hasValidIdentifiers &&
                !string.Equals(identifierExists, "no", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(identifierExists, "false", StringComparison.OrdinalIgnoreCase))
            {
                AddIssue(
                    issues,
                    maxIssues,
                    "warning",
                    "identifier_exists_expected_no",
                    "identifier_exists should be 'no' when GTIN and Brand+MPN are missing.",
                    productId,
                    productName,
                    "identifier_exists");
            }

            var highlights = item.Elements(GoogleNs + "product_highlight").ToList();
            if (highlights.Count == 1)
            {
                AddIssue(
                    issues,
                    maxIssues,
                    "warning",
                    "product_highlight_too_few",
                    "Google requires at least 2 product_highlight elements when product_highlight is supplied.",
                    productId,
                    productName,
                    "product_highlight");
            }

            if (autoDiscountConfig.IsEnabled)
            {
                var hasCogs = !string.IsNullOrWhiteSpace(GetXmlValue(item, "cost_of_goods_sold"));
                var hasMinPrice = !string.IsNullOrWhiteSpace(GetXmlValue(item, "auto_pricing_min_price"));

                if (!hasCogs)
                {
                    AddIssue(
                        issues,
                        maxIssues,
                        "warning",
                        "missing_cost_of_goods_sold",
                        "Auto discounts enabled but product is missing cost of goods (COGS). Set CostOfGoods on the product to enable automatic pricing.",
                        productId,
                        productName,
                        "cost_of_goods_sold");
                }
                else if (!hasMinPrice)
                {
                    AddIssue(
                        issues,
                        maxIssues,
                        "warning",
                        "cogs_outside_range",
                        "COGS is outside the 5%-95% of price range required by Google for automatic discounts.",
                        productId,
                        productName,
                        "auto_pricing_min_price");
                }
            }
        }

        var previews = new List<ProductFeedValidationProductPreviewDto>();
        var missingRequested = new List<string>();
        foreach (var requestedId in requestedPreviewProductIds)
        {
            var lookupKey = emittedIdByProductGuid.TryGetValue(requestedId, out var mappedItemId)
                ? mappedItemId
                : requestedId;

            if (!itemsById.TryGetValue(lookupKey, out var item) &&
                !itemsById.TryGetValue(requestedId, out item))
            {
                missingRequested.Add(requestedId);
                continue;
            }

            previews.Add(MapXmlProductPreview(requestedId, item));
        }

        return BuildValidationResult(
            Constants.ProductFeedChannels.GoogleShopping,
            format,
            productResult,
            promotionResult?.PromotionCount ?? 0,
            warnings,
            issues,
            previews,
            missingRequested);
    }

    private static async Task<ProductFeedValidationDto> ValidateOpenAiStreamAsync(
        ProductFeed feed,
        string format,
        Stream contentStream,
        ProductFeedGenerationResult productResult,
        List<string> warnings,
        Dictionary<string, string> emittedIdByProductGuid,
        List<string> requestedPreviewProductIds,
        int maxIssues,
        CancellationToken cancellationToken)
    {
        var issues = new List<ProductFeedValidationIssueDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requestedLookupKeys = BuildRequestedLookupKeys(requestedPreviewProductIds, emittedIdByProductGuid);
        var rowsById = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        await foreach (var row in ReadOpenAiRowsAsync(contentStream, format, issues, maxIssues, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var itemId = GetRowString(row, "item_id");
            if (!string.IsNullOrWhiteSpace(itemId) &&
                requestedLookupKeys.Contains(itemId) &&
                !rowsById.ContainsKey(itemId))
            {
                rowsById[itemId] = row;
            }

            if (issues.Count >= maxIssues)
            {
                if (rowsById.Count >= requestedLookupKeys.Count)
                {
                    break;
                }

                continue;
            }

            var title = GetRowString(row, "title");

            // Core 9 required fields
            ValidateRowRequired(row, "item_id", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "title", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "description", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "url", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "brand", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "seller_name", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "image_url", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "availability", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "price", itemId, title, issues, maxIssues);

            // Geo 2 required fields
            ValidateRowRequired(row, "target_countries", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "store_country", itemId, title, issues, maxIssues);

            if (!string.IsNullOrWhiteSpace(itemId) && !seenIds.Add(itemId))
            {
                AddIssue(issues, maxIssues, "error", "duplicate_item_id", $"Duplicate item_id '{itemId}' found in OpenAI feed.", itemId, title, "item_id");
            }

            if (!string.IsNullOrWhiteSpace(title) && title.Length > 150)
            {
                AddIssue(issues, maxIssues, "error", "title_too_long", $"Title length ({title.Length}) exceeds OpenAI's 150-character maximum.", itemId, title, "title");
            }

            var description = GetRowString(row, "description");
            if (!string.IsNullOrWhiteSpace(description))
            {
                if (description.Length > 5000)
                {
                    AddIssue(issues, maxIssues, "error", "description_too_long", $"Description length ({description.Length}) exceeds OpenAI's 5,000-character maximum.", itemId, title, "description");
                }

                if (ProductFeedValueHelpers.ContainsHtmlTags(description))
                {
                    AddIssue(issues, maxIssues, "error", "html_in_description", "OpenAI strictly requires plain-text descriptions with no HTML tags.", itemId, title, "description");
                }
            }

            var brand = GetRowString(row, "brand");
            if (!string.IsNullOrWhiteSpace(brand) && DisallowedOpenAiBrandPlaceholders.Contains(brand.Trim()))
            {
                AddIssue(issues, maxIssues, "error", "invalid_brand_placeholder", $"Brand '{brand}' is a placeholder value rejected by OpenAI.", itemId, title, "brand");
            }

            var availability = GetRowString(row, "availability");
            if (!string.IsNullOrWhiteSpace(availability) && !OpenAiAvailabilityValues.Contains(availability))
            {
                AddIssue(issues, maxIssues, "error", "invalid_availability", $"Unsupported OpenAI availability '{availability}'. Expected in_stock, out_of_stock, pre_order, backorder, or unknown.", itemId, title, "availability");
            }

            var price = GetRowString(row, "price");
            decimal? parsedPrice = null;
            if (!string.IsNullOrWhiteSpace(price))
            {
                if (!TryParseMoney(price, out var p, out _))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_price_format", $"Price '{price}' does not match '<amount> <ISO currency>' format.", itemId, title, "price");
                }
                else
                {
                    parsedPrice = p;
                }
            }

            var salePrice = GetRowString(row, "sale_price");
            if (!string.IsNullOrWhiteSpace(salePrice))
            {
                if (!TryParseMoney(salePrice, out var sp, out _))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_sale_price_format", $"Sale price '{salePrice}' does not match '<amount> <ISO currency>' format.", itemId, title, "sale_price");
                }
                else if (parsedPrice.HasValue && sp >= parsedPrice.Value)
                {
                    AddIssue(issues, maxIssues, "error", "sale_price_not_lower", $"Sale price '{salePrice}' must be lower than regular price '{price}'.", itemId, title, "sale_price");
                }
            }

            ValidateAbsoluteHttpUrl(GetRowString(row, "url"), "url", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "image_url"), "image_url", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "seller_url"), "seller_url", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "seller_privacy_policy"), "seller_privacy_policy", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "seller_tos"), "seller_tos", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "return_policy"), "return_policy", itemId, title, issues, maxIssues);

            var gtin = GetRowString(row, "gtin");
            if (!string.IsNullOrWhiteSpace(gtin) && !ProductFeedValueHelpers.IsValidGtin(gtin))
            {
                AddIssue(issues, maxIssues, "warning", "invalid_gtin", $"GTIN '{gtin}' is not a valid 8/12/13/14-digit GS1 barcode with check digit.", itemId, title, "gtin");
            }

            // Conditional variant rules
            var groupId = GetRowString(row, "group_id");
            if (!string.IsNullOrWhiteSpace(groupId) && string.Equals(groupId, itemId, StringComparison.OrdinalIgnoreCase))
            {
                AddIssue(issues, maxIssues, "error", "group_id_equals_item_id", "OpenAI requires group_id to be distinct from item_id.", itemId, title, "group_id");
            }

            var hasVariations = string.Equals(GetRowString(row, "listing_has_variations"), "true", StringComparison.OrdinalIgnoreCase);
            if (hasVariations)
            {
                if (string.IsNullOrWhiteSpace(groupId))
                {
                    AddIssue(issues, maxIssues, "error", "missing_group_id", "Variant rows with listing_has_variations=true must include group_id.", itemId, title, "group_id");
                }

                var variantDict = GetRowString(row, "variant_dict");
                if (string.IsNullOrWhiteSpace(variantDict))
                {
                    AddIssue(issues, maxIssues, "warning", "missing_variant_dict", "Variant rows should include variant_dict mapping option names to values.", itemId, title, "variant_dict");
                }
                else if (!IsValidJsonObject(variantDict))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_variant_dict", "variant_dict must be a valid JSON object.", itemId, title, "variant_dict");
                }
            }

            // Checkout eligibility dependencies
            var eligibleCheckout = string.Equals(GetRowString(row, "is_eligible_checkout"), "true", StringComparison.OrdinalIgnoreCase);
            if (eligibleCheckout)
            {
                var eligibleSearch = !string.Equals(GetRowString(row, "is_eligible_search"), "false", StringComparison.OrdinalIgnoreCase);
                if (!eligibleSearch)
                {
                    AddIssue(issues, maxIssues, "error", "checkout_requires_search", "is_eligible_checkout=true requires is_eligible_search=true.", itemId, title, "is_eligible_checkout");
                }

                if (string.IsNullOrWhiteSpace(GetRowString(row, "seller_privacy_policy")))
                {
                    AddIssue(issues, maxIssues, "error", "checkout_requires_privacy_policy", "is_eligible_checkout=true requires seller_privacy_policy URL.", itemId, title, "seller_privacy_policy");
                }

                if (string.IsNullOrWhiteSpace(GetRowString(row, "seller_tos")))
                {
                    AddIssue(issues, maxIssues, "error", "checkout_requires_tos", "is_eligible_checkout=true requires seller_tos URL.", itemId, title, "seller_tos");
                }
            }

            var adsMetadata = GetRowString(row, "ads_metadata");
            if (!string.IsNullOrWhiteSpace(adsMetadata) && !IsValidJsonObject(adsMetadata))
            {
                AddIssue(issues, maxIssues, "error", "invalid_ads_metadata", "ads_metadata must be a valid JSON object.", itemId, title, "ads_metadata");
            }
        }

        var previews = new List<ProductFeedValidationProductPreviewDto>();
        var missingRequested = new List<string>();
        foreach (var requestedId in requestedPreviewProductIds)
        {
            var lookupKey = emittedIdByProductGuid.TryGetValue(requestedId, out var mappedItemId)
                ? mappedItemId
                : requestedId;

            if (!rowsById.TryGetValue(lookupKey, out var row) &&
                !rowsById.TryGetValue(requestedId, out row))
            {
                missingRequested.Add(requestedId);
                continue;
            }

            previews.Add(MapOpenAiProductPreview(requestedId, row));
        }

        return BuildValidationResult(
            Constants.ProductFeedChannels.OpenAi,
            format,
            productResult,
            promotionCount: 0,
            warnings,
            issues,
            previews,
            missingRequested);
    }

    private static ProductFeedValidationDto ValidateSocialStream(
        string channel,
        string format,
        Stream contentStream,
        ProductFeedGenerationResult productResult,
        List<string> warnings,
        Dictionary<string, string> emittedIdByProductGuid,
        List<string> requestedPreviewProductIds,
        int maxIssues,
        CancellationToken cancellationToken)
    {
        var issues = new List<ProductFeedValidationIssueDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requestedLookupKeys = BuildRequestedLookupKeys(requestedPreviewProductIds, emittedIdByProductGuid);
        var rowsById = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        var idField = SocialProductFeedGenerator.GetIdentifierFieldName(channel, format);
        var allowedAvailability = channel switch
        {
            Constants.ProductFeedChannels.Meta => MetaAvailabilityValues,
            Constants.ProductFeedChannels.TikTok => TikTokAvailabilityValues,
            _ => PinterestAvailabilityValues
        };
        var maxTitleLength = channel == Constants.ProductFeedChannels.Meta ? 200 : 500;
        var maxDescriptionLength = channel == Constants.ProductFeedChannels.Meta ? 9999 : 10000;
        var channelLabel = ProductFeedChannelCatalog.GetChannel(channel)?.DisplayName ?? channel;

        IEnumerable<Dictionary<string, string>> rows = format == Constants.ProductFeedFormats.Xml
            ? ReadXmlItems(contentStream).Select(ExtractXmlItemRow)
            : ReadDelimitedRows(contentStream, format == Constants.ProductFeedFormats.Tsv ? '\t' : ',');

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var itemId = GetRowString(row, idField);
            if (!string.IsNullOrWhiteSpace(itemId) &&
                requestedLookupKeys.Contains(itemId) &&
                !rowsById.ContainsKey(itemId))
            {
                rowsById[itemId] = row;
            }

            if (issues.Count >= maxIssues)
            {
                if (rowsById.Count >= requestedLookupKeys.Count)
                {
                    break;
                }

                continue;
            }

            var title = GetRowString(row, "title");

            // Channel-specific required fields
            ValidateRowRequired(row, idField, itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "title", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "description", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "link", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "image_link", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "availability", itemId, title, issues, maxIssues);
            ValidateRowRequired(row, "price", itemId, title, issues, maxIssues);

            if (channel is Constants.ProductFeedChannels.Meta or Constants.ProductFeedChannels.TikTok)
            {
                ValidateRowRequired(row, "condition", itemId, title, issues, maxIssues);
            }

            if (channel == Constants.ProductFeedChannels.TikTok)
            {
                ValidateRowRequired(row, "brand", itemId, title, issues, maxIssues);
            }

            if (!string.IsNullOrWhiteSpace(itemId) && !seenIds.Add(itemId))
            {
                AddIssue(issues, maxIssues, "error", "duplicate_id", $"Duplicate {idField} '{itemId}' found in {channelLabel} feed.", itemId, title, idField);
            }

            if (!string.IsNullOrWhiteSpace(title) && title.Length > maxTitleLength)
            {
                AddIssue(issues, maxIssues, "warning", "title_too_long", $"Title length ({title.Length}) exceeds {channelLabel}'s {maxTitleLength}-character maximum.", itemId, title, "title");
            }

            var description = GetRowString(row, "description");
            if (!string.IsNullOrWhiteSpace(description))
            {
                if (description.Length > maxDescriptionLength)
                {
                    AddIssue(issues, maxIssues, "warning", "description_too_long", $"Description length ({description.Length}) exceeds {channelLabel}'s {maxDescriptionLength}-character maximum.", itemId, title, "description");
                }

                if (ProductFeedValueHelpers.ContainsHtmlTags(description))
                {
                    AddIssue(issues, maxIssues, "error", "html_in_description", $"{channelLabel} requires plain-text descriptions without HTML tags.", itemId, title, "description");
                }
            }

            var availability = GetRowString(row, "availability");
            if (!string.IsNullOrWhiteSpace(availability) && !allowedAvailability.Contains(availability))
            {
                AddIssue(
                    issues,
                    maxIssues,
                    "error",
                    "invalid_availability",
                    $"Unsupported {channelLabel} availability '{availability}'. Expected one of: {string.Join(", ", allowedAvailability)}.",
                    itemId,
                    title,
                    "availability");
            }

            var condition = GetRowString(row, "condition");
            if (!string.IsNullOrWhiteSpace(condition) && !AllowedSocialConditions.Contains(condition))
            {
                AddIssue(issues, maxIssues, "error", "invalid_condition", $"Unsupported condition '{condition}'. Expected new, refurbished, or used.", itemId, title, "condition");
            }

            var price = GetRowString(row, "price");
            decimal? parsedPrice = null;
            string? parsedPriceCurrency = null;
            if (!string.IsNullOrWhiteSpace(price))
            {
                if (!TryParseMoney(price, out var p, out var priceCurrency))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_price_format", $"Price '{price}' does not match '<amount> <ISO currency>' format.", itemId, title, "price");
                }
                else
                {
                    parsedPrice = p;
                    parsedPriceCurrency = priceCurrency;
                    if (channel == Constants.ProductFeedChannels.Pinterest && p <= 0m)
                    {
                        AddIssue(issues, maxIssues, "error", "invalid_price_zero", "Pinterest Catalog requires price to be greater than zero.", itemId, title, "price");
                    }
                }
            }

            var salePrice = GetRowString(row, "sale_price");
            if (!string.IsNullOrWhiteSpace(salePrice))
            {
                if (!TryParseMoney(salePrice, out var sp, out var salePriceCurrency))
                {
                    AddIssue(issues, maxIssues, "error", "invalid_sale_price_format", $"Sale price '{salePrice}' does not match '<amount> <ISO currency>' format.", itemId, title, "sale_price");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(parsedPriceCurrency) &&
                        !string.IsNullOrWhiteSpace(salePriceCurrency) &&
                        !string.Equals(parsedPriceCurrency, salePriceCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        AddIssue(issues, maxIssues, "error", "sale_price_currency_mismatch", $"Sale price currency '{salePriceCurrency}' must match regular price currency '{parsedPriceCurrency}'.", itemId, title, "sale_price");
                    }
                    else if (parsedPrice.HasValue && sp >= parsedPrice.Value)
                    {
                        AddIssue(issues, maxIssues, "error", "sale_price_not_lower", $"Sale price '{salePrice}' must be lower than regular price '{price}'.", itemId, title, "sale_price");
                    }
                }
            }

            var saleEffectiveDate = GetRowString(row, "sale_price_effective_date");
            if (!string.IsNullOrWhiteSpace(saleEffectiveDate) && !IsValidIso8601Interval(saleEffectiveDate))
            {
                AddIssue(issues, maxIssues, "error", "invalid_sale_price_effective_date", $"Sale price effective date '{saleEffectiveDate}' must be a valid ISO 8601 'start/end' range with start earlier than end.", itemId, title, "sale_price_effective_date");
            }

            ValidateAbsoluteHttpUrl(GetRowString(row, "link"), "link", itemId, title, issues, maxIssues);
            ValidateAbsoluteHttpUrl(GetRowString(row, "image_link"), "image_link", itemId, title, issues, maxIssues);

            var brand = GetRowString(row, "brand");
            var gtin = GetRowString(row, "gtin");
            var mpn = GetRowString(row, "mpn");

            if (channel == Constants.ProductFeedChannels.Meta &&
                string.IsNullOrWhiteSpace(brand) &&
                string.IsNullOrWhiteSpace(gtin) &&
                string.IsNullOrWhiteSpace(mpn))
            {
                AddIssue(issues, maxIssues, "warning", "missing_brand_or_identifier", "Meta recommends supplying brand, gtin, or mpn on every item.", itemId, title, "brand");
            }

            if (!string.IsNullOrWhiteSpace(gtin) && !ProductFeedValueHelpers.IsValidGtin(gtin))
            {
                AddIssue(issues, maxIssues, "warning", "invalid_gtin", $"GTIN '{gtin}' is not a valid 8/12/13/14-digit GS1 barcode with check digit.", itemId, title, "gtin");
            }
        }

        var previews = new List<ProductFeedValidationProductPreviewDto>();
        var missingRequested = new List<string>();
        foreach (var requestedId in requestedPreviewProductIds)
        {
            var lookupKey = emittedIdByProductGuid.TryGetValue(requestedId, out var mappedItemId)
                ? mappedItemId
                : requestedId;

            if (!rowsById.TryGetValue(lookupKey, out var row) &&
                !rowsById.TryGetValue(requestedId, out row))
            {
                missingRequested.Add(requestedId);
                continue;
            }

            previews.Add(MapSocialProductPreview(requestedId, row));
        }

        return BuildValidationResult(
            channel,
            format,
            productResult,
            promotionCount: 0,
            warnings,
            issues,
            previews,
            missingRequested);
    }

    private static Dictionary<string, string> ExtractXmlItemRow(XElement item)
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in item.Elements())
        {
            var key = element.Name.LocalName;
            var value = element.HasElements
                ? string.Join(", ", element.Elements().Select(sub => $"{sub.Name.LocalName}: {sub.Value.Trim()}"))
                : element.Value.Trim();

            if (row.TryGetValue(key, out var existing) && !string.IsNullOrWhiteSpace(existing))
            {
                row[key] = $"{existing},{value}";
            }
            else
            {
                row[key] = value;
            }
        }

        return row;
    }

    private static ProductFeedValidationProductPreviewDto MapSocialProductPreview(
        string productId,
        Dictionary<string, string> row)
    {
        var fields = row
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value))
            .Select(kvp => new ProductFeedValidationPreviewFieldDto
            {
                Field = kvp.Key,
                Value = kvp.Value.Trim()
            })
            .ToList();

        return new ProductFeedValidationProductPreviewDto
        {
            ProductId = productId,
            ProductName = GetRowString(row, "title"),
            Title = GetRowString(row, "title"),
            Price = GetRowString(row, "price"),
            Availability = GetRowString(row, "availability"),
            Link = GetRowString(row, "link"),
            ImageLink = GetRowString(row, "image_link"),
            Brand = GetRowString(row, "brand"),
            Gtin = GetRowString(row, "gtin"),
            Mpn = GetRowString(row, "mpn"),
            ShippingLabel = GetRowString(row, "shipping_label") ?? GetRowString(row, "shipping"),
            Fields = fields
        };
    }

    private static HashSet<string> BuildRequestedLookupKeys(
        List<string> requestedPreviewProductIds,
        Dictionary<string, string> emittedIdByProductGuid)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var requestedId in requestedPreviewProductIds)
        {
            keys.Add(requestedId);
            if (emittedIdByProductGuid.TryGetValue(requestedId, out var mappedItemId) &&
                !string.IsNullOrWhiteSpace(mappedItemId))
            {
                keys.Add(mappedItemId);
            }
        }

        return keys;
    }

    private static ProductFeedValidationDto BuildValidationResult(
        string channel,
        string format,
        ProductFeedGenerationResult productResult,
        int promotionCount,
        List<string> warnings,
        List<ProductFeedValidationIssueDto> issues,
        List<ProductFeedValidationProductPreviewDto> previews,
        List<string> missingRequested)
    {
        var warningIssueCount = issues.Count(x => string.Equals(x.Severity, "warning", StringComparison.OrdinalIgnoreCase));
        var errorIssueCount = issues.Count(x => string.Equals(x.Severity, "error", StringComparison.OrdinalIgnoreCase));

        return new ProductFeedValidationDto
        {
            Channel = channel,
            Format = format,
            ProductItemCount = productResult.ItemCount,
            PromotionCount = promotionCount,
            WarningCount = warnings.Count + warningIssueCount,
            ErrorCount = errorIssueCount,
            Warnings = warnings,
            Issues = issues,
            SampleProductIds = productResult.Items
                .Take(25)
                .Select(x => x.ProductId.ToString())
                .ToList(),
            ProductPreviews = previews,
            MissingRequestedProductIds = missingRequested
        };
    }

    private static async IAsyncEnumerable<Dictionary<string, string>> ReadOpenAiRowsAsync(
        Stream contentStream,
        string format,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (contentStream.CanSeek && contentStream.Length == 0)
        {
            yield break;
        }

        if (format == Constants.ProductFeedFormats.Json)
        {
            await foreach (var row in ReadJsonArrayRowsAsync(contentStream, issues, maxIssues, cancellationToken))
            {
                yield return row;
            }

            yield break;
        }

        if (format == Constants.ProductFeedFormats.Jsonl)
        {
            using var reader = new StreamReader(contentStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
            var lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                Dictionary<string, string>? parsedRow = null;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        AddIssue(issues, maxIssues, "error", "invalid_jsonl_line", $"JSONL line {lineNumber} is not a JSON object.");
                        continue;
                    }

                    parsedRow = ExtractJsonObjectRow(doc.RootElement);
                }
                catch (JsonException ex)
                {
                    AddIssue(issues, maxIssues, "error", "invalid_jsonl_line", $"JSONL line {lineNumber} failed to parse: {ex.Message}");
                }

                if (parsedRow != null)
                {
                    yield return parsedRow;
                }
            }

            yield break;
        }

        var delimiter = format == Constants.ProductFeedFormats.Tsv ? '\t' : ',';
        foreach (var row in ReadDelimitedRows(contentStream, delimiter))
        {
            yield return row;
        }
    }

    private static async IAsyncEnumerable<Dictionary<string, string>> ReadJsonArrayRowsAsync(
        Stream contentStream,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Peek first non-whitespace byte (skipping optional UTF-8 BOM) so non-array roots report invalid_json_root.
        var startPosition = contentStream.CanSeek ? contentStream.Position : 0;
        var firstNonWhitespace = ReadFirstNonWhitespaceByte(contentStream);
        if (!firstNonWhitespace.HasValue)
        {
            yield break;
        }

        if (contentStream.CanSeek)
        {
            contentStream.Position = startPosition;
        }

        if (firstNonWhitespace.Value != (byte)'[')
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(contentStream, cancellationToken: cancellationToken);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    AddIssue(issues, maxIssues, "error", "invalid_json_root", "OpenAI JSON feed root must be a JSON array.");
                }
            }
            catch (JsonException ex)
            {
                AddIssue(issues, maxIssues, "error", "invalid_json", $"Invalid JSON payload: {ex.Message}");
            }

            yield break;
        }

        await using var enumerator = JsonSerializer
            .DeserializeAsyncEnumerable<JsonElement>(contentStream, cancellationToken: cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            bool moved;
            try
            {
                moved = await enumerator.MoveNextAsync();
            }
            catch (JsonException ex)
            {
                AddIssue(issues, maxIssues, "error", "invalid_json", $"Invalid JSON payload: {ex.Message}");
                yield break;
            }

            if (!moved)
            {
                yield break;
            }

            var element = enumerator.Current;
            if (element.ValueKind == JsonValueKind.Object)
            {
                yield return ExtractJsonObjectRow(element);
            }
        }
    }

    private static byte? ReadFirstNonWhitespaceByte(Stream stream)
    {
        var skippedBom = false;
        while (true)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                return null;
            }

            if (!skippedBom && b == 0xEF)
            {
                skippedBom = true;
                var b2 = stream.ReadByte();
                var b3 = stream.ReadByte();
                if (b2 == 0xBB && b3 == 0xBF)
                {
                    continue;
                }

                return (byte)b;
            }

            skippedBom = true;
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return (byte)b;
        }
    }

    private static Dictionary<string, string> ExtractJsonObjectRow(JsonElement obj)
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.EnumerateObject())
        {
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => prop.Value.GetRawText()
            };

            row[prop.Name] = value;
        }

        return row;
    }

    private static IEnumerable<Dictionary<string, string>> ReadDelimitedRows(Stream contentStream, char delimiter)
    {
        var rawRecords = delimiter == '\t'
            ? ReadTsvRecords(contentStream)
            : ReadCsvRecords(contentStream);

        List<string>? headers = null;
        foreach (var record in rawRecords)
        {
            if (headers == null)
            {
                headers = record;
                continue;
            }

            if (record.Count == 0 || (record.Count == 1 && string.IsNullOrWhiteSpace(record[0])))
            {
                continue;
            }

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var col = 0; col < headers.Count && col < record.Count; col++)
            {
                var header = headers[col].Trim();
                if (!string.IsNullOrEmpty(header))
                {
                    dict[header] = record[col];
                }
            }

            yield return dict;
        }
    }

    private static IEnumerable<List<string>> ReadTsvRecords(Stream contentStream)
    {
        using var reader = new StreamReader(contentStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            yield return line.Split('\t').ToList();
        }
    }

    private static IEnumerable<List<string>> ReadCsvRecords(Stream contentStream)
    {
        using var reader = new StreamReader(contentStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        var currentRow = new List<string>();
        var currentCell = new StringBuilder();
        var inQuotes = false;

        int rawChar;
        while ((rawChar = reader.Read()) >= 0)
        {
            var ch = (char)rawChar;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        currentCell.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    currentCell.Append(ch);
                }
            }
            else
            {
                if (ch == '"')
                {
                    inQuotes = true;
                }
                else if (ch == ',')
                {
                    currentRow.Add(currentCell.ToString());
                    currentCell.Clear();
                }
                else if (ch == '\r')
                {
                    if (reader.Peek() == '\n')
                    {
                        reader.Read();
                    }

                    currentRow.Add(currentCell.ToString());
                    currentCell.Clear();
                    yield return currentRow;
                    currentRow = [];
                }
                else if (ch == '\n')
                {
                    currentRow.Add(currentCell.ToString());
                    currentCell.Clear();
                    yield return currentRow;
                    currentRow = [];
                }
                else
                {
                    currentCell.Append(ch);
                }
            }
        }

        if (currentCell.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentCell.ToString());
            yield return currentRow;
        }
    }

    private static IEnumerable<XElement> ReadXmlItems(Stream xmlStream)
    {
        if (xmlStream.CanSeek && xmlStream.Length == 0)
        {
            yield break;
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            CloseInput = false
        };

        XmlReader? reader = null;
        try
        {
            reader = XmlReader.Create(xmlStream, settings);
        }
        catch (Exception)
        {
            yield break;
        }

        using (reader)
        {
            bool moved;
            try
            {
                moved = reader.MoveToContent() != XmlNodeType.None;
            }
            catch (Exception)
            {
                yield break;
            }

            while (moved)
            {
                if (reader.NodeType == XmlNodeType.Element &&
                    string.Equals(reader.LocalName, "item", StringComparison.Ordinal))
                {
                    XElement? element;
                    try
                    {
                        element = XNode.ReadFrom(reader) as XElement;
                    }
                    catch (Exception)
                    {
                        yield break;
                    }

                    if (element != null)
                    {
                        yield return element;
                    }

                    // XNode.ReadFrom advances the reader past </item> onto the next node (including adjacent <item> in minified XML).
                    moved = !reader.EOF;
                    continue;
                }

                try
                {
                    moved = reader.Read();
                }
                catch (Exception)
                {
                    yield break;
                }
            }
        }
    }

    private static string? GetXmlValue(XElement item, string name) =>
        item.Element(GoogleNs + name)?.Value?.Trim();

    private static string? GetRowString(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val.Trim() : null;

    private static void ValidateXmlRequired(
        XElement item,
        string field,
        string? productId,
        string? productName,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        if (!string.IsNullOrWhiteSpace(GetXmlValue(item, field)))
        {
            return;
        }

        AddIssue(issues, maxIssues, "error", "missing_required_field", $"Required field '{field}' is missing.", productId, productName, field);
    }

    private static void ValidateRowRequired(
        Dictionary<string, string> row,
        string field,
        string? productId,
        string? productName,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        if (!string.IsNullOrWhiteSpace(GetRowString(row, field)))
        {
            return;
        }

        AddIssue(issues, maxIssues, "error", "missing_required_field", $"Required field '{field}' is missing.", productId, productName, field);
    }

    private static void ValidateAbsoluteHttpUrl(
        string? value,
        string field,
        string? productId,
        string? productName,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AddIssue(issues, maxIssues, "error", "invalid_url", $"Field '{field}' must be an absolute http/https URL.", productId, productName, field);
    }

    private static bool TryParseMoney(string value, out decimal amount, out string currency)
    {
        amount = 0m;
        currency = string.Empty;

        var parts = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        if (!decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
        {
            return false;
        }

        if (parts[1].Length != 3 || parts[1].Any(c => !char.IsLetter(c)))
        {
            return false;
        }

        if (!string.Equals(parts[1], parts[1].ToUpperInvariant(), StringComparison.Ordinal))
        {
            return false;
        }

        currency = parts[1];
        return true;
    }

    private static bool IsValidJsonObject(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool GetDefaultIncludeTaxInPrice(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return true;
        }

        return countryCode.Trim().ToUpperInvariant() is not ("US" or "CA");
    }

    private static ProductFeedValidationProductPreviewDto MapXmlProductPreview(string productId, XElement item)
    {
        var fields = new List<ProductFeedValidationPreviewFieldDto>();
        foreach (var element in item.Elements())
        {
            var value = element.HasElements
                ? string.Join(", ", element.Elements().Select(sub => $"{sub.Name.LocalName}: {sub.Value.Trim()}"))
                : element.Value.Trim();

            fields.Add(new ProductFeedValidationPreviewFieldDto
            {
                Field = element.Name.LocalName,
                Value = value
            });
        }

        return new ProductFeedValidationProductPreviewDto
        {
            ProductId = productId,
            ProductName = GetXmlValue(item, "title"),
            Title = GetXmlValue(item, "title"),
            Price = GetXmlValue(item, "price"),
            Availability = GetXmlValue(item, "availability"),
            Link = GetXmlValue(item, "link"),
            ImageLink = GetXmlValue(item, "image_link"),
            Brand = GetXmlValue(item, "brand"),
            Gtin = GetXmlValue(item, "gtin"),
            Mpn = GetXmlValue(item, "mpn"),
            IdentifierExists = GetXmlValue(item, "identifier_exists"),
            ShippingLabel = GetXmlValue(item, "shipping_label"),
            CostOfGoodsSold = GetXmlValue(item, "cost_of_goods_sold"),
            AutoPricingMinPrice = GetXmlValue(item, "auto_pricing_min_price"),
            Fields = fields
        };
    }

    private static ProductFeedValidationProductPreviewDto MapOpenAiProductPreview(
        string productId,
        Dictionary<string, string> row)
    {
        var fields = row
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value))
            .Select(kvp => new ProductFeedValidationPreviewFieldDto
            {
                Field = kvp.Key,
                Value = kvp.Value.Trim()
            })
            .ToList();

        return new ProductFeedValidationProductPreviewDto
        {
            ProductId = productId,
            ProductName = GetRowString(row, "title"),
            Title = GetRowString(row, "title"),
            Price = GetRowString(row, "price"),
            Availability = GetRowString(row, "availability"),
            Link = GetRowString(row, "url"),
            ImageLink = GetRowString(row, "image_url"),
            Brand = GetRowString(row, "brand"),
            Gtin = GetRowString(row, "gtin"),
            Mpn = GetRowString(row, "mpn"),
            ShippingLabel = GetRowString(row, "shipping") ?? GetRowString(row, "shipping_price"),
            Fields = fields
        };
    }

    private static void AddIssue(
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues,
        string severity,
        string code,
        string message,
        string? productId = null,
        string? productName = null,
        string? field = null)
    {
        if (issues.Count >= maxIssues)
        {
            return;
        }

        issues.Add(new ProductFeedValidationIssueDto
        {
            Severity = severity,
            Code = code,
            Message = message,
            ProductId = productId,
            ProductName = productName,
            Field = field
        });
    }

    private static bool IsValidIso8601Interval(string value)
    {
        var parts = value.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start) ||
            !DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end))
        {
            return false;
        }

        return start < end;
    }
}
