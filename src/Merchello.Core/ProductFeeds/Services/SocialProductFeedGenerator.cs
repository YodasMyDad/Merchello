using System.Globalization;
using System.Text;
using System.Xml;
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
/// Streaming social commerce catalog feed generator for Meta (Facebook/Instagram),
/// TikTok Catalog, and Pinterest Catalog supporting CSV, TSV, and RSS 2.0 XML outputs.
/// Reuses <see cref="ProductFeedCatalogPipeline"/> for single-source-of-truth pricing,
/// tax, currency conversion, shipping, multi-store scoping, and value resolvers.
/// </summary>
public class SocialProductFeedGenerator(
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
    ILogger<SocialProductFeedGenerator> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxProviderManager? taxProviderManager = null,
    IPriceResolutionService? priceResolutionService = null,
    IMarketService? marketService = null) : ISocialProductFeedGenerator
{
    private const string GoogleNamespace = "http://base.google.com/ns/1.0";
    private const int MaxAdditionalImageLinks = 10;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
        var run = await _pipeline.PrepareRunAsync(feed, warnings, cancellationToken);
        var channel = run.Channel;
        var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(channel, run.Format);

        logger.LogDebug(
            "Generating {Channel} ({Format}) social product feed for {FeedId} ({FeedSlug})",
            channel,
            formatDesc.Alias,
            feed.Id,
            feed.Slug);

        if (formatDesc.Alias == Constants.ProductFeedFormats.Xml)
        {
            return await GenerateXmlToStreamAsync(run, formatDesc, warnings, outputStream, cancellationToken);
        }

        return await GenerateDelimitedToStreamAsync(run, formatDesc, warnings, outputStream, cancellationToken);
    }

    private async Task<ProductFeedGenerationResult> GenerateDelimitedToStreamAsync(
        ProductFeedCatalogPipeline.PreparedRun run,
        Dtos.ProductFeedFormatDescriptorDto formatDesc,
        List<string> warnings,
        Stream outputStream,
        CancellationToken cancellationToken)
    {
        var delimiter = formatDesc.Alias == Constants.ProductFeedFormats.Tsv ? '\t' : ',';
        var columns = BuildDelimitedColumns(run);
        var generatedItems = new List<ProductFeedGeneratedItem>();
        var batchSize = Math.Max(1, BatchSize);
        Guid? lastProductId = null;
        var itemCount = 0;

        await using var streamWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65536, leaveOpen: true);
        await WriteDelimitedRowAsync(streamWriter, columns, delimiter);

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
                    cancellationToken,
                    maxTitleLength: GetChannelMaxTitleLength(run.Channel),
                    maxDescriptionLength: GetChannelMaxDescriptionLength(run.Channel));

                if (item == null)
                {
                    continue;
                }

                var record = BuildSocialRecord(run, item);
                var rowValues = new string[columns.Count];
                for (var i = 0; i < columns.Count; i++)
                {
                    rowValues[i] = record.TryGetValue(columns[i], out var val) && val != null
                        ? val
                        : string.Empty;
                }

                await WriteDelimitedRowAsync(streamWriter, rowValues, delimiter, columns);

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

        await streamWriter.FlushAsync(cancellationToken);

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

    private async Task<ProductFeedGenerationResult> GenerateXmlToStreamAsync(
        ProductFeedCatalogPipeline.PreparedRun run,
        Dtos.ProductFeedFormatDescriptorDto formatDesc,
        List<string> warnings,
        Stream outputStream,
        CancellationToken cancellationToken)
    {
        var channelName = ProductFeedChannelCatalog.GetChannel(run.Channel)?.DisplayName ?? run.Channel;
        var generatedItems = new List<ProductFeedGeneratedItem>();
        var batchSize = Math.Max(1, BatchSize);
        var idFieldName = GetIdentifierFieldName(run.Channel, Constants.ProductFeedFormats.Xml);
        var inventoryFieldName = GetInventoryFieldName(run.Channel);

        var xmlSettings = new XmlWriterSettings
        {
            Async = true,
            Indent = true,
            Encoding = Utf8NoBom,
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
        await WriteElementAsync(writer, "description", SanitizeXmlText($"{run.StoreName} {channelName} Feed"));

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
                    forcePlainTextDescription: true,
                    cancellationToken,
                    maxTitleLength: GetChannelMaxTitleLength(run.Channel),
                    maxDescriptionLength: GetChannelMaxDescriptionLength(run.Channel));

                if (item == null)
                {
                    continue;
                }

                var singleOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var repeatableCustomFields = new List<ProductFeedResolvedCustomField>();

                foreach (var cf in item.CustomFields)
                {
                    if (ProductFeedChannelCatalog.IsRepeatableAttribute(run.Channel, cf.Attribute))
                    {
                        repeatableCustomFields.Add(cf);
                    }
                    else
                    {
                        singleOverrides[cf.Attribute] = cf.Value;
                    }
                }

                string? ConsumeOverride(string attr, string? fallback) =>
                    singleOverrides.Remove(attr, out var overridden) ? overridden : fallback;

                var title = EnforceSocialTitleLength(run.Channel, item.Title, run.Options.TruncateLongFields);
                var description = EnforceSocialDescriptionLength(run.Channel, item.Description, run.Options.TruncateLongFields);
                var availability = MapSocialAvailability(run.Channel, item.Availability);

                await writer.WriteStartElementAsync(null, "item", null);
                await WriteGoogleElementAsync(writer, idFieldName, SanitizeXmlText(item.ItemId));
                await WriteGoogleElementAsync(writer, "title", SanitizeXmlText(title));
                await WriteGoogleElementAsync(writer, "description", SanitizeXmlText(description));
                await WriteGoogleElementAsync(writer, "link", SanitizeXmlText(item.Link));

                if (!string.IsNullOrWhiteSpace(item.ImageLink))
                {
                    await WriteGoogleElementAsync(writer, "image_link", SanitizeXmlText(item.ImageLink));
                }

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

                await WriteGoogleElementAsync(writer, "availability", availability);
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
                    await WriteOptionalGoogleElementAsync(
                        writer,
                        "sale_price_effective_date",
                        ConsumeOverride("sale_price_effective_date", item.SalePriceEffectiveDate));
                }
                else
                {
                    singleOverrides.Remove("sale_price_effective_date");
                }

                await WriteOptionalGoogleElementAsync(writer, "brand", ConsumeOverride("brand", item.Brand));
                await WriteOptionalGoogleElementAsync(writer, "gtin", ConsumeOverride("gtin", item.Gtin));
                await WriteOptionalGoogleElementAsync(writer, "mpn", ConsumeOverride("mpn", item.Mpn));
                await WriteOptionalGoogleElementAsync(writer, "item_group_id", ConsumeOverride("item_group_id", item.GroupId));
                await WriteOptionalGoogleElementAsync(writer, "google_product_category", ConsumeOverride("google_product_category", item.ProductCategory));
                await WriteOptionalGoogleElementAsync(writer, "product_type", ConsumeOverride("product_type", item.ProductTypePath));

                var defaultInventory = item.SellableStock?.ToString(CultureInfo.InvariantCulture);
                await WriteOptionalGoogleElementAsync(writer, inventoryFieldName, ConsumeOverride(inventoryFieldName, defaultInventory));

                await WriteOptionalGoogleElementAsync(writer, "color", ConsumeOverride("color", item.Color));
                await WriteOptionalGoogleElementAsync(writer, "size", ConsumeOverride("size", item.Size));
                await WriteOptionalGoogleElementAsync(writer, "material", ConsumeOverride("material", item.Material));

                var defaultShippingWeight = item.WeightConverted.HasValue
                    ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.WeightConverted.Value)} {item.WeightUnit}"
                    : null;
                await WriteOptionalGoogleElementAsync(writer, "shipping_weight", ConsumeOverride("shipping_weight", defaultShippingWeight));

                if (run.Channel is Constants.ProductFeedChannels.TikTok or Constants.ProductFeedChannels.Pinterest)
                {
                    var len = item.PackageLengthConverted.HasValue
                        ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageLengthConverted.Value)} {item.DimensionUnit}"
                        : null;
                    var wid = item.PackageWidthConverted.HasValue
                        ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageWidthConverted.Value)} {item.DimensionUnit}"
                        : null;
                    var hei = item.PackageHeightConverted.HasValue
                        ? $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageHeightConverted.Value)} {item.DimensionUnit}"
                        : null;
                    await WriteOptionalGoogleElementAsync(writer, "shipping_length", ConsumeOverride("shipping_length", len));
                    await WriteOptionalGoogleElementAsync(writer, "shipping_width", ConsumeOverride("shipping_width", wid));
                    await WriteOptionalGoogleElementAsync(writer, "shipping_height", ConsumeOverride("shipping_height", hei));
                }

                await WriteOptionalGoogleElementAsync(writer, "shipping_label", ConsumeOverride("shipping_label", item.ShippingLabel));

                if (singleOverrides.Remove("shipping", out var customShipping))
                {
                    await WriteOptionalGoogleElementAsync(writer, "shipping", customShipping);
                }
                else
                {
                    foreach (var rate in item.ShippingRates)
                    {
                        await WriteShippingElementAsync(writer, rate);
                    }
                }

                foreach (var label in item.CustomLabels.OrderBy(l => l.Slot))
                {
                    await WriteOptionalGoogleElementAsync(writer, $"custom_label_{label.Slot}", label.Value);
                }

                foreach (var (attribute, value) in singleOverrides)
                {
                    await WriteOptionalGoogleElementAsync(writer, attribute, value);
                }

                foreach (var field in repeatableCustomFields)
                {
                    if (string.Equals(field.Attribute, "additional_image_link", StringComparison.OrdinalIgnoreCase))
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

                await writer.WriteEndElementAsync(); // </item>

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

    private static Dictionary<string, string?> BuildSocialRecord(
        ProductFeedCatalogPipeline.PreparedRun run,
        ProductFeedResolvedItem item)
    {
        var channel = run.Channel;
        var idFieldName = GetIdentifierFieldName(channel);
        var inventoryFieldName = GetInventoryFieldName(channel);
        var record = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [idFieldName] = item.ItemId,
            ["title"] = EnforceSocialTitleLength(channel, item.Title, run.Options.TruncateLongFields),
            ["description"] = EnforceSocialDescriptionLength(channel, item.Description, run.Options.TruncateLongFields),
            ["availability"] = MapSocialAvailability(channel, item.Availability),
            ["condition"] = item.Condition,
            ["price"] = item.RegularPriceFormatted,
            ["link"] = item.Link,
            ["image_link"] = item.ImageLink,
            ["brand"] = item.Brand
        };

        if (!string.IsNullOrWhiteSpace(item.AvailabilityDate))
        {
            record["availability_date"] = item.AvailabilityDate;
        }

        if (item.HasValidSale && !string.IsNullOrWhiteSpace(item.SalePriceFormatted))
        {
            record["sale_price"] = item.SalePriceFormatted;
            if (!string.IsNullOrWhiteSpace(item.SalePriceEffectiveDate))
            {
                record["sale_price_effective_date"] = item.SalePriceEffectiveDate;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.GroupId))
        {
            record["item_group_id"] = item.GroupId;
        }

        if (item.AdditionalImageLinks.Count > 0)
        {
            record["additional_image_link"] = string.Join(",", item.AdditionalImageLinks.Take(MaxAdditionalImageLinks));
        }

        if (!string.IsNullOrWhiteSpace(item.Gtin)) record["gtin"] = item.Gtin;
        if (!string.IsNullOrWhiteSpace(item.Mpn)) record["mpn"] = item.Mpn;
        if (!string.IsNullOrWhiteSpace(item.ProductCategory)) record["google_product_category"] = item.ProductCategory;
        if (!string.IsNullOrWhiteSpace(item.ProductTypePath)) record["product_type"] = item.ProductTypePath;

        if (item.SellableStock.HasValue)
        {
            record[inventoryFieldName] = item.SellableStock.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(item.Color)) record["color"] = item.Color;
        if (!string.IsNullOrWhiteSpace(item.Size)) record["size"] = item.Size;
        if (!string.IsNullOrWhiteSpace(item.Material)) record["material"] = item.Material;

        if (item.WeightConverted.HasValue)
        {
            record["shipping_weight"] = $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.WeightConverted.Value)} {item.WeightUnit}";
        }

        if (channel is Constants.ProductFeedChannels.TikTok or Constants.ProductFeedChannels.Pinterest)
        {
            if (item.PackageLengthConverted.HasValue)
            {
                record["shipping_length"] = $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageLengthConverted.Value)} {item.DimensionUnit}";
            }

            if (item.PackageWidthConverted.HasValue)
            {
                record["shipping_width"] = $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageWidthConverted.Value)} {item.DimensionUnit}";
            }

            if (item.PackageHeightConverted.HasValue)
            {
                record["shipping_height"] = $"{ProductFeedValueHelpers.FormatDecimalInvariant(item.PackageHeightConverted.Value)} {item.DimensionUnit}";
            }
        }

        if (!string.IsNullOrWhiteSpace(item.ShippingLabel))
        {
            record["shipping_label"] = item.ShippingLabel;
        }

        if (item.ShippingRates.Count > 0)
        {
            var entries = item.ShippingRates.Select(r =>
                $"{r.CountryCode}::{SanitizeShippingToken(r.ServiceName)}:{r.CostFormatted}");
            record["shipping"] = string.Join(",", entries);
        }

        foreach (var label in item.CustomLabels.OrderBy(l => l.Slot))
        {
            record[$"custom_label_{label.Slot}"] = label.Value;
        }

        foreach (var cf in item.CustomFields)
        {
            if (string.Equals(cf.Attribute, "sale_price_effective_date", StringComparison.OrdinalIgnoreCase) &&
                (!item.HasValidSale || string.IsNullOrWhiteSpace(item.SalePriceFormatted)))
            {
                continue;
            }

            if (string.Equals(cf.Attribute, "additional_image_link", StringComparison.OrdinalIgnoreCase))
            {
                var existingUrls = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(item.ImageLink))
                {
                    seen.Add(item.ImageLink);
                }

                if (record.TryGetValue("additional_image_link", out var existingRaw) && !string.IsNullOrWhiteSpace(existingRaw))
                {
                    foreach (var url in existingRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (seen.Add(url))
                        {
                            existingUrls.Add(url);
                        }
                    }
                }

                foreach (var candidate in SplitMultiValues(cf.Value))
                {
                    if (existingUrls.Count >= MaxAdditionalImageLinks)
                    {
                        break;
                    }

                    var absolute = ProductFeedCatalogPipeline.ToAbsoluteImageUrl(run.BaseUrl, candidate);
                    if (!string.IsNullOrWhiteSpace(absolute) && seen.Add(absolute))
                    {
                        existingUrls.Add(absolute);
                    }
                }

                if (existingUrls.Count > 0)
                {
                    record["additional_image_link"] = string.Join(",", existingUrls);
                }

                continue;
            }

            if (ProductFeedChannelCatalog.IsRepeatableAttribute(channel, cf.Attribute))
            {
                var values = SplitMultiValues(cf.Value).ToList();
                if (values.Count > 0)
                {
                    record[cf.Attribute] = string.Join(",", values);
                }

                continue;
            }

            record[cf.Attribute] = cf.Value;
        }

        return record;
    }

    private static List<string> BuildDelimitedColumns(ProductFeedCatalogPipeline.PreparedRun run)
    {
        var channel = run.Channel;
        var idFieldName = GetIdentifierFieldName(channel);
        var inventoryFieldName = GetInventoryFieldName(channel);

        var columns = new List<string>
        {
            idFieldName,
            "title",
            "description",
            "availability",
            "availability_date",
            "condition",
            "price",
            "link",
            "image_link",
            "brand",
            "item_group_id"
        };

        if (run.Options.IncludeSalePrice)
        {
            columns.Add("sale_price");
            columns.Add("sale_price_effective_date");
        }

        if (run.Options.IncludeAdditionalImages && run.Options.MaxAdditionalImages > 0)
        {
            columns.Add("additional_image_link");
        }

        columns.AddRange(["gtin", "mpn", "google_product_category", "product_type"]);

        if (run.Options.IncludeInventoryQuantity)
        {
            columns.Add(inventoryFieldName);
        }

        columns.AddRange(["color", "size", "material"]);

        if (run.Options.IncludeShippingWeight)
        {
            columns.Add("shipping_weight");
        }

        if (run.Options.IncludeDimensions &&
            channel is Constants.ProductFeedChannels.TikTok or Constants.ProductFeedChannels.Pinterest)
        {
            columns.AddRange(["shipping_length", "shipping_width", "shipping_height"]);
        }

        if (run.Options.IncludeShippingLabel)
        {
            columns.Add("shipping_label");
        }

        if (run.Options.IncludeShippingRates)
        {
            columns.Add("shipping");
        }

        foreach (var slot in run.LabelsBySlot.Keys.OrderBy(s => s))
        {
            columns.Add($"custom_label_{slot}");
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

    internal static string GetIdentifierFieldName(string channel, string? format = null) =>
        string.Equals(channel, Constants.ProductFeedChannels.TikTok, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(format, Constants.ProductFeedFormats.Xml, StringComparison.OrdinalIgnoreCase)
            ? "sku_id"
            : "id";

    internal static string GetInventoryFieldName(string channel) =>
        string.Equals(channel, Constants.ProductFeedChannels.Pinterest, StringComparison.OrdinalIgnoreCase)
            ? "inventory_quantity"
            : "inventory";

    internal static string MapSocialAvailability(string channel, string pipelineAvailability)
    {
        var normalized = pipelineAvailability?.Trim().ToLowerInvariant() ?? "out_of_stock";
        return normalized switch
        {
            "in_stock" or "in stock" => "in stock",
            "preorder" or "pre_order" => "preorder",
            "backorder" or "back order" => channel switch
            {
                // Pinterest Catalog strictly allows "in stock", "out of stock", or "preorder" (rejects "back order").
                Constants.ProductFeedChannels.Pinterest => "preorder",
                Constants.ProductFeedChannels.Meta => "available for order",
                _ => "out of stock"
            },
            _ => "out of stock"
        };
    }

    private static int GetChannelMaxTitleLength(string channel) =>
        channel == Constants.ProductFeedChannels.Meta ? 200 : 500;

    private static int GetChannelMaxDescriptionLength(string channel) =>
        channel == Constants.ProductFeedChannels.Meta ? 9999 : 10000;

    private static string EnforceSocialTitleLength(string channel, string title, bool truncate)
    {
        if (!truncate || string.IsNullOrEmpty(title))
        {
            return title;
        }

        return ProductFeedValueHelpers.TruncateText(title, GetChannelMaxTitleLength(channel));
    }

    private static string EnforceSocialDescriptionLength(string channel, string description, bool truncate)
    {
        if (!truncate || string.IsNullOrEmpty(description))
        {
            return description;
        }

        return ProductFeedValueHelpers.TruncateText(description, GetChannelMaxDescriptionLength(channel));
    }

    private static async Task WriteShippingElementAsync(XmlWriter writer, ProductFeedResolvedShippingRate rate)
    {
        await writer.WriteStartElementAsync("g", "shipping", GoogleNamespace);
        await WriteGoogleElementAsync(writer, "country", SanitizeXmlText(rate.CountryCode));
        if (!string.IsNullOrWhiteSpace(rate.ServiceName))
        {
            await WriteGoogleElementAsync(writer, "service", SanitizeXmlText(rate.ServiceName));
        }

        await WriteGoogleElementAsync(writer, "price", SanitizeXmlText(rate.CostFormatted));
        await writer.WriteEndElementAsync();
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

    private static IEnumerable<string> SplitMultiValues(string raw)
    {
        if (raw.Contains("||", StringComparison.Ordinal))
        {
            return raw.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string SanitizeShippingToken(string value) =>
        value.Replace(':', ' ').Replace(',', ' ').Replace(';', ' ').Trim();

    private static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (XmlConvert.IsXmlChar(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static async Task WriteDelimitedRowAsync(
        StreamWriter writer,
        IReadOnlyList<string> values,
        char delimiter,
        IReadOnlyList<string>? columnNames = null)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(delimiter);
            }

            var cell = values[i] ?? string.Empty;
            var isIdentifierCol = columnNames != null && i < columnNames.Count &&
                columnNames[i] is "id" or "sku_id" or "item_group_id";
            if (ShouldNeutralizeFormula(cell, isIdentifierCol))
            {
                cell = "'" + cell;
            }

            if (delimiter == '\t')
            {
                var cleaned = cell.Replace('\t', ' ').Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
                sb.Append(cleaned);
            }
            else
            {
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

    private static bool ShouldNeutralizeFormula(string value, bool isIdentifierColumn = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        // Preserve pure identifier columns (id / sku_id / item_group_id) for +/- prefixed SKUs unless clearly a spreadsheet formula.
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
                if (isIdentifierColumn)
                {
                    return false;
                }

                return !decimal.TryParse(trimmedStart, NumberStyles.Number, CultureInfo.InvariantCulture, out _);
            }
        }

        return false;
    }
}
