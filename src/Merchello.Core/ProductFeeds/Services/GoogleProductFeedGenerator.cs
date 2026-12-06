using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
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
    IMerchelloStoreSettingsService? storeSettingsService = null) : IGoogleProductFeedGenerator
{
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> TaxExclusiveCountries =
        new(["US", "CA"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedCustomAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "age_group",
        "adult",
        "gender",
        "pattern",
        "size_type",
        "size_system",
        "lifestyle_image_link",
        "additional_image_link",
        "availability_date",
        "expiration_date",
        "sale_price_effective_date",
        "unit_pricing_measure",
        "unit_pricing_base_measure",
        "multipack",
        "is_bundle",
        "energy_efficiency_class",
        "min_energy_efficiency_class",
        "max_energy_efficiency_class",
        "material",
        "color",
        "shipping_label",
        "ads_redirect",
        "mobile_link",
        "product_detail",
        "product_highlight",
        "native_commerce"
    };

    private static readonly HashSet<string> AllowedConditions =
        new(["new", "used", "refurbished"], StringComparer.OrdinalIgnoreCase);
    private const int MaxAdditionalImageLinks = 10;

    public async Task<ProductFeedGenerationResult> GenerateAsync(ProductFeed feed, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        logger.LogDebug("Generating Google product feed for {FeedId} ({FeedSlug})", feed.Id, feed.Slug);
        var filterConfig = Deserialize(feed.FilterConfigJson, new ProductFeedFilterConfig());
        var customLabels = Deserialize(feed.CustomLabelsJson, new List<ProductFeedCustomLabelConfig>());
        var customFields = Deserialize(feed.CustomFieldsJson, new List<ProductFeedCustomFieldConfig>());
        var manualPromotions = Deserialize(feed.ManualPromotionsJson, new List<ProductFeedManualPromotion>());
        var autoDiscountConfig = Deserialize(feed.AutoDiscountConfigJson, new ProductFeedAutoDiscountConfig());
        var labelsBySlot = customLabels
            .Where(l => l.Slot >= 0 && l.Slot <= 4)
            .GroupBy(l => l.Slot)
            .Select(gp => gp.First())
            .ToDictionary(x => x.Slot, x => x);
        var resolversByAlias = resolverRegistry.GetResolvers()
            .Where(r => !string.IsNullOrWhiteSpace(r.Alias))
            .GroupBy(r => r.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToDictionary(r => r.Alias.Trim(), r => r, StringComparer.OrdinalIgnoreCase);

        var supportedCustomFields = new List<ProductFeedCustomFieldConfig>();
        foreach (var customField in customFields)
        {
            var attribute = NormalizeCustomAttribute(customField.Attribute);
            if (string.IsNullOrWhiteSpace(attribute) || !AllowedCustomAttributes.Contains(attribute))
            {
                warnings.Add($"Unsupported custom field '{customField.Attribute}' was ignored.");
                continue;
            }

            supportedCustomFields.Add(new ProductFeedCustomFieldConfig
            {
                Attribute = attribute,
                SourceType = customField.SourceType,
                StaticValue = customField.StaticValue,
                ResolverAlias = customField.ResolverAlias,
                Args = customField.Args ?? []
            });
        }

        var effectiveMerchello = await ResolveEffectiveMerchelloSettingsAsync(cancellationToken);
        var effectiveStore = effectiveMerchello.Store ?? settings.Value.Store ?? new StoreSettings();
        var baseUrl = ResolveBaseUrl(effectiveStore);
        var storeCurrency = effectiveMerchello.StoreCurrencyCode.ToUpperInvariant();
        var feedCurrency = feed.CurrencyCode.ToUpperInvariant();
        var storeName = ResolveStoreName(effectiveStore);
        var mediaUrlCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var conversionRate = 1m;
        if (!string.Equals(storeCurrency, feedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            conversionRate = await exchangeRateCache.GetRateAsync(storeCurrency, feedCurrency, cancellationToken) ?? 0m;
            if (conversionRate <= 0m)
            {
                throw new InvalidOperationException(
                    $"Missing exchange rate from {storeCurrency} to {feedCurrency} for feed '{feed.Name}'.");
            }
        }

        var enabledProviders = await shippingProviderManager.GetEnabledProvidersAsync(cancellationToken);
        var enabledProviderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "flat-rate"
        };
        var usesLiveRatesLookup = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["flat-rate"] = false
        };
        var providerDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["flat-rate"] = "Flat Rate"
        };

        foreach (var provider in enabledProviders)
        {
            var providerKey = provider.Metadata.Key;
            enabledProviderKeys.Add(providerKey);
            usesLiveRatesLookup[providerKey] = provider.Metadata.ConfigCapabilities.UsesLiveRates;
            providerDisplayNames[providerKey] = provider.DisplayName;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var candidateProducts = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.Filters)
                .Include(p => p.ProductWarehouses)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductType)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.Collections)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.Supplier)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.ShippingOptions)
                .AsSplitQuery()
                .ToListAsync(cancellationToken));
        scope.Complete();

        var filteredProducts = candidateProducts
            .Where(p => MatchesFeedFilters(p, filterConfig))
            .Where(p => !p.RemoveFromFeed)
            .ToList();

        // Determine variant grouping from the underlying product model, not only emitted rows.
        // This keeps item_group_id stable even when feed filters/remove-from-feed hide siblings.
        var variantCountByRoot = candidateProducts
            .GroupBy(p => p.ProductRootId)
            .ToDictionary(g => g.Key, g => g.Count());

        var promotionAssignments = await BuildPromotionAssignmentsAsync(filteredProducts, manualPromotions, warnings, cancellationToken);
        var referencedPromotions = promotionAssignments.ReferencedPromotions;
        var promotionIdsByProduct = promotionAssignments.PromotionIdsByProduct;

        var taxRatesByGroup = new Dictionary<Guid, decimal>();

        XNamespace g = "http://base.google.com/ns/1.0";
        var channel = new XElement("channel",
            new XElement("title", SanitizeXmlText(storeName)),
            new XElement("link", SanitizeXmlText(baseUrl)),
            new XElement("description", SanitizeXmlText($"{storeName} Google Shopping Feed")));

        var generatedItems = new List<ProductFeedGeneratedItem>(filteredProducts.Count);

        foreach (var product in filteredProducts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = product.ProductRoot;
            var item = new XElement("item");

            var title = ResolveTitle(product, root) ?? product.Id.ToString();
            var description = ResolveDescription(product, root) ?? product.Id.ToString();
            var link = BuildProductLink(baseUrl, root.RootUrl, product.Url);
            var (imageLink, additionalImageLinks) = ResolveImageLinks(baseUrl, product, root, mediaUrlCache);
            var availability = ResolveAvailability(product);
            var condition = NormalizeCondition(
                FirstNonEmpty(product.ShoppingFeedCondition, root.ShoppingFeedCondition, "new"),
                product.Id,
                warnings);
            var brand = ResolveBrand(product, root, storeName);

            if (string.IsNullOrWhiteSpace(link))
            {
                warnings.Add($"Product {product.Id} has no resolvable link.");
                link = baseUrl;
            }

            if (string.IsNullOrWhiteSpace(imageLink))
            {
                warnings.Add($"Product {product.Id} has no image link.");
            }

            var taxInclusive = feed.IncludeTaxInPrice ?? !TaxExclusiveCountries.Contains(feed.CountryCode);
            var price = await ResolveDisplayPriceAsync(product.Price, root.TaxGroupId, feed.CountryCode, taxInclusive, conversionRate, feedCurrency, taxRatesByGroup, cancellationToken);
            var hasValidSale = product.OnSale && product.PreviousPrice.HasValue && product.PreviousPrice.Value > product.Price;

            item.Add(new XElement(g + "id", product.Id.ToString()));
            item.Add(new XElement(g + "title", SanitizeXmlText(title)));
            item.Add(new XElement(g + "description", SanitizeXmlText(description)));
            item.Add(new XElement(g + "link", SanitizeXmlText(link)));
            if (!string.IsNullOrWhiteSpace(imageLink))
            {
                item.Add(new XElement(g + "image_link", SanitizeXmlText(imageLink)));
            }
            foreach (var additionalImageLink in additionalImageLinks)
            {
                item.Add(new XElement(g + "additional_image_link", SanitizeXmlText(additionalImageLink)));
            }

            item.Add(new XElement(g + "availability", availability));
            item.Add(new XElement(g + "price", price));
            item.Add(new XElement(g + "condition", condition));

            if (hasValidSale)
            {
                var previousPrice = await ResolveDisplayPriceAsync(
                    product.PreviousPrice!.Value,
                    root.TaxGroupId,
                    feed.CountryCode,
                    taxInclusive,
                    conversionRate,
                    feedCurrency,
                    taxRatesByGroup,
                    cancellationToken);

                item.SetElementValue(g + "price", previousPrice);
                item.Add(new XElement(g + "sale_price", price));
            }

            if (autoDiscountConfig.IsEnabled && product.CostOfGoods > 0 && product.Price > 0)
            {
                var cogsRatio = product.CostOfGoods / product.Price;

                // Google requires COGS between 5% and 95% of price; COGS is always tax-exclusive
                if (cogsRatio >= 0.05m && cogsRatio <= 0.95m)
                {
                    var cogsFormatted = await ResolveDisplayPriceAsync(
                        product.CostOfGoods,
                        root.TaxGroupId,
                        feed.CountryCode,
                        taxInclusive: false,
                        conversionRate,
                        feedCurrency,
                        taxRatesByGroup,
                        cancellationToken);
                    item.Add(new XElement(g + "cost_of_goods_sold", cogsFormatted));

                    // auto_pricing_min_price = COGS + (Price - COGS) * (minProfitMarginPercent / 100)
                    var profitMargin = product.Price - product.CostOfGoods;
                    var minPrice = product.CostOfGoods + profitMargin * (autoDiscountConfig.MinProfitMarginPercent / 100m);
                    var minPriceFormatted = await ResolveDisplayPriceAsync(
                        minPrice,
                        root.TaxGroupId,
                        feed.CountryCode,
                        taxInclusive,
                        conversionRate,
                        feedCurrency,
                        taxRatesByGroup,
                        cancellationToken);
                    item.Add(new XElement(g + "auto_pricing_min_price", minPriceFormatted));
                }
            }

            if (!string.IsNullOrWhiteSpace(product.Gtin))
            {
                item.Add(new XElement(g + "gtin", SanitizeXmlText(product.Gtin)));
            }

            if (!string.IsNullOrWhiteSpace(product.SupplierSku))
            {
                item.Add(new XElement(g + "mpn", SanitizeXmlText(product.SupplierSku)));
            }

            if (string.IsNullOrWhiteSpace(product.Gtin) && string.IsNullOrWhiteSpace(product.SupplierSku))
            {
                item.Add(new XElement(g + "identifier_exists", "no"));
            }

            if (!string.IsNullOrWhiteSpace(brand))
            {
                item.Add(new XElement(g + "brand", SanitizeXmlText(brand)));
            }

            if (!string.IsNullOrWhiteSpace(root.GoogleShoppingFeedCategory))
            {
                item.Add(new XElement(g + "google_product_category", SanitizeXmlText(root.GoogleShoppingFeedCategory)));
            }

            if (variantCountByRoot.TryGetValue(product.ProductRootId, out var rootCount) && rootCount > 1)
            {
                item.Add(new XElement(g + "item_group_id", product.ProductRootId.ToString()));
            }

            AddOptionalElement(item, g + "color", FirstNonEmpty(product.ShoppingFeedColour, InferOptionValue(product, "colour"), InferOptionValue(product, "color")));
            AddOptionalElement(item, g + "material", FirstNonEmpty(product.ShoppingFeedMaterial, InferOptionValue(product, "material")));
            AddOptionalElement(item, g + "size", FirstNonEmpty(product.ShoppingFeedSize, InferOptionValue(product, "size")));
            AddOptionalElement(item, g + "width", product.ShoppingFeedWidth);
            AddOptionalElement(item, g + "height", product.ShoppingFeedHeight);

            var shippingLabel = ResolveShippingLabel(
                product,
                feed.CountryCode,
                enabledProviderKeys,
                usesLiveRatesLookup,
                providerDisplayNames);
            AddOptionalElement(item, g + "shipping_label", shippingLabel);

            var resolverContext = new ProductFeedResolverContext
            {
                Product = product,
                ProductRoot = root,
                Feed = feed
            };

            for (var slot = 0; slot <= 4; slot++)
            {
                if (!labelsBySlot.TryGetValue(slot, out var labelConfig))
                {
                    continue;
                }

                var value = await ResolveConfiguredValueAsync(
                    labelConfig.SourceType,
                    labelConfig.StaticValue,
                    labelConfig.ResolverAlias,
                    labelConfig.Args ?? new Dictionary<string, string>(),
                    resolverContext,
                    resolversByAlias,
                    warnings,
                    cancellationToken);
                AddOptionalElement(item, g + $"custom_label_{slot}", value);
            }

            foreach (var customField in supportedCustomFields)
            {
                var value = await ResolveConfiguredValueAsync(
                    customField.SourceType,
                    customField.StaticValue,
                    customField.ResolverAlias,
                    customField.Args ?? new Dictionary<string, string>(),
                    resolverContext,
                    resolversByAlias,
                    warnings,
                    cancellationToken);
                AddOptionalElement(item, g + customField.Attribute, value);
            }

            var promotionIds = promotionIdsByProduct.TryGetValue(product.Id, out var ids)
                ? ids
                : [];

            foreach (var promotionId in promotionIds)
            {
                item.Add(new XElement(g + "promotion_id", SanitizeXmlText(promotionId)));
            }

            generatedItems.Add(new ProductFeedGeneratedItem
            {
                ProductId = product.Id,
                ProductRootId = product.ProductRootId,
                PromotionIds = promotionIds
            });

            channel.Add(item);
        }

        var rss = new XElement("rss",
            new XAttribute("version", "2.0"),
            new XAttribute(XNamespace.Xmlns + "g", g),
            channel);

        var document = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), rss);
        logger.LogDebug(
            "Generated Google product feed for {FeedId} with {ItemCount} items and {WarningCount} warnings",
            feed.Id,
            filteredProducts.Count,
            warnings.Count);

        return new ProductFeedGenerationResult
        {
            Xml = document.ToString(),
            ItemCount = filteredProducts.Count,
            Warnings = warnings,
            Items = generatedItems,
            ReferencedPromotions = referencedPromotions
        };
    }

    private async Task<(Dictionary<Guid, List<string>> PromotionIdsByProduct, List<ProductFeedPromotionDefinition> ReferencedPromotions)> BuildPromotionAssignmentsAsync(
        List<Product> products,
        List<ProductFeedManualPromotion> manualPromotions,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var definitions = new Dictionary<string, ProductFeedPromotionDefinition>(StringComparer.OrdinalIgnoreCase);
        var idsByProduct = products.ToDictionary(p => p.Id, _ => new List<string>());
        var discountContextByProduct = products.ToDictionary(p => p.Id, BuildDiscountContextLineItem);

        using var scope = efCoreScopeProvider.CreateScope();
        var discounts = await scope.ExecuteWithContextAsync(async db =>
            await db.Discounts
                .AsNoTracking()
                .Where(d => d.ShowInFeed)
                .ToListAsync(cancellationToken)) ?? [];

        var limitedIds = discounts
            .Where(d => d.TotalUsageLimit.HasValue)
            .Select(d => d.Id)
            .ToList();

        var usageCountsByDiscountId = limitedIds.Count > 0
            ? await scope.ExecuteWithContextAsync(async db =>
                await db.DiscountUsages
                    .AsNoTracking()
                    .Where(u => limitedIds.Contains(u.DiscountId) &&
                                !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                    .GroupBy(u => u.DiscountId)
                    .Select(g => new { DiscountId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.DiscountId, x => x.Count, cancellationToken)) ?? []
            : new Dictionary<Guid, int>();
        scope.Complete();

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

            // Skip discounts that have exhausted their total usage limit
            if (discount.TotalUsageLimit.HasValue &&
                usageCountsByDiscountId.GetValueOrDefault(discount.Id, 0) >= discount.TotalUsageLimit.Value)
            {
                continue;
            }

            // Skip customer-restricted discounts (Google Shopping promotions must be publicly redeemable)
            if (discount.EligibilityRules.Any(r => r.EligibilityType != DiscountEligibilityType.AllCustomers))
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
                Name = FirstNonEmpty(discount.FeedPromotionName, discount.Name) ?? promotionId,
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

            foreach (var product in products)
            {
                var contextLineItem = discountContextByProduct[product.Id];
                var matches = DiscountTargetMatcher.DoesLineItemMatchTargetRules(contextLineItem, discount.TargetRules);

                if (!matches)
                {
                    continue;
                }

                idsByProduct[product.Id].Add(promotionId);
            }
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

            foreach (var product in products)
            {
                if (!MatchesFeedFilters(product, manual.FilterConfig ?? new ProductFeedFilterConfig()))
                {
                    continue;
                }

                idsByProduct[product.Id].Add(manual.PromotionId);
            }
        }

        foreach (var product in products)
        {
            var sorted = idsByProduct[product.Id]
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => definitions.TryGetValue(id, out var def) ? def.Priority : int.MaxValue)
                .ThenBy(id => definitions.TryGetValue(id, out var def) ? def.EndsAtUtc ?? DateTime.MaxValue : DateTime.MaxValue)
                .ThenBy(id => id)
                .Take(10)
                .ToList();

            idsByProduct[product.Id] = sorted;
        }

        var usedIds = idsByProduct
            .SelectMany(x => x.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var referencedPromotions = definitions.Values
            .Where(x => usedIds.Contains(x.PromotionId))
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.EndsAtUtc ?? DateTime.MaxValue)
            .ThenBy(x => x.PromotionId)
            .ToList();

        return (idsByProduct, referencedPromotions);
    }

    private static DiscountContextLineItem BuildDiscountContextLineItem(Product product)
    {
        var root = product.ProductRoot;
        var prioritizedWarehouse = root.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .FirstOrDefault();

        var supplierId = prioritizedWarehouse?.Warehouse?.SupplierId;

        return new DiscountContextLineItem
        {
            LineItemId = product.Id,
            ProductId = product.Id,
            ProductRootId = root.Id,
            CollectionIds = root.Collections.Select(c => c.Id).ToList(),
            ProductFilterIds = product.Filters.Select(f => f.Id).ToList(),
            ProductTypeId = root.ProductTypeId,
            SupplierId = supplierId,
            WarehouseId = prioritizedWarehouse?.WarehouseId,
            Sku = product.Sku ?? string.Empty,
            Quantity = 1,
            UnitPrice = product.Price,
            LineTotal = product.Price,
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

    private async Task<string?> ResolveConfiguredValueAsync(
        string sourceType,
        string? staticValue,
        string? resolverAlias,
        IReadOnlyDictionary<string, string> args,
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, IProductFeedValueResolver> resolversByAlias,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (string.Equals(sourceType, "resolver", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(resolverAlias))
            {
                warnings.Add("Resolver source selected but resolver alias was missing.");
                return null;
            }

            if (!resolversByAlias.TryGetValue(resolverAlias.Trim(), out var resolver))
            {
                warnings.Add($"Resolver '{resolverAlias}' was not found.");
                return null;
            }

            try
            {
                return await resolver.ResolveAsync(context, args, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Product feed resolver '{ResolverAlias}' failed for product {ProductId}",
                    resolverAlias,
                    context.Product.Id);
                warnings.Add($"Resolver '{resolverAlias}' failed for product {context.Product.Id}: {ex.Message}");
                return null;
            }
        }

        return staticValue;
    }

    private async Task<string> ResolveDisplayPriceAsync(
        decimal basePrice,
        Guid taxGroupId,
        string countryCode,
        bool taxInclusive,
        decimal conversionRate,
        string feedCurrency,
        Dictionary<Guid, decimal> taxRatesByGroup,
        CancellationToken cancellationToken)
    {
        var price = basePrice;

        if (taxInclusive)
        {
            if (!taxRatesByGroup.TryGetValue(taxGroupId, out var taxRate))
            {
                taxRate = await taxService.GetApplicableRateAsync(taxGroupId, countryCode, null, cancellationToken);
                taxRatesByGroup[taxGroupId] = taxRate;
            }

            price += price * (taxRate / 100m);
        }

        var converted = currencyService.Round(price * conversionRate, feedCurrency);
        var decimalPlaces = currencyService.GetDecimalPlaces(feedCurrency);
        return $"{converted.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)} {feedCurrency}";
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

        var request = httpContextAccessor.HttpContext?.Request;
        if (request != null && request.Host.HasValue)
        {
            return $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
        }

        return "https://localhost";
    }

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

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }

    private static string? ResolveTitle(Product product, ProductRoot root)
    {
        var configuredTitle = FirstNonEmpty(product.ShoppingFeedTitle);
        if (!string.IsNullOrWhiteSpace(configuredTitle))
        {
            return configuredTitle;
        }

        var rootName = FirstNonEmpty(root.RootName);
        var productName = FirstNonEmpty(product.Name);

        if (!string.IsNullOrWhiteSpace(rootName) && !string.IsNullOrWhiteSpace(productName))
        {
            if (string.Equals(rootName, productName, StringComparison.OrdinalIgnoreCase))
            {
                return rootName;
            }

            return $"{rootName} - {productName}";
        }

        return FirstNonEmpty(productName, rootName);
    }

    private static string? ResolveDescription(Product product, ProductRoot root)
    {
        return FirstNonEmpty(
            ExtractTipTapMarkup(product.ShoppingFeedDescription),
            ExtractTipTapMarkup(root.Description),
            ExtractTipTapMarkup(root.MetaDescription),
            root.RootName);
    }

    private static string? ExtractTipTapMarkup(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("markup", out var markupElement) &&
                markupElement.ValueKind == JsonValueKind.String)
            {
                var markup = markupElement.GetString();
                return string.IsNullOrWhiteSpace(markup) ? null : markup.Trim();
            }
        }
        catch (JsonException)
        {
            // Stored value is not TipTap JSON. Keep backwards-compatible behavior.
        }

        return trimmed;
    }

    private (string? ImageLink, List<string> AdditionalImageLinks) ResolveImageLinks(
        string baseUrl,
        Product product,
        ProductRoot root,
        Dictionary<string, string?> mediaUrlCache)
    {
        var imageReferences = new List<string>();
        AddImageReferences(imageReferences, product.Images);

        if (!product.ExcludeRootProductImages)
        {
            AddImageReferences(imageReferences, root.RootImages);
        }

        if (imageReferences.Count == 0)
        {
            return (null, []);
        }

        var resolvedLinks = new List<string>(imageReferences.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var imageReference in imageReferences)
        {
            var resolved = ResolveImageReference(baseUrl, imageReference, mediaUrlCache);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                continue;
            }

            if (seen.Add(resolved))
            {
                resolvedLinks.Add(resolved);
            }
        }

        if (resolvedLinks.Count == 0)
        {
            return (null, []);
        }

        var mainImageLink = resolvedLinks[0];
        var additionalImageLinks = resolvedLinks
            .Skip(1)
            .Take(MaxAdditionalImageLinks)
            .ToList();

        return (mainImageLink, additionalImageLinks);
    }

    private string? ResolveImageReference(
        string baseUrl,
        string imageReference,
        Dictionary<string, string?> mediaUrlCache)
    {
        if (!mediaUrlCache.TryGetValue(imageReference, out var resolved))
        {
            resolved = mediaUrlResolver.ResolveMediaUrl(imageReference);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                // Only use raw value if it is already a URL/path. Never emit unresolved GUIDs.
                if (imageReference.StartsWith("/", StringComparison.Ordinal) ||
                    imageReference.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    imageReference.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    resolved = imageReference;
                }
            }

            mediaUrlCache[imageReference] = resolved;
        }

        return string.IsNullOrWhiteSpace(resolved)
            ? null
            : ToAbsoluteUrl(baseUrl, resolved);
    }

    private static void AddImageReferences(List<string> destination, IEnumerable<string> source)
    {
        foreach (var imageReference in source)
        {
            if (string.IsNullOrWhiteSpace(imageReference))
            {
                continue;
            }

            destination.Add(imageReference.Trim());
        }
    }

    private static string ResolveAvailability(Product product)
    {
        if (!product.CanPurchase || !product.AvailableForPurchase)
        {
            return "out_of_stock";
        }

        var trackedWarehouses = product.ProductWarehouses.Where(w => w.TrackStock).ToList();
        if (trackedWarehouses.Count == 0)
        {
            return "in_stock";
        }

        var hasStock = trackedWarehouses.Any(w => (w.Stock - w.ReservedStock) > 0);
        return hasStock ? "in_stock" : "out_of_stock";
    }

    private static string ResolveBrand(Product product, ProductRoot root, string storeName)
    {
        var configuredBrand = FirstNonEmpty(product.ShoppingFeedBrand, root.ShoppingFeedBrand);
        if (!string.IsNullOrWhiteSpace(configuredBrand))
        {
            return configuredBrand!;
        }

        var prioritizedSupplier = root.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .Select(x => x.Warehouse?.Supplier?.Name)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        if (!string.IsNullOrWhiteSpace(prioritizedSupplier))
        {
            return prioritizedSupplier!;
        }

        var firstSupplier = root.ProductRootWarehouses
            .Select(x => x.Warehouse?.Supplier?.Name)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        return firstSupplier ?? storeName;
    }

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
            logger.LogWarning(ex, "Failed to resolve DB-backed store settings for product feed generator; falling back to appsettings.");
            return fallback;
        }
    }

    private string ResolveStoreName(StoreSettings effectiveStore) =>
        FirstNonEmpty(effectiveStore.Name, settings.Value.Store?.Name, "Merchello")!;

    private static string? InferOptionValue(Product product, string optionTypeAlias)
    {
        var options = product.ProductRoot.ProductOptions
            .Where(o => o.IsVariant && string.Equals(o.OptionTypeAlias, optionTypeAlias, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (options.Count == 0)
        {
            return null;
        }

        var selectedValueIds = ParseVariantOptionValueIds(product.VariantOptionsKey);
        if (selectedValueIds.Count > 0)
        {
            foreach (var option in options)
            {
                var matched = option.ProductOptionValues
                    .OrderBy(v => v.SortOrder)
                    .FirstOrDefault(v => selectedValueIds.Contains(v.Id) && !string.IsNullOrWhiteSpace(v.Name));

                if (matched != null)
                {
                    return matched.Name!.Trim();
                }
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(product.Name))
        {
            return null;
        }

        // Legacy fallback when VariantOptionsKey is empty: match whole tokens rather than arbitrary substrings
        var nameTokens = product.Name
            .Split([' ', '-', '/', ',', '(', ')', '|', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var option in options)
        {
            foreach (var value in option.ProductOptionValues.OrderBy(v => v.SortOrder))
            {
                var candidate = value.Name?.Trim();
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (string.Equals(product.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase) ||
                    nameTokens.Any(token => string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static HashSet<Guid> ParseVariantOptionValueIds(string? variantOptionsKey)
    {
        var ids = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(variantOptionsKey))
        {
            return ids;
        }

        foreach (var part in variantOptionsKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id) && id != Guid.Empty)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private string? ResolveShippingLabel(
        Product product,
        string countryCode,
        IReadOnlySet<string> enabledProviderKeys,
        IReadOnlyDictionary<string, bool> usesLiveRatesLookup,
        IReadOnlyDictionary<string, string> providerDisplayNames)
    {
        var rootWarehouses = product.ProductRoot.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .Select(x => x.Warehouse)
            .Where(x => x != null)
            .Cast<Warehouse>()
            .ToList();

        foreach (var warehouse in rootWarehouses)
        {
            if (!warehouse.CanServeRegion(countryCode, null))
            {
                continue;
            }

            var candidateOptions = warehouse.ShippingOptions
                .Where(s => s.IsEnabled);

            if (!product.ProductRoot.AllowExternalCarrierShipping)
            {
                candidateOptions = candidateOptions
                    .Where(s => !usesLiveRatesLookup.GetValueOrDefault(s.ProviderKey, false));
            }

            var eligible = shippingOptionEligibilityService.GetEligibleOptions(
                    candidateOptions,
                    countryCode,
                    null,
                    enabledProviderKeys,
                    usesLiveRatesLookup)
                .Select(x => x.Option)
                .OrderBy(x => x.Name)
                .FirstOrDefault();

            if (eligible != null)
            {
                return FirstNonEmpty(
                    eligible.Name,
                    eligible.ServiceType,
                    providerDisplayNames.GetValueOrDefault(eligible.ProviderKey));
            }
        }

        return null;
    }

    private static void AddOptionalElement(XElement parent, XName name, string? value)
    {
        var sanitized = SanitizeXmlText(value)?.Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return;
        }

        parent.Add(new XElement(name, sanitized));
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

    private static string? BuildProductLink(string baseUrl, string? rootUrl, string? variantUrl)
    {
        if (Uri.TryCreate(variantUrl, UriKind.Absolute, out var absoluteVariant))
        {
            return absoluteVariant.ToString();
        }

        var normalizedRoot = NormalizePath(rootUrl);
        var normalizedVariant = NormalizePath(variantUrl);

        string? combinedPath;
        if (string.IsNullOrWhiteSpace(normalizedVariant))
        {
            combinedPath = normalizedRoot;
        }
        else if (string.IsNullOrWhiteSpace(normalizedRoot) ||
                 string.Equals(normalizedVariant, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                 normalizedVariant.StartsWith($"{normalizedRoot}/", StringComparison.OrdinalIgnoreCase))
        {
            combinedPath = normalizedVariant;
        }
        else
        {
            combinedPath = $"{normalizedRoot}/{normalizedVariant}";
        }

        return ToAbsoluteUrl(baseUrl, combinedPath);
    }

    private static string NormalizeCondition(string? value, Guid productId, List<string> warnings)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalized) && AllowedConditions.Contains(normalized))
        {
            return normalized;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            warnings.Add($"Product {productId} had unsupported condition '{value}'. Defaulted to 'new'.");
        }

        return "new";
    }

    private static string NormalizeCustomAttribute(string? attribute)
    {
        if (string.IsNullOrWhiteSpace(attribute))
        {
            return string.Empty;
        }

        return attribute.Trim().ToLowerInvariant().Replace(" ", "_").Replace("-", "_");
    }

    private static string? NormalizePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().Trim('/');
    }

    private static string? ToAbsoluteUrl(string baseUrl, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.ToString();
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            return null;
        }

        var relative = value.StartsWith('/') ? value : $"/{value}";
        return new Uri(baseUri, relative).ToString();
    }

    private static T Deserialize<T>(string? json, T fallback)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return fallback;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }
}
