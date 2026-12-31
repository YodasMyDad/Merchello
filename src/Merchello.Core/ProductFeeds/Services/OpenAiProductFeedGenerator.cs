using System.Globalization;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Streaming OpenAI Agentic Commerce / ChatGPT Shopping product feed generator supporting
/// JSONL (recommended), JSON array, CSV, and TSV outputs conforming to OpenAI's 2026 Product Feed Specification.
/// </summary>
public class OpenAiProductFeedGenerator(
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
    ILogger<OpenAiProductFeedGenerator> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxProviderManager? taxProviderManager = null,
    IPriceResolutionService? priceResolutionService = null,
    IMarketService? marketService = null) : IOpenAiProductFeedGenerator
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    private static readonly HashSet<string> BooleanFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "listing_has_variations",
        "is_eligible_search",
        "is_eligible_checkout",
        "is_ads_eligible",
        "accepts_returns"
    };

    private static readonly HashSet<string> IntegerFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "inventory_quantity",
        "return_deadline_in_days",
        "review_count",
        "age_restriction"
    };

    private static readonly HashSet<string> DecimalFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "weight",
        "star_rating"
    };

    private static readonly HashSet<string> StringArrayFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "target_countries",
        "additional_image_urls",
        "product_highlights"
    };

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
        result.Content = Utf8NoBom.GetString(buffer.ToArray());
        return result;
    }

    public async Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        logger.LogDebug("Generating OpenAI product feed for {FeedId} ({FeedSlug}, format: {Format})", feed.Id, feed.Slug, feed.Format);

        var run = await _pipeline.PrepareRunAsync(feed, warnings, cancellationToken);
        var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(Constants.ProductFeedChannels.OpenAi, run.Format);
        var openAi = run.Options.OpenAi;

        var sellerName = ProductFeedCatalogPipeline.FirstNonEmpty(openAi.SellerName, run.StoreName) ?? "Merchello";
        var sellerUrl = ProductFeedCatalogPipeline.ToAbsoluteUrl(run.BaseUrl, ProductFeedCatalogPipeline.FirstNonEmpty(openAi.SellerUrl, run.BaseUrl));
        var sellerPrivacyPolicy = ProductFeedCatalogPipeline.ToAbsoluteUrl(run.BaseUrl, ProductFeedCatalogPipeline.FirstNonEmpty(openAi.SellerPrivacyPolicyUrl, run.EffectivePolicies.PrivacyUrl));
        var sellerTos = ProductFeedCatalogPipeline.ToAbsoluteUrl(run.BaseUrl, ProductFeedCatalogPipeline.FirstNonEmpty(openAi.SellerTosUrl, run.EffectivePolicies.TermsUrl));
        var returnPolicy = ProductFeedCatalogPipeline.ToAbsoluteUrl(run.BaseUrl, openAi.ReturnPolicyUrl);

        var storeCountry = ProductFeedCatalogPipeline.FirstNonEmpty(
                openAi.StoreCountry,
                run.EffectiveMerchello.DefaultShippingCountry,
                feed.CountryCode,
                "US")!
            .ToUpperInvariant();

        var targetCountries = (openAi.TargetCountries ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c) && c.Trim().Length == 2)
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (targetCountries.Count == 0)
        {
            targetCountries.Add(feed.CountryCode.Trim().ToUpperInvariant());
        }

        if (openAi.IsEligibleCheckout && !openAi.IsEligibleSearch)
        {
            warnings.Add("OpenAI requires is_eligible_search=true when is_eligible_checkout=true.");
        }

        if (openAi.IsEligibleCheckout && (string.IsNullOrWhiteSpace(sellerPrivacyPolicy) || string.IsNullOrWhiteSpace(sellerTos)))
        {
            warnings.Add("OpenAI requires seller_privacy_policy and seller_tos URLs when is_eligible_checkout=true.");
        }

        var isDelimited = formatDesc.Alias is Constants.ProductFeedFormats.Csv or Constants.ProductFeedFormats.Tsv;
        var delimiter = formatDesc.Alias == Constants.ProductFeedFormats.Tsv ? '\t' : ',';
        var isJsonArray = formatDesc.Alias == Constants.ProductFeedFormats.Json;
        var delimitedColumns = isDelimited ? BuildDelimitedColumns(run, sellerUrl, sellerPrivacyPolicy, sellerTos, returnPolicy) : [];

        var generatedItems = new List<ProductFeedGeneratedItem>();
        var batchSize = Math.Max(1, BatchSize);
        Guid? lastProductId = null;
        var itemCount = 0;

        await using var streamWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65536, leaveOpen: true);

        if (isJsonArray)
        {
            await streamWriter.WriteAsync('[');
        }
        else if (isDelimited)
        {
            await WriteDelimitedRowAsync(streamWriter, delimitedColumns, delimiter);
        }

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
                    forcePlainTextDescription: true,
                    cancellationToken);

                if (item == null)
                {
                    continue;
                }

                var record = BuildOpenAiRecord(
                    run,
                    item,
                    sellerName,
                    sellerUrl,
                    sellerPrivacyPolicy,
                    sellerTos,
                    returnPolicy,
                    storeCountry,
                    targetCountries);

                if (isDelimited)
                {
                    var rowValues = new string[delimitedColumns.Count];
                    for (var i = 0; i < delimitedColumns.Count; i++)
                    {
                        var col = delimitedColumns[i];
                        rowValues[i] = record.TryGetValue(col, out var val) ? FormatDelimitedCellValue(val) : string.Empty;
                    }

                    await WriteDelimitedRowAsync(streamWriter, rowValues, delimiter);
                }
                else
                {
                    if (isJsonArray)
                    {
                        await streamWriter.WriteAsync(itemCount == 0 ? "\n" : ",\n");
                    }
                    else if (itemCount > 0)
                    {
                        await streamWriter.WriteAsync('\n');
                    }

                    var jsonLine = SerializeOpenAiJsonObject(record);
                    await streamWriter.WriteAsync(jsonLine);
                }

                generatedItems.Add(new ProductFeedGeneratedItem
                {
                    ProductId = product.Id,
                    ProductRootId = product.ProductRootId,
                    ItemId = item.ItemId,
                    Name = item.Title,
                    Sku = product.Sku
                });
                itemCount++;
            }

            await streamWriter.FlushAsync(cancellationToken);

            lastProductId = batch[^1].Id;
            if (batch.Count < batchSize)
            {
                break;
            }
        }

        if (isJsonArray)
        {
            await streamWriter.WriteAsync(itemCount > 0 ? "\n]" : "]");
        }
        else if (!isDelimited && itemCount > 0)
        {
            await streamWriter.WriteAsync('\n');
        }

        await streamWriter.FlushAsync(cancellationToken);

        logger.LogDebug(
            "Generated OpenAI ({Format}) product feed for {FeedId} with {ItemCount} items and {WarningCount} warnings",
            formatDesc.Alias,
            feed.Id,
            itemCount,
            warnings.Count);

        return new ProductFeedGenerationResult
        {
            Format = formatDesc.Alias,
            ContentType = formatDesc.ContentType,
            FileExtension = formatDesc.Extension,
            ItemCount = itemCount,
            Warnings = warnings,
            Items = generatedItems
        };
    }

    private static Dictionary<string, object?> BuildOpenAiRecord(
        ProductFeedCatalogPipeline.PreparedRun run,
        ProductFeedResolvedItem item,
        string sellerName,
        string? sellerUrl,
        string? sellerPrivacyPolicy,
        string? sellerTos,
        string? returnPolicy,
        string storeCountry,
        List<string> targetCountries)
    {
        var openAi = run.Options.OpenAi;
        var record = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        void SetIfNotEmpty(string key, object? value)
        {
            if (value == null)
            {
                return;
            }

            if (value is string s && string.IsNullOrWhiteSpace(s))
            {
                return;
            }

            record[key] = value;
        }

        // Core 9 Required Fields
        record["item_id"] = item.ItemId;
        record["title"] = item.Title;
        record["description"] = item.Description;
        record["url"] = item.Link;
        if (!string.IsNullOrWhiteSpace(item.Brand))
        {
            record["brand"] = item.Brand;
        }

        record["seller_name"] = sellerName;
        if (!string.IsNullOrWhiteSpace(item.ImageLink))
        {
            record["image_url"] = item.ImageLink;
        }

        record["availability"] = string.Equals(item.Availability, "preorder", StringComparison.OrdinalIgnoreCase)
            ? "pre_order"
            : item.Availability;
        if (!string.IsNullOrWhiteSpace(item.AvailabilityDate))
        {
            record["availability_date"] = item.AvailabilityDate;
        }

        record["price"] = item.RegularPriceFormatted;

        // Required Geo-Tagging Fields
        record["target_countries"] = targetCountries;
        record["store_country"] = storeCountry;

        // Control & Eligibility Flags
        record["is_eligible_search"] = openAi.IsEligibleSearch;
        if (openAi.IsEligibleCheckout)
        {
            record["is_eligible_checkout"] = true;
        }

        if (openAi.IsAdsEligible.HasValue)
        {
            record["is_ads_eligible"] = openAi.IsAdsEligible.Value;
        }

        // Conditional Variant Fields
        if (item.IsMultiVariant && !string.IsNullOrWhiteSpace(item.GroupId))
        {
            record["group_id"] = item.GroupId;
            record["listing_has_variations"] = true;
            if (openAi.IncludeVariantDict && item.VariantDict.Count > 0)
            {
                record["variant_dict"] = item.VariantDict;
            }
        }

        // Pricing & Inventory
        if (item.HasValidSale && !string.IsNullOrWhiteSpace(item.SalePriceFormatted))
        {
            record["sale_price"] = item.SalePriceFormatted;
        }

        if (item.SellableStock.HasValue)
        {
            record["inventory_quantity"] = item.SellableStock.Value;
        }

        // Identifiers & Categorization
        SetIfNotEmpty("gtin", item.Gtin);
        SetIfNotEmpty("mpn", item.Mpn);
        SetIfNotEmpty("condition", item.Condition);
        SetIfNotEmpty("product_category", ProductFeedCatalogPipeline.FirstNonEmpty(item.ProductCategory, item.ProductTypePath));

        // Media & Physical Attributes
        if (item.AdditionalImageLinks.Count > 0)
        {
            record["additional_image_urls"] = item.AdditionalImageLinks;
        }

        SetIfNotEmpty("color", item.Color);
        SetIfNotEmpty("size", item.Size);
        SetIfNotEmpty("material", item.Material);

        if (item.WeightConverted.HasValue)
        {
            record["weight"] = item.WeightConverted.Value;
            record["item_weight_unit"] = item.WeightUnit;
        }

        var dimAxesPresent =
            (item.PackageLengthConverted.HasValue ? 1 : 0) +
            (item.PackageWidthConverted.HasValue ? 1 : 0) +
            (item.PackageHeightConverted.HasValue ? 1 : 0);

        if (dimAxesPresent >= 2)
        {
            var dims = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (item.PackageLengthConverted.HasValue) dims["length"] = item.PackageLengthConverted.Value;
            if (item.PackageWidthConverted.HasValue) dims["width"] = item.PackageWidthConverted.Value;
            if (item.PackageHeightConverted.HasValue) dims["height"] = item.PackageHeightConverted.Value;
            dims["unit"] = item.DimensionUnit;
            record["dimensions"] = dims;
        }

        // Shipping
        if (item.ShippingRates.Count > 0)
        {
            var shippingMode = openAi.ShippingFormat?.Trim().ToLowerInvariant() ?? "both";
            if (shippingMode is "both" or "structured")
            {
                var entries = item.ShippingRates.Select(r =>
                    $"{r.CountryCode}:-:{SanitizeShippingToken(r.ServiceName)}:{r.CostFormatted}");
                record["shipping"] = string.Join(";", entries);
            }

            if (shippingMode is "both" or "priceonly")
            {
                record["shipping_price"] = item.ShippingRates[0].CostFormatted;
            }
        }

        // Seller & Return Policies
        SetIfNotEmpty("seller_url", sellerUrl);
        SetIfNotEmpty("seller_privacy_policy", sellerPrivacyPolicy);
        SetIfNotEmpty("seller_tos", sellerTos);

        if (openAi.AcceptsReturns.HasValue)
        {
            record["accepts_returns"] = openAi.AcceptsReturns.Value;
        }

        if (openAi.ReturnDeadlineInDays is > 0)
        {
            record["return_deadline_in_days"] = openAi.ReturnDeadlineInDays.Value;
        }

        SetIfNotEmpty("return_policy", returnPolicy);

        // Custom Labels -> ads_metadata JSON object
        if (openAi.IncludeAdsMetadata && item.CustomLabels.Count > 0)
        {
            var adsMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var label in item.CustomLabels.OrderBy(l => l.Slot))
            {
                if (!string.IsNullOrWhiteSpace(label.Key) && !string.IsNullOrWhiteSpace(label.Value))
                {
                    adsMetadata[label.Key] = label.Value;
                }
            }

            if (adsMetadata.Count > 0)
            {
                record["ads_metadata"] = adsMetadata;
            }
        }

        // Custom Fields (override built-in optional attributes or add custom OpenAI attributes)
        foreach (var cf in item.CustomFields)
        {
            ApplyCustomField(record, cf.Attribute, cf.Value, run.BaseUrl);
        }

        return record;
    }

    private static void ApplyCustomField(
        Dictionary<string, object?> record,
        string attribute,
        string value,
        string baseUrl)
    {
        if (BooleanFieldNames.Contains(attribute))
        {
            if (TryParseBoolean(value, out var parsedBool))
            {
                record[attribute] = parsedBool;
                return;
            }
        }

        if (IntegerFieldNames.Contains(attribute))
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
            {
                record[attribute] = parsedInt;
                return;
            }
        }

        if (DecimalFieldNames.Contains(attribute))
        {
            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedDecimal))
            {
                record[attribute] = parsedDecimal;
                return;
            }
        }

        if (StringArrayFieldNames.Contains(attribute))
        {
            var items = ParseStringList(value);
            if (string.Equals(attribute, "additional_image_urls", StringComparison.OrdinalIgnoreCase))
            {
                var existing = record.TryGetValue(attribute, out var ex) && ex is List<string> list
                    ? new List<string>(list)
                    : [];
                var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    var absolute = ProductFeedCatalogPipeline.ToAbsoluteImageUrl(baseUrl, item);
                    if (!string.IsNullOrWhiteSpace(absolute) && seen.Add(absolute))
                    {
                        existing.Add(absolute);
                    }
                }

                if (existing.Count > 0)
                {
                    record[attribute] = existing;
                }

                return;
            }

            if (items.Count > 0)
            {
                record[attribute] = items;
            }

            return;
        }

        record[attribute] = value;
    }

    private static List<string> BuildDelimitedColumns(
        ProductFeedCatalogPipeline.PreparedRun run,
        string? sellerUrl,
        string? sellerPrivacyPolicy,
        string? sellerTos,
        string? returnPolicy)
    {
        var openAi = run.Options.OpenAi;
        var columns = new List<string>
        {
            // Core 9 required
            "item_id",
            "title",
            "description",
            "url",
            "brand",
            "seller_name",
            "image_url",
            "availability",
            "availability_date",
            "price",
            // Geo 2 required
            "target_countries",
            "store_country",
            // Control flags
            "is_eligible_search"
        };

        if (openAi.IsEligibleCheckout) columns.Add("is_eligible_checkout");
        if (openAi.IsAdsEligible.HasValue) columns.Add("is_ads_eligible");

        // Variants
        columns.Add("group_id");
        columns.Add("listing_has_variations");
        if (openAi.IncludeVariantDict) columns.Add("variant_dict");

        // Optional enrichment
        if (run.Options.IncludeSalePrice) columns.Add("sale_price");
        if (run.Options.IncludeInventoryQuantity) columns.Add("inventory_quantity");

        columns.AddRange(["gtin", "mpn", "condition", "product_category"]);

        if (run.Options.IncludeAdditionalImages && run.Options.MaxAdditionalImages > 0)
        {
            columns.Add("additional_image_urls");
        }

        columns.AddRange(["color", "size", "material"]);

        if (run.Options.IncludeShippingWeight)
        {
            columns.Add("weight");
            columns.Add("item_weight_unit");
        }

        if (run.Options.IncludeDimensions)
        {
            columns.Add("dimensions");
        }

        if (run.Options.IncludeShippingRates)
        {
            var shippingMode = openAi.ShippingFormat?.Trim().ToLowerInvariant() ?? "both";
            if (shippingMode is "both" or "structured") columns.Add("shipping");
            if (shippingMode is "both" or "priceonly") columns.Add("shipping_price");
        }

        if (!string.IsNullOrWhiteSpace(sellerUrl)) columns.Add("seller_url");
        if (!string.IsNullOrWhiteSpace(sellerPrivacyPolicy)) columns.Add("seller_privacy_policy");
        if (!string.IsNullOrWhiteSpace(sellerTos)) columns.Add("seller_tos");
        if (openAi.AcceptsReturns.HasValue) columns.Add("accepts_returns");
        if (openAi.ReturnDeadlineInDays is > 0) columns.Add("return_deadline_in_days");
        if (!string.IsNullOrWhiteSpace(returnPolicy)) columns.Add("return_policy");

        if (openAi.IncludeAdsMetadata && run.LabelsBySlot.Count > 0)
        {
            columns.Add("ads_metadata");
        }

        var existingSet = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        foreach (var cf in run.SupportedCustomFields)
        {
            if (existingSet.Add(cf.Attribute))
            {
                columns.Add(cf.Attribute);
            }
        }

        return columns;
    }

    private static string SerializeOpenAiJsonObject(Dictionary<string, object?> record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in record)
            {
                if (value == null)
                {
                    continue;
                }

                writer.WritePropertyName(key);
                WriteJsonValue(writer, value);
            }
            writer.WriteEndObject();
        }

        return Utf8NoBom.GetString(buffer.ToArray());
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case decimal d:
                writer.WriteNumberValue(d);
                break;
            case double dbl:
                writer.WriteNumberValue(dbl);
                break;
            case IEnumerable<string> strings:
                writer.WriteStartArray();
                foreach (var item in strings)
                {
                    writer.WriteStringValue(item);
                }
                writer.WriteEndArray();
                break;
            case IDictionary<string, string> strDict:
                writer.WriteStartObject();
                foreach (var (k, v) in strDict)
                {
                    writer.WriteString(k, v);
                }
                writer.WriteEndObject();
                break;
            case IDictionary<string, object> objDict:
                writer.WriteStartObject();
                foreach (var (k, v) in objDict)
                {
                    writer.WritePropertyName(k);
                    WriteJsonValue(writer, v);
                }
                writer.WriteEndObject();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static string FormatDelimitedCellValue(object? value)
    {
        if (value == null)
        {
            return string.Empty;
        }

        return value switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            decimal d => ProductFeedValueHelpers.FormatDecimalInvariant(d),
            double dbl => dbl.ToString("0.###", CultureInfo.InvariantCulture),
            IEnumerable<string> list => JsonSerializer.Serialize(list, CompactJsonOptions),
            IDictionary<string, string> strDict => JsonSerializer.Serialize(strDict, CompactJsonOptions),
            IDictionary<string, object> objDict => JsonSerializer.Serialize(objDict, CompactJsonOptions),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static async Task WriteDelimitedRowAsync(
        StreamWriter writer,
        IReadOnlyList<string> values,
        char delimiter)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(delimiter);
            }

            var cell = values[i] ?? string.Empty;
            if (ShouldNeutralizeFormula(cell))
            {
                cell = "'" + cell;
            }

            if (delimiter == '\t')
            {
                // TSV: sanitize tabs and newlines cleanly; quote only if quotes/tabs/newlines remain
                var cleaned = cell.Replace('\t', ' ').Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
                sb.Append(cleaned);
            }
            else
            {
                // RFC 4180 CSV escaping
                var needsQuotes = cell.IndexOfAny([',', '"', '\r', '\n']) >= 0;
                if (needsQuotes)
                {
                    sb.Append('"');
                    sb.Append(cell.Replace("\"", "\"\""));
                    sb.Append('"');
                }
                else
                {
                    sb.Append(cell);
                }
            }
        }

        sb.Append('\n');
        await writer.WriteAsync(sb.ToString());
    }

    private static bool ShouldNeutralizeFormula(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var first = value[0];
        if (first is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        var trimmedStart = value.TrimStart();
        if (trimmedStart.Length > 0)
        {
            var trimmedFirst = trimmedStart[0];
            if (trimmedFirst is '=' or '@')
            {
                return true;
            }

            if (trimmedFirst is '+' or '-')
            {
                // Allow plain signed numbers (e.g. "-12.50") without breaking spreadsheet numeric columns
                return !decimal.TryParse(trimmedStart, NumberStyles.Number, CultureInfo.InvariantCulture, out _);
            }
        }

        return false;
    }

    private static string SanitizeShippingToken(string value) =>
        value.Replace(':', ' ').Replace(';', ' ').Trim();

    private static bool TryParseBoolean(string raw, out bool value)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        if (normalized is "true" or "1" or "yes")
        {
            value = true;
            return true;
        }

        if (normalized is "false" or "0" or "no")
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    private static List<string> ParseStringList(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(trimmed);
                if (parsed != null)
                {
                    return parsed.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
                }
            }
            catch (JsonException)
            {
                // Fall back to line splitting
            }
        }

        if (trimmed.Contains("||", StringComparison.Ordinal))
        {
            return trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        return trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}
