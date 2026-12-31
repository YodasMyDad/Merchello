using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Captures the full proposed <see cref="ProductRoot"/> graph (scalars, JSON properties, variants,
/// collections, tags, root warehouses, and variant warehouses) before publishing
/// <see cref="Notifications.Product.ProductSavingNotification"/> outside any write transaction,
/// computes every mutation made by handlers, and replays only those handler changes onto a freshly
/// loaded tracked entity inside the short write scope.
/// </summary>
internal static class ProductSavingGraphSync
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public sealed class Snapshot
    {
        public required RootScalarState Root { get; init; }
        public required Dictionary<string, string?> ExtendedDataJson { get; init; }
        public required Dictionary<Guid, VariantState> Variants { get; init; }
        public required HashSet<Guid> CollectionNavIds { get; init; }
        public required Dictionary<Guid, CollectionLinkState> CollectionLinks { get; init; }
        public required List<TagLinkState> TagLinks { get; init; }
        public required Dictionary<Guid, int> RootWarehouses { get; init; }
        public required Dictionary<Guid, Dictionary<Guid, VariantWarehouseState>> VariantWarehouses { get; init; }
    }

    public sealed record RootScalarState(
        string? RootName,
        string? RootUrl,
        Guid TaxGroupId,
        Guid ProductTypeId,
        string? GoogleShoppingFeedCategory,
        string? Vendor,
        string? ShoppingFeedBrand,
        string ShoppingFeedCondition,
        bool IsDigitalProduct,
        bool AllowExternalCarrierShipping,
        string? Description,
        string? MetaDescription,
        string? PageTitle,
        bool NoIndex,
        string? OpenGraphImage,
        string? CanonicalUrl,
        string? ElementPropertyData,
        string? ElementTypeAlias,
        string? ViewAlias,
        bool IsSubscriptionProduct,
        BillingInterval? SubscriptionBillingInterval,
        int? SubscriptionBillingIntervalCount,
        int? SubscriptionTrialDays,
        ProductStatus Status,
        DateTime? PublishAtUtc,
        DateTime? UnpublishAtUtc,
        string RootImagesJson,
        string DefaultPackageConfigurationsJson,
        string ProductOptionsJson);

    public sealed record VariantState(
        bool Default,
        string? Name,
        decimal CostOfGoods,
        decimal Price,
        bool OnSale,
        decimal? PreviousPrice,
        DateTime? SaleStartUtc,
        DateTime? SaleEndUtc,
        bool AvailableForPurchase,
        bool CanPurchase,
        bool ExcludeRootProductImages,
        string? Gtin,
        string? Sku,
        string? SupplierSku,
        DateTime DateUpdated,
        string? ShoppingFeedTitle,
        string? ShoppingFeedDescription,
        string? ShoppingFeedColour,
        string? ShoppingFeedMaterial,
        string? ShoppingFeedSize,
        string? ShoppingFeedBrand,
        string? ShoppingFeedCondition,
        string? ShoppingFeedWidth,
        string? ShoppingFeedHeight,
        bool RemoveFromFeed,
        string? VariantOptionsKey,
        string? Url,
        ShippingRestrictionMode ShippingRestrictionMode,
        string? HsCode,
        bool IsBundle,
        BundleFulfilmentMode BundleFulfilmentMode,
        bool IsPreOrder,
        DateTime? ExpectedReleaseDateUtc,
        string ImagesJson,
        string PackageConfigurationsJson);

    public sealed record CollectionLinkState(int SortOrder, bool IsAutomatic);

    public sealed record TagLinkState(Guid ProductTagId, string? DisplayName, string? NormalizedName);

    public sealed record VariantWarehouseState(
        int Stock,
        int? ReorderPoint,
        int? ReorderQuantity,
        bool TrackStock,
        int ReservedStock,
        bool AllowBackorder,
        int? BackorderLimit);

    public sealed class Delta
    {
        public required Snapshot Before { get; init; }
        public required Snapshot After { get; init; }
        public required ProductRoot ProposedAfter { get; init; }
        public required Dictionary<string, object> UpsertedExtendedData { get; init; }
        public required HashSet<string> RemovedExtendedDataKeys { get; init; }
        public required Dictionary<Guid, CollectionLinkState?> AddedCollections { get; init; }
        public required HashSet<Guid> RemovedCollections { get; init; }
        public required List<TagLinkState> AddedTags { get; init; }
        public required List<TagLinkState> RemovedTags { get; init; }
        public required Dictionary<Guid, int> UpsertedRootWarehouses { get; init; }
        public required HashSet<Guid> RemovedRootWarehouses { get; init; }
        public required List<Product> AddedVariants { get; init; }
        public required HashSet<Guid> RemovedVariantIds { get; init; }
        public required Dictionary<Guid, Dictionary<Guid, VariantWarehouseState>> UpsertedVariantWarehouses { get; init; }
        public required Dictionary<Guid, HashSet<Guid>> RemovedVariantWarehouses { get; init; }
    }

    public static Snapshot Capture(ProductRoot root)
    {
        var effectiveTaxGroupId = root.TaxGroup != null && root.TaxGroup.Id != Guid.Empty && root.TaxGroupId == Guid.Empty
            ? root.TaxGroup.Id
            : root.TaxGroupId;
        var effectiveProductTypeId = root.ProductType != null && root.ProductType.Id != Guid.Empty && root.ProductTypeId == Guid.Empty
            ? root.ProductType.Id
            : root.ProductTypeId;

        var rootState = new RootScalarState(
            root.RootName,
            root.RootUrl,
            effectiveTaxGroupId,
            effectiveProductTypeId,
            root.GoogleShoppingFeedCategory,
            root.Vendor,
            root.ShoppingFeedBrand,
            root.ShoppingFeedCondition,
            root.IsDigitalProduct,
            root.AllowExternalCarrierShipping,
            root.Description,
            root.MetaDescription,
            root.PageTitle,
            root.NoIndex,
            root.OpenGraphImage,
            root.CanonicalUrl,
            root.ElementPropertyData,
            root.ElementTypeAlias,
            root.ViewAlias,
            root.IsSubscriptionProduct,
            root.SubscriptionBillingInterval,
            root.SubscriptionBillingIntervalCount,
            root.SubscriptionTrialDays,
            root.Status,
            root.PublishAtUtc,
            root.UnpublishAtUtc,
            SerializeJson(root.RootImages),
            SerializeJson(root.DefaultPackageConfigurations),
            SerializeJson(root.ProductOptions));

        var extendedDataJson = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (root.ExtendedData != null)
        {
            foreach (var (k, v) in root.ExtendedData)
            {
                extendedDataJson[k] = SerializeJson(v);
            }
        }

        var variants = new Dictionary<Guid, VariantState>();
        var variantWarehouses = new Dictionary<Guid, Dictionary<Guid, VariantWarehouseState>>();
        foreach (var variant in root.Products)
        {
            variants[variant.Id] = CaptureVariant(variant);
            var whMap = new Dictionary<Guid, VariantWarehouseState>();
            foreach (var pw in variant.ProductWarehouses)
            {
                whMap[pw.WarehouseId] = CaptureVariantWarehouse(pw);
            }

            variantWarehouses[variant.Id] = whMap;
        }

        var collectionNavIds = root.Collections
            .Where(c => c.Id != Guid.Empty)
            .Select(c => c.Id)
            .ToHashSet();

        var collectionLinks = new Dictionary<Guid, CollectionLinkState>();
        foreach (var link in root.ProductRootCollections)
        {
            var colId = link.CollectionId != Guid.Empty ? link.CollectionId : (link.Collection?.Id ?? Guid.Empty);
            if (colId != Guid.Empty)
            {
                collectionLinks[colId] = new CollectionLinkState(link.SortOrder, link.IsAutomatic);
            }
        }

        var tagLinks = root.ProductRootTags
            .Select(prt =>
            {
                var display = prt.ProductTag?.Name;
                var normalized = !string.IsNullOrWhiteSpace(prt.ProductTag?.NormalizedName)
                    ? prt.ProductTag!.NormalizedName
                    : (!string.IsNullOrWhiteSpace(display) ? display.Trim().ToLowerInvariant() : null);
                var tagId = prt.ProductTagId != Guid.Empty ? prt.ProductTagId : (prt.ProductTag?.Id ?? Guid.Empty);
                return new TagLinkState(tagId, display, normalized);
            })
            .ToList();

        var rootWarehouses = new Dictionary<Guid, int>();
        foreach (var prw in root.ProductRootWarehouses)
        {
            if (prw.WarehouseId != Guid.Empty)
            {
                rootWarehouses[prw.WarehouseId] = prw.PriorityOrder;
            }
        }

        return new Snapshot
        {
            Root = rootState,
            ExtendedDataJson = extendedDataJson,
            Variants = variants,
            CollectionNavIds = collectionNavIds,
            CollectionLinks = collectionLinks,
            TagLinks = tagLinks,
            RootWarehouses = rootWarehouses,
            VariantWarehouses = variantWarehouses
        };
    }

    public static Delta ComputeDelta(Snapshot before, ProductRoot proposedAfter)
    {
        // If a handler reassigned TaxGroup or ProductType navigation without updating the FK scalar, reflect it
        if (proposedAfter.TaxGroup != null &&
            proposedAfter.TaxGroup.Id != Guid.Empty &&
            proposedAfter.TaxGroup.Id != before.Root.TaxGroupId &&
            proposedAfter.TaxGroupId == before.Root.TaxGroupId)
        {
            proposedAfter.TaxGroupId = proposedAfter.TaxGroup.Id;
        }

        if (proposedAfter.ProductType != null &&
            proposedAfter.ProductType.Id != Guid.Empty &&
            proposedAfter.ProductType.Id != before.Root.ProductTypeId &&
            proposedAfter.ProductTypeId == before.Root.ProductTypeId)
        {
            proposedAfter.ProductTypeId = proposedAfter.ProductType.Id;
        }

        var after = Capture(proposedAfter);

        // ExtendedData diff
        var upsertedExtendedData = new Dictionary<string, object>(StringComparer.Ordinal);
        var removedExtendedDataKeys = new HashSet<string>(StringComparer.Ordinal);
        if (proposedAfter.ExtendedData != null)
        {
            foreach (var (k, v) in proposedAfter.ExtendedData)
            {
                var afterJson = after.ExtendedDataJson.GetValueOrDefault(k);
                if (!before.ExtendedDataJson.TryGetValue(k, out var beforeJson) ||
                    !string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
                {
                    upsertedExtendedData[k] = v;
                }
            }
        }

        foreach (var k in before.ExtendedDataJson.Keys)
        {
            if (proposedAfter.ExtendedData == null || !proposedAfter.ExtendedData.ContainsKey(k))
            {
                removedExtendedDataKeys.Add(k);
            }
        }

        // Collections diff (handlers may mutate either Collections or ProductRootCollections)
        var addedCollections = new Dictionary<Guid, CollectionLinkState?>();
        foreach (var colId in after.CollectionNavIds)
        {
            if (!before.CollectionNavIds.Contains(colId) && !before.CollectionLinks.ContainsKey(colId))
            {
                addedCollections[colId] = after.CollectionLinks.GetValueOrDefault(colId);
            }
        }

        foreach (var (colId, linkState) in after.CollectionLinks)
        {
            if (!before.CollectionLinks.ContainsKey(colId) && !before.CollectionNavIds.Contains(colId))
            {
                addedCollections[colId] = linkState;
            }
            else if (before.CollectionLinks.TryGetValue(colId, out var prevLink) && prevLink != linkState)
            {
                addedCollections[colId] = linkState;
            }
        }

        var removedCollections = new HashSet<Guid>();
        foreach (var colId in before.CollectionNavIds)
        {
            if (!after.CollectionNavIds.Contains(colId))
            {
                removedCollections.Add(colId);
            }
        }

        foreach (var colId in before.CollectionLinks.Keys)
        {
            if (!after.CollectionLinks.ContainsKey(colId))
            {
                removedCollections.Add(colId);
            }
        }

        removedCollections.ExceptWith(addedCollections.Keys);

        // Tags diff (match by ProductTagId or NormalizedName)
        var addedTags = after.TagLinks
            .Where(a => !before.TagLinks.Any(b => MatchesTag(b, a)))
            .ToList();
        var removedTags = before.TagLinks
            .Where(b => !after.TagLinks.Any(a => MatchesTag(b, a)))
            .ToList();

        // Root warehouses diff
        var upsertedRootWarehouses = new Dictionary<Guid, int>();
        foreach (var (whId, priority) in after.RootWarehouses)
        {
            if (!before.RootWarehouses.TryGetValue(whId, out var prevPriority) || prevPriority != priority)
            {
                upsertedRootWarehouses[whId] = priority;
            }
        }

        var removedRootWarehouses = before.RootWarehouses.Keys
            .Where(whId => !after.RootWarehouses.ContainsKey(whId))
            .ToHashSet();

        // Variants diff
        var addedVariants = proposedAfter.Products
            .Where(v => !before.Variants.ContainsKey(v.Id))
            .ToList();
        var removedVariantIds = before.Variants.Keys
            .Where(id => !after.Variants.ContainsKey(id))
            .ToHashSet();

        // Variant warehouses diff
        var upsertedVariantWarehouses = new Dictionary<Guid, Dictionary<Guid, VariantWarehouseState>>();
        var removedVariantWarehouses = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (variantId, afterMap) in after.VariantWarehouses)
        {
            if (!before.VariantWarehouses.TryGetValue(variantId, out var beforeMap))
            {
                continue; // Newly added variant brings its own ProductWarehouses
            }

            foreach (var (whId, afterWh) in afterMap)
            {
                if (!beforeMap.TryGetValue(whId, out var beforeWh) || beforeWh != afterWh)
                {
                    if (!upsertedVariantWarehouses.TryGetValue(variantId, out var map))
                    {
                        map = [];
                        upsertedVariantWarehouses[variantId] = map;
                    }

                    map[whId] = afterWh;
                }
            }

            foreach (var whId in beforeMap.Keys)
            {
                if (!afterMap.ContainsKey(whId))
                {
                    if (!removedVariantWarehouses.TryGetValue(variantId, out var set))
                    {
                        set = [];
                        removedVariantWarehouses[variantId] = set;
                    }

                    set.Add(whId);
                }
            }
        }

        return new Delta
        {
            Before = before,
            After = after,
            ProposedAfter = proposedAfter,
            UpsertedExtendedData = upsertedExtendedData,
            RemovedExtendedDataKeys = removedExtendedDataKeys,
            AddedCollections = addedCollections,
            RemovedCollections = removedCollections,
            AddedTags = addedTags,
            RemovedTags = removedTags,
            UpsertedRootWarehouses = upsertedRootWarehouses,
            RemovedRootWarehouses = removedRootWarehouses,
            AddedVariants = addedVariants,
            RemovedVariantIds = removedVariantIds,
            UpsertedVariantWarehouses = upsertedVariantWarehouses,
            RemovedVariantWarehouses = removedVariantWarehouses
        };
    }

    public static async Task ApplyToTrackedAsync(
        MerchelloDbContext db,
        ProductRoot tracked,
        Delta delta,
        ProductCollectionFactory collectionFactory,
        ProductTagFactory tagFactory,
        CancellationToken cancellationToken)
    {
        var b = delta.Before.Root;
        var a = delta.After.Root;
        var src = delta.ProposedAfter;

        if (b.RootName != a.RootName) tracked.RootName = a.RootName;
        if (b.RootUrl != a.RootUrl) tracked.RootUrl = a.RootUrl;
        if (b.GoogleShoppingFeedCategory != a.GoogleShoppingFeedCategory) tracked.GoogleShoppingFeedCategory = a.GoogleShoppingFeedCategory;
        if (b.Vendor != a.Vendor) tracked.Vendor = a.Vendor;
        if (b.ShoppingFeedBrand != a.ShoppingFeedBrand) tracked.ShoppingFeedBrand = a.ShoppingFeedBrand;
        if (b.ShoppingFeedCondition != a.ShoppingFeedCondition) tracked.ShoppingFeedCondition = a.ShoppingFeedCondition;
        if (b.IsDigitalProduct != a.IsDigitalProduct) tracked.IsDigitalProduct = a.IsDigitalProduct;
        if (b.AllowExternalCarrierShipping != a.AllowExternalCarrierShipping) tracked.AllowExternalCarrierShipping = a.AllowExternalCarrierShipping;
        if (b.Description != a.Description) tracked.Description = a.Description;
        if (b.MetaDescription != a.MetaDescription) tracked.MetaDescription = a.MetaDescription;
        if (b.PageTitle != a.PageTitle) tracked.PageTitle = a.PageTitle;
        if (b.NoIndex != a.NoIndex) tracked.NoIndex = a.NoIndex;
        if (b.OpenGraphImage != a.OpenGraphImage) tracked.OpenGraphImage = a.OpenGraphImage;
        if (b.CanonicalUrl != a.CanonicalUrl) tracked.CanonicalUrl = a.CanonicalUrl;
        if (b.ElementPropertyData != a.ElementPropertyData) tracked.ElementPropertyData = a.ElementPropertyData;
        if (b.ElementTypeAlias != a.ElementTypeAlias) tracked.ElementTypeAlias = a.ElementTypeAlias;
        if (b.ViewAlias != a.ViewAlias) tracked.ViewAlias = a.ViewAlias;
        if (b.IsSubscriptionProduct != a.IsSubscriptionProduct) tracked.IsSubscriptionProduct = a.IsSubscriptionProduct;
        if (b.SubscriptionBillingInterval != a.SubscriptionBillingInterval) tracked.SubscriptionBillingInterval = a.SubscriptionBillingInterval;
        if (b.SubscriptionBillingIntervalCount != a.SubscriptionBillingIntervalCount) tracked.SubscriptionBillingIntervalCount = a.SubscriptionBillingIntervalCount;
        if (b.SubscriptionTrialDays != a.SubscriptionTrialDays) tracked.SubscriptionTrialDays = a.SubscriptionTrialDays;
        if (b.Status != a.Status) tracked.Status = a.Status;
        if (b.PublishAtUtc != a.PublishAtUtc) tracked.PublishAtUtc = a.PublishAtUtc;
        if (b.UnpublishAtUtc != a.UnpublishAtUtc) tracked.UnpublishAtUtc = a.UnpublishAtUtc;

        if (!string.Equals(b.RootImagesJson, a.RootImagesJson, StringComparison.Ordinal))
        {
            tracked.RootImages = [.. src.RootImages];
        }

        if (!string.Equals(b.DefaultPackageConfigurationsJson, a.DefaultPackageConfigurationsJson, StringComparison.Ordinal))
        {
            tracked.DefaultPackageConfigurations = src.DefaultPackageConfigurations
                .Select(p => new ProductPackage
                {
                    Weight = p.Weight,
                    LengthCm = p.LengthCm,
                    WidthCm = p.WidthCm,
                    HeightCm = p.HeightCm
                })
                .ToList();
        }

        if (!string.Equals(b.ProductOptionsJson, a.ProductOptionsJson, StringComparison.Ordinal))
        {
            tracked.ProductOptions = JsonSerializer.Deserialize<List<ProductOption>>(a.ProductOptionsJson, JsonOptions) ?? [];
        }

        // Foreign keys changed by handler
        if (b.TaxGroupId != a.TaxGroupId && a.TaxGroupId != Guid.Empty)
        {
            var taxGroup = await db.TaxGroups.FindAsync([a.TaxGroupId], cancellationToken);
            if (taxGroup != null)
            {
                tracked.TaxGroup = taxGroup;
                tracked.TaxGroupId = taxGroup.Id;
            }
        }

        if (b.ProductTypeId != a.ProductTypeId && a.ProductTypeId != Guid.Empty)
        {
            var productType = await db.ProductTypes.FindAsync([a.ProductTypeId], cancellationToken);
            if (productType != null)
            {
                tracked.ProductType = productType;
                tracked.ProductTypeId = productType.Id;
            }
        }

        // ExtendedData diff
        if (delta.RemovedExtendedDataKeys.Count > 0 || delta.UpsertedExtendedData.Count > 0)
        {
            tracked.ExtendedData ??= [];
            foreach (var key in delta.RemovedExtendedDataKeys)
            {
                tracked.ExtendedData.Remove(key);
            }

            foreach (var (key, value) in delta.UpsertedExtendedData)
            {
                tracked.ExtendedData[key] = value;
            }
        }

        // Collections diff
        if (delta.RemovedCollections.Count > 0)
        {
            foreach (var link in tracked.ProductRootCollections.Where(l => delta.RemovedCollections.Contains(l.CollectionId)).ToList())
            {
                tracked.ProductRootCollections.Remove(link);
                db.ProductRootCollections.Remove(link);
            }

            foreach (var col in tracked.Collections.Where(c => delta.RemovedCollections.Contains(c.Id)).ToList())
            {
                tracked.Collections.Remove(col);
            }
        }

        if (delta.AddedCollections.Count > 0)
        {
            var addColIds = delta.AddedCollections.Keys.ToList();
            var dbCols = await db.ProductCollections
                .Where(c => addColIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, cancellationToken);

            var existingSorts = addColIds.Count > 0
                ? await db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => addColIds.Contains(prc.CollectionId))
                    .Select(prc => new { prc.CollectionId, prc.SortOrder })
                    .ToListAsync(cancellationToken)
                : [];
            var nextSortByCol = existingSorts
                .GroupBy(x => x.CollectionId)
                .ToDictionary(g => g.Key, g => g.Max(x => x.SortOrder) + 1);

            foreach (var (colId, linkState) in delta.AddedCollections)
            {
                var existingLink = tracked.ProductRootCollections.FirstOrDefault(l => l.CollectionId == colId);
                if (existingLink != null)
                {
                    if (linkState != null)
                    {
                        existingLink.SortOrder = linkState.SortOrder;
                        existingLink.IsAutomatic = linkState.IsAutomatic;
                    }

                    continue;
                }

                if (!dbCols.TryGetValue(colId, out var col))
                {
                    continue;
                }

                var sortOrder = linkState?.SortOrder ?? nextSortByCol.GetValueOrDefault(colId, 0);
                if (linkState == null)
                {
                    nextSortByCol[colId] = sortOrder + 1;
                }

                var link = collectionFactory.CreateMembership(
                    col.Id,
                    tracked.Id,
                    sortOrder: sortOrder,
                    isAutomatic: linkState?.IsAutomatic ?? (col.CollectionType == CollectionType.Automated));
                link.Collection = col;
                link.ProductRoot = tracked;
                tracked.ProductRootCollections.Add(link);
                if (!tracked.Collections.Any(c => c.Id == col.Id))
                {
                    tracked.Collections.Add(col);
                }

                db.ProductRootCollections.Add(link);
            }
        }

        // Tags diff
        if (delta.RemovedTags.Count > 0)
        {
            foreach (var link in tracked.ProductRootTags.ToList())
            {
                var currentState = new TagLinkState(
                    link.ProductTagId,
                    link.ProductTag?.Name,
                    link.ProductTag?.NormalizedName);
                if (delta.RemovedTags.Any(r => MatchesTag(r, currentState)))
                {
                    tracked.ProductRootTags.Remove(link);
                    db.ProductRootTags.Remove(link);
                }
            }
        }

        if (delta.AddedTags.Count > 0)
        {
            var normalizedToLookup = delta.AddedTags
                .Select(t => t.NormalizedName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var idsToLookup = delta.AddedTags
                .Select(t => t.ProductTagId)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();

            var existingByNormalized = normalizedToLookup.Count > 0
                ? await db.ProductTags
                    .Where(t => normalizedToLookup.Contains(t.NormalizedName))
                    .ToDictionaryAsync(t => t.NormalizedName, StringComparer.OrdinalIgnoreCase, cancellationToken)
                : new Dictionary<string, ProductTag>(StringComparer.OrdinalIgnoreCase);
            var existingById = idsToLookup.Count > 0
                ? await db.ProductTags
                    .Where(t => idsToLookup.Contains(t.Id))
                    .ToDictionaryAsync(t => t.Id, cancellationToken)
                : new Dictionary<Guid, ProductTag>();

            // Include newly staged tags in the ChangeTracker (e.g. from bulk edit) so we don't duplicate
            foreach (var entry in db.ChangeTracker.Entries<ProductTag>())
            {
                if (entry.State is EntityState.Added or EntityState.Unchanged or EntityState.Modified)
                {
                    existingById.TryAdd(entry.Entity.Id, entry.Entity);
                    if (!string.IsNullOrWhiteSpace(entry.Entity.NormalizedName))
                    {
                        existingByNormalized.TryAdd(entry.Entity.NormalizedName, entry.Entity);
                    }
                }
            }

            var currentTagIds = tracked.ProductRootTags.Select(prt => prt.ProductTagId).ToHashSet();
            foreach (var addedTag in delta.AddedTags)
            {
                ProductTag? resolvedTag = null;
                if (!string.IsNullOrWhiteSpace(addedTag.NormalizedName) &&
                    existingByNormalized.TryGetValue(addedTag.NormalizedName, out var byNorm))
                {
                    resolvedTag = byNorm;
                }
                else if (addedTag.ProductTagId != Guid.Empty &&
                         existingById.TryGetValue(addedTag.ProductTagId, out var byId))
                {
                    resolvedTag = byId;
                }
                else if (!string.IsNullOrWhiteSpace(addedTag.DisplayName))
                {
                    resolvedTag = tagFactory.Create(addedTag.DisplayName);
                    db.ProductTags.Add(resolvedTag);
                    existingByNormalized[resolvedTag.NormalizedName] = resolvedTag;
                    existingById[resolvedTag.Id] = resolvedTag;
                }

                if (resolvedTag != null && currentTagIds.Add(resolvedTag.Id))
                {
                    var link = tagFactory.CreateLink(tracked.Id, resolvedTag.Id);
                    link.ProductTag = resolvedTag;
                    tracked.ProductRootTags.Add(link);
                    db.ProductRootTags.Add(link);
                }
            }
        }

        // Root warehouses diff
        if (delta.RemovedRootWarehouses.Count > 0)
        {
            foreach (var existing in tracked.ProductRootWarehouses
                .Where(prw => delta.RemovedRootWarehouses.Contains(prw.WarehouseId))
                .ToList())
            {
                tracked.ProductRootWarehouses.Remove(existing);
                db.ProductRootWarehouses.Remove(existing);
            }
        }

        if (delta.UpsertedRootWarehouses.Count > 0)
        {
            var upsertWhIds = delta.UpsertedRootWarehouses.Keys.ToList();
            var validWhIds = (await db.Warehouses
                .AsNoTracking()
                .Where(w => upsertWhIds.Contains(w.Id))
                .Select(w => w.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();

            var existingByWh = tracked.ProductRootWarehouses.ToDictionary(prw => prw.WarehouseId);
            foreach (var (whId, priority) in delta.UpsertedRootWarehouses)
            {
                if (!validWhIds.Contains(whId)) continue;
                if (existingByWh.TryGetValue(whId, out var existing))
                {
                    existing.PriorityOrder = priority;
                }
                else
                {
                    var added = new ProductRootWarehouse
                    {
                        ProductRootId = tracked.Id,
                        WarehouseId = whId,
                        PriorityOrder = priority
                    };
                    tracked.ProductRootWarehouses.Add(added);
                    db.ProductRootWarehouses.Add(added);
                }
            }
        }

        // Variants diff (removals, updates, additions)
        var trackedVariantsById = tracked.Products.ToDictionary(v => v.Id);
        foreach (var removedId in delta.RemovedVariantIds)
        {
            if (trackedVariantsById.Remove(removedId, out var toRemove))
            {
                tracked.Products.Remove(toRemove);
                db.Products.Remove(toRemove);
            }
        }

        foreach (var (variantId, afterV) in delta.After.Variants)
        {
            if (!delta.Before.Variants.TryGetValue(variantId, out var beforeV) ||
                !trackedVariantsById.TryGetValue(variantId, out var trackedVariant))
            {
                continue;
            }

            if (beforeV != afterV)
            {
                var proposedVariant = src.Products.First(v => v.Id == variantId);
                ApplyVariantScalarDelta(trackedVariant, beforeV, afterV, proposedVariant);
            }
        }

        foreach (var addedVariant in delta.AddedVariants)
        {
            if (trackedVariantsById.ContainsKey(addedVariant.Id)) continue;
            addedVariant.ProductRootId = tracked.Id;
            addedVariant.ProductRoot = tracked;
            tracked.Products.Add(addedVariant);
            db.Products.Add(addedVariant);
            trackedVariantsById[addedVariant.Id] = addedVariant;
        }

        // Variant warehouses diff
        foreach (var (variantId, removedWhIds) in delta.RemovedVariantWarehouses)
        {
            if (!trackedVariantsById.TryGetValue(variantId, out var trackedVariant)) continue;
            foreach (var pw in trackedVariant.ProductWarehouses.Where(x => removedWhIds.Contains(x.WarehouseId)).ToList())
            {
                trackedVariant.ProductWarehouses.Remove(pw);
                db.ProductWarehouses.Remove(pw);
            }
        }

        if (delta.UpsertedVariantWarehouses.Count > 0)
        {
            var allWhIds = delta.UpsertedVariantWarehouses.Values
                .SelectMany(m => m.Keys)
                .Distinct()
                .ToList();
            var validWhIds = (await db.Warehouses
                .AsNoTracking()
                .Where(w => allWhIds.Contains(w.Id))
                .Select(w => w.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();

            foreach (var (variantId, whMap) in delta.UpsertedVariantWarehouses)
            {
                if (!trackedVariantsById.TryGetValue(variantId, out var trackedVariant)) continue;
                var beforeMap = delta.Before.VariantWarehouses.GetValueOrDefault(variantId);

                foreach (var (whId, afterWh) in whMap)
                {
                    if (!validWhIds.Contains(whId)) continue;
                    var existing = trackedVariant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == whId);
                    if (existing == null)
                    {
                        var added = new ProductWarehouse
                        {
                            ProductId = trackedVariant.Id,
                            WarehouseId = whId,
                            ReorderPoint = afterWh.ReorderPoint,
                            ReorderQuantity = afterWh.ReorderQuantity,
                            TrackStock = afterWh.TrackStock,
                            AllowBackorder = afterWh.AllowBackorder,
                            BackorderLimit = afterWh.BackorderLimit
                        };
                        ProductService.ApplyWarehouseStockDelta(added, afterWh.Stock, afterWh.ReservedStock);
                        trackedVariant.ProductWarehouses.Add(added);
                        db.ProductWarehouses.Add(added);
                    }
                    else
                    {
                        var beforeWh = beforeMap?.GetValueOrDefault(whId);
                        if (beforeWh == null || beforeWh.ReorderPoint != afterWh.ReorderPoint) existing.ReorderPoint = afterWh.ReorderPoint;
                        if (beforeWh == null || beforeWh.ReorderQuantity != afterWh.ReorderQuantity) existing.ReorderQuantity = afterWh.ReorderQuantity;
                        if (beforeWh == null || beforeWh.TrackStock != afterWh.TrackStock) existing.TrackStock = afterWh.TrackStock;
                        if (beforeWh == null || beforeWh.AllowBackorder != afterWh.AllowBackorder) existing.AllowBackorder = afterWh.AllowBackorder;
                        if (beforeWh == null || beforeWh.BackorderLimit != afterWh.BackorderLimit) existing.BackorderLimit = afterWh.BackorderLimit;

                        int? newStock = beforeWh == null || beforeWh.Stock != afterWh.Stock ? afterWh.Stock : null;
                        int? newReserved = beforeWh == null || beforeWh.ReservedStock != afterWh.ReservedStock ? afterWh.ReservedStock : null;
                        if (newStock.HasValue || newReserved.HasValue)
                        {
                            ProductService.ApplyWarehouseStockDelta(existing, newStock, newReserved);
                        }
                    }
                }
            }
        }
    }

    private static VariantState CaptureVariant(Product v) => new(
        v.Default,
        v.Name,
        v.CostOfGoods,
        v.Price,
        v.OnSale,
        v.PreviousPrice,
        v.SaleStartUtc,
        v.SaleEndUtc,
        v.AvailableForPurchase,
        v.CanPurchase,
        v.ExcludeRootProductImages,
        v.Gtin,
        v.Sku,
        v.SupplierSku,
        v.DateUpdated,
        v.ShoppingFeedTitle,
        v.ShoppingFeedDescription,
        v.ShoppingFeedColour,
        v.ShoppingFeedMaterial,
        v.ShoppingFeedSize,
        v.ShoppingFeedBrand,
        v.ShoppingFeedCondition,
        v.ShoppingFeedWidth,
        v.ShoppingFeedHeight,
        v.RemoveFromFeed,
        v.VariantOptionsKey,
        v.Url,
        v.ShippingRestrictionMode,
        v.HsCode,
        v.IsBundle,
        v.BundleFulfilmentMode,
        v.IsPreOrder,
        v.ExpectedReleaseDateUtc,
        SerializeJson(v.Images),
        SerializeJson(v.PackageConfigurations));

    private static VariantWarehouseState CaptureVariantWarehouse(ProductWarehouse pw) => new(
        pw.Stock,
        pw.ReorderPoint,
        pw.ReorderQuantity,
        pw.TrackStock,
        pw.ReservedStock,
        pw.AllowBackorder,
        pw.BackorderLimit);

    private static void ApplyVariantScalarDelta(Product target, VariantState b, VariantState a, Product proposed)
    {
        if (b.Default != a.Default) target.Default = a.Default;
        if (b.Name != a.Name) target.Name = a.Name;
        if (b.CostOfGoods != a.CostOfGoods) target.CostOfGoods = a.CostOfGoods;
        if (b.Price != a.Price) target.Price = a.Price;
        if (b.OnSale != a.OnSale) target.OnSale = a.OnSale;
        if (b.PreviousPrice != a.PreviousPrice) target.PreviousPrice = a.PreviousPrice;
        if (b.SaleStartUtc != a.SaleStartUtc) target.SaleStartUtc = a.SaleStartUtc;
        if (b.SaleEndUtc != a.SaleEndUtc) target.SaleEndUtc = a.SaleEndUtc;
        if (b.AvailableForPurchase != a.AvailableForPurchase) target.AvailableForPurchase = a.AvailableForPurchase;
        if (b.CanPurchase != a.CanPurchase) target.CanPurchase = a.CanPurchase;
        if (b.ExcludeRootProductImages != a.ExcludeRootProductImages) target.ExcludeRootProductImages = a.ExcludeRootProductImages;
        if (b.Gtin != a.Gtin) target.Gtin = a.Gtin;
        if (b.Sku != a.Sku) target.Sku = a.Sku;
        if (b.SupplierSku != a.SupplierSku) target.SupplierSku = a.SupplierSku;
        if (b.DateUpdated != a.DateUpdated) target.DateUpdated = a.DateUpdated;
        if (b.ShoppingFeedTitle != a.ShoppingFeedTitle) target.ShoppingFeedTitle = a.ShoppingFeedTitle;
        if (b.ShoppingFeedDescription != a.ShoppingFeedDescription) target.ShoppingFeedDescription = a.ShoppingFeedDescription;
        if (b.ShoppingFeedColour != a.ShoppingFeedColour) target.ShoppingFeedColour = a.ShoppingFeedColour;
        if (b.ShoppingFeedMaterial != a.ShoppingFeedMaterial) target.ShoppingFeedMaterial = a.ShoppingFeedMaterial;
        if (b.ShoppingFeedSize != a.ShoppingFeedSize) target.ShoppingFeedSize = a.ShoppingFeedSize;
        if (b.ShoppingFeedBrand != a.ShoppingFeedBrand) target.ShoppingFeedBrand = a.ShoppingFeedBrand;
        if (b.ShoppingFeedCondition != a.ShoppingFeedCondition) target.ShoppingFeedCondition = a.ShoppingFeedCondition;
        if (b.ShoppingFeedWidth != a.ShoppingFeedWidth) target.ShoppingFeedWidth = a.ShoppingFeedWidth;
        if (b.ShoppingFeedHeight != a.ShoppingFeedHeight) target.ShoppingFeedHeight = a.ShoppingFeedHeight;
        if (b.RemoveFromFeed != a.RemoveFromFeed) target.RemoveFromFeed = a.RemoveFromFeed;
        if (b.VariantOptionsKey != a.VariantOptionsKey) target.VariantOptionsKey = a.VariantOptionsKey;
        if (b.Url != a.Url) target.Url = a.Url;
        if (b.ShippingRestrictionMode != a.ShippingRestrictionMode) target.ShippingRestrictionMode = a.ShippingRestrictionMode;
        if (b.HsCode != a.HsCode) target.HsCode = a.HsCode;
        if (b.IsBundle != a.IsBundle) target.IsBundle = a.IsBundle;
        if (b.BundleFulfilmentMode != a.BundleFulfilmentMode) target.BundleFulfilmentMode = a.BundleFulfilmentMode;
        if (b.IsPreOrder != a.IsPreOrder) target.IsPreOrder = a.IsPreOrder;
        if (b.ExpectedReleaseDateUtc != a.ExpectedReleaseDateUtc) target.ExpectedReleaseDateUtc = a.ExpectedReleaseDateUtc;

        if (!string.Equals(b.ImagesJson, a.ImagesJson, StringComparison.Ordinal))
        {
            target.Images = [.. proposed.Images];
        }

        if (!string.Equals(b.PackageConfigurationsJson, a.PackageConfigurationsJson, StringComparison.Ordinal))
        {
            target.PackageConfigurations = proposed.PackageConfigurations
                .Select(p => new ProductPackage
                {
                    Weight = p.Weight,
                    LengthCm = p.LengthCm,
                    WidthCm = p.WidthCm,
                    HeightCm = p.HeightCm
                })
                .ToList();
        }
    }

    private static bool MatchesTag(TagLinkState left, TagLinkState right)
    {
        if (left.ProductTagId != Guid.Empty && left.ProductTagId == right.ProductTagId)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(left.NormalizedName) &&
               string.Equals(left.NormalizedName, right.NormalizedName, StringComparison.OrdinalIgnoreCase);
    }

    private static string SerializeJson<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);
}
