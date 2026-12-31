using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Implements UCP v2026-08-25 <c>search_catalog</c>, <c>lookup_catalog</c>, and <c>get_product</c>
/// backed by <see cref="IProductService"/> with multi-currency conversion, availability,
/// input correlation, interactive option narrowing, and optional fulfillment preview.
/// </summary>
public class UcpCatalogService(
    IProductService productService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<UcpCatalogService> logger,
    IExchangeRateCache? exchangeRateCache = null,
    ICatalogLocalizationService? catalogLocalizationService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    IProductBundleService? productBundleService = null) : IUcpCatalogService
{
    private const int DefaultPageSize = 10;
    private const int MaxPageSize = 50;
    private const int MaxLookupIds = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<ProtocolResponse> SearchAsync(
        UcpCatalogSearchRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default)
    {
        var storeCurrency = GetStoreCurrency(runtimeSettings);
        var (displayCurrency, displayRate) = await ResolveCurrencyAsync(request.Context?.Currency, storeCurrency, ct);

        // A cursor belongs to the page size it was made with.
        var (offset, cursorLimit) = DecodeCursor(request.Pagination?.Cursor);
        var limit = Math.Clamp(cursorLimit ?? request.Pagination?.Limit ?? DefaultPageSize, 1, MaxPageSize);
        var page = (offset / limit) + 1;

        var queryParams = new ProductQueryParameters
        {
            CurrentPage = page,
            AmountPerPage = limit,
            Search = string.IsNullOrWhiteSpace(request.Query) ? null : request.Query.Trim(),
            AllVariants = false,
            IncludeSiblingVariants = true,
            IncludeProductWarehouses = true,
            IncludeProductRootWarehouses = true,
            PublishedOnly = true,
            NoTracking = true
        };

        var messages = new List<object>();

        // Apply price filter (converted from context.currency -> store currency when specified)
        if (request.Filters?.Price != null)
        {
            var filterCurrency = request.Context?.Currency;
            if (!string.IsNullOrWhiteSpace(filterCurrency))
            {
                var filterFactor = currencyService.GetDecimalPlaces(displayCurrency) is var dp
                    ? (decimal)Math.Pow(10, dp)
                    : 100m;

                if (request.Filters.Price.Min.HasValue)
                {
                    var minDisplay = request.Filters.Price.Min.Value / filterFactor;
                    queryParams.MinPrice = displayRate > 0m ? minDisplay / displayRate : minDisplay;
                }

                if (request.Filters.Price.Max.HasValue)
                {
                    var maxDisplay = request.Filters.Price.Max.Value / filterFactor;
                    queryParams.MaxPrice = displayRate > 0m ? maxDisplay / displayRate : maxDisplay;
                }
            }
            else
            {
                messages.Add(new
                {
                    type = ProtocolMessageTypes.Warning,
                    code = "price_filter_ignored",
                    content = "Price filter was ignored because context.currency was not specified."
                });
            }
        }

        // Category filter, before paging (OR logic per search_filters.json)
        var categories = (request.Filters?.Categories ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (categories.Count > 0)
        {
            queryParams.ProductRootKeys = await FindProductRootsInCategoriesAsync(categories, ct);
        }

        // The product query reads an empty list as no filter.
        var pageResult = queryParams.ProductRootKeys is { Count: 0 }
            ? new PaginatedList<Product>([], 0, page, limit)
            : await productService.QueryProducts(queryParams, ct);
        var groupedRoots = GroupByProductRoot(pageResult.Items);

        var responseCapabilities = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.CatalogSearch,
            businessCapabilities,
            agentIdentity);
        var includeFulfillment = responseCapabilities.ContainsKey(UcpExtensionNames.Fulfillment);

        var products = new List<object>(groupedRoots.Count);
        var requestedLanguage = NormalizeLanguageTag(request.Context?.Language);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        foreach (var g in groupedRoots)
        {
            var translation = await TryLoadTranslationAsync(g.Root.Id, requestedLanguage, ct);
            products.Add(MapProduct(
                g.Root,
                g.Variants,
                await FindStockAsync(g.Root, g.Variants, allowedWarehouseIds, ct),
                displayCurrency,
                storeCurrency,
                displayRate,
                publicBaseUrl,
                includeFulfillment,
                lookupCorrelations: null,
                translation: translation));
        }

        var hasNextPage = page < pageResult.TotalPages;
        var nextCursor = hasNextPage ? EncodeCursor(page * limit, limit) : null;

        var responsePayload = new
        {
            ucp = new UcpMetadata
            {
                Version = protocolVersion,
                Status = "success",
                Capabilities = responseCapabilities
            },
            products,
            pagination = new
            {
                cursor = nextCursor,
                has_next_page = hasNextPage,
                total_count = pageResult.TotalItems
            },
            messages = messages.Count > 0 ? messages : null
        };

        return ProtocolResponse.Ok(JsonSerializer.SerializeToNode(responsePayload, JsonOptions)!);
    }

    public async Task<ProtocolResponse> LookupAsync(
        UcpCatalogLookupRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default)
    {
        if (request.Ids == null || request.Ids.Count == 0)
        {
            return ProtocolResponse.BadRequest("At least one identifier is required in 'ids'.");
        }

        if (request.Ids.Count > MaxLookupIds)
        {
            return ProtocolResponse.BadRequest(
                $"Batch lookup supports at most {MaxLookupIds} identifiers per request (received {request.Ids.Count}).",
                ProtocolErrorCodes.RequestTooLarge);
        }

        var storeCurrency = GetStoreCurrency(runtimeSettings);
        var (displayCurrency, displayRate) = await ResolveCurrencyAsync(request.Context?.Currency, storeCurrency, ct);

        var responseCapabilities = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.CatalogLookup,
            businessCapabilities,
            agentIdentity);
        var includeFulfillment = responseCapabilities.ContainsKey(UcpExtensionNames.Fulfillment);

        var resolvedByRoot = new Dictionary<Guid, (ProductRoot Root, Dictionary<Guid, List<(string InputId, string Match)>> Correlations)>();
        var messages = new List<object>();

        foreach (var rawId in request.Ids)
        {
            var id = rawId?.Trim();
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var resolved = await ResolveIdentifierAsync(id, ct);
            if (resolved == null)
            {
                messages.Add(new
                {
                    type = ProtocolMessageTypes.Info,
                    code = ProtocolMessageCodes.NotFound,
                    content = $"Identifier '{id}' did not match any product or variant."
                });
                continue;
            }

            var (root, matchedVariant, matchType) = resolved.Value;
            if (!resolvedByRoot.TryGetValue(root.Id, out var bucket))
            {
                bucket = (root, new Dictionary<Guid, List<(string, string)>>());
                resolvedByRoot[root.Id] = bucket;
            }

            if (!bucket.Correlations.TryGetValue(matchedVariant.Id, out var corrList))
            {
                corrList = [];
                bucket.Correlations[matchedVariant.Id] = corrList;
            }

            if (!corrList.Any(c => string.Equals(c.InputId, id, StringComparison.Ordinal)))
            {
                corrList.Add((id, matchType));
            }
        }

        var products = new List<object>();
        var lookupLanguage = NormalizeLanguageTag(request.Context?.Language);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        await LoadStockRecordsAsync(resolvedByRoot.Values.Select(r => r.Root), ct);
        foreach (var (_, (root, correlations)) in resolvedByRoot)
        {
            var variants = (root.Products ?? [])
                .Where(v => correlations.ContainsKey(v.Id))
                .ToList();

            if (variants.Count == 0)
            {
                continue;
            }

            var translation = await TryLoadTranslationAsync(root.Id, lookupLanguage, ct);
            products.Add(MapProduct(
                root,
                variants,
                await FindStockAsync(root, variants, allowedWarehouseIds, ct),
                displayCurrency,
                storeCurrency,
                displayRate,
                publicBaseUrl,
                includeFulfillment,
                correlations,
                translation: translation));
        }

        var responsePayload = new
        {
            ucp = new UcpMetadata
            {
                Version = protocolVersion,
                Status = "success",
                Capabilities = responseCapabilities
            },
            products,
            messages = messages.Count > 0 ? messages : null
        };

        return ProtocolResponse.Ok(JsonSerializer.SerializeToNode(responsePayload, JsonOptions)!);
    }

    public async Task<ProtocolResponse> GetProductAsync(
        UcpCatalogGetProductRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            return ProtocolResponse.BadRequest("Product identifier 'id' is required.");
        }

        var responseCapabilities = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.CatalogLookup,
            businessCapabilities,
            agentIdentity);

        var resolved = await ResolveIdentifierAsync(request.Id.Trim(), ct);
        if (resolved == null)
        {
            // Per UCP v2026-08-25 catalog/rest.md: missing product returns error_response.json
            var errorResponse = new
            {
                ucp = new UcpMetadata
                {
                    Version = protocolVersion,
                    Status = "error",
                    Capabilities = responseCapabilities
                },
                messages = new[]
                {
                    new
                    {
                        type = ProtocolMessageTypes.Error,
                        code = ProtocolMessageCodes.NotFound,
                        severity = ProtocolMessageSeverities.Unrecoverable,
                        content = $"Product '{request.Id}' was not found."
                    }
                }
            };
            return ProtocolResponse.Ok(JsonSerializer.SerializeToNode(errorResponse, JsonOptions)!);
        }

        var (root, initialVariant, _) = resolved.Value;
        var allVariants = (root.Products ?? []).ToList();
        if (allVariants.Count == 0)
        {
            allVariants.Add(initialVariant);
        }

        var storeCurrency = GetStoreCurrency(runtimeSettings);
        var (displayCurrency, displayRate) = await ResolveCurrencyAsync(request.Context?.Currency, storeCurrency, ct);
        var includeFulfillment = responseCapabilities.ContainsKey(UcpExtensionNames.Fulfillment);

        // Compute interactive option narrowing & availability matrix
        var variantOptions = (root.ProductOptions ?? []).Where(o => o.IsVariant).ToList();
        var effectiveSelections = ResolveEffectiveSelections(variantOptions, allVariants, initialVariant, request.Selected, request.Preferences);
        var featuredVariant = FindBestMatchingVariant(variantOptions, allVariants, effectiveSelections) ?? initialVariant;

        // Place featured variant first per product.json ("First item is the featured variant")
        var orderedVariants = new List<Product> { featuredVariant };
        orderedVariants.AddRange(allVariants.Where(v => v.Id != featuredVariant.Id));

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        await LoadStockRecordsAsync([root], ct);
        var stockByVariant = await FindStockAsync(root, allVariants, allowedWarehouseIds, ct);
        var detailOptions = BuildDetailOptions(variantOptions, allVariants, stockByVariant, effectiveSelections);
        var selectedOutput = effectiveSelections
            .Select(kvp => new
            {
                name = kvp.Key,
                id = kvp.Value.Id,
                label = kvp.Value.Label
            })
            .ToList();

        var productTranslation = await TryLoadTranslationAsync(root.Id, NormalizeLanguageTag(request.Context?.Language), ct);
        var productObj = MapProduct(
            root,
            orderedVariants,
            stockByVariant,
            displayCurrency,
            storeCurrency,
            displayRate,
            publicBaseUrl,
            includeFulfillment,
            lookupCorrelations: null,
            detailOptionsOverride: detailOptions,
            effectiveSelectedOverride: selectedOutput.Count > 0 ? selectedOutput : null,
            translation: productTranslation);

        var responsePayload = new
        {
            ucp = new UcpMetadata
            {
                Version = protocolVersion,
                Status = "success",
                Capabilities = responseCapabilities
            },
            product = productObj
        };

        return ProtocolResponse.Ok(JsonSerializer.SerializeToNode(responsePayload, JsonOptions)!);
    }

    private async Task<bool> IsProductAllowedInActiveStoreAsync(Guid productRootId, CancellationToken ct)
    {
        var allowed = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        return allowed == null || allowed.Contains(productRootId);
    }

    private async Task<(ProductRoot Root, Product MatchedVariant, string MatchType)?> ResolveIdentifierAsync(
        string id,
        CancellationToken ct)
    {
        if (Guid.TryParse(id, out var guid))
        {
            // Try as variant ID first
            var variant = await productService.GetProduct(new GetProductParameters
            {
                ProductId = guid,
                IncludeProductRoot = true,
                IncludeProductWarehouses = true,
                NoTracking = true
            }, ct);

            if (variant != null)
            {
                var fullRoot = await productService.GetProductRoot(variant.ProductRootId, includeProducts: true, includeWarehouses: true, ct);
                if (fullRoot != null && fullRoot.IsCurrentlyPublished() && await IsProductAllowedInActiveStoreAsync(fullRoot.Id, ct))
                {
                    var matchInRoot = fullRoot.Products.FirstOrDefault(p => p.Id == variant.Id) ?? variant;
                    return (fullRoot, matchInRoot, "exact");
                }
            }

            // Try as ProductRoot ID
            var root = await productService.GetProductRoot(guid, includeProducts: true, includeWarehouses: true, ct);
            if (root != null && root.IsCurrentlyPublished() && root.Products.Count > 0 && await IsProductAllowedInActiveStoreAsync(root.Id, ct))
            {
                var featured = root.Products.FirstOrDefault(p => p.Default && p.AvailableForPurchase && p.CanPurchase)
                               ?? root.Products.FirstOrDefault(p => p.Default)
                               ?? root.Products.First();
                return (root, featured, "featured");
            }
        }

        // Try as root URL handle
        var byHandle = await productService.GetByRootUrlAsync(id, ct);
        if (byHandle != null && byHandle.IsCurrentlyPublished() && byHandle.Products.Count > 0 && await IsProductAllowedInActiveStoreAsync(byHandle.Id, ct))
        {
            var featured = byHandle.Products.FirstOrDefault(p => p.Default) ?? byHandle.Products.First();
            return (byHandle, featured, "featured");
        }

        // Try exact SKU search
        var skuSearch = await productService.QueryProducts(new ProductQueryParameters
        {
            Search = id,
            AmountPerPage = 10,
            AllVariants = true,
            IncludeProductWarehouses = true,
            PublishedOnly = true,
            NoTracking = true
        }, ct);

        var skuMatch = skuSearch.Items.FirstOrDefault(p =>
            string.Equals(p.Sku, id, StringComparison.OrdinalIgnoreCase));
        if (skuMatch != null)
        {
            var fullRoot = await productService.GetProductRoot(skuMatch.ProductRootId, includeProducts: true, includeWarehouses: true, ct);
            if (fullRoot != null && fullRoot.IsCurrentlyPublished() && await IsProductAllowedInActiveStoreAsync(fullRoot.Id, ct))
            {
                var matchInRoot = fullRoot.Products.FirstOrDefault(p => p.Id == skuMatch.Id) ?? skuMatch;
                return (fullRoot, matchInRoot, "exact");
            }
        }

        return null;
    }

    private async Task<ProductRootTranslationDto?> TryLoadTranslationAsync(
        Guid productRootId,
        string? culture,
        CancellationToken ct)
    {
        if (catalogLocalizationService == null || string.IsNullOrWhiteSpace(culture))
        {
            return null;
        }

        try
        {
            return await catalogLocalizationService.GetProductRootTranslationAsync(productRootId, culture, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to load UCP catalog translation for product root {ProductRootId} ({Culture}).", productRootId, culture);
            return null;
        }
    }

    private static string? NormalizeLanguageTag(string? rawLanguage)
    {
        if (string.IsNullOrWhiteSpace(rawLanguage))
        {
            return null;
        }

        var primary = rawLanguage
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split(';', 2)[0].Trim())
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && t != "*");

        return string.IsNullOrWhiteSpace(primary) ? null : primary;
    }

    private object MapProduct(
        ProductRoot root,
        IReadOnlyList<Product> variants,
        IReadOnlyDictionary<Guid, string> stockByVariant,
        string displayCurrency,
        string storeCurrency,
        decimal displayRate,
        string publicBaseUrl,
        bool includeFulfillment,
        Dictionary<Guid, List<(string InputId, string Match)>>? lookupCorrelations,
        object? detailOptionsOverride = null,
        object? effectiveSelectedOverride = null,
        ProductRootTranslationDto? translation = null)
    {
        var allVariants = root.Products is { Count: > 0 } ? root.Products.ToList() : variants.ToList();
        var effectiveVariantPrices = allVariants
            .Select(v => (Variant: v, Sale: v.GetEffectiveSalePricing()))
            .ToList();
        var minPrice = ConvertToMinorUnits(effectiveVariantPrices.Min(x => x.Sale.EffectivePrice), displayCurrency, storeCurrency, displayRate);
        var maxPrice = ConvertToMinorUnits(effectiveVariantPrices.Max(x => x.Sale.EffectivePrice), displayCurrency, storeCurrency, displayRate);

        var listPrices = effectiveVariantPrices
            .Where(x => x.Sale.IsOnSale && x.Sale.CompareAtPrice.HasValue && x.Sale.CompareAtPrice.Value > x.Sale.EffectivePrice)
            .Select(x => x.Sale.CompareAtPrice!.Value)
            .ToList();

        object? listPriceRange = listPrices.Count > 0
            ? new
            {
                min = new { amount = ConvertToMinorUnits(listPrices.Min(), displayCurrency, storeCurrency, displayRate), currency = displayCurrency },
                max = new { amount = ConvertToMinorUnits(listPrices.Max(), displayCurrency, storeCurrency, displayRate), currency = displayCurrency }
            }
            : null;

        var variantOptions = (root.ProductOptions ?? []).Where(o => o.IsVariant).ToList();
        var optionsOutput = detailOptionsOverride ?? (variantOptions.Count > 0
            ? variantOptions.Select(o => new
            {
                name = o.Name ?? o.Alias ?? "Option",
                values = (o.ProductOptionValues ?? []).Select(v => new
                {
                    id = v.Id.ToString(),
                    label = v.Name ?? v.Id.ToString()
                }).ToList()
            }).ToList()
            : null);

        var effectiveRootName = !string.IsNullOrWhiteSpace(translation?.RootName)
            ? translation.RootName
            : root.RootName;
        var effectiveRootUrl = !string.IsNullOrWhiteSpace(translation?.RootUrl)
            ? translation.RootUrl
            : root.RootUrl;
        var effectiveMetaDesc = !string.IsNullOrWhiteSpace(translation?.MetaDescription)
            ? translation.MetaDescription
            : root.MetaDescription;
        var effectiveDesc = !string.IsNullOrWhiteSpace(translation?.Description)
            ? translation.Description
            : root.Description;

        var categories = BuildCategories(root);
        var media = BuildMedia(root.RootImages, publicBaseUrl, effectiveRootName);
        var rootDescPlain = !string.IsNullOrWhiteSpace(effectiveMetaDesc)
            ? effectiveMetaDesc
            : (!string.IsNullOrWhiteSpace(effectiveDesc) ? StripHtml(effectiveDesc) : (effectiveRootName ?? "Product"));

        var mappedVariants = variants.Select(v => MapVariant(
            root,
            v,
            stockByVariant[v.Id],
            variantOptions,
            displayCurrency,
            storeCurrency,
            displayRate,
            publicBaseUrl,
            includeFulfillment,
            lookupCorrelations != null && lookupCorrelations.TryGetValue(v.Id, out var corr) ? corr : null)).ToList();

        var productUrl = !string.IsNullOrWhiteSpace(effectiveRootUrl)
            ? BuildAbsoluteUrl(publicBaseUrl, effectiveRootUrl)
            : null;

        return new
        {
            id = root.Id.ToString(),
            handle = string.IsNullOrWhiteSpace(effectiveRootUrl) ? null : effectiveRootUrl.Trim('/'),
            title = effectiveRootName ?? variants.FirstOrDefault()?.Name ?? "Product",
            description = new { plain = rootDescPlain },
            url = productUrl,
            categories = categories.Count > 0 ? categories : null,
            price_range = new
            {
                min = new { amount = minPrice, currency = displayCurrency },
                max = new { amount = maxPrice, currency = displayCurrency }
            },
            list_price_range = listPriceRange,
            media = media.Count > 0 ? media : null,
            selected = effectiveSelectedOverride,
            options = optionsOutput,
            variants = mappedVariants
        };
    }

    private const string InStock = "in_stock";
    private const string OnBackorder = "backorder";
    private const string OutOfStock = "out_of_stock";
    private const string Discontinued = "discontinued";

    private static bool IsAvailable(string? stock) => stock is InStock or OnBackorder;

    /// <summary>
    /// Adds the stock records, which a product root that is read by ID comes without.
    /// </summary>
    private async Task LoadStockRecordsAsync(IEnumerable<ProductRoot> roots, CancellationToken ct)
    {
        var variants = roots.SelectMany(root => root.Products ?? []).ToList();
        var records = (await productService.GetVariantsByIds(variants.Select(v => v.Id), ct)).ToDictionary(v => v.Id, v => v.ProductWarehouses);
        foreach (var variant in variants)
        {
            variant.ProductWarehouses = records.GetValueOrDefault(variant.Id) ?? [];
        }
    }

    /// <summary>
    /// The availability of each variant, as the shop shows it to shoppers.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, string>> FindStockAsync(
        ProductRoot root,
        IReadOnlyList<Product> variants,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var variant in variants)
        {
            if (!variant.CanPurchase)
            {
                result[variant.Id] = Discontinued;
                continue;
            }

            if (!variant.AvailableForPurchase)
            {
                result[variant.Id] = OutOfStock;
                continue;
            }

            var stock = await StorefrontCatalogService.ComputeVariantStockAsync(
                root, variant, allowedWarehouseIds, productBundleService, ct);
            result[variant.Id] = stock.InStock ? InStock : stock.IsBackorderAvailable ? OnBackorder : OutOfStock;
        }

        return result;
    }

    private object MapVariant(
        ProductRoot root,
        Product variant,
        string stock,
        IReadOnlyList<ProductOption> variantOptions,
        string displayCurrency,
        string storeCurrency,
        decimal displayRate,
        string publicBaseUrl,
        bool includeFulfillment,
        List<(string InputId, string Match)>? correlations)
    {
        var variantSale = variant.GetEffectiveSalePricing();
        var priceMinor = ConvertToMinorUnits(variantSale.EffectivePrice, displayCurrency, storeCurrency, displayRate);
        object? listPrice = variantSale.IsOnSale && variantSale.CompareAtPrice.HasValue && variantSale.CompareAtPrice.Value > variantSale.EffectivePrice
            ? new
            {
                amount = ConvertToMinorUnits(variantSale.CompareAtPrice.Value, displayCurrency, storeCurrency, displayRate),
                currency = displayCurrency
            }
            : null;

        var isAvailable = IsAvailable(stock);

        var selectedOpts = ResolveVariantSelectedOptions(variant, variantOptions);
        var variantMedia = BuildMedia(variant.Images, publicBaseUrl, variant.Name ?? root.RootName);
        var descPlain = !string.IsNullOrWhiteSpace(variant.ShoppingFeedDescription)
            ? variant.ShoppingFeedDescription
            : (!string.IsNullOrWhiteSpace(root.MetaDescription) ? root.MetaDescription : (variant.Name ?? root.RootName ?? "Variant"));

        var barcodes = !string.IsNullOrWhiteSpace(variant.Gtin)
            ? new[] { new { type = "GTIN", value = variant.Gtin } }
            : null;

        object? fulfillmentPreview = null;
        if (includeFulfillment)
        {
            fulfillmentPreview = new
            {
                methods = new[]
                {
                    new
                    {
                        type = root.IsDigitalProduct ? "digital" : ProtocolFulfillmentTypes.Shipping,
                        description = new
                        {
                            plain = root.IsDigitalProduct ? "Digital download delivery" : "Standard shipping available"
                        },
                        availability = new
                        {
                            available = isAvailable,
                            status = stock
                        }
                    }
                }
            };
        }

        return new
        {
            id = variant.Id.ToString(),
            sku = string.IsNullOrWhiteSpace(variant.Sku) ? null : variant.Sku,
            barcodes,
            handle = string.IsNullOrWhiteSpace(variant.Url) ? null : variant.Url.Trim('/'),
            title = variant.ShoppingFeedTitle ?? variant.Name ?? root.RootName ?? "Variant",
            description = new { plain = descPlain },
            url = !string.IsNullOrWhiteSpace(variant.Url) ? BuildAbsoluteUrl(publicBaseUrl, variant.Url) : null,
            price = new { amount = priceMinor, currency = displayCurrency },
            list_price = listPrice,
            availability = new
            {
                available = isAvailable,
                status = stock
            },
            options = selectedOpts.Count > 0 ? selectedOpts : null,
            media = variantMedia.Count > 0 ? variantMedia : null,
            fulfillment = fulfillmentPreview,
            inputs = correlations is { Count: > 0 }
                ? correlations.Select(c => new { id = c.InputId, match = c.Match }).ToList()
                : null
        };
    }

    private static List<object> ResolveVariantSelectedOptions(Product variant, IReadOnlyList<ProductOption> variantOptions)
    {
        if (string.IsNullOrWhiteSpace(variant.VariantOptionsKey) || variantOptions.Count == 0)
        {
            return [];
        }

        var keyIds = variant.VariantOptionsKey
            .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selected = new List<object>();
        foreach (var option in variantOptions)
        {
            var matchedValue = (option.ProductOptionValues ?? [])
                .FirstOrDefault(v => keyIds.Contains(v.Id.ToString()));
            if (matchedValue != null)
            {
                selected.Add(new
                {
                    name = option.Name ?? option.Alias ?? "Option",
                    id = matchedValue.Id.ToString(),
                    label = matchedValue.Name ?? matchedValue.Id.ToString()
                });
            }
        }

        return selected;
    }

    private static Dictionary<string, (string Id, string Label)> ResolveEffectiveSelections(
        IReadOnlyList<ProductOption> variantOptions,
        IReadOnlyList<Product> variants,
        Product defaultVariant,
        List<UcpCatalogSelectedOptionDto>? requestedSelections,
        List<string>? preferences)
    {
        var result = new Dictionary<string, (string Id, string Label)>(StringComparer.OrdinalIgnoreCase);
        if (variantOptions.Count == 0)
        {
            return result;
        }

        if (requestedSelections is { Count: > 0 })
        {
            foreach (var sel in requestedSelections)
            {
                if (string.IsNullOrWhiteSpace(sel.Name))
                {
                    continue;
                }

                var opt = variantOptions.FirstOrDefault(o =>
                    string.Equals(o.Name, sel.Name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(o.Alias, sel.Name, StringComparison.OrdinalIgnoreCase));
                if (opt == null)
                {
                    continue;
                }

                var val = (opt.ProductOptionValues ?? []).FirstOrDefault(v =>
                    (!string.IsNullOrWhiteSpace(sel.Id) && string.Equals(v.Id.ToString(), sel.Id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(sel.Label) && string.Equals(v.Name, sel.Label, StringComparison.OrdinalIgnoreCase)));

                if (val != null)
                {
                    result[opt.Name ?? opt.Alias ?? sel.Name] = (val.Id.ToString(), val.Name ?? val.Id.ToString());
                }
            }

            // If no exact variant matches all selections, relax according to preferences order (drop from end)
            if (result.Count > 0 && FindBestMatchingVariant(variantOptions, variants, result) == null)
            {
                var relaxOrder = preferences is { Count: > 0 }
                    ? preferences.AsEnumerable().Reverse().ToList()
                    : result.Keys.Reverse().ToList();

                foreach (var dropKey in relaxOrder)
                {
                    if (result.Remove(dropKey) && FindBestMatchingVariant(variantOptions, variants, result) != null)
                    {
                        break;
                    }
                }
            }
        }

        // Fill unselected axes from default/featured variant
        var anchorVariant = FindBestMatchingVariant(variantOptions, variants, result) ?? defaultVariant;
        var anchorKeys = (anchorVariant.VariantOptionsKey ?? string.Empty)
            .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var opt in variantOptions)
        {
            var optName = opt.Name ?? opt.Alias ?? "Option";
            if (result.ContainsKey(optName))
            {
                continue;
            }

            var val = (opt.ProductOptionValues ?? []).FirstOrDefault(v => anchorKeys.Contains(v.Id.ToString()))
                      ?? opt.ProductOptionValues?.FirstOrDefault();
            if (val != null)
            {
                result[optName] = (val.Id.ToString(), val.Name ?? val.Id.ToString());
            }
        }

        return result;
    }

    private static Product? FindBestMatchingVariant(
        IReadOnlyList<ProductOption> variantOptions,
        IReadOnlyList<Product> variants,
        Dictionary<string, (string Id, string Label)> selections)
    {
        if (selections.Count == 0)
        {
            return variants.FirstOrDefault(v => v.Default) ?? variants.FirstOrDefault();
        }

        var requiredValueIds = selections.Values.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return variants.FirstOrDefault(v =>
        {
            var keys = (v.VariantOptionsKey ?? string.Empty)
                .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return requiredValueIds.IsSubsetOf(keys);
        });
    }

    private static object? BuildDetailOptions(
        IReadOnlyList<ProductOption> variantOptions,
        IReadOnlyList<Product> variants,
        IReadOnlyDictionary<Guid, string> stockByVariant,
        Dictionary<string, (string Id, string Label)> effectiveSelections)
    {
        if (variantOptions.Count == 0)
        {
            return null;
        }

        return variantOptions.Select(opt =>
        {
            var optName = opt.Name ?? opt.Alias ?? "Option";
            var otherSelections = effectiveSelections
                .Where(kvp => !string.Equals(kvp.Key, optName, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => kvp.Value.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var values = (opt.ProductOptionValues ?? []).Select(val =>
            {
                var candidateIds = new HashSet<string>(otherSelections, StringComparer.OrdinalIgnoreCase)
                {
                    val.Id.ToString()
                };

                var matching = variants.Where(v =>
                {
                    var keys = (v.VariantOptionsKey ?? string.Empty)
                        .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    return candidateIds.IsSubsetOf(keys);
                }).ToList();

                return new
                {
                    id = val.Id.ToString(),
                    label = val.Name ?? val.Id.ToString(),
                    exists = matching.Count > 0,
                    available = matching.Any(m => IsAvailable(stockByVariant.GetValueOrDefault(m.Id)))
                };
            }).ToList();

            return new
            {
                name = optName,
                values
            };
        }).ToList();
    }

    private static List<(ProductRoot Root, List<Product> Variants)> GroupByProductRoot(IEnumerable<Product> items)
    {
        var result = new Dictionary<Guid, (ProductRoot Root, List<Product> Variants)>();
        foreach (var item in items)
        {
            if (item.ProductRoot == null)
            {
                continue;
            }

            if (!result.TryGetValue(item.ProductRootId, out var entry))
            {
                var variants = item.ProductRoot.Products is { Count: > 0 }
                    ? item.ProductRoot.Products.ToList()
                    : [item];
                result[item.ProductRootId] = (item.ProductRoot, variants);
            }
            else if (!entry.Variants.Any(v => v.Id == item.Id))
            {
                entry.Variants.Add(item);
            }
        }

        return result.Values.ToList();
    }

    private static List<object> BuildCategories(ProductRoot root)
    {
        var categories = new List<object>();

        if (!string.IsNullOrWhiteSpace(root.GoogleShoppingFeedCategory))
        {
            categories.Add(new { value = root.GoogleShoppingFeedCategory, taxonomy = "google_product_category" });
        }

        if (root.ProductType != null && !string.IsNullOrWhiteSpace(root.ProductType.Name))
        {
            categories.Add(new { value = root.ProductType.Name, taxonomy = "merchant" });
        }

        if (root.Collections != null)
        {
            foreach (var col in root.Collections)
            {
                if (!string.IsNullOrWhiteSpace(col.Name))
                {
                    categories.Add(new { value = col.Name, taxonomy = "merchant" });
                }
            }
        }

        return categories;
    }

    /// <summary>
    /// The products with one of these categories, as <see cref="BuildCategories"/> lists them, or with that product type alias.
    /// The names are compared here, because SQLite only ignores the case of the letters A to Z.
    /// </summary>
    private async Task<List<Guid>> FindProductRootsInCategoriesAsync(HashSet<string> categories, CancellationToken ct)
    {
        if (efCoreScopeProvider == null)
        {
            throw new InvalidOperationException("The category filter needs the database.");
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var productRootIds = await scope.ExecuteWithContextAsync(async db =>
        {
            var googleCategories = (await db.RootProducts
                    .Where(r => r.GoogleShoppingFeedCategory != null)
                    .Select(r => r.GoogleShoppingFeedCategory!)
                    .Distinct()
                    .ToListAsync(ct))
                .Where(categories.Contains)
                .ToList();
            var productTypeIds = (await db.ProductTypes.Select(t => new { t.Id, t.Name, t.Alias }).ToListAsync(ct))
                .Where(t => (t.Name != null && categories.Contains(t.Name)) || (t.Alias != null && categories.Contains(t.Alias)))
                .Select(t => t.Id)
                .ToList();
            var collectionIds = (await db.ProductCollections.Select(c => new { c.Id, c.Name }).ToListAsync(ct))
                .Where(c => c.Name != null && categories.Contains(c.Name))
                .Select(c => c.Id)
                .ToList();

            return googleCategories.Count + productTypeIds.Count + collectionIds.Count == 0
                ? []
                : await db.RootProducts
                    .Where(r => (r.GoogleShoppingFeedCategory != null && googleCategories.Contains(r.GoogleShoppingFeedCategory)) ||
                                productTypeIds.Contains(r.ProductTypeId) ||
                                r.Collections.Any(c => collectionIds.Contains(c.Id)))
                    .Select(r => r.Id)
                    .ToListAsync(ct);
        });
        scope.Complete();
        return productRootIds;
    }

    private static List<object> BuildMedia(IReadOnlyList<string>? imageRefs, string publicBaseUrl, string? altText)
    {
        if (imageRefs == null || imageRefs.Count == 0)
        {
            return [];
        }

        var media = new List<object>();
        foreach (var img in imageRefs)
        {
            if (string.IsNullOrWhiteSpace(img))
            {
                continue;
            }

            if (Uri.TryCreate(img.Trim(), UriKind.Absolute, out var abs) &&
                (abs.Scheme == Uri.UriSchemeHttps || abs.Scheme == Uri.UriSchemeHttp))
            {
                media.Add(new
                {
                    type = "image",
                    url = abs.AbsoluteUri,
                    alt_text = string.IsNullOrWhiteSpace(altText) ? null : altText
                });
            }
            else if (img.StartsWith('/'))
            {
                media.Add(new
                {
                    type = "image",
                    url = img.TrimStart().StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
                        ? StoreUrlHelper.BuildOriginRootUrl(publicBaseUrl, img)
                        : BuildAbsoluteUrl(publicBaseUrl, img),
                    alt_text = string.IsNullOrWhiteSpace(altText) ? null : altText
                });
            }
        }

        return media;
    }

    private static string BuildAbsoluteUrl(string publicBaseUrl, string path)
        => StoreUrlHelper.BuildStorefrontUrl(publicBaseUrl, path);

    private string GetStoreCurrency(MerchelloStoreRuntimeSettings? runtimeSettings)
        => !string.IsNullOrWhiteSpace(runtimeSettings?.Merchello.StoreCurrencyCode)
            ? runtimeSettings.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant()
            : merchelloSettings.Value.StoreCurrencyCode.Trim().ToUpperInvariant();

    private async Task<(string Currency, decimal Rate)> ResolveCurrencyAsync(
        string? requestedCurrency,
        string storeCurrency,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestedCurrency))
        {
            return (storeCurrency, 1m);
        }

        var normalized = requestedCurrency.Trim().ToUpperInvariant();
        if (string.Equals(normalized, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (storeCurrency, 1m);
        }

        if (exchangeRateCache != null)
        {
            var rate = await exchangeRateCache.GetRateAsync(storeCurrency, normalized, ct);
            if (rate is > 0m)
            {
                return (normalized, rate.Value);
            }

            logger.LogDebug("No exchange rate {From}->{To} for catalog query; using store currency.", storeCurrency, normalized);
        }

        return (storeCurrency, 1m);
    }

    private long ConvertToMinorUnits(decimal storeAmount, string displayCurrency, string storeCurrency, decimal displayRate)
    {
        var amount = string.Equals(displayCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase)
            ? storeAmount
            : currencyService.Round(storeAmount * displayRate, displayCurrency);
        return currencyService.ToMinorUnits(amount, displayCurrency);
    }

    private static string EncodeCursor(int offset, int limit)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"o:{offset}:{limit}"));

    /// <summary>
    /// Older cursors have no page size. They still work with the limit of the request.
    /// </summary>
    private static (int Offset, int? Limit) DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return (0, null);
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(cursor.Trim()));
            var parts = decoded.Split(':');
            if (parts.Length is 2 or 3 && parts[0] == "o" && int.TryParse(parts[1], out var offset) && offset >= 0)
            {
                return (offset, parts.Length == 3 && int.TryParse(parts[2], out var limit) ? limit : null);
            }
        }
        catch
        {
            // Ignore invalid cursor and start from 0
        }

        return (0, null);
    }

    private static string StripHtml(string html)
    {
        var sb = new StringBuilder(html.Length);
        var insideTag = false;
        foreach (var ch in html)
        {
            if (ch == '<') { insideTag = true; continue; }
            if (ch == '>') { insideTag = false; continue; }
            if (!insideTag) sb.Append(ch);
        }

        return sb.ToString().Trim();
    }
}
