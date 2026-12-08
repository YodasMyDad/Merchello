using System.Globalization;
using System.Text;
using System.Text.Json;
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

    private static readonly HashSet<string> DisallowedOpenAiBrandPlaceholders =
        new(["n/a", "na", "unknown", "none", "null", "unbranded", "generic", "-"], StringComparer.OrdinalIgnoreCase);

    public static ProductFeedValidationDto Validate(
        ProductFeed feed,
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult,
        List<string> requestedPreviewProductIds,
        int maxIssues)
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
            ? ValidateOpenAi(
                feed,
                format,
                productResult,
                warnings,
                emittedIdByProductGuid,
                requestedPreviewProductIds,
                maxIssues)
            : ValidateGoogle(
                feed,
                format,
                productResult,
                promotionResult,
                warnings,
                emittedIdByProductGuid,
                requestedPreviewProductIds,
                maxIssues);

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

    private static ProductFeedValidationDto ValidateGoogle(
        ProductFeed feed,
        string format,
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult,
        List<string> warnings,
        Dictionary<string, string> emittedIdByProductGuid,
        List<string> requestedPreviewProductIds,
        int maxIssues)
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
        var items = ParseXmlItems(productResult.Content);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (issues.Count >= maxIssues)
            {
                break;
            }

            var productId = GetXmlValue(item, "id");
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

        var itemsById = items
            .Select(item => new { Item = item, Id = GetXmlValue(item, "id") })
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .GroupBy(x => x.Id!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().Item, StringComparer.OrdinalIgnoreCase);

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

    private static ProductFeedValidationDto ValidateOpenAi(
        ProductFeed feed,
        string format,
        ProductFeedGenerationResult productResult,
        List<string> warnings,
        Dictionary<string, string> emittedIdByProductGuid,
        List<string> requestedPreviewProductIds,
        int maxIssues)
    {
        var issues = new List<ProductFeedValidationIssueDto>();
        var parsedRows = ParseOpenAiRows(productResult.Content, format, issues, maxIssues);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in parsedRows)
        {
            if (issues.Count >= maxIssues)
            {
                break;
            }

            var itemId = GetRowString(row, "item_id");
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

        var rowsById = parsedRows
            .Select(row => new { Row = row, Id = GetRowString(row, "item_id") })
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .GroupBy(x => x.Id!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().Row, StringComparer.OrdinalIgnoreCase);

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

    private static List<Dictionary<string, string>> ParseOpenAiRows(
        string content,
        string format,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        if (format == Constants.ProductFeedFormats.Json)
        {
            return ParseJsonArrayRows(content, issues, maxIssues);
        }

        if (format == Constants.ProductFeedFormats.Jsonl)
        {
            return ParseJsonlRows(content, issues, maxIssues);
        }

        var delimiter = format == Constants.ProductFeedFormats.Tsv ? '\t' : ',';
        return ParseDelimitedRows(content, delimiter);
    }

    private static List<Dictionary<string, string>> ParseJsonArrayRows(
        string content,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        var rows = new List<Dictionary<string, string>>();
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                AddIssue(issues, maxIssues, "error", "invalid_json_root", "OpenAI JSON feed root must be a JSON array.");
                return rows;
            }

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    rows.Add(ExtractJsonObjectRow(element));
                }
            }
        }
        catch (JsonException ex)
        {
            AddIssue(issues, maxIssues, "error", "invalid_json", $"Invalid JSON payload: {ex.Message}");
        }

        return rows;
    }

    private static List<Dictionary<string, string>> ParseJsonlRows(
        string content,
        List<ProductFeedValidationIssueDto> issues,
        int maxIssues)
    {
        var rows = new List<Dictionary<string, string>>();
        var lineNumber = 0;
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    AddIssue(issues, maxIssues, "error", "invalid_jsonl_line", $"JSONL line {lineNumber} is not a JSON object.");
                    continue;
                }

                rows.Add(ExtractJsonObjectRow(doc.RootElement));
            }
            catch (JsonException ex)
            {
                AddIssue(issues, maxIssues, "error", "invalid_jsonl_line", $"JSONL line {lineNumber} failed to parse: {ex.Message}");
            }
        }

        return rows;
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

    private static List<Dictionary<string, string>> ParseDelimitedRows(string content, char delimiter)
    {
        var rawRecords = delimiter == '\t'
            ? ParseTsvRecords(content)
            : ParseCsvRecords(content);

        if (rawRecords.Count < 2)
        {
            return [];
        }

        var headers = rawRecords[0];
        var rows = new List<Dictionary<string, string>>(rawRecords.Count - 1);

        for (var i = 1; i < rawRecords.Count; i++)
        {
            var record = rawRecords[i];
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

            rows.Add(dict);
        }

        return rows;
    }

    private static List<List<string>> ParseTsvRecords(string content)
    {
        var records = new List<List<string>>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            records.Add(line.Split('\t').ToList());
        }

        return records;
    }

    private static List<List<string>> ParseCsvRecords(string content)
    {
        var records = new List<List<string>>();
        var currentRow = new List<string>();
        var currentCell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        currentCell.Append('"');
                        i++;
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
                    if (i + 1 < content.Length && content[i + 1] == '\n')
                    {
                        i++;
                    }

                    currentRow.Add(currentCell.ToString());
                    currentCell.Clear();
                    records.Add(currentRow);
                    currentRow = [];
                }
                else if (ch == '\n')
                {
                    currentRow.Add(currentCell.ToString());
                    currentCell.Clear();
                    records.Add(currentRow);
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
            records.Add(currentRow);
        }

        return records;
    }

    private static List<XElement> ParseXmlItems(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return [];
        }

        try
        {
            var document = XDocument.Parse(xml);
            return document.Descendants("item").ToList();
        }
        catch (Exception)
        {
            return [];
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
}
