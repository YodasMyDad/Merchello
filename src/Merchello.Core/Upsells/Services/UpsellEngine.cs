using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;

// ReSharper disable ConditionIsAlwaysTrueOrFalseAccordingToNullableReferenceTypes

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Core evaluation engine: loads active rules, matches triggers, fetches recommendation products,
/// applies filter matching, region filtering, and deduplication.
/// </summary>
public class UpsellEngine(
    IUpsellService upsellService,
    IProductService productService,
    IInvoiceService invoiceService,
    IUpsellContextBuilder upsellContextBuilder,
    ICurrencyService currencyService,
    ITaxService taxService,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptions<UpsellSettings> upsellSettings,
    ILogger<UpsellEngine> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICustomerSegmentService? customerSegmentService = null,
    IPriceResolutionService? priceResolutionService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerService? customerService = null,
    IMemberService? memberService = null,
    IMemberGroupService? memberGroupService = null,
    IStorefrontContextService? storefrontContextService = null) : IUpsellEngine
{
    private readonly UpsellSettings _settings = upsellSettings.Value;
    private readonly MerchelloSettings _storeSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <inheritdoc />
    public async Task<List<UpsellSuggestion>> GetSuggestionsAsync(UpsellContext context, CancellationToken ct = default)
    {
        if (context.LineItems.Count == 0)
            return [];

        List<UpsellRule> activeRules;
        if (context.AutoAddOnly)
        {
            var allActive = await upsellService.GetActiveUpsellRulesAsync(ct);
            activeRules = allActive.Where(r => r.AutoAddToBasket).ToList();
        }
        else
        {
            var location = context.Location ?? UpsellDisplayLocation.All;
            activeRules = await upsellService.GetActiveUpsellRulesForLocationAsync(location, ct);
        }

        if (activeRules.Count == 0)
            return [];

        return await EvaluateRulesAsync(activeRules, context, ct);
    }

    /// <inheritdoc />
    public async Task<List<UpsellSuggestion>> GetSuggestionsForLocationAsync(
        UpsellContext context,
        UpsellDisplayLocation location,
        CancellationToken ct = default)
    {
        if (context.LineItems.Count == 0)
            return [];

        context.Location = location;
        var activeRules = context.AutoAddOnly
            ? (await upsellService.GetActiveUpsellRulesAsync(ct)).Where(r => r.AutoAddToBasket).ToList()
            : await upsellService.GetActiveUpsellRulesForLocationAsync(location, ct);

        if (activeRules.Count == 0)
            return [];

        return await EvaluateRulesAsync(activeRules, context, ct);
    }

    /// <inheritdoc />
    public Task<List<UpsellSuggestion>> GetSuggestionsForInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
        => GetSuggestionsForInvoiceLocationAsync(invoiceId, UpsellDisplayLocation.Email, ct);

    /// <inheritdoc />
    public async Task<List<UpsellSuggestion>> GetSuggestionsForInvoiceLocationAsync(
        Guid invoiceId,
        UpsellDisplayLocation location,
        CancellationToken ct = default)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
            return [];

        var orderLineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue || li.LineItemType == LineItemType.Addon)
            .ToList() ?? [];

        if (orderLineItems.Count == 0)
            return [];

        var activeRules = await upsellService.GetActiveUpsellRulesForLocationAsync(location, ct);
        if (activeRules.Count == 0)
            return [];

        var lineItems = await upsellContextBuilder.BuildLineItemsAsync(orderLineItems, ct);
        if (lineItems.Count == 0)
            return [];

        var context = new UpsellContext
        {
            CustomerId = invoice.CustomerId,
            MarketId = invoice.MarketId,
            IsForPlacedOrder = true,
            LineItems = lineItems,
            CountryCode = invoice.ShippingAddress?.CountryCode,
            RegionCode = invoice.ShippingAddress?.CountyState?.RegionCode,
            Location = location,
            DisplayContext = await InvoiceOfferDisplayContext.CreateAsync(
                invoice, await GetEffectiveStoreSettingsAsync(ct), currencyService, storefrontContextService, ct)
        };

        return await EvaluateRulesAsync(activeRules, context, ct);
    }

    /// <inheritdoc />
    public async Task<List<UpsellSuggestion>> GetSuggestionsForProductAsync(Guid productId, CancellationToken ct = default)
    {
        var syntheticLineItem = await upsellContextBuilder.BuildLineItemAsync(
            productId,
            1,
            0m,
            ct);
        if (syntheticLineItem == null)
            return [];

        var context = new UpsellContext
        {
            LineItems = [syntheticLineItem],
            Location = UpsellDisplayLocation.ProductPage
        };

        var activeRules = await upsellService.GetActiveUpsellRulesForLocationAsync(UpsellDisplayLocation.ProductPage, ct);
        if (activeRules.Count == 0)
            return [];

        return await EvaluateRulesAsync(activeRules, context, ct);
    }

    // =====================================================
    // Core Evaluation Pipeline
    // =====================================================

    private async Task<List<UpsellSuggestion>> EvaluateRulesAsync(
        List<UpsellRule> rules,
        UpsellContext context,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var suggestions = new List<UpsellSuggestion>();
        UpsellPricingAudience? audience = null;
        var effectiveCountryCode = string.IsNullOrWhiteSpace(context.CountryCode)
            ? null
            : context.CountryCode.Trim();
        var effectiveRegionCode = string.IsNullOrWhiteSpace(context.RegionCode)
            ? null
            : context.RegionCode.Trim();
        var displayContext = await ResolveDisplayContextAsync(context, ct);
        var useAbsoluteUrls = context.Location == UpsellDisplayLocation.Email;

        // Pre-filter by mode / auto-add BEFORE evaluation and BEFORE MaxSuggestionsPerLocation capping
        // so Checkout, PostPurchase, Confirmation, and AutoAdd rules never starve each other.
        var scopedRules = rules.AsEnumerable();
        if (context.AutoAddOnly)
        {
            scopedRules = scopedRules.Where(r => r.AutoAddToBasket);
        }
        else if (context.CheckoutModeFilter.HasValue)
        {
            scopedRules = scopedRules.Where(r => r.CheckoutMode == context.CheckoutModeFilter.Value);
        }
        else if (context.Location is UpsellDisplayLocation.Checkout or UpsellDisplayLocation.Confirmation)
        {
            // PostPurchase rules belong exclusively to the post-purchase one-click flow, not in-checkout or regular confirmation slots
            scopedRules = scopedRules.Where(r => r.CheckoutMode != CheckoutUpsellMode.PostPurchase);
        }

        var candidateRules = scopedRules.ToList();
        if (candidateRules.Count == 0)
            return [];

        // Step 1: Resolve customer segments if needed, then filter by schedule and eligibility
        var customerSegmentIds = context.CustomerSegmentIds;
        if (customerSegmentIds == null &&
            customerSegmentService != null &&
            context.CustomerId.HasValue &&
            context.CustomerId.Value != Guid.Empty &&
            candidateRules.Any(r => r.EligibilityRules.Any(e => e.EligibilityType == UpsellEligibilityType.CustomerSegments)))
        {
            customerSegmentIds = await customerSegmentService.GetCustomerSegmentIdsAsync(context.CustomerId.Value, ct);
        }

        var eligibleRules = candidateRules
            .Where(r => IsWithinSchedule(r, now))
            .Where(r => IsEligible(r, context, customerSegmentIds))
            .ToList();

        if (eligibleRules.Count == 0)
            return [];

        // Step 2: Trigger matching — collect matched rules with their matching line items
        var matchedRules = new List<(UpsellRule Rule, List<UpsellContextLineItem> MatchingLineItems, Dictionary<Guid, HashSet<Guid>> ExtractedFilters)>();

        foreach (var rule in eligibleRules)
        {
            var triggerRules = rule.TriggerRules;
            if (triggerRules.Count == 0) continue;

            if (!UpsellTriggerMatcher.DoesBasketMatchTriggerRules(context.LineItems, triggerRules))
                continue;

            var matchingLineItems = UpsellTriggerMatcher.GetMatchingLineItems(context.LineItems, triggerRules);
            var extractedFilters = UpsellTriggerMatcher.ExtractFilterValues(matchingLineItems, triggerRules);

            matchedRules.Add((rule, matchingLineItems, extractedFilters));
        }

        if (matchedRules.Count == 0)
            return [];

        // Step 3: Batch product fetching — partition by (Type, Ids, SortBy, AllVariants) so sibling rules never clobber sorting
        var allRecommendationCriteria = CollectRecommendationCriteria(matchedRules);
        var includeProductFilters = matchedRules.Any(m =>
            m.Rule.RecommendationRules.Any(r =>
                r.RecommendationType == UpsellRecommendationType.ProductFilters ||
                r.MatchTriggerFilters));
        // Always include product warehouses so tracked stock availability can be verified accurately
        var includeWarehouses = true;
        // Also the linked warehouses, because checkout sells only from those
        var includeRootWarehouses = true;
        var includeVariants = context.Location != UpsellDisplayLocation.Email;

        var productsByCriteriaKey = allRecommendationCriteria.Count == 0
            ? new Dictionary<string, List<Product>>(StringComparer.Ordinal)
            : await BatchFetchRecommendationProductsAsync(
                allRecommendationCriteria,
                includeProductFilters,
                includeWarehouses,
                includeRootWarehouses,
                includeVariants,
                ct);

        // Step 4: Per-rule product filtering, deduplication, sorting, and truncation
        var basketProductIds = context.LineItems
            .Where(li => !li.IsAddon && li.ProductId != Guid.Empty)
            .Select(li => li.ProductId)
            .ToHashSet();
        var basketProductRootIds = context.LineItems
            .Where(li => !li.IsAddon && li.ProductRootId != Guid.Empty)
            .Select(li => li.ProductRootId)
            .ToHashSet();

        foreach (var (rule, matchingLineItems, extractedFilters) in matchedRules)
        {
            if (rule.RecommendationRules.Count == 0)
            {
                suggestions.Add(new UpsellSuggestion
                {
                    UpsellRuleId = rule.Id,
                    Heading = rule.Heading,
                    Message = rule.Message,
                    Priority = rule.Priority,
                    CheckoutMode = rule.CheckoutMode,
                    DefaultChecked = rule.DefaultChecked,
                    AutoAddToBasket = rule.AutoAddToBasket,
                    DisplayStyles = rule.DisplayStyles,
                    Products = [],
                    TriggerProductIds = matchingLineItems.Select(li => li.ProductId).Distinct().ToList()
                });
                continue;
            }

            // Collect and apply per-recommendation-rule filter matching BEFORE root deduplication
            var candidateProducts = GetCandidateProductsForRule(rule, productsByCriteriaKey, extractedFilters);

            // Region filtering
            if (effectiveCountryCode != null)
            {
                candidateProducts = candidateProducts
                    .Where(p => CanServeRegion(p, effectiveCountryCode, effectiveRegionCode))
                    .ToList();
            }

            // Suppress if in cart
            var isAlreadyInCart = false;
            if (rule.SuppressIfInCart)
            {
                var notInCart = candidateProducts
                    .Where(p => !basketProductIds.Contains(p.Id) && !basketProductRootIds.Contains(p.ProductRootId))
                    .ToList();
                isAlreadyInCart = notInCart.Count < candidateProducts.Count;
                candidateProducts = notInCart;
            }

            // Remove unavailable or out-of-stock tracked products
            candidateProducts = candidateProducts
                .Where(p => p.AvailableForPurchase &&
                            p.CanPurchase &&
                            HasAvailableStock(p, effectiveCountryCode, effectiveRegionCode))
                .ToList();

            // Sort before deduplicating by root so the highest-ranked eligible variant wins per ProductRoot
            candidateProducts = SortProducts(candidateProducts, rule.SortBy);

            // Deduplicate by ProductRootId AFTER filter/region/availability/stock checks
            var seenRoots = new HashSet<Guid>();
            candidateProducts = candidateProducts
                .Where(p => seenRoots.Add(p.ProductRootId))
                .ToList();

            // An auto-add rule still applies when there is nothing left to add because the shopper has the product
            if (candidateProducts.Count == 0 && !(context.AutoAddOnly && isAlreadyInCart))
                continue;

            // Take MaxProducts
            candidateProducts = candidateProducts.Take(rule.MaxProducts).ToList();

            // Build suggestion
            var mappedProducts = new List<UpsellProduct>();
            foreach (var p in candidateProducts)
            {
                audience ??= await ResolvePricingAudienceAsync(context, customerSegmentIds, ct);
                mappedProducts.Add(await MapToUpsellProductAsync(p, displayContext, audience, useAbsoluteUrls, effectiveCountryCode, effectiveRegionCode, ct));
            }

            suggestions.Add(new UpsellSuggestion
            {
                UpsellRuleId = rule.Id,
                Heading = rule.Heading,
                Message = rule.Message,
                Priority = rule.Priority,
                CheckoutMode = rule.CheckoutMode,
                DefaultChecked = rule.DefaultChecked,
                AutoAddToBasket = rule.AutoAddToBasket,
                DisplayStyles = rule.DisplayStyles,
                Products = mappedProducts,
                TriggerProductIds = matchingLineItems.Select(li => li.ProductId).Distinct().ToList()
            });
        }

        // Step 5: Sort by priority and apply global cap (AutoAddOnly evaluates all matching auto-add rules)
        var ordered = suggestions.OrderBy(s => s.Priority);
        return context.AutoAddOnly
            ? ordered.ToList()
            : ordered.Take(_settings.MaxSuggestionsPerLocation).ToList();
    }

    // =====================================================
    // Schedule & Eligibility
    // =====================================================

    private static bool IsWithinSchedule(UpsellRule rule, DateTime now)
    {
        if (rule.StartsAt > now) return false;
        if (rule.EndsAt.HasValue && rule.EndsAt.Value <= now) return false;
        return true;
    }

    private static bool IsEligible(
        UpsellRule rule,
        UpsellContext context,
        IReadOnlyCollection<Guid>? customerSegmentIds)
    {
        var eligibilityRules = rule.EligibilityRules;
        if (eligibilityRules.Count == 0) return true;

        foreach (var eligibility in eligibilityRules)
        {
            if (eligibility.EligibilityType == UpsellEligibilityType.AllCustomers)
                return true;

            var eligibilityIds = eligibility.GetEligibilityIdsList();
            if (eligibilityIds.Count == 0) continue;

            if (eligibility.EligibilityType == UpsellEligibilityType.CustomerSegments
                && customerSegmentIds != null)
            {
                if (eligibilityIds.Any(id => customerSegmentIds.Contains(id)))
                    return true;
            }

            if (eligibility.EligibilityType == UpsellEligibilityType.SpecificCustomers
                && context.CustomerId.HasValue)
            {
                if (eligibilityIds.Contains(context.CustomerId.Value))
                    return true;
            }
        }

        return false;
    }

    // =====================================================
    // Batch Product Fetching
    // =====================================================

    private static string BuildCriteriaKey(
        UpsellRecommendationType type,
        List<Guid> sortedDistinctIds,
        UpsellSortBy sortBy,
        bool requiresAllVariants) =>
        $"{(int)type}:{(int)sortBy}:{(requiresAllVariants ? 1 : 0)}:{string.Join(",", sortedDistinctIds)}";

    private static List<RecommendationCriteria> CollectRecommendationCriteria(
        List<(UpsellRule Rule, List<UpsellContextLineItem> MatchingLineItems, Dictionary<Guid, HashSet<Guid>> ExtractedFilters)> matchedRules)
    {
        // Partition criteria by (Type, SortBy, AllVariants, SortedDistinctIds) so rules never starve or clobber each other.
        var criteriaByKey = new Dictionary<string, RecommendationCriteriaBuilder>(StringComparer.Ordinal);

        foreach (var (rule, _, _) in matchedRules)
        {
            foreach (var recRule in rule.RecommendationRules)
            {
                var ids = recRule.GetRecommendationIdsList()
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();
                if (ids.Count == 0) continue;

                var requiresAllVariants = recRule.RecommendationType == UpsellRecommendationType.SpecificProducts ||
                    recRule.MatchTriggerFilters;
                var key = BuildCriteriaKey(recRule.RecommendationType, ids, rule.SortBy, requiresAllVariants);
                if (!criteriaByKey.TryGetValue(key, out var builder))
                {
                    builder = new RecommendationCriteriaBuilder(key, recRule.RecommendationType, ids, rule.SortBy, requiresAllVariants);
                    criteriaByKey[key] = builder;
                }

                if (rule.MaxProducts > builder.MaxProducts)
                    builder.MaxProducts = rule.MaxProducts;
            }
        }

        return criteriaByKey.Values
            .Select(b => new RecommendationCriteria(b.Key, b.Type, b.Ids, b.SortBy, b.RequiresAllVariants, b.MaxProducts))
            .ToList();
    }

    private async Task<Dictionary<string, List<Product>>> BatchFetchRecommendationProductsAsync(
        List<RecommendationCriteria> criteria,
        bool includeProductFilters,
        bool includeWarehouses,
        bool includeRootWarehouses,
        bool includeVariants,
        CancellationToken ct)
    {
        var result = new Dictionary<string, List<Product>>(StringComparer.Ordinal);

        foreach (var c in criteria)
        {
            var queryParams = BuildProductQueryForRecommendationType(
                c,
                includeProductFilters,
                includeWarehouses,
                includeRootWarehouses,
                includeVariants);
            if (queryParams == null) continue;

            try
            {
                var products = await productService.QueryProducts(queryParams, ct);
                result[c.Key] = products.Items.ToList();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to fetch recommendation products for type {Type}", c.Type);
                result.TryAdd(c.Key, []);
            }
        }

        return result;
    }

    private static ProductQueryParameters? BuildProductQueryForRecommendationType(
        RecommendationCriteria criteria,
        bool includeProductFilters,
        bool includeWarehouses,
        bool includeRootWarehouses,
        bool includeVariants)
    {
        if (criteria.Ids.Count == 0)
        {
            return null;
        }

        var pageSize = Math.Clamp(Math.Max(200, criteria.MaxProducts * 10), 200, 500);
        var orderBy = criteria.SortBy switch
        {
            UpsellSortBy.BestSeller => ProductOrderBy.Popularity,
            UpsellSortBy.PriceLowToHigh => ProductOrderBy.PriceAsc,
            UpsellSortBy.PriceHighToLow => ProductOrderBy.PriceDesc,
            UpsellSortBy.Name => ProductOrderBy.ProductRoot,
            UpsellSortBy.DateAdded => ProductOrderBy.DateCreated,
            UpsellSortBy.Random => ProductOrderBy.DateCreated,
            _ => ProductOrderBy.Popularity
        };

        var baseParams = new ProductQueryParameters
        {
            AmountPerPage = pageSize,
            AvailabilityFilter = ProductAvailabilityFilter.Available,
            IncludeProductWarehouses = includeWarehouses,
            IncludeProductRootWarehouses = includeRootWarehouses,
            IncludeProductFilters = includeProductFilters,
            IncludeSiblingVariants = includeVariants,
            AllVariants = criteria.RequiresAllVariants,
            NoTracking = true,
            OrderBy = orderBy
        };

        switch (criteria.Type)
        {
            case UpsellRecommendationType.ProductTypes:
                baseParams.ProductTypeKeys = criteria.Ids;
                return baseParams;

            case UpsellRecommendationType.ProductFilters:
                baseParams.FilterKeys = criteria.Ids;
                return baseParams;

            case UpsellRecommendationType.Collections:
                baseParams.CollectionIds = criteria.Ids;
                return baseParams;

            case UpsellRecommendationType.SpecificProducts:
                baseParams.ProductIds = criteria.Ids;
                baseParams.ProductRootKeys = criteria.Ids;
                baseParams.AllVariants = true;
                return baseParams;

            case UpsellRecommendationType.Suppliers:
                baseParams.SupplierIds = criteria.Ids;
                return baseParams;

            default:
                return null;
        }
    }

    private static List<Product> GetCandidateProductsForRule(
        UpsellRule rule,
        Dictionary<string, List<Product>> productsByCriteriaKey,
        Dictionary<Guid, HashSet<Guid>> extractedFilters)
    {
        var candidates = new List<Product>();
        var seenProductIds = new HashSet<Guid>();

        foreach (var recRule in rule.RecommendationRules)
        {
            var recIds = recRule.GetRecommendationIdsList()
                .Distinct()
                .OrderBy(id => id)
                .ToList();
            if (recIds.Count == 0)
            {
                // Empty recommendation IDs must never leak unrelated products
                continue;
            }

            var requiresAllVariants = recRule.RecommendationType == UpsellRecommendationType.SpecificProducts ||
                recRule.MatchTriggerFilters;
            var key = BuildCriteriaKey(recRule.RecommendationType, recIds, rule.SortBy, requiresAllVariants);
            if (!productsByCriteriaKey.TryGetValue(key, out var products))
                continue;

            var recIdSet = recIds.ToHashSet();

            var filtered = recRule.RecommendationType switch
            {
                UpsellRecommendationType.ProductTypes =>
                    products.Where(p => recIdSet.Contains(p.ProductRoot?.ProductTypeId ?? Guid.Empty)),
                UpsellRecommendationType.ProductFilters =>
                    products.Where(p => p.Filters.Any(f => recIdSet.Contains(f.Id))),
                UpsellRecommendationType.Collections =>
                    products.Where(p => p.ProductRoot?.Collections?.Any(c => recIdSet.Contains(c.Id)) == true),
                UpsellRecommendationType.SpecificProducts =>
                    products.Where(p => recIdSet.Contains(p.Id) || recIdSet.Contains(p.ProductRootId)),
                UpsellRecommendationType.Suppliers =>
                    products.Where(p =>
                        p.ProductRoot?.ProductRootWarehouses?.Any(prw =>
                            prw.Warehouse != null &&
                            prw.Warehouse.SupplierId.HasValue &&
                            recIdSet.Contains(prw.Warehouse.SupplierId.Value)) == true ||
                        p.ProductWarehouses?.Any(pw =>
                            pw.Warehouse != null &&
                            pw.Warehouse.SupplierId.HasValue &&
                            recIdSet.Contains(pw.Warehouse.SupplierId.Value)) == true),
                _ => Enumerable.Empty<Product>()
            };

            // Scope MatchTriggerFilters strictly to THIS recommendation rule so sibling rules do not bleed
            if (recRule.MatchTriggerFilters && extractedFilters.Count > 0)
            {
                filtered = ApplyFilterMatchingForRule(filtered, recRule, extractedFilters);
            }

            foreach (var product in filtered)
            {
                if (seenProductIds.Add(product.Id))
                {
                    candidates.Add(product);
                }
            }
        }

        return candidates;
    }

    // =====================================================
    // Filter Matching
    // =====================================================

    private static IEnumerable<Product> ApplyFilterMatchingForRule(
        IEnumerable<Product> candidates,
        UpsellRecommendationRule recRule,
        Dictionary<Guid, HashSet<Guid>> extractedFilters)
    {
        var matchFilterIds = recRule.GetMatchFilterIdsList();
        var matchFilterIdSet = matchFilterIds.Count > 0 ? matchFilterIds.ToHashSet() : null;

        // Filter extracted values to only include specified filter IDs (if any)
        var groupsToCheck = (matchFilterIdSet != null
            ? extractedFilters
                .Select(kvp => (kvp.Key, FilterIds: kvp.Value.Where(fid => matchFilterIdSet.Contains(fid)).ToHashSet()))
                .Where(x => x.FilterIds.Count > 0)
            : extractedFilters.Select(kvp => (kvp.Key, FilterIds: kvp.Value)))
            .ToList();

        if (groupsToCheck.Count == 0)
            return candidates;

        return candidates.Where(product =>
        {
            foreach (var (filterGroupId, requiredFilterIds) in groupsToCheck)
            {
                var productFiltersInGroup = product.Filters
                    .Where(f => f.ProductFilterGroupId == filterGroupId)
                    .Select(f => f.Id)
                    .ToHashSet();

                if (!requiredFilterIds.Any(fid => productFiltersInGroup.Contains(fid)))
                    return false;
            }

            return true;
        });
    }

    // =====================================================
    // Stock & Region Filtering
    // =====================================================

    private static bool HasAvailableStock(Product product, string? countryCode, string? regionCode)
    {
        if (product.ProductRoot?.IsDigitalProduct == true)
            return true;

        // An exploded bundle sells from the records of its components, which are not loaded here
        var isExplodedBundle = product.IsBundle && product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents;
        var linkedWarehouseIds = (product.ProductRoot?.ProductRootWarehouses ?? []).Select(prw => prw.WarehouseId).ToHashSet();
        var productWarehouses = (product.ProductWarehouses ?? [])
            .Where(pw => SellableStockRule.IsWarehouseOfProduct(pw.WarehouseId, linkedWarehouseIds))
            .ToList();
        if (productWarehouses.Count == 0)
            return isExplodedBundle && linkedWarehouseIds.Count > 0;

        var relevantWarehouses = !string.IsNullOrWhiteSpace(countryCode)
            ? productWarehouses.Where(pw => pw.Warehouse == null || pw.Warehouse.CanServeRegion(countryCode, regionCode)).ToList()
            : productWarehouses.ToList();

        if (relevantWarehouses.Count == 0)
            return false;

        return relevantWarehouses.Any(pw => !pw.TrackStock || pw.Stock - pw.ReservedStock > 0);
    }

    private static bool CanServeRegion(Product product, string countryCode, string? regionCode)
    {
        var warehouses = (product.ProductWarehouses ?? [])
            .Select(pw => pw.Warehouse)
            .Concat(product.ProductRoot?.ProductRootWarehouses?.Select(prw => prw.Warehouse) ?? [])
            .Where(w => w != null)
            .ToList();

        if (warehouses.Count == 0)
            return true;

        return warehouses.Any(w => w!.CanServeRegion(countryCode, regionCode));
    }

    // =====================================================
    // Sorting
    // =====================================================

    private static List<Product> SortProducts(List<Product> products, UpsellSortBy sortBy)
    {
        return sortBy switch
        {
            UpsellSortBy.PriceLowToHigh => products.OrderBy(p => p.GetEffectiveSalePricing().EffectivePrice).ToList(),
            UpsellSortBy.PriceHighToLow => products.OrderByDescending(p => p.GetEffectiveSalePricing().EffectivePrice).ToList(),
            UpsellSortBy.Name => products.OrderBy(p => p.ProductRoot?.RootName ?? p.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToList(),
            UpsellSortBy.DateAdded => products.OrderByDescending(p => p.DateCreated).ToList(),
            UpsellSortBy.Random => products.OrderBy(_ => Random.Shared.Next()).ToList(),
            _ => products // BestSeller uses the order from the query (Popularity sort)
        };
    }

    // =====================================================
    // Display Context
    // =====================================================

    private async Task<StorefrontDisplayContext> ResolveDisplayContextAsync(UpsellContext context, CancellationToken ct)
    {
        if (context.DisplayContext != null)
        {
            return context.DisplayContext;
        }

        // Not for auto-added products: the basket prices them itself, and it may still be on its way to another country.
        if (!context.AutoAddOnly &&
            storefrontContextService != null &&
            await storefrontContextService.GetDisplayContextForLocationAsync(
                context.CountryCode ?? string.Empty, context.RegionCode, ct) is { } storefrontContext)
        {
            return storefrontContext;
        }

        var effectiveStoreSettings = await GetEffectiveStoreSettingsAsync(ct);
        var currencyCode = effectiveStoreSettings.StoreCurrencyCode;
        var currencyInfo = currencyService.GetCurrency(currencyCode);
        var countryCode = !string.IsNullOrWhiteSpace(context.CountryCode)
            ? context.CountryCode.Trim()
            : effectiveStoreSettings.DefaultShippingCountry ?? "US";

        return new StorefrontDisplayContext(
            currencyInfo.Code,
            currencyInfo.Symbol,
            currencyInfo.DecimalPlaces,
            1m,
            effectiveStoreSettings.StoreCurrencyCode,
            effectiveStoreSettings.DisplayPricesIncTax || effectiveStoreSettings.PricesIncludeTax, // As the storefront does
            countryCode,
            context.RegionCode)
        {
            CatalogPricesIncludeTax = effectiveStoreSettings.PricesIncludeTax,
            CrossBorderHomeTaxCountryCode = effectiveStoreSettings.GetCrossBorderHomeTaxCountryCode(),
            ShippingPricesIncludeTax = effectiveStoreSettings.ShippingPricesIncludeTax
        };
    }


    // =====================================================
    // Mapping
    // =====================================================

    private async Task<UpsellProduct> MapToUpsellProductAsync(
        Product product,
        StorefrontDisplayContext displayContext,
        UpsellPricingAudience audience,
        bool useAbsoluteUrls,
        string? countryCode,
        string? regionCode,
        CancellationToken ct)
    {
        var (displayPrice, hasPriceListOverride) = await ResolveUpsellProductDisplayPriceAsync(product, displayContext, audience, ct);
        var formattedPrice = currencyService.FormatWithSymbol(
            displayPrice.Amount,
            displayPrice.CurrencySymbol,
            displayPrice.DecimalPlaces);
        var formattedPreviousPrice = displayPrice.CompareAtAmount.HasValue
            ? currencyService.FormatWithSymbol(
                displayPrice.CompareAtAmount.Value,
                displayPrice.CurrencySymbol,
                displayPrice.DecimalPlaces)
            : null;
        var formattedTaxAmount = displayPrice.IncludesTax && displayPrice.TaxAmount > 0
            ? currencyService.FormatWithSymbol(
                displayPrice.TaxAmount,
                displayPrice.CurrencySymbol,
                displayPrice.DecimalPlaces)
            : null;

        var storeWebsiteUrl = useAbsoluteUrls
            ? (await GetEffectiveStoreSettingsAsync(ct)).Store.WebsiteUrl
            : null;
        var images = BuildProductImages(product, useAbsoluteUrls, storeWebsiteUrl);
        var url = BuildProductUrl(product);
        if (useAbsoluteUrls)
        {
            url = BuildAbsoluteUrl(url, storeWebsiteUrl);
        }

        var variants = await BuildVariantsAsync(product, displayContext, audience, countryCode, regionCode, ct);
        var hasVariants = variants is { Count: > 1 };

        return new UpsellProduct
        {
            ProductId = product.Id,
            ProductRootId = product.ProductRootId,
            Name = product.ProductRoot?.RootName ?? product.Name ?? string.Empty,
            Description = product.ProductRoot?.MetaDescription ?? product.ProductRoot?.Description,
            Sku = product.Sku,
            Price = displayPrice.Amount,
            FormattedPrice = formattedPrice,
            PriceIncludesTax = displayPrice.IncludesTax,
            TaxRate = displayPrice.TaxRate,
            TaxAmount = displayPrice.IncludesTax ? displayPrice.TaxAmount : null,
            FormattedTaxAmount = formattedTaxAmount,
            OnSale = (displayPrice.CompareAtAmount is decimal cmp && cmp > displayPrice.Amount) ||
                     (!hasPriceListOverride && product.GetEffectiveSalePricing().IsOnSale),
            PreviousPrice = displayPrice.CompareAtAmount,
            FormattedPreviousPrice = formattedPreviousPrice,
            Url = url,
            Images = images,
            AvailableForPurchase = product.AvailableForPurchase && product.CanPurchase,
            ProductTypeName = product.ProductRoot?.ProductType?.Name,
            HasVariants = hasVariants,
            Variants = variants
        };
    }

    private async Task<List<UpsellVariant>?> BuildVariantsAsync(
        Product product,
        StorefrontDisplayContext displayContext,
        UpsellPricingAudience audience,
        string? countryCode,
        string? regionCode,
        CancellationToken ct)
    {
        var rootVariants = product.ProductRoot?.Products;
        if (rootVariants == null || rootVariants.Count <= 1)
        {
            return null;
        }

        var orderedVariants = rootVariants
            .Where(v => v.AvailableForPurchase &&
                        v.CanPurchase &&
                        HasAvailableStock(v, countryCode, regionCode))
            .OrderByDescending(v => v.Id == product.Id)
            .ThenByDescending(v => v.Default)
            .ThenBy(v => v.Name)
            .ToList();

        if (orderedVariants.Count <= 1)
        {
            return null;
        }

        var mappedVariants = new List<UpsellVariant>();
        foreach (var v in orderedVariants)
        {
            mappedVariants.Add(await MapToUpsellVariantAsync(v, displayContext, audience, ct));
        }

        return mappedVariants;
    }

    private async Task<UpsellVariant> MapToUpsellVariantAsync(
        Product variant,
        StorefrontDisplayContext displayContext,
        UpsellPricingAudience audience,
        CancellationToken ct)
    {
        var (displayPrice, _) = await ResolveUpsellProductDisplayPriceAsync(variant, displayContext, audience, ct);
        var formattedPrice = currencyService.FormatWithSymbol(
            displayPrice.Amount,
            displayPrice.CurrencySymbol,
            displayPrice.DecimalPlaces);

        return new UpsellVariant
        {
            ProductId = variant.Id,
            Name = variant.Name ?? variant.ProductRoot?.RootName ?? string.Empty,
            Sku = variant.Sku,
            Price = displayPrice.Amount,
            FormattedPrice = formattedPrice,
            AvailableForPurchase = variant.AvailableForPurchase && variant.CanPurchase
        };
    }

    /// <summary>
    /// Finds whose prices the offer must show, so that it equals what the basket or the order charges.
    /// </summary>
    private async Task<UpsellPricingAudience> ResolvePricingAudienceAsync(
        UpsellContext context,
        IReadOnlyList<Guid>? customerSegmentIds,
        CancellationToken ct)
    {
        // Auto-added products are priced by the basket itself.
        if (priceResolutionService == null || context.AutoAddOnly)
        {
            return new UpsellPricingAudience(context.MarketId, customerSegmentIds, null, null);
        }

        var customerId = context.CustomerId is { } id && id != Guid.Empty ? id : (Guid?)null;
        if (customerSegmentIds == null && customerSegmentService != null && customerId.HasValue)
        {
            customerSegmentIds = await customerSegmentService.GetCustomerSegmentIdsAsync(customerId.Value, ct);
        }

        var (groupKeys, groupNames) = context.IsForPlacedOrder
            ? await GetMemberGroupsOfCustomerAsync(customerId, ct)
            : checkoutMemberService != null
                ? await checkoutMemberService.GetCurrentMemberGroupsAsync(ct)
                : ([], []);

        return new UpsellPricingAudience(context.MarketId, customerSegmentIds, groupKeys, groupNames);
    }

    private async Task<(IReadOnlyList<Guid> Keys, IReadOnlyList<string> Names)> GetMemberGroupsOfCustomerAsync(
        Guid? customerId,
        CancellationToken ct)
    {
        if (!customerId.HasValue || customerService == null || memberService == null ||
            (await customerService.GetByIdAsync(customerId.Value, ct))?.MemberKey is not { } memberKey ||
            memberService.GetById(memberKey) is not { } member)
        {
            return ([], []);
        }

        var names = memberService.GetAllRoles(member.Id).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        List<Guid> keys = [];
        foreach (var name in names)
        {
            if (memberGroupService != null && await memberGroupService.GetByNameAsync(name) is { } group)
            {
                keys.Add(group.Key);
            }
        }

        return (keys, names);
    }

    private async Task<(ProductDisplayPrice DisplayPrice, bool HasPriceListOverride)> ResolveUpsellProductDisplayPriceAsync(
        Product product,
        StorefrontDisplayContext displayContext,
        UpsellPricingAudience audience,
        CancellationToken ct)
    {
        if (priceResolutionService == null)
        {
            return (await product.GetDisplayPriceAsync(displayContext, taxService, currencyService, ct), false);
        }

        var effectiveSale = product.GetEffectiveSalePricing();
        var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = product.Id,
            BasePriceInStoreCurrency = effectiveSale.EffectivePrice,
            CompareAtPriceInStoreCurrency = effectiveSale.CompareAtPrice,
            StoreCurrencyCode = displayContext.StoreCurrencyCode,
            TargetCurrencyCode = displayContext.CurrencyCode,
            Quantity = 1,
            CountryCode = displayContext.TaxCountryCode,
            MarketId = audience.MarketId,
            CustomerSegmentIds = audience.CustomerSegmentIds,
            MemberGroupKeys = audience.MemberGroupKeys,
            MemberGroupNames = audience.MemberGroupNames,
            StorePricesIncludeTax = displayContext.CatalogPricesIncludeTax
        }, ct);

        if (!resolved.IsFixedPresentmentOverride && !resolved.MarketId.HasValue && !resolved.PriceListId.HasValue)
        {
            return (await product.GetDisplayPriceAsync(displayContext, taxService, currencyService, ct), false);
        }

        decimal taxRate = 0m;
        if ((displayContext.DisplayPricesIncTax || resolved.PricesIncludeTax) &&
            product.ProductRoot?.TaxGroupId is Guid taxGroupId)
        {
            taxRate = await taxService.GetApplicableRateAsync(
                taxGroupId,
                displayContext.HomeTaxCountryCode ?? displayContext.TaxCountryCode,
                displayContext.HomeTaxCountryCode == null ? displayContext.TaxRegionCode : null,
                ct);
        }

        var resolvedAmount = resolved.UnitPrice;
        var resolvedCompareAt = (resolved.CompareAtPrice is decimal resolvedCmp && resolvedCmp > resolved.UnitPrice) ||
                                (!resolved.PriceListId.HasValue && effectiveSale.IsOnSale)
            ? resolved.CompareAtPrice
            : null;
        decimal finalAmount;
        decimal? finalCompareAt;
        decimal taxAmount;

        var homeTaxRate = resolved.PricesIncludeTax
            ? await displayContext.GetCrossBorderHomeTaxRateAsync(product.ProductRoot?.TaxGroupId, taxService, ct)
            : null;
        if (CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            (finalAmount, taxAmount) = ReplaceHomeTax(resolvedAmount);
            finalCompareAt = resolvedCompareAt.HasValue ? ReplaceHomeTax(resolvedCompareAt.Value).Price : null;
        }
        else if (resolved.PricesIncludeTax)
        {
            finalAmount = displayContext.DisplayPricesIncTax || taxRate <= 0m
                ? resolvedAmount
                : currencyService.Round(resolvedAmount / (1m + (taxRate / 100m)), displayContext.CurrencyCode);
            finalCompareAt = resolvedCompareAt.HasValue
                ? (displayContext.DisplayPricesIncTax || taxRate <= 0m
                    ? resolvedCompareAt.Value
                    : currencyService.Round(resolvedCompareAt.Value / (1m + (taxRate / 100m)), displayContext.CurrencyCode))
                : null;
            taxAmount = displayContext.DisplayPricesIncTax && taxRate > 0m
                ? Math.Max(0m, finalAmount - currencyService.Round(finalAmount / (1m + (taxRate / 100m)), displayContext.CurrencyCode))
                : 0m;
        }
        else
        {
            var multiplier = displayContext.DisplayPricesIncTax && taxRate > 0m ? 1m + (taxRate / 100m) : 1m;
            finalAmount = currencyService.Round(resolvedAmount * multiplier, displayContext.CurrencyCode);
            finalCompareAt = resolvedCompareAt.HasValue
                ? currencyService.Round(resolvedCompareAt.Value * multiplier, displayContext.CurrencyCode)
                : null;
            taxAmount = displayContext.DisplayPricesIncTax && taxRate > 0m
                ? currencyService.Round(resolvedAmount * (taxRate / 100m), displayContext.CurrencyCode)
                : 0m;
        }

        return (new ProductDisplayPrice(
            Amount: finalAmount,
            CompareAtAmount: finalCompareAt,
            TaxAmount: taxAmount,
            TaxRate: taxRate,
            IncludesTax: displayContext.DisplayPricesIncTax && taxRate > 0m,
            CurrencyCode: displayContext.CurrencyCode,
            CurrencySymbol: displayContext.CurrencySymbol,
            DecimalPlaces: displayContext.DecimalPlaces),
            resolved.PriceListId.HasValue);

        (decimal Price, decimal Tax) ReplaceHomeTax(decimal amount)
        {
            var (net, tax, gross) = CrossBorderTax.Convert(amount, homeTaxRate!.Value, taxRate, currencyService, displayContext.CurrencyCode);
            return displayContext.DisplayPricesIncTax ? (gross, tax) : (net, 0m);
        }
    }

    private static List<string> BuildProductImages(Product product, bool useAbsoluteUrls, string? storeWebsiteUrl)
    {
        var images = new List<string>();

        if (product.Images.Count > 0)
        {
            images.AddRange(product.Images);
        }

        if (!product.ExcludeRootProductImages)
        {
            images.AddRange(product.ProductRoot?.RootImages ?? []);
        }

        images = images
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Distinct()
            .ToList();

        if (!useAbsoluteUrls || images.Count == 0)
        {
            return images;
        }

        return images
            .Select(img => Guid.TryParse(img, out _) ? img : BuildAbsoluteUrl(img, storeWebsiteUrl))
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Select(i => i!)
            .ToList();
    }

    /// <summary>
    /// Builds the full product URL in the format /{RootUrl}/{VariantUrl}.
    /// Product.Url is just the variant segment; ProductRoot.RootUrl is the root segment.
    /// </summary>
    private static string? BuildProductUrl(Product product)
    {
        var rootUrl = product.ProductRoot?.RootUrl;
        if (string.IsNullOrWhiteSpace(rootUrl))
            return product.Url;

        var variantUrl = product.Url;
        if (string.IsNullOrWhiteSpace(variantUrl) || variantUrl == rootUrl)
            return $"/{rootUrl.TrimStart('/')}";

        return $"/{rootUrl.TrimStart('/')}/{variantUrl.TrimStart('/')}";
    }

    private static string? BuildAbsoluteUrl(string? url, string? storeWebsiteUrl)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        // On Unix, Uri.TryCreate("/media/x.jpg", UriKind.Absolute, ...) parses as a file:// URI, so root-relative
        // paths are never treated as already absolute.
        var trimmed = url.TrimStart();
        var isRootRelative = trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal);
        if (!isRootRelative && Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return url;
        }

        if (string.IsNullOrWhiteSpace(storeWebsiteUrl))
        {
            return url;
        }

        // Umbraco media paths (/media/...) are served at the host origin root, not under store path prefixes
        // like /uk; storefront page paths keep the store's path prefix.
        var absoluteUrl = trimmed.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            ? StoreUrlHelper.TryBuildOriginRootUrl(storeWebsiteUrl, url)
            : StoreUrlHelper.TryBuildStorefrontUrl(storeWebsiteUrl, url);

        return absoluteUrl ?? $"{storeWebsiteUrl.TrimEnd('/')}/{url.TrimStart('/')}";
    }

    private async Task<MerchelloSettings> GetEffectiveStoreSettingsAsync(CancellationToken ct) =>
        _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : _storeSettings;
}
