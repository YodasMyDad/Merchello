using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductCollectionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductCollectionFactory productCollectionFactory,
    ILogger<ProductCollectionService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    SlugHelper? slugHelper = null,
    ICacheService? cacheService = null,
    ISmartCollectionService? smartCollectionService = null,
    ICurrencyService? currencyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductSearchService? productSearchService = null) : IProductCollectionService
{
    private const int MaxNameLength = 500;
    private const int MaxSlugLength = 500;
    private const int MaxPageTitleLength = 200;
    private const int MaxMetaDescriptionLength = 500;
    private const int MaxSearchIndividualReindexCount = 200;

    private readonly SlugHelper _slugHelper = slugHelper ?? new SlugHelper();

    /// <summary>
    /// Creates a new ProductCollection
    /// </summary>
    public Task<CrudResult<ProductCollection>> CreateProductCollection(
        string name,
        CancellationToken cancellationToken = default)
        => CreateProductCollection(name, id: null, cancellationToken);

    /// <summary>
    /// Creates a new ProductCollection with an optional deterministic ID (returning existing if already present).
    /// </summary>
    public Task<CrudResult<ProductCollection>> CreateProductCollection(
        string name,
        Guid? id,
        CancellationToken cancellationToken = default)
        => CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = name,
            Id = id
        }, cancellationToken);

    /// <summary>
    /// Creates a new rich or automated (Smart) product collection.
    /// </summary>
    public async Task<CrudResult<ProductCollection>> CreateCollectionAsync(
        CreateProductCollectionParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductCollection>();
        var trimmedName = parameters.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            result.AddErrorMessage("Collection name is required.");
            return result;
        }

        if (trimmedName.Length > MaxNameLength)
        {
            result.AddErrorMessage($"Collection name cannot exceed {MaxNameLength} characters.");
            return result;
        }

        var pageTitle = NormalizeOptionalString(parameters.PageTitle);
        if (pageTitle?.Length > MaxPageTitleLength)
        {
            result.AddErrorMessage($"Page title cannot exceed {MaxPageTitleLength} characters.");
            return result;
        }

        var metaDescription = NormalizeOptionalString(parameters.MetaDescription);
        if (metaDescription?.Length > MaxMetaDescriptionLength)
        {
            result.AddErrorMessage($"Meta description cannot exceed {MaxMetaDescriptionLength} characters.");
            return result;
        }

        if (!Enum.IsDefined(parameters.CollectionType))
        {
            result.AddErrorMessage("Unsupported collection type.");
            return result;
        }

        if (!Enum.IsDefined(parameters.DefaultSortOrder))
        {
            result.AddErrorMessage("Unsupported default sort order.");
            return result;
        }

        if (!Enum.IsDefined(parameters.RuleMatchMode))
        {
            result.AddErrorMessage("Unsupported rule match mode.");
            return result;
        }

        List<CollectionRule>? normalizedRules = null;
        if (parameters.CollectionType == CollectionType.Automated)
        {
            var validation = CollectionRuleEvaluator.ValidateRules(parameters.Rules);
            if (!validation.IsValid)
            {
                foreach (var error in validation.Errors)
                {
                    result.AddErrorMessage(error);
                }
                return result;
            }

            normalizedRules = parameters.Rules!
                .Select(r => new CollectionRule
                {
                    Field = r.Field,
                    Operator = r.Operator,
                    Value = r.Value?.Trim() ?? string.Empty
                })
                .ToList();
        }

        ProductCollection? collection = null;
        var createdNew = false;
        var hasExplicitSlug = !string.IsNullOrWhiteSpace(parameters.Slug);
        const int maxSlugRetryAttempts = 3;

        for (var attempt = 1; attempt <= maxSlugRetryAttempts; attempt++)
        {
            result = new CrudResult<ProductCollection>();
            collection = null;
            createdNew = false;
            string? attemptedSlug = null;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        if (parameters.Id.HasValue && parameters.Id.Value != Guid.Empty)
                        {
                            var existing = await db.ProductCollections.FindAsync([parameters.Id.Value], cancellationToken);
                            if (existing != null)
                            {
                                collection = existing;
                                return true;
                            }
                        }

                        var (resolvedSlug, slugError) = await ResolveUniqueSlugAsync(
                            db,
                            explicitSlug: parameters.Slug,
                            fallbackName: trimmedName,
                            excludeCollectionId: null,
                            cancellationToken);

                        if (slugError != null)
                        {
                            result.AddErrorMessage(slugError);
                            return false;
                        }

                        attemptedSlug = resolvedSlug;
                        collection = productCollectionFactory.Create(
                            name: trimmedName,
                            slug: resolvedSlug,
                            description: NormalizeOptionalString(parameters.Description),
                            imageMediaKey: parameters.ImageMediaKey,
                            pageTitle: pageTitle,
                            metaDescription: metaDescription,
                            noIndex: parameters.NoIndex,
                            defaultSortOrder: parameters.DefaultSortOrder,
                            collectionType: parameters.CollectionType,
                            ruleMatchMode: parameters.RuleMatchMode,
                            rules: normalizedRules,
                            id: parameters.Id);

                        db.ProductCollections.Add(collection);
                        await db.SaveChangesAsync(cancellationToken);
                        createdNew = true;
                        return true;
                    }, cancellationToken);

                    scope.Complete();
                }

                break;
            }
            catch (DbUpdateException ex) when (IsSlugUniqueConstraintViolation(ex))
            {
                if (hasExplicitSlug)
                {
                    result.AddErrorMessage($"A collection with slug '{attemptedSlug ?? parameters.Slug?.Trim()}' already exists.");
                    return result;
                }

                if (attempt < maxSlugRetryAttempts)
                {
                    logger.LogWarning(
                        ex,
                        "Concurrent collection auto-slug collision for '{Name}'. Retry {Attempt}/{MaxAttempts}.",
                        trimmedName,
                        attempt,
                        maxSlugRetryAttempts);
                    continue;
                }

                logger.LogError(ex, "Failed to save collection '{Name}' due to repeated slug collisions.", trimmedName);
                result.AddErrorMessage("Could not generate a unique collection slug. Please try again.");
                return result;
            }
            catch (DbUpdateException ex)
            {
                logger.LogError(ex, "Failed to create collection '{Name}'.", trimmedName);
                result.AddErrorMessage("Failed to save collection.");
                return result;
            }
        }

        if (!result.Success || collection == null)
        {
            return result;
        }

        if (createdNew && collection.CollectionType == CollectionType.Automated && smartCollectionService != null)
        {
            var refreshResult = await smartCollectionService.RefreshCollectionAsync(collection.Id, cancellationToken);
            if (refreshResult.Success && refreshResult.ResultObject != null)
            {
                collection.LastEvaluatedAtUtc = refreshResult.ResultObject.EvaluatedAtUtc;
            }
        }

        if (createdNew)
        {
            await InvalidateCatalogCacheAsync(cancellationToken);
        }

        result.ResultObject = collection;
        return result;
    }

    /// <summary>
    /// Updates a product collection name (preserving existing metadata and rules).
    /// </summary>
    public Task<CrudResult<ProductCollection>> UpdateProductCollection(
        Guid id,
        string name,
        CancellationToken cancellationToken = default)
        => UpdateCollectionAsync(new UpdateProductCollectionParameters
        {
            Id = id,
            Name = name
        }, cancellationToken);

    /// <summary>
    /// Updates a product collection's metadata, SEO, default sort order, and smart rules.
    /// </summary>
    public async Task<CrudResult<ProductCollection>> UpdateCollectionAsync(
        UpdateProductCollectionParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductCollection>();
        var trimmedName = parameters.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            result.AddErrorMessage("Collection name is required.");
            return result;
        }

        if (trimmedName.Length > MaxNameLength)
        {
            result.AddErrorMessage($"Collection name cannot exceed {MaxNameLength} characters.");
            return result;
        }

        if (parameters.PageTitle != null && parameters.PageTitle.Trim().Length > MaxPageTitleLength)
        {
            result.AddErrorMessage($"Page title cannot exceed {MaxPageTitleLength} characters.");
            return result;
        }

        if (parameters.MetaDescription != null && parameters.MetaDescription.Trim().Length > MaxMetaDescriptionLength)
        {
            result.AddErrorMessage($"Meta description cannot exceed {MaxMetaDescriptionLength} characters.");
            return result;
        }

        if (parameters.CollectionType.HasValue && !Enum.IsDefined(parameters.CollectionType.Value))
        {
            result.AddErrorMessage("Unsupported collection type.");
            return result;
        }

        if (parameters.DefaultSortOrder.HasValue && !Enum.IsDefined(parameters.DefaultSortOrder.Value))
        {
            result.AddErrorMessage("Unsupported default sort order.");
            return result;
        }

        if (parameters.RuleMatchMode.HasValue && !Enum.IsDefined(parameters.RuleMatchMode.Value))
        {
            result.AddErrorMessage("Unsupported rule match mode.");
            return result;
        }

        ProductCollection? updatedCollection = null;
        var shouldRefreshAutomated = false;
        var nameChanged = false;
        List<Guid> memberRootIdsForSearchSync = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var collection = await db.ProductCollections
                    .FirstOrDefaultAsync(c => c.Id == parameters.Id, cancellationToken);

                if (collection == null)
                {
                    result.AddErrorMessage("Collection not found");
                    return false;
                }

                var previousName = collection.Name;
                var previousType = collection.CollectionType;
                var targetType = parameters.CollectionType ?? collection.CollectionType;
                var targetMatchMode = parameters.RuleMatchMode ?? collection.RuleMatchMode;
                IReadOnlyCollection<CollectionRule>? candidateRules = parameters.Rules != null
                    ? parameters.Rules
                    : collection.Rules;

                List<CollectionRule>? targetRules = null;
                if (targetType == CollectionType.Automated)
                {
                    var validation = CollectionRuleEvaluator.ValidateRules(candidateRules);
                    if (!validation.IsValid)
                    {
                        foreach (var error in validation.Errors)
                        {
                            result.AddErrorMessage(error);
                        }
                        return false;
                    }

                    targetRules = candidateRules!
                        .Select(r => new CollectionRule
                        {
                            Field = r.Field,
                            Operator = r.Operator,
                            Value = r.Value?.Trim() ?? string.Empty
                        })
                        .ToList();
                }

                // Resolve slug: explicit value validates uniqueness; legacy null slug auto-fills cleanly
                if (parameters.Slug != null)
                {
                    var requestedSlug = parameters.Slug.Trim();
                    var (resolvedSlug, slugError) = await ResolveUniqueSlugAsync(
                        db,
                        explicitSlug: string.IsNullOrEmpty(requestedSlug) ? null : requestedSlug,
                        fallbackName: trimmedName,
                        excludeCollectionId: collection.Id,
                        cancellationToken);

                    if (slugError != null)
                    {
                        result.AddErrorMessage(slugError);
                        return false;
                    }

                    collection.Slug = resolvedSlug;
                }
                else if (string.IsNullOrWhiteSpace(collection.Slug))
                {
                    var (resolvedSlug, _) = await ResolveUniqueSlugAsync(
                        db,
                        explicitSlug: null,
                        fallbackName: trimmedName,
                        excludeCollectionId: collection.Id,
                        cancellationToken);
                    collection.Slug = resolvedSlug;
                }

                collection.Name = trimmedName;
                nameChanged = !string.Equals(previousName, trimmedName, StringComparison.Ordinal);

                if (parameters.Description != null)
                {
                    collection.Description = NormalizeOptionalString(parameters.Description);
                }

                if (parameters.ClearImage)
                {
                    collection.ImageMediaKey = null;
                }
                else if (parameters.ImageMediaKey.HasValue)
                {
                    collection.ImageMediaKey = parameters.ImageMediaKey.Value == Guid.Empty
                        ? null
                        : parameters.ImageMediaKey.Value;
                }

                if (parameters.PageTitle != null)
                {
                    collection.PageTitle = NormalizeOptionalString(parameters.PageTitle);
                }

                if (parameters.MetaDescription != null)
                {
                    collection.MetaDescription = NormalizeOptionalString(parameters.MetaDescription);
                }

                if (parameters.NoIndex.HasValue)
                {
                    collection.NoIndex = parameters.NoIndex.Value;
                }

                if (parameters.DefaultSortOrder.HasValue)
                {
                    collection.DefaultSortOrder = parameters.DefaultSortOrder.Value;
                }

                collection.CollectionType = targetType;
                collection.RuleMatchMode = targetMatchMode;
                collection.Rules = targetType == CollectionType.Automated ? targetRules : null;
                collection.DateUpdatedUtc = DateTime.UtcNow;
                collection.DateCreatedUtc ??= collection.DateUpdatedUtc;

                // Switching Automated -> Manual keeps current products as manually curated rows
                if (previousType == CollectionType.Automated && targetType == CollectionType.Manual)
                {
                    var existingAutomaticRows = await db.ProductRootCollections
                        .Where(prc => prc.CollectionId == collection.Id && prc.IsAutomatic)
                        .ToListAsync(cancellationToken);
                    foreach (var row in existingAutomaticRows)
                    {
                        row.IsAutomatic = false;
                    }
                    collection.LastEvaluatedAtUtc = null;
                }

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                updatedCollection = collection;
                shouldRefreshAutomated = targetType == CollectionType.Automated &&
                                         (previousType != CollectionType.Automated ||
                                          parameters.RuleMatchMode.HasValue ||
                                          parameters.Rules != null);

                if (nameChanged)
                {
                    memberRootIdsForSearchSync = await db.ProductRootCollections
                        .AsNoTracking()
                        .Where(prc => prc.CollectionId == collection.Id)
                        .Select(prc => prc.ProductRootId)
                        .Distinct()
                        .ToListAsync(cancellationToken);
                }

                return true;
            }, cancellationToken);

            scope.Complete();
        }

        if (!result.Success || updatedCollection == null)
        {
            return result;
        }

        if (shouldRefreshAutomated && smartCollectionService != null)
        {
            var refreshResult = await smartCollectionService.RefreshCollectionAsync(updatedCollection.Id, cancellationToken);
            if (refreshResult.Success && refreshResult.ResultObject != null)
            {
                updatedCollection.LastEvaluatedAtUtc = refreshResult.ResultObject.EvaluatedAtUtc;
            }
        }

        if (nameChanged)
        {
            // When renamed after a smart refresh, also re-index surviving members so CollectionNames stays current
            if (shouldRefreshAutomated)
            {
                using var readScope = efCoreScopeProvider.CreateScope();
                memberRootIdsForSearchSync = await readScope.ExecuteWithContextAsync(async db =>
                    await db.ProductRootCollections
                        .AsNoTracking()
                        .Where(prc => prc.CollectionId == updatedCollection.Id)
                        .Select(prc => prc.ProductRootId)
                        .Distinct()
                        .ToListAsync(cancellationToken));
                readScope.Complete();
            }

            await SyncSearchIndexAsync(memberRootIdsForSearchSync, cancellationToken);
        }

        await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: nameChanged || shouldRefreshAutomated);
        result.ResultObject = updatedCollection;
        return result;
    }

    /// <summary>
    /// Deletes a product collection
    /// </summary>
    public async Task<CrudResult<bool>> DeleteProductCollection(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        List<Guid> affectedProductRootIds = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var collection = await db.ProductCollections
                    .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

                if (collection == null)
                {
                    result.AddErrorMessage("Collection not found");
                    return false;
                }

                var links = await db.ProductRootCollections
                    .Where(prc => prc.CollectionId == id)
                    .ToListAsync(cancellationToken);
                affectedProductRootIds = links.Select(l => l.ProductRootId).Distinct().ToList();

                if (links.Count > 0)
                {
                    db.ProductRootCollections.RemoveRange(links);
                }

                db.ProductCollections.Remove(collection);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                result.ResultObject = result.Success;
                return result.Success;
            }, cancellationToken);

            scope.Complete();
        }

        if (result.Success)
        {
            await SyncSearchIndexAsync(affectedProductRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return result;
    }

    /// <summary>
    /// Gets all product collections
    /// </summary>
    public async Task<List<ProductCollection>> GetProductCollections(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductCollections.AsNoTracking().OrderBy(pc => pc.Name).ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all product collections with product counts and merchandising metadata.
    /// </summary>
    public Task<List<ProductCollectionDto>> GetProductCollectionsWithCounts(CancellationToken cancellationToken = default) =>
        LoadProductCollectionsWithCountsAsync(shopCounts: false, cancellationToken);

    /// <inheritdoc />
    public Task<List<ProductCollectionDto>> GetProductCollectionsWithShopCountsAsync(CancellationToken cancellationToken = default) =>
        LoadProductCollectionsWithCountsAsync(shopCounts: true, cancellationToken);

    private async Task<List<ProductCollectionDto>> LoadProductCollectionsWithCountsAsync(
        bool shopCounts,
        CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
        {
            if (allowedProductRootIds == null)
            {
                return await db.ProductCollections
                    .AsNoTracking()
                    .OrderBy(pc => pc.Name)
                    .Select(pc => new
                    {
                        pc.Id,
                        pc.Name,
                        pc.Slug,
                        pc.Description,
                        pc.ImageMediaKey,
                        pc.DefaultSortOrder,
                        pc.CollectionType,
                        pc.RuleMatchMode,
                        pc.Rules,
                        pc.LastEvaluatedAtUtc,
                        ProductCount = shopCounts
                            ? pc.ProductRootCollections.Count(prc =>
                                prc.ProductRoot.Status == ProductStatus.Active &&
                                (prc.ProductRoot.PublishAtUtc == null || prc.ProductRoot.PublishAtUtc <= nowUtc) &&
                                (prc.ProductRoot.UnpublishAtUtc == null || prc.ProductRoot.UnpublishAtUtc > nowUtc) &&
                                prc.ProductRoot.Products.Any(p => p.Default && p.AvailableForPurchase && p.CanPurchase))
                            : pc.ProductRootCollections.Count
                    })
                    .ToListAsync(cancellationToken);
            }

            var allowedList = allowedProductRootIds.ToList();
            return await db.ProductCollections
                .AsNoTracking()
                .OrderBy(pc => pc.Name)
                .Select(pc => new
                {
                    pc.Id,
                    pc.Name,
                    pc.Slug,
                    pc.Description,
                    pc.ImageMediaKey,
                    pc.DefaultSortOrder,
                    pc.CollectionType,
                    pc.RuleMatchMode,
                    pc.Rules,
                    pc.LastEvaluatedAtUtc,
                    ProductCount = allowedList.Count == 0
                        ? 0
                        : shopCounts
                            ? pc.ProductRootCollections.Count(prc =>
                                allowedList.Contains(prc.ProductRootId) &&
                                prc.ProductRoot.Status == ProductStatus.Active &&
                                (prc.ProductRoot.PublishAtUtc == null || prc.ProductRoot.PublishAtUtc <= nowUtc) &&
                                (prc.ProductRoot.UnpublishAtUtc == null || prc.ProductRoot.UnpublishAtUtc > nowUtc) &&
                                prc.ProductRoot.Products.Any(p => p.Default && p.AvailableForPurchase && p.CanPurchase))
                            : pc.ProductRootCollections.Count(prc => allowedList.Contains(prc.ProductRootId))
                })
                .ToListAsync(cancellationToken);
        });
        scope.Complete();

        return rows.Select(pc => new ProductCollectionDto
        {
            Id = pc.Id,
            Name = pc.Name ?? string.Empty,
            Slug = !string.IsNullOrWhiteSpace(pc.Slug)
                ? pc.Slug
                : GenerateSafeBaseSlug(pc.Name, pc.Id),
            Description = pc.Description,
            ImageMediaKey = pc.ImageMediaKey,
            DefaultSortOrder = pc.DefaultSortOrder,
            CollectionType = pc.CollectionType,
            RuleMatchMode = pc.RuleMatchMode,
            RuleCount = pc.Rules?.Count ?? 0,
            LastEvaluatedAtUtc = pc.LastEvaluatedAtUtc,
            ProductCount = pc.ProductCount
        }).ToList();
    }

    /// <summary>
    /// Gets full merchandising, SEO, sorting, and rule details for a single collection.
    /// </summary>
    public async Task<ProductCollectionDetailDto?> GetCollectionDetailAsync(
        Guid collectionId,
        CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var collection = await db.ProductCollections
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
            if (collection == null)
            {
                return ((ProductCollection?)null, 0);
            }

            int productCount;
            if (allowedProductRootIds == null)
            {
                productCount = await db.ProductRootCollections
                    .AsNoTracking()
                    .CountAsync(prc => prc.CollectionId == collectionId, cancellationToken);
            }
            else if (allowedProductRootIds.Count == 0)
            {
                productCount = 0;
            }
            else
            {
                var allowedList = allowedProductRootIds.ToList();
                productCount = await db.ProductRootCollections
                    .AsNoTracking()
                    .CountAsync(prc => prc.CollectionId == collectionId &&
                                       allowedList.Contains(prc.ProductRootId), cancellationToken);
            }

            return (collection, productCount);
        });
        scope.Complete();

        var (entity, count) = data;
        if (entity == null)
        {
            return null;
        }

        return MapToDetailDto(entity, count);
    }

    /// <summary>
    /// Get a product collection by ID
    /// </summary>
    public async Task<ProductCollection?> GetCollection(Guid collectionId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductCollections
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Get a product collection by slug (case-insensitive, with legacy generated-slug fallback).
    /// </summary>
    public async Task<ProductCollection?> GetCollectionBySlugAsync(
        string slug,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var normalized = slug.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var match = await scope.ExecuteWithContextAsync(async db =>
        {
            var exact = await db.ProductCollections
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Slug != null && c.Slug.ToLower() == normalized, cancellationToken);
            if (exact != null)
            {
                return exact;
            }

            var legacyRows = await db.ProductCollections
                .AsNoTracking()
                .Where(c => c.Slug == null)
                .ToListAsync(cancellationToken);

            return legacyRows.FirstOrDefault(c =>
                string.Equals(GenerateSafeBaseSlug(c.Name, c.Id), normalized, StringComparison.OrdinalIgnoreCase));
        });
        scope.Complete();
        return match;
    }

    /// <summary>
    /// Get multiple product collections by their IDs
    /// </summary>
    public async Task<List<ProductCollection>> GetCollectionsByIds(IEnumerable<Guid> collectionIds, CancellationToken cancellationToken = default)
    {
        var idList = collectionIds.Distinct().ToList();
        if (idList.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (idList.Count <= 500)
            {
                return await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => idList.Contains(c.Id))
                    .ToListAsync(cancellationToken);
            }

            List<ProductCollection> loaded = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => chunkIds.Contains(c.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Queries products inside a collection with search, store scoping, and merchandising sort order.
    /// </summary>
    public async Task<CollectionProductsPageDto?> GetCollectionProductsAsync(
        CollectionProductsQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(
            multiStoreService,
            cancellationToken);

        ProductCollection? collection;
        List<CollectionProductSortCandidate> candidates;
        Dictionary<Guid, int> salesByRoot = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (collection, candidates, salesByRoot) = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.ProductCollections
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == parameters.CollectionId, cancellationToken);
                if (found == null)
                {
                    return ((ProductCollection?)null, new List<CollectionProductSortCandidate>(), new Dictionary<Guid, int>());
                }

                if (allowedProductRootIds is { Count: 0 })
                {
                    return (found, new List<CollectionProductSortCandidate>(), new Dictionary<Guid, int>());
                }

                IQueryable<ProductRootCollection> linkQuery = db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => prc.CollectionId == parameters.CollectionId);

                if (allowedProductRootIds != null)
                {
                    var allowedList = allowedProductRootIds.ToList();
                    linkQuery = linkQuery.Where(prc => allowedList.Contains(prc.ProductRootId));
                }

                if (!string.IsNullOrWhiteSpace(parameters.Search))
                {
                    var term = parameters.Search.Trim().ToLower();
                    linkQuery = linkQuery.Where(prc =>
                        (prc.ProductRoot.RootName != null && prc.ProductRoot.RootName.ToLower().Contains(term)) ||
                        (prc.ProductRoot.Vendor != null && prc.ProductRoot.Vendor.ToLower().Contains(term)) ||
                        prc.ProductRoot.Products.Any(p => p.Sku != null && p.Sku.ToLower().Contains(term)));
                }

                var links = await linkQuery
                    .Select(prc => new
                    {
                        prc.ProductRootId,
                        prc.SortOrder,
                        prc.IsAutomatic,
                        prc.ProductRoot.RootName,
                        prc.ProductRoot.RootUrl,
                        prc.ProductRoot.Vendor,
                        prc.ProductRoot.Status,
                        prc.ProductRoot.IsDigitalProduct,
                        ProductTypeName = prc.ProductRoot.ProductType != null ? prc.ProductRoot.ProductType.Name : null,
                        prc.ProductRoot.RootImages
                    })
                    .ToListAsync(cancellationToken);

                if (links.Count == 0)
                {
                    return (found, new List<CollectionProductSortCandidate>(), new Dictionary<Guid, int>());
                }

                var rootIds = links.Select(l => l.ProductRootId).Distinct().ToList();
                var rootWarehouseRows = await QueryInChunksAsync(
                    rootIds,
                    chunk => db.ProductRootWarehouses
                        .AsNoTracking()
                        .Where(prw => chunk.Contains(prw.ProductRootId))
                        .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
                        .ToListAsync(cancellationToken));
                var rootWarehousesByRoot = rootWarehouseRows
                    .GroupBy(x => x.ProductRootId)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.WarehouseId).Distinct().ToList());

                var variantRows = await QueryInChunksAsync(
                    rootIds,
                    chunk => db.Products
                        .AsNoTracking()
                        .Where(p => chunk.Contains(p.ProductRootId))
                        .Select(p => new
                        {
                            p.Id,
                            p.ProductRootId,
                            p.Sku,
                            p.Default,
                            p.Price,
                            p.PreviousPrice,
                            p.OnSale,
                            p.SaleStartUtc,
                            p.SaleEndUtc,
                            p.AvailableForPurchase,
                            p.CanPurchase,
                            p.DateCreated,
                            p.IsBundle,
                            p.BundleFulfilmentMode,
                            p.Images
                        })
                        .ToListAsync(cancellationToken));

                var variantIds = variantRows.Select(v => v.Id).Distinct().ToList();
                var variantWarehouseRows = await QueryInChunksAsync(
                    variantIds,
                    chunk => db.ProductWarehouses
                        .AsNoTracking()
                        .Where(pw => chunk.Contains(pw.ProductId))
                        .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.TrackStock, pw.Stock, pw.ReservedStock })
                        .ToListAsync(cancellationToken));
                var warehousesByVariant = variantWarehouseRows
                    .GroupBy(x => x.ProductId)
                    .ToDictionary(
                        g => g.Key,
                        g => (IReadOnlyList<SearchBundleAvailabilityHelper.ProjectedVariantWarehouse>)g
                            .Select(x => new SearchBundleAvailabilityHelper.ProjectedVariantWarehouse(
                                x.WarehouseId,
                                x.TrackStock,
                                x.Stock,
                                x.ReservedStock))
                            .ToList());

                var explodeBundleIds = variantRows
                    .Where(v => v.IsBundle && v.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                    .Select(v => v.Id)
                    .Distinct()
                    .ToList();
                var explodedBundleInStockWarehouses = explodeBundleIds.Count > 0
                    ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(
                        db,
                        explodeBundleIds,
                        cancellationToken)
                    : new Dictionary<Guid, HashSet<Guid>>();

                var variantsByRoot = variantRows
                    .GroupBy(v => v.ProductRootId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                var effectiveSort = parameters.SortOrder ?? found.DefaultSortOrder;
                var salesMap = new Dictionary<Guid, int>();
                if (effectiveSort == CollectionSortOrder.BestSelling)
                {
                    var productIdToRootId = variantRows.ToDictionary(v => v.Id, v => v.ProductRootId);
                    var productIds = productIdToRootId.Keys.ToList();
                    var lineItemSales = await QueryInChunksAsync(
                        productIds,
                        chunk => db.LineItems
                            .AsNoTracking()
                            .Where(li => li.LineItemType == LineItemType.Product &&
                                         li.ProductId != null &&
                                         chunk.Contains(li.ProductId.Value) &&
                                         li.Order != null &&
                                         li.Order.Status == OrderStatus.Completed &&
                                         li.Order.Invoice != null &&
                                         !li.Order.Invoice.IsDeleted &&
                                         !li.Order.Invoice.IsCancelled)
                            .ApplyStoreScope(storeContext, li => li.Order!.StoreId)
                            .GroupBy(li => li.ProductId!.Value)
                            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(li => li.Quantity) })
                            .ToListAsync(cancellationToken));

                    foreach (var sale in lineItemSales)
                    {
                        if (productIdToRootId.TryGetValue(sale.ProductId, out var rId))
                        {
                            salesMap[rId] = salesMap.GetValueOrDefault(rId) + sale.Quantity;
                        }
                    }
                }

                var built = links.Select(l =>
                {
                    var variants = variantsByRoot.GetValueOrDefault(l.ProductRootId);
                    var defaultVariant = variants?.FirstOrDefault(v => v.Default) ?? variants?.FirstOrDefault();
                    var effectiveSales = variants is { Count: > 0 }
                        ? variants.Select(v => ProductSalePricingExtensions.GetEffectiveSalePricing(
                            v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc)).ToList()
                        : null;
                    var minPrice = effectiveSales is { Count: > 0 } ? effectiveSales.Min(s => s.EffectivePrice) : 0m;
                    var maxPrice = effectiveSales is { Count: > 0 } ? effectiveSales.Max(s => s.EffectivePrice) : 0m;
                    var onSale = effectiveSales?.Any(s => s.IsOnSale) ?? false;
                    var projectedVariants = variants is { Count: > 0 }
                        ? variants.Select(v => new SearchBundleAvailabilityHelper.ProjectedVariantAvailability(
                            v.Id,
                            v.AvailableForPurchase,
                            v.CanPurchase,
                            v.IsBundle,
                            v.BundleFulfilmentMode,
                            warehousesByVariant.GetValueOrDefault(v.Id) ?? [])).ToList()
                        : [];
                    var inStock = SearchBundleAvailabilityHelper.IsProjectedRootInStock(
                        l.IsDigitalProduct,
                        rootWarehousesByRoot.GetValueOrDefault(l.ProductRootId) ?? [],
                        projectedVariants,
                        allowedWarehouseIds,
                        explodedBundleInStockWarehouses);
                    var createdUtc = variants is { Count: > 0 }
                        ? variants.Min(v => v.DateCreated)
                        : DateTime.MinValue;

                    return new CollectionProductSortCandidate
                    {
                        ProductRootId = l.ProductRootId,
                        RootName = l.RootName ?? string.Empty,
                        RootUrl = l.RootUrl,
                        Sku = defaultVariant?.Sku,
                        ImageUrl = l.RootImages.FirstOrDefault() ?? defaultVariant?.Images.FirstOrDefault(),
                        MinPrice = minPrice,
                        MaxPrice = maxPrice,
                        Status = l.Status,
                        Vendor = l.Vendor,
                        ProductTypeName = l.ProductTypeName,
                        VariantCount = variants?.Count ?? 0,
                        InStock = inStock,
                        OnSale = onSale,
                        SortOrder = l.SortOrder,
                        IsAutomatic = l.IsAutomatic,
                        DateCreated = createdUtc
                    };
                }).ToList();

                return (found, built, salesMap);
            });
            scope.Complete();
        }

        if (collection == null)
        {
            return null;
        }

        var sortOrder = parameters.SortOrder ?? collection.DefaultSortOrder;
        var ordered = sortOrder switch
        {
            CollectionSortOrder.BestSelling => candidates
                .OrderByDescending(c => salesByRoot.GetValueOrDefault(c.ProductRootId))
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.TitleAsc => candidates
                .OrderBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.TitleDesc => candidates
                .OrderByDescending(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.PriceAsc => candidates
                .OrderBy(c => c.MinPrice)
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.PriceDesc => candidates
                .OrderByDescending(c => c.MinPrice)
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.Newest => candidates
                .OrderByDescending(c => c.DateCreated)
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            CollectionSortOrder.Oldest => candidates
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList(),
            _ => candidates
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.RootName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ProductRootId)
                .ToList()
        };

        var totalItems = ordered.Count;
        var skip = PagingHelper.GetSkip(page, pageSize);
        var pageSlice = skip < totalItems
            ? ordered.GetRange(skip, Math.Min(pageSize, totalItems - skip))
            : [];

        var (symbol, decimals) = await ResolveCurrencyFormattingAsync(cancellationToken);

        string FormatPrice(decimal amount) => currencyService != null
            ? currencyService.FormatWithSymbol(amount, symbol, decimals)
            : $"{symbol}{amount.ToString($"F{decimals}", System.Globalization.CultureInfo.InvariantCulture)}";

        var items = pageSlice.Select(c =>
        {
            var (statusLabel, statusCssClass) = c.Status switch
            {
                ProductStatus.Draft => ("Draft", "draft"),
                ProductStatus.Archived => ("Archived", "archived"),
                _ => ("Active", "active")
            };

            return new CollectionProductItemDto
            {
                ProductRootId = c.ProductRootId,
                RootName = c.RootName,
                RootUrl = c.RootUrl,
                Sku = c.Sku,
                ImageUrl = c.ImageUrl,
                MinPrice = c.MinPrice,
                MaxPrice = c.MaxPrice,
                FormattedPriceRange = c.MinPrice == c.MaxPrice
                    ? FormatPrice(c.MinPrice)
                    : $"{FormatPrice(c.MinPrice)} – {FormatPrice(c.MaxPrice)}",
                Status = c.Status,
                StatusLabel = statusLabel,
                StatusCssClass = statusCssClass,
                Vendor = c.Vendor,
                ProductTypeName = c.ProductTypeName,
                VariantCount = c.VariantCount,
                InStock = c.InStock,
                OnSale = c.OnSale,
                SortOrder = c.SortOrder,
                IsAutomatic = c.IsAutomatic
            };
        }).ToList();

        return new CollectionProductsPageDto(items, totalItems, page, pageSize);
    }

    /// <summary>
    /// Adds one or more products to a manual collection, appending them after the current max SortOrder.
    /// </summary>
    public async Task<CrudResult<CollectionProductMutationResultDto>> AddProductsToCollectionAsync(
        Guid collectionId,
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<CollectionProductMutationResultDto>();
        var requestedIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (requestedIds.Count == 0)
        {
            result.AddErrorMessage("At least one product ID is required.");
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);

        var scopedIds = allowedProductRootIds == null
            ? requestedIds
            : requestedIds.Where(allowedProductRootIds.Contains).ToList();

        var addedRootIds = new List<Guid>();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var collection = await db.ProductCollections
                    .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
                if (collection == null)
                {
                    result.AddErrorMessage("Collection not found.");
                    return false;
                }

                if (collection.CollectionType == CollectionType.Automated)
                {
                    result.AddErrorMessage("Products in an automated collection are managed automatically by its rules.");
                    return false;
                }

                var validRootIds = scopedIds.Count > 0
                    ? await db.RootProducts
                        .AsNoTracking()
                        .Where(pr => scopedIds.Contains(pr.Id))
                        .Select(pr => pr.Id)
                        .ToListAsync(cancellationToken)
                    : [];

                var existingLinks = await db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => prc.CollectionId == collectionId)
                    .Select(prc => new { prc.ProductRootId, prc.SortOrder })
                    .ToListAsync(cancellationToken);

                var existingSet = existingLinks.Select(x => x.ProductRootId).ToHashSet();
                var nextSort = existingLinks.Count > 0 ? existingLinks.Max(x => x.SortOrder) + 1 : 0;

                var added = 0;
                foreach (var rootId in scopedIds)
                {
                    if (!validRootIds.Contains(rootId) || !existingSet.Add(rootId))
                    {
                        continue;
                    }

                    db.ProductRootCollections.Add(productCollectionFactory.CreateMembership(
                        collectionId,
                        rootId,
                        sortOrder: nextSort++,
                        isAutomatic: false));
                    addedRootIds.Add(rootId);
                    added++;
                }

                if (added > 0)
                {
                    collection.DateUpdatedUtc = DateTime.UtcNow;
                    await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                }

                if (!result.Success)
                {
                    return false;
                }

                var visibleTotal = allowedProductRootIds == null
                    ? existingSet.Count
                    : existingSet.Count(allowedProductRootIds.Contains);

                result.ResultObject = new CollectionProductMutationResultDto
                {
                    AffectedCount = added,
                    TotalProductCount = visibleTotal
                };
                return true;
            }, cancellationToken);

            scope.Complete();
        }

        if (result.Success && addedRootIds.Count > 0)
        {
            await SyncSearchIndexAsync(addedRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return result;
    }

    /// <summary>
    /// Removes one or more products from a manual collection.
    /// </summary>
    public async Task<CrudResult<CollectionProductMutationResultDto>> RemoveProductsFromCollectionAsync(
        Guid collectionId,
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<CollectionProductMutationResultDto>();
        var requestedIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (requestedIds.Count == 0)
        {
            result.AddErrorMessage("At least one product ID is required.");
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);

        var scopedIds = allowedProductRootIds == null
            ? requestedIds
            : requestedIds.Where(allowedProductRootIds.Contains).ToList();

        var removedRootIds = new List<Guid>();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var collection = await db.ProductCollections
                    .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
                if (collection == null)
                {
                    result.AddErrorMessage("Collection not found.");
                    return false;
                }

                if (collection.CollectionType == CollectionType.Automated)
                {
                    result.AddErrorMessage("Products in an automated collection are managed automatically by its rules.");
                    return false;
                }

                var toRemove = scopedIds.Count > 0
                    ? await db.ProductRootCollections
                        .Where(prc => prc.CollectionId == collectionId && scopedIds.Contains(prc.ProductRootId))
                        .ToListAsync(cancellationToken)
                    : [];

                if (toRemove.Count > 0)
                {
                    removedRootIds = toRemove.Select(r => r.ProductRootId).Distinct().ToList();
                    db.ProductRootCollections.RemoveRange(toRemove);
                    collection.DateUpdatedUtc = DateTime.UtcNow;
                    await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                }

                if (!result.Success)
                {
                    return false;
                }

                int remainingTotal;
                if (allowedProductRootIds == null)
                {
                    remainingTotal = await db.ProductRootCollections
                        .AsNoTracking()
                        .CountAsync(prc => prc.CollectionId == collectionId, cancellationToken);
                }
                else if (allowedProductRootIds.Count == 0)
                {
                    remainingTotal = 0;
                }
                else
                {
                    var allowedList = allowedProductRootIds.ToList();
                    remainingTotal = await db.ProductRootCollections
                        .AsNoTracking()
                        .CountAsync(prc => prc.CollectionId == collectionId &&
                                           allowedList.Contains(prc.ProductRootId), cancellationToken);
                }

                result.ResultObject = new CollectionProductMutationResultDto
                {
                    AffectedCount = toRemove.Count,
                    TotalProductCount = remainingTotal
                };
                return true;
            }, cancellationToken);

            scope.Complete();
        }

        if (result.Success && removedRootIds.Count > 0)
        {
            await SyncSearchIndexAsync(removedRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return result;
    }

    /// <summary>
    /// Persists explicit manual Featured sort order for products within a collection.
    /// Works for both manual and automated collections (preserving relative order of any remaining rows).
    /// </summary>
    public async Task<CrudResult<bool>> ReorderCollectionProductsAsync(
        Guid collectionId,
        IReadOnlyList<Guid> orderedProductRootIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (orderedProductRootIds == null || orderedProductRootIds.Count == 0)
        {
            result.AddErrorMessage("Ordered product IDs are required.");
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);

        var reorderedRootIds = new List<Guid>();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var collection = await db.ProductCollections
                    .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
                if (collection == null)
                {
                    result.AddErrorMessage("Collection not found.");
                    return false;
                }

                var links = await db.ProductRootCollections
                    .Where(prc => prc.CollectionId == collectionId)
                    .OrderBy(prc => prc.SortOrder)
                    .ThenBy(prc => prc.ProductRootId)
                    .ToListAsync(cancellationToken);

                var linkByRootId = links.ToDictionary(l => l.ProductRootId);
                var submittedSet = new HashSet<Guid>();
                var submittedLinks = new List<ProductRootCollection>();

                foreach (var rootId in orderedProductRootIds)
                {
                    if (allowedProductRootIds != null && !allowedProductRootIds.Contains(rootId))
                    {
                        continue;
                    }

                    if (linkByRootId.TryGetValue(rootId, out var link) && submittedSet.Add(rootId))
                    {
                        submittedLinks.Add(link);
                    }
                }

                if (submittedLinks.Count == 0)
                {
                    result.ResultObject = true;
                    return true;
                }

                // Preserve the exact slot positions of unsubmitted rows (e.g., other pages or other stores)
                // by splicing submitted items strictly back into the slots they previously occupied.
                var slots = new List<int>(submittedLinks.Count);
                for (var i = 0; i < links.Count; i++)
                {
                    if (submittedSet.Contains(links[i].ProductRootId))
                    {
                        slots.Add(i);
                    }
                }

                for (var i = 0; i < slots.Count; i++)
                {
                    links[slots[i]] = submittedLinks[i];
                }

                for (var i = 0; i < links.Count; i++)
                {
                    if (links[i].SortOrder != i)
                    {
                        links[i].SortOrder = i;
                        reorderedRootIds.Add(links[i].ProductRootId);
                    }
                }

                collection.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                result.ResultObject = result.Success;
                return result.Success;
            }, cancellationToken);

            scope.Complete();
        }

        if (result.Success)
        {
            await SyncSearchIndexAsync(reorderedRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return result;
    }

    /// <summary>
    /// Idempotently populates unique URL slugs and timestamps for any legacy collection rows missing a slug.
    /// </summary>
    public async Task<int> BackfillMissingSlugsAsync(CancellationToken cancellationToken = default)
    {
        var updatedCount = 0;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updatedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var collections = await db.ProductCollections
                    .OrderBy(c => c.Name)
                    .ThenBy(c => c.Id)
                    .ToListAsync(cancellationToken);

                var usedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in collections)
                {
                    if (!string.IsNullOrWhiteSpace(c.Slug))
                    {
                        usedSlugs.Add(c.Slug.Trim());
                    }
                }

                var nowUtc = DateTime.UtcNow;
                var count = 0;
                foreach (var c in collections)
                {
                    if (!string.IsNullOrWhiteSpace(c.Slug))
                    {
                        continue;
                    }

                    var baseSlug = GenerateSafeBaseSlug(c.Name, c.Id);
                    var candidate = baseSlug;
                    var suffix = 2;
                    while (!usedSlugs.Add(candidate))
                    {
                        var suffixStr = $"-{suffix++}";
                        var prefixLen = Math.Min(baseSlug.Length, MaxSlugLength - suffixStr.Length);
                        candidate = $"{baseSlug[..prefixLen]}{suffixStr}";
                    }

                    c.Slug = candidate;
                    c.DateCreatedUtc ??= nowUtc;
                    c.DateUpdatedUtc ??= nowUtc;
                    count++;
                }

                if (count > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return count;
            }, cancellationToken);
            scope.Complete();
        }

        if (updatedCount > 0)
        {
            await InvalidateCatalogCacheAsync(cancellationToken);
        }

        return updatedCount;
    }

    private async Task<(string? Slug, string? Error)> ResolveUniqueSlugAsync(
        MerchelloDbContext db,
        string? explicitSlug,
        string fallbackName,
        Guid? excludeCollectionId,
        CancellationToken cancellationToken)
    {
        var existingSlugs = await db.ProductCollections
            .AsNoTracking()
            .Where(c => c.Slug != null && (!excludeCollectionId.HasValue || c.Id != excludeCollectionId.Value))
            .Select(c => c.Slug!)
            .ToListAsync(cancellationToken);
        var usedSet = new HashSet<string>(existingSlugs, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(explicitSlug))
        {
            var normalized = NormalizeCollectionSlug(explicitSlug, _slugHelper);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return (null, "Collection slug must contain at least one letter or number.");
            }

            if (normalized.Length > MaxSlugLength)
            {
                return (null, $"Collection slug cannot exceed {MaxSlugLength} characters.");
            }

            if (usedSet.Contains(normalized))
            {
                return (null, $"A collection with slug '{normalized}' already exists.");
            }

            return (normalized, null);
        }

        var baseSlug = GenerateSafeBaseSlug(fallbackName, excludeCollectionId ?? Guid.NewGuid());
        var candidate = baseSlug;
        var suffix = 2;
        while (usedSet.Contains(candidate))
        {
            var suffixStr = $"-{suffix++}";
            var prefixLen = Math.Min(baseSlug.Length, MaxSlugLength - suffixStr.Length);
            candidate = $"{baseSlug[..prefixLen]}{suffixStr}";
        }

        return (candidate, null);
    }

    private string GenerateSafeBaseSlug(string? name, Guid fallbackId)
    {
        var generated = NormalizeCollectionSlug(name, _slugHelper);
        if (string.IsNullOrWhiteSpace(generated))
        {
            generated = $"collection-{fallbackId:N}"[..20];
        }

        return generated.Length > MaxSlugLength ? generated[..MaxSlugLength] : generated;
    }

    internal static string? NormalizeCollectionSlug(string? raw, SlugHelper? slugHelper = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var helper = slugHelper ?? new SlugHelper();
        var prelim = helper.GenerateSlug(raw.Trim()).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(prelim))
        {
            return null;
        }

        var sb = new StringBuilder(prelim.Length);
        var lastWasHyphen = false;
        var hasAlnum = false;

        foreach (var ch in prelim)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasHyphen = false;
                hasAlnum = true;
            }
            else if (sb.Length > 0 && !lastWasHyphen)
            {
                sb.Append('-');
                lastWasHyphen = true;
            }
        }

        if (!hasAlnum)
        {
            return null;
        }

        var trimmed = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool IsSlugUniqueConstraintViolation(DbUpdateException ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        return msg.Contains("IX_merchelloProductCollections_Slug", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("UNIQUE constraint failed: merchelloProductCollections.Slug", StringComparison.OrdinalIgnoreCase);
    }

    private ProductCollectionDetailDto MapToDetailDto(ProductCollection entity, int productCount) =>
        new()
        {
            Id = entity.Id,
            Name = entity.Name ?? string.Empty,
            Slug = !string.IsNullOrWhiteSpace(entity.Slug)
                ? entity.Slug
                : GenerateSafeBaseSlug(entity.Name, entity.Id),
            Description = entity.Description,
            ImageMediaKey = entity.ImageMediaKey,
            PageTitle = entity.PageTitle,
            MetaDescription = entity.MetaDescription,
            NoIndex = entity.NoIndex,
            DefaultSortOrder = entity.DefaultSortOrder,
            CollectionType = entity.CollectionType,
            RuleMatchMode = entity.RuleMatchMode,
            Rules = (entity.Rules ?? []).Select(r => new CollectionRuleDto
            {
                Field = r.Field,
                Operator = r.Operator,
                Value = r.Value
            }).ToList(),
            ProductCount = productCount,
            LastEvaluatedAtUtc = entity.LastEvaluatedAtUtc,
            DateCreatedUtc = entity.DateCreatedUtc,
            DateUpdatedUtc = entity.DateUpdatedUtc
        };

    private async Task<(string Symbol, int DecimalPlaces)> ResolveCurrencyFormattingAsync(CancellationToken ct)
    {
        var currencyCode = "USD";
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                currencyCode = runtime.Merchello.StoreCurrencyCode;
            }
        }

        if (currencyService != null)
        {
            var info = currencyService.GetCurrency(currencyCode);
            return (info.Symbol, info.DecimalPlaces);
        }

        return ("$", 2);
    }

    private async Task SyncSearchIndexAsync(
        IReadOnlyCollection<Guid> productRootIds,
        CancellationToken cancellationToken)
    {
        if (productSearchService == null || productRootIds.Count == 0)
        {
            return;
        }

        try
        {
            var distinctIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
            if (distinctIds.Count == 0)
            {
                return;
            }

            if (distinctIds.Count > MaxSearchIndividualReindexCount)
            {
                await productSearchService.RebuildIndexAsync(cancellationToken);
                return;
            }

            foreach (var rootId in distinctIds)
            {
                await productSearchService.IndexProductAsync(rootId, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to synchronize search index after collection mutation.");
        }
    }

    private async Task InvalidateCatalogCacheAsync(
        CancellationToken cancellationToken,
        bool includeSearchTag = false)
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, cancellationToken);
            if (includeSearchTag)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to invalidate catalog cache after collection change.");
        }
    }

    private static string? NormalizeOptionalString(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static async Task<List<TResult>> QueryInChunksAsync<TResult>(
        List<Guid> ids,
        Func<List<Guid>, Task<List<TResult>>> queryChunk)
    {
        if (ids.Count <= 500)
        {
            return await queryChunk(ids);
        }

        var results = new List<TResult>();
        foreach (var chunk in ids.Chunk(500))
        {
            results.AddRange(await queryChunk([.. chunk]));
        }

        return results;
    }

    private sealed class CollectionProductSortCandidate
    {
        public Guid ProductRootId { get; init; }
        public string RootName { get; init; } = string.Empty;
        public string? RootUrl { get; init; }
        public string? Sku { get; init; }
        public string? ImageUrl { get; init; }
        public decimal MinPrice { get; init; }
        public decimal MaxPrice { get; init; }
        public ProductStatus Status { get; init; }
        public string? Vendor { get; init; }
        public string? ProductTypeName { get; init; }
        public int VariantCount { get; init; }
        public bool InStock { get; init; }
        public bool OnSale { get; init; }
        public int SortOrder { get; init; }
        public bool IsAutomatic { get; init; }
        public DateTime DateCreated { get; init; }
    }
}
