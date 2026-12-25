using System.Globalization;
using System.Text;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Factories;
using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Seo.Services;

public class UrlRedirectService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    UrlRedirectFactory redirectFactory,
    ProductUrlHistoryFactory historyFactory,
    ICacheService cacheService,
    ILogger<UrlRedirectService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICatalogLocalizationService? localizationService = null) : IUrlRedirectService
{
    private const int MaxChainHops = 20;
    private const int MaxCsvImportRows = 5_000;
    private const int MaxCsvUploadBytes = 2 * 1024 * 1024;
    private const int MaxCsvErrorsReturned = 50;
    private const int CsvImportBatchSize = 500;
    // SQLite tries a busy database again every 150 ms, so another writer gets its turn within this time
    private static readonly TimeSpan CsvImportBatchPause = TimeSpan.FromMilliseconds(200);
    private const int SqlInChunkSize = 500;
    // Must be non-zero because UrlRedirectDbMapping configures .HasDefaultValue(301):
    // EF Core treats CLR default 0 as "unset" and omits it from INSERT, causing the DB default (301) to apply.
    private const int DismissedHistorySentinelStatusCode = -1;
    private const string DismissedHistorySentinelTarget = "__history-dismissed__";
    private static readonly TimeSpan RedirectCacheTtl = TimeSpan.FromMinutes(30);

    private static bool IsDismissedHistorySentinel(int statusCode) =>
        statusCode == DismissedHistorySentinelStatusCode;

    internal sealed record CachedRedirectEntry(ResolvedUrlRedirect Redirect, bool AllowVariantSuffixFallback);

    internal sealed class StoreRedirectLookupTable(
        Dictionary<(string CultureKey, string SourcePath), CachedRedirectEntry> exactMap)
    {
        public Dictionary<(string CultureKey, string SourcePath), CachedRedirectEntry> ExactMap { get; } = exactMap;
    }

    private sealed record ActiveRedirectSnapshot(
        Guid Id,
        Guid? StoreId,
        string CultureKey,
        string SourcePath,
        string TargetPath,
        int StatusCode);

    public async Task<ResolvedUrlRedirect?> ResolveRedirectAsync(
        ResolveUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var normalizedPath = UrlRedirectPathHelper.NormalizeLookupPath(parameters.Path);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return null;
        }

        var effectiveStoreId = parameters.StoreId ?? storeContext?.CurrentStoreId ?? Guid.Empty;
        var isDefaultStore = parameters.StoreId.HasValue
            ? parameters.IsDefaultStore
            : (storeContext?.IsDefaultStore ?? true);

        var lookup = await GetCachedLookupTableAsync(effectiveStoreId, isDefaultStore, cancellationToken);
        if (lookup.ExactMap.Count == 0)
        {
            return null;
        }

        var (_, requestedCultureKey) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);

        // 1. Direct exact path match (requested culture -> neutral culture -> culture-agnostic)
        if (TryMatchExact(lookup.ExactMap, requestedCultureKey, normalizedPath, out var directMatch))
        {
            return GuardAgainstSelfRedirect(normalizedPath, directMatch.Redirect);
        }

        // 2. Leading language segment (e.g. "/da/old-slug" or "/da-dk/old-slug")
        string? leadingLangPrefix = null;
        string? strippedLangCultureKey = null;
        string? strippedLangPath = null;

        var firstSlash = normalizedPath.IndexOf('/', 1);
        if (firstSlash > 1 && firstSlash < normalizedPath.Length - 1)
        {
            var firstSegment = normalizedPath[1..firstSlash];
            string? matchedCultureKey = null;

            if (localizationService != null)
            {
                var languagesOverview = await localizationService.GetConfiguredLanguagesAsync(cancellationToken);
                var matchedLang = languagesOverview.Languages.FirstOrDefault(l =>
                    string.Equals(l.IsoCode, firstSegment, StringComparison.OrdinalIgnoreCase));
                if (matchedLang == null)
                {
                    var neutralMatches = languagesOverview.Languages
                        .Where(l => string.Equals(l.IsoCode.Split('-')[0], firstSegment, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (neutralMatches.Count == 1)
                    {
                        matchedLang = neutralMatches[0];
                    }
                    else if (neutralMatches.Count > 1 && !string.IsNullOrEmpty(requestedCultureKey))
                    {
                        matchedLang = neutralMatches.FirstOrDefault(l =>
                            string.Equals(l.IsoCode, requestedCultureKey, StringComparison.OrdinalIgnoreCase));
                    }
                }

                if (matchedLang != null)
                {
                    matchedCultureKey = matchedLang.IsoCode.ToLowerInvariant();
                }
            }

            if (matchedCultureKey == null)
            {
                // Fallback to culture keys actually present in this store's redirect table
                matchedCultureKey = lookup.ExactMap.Keys
                    .Select(k => k.CultureKey)
                    .Where(ck => !string.IsNullOrEmpty(ck) &&
                                 (string.Equals(ck, firstSegment, StringComparison.Ordinal) ||
                                  ck.StartsWith(firstSegment + "-", StringComparison.Ordinal)))
                    .OrderBy(ck => string.Equals(ck, firstSegment, StringComparison.Ordinal) ? 0 : 1)
                    .ThenBy(ck => ck, StringComparer.Ordinal)
                    .FirstOrDefault();
            }

            if (!string.IsNullOrEmpty(matchedCultureKey))
            {
                leadingLangPrefix = "/" + firstSegment;
                strippedLangCultureKey = matchedCultureKey;
                strippedLangPath = normalizedPath[firstSlash..];

                // 2a. Check language-prefixed culture-scoped redirect first (e.g. SourcePath="/da/old-slug", Culture="da-DK")
                if (TryMatchExact(lookup.ExactMap, strippedLangCultureKey, normalizedPath, out var prefixedLocalizedMatch))
                {
                    return GuardAgainstSelfRedirect(normalizedPath, prefixedLocalizedMatch.Redirect);
                }

                // 2b. Check stripped path with inferred culture and re-apply language prefix if needed
                if (TryMatchExact(lookup.ExactMap, strippedLangCultureKey, strippedLangPath, out var localizedMatch))
                {
                    var target = ApplyLanguagePrefixIfMissing(localizedMatch.Redirect.TargetPath, leadingLangPrefix);
                    return GuardAgainstSelfRedirect(normalizedPath, new ResolvedUrlRedirect
                    {
                        TargetPath = target,
                        StatusCode = localizedMatch.Redirect.StatusCode,
                        ProductRootId = localizedMatch.Redirect.ProductRootId
                    });
                }
            }
        }

        // 3. Variant suffix fallback: "/old-product/red" -> "/new-product/red" when "/old-product" is a product-root redirect
        if (TryMatchProductParentWithVariantSuffix(lookup.ExactMap, requestedCultureKey, normalizedPath, out var variantMatch))
        {
            return GuardAgainstSelfRedirect(normalizedPath, variantMatch);
        }

        if (!string.IsNullOrEmpty(strippedLangCultureKey) &&
            TryMatchProductParentWithVariantSuffix(lookup.ExactMap, strippedLangCultureKey, normalizedPath, out var prefixedVariantMatch))
        {
            return GuardAgainstSelfRedirect(normalizedPath, prefixedVariantMatch);
        }

        if (!string.IsNullOrEmpty(leadingLangPrefix) &&
            !string.IsNullOrEmpty(strippedLangCultureKey) &&
            !string.IsNullOrEmpty(strippedLangPath) &&
            TryMatchProductParentWithVariantSuffix(lookup.ExactMap, strippedLangCultureKey, strippedLangPath, out var locVariantMatch))
        {
            var target = ApplyLanguagePrefixIfMissing(locVariantMatch.TargetPath, leadingLangPrefix);
            return GuardAgainstSelfRedirect(normalizedPath, new ResolvedUrlRedirect
            {
                TargetPath = target,
                StatusCode = locVariantMatch.StatusCode,
                ProductRootId = locVariantMatch.ProductRootId
            });
        }

        return null;
    }

    public async Task<UrlRedirectPageDto> QueryRedirectsAsync(
        UrlRedirectQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.UrlRedirects
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode);

            if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
            {
                query = query.Where(r => r.ProductRootId == parameters.ProductRootId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Culture))
            {
                var (_, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);
                query = query.Where(r => r.CultureKey == cultureKey);
            }

            if (parameters.StatusCode.HasValue)
            {
                query = query.Where(r => r.StatusCode == parameters.StatusCode.Value);
            }

            if (parameters.IsFromHistory.HasValue)
            {
                query = query.Where(r => r.IsFromHistory == parameters.IsFromHistory.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(r =>
                    r.SourcePath.Contains(term) ||
                    r.TargetPath.Contains(term) ||
                    (r.ProductRoot != null && r.ProductRoot.RootName != null && r.ProductRoot.RootName.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync(cancellationToken);
            var rows = await query
                .OrderByDescending(r => r.DateUpdatedUtc)
                .ThenBy(r => r.SourcePath)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(r => new UrlRedirectListItemDto
                {
                    Id = r.Id,
                    StoreId = r.StoreId,
                    Culture = r.Culture,
                    SourcePath = r.SourcePath,
                    TargetPath = r.TargetPath,
                    StatusCode = r.StatusCode,
                    ProductRootId = r.ProductRootId,
                    ProductName = r.ProductRoot != null ? r.ProductRoot.RootName : null,
                    IsFromHistory = r.IsFromHistory,
                    CreatedBy = r.CreatedBy,
                    DateCreatedUtc = r.DateCreatedUtc,
                    DateUpdatedUtc = r.DateUpdatedUtc
                })
                .ToListAsync(cancellationToken);

            return new UrlRedirectPageDto(rows, totalCount, page, pageSize);
        });
        scope.Complete();

        return result ?? new UrlRedirectPageDto([], 0, page, pageSize);
    }

    public async Task<UrlRedirectDto?> GetRedirectByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var dto = await scope.ExecuteWithContextAsync(async db =>
            await db.UrlRedirects
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.Id == id && r.StatusCode != DismissedHistorySentinelStatusCode)
                .Select(r => new UrlRedirectDto
                {
                    Id = r.Id,
                    StoreId = r.StoreId,
                    Culture = r.Culture,
                    SourcePath = r.SourcePath,
                    TargetPath = r.TargetPath,
                    StatusCode = r.StatusCode,
                    ProductRootId = r.ProductRootId,
                    ProductName = r.ProductRoot != null ? r.ProductRoot.RootName : null,
                    IsFromHistory = r.IsFromHistory,
                    CreatedBy = r.CreatedBy,
                    DateCreatedUtc = r.DateCreatedUtc,
                    DateUpdatedUtc = r.DateUpdatedUtc
                })
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();

        return dto;
    }

    public async Task<CrudResult<UrlRedirectDto>> CreateRedirectAsync(
        CreateUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<UrlRedirectDto>();

        if (!TryValidateWritableStoreScope(out var stampStoreId, out var isDefaultStore, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        if (!UrlRedirectPathHelper.TryNormalizeSourcePath(parameters.SourcePath, out var sourcePath, out var sourceError))
        {
            result.AddErrorMessage(sourceError!);
            return result;
        }

        if (!UrlRedirectPathHelper.TryNormalizeTargetPath(parameters.TargetPath, out var targetPath, out var targetError))
        {
            result.AddErrorMessage(targetError!);
            return result;
        }

        if (!UrlRedirectPathHelper.IsValidStatusCode(parameters.StatusCode))
        {
            result.AddErrorMessage("Status code must be 301 (Permanent) or 302 (Temporary).");
            return result;
        }

        if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
        {
            result.AddErrorMessage("Source path and target path cannot be the same.");
            return result;
        }

        var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);

        if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
        {
            var allowedProducts = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
            if (allowedProducts != null && !allowedProducts.Contains(parameters.ProductRootId.Value))
            {
                result.AddErrorMessage("Linked product is not accessible in the active store.");
                return result;
            }
        }

        UrlRedirectDto? createdDto = null;
        string? chainFlattenedNote = null;

        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    Guid? validatedProductRootId = null;
                    string? productName = null;
                    if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
                    {
                        var prod = await db.RootProducts
                            .AsNoTracking()
                            .Where(p => p.Id == parameters.ProductRootId.Value)
                            .Select(p => new { p.Id, p.RootName })
                            .FirstOrDefaultAsync(cancellationToken);
                        if (prod == null)
                        {
                            result.AddErrorMessage("Linked product was not found.");
                            return false;
                        }

                        validatedProductRootId = prod.Id;
                        productName = prod.RootName;
                    }

                    // Check duplicate source path in same store slot & culture (ignoring/upgrading dismissed-history sentinels)
                    var existingSlot = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                        .FirstOrDefaultAsync(r => r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);
                    if (existingSlot != null && !IsDismissedHistorySentinel(existingSlot.StatusCode))
                    {
                        result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
                        return false;
                    }

                    // Resolve downstream chain & reject loops
                    var (finalTarget, loopError) = await ResolveTerminalTargetAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, targetPath, excludeId: existingSlot?.Id, cancellationToken);
                    if (loopError != null)
                    {
                        result.AddErrorMessage(loopError);
                        return false;
                    }

                    if (!string.Equals(finalTarget, targetPath, StringComparison.Ordinal))
                    {
                        chainFlattenedNote = $"Redirect target was automatically flattened to '{finalTarget}' to avoid a multi-hop chain.";
                    }

                    UrlRedirect entity;
                    if (existingSlot != null)
                    {
                        // Upgrade store-scoped dismissed-history sentinel in place into an active redirect
                        existingSlot.Culture = culture;
                        existingSlot.CultureKey = cultureKey;
                        existingSlot.TargetPath = finalTarget;
                        existingSlot.StatusCode = parameters.StatusCode;
                        existingSlot.ProductRootId = validatedProductRootId;
                        existingSlot.IsFromHistory = parameters.IsFromHistory;
                        existingSlot.CreatedBy = string.IsNullOrWhiteSpace(parameters.CreatedBy)
                            ? null
                            : (parameters.CreatedBy.Trim().Length > 255 ? parameters.CreatedBy.Trim()[..255] : parameters.CreatedBy.Trim());
                        existingSlot.DateUpdatedUtc = DateTime.UtcNow;
                        entity = existingSlot;
                    }
                    else
                    {
                        entity = redirectFactory.Create(
                            storeId: stampStoreId,
                            sourcePath: sourcePath,
                            targetPath: finalTarget,
                            statusCode: parameters.StatusCode,
                            culture: culture,
                            productRootId: validatedProductRootId,
                            isFromHistory: parameters.IsFromHistory,
                            createdBy: parameters.CreatedBy);

                        db.UrlRedirects.Add(entity);
                    }

                    // Flatten upstream redirects currently targeting sourcePath -> finalTarget
                    await FlattenUpstreamRedirectsAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, finalTarget, excludeId: entity.Id, cancellationToken);

                    await db.SaveChangesAsync(cancellationToken);

                    createdDto = MapToDto(entity, productName);
                    return true;
                });

                if (ok)
                {
                    scope.Complete();
                }
            }
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Unique constraint conflict creating redirect from {SourcePath}.", sourcePath);
            result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
            return result;
        }

        if (createdDto == null)
        {
            return result;
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);

        if (!string.IsNullOrEmpty(chainFlattenedNote))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Success,
                Message = chainFlattenedNote
            });
        }

        result.ResultObject = createdDto;
        return result;
    }

    public async Task<CrudResult<UrlRedirectDto>> UpdateRedirectAsync(
        UpdateUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<UrlRedirectDto>();

        if (!TryValidateWritableStoreScope(out _, out _, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        if (parameters.Id == Guid.Empty)
        {
            result.AddErrorMessage("Redirect ID is required.");
            return result;
        }

        if (!UrlRedirectPathHelper.TryNormalizeSourcePath(parameters.SourcePath, out var sourcePath, out var sourceError))
        {
            result.AddErrorMessage(sourceError!);
            return result;
        }

        if (!UrlRedirectPathHelper.TryNormalizeTargetPath(parameters.TargetPath, out var targetPath, out var targetError))
        {
            result.AddErrorMessage(targetError!);
            return result;
        }

        if (!UrlRedirectPathHelper.IsValidStatusCode(parameters.StatusCode))
        {
            result.AddErrorMessage("Status code must be 301 (Permanent) or 302 (Temporary).");
            return result;
        }

        if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
        {
            result.AddErrorMessage("Source path and target path cannot be the same.");
            return result;
        }

        var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);

        if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
        {
            var allowedProducts = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
            if (allowedProducts != null && !allowedProducts.Contains(parameters.ProductRootId.Value))
            {
                result.AddErrorMessage("Linked product is not accessible in the active store.");
                return result;
            }
        }

        UrlRedirectDto? updatedDto = null;
        string? chainFlattenedNote = null;

        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var existing = await db.UrlRedirects
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .FirstOrDefaultAsync(r => r.Id == parameters.Id && r.StatusCode != DismissedHistorySentinelStatusCode, cancellationToken);
                    if (existing == null)
                    {
                        result.AddErrorMessage("Redirect not found.");
                        return false;
                    }

                    Guid? validatedProductRootId = null;
                    string? productName = null;
                    if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
                    {
                        var prod = await db.RootProducts
                            .AsNoTracking()
                            .Where(p => p.Id == parameters.ProductRootId.Value)
                            .Select(p => new { p.Id, p.RootName })
                            .FirstOrDefaultAsync(cancellationToken);
                        if (prod == null)
                        {
                            result.AddErrorMessage("Linked product was not found.");
                            return false;
                        }

                        validatedProductRootId = prod.Id;
                        productName = prod.RootName;
                    }

                    var effectiveStoreId = existing.StoreId;
                    var isDefaultSlot = !effectiveStoreId.HasValue || (storeContext?.IsDefaultStore == true && effectiveStoreId == storeContext.CurrentStoreId);

                    var conflictingSlot = await BuildStoreSlotQuery(db, effectiveStoreId, isDefaultSlot)
                        .FirstOrDefaultAsync(r => r.Id != existing.Id && r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);
                    if (conflictingSlot != null && !IsDismissedHistorySentinel(conflictingSlot.StatusCode))
                    {
                        result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
                        return false;
                    }

                    if (conflictingSlot != null)
                    {
                        // Remove dismissed-history sentinel occupying the target (store, culture, sourcePath) slot before updating
                        db.UrlRedirects.Remove(conflictingSlot);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    var (finalTarget, loopError) = await ResolveTerminalTargetAsync(
                        db, effectiveStoreId, isDefaultSlot, cultureKey, sourcePath, targetPath, excludeId: existing.Id, cancellationToken);
                    if (loopError != null)
                    {
                        result.AddErrorMessage(loopError);
                        return false;
                    }

                    if (!string.Equals(finalTarget, targetPath, StringComparison.Ordinal))
                    {
                        chainFlattenedNote = $"Redirect target was automatically flattened to '{finalTarget}' to avoid a multi-hop chain.";
                    }

                    existing.Culture = culture;
                    existing.CultureKey = cultureKey;
                    existing.SourcePath = sourcePath;
                    existing.TargetPath = finalTarget;
                    existing.StatusCode = parameters.StatusCode;
                    existing.ProductRootId = validatedProductRootId;
                    existing.DateUpdatedUtc = DateTime.UtcNow;

                    await FlattenUpstreamRedirectsAsync(
                        db, effectiveStoreId, isDefaultSlot, cultureKey, sourcePath, finalTarget, excludeId: existing.Id, cancellationToken);

                    await db.SaveChangesAsync(cancellationToken);

                    updatedDto = MapToDto(existing, productName);
                    return true;
                });

                if (ok)
                {
                    scope.Complete();
                }
            }
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Unique constraint conflict updating redirect {RedirectId}.", parameters.Id);
            result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
            return result;
        }

        if (updatedDto == null)
        {
            return result;
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);

        if (!string.IsNullOrEmpty(chainFlattenedNote))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Success,
                Message = chainFlattenedNote
            });
        }

        result.ResultObject = updatedDto;
        return result;
    }

    public async Task<CrudResult<bool>> DeleteRedirectAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (!TryValidateWritableStoreScope(out _, out _, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        if (id == Guid.Empty)
        {
            result.AddErrorMessage("Redirect ID is required.");
            return result;
        }

        var deleted = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var existing = await db.UrlRedirects
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == id && r.StatusCode != DismissedHistorySentinelStatusCode, cancellationToken);
                if (existing == null)
                {
                    result.AddErrorMessage("Redirect not found.");
                    return false;
                }

                // Clear or repoint any ProductUrlHistory FK references explicitly (NoAction FK on SQL Server)
                var linkedHistory = await db.ProductUrlHistories
                    .Where(h => h.UrlRedirectId == id)
                    .ToListAsync(cancellationToken);
                if (linkedHistory.Count > 0)
                {
                    await UnlinkHistoryFromDeletedRedirectAsync(db, id, linkedHistory, DateTime.UtcNow, cancellationToken);
                }

                db.UrlRedirects.Remove(existing);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (!deleted)
        {
            return result;
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);
        result.ResultObject = true;
        return result;
    }

    public async Task<CrudResult<UrlRedirectCsvImportResultDto>> ImportRedirectsCsvAsync(
        ImportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<UrlRedirectCsvImportResultDto>();

        if (!TryValidateWritableStoreScope(out var stampStoreId, out var isDefaultStore, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        var (parsedRows, parseError) = await ParseCsvRowsAsync(parameters.CsvStream, cancellationToken);
        if (parseError != null)
        {
            result.AddErrorMessage(parseError);
            return result;
        }

        if (parsedRows.Count == 0)
        {
            result.AddErrorMessage("The CSV file contains no redirect rows.");
            return result;
        }

        if (parsedRows.Count > MaxCsvImportRows)
        {
            result.AddErrorMessage($"CSV import supports at most {MaxCsvImportRows} rows per upload.");
            return result;
        }

        var rows = parsedRows.Select(ValidateCsvRow).ToList();
        var summary = new UrlRedirectCsvImportResultDto();
        var isAnythingSaved = false;
        try
        {
            // Short transactions, so that a big file does not keep other writers waiting
            for (var start = 0; start < rows.Count; start += CsvImportBatchSize)
            {
                if (start > 0)
                {
                    await Task.Delay(CsvImportBatchPause, cancellationToken);
                }

                var batch = rows.GetRange(start, Math.Min(CsvImportBatchSize, rows.Count - start));
                UrlRedirectCsvImportResultDto batchSummary;
                try
                {
                    batchSummary = await ImportCsvBatchAsync(batch, parameters, stampStoreId, isDefaultStore, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && isAnythingSaved)
                {
                    logger.LogError(
                        ex,
                        "The URL redirect CSV import stopped at row {LineNumber}. {RowCount} rows were not imported.",
                        batch[0].LineNumber,
                        rows.Count - start);
                    summary.NotProcessedCount = rows.Count - start;
                    break;
                }

                isAnythingSaved |= batchSummary.CreatedCount + batchSummary.UpdatedCount > 0;
                AddBatchToSummary(summary, batchSummary);
            }
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Unique constraint conflict importing URL redirects CSV.");
            result.AddErrorMessage("Could not import CSV due to a concurrent duplicate redirect conflict. Please retry.");
            return result;
        }
        finally
        {
            // Also when the request was cancelled: the batches before it are saved
            if (isAnythingSaved)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, CancellationToken.None);
            }
        }

        result.ResultObject = summary;
        return result;
    }

    private static UrlRedirectCsvRow ValidateCsvRow(CsvRedirectRow row)
    {
        var validated = new UrlRedirectCsvRow(row.LineNumber);
        if (!UrlRedirectPathHelper.TryNormalizeSourcePath(row.SourcePath, out var sourcePath, out var sourceError))
        {
            return validated with { Error = sourceError };
        }

        if (!UrlRedirectPathHelper.TryNormalizeTargetPath(row.TargetPath, out var targetPath, out var targetError))
        {
            return validated with { Error = targetError };
        }

        if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
        {
            return validated with { Error = $"Source and target cannot be identical ('{sourcePath}')." };
        }

        var statusCode = row.StatusCode ?? 301;
        if (!UrlRedirectPathHelper.IsValidStatusCode(statusCode))
        {
            return validated with { Error = $"Unsupported status code '{statusCode}'. Use 301 or 302." };
        }

        var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(row.Culture);
        return validated with
        {
            SourcePath = sourcePath,
            TargetPath = targetPath,
            StatusCode = statusCode,
            Culture = culture,
            CultureKey = cultureKey
        };
    }

    private async Task<UrlRedirectCsvImportResultDto> ImportCsvBatchAsync(
        List<UrlRedirectCsvRow> rows,
        ImportUrlRedirectsCsvParameters parameters,
        Guid? stampStoreId,
        bool isDefaultStore,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var summary = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var batchSummary = new UrlRedirectCsvImportResultDto();

            // Read again for each batch, because redirects can change between two batches.
            // Untracked: only the few that this batch changes are attached.
            var existingRows = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            var rules = new UrlRedirectRuleSet(existingRows, r => !IsDismissedHistorySentinel(r.StatusCode));
            var removedRedirectIds = new HashSet<Guid>();
            var nowUtc = DateTime.UtcNow;

            foreach (var row in rows)
            {
                if (row.Error != null)
                {
                    RecordImportError(batchSummary, row.LineNumber, row.Error);
                    continue;
                }

                var existing = rules.Find(row.CultureKey, row.SourcePath);
                var isExistingSentinel = existing != null && IsDismissedHistorySentinel(existing.StatusCode);
                if (existing != null && !isExistingSentinel && !parameters.OverwriteExisting)
                {
                    batchSummary.SkippedCount++;
                    continue;
                }

                var (finalTarget, loopError) = ResolveTerminalTargetFromMap(
                    rules.Targets,
                    row.CultureKey,
                    row.SourcePath,
                    row.TargetPath,
                    rules.CultureKeys);
                if (loopError != null)
                {
                    RecordImportError(batchSummary, row.LineNumber, loopError);
                    continue;
                }

                UrlRedirect activeEntity;
                if (existing != null)
                {
                    AttachIfUntracked(db, existing);
                    existing.TargetPath = finalTarget;
                    existing.StatusCode = row.StatusCode;
                    existing.Culture = row.Culture;
                    existing.DateUpdatedUtc = nowUtc;
                    if (isExistingSentinel)
                    {
                        existing.IsFromHistory = false;
                        existing.ProductRootId = null;
                        existing.CreatedBy = string.IsNullOrWhiteSpace(parameters.ActorName)
                            ? null
                            : (parameters.ActorName.Trim().Length > 255 ? parameters.ActorName.Trim()[..255] : parameters.ActorName.Trim());
                        batchSummary.CreatedCount++;
                    }
                    else
                    {
                        batchSummary.UpdatedCount++;
                    }

                    activeEntity = existing;
                }
                else
                {
                    activeEntity = redirectFactory.Create(
                        storeId: stampStoreId,
                        sourcePath: row.SourcePath,
                        targetPath: finalTarget,
                        statusCode: row.StatusCode,
                        culture: row.Culture,
                        productRootId: null,
                        isFromHistory: false,
                        createdBy: parameters.ActorName);
                    db.UrlRedirects.Add(activeEntity);
                    batchSummary.CreatedCount++;
                }

                rules.Set(activeEntity);

                // Flatten upstream redirects in memory across same & non-shadowed descendant cultures
                var upstreamRedirects = rules.FindByTarget(row.SourcePath)
                    .Where(r => r.Id != activeEntity.Id &&
                                CultureFallsBackTo(r.CultureKey, row.CultureKey) &&
                                !HasMoreSpecificOverrideForPath(rules.Targets, r.CultureKey, row.CultureKey, row.SourcePath))
                    .ToList();

                foreach (var upstream in upstreamRedirects)
                {
                    AttachIfUntracked(db, upstream);
                    if (string.Equals(upstream.SourcePath, finalTarget, StringComparison.Ordinal))
                    {
                        rules.Remove(upstream);
                        db.UrlRedirects.Remove(upstream);
                        removedRedirectIds.Add(upstream.Id);
                    }
                    else
                    {
                        upstream.TargetPath = finalTarget;
                        upstream.DateUpdatedUtc = nowUtc;
                        rules.Set(upstream);
                    }
                }
            }

            if (removedRedirectIds.Count > 0)
            {
                var removedList = removedRedirectIds.ToList();
                var linkedHistories = await db.ProductUrlHistories
                    .Where(h => h.UrlRedirectId.HasValue && removedList.Contains(h.UrlRedirectId.Value))
                    .ToListAsync(cancellationToken);

                foreach (var linked in linkedHistories.GroupBy(h => h.UrlRedirectId!.Value).ToList())
                {
                    await UnlinkHistoryFromDeletedRedirectAsync(db, linked.Key, linked.ToList(), nowUtc, cancellationToken);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return batchSummary;
        });
        scope.Complete();
        return summary;
    }

    private static void AttachIfUntracked(MerchelloDbContext db, UrlRedirect redirect)
    {
        if (db.Entry(redirect).State == EntityState.Detached)
        {
            db.UrlRedirects.Attach(redirect);
        }
    }

    private static void AddBatchToSummary(UrlRedirectCsvImportResultDto summary, UrlRedirectCsvImportResultDto batch)
    {
        summary.CreatedCount += batch.CreatedCount;
        summary.UpdatedCount += batch.UpdatedCount;
        summary.SkippedCount += batch.SkippedCount;
        summary.ErrorCount += batch.ErrorCount;
        summary.Errors.AddRange(batch.Errors.Take(MaxCsvErrorsReturned - summary.Errors.Count));
    }

    public async Task<byte[]> ExportRedirectsCsvAsync(
        ExportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default)
    {
        List<UrlRedirectListItemDto> rows;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rows = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.UrlRedirects
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode);

                if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
                {
                    query = query.Where(r => r.ProductRootId == parameters.ProductRootId.Value);
                }

                if (!string.IsNullOrWhiteSpace(parameters.Culture))
                {
                    var (_, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);
                    query = query.Where(r => r.CultureKey == cultureKey);
                }

                if (parameters.StatusCode.HasValue)
                {
                    query = query.Where(r => r.StatusCode == parameters.StatusCode.Value);
                }

                if (parameters.IsFromHistory.HasValue)
                {
                    query = query.Where(r => r.IsFromHistory == parameters.IsFromHistory.Value);
                }

                if (!string.IsNullOrWhiteSpace(parameters.Search))
                {
                    var term = parameters.Search.Trim().ToLowerInvariant();
                    query = query.Where(r =>
                        r.SourcePath.Contains(term) ||
                        r.TargetPath.Contains(term) ||
                        (r.ProductRoot != null && r.ProductRoot.RootName != null && r.ProductRoot.RootName.ToLower().Contains(term)));
                }

                return await query
                    .OrderBy(r => r.SourcePath)
                    .Select(r => new UrlRedirectListItemDto
                    {
                        Id = r.Id,
                        Culture = r.Culture,
                        SourcePath = r.SourcePath,
                        TargetPath = r.TargetPath,
                        StatusCode = r.StatusCode,
                        ProductName = r.ProductRoot != null ? r.ProductRoot.RootName : null,
                        IsFromHistory = r.IsFromHistory,
                        CreatedBy = r.CreatedBy,
                        DateCreatedUtc = r.DateCreatedUtc
                    })
                    .ToListAsync(cancellationToken);
            }) ?? [];
            scope.Complete();
        }

        using var ms = new MemoryStream();
        await using (var writer = new StreamWriter(ms, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            await writer.WriteLineAsync("sourcePath,targetPath,statusCode,culture,productName,source,createdBy,dateCreatedUtc");
            foreach (var row in rows)
            {
                var line = string.Join(',',
                    CsvSanitizer.EscapeCsvField(row.SourcePath),
                    CsvSanitizer.EscapeCsvField(row.TargetPath),
                    row.StatusCode.ToString(CultureInfo.InvariantCulture),
                    CsvSanitizer.EscapeCsvField(row.Culture ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(row.ProductName ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(row.IsFromHistory ? "URL History" : "Manual"),
                    CsvSanitizer.EscapeCsvField(row.CreatedBy ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(row.DateCreatedUtc.ToString("O", CultureInfo.InvariantCulture)));
                await writer.WriteLineAsync(line);
            }
        }

        return ms.ToArray();
    }

    public async Task<byte[]> ExportUrlHistoryCsvAsync(
        ExportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        List<ProductUrlHistoryItemDto> rows = [];

        if (allowedProductRootIds is not { Count: 0 })
        {
            using var scope = efCoreScopeProvider.CreateScope();
            rows = await scope.ExecuteWithContextAsync(async db =>
            {
                IQueryable<ProductUrlHistory> query = db.ProductUrlHistories.AsNoTracking();

                var filterAllowedInMemory = allowedProductRootIds != null && allowedProductRootIds.Count > SqlInChunkSize;
                if (allowedProductRootIds != null && !filterAllowedInMemory)
                {
                    var allowedList = allowedProductRootIds.ToList();
                    query = query.Where(h => allowedList.Contains(h.ProductRootId));
                }

                if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
                {
                    query = query.Where(h => h.ProductRootId == parameters.ProductRootId.Value);
                }

                if (!string.IsNullOrWhiteSpace(parameters.Search))
                {
                    var term = parameters.Search.Trim().ToLowerInvariant();
                    query = query.Where(h =>
                        h.PreviousPath.Contains(term) ||
                        h.NewPath.Contains(term) ||
                        (h.ProductRoot != null && h.ProductRoot.RootName != null && h.ProductRoot.RootName.ToLower().Contains(term)));
                }

                var rawRows = await query
                    .OrderByDescending(h => h.DateChangedUtc)
                    .Select(h => new
                    {
                        Entry = h,
                        ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                        CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null
                    })
                    .ToListAsync(cancellationToken);

                if (filterAllowedInMemory)
                {
                    rawRows = rawRows.Where(r => allowedProductRootIds!.Contains(r.Entry.ProductRootId)).ToList();
                }

                var activeRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                    db,
                    rawRows.Select(r => r.Entry.PreviousPath),
                    cancellationToken);

                var resultRows = new List<ProductUrlHistoryItemDto>(rawRows.Count);
                foreach (var r in rawRows)
                {
                    var (effectiveResolution, activeRedirect) = ResolveEffectiveHistoryState(r.Entry, activeRedirects);
                    if (parameters.HistoryResolution.HasValue && effectiveResolution != parameters.HistoryResolution.Value)
                    {
                        continue;
                    }

                    resultRows.Add(MapHistoryToDto(
                        r.Entry,
                        r.ProductName,
                        r.CurrentRootUrl,
                        effectiveResolution,
                        activeRedirect?.Id,
                        activeRedirect?.StatusCode,
                        activeRedirect?.TargetPath));
                }

                return resultRows;
            }) ?? [];
            scope.Complete();
        }

        using var ms = new MemoryStream();
        await using (var writer = new StreamWriter(ms, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            await writer.WriteLineAsync("previousPath,newPath,culture,changeKind,resolution,productName,changedBy,dateChangedUtc");
            foreach (var row in rows)
            {
                var line = string.Join(',',
                    CsvSanitizer.EscapeCsvField(row.PreviousPath),
                    CsvSanitizer.EscapeCsvField(row.NewPath),
                    CsvSanitizer.EscapeCsvField(row.Culture ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(GetChangeKindLabel(row.ChangeKind)),
                    CsvSanitizer.EscapeCsvField(GetResolutionLabel(row.Resolution)),
                    CsvSanitizer.EscapeCsvField(row.ProductName ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(row.ChangedBy ?? string.Empty),
                    CsvSanitizer.EscapeCsvField(row.DateChangedUtc.ToString("O", CultureInfo.InvariantCulture)));
                await writer.WriteLineAsync(line);
            }
        }

        return ms.ToArray();
    }

    public async Task<CrudResult<ProductUrlHistoryItemDto>> RecordProductUrlChangeAsync(
        RecordProductUrlChangeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductUrlHistoryItemDto>();

        if (parameters.ProductRootId == Guid.Empty)
        {
            result.AddErrorMessage("ProductRootId is required.");
            return result;
        }

        var previousPath = UrlRedirectPathHelper.NormalizeSlugPath(parameters.PreviousPath);
        var newPath = UrlRedirectPathHelper.NormalizeSlugPath(parameters.NewPath);
        if (string.IsNullOrEmpty(previousPath) || string.IsNullOrEmpty(newPath))
        {
            result.AddErrorMessage("Valid previous and new product paths are required.");
            return result;
        }

        if (string.Equals(previousPath, newPath, StringComparison.Ordinal))
        {
            result.AddErrorMessage("Previous and new paths are identical.");
            return result;
        }

        ProductUrlHistoryItemDto? recorded = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            recorded = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var productInfo = await db.RootProducts
                    .AsNoTracking()
                    .Where(p => p.Id == parameters.ProductRootId)
                    .Select(p => new { p.Id, p.RootName, p.RootUrl })
                    .FirstOrDefaultAsync(cancellationToken);
                if (productInfo == null)
                {
                    result.AddErrorMessage("Product not found.");
                    return null;
                }

                var (normalizedCulture, _) = UrlRedirectPathHelper.NormalizeCulture(parameters.Culture);

                // Guard against duplicate back-to-back recordings of the exact same transition within 5 seconds
                var duplicateCutoff = DateTime.UtcNow.AddSeconds(-5);
                var existingRecent = await db.ProductUrlHistories
                    .AsNoTracking()
                    .Where(h =>
                        h.ProductRootId == parameters.ProductRootId &&
                        h.ChangeKind == parameters.ChangeKind &&
                        h.Culture == normalizedCulture &&
                        h.PreviousPath == previousPath &&
                        h.NewPath == newPath &&
                        h.DateChangedUtc >= duplicateCutoff)
                    .OrderByDescending(h => h.DateChangedUtc)
                    .FirstOrDefaultAsync(cancellationToken);

                if (existingRecent != null)
                {
                    return MapHistoryToDto(existingRecent, productInfo.RootName, productInfo.RootUrl, existingRecent.Resolution, null, null, null);
                }

                var entry = historyFactory.Create(
                    productRootId: parameters.ProductRootId,
                    previousPath: previousPath,
                    newPath: newPath,
                    changeKind: parameters.ChangeKind,
                    culture: normalizedCulture,
                    productId: parameters.ProductId,
                    changedBy: parameters.ChangedBy);

                db.ProductUrlHistories.Add(entry);
                await db.SaveChangesAsync(cancellationToken);

                return MapHistoryToDto(entry, productInfo.RootName, productInfo.RootUrl, entry.Resolution, null, null, null);
            });

            if (recorded != null)
            {
                scope.Complete();
            }
        }

        if (recorded != null)
        {
            result.ResultObject = recorded;
        }

        return result;
    }

    public async Task<List<ProductUrlHistoryItemDto>> GetProductUrlHistoryAsync(
        GetProductUrlHistoryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (parameters.ProductRootId == Guid.Empty)
        {
            return [];
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds != null && !allowedProductRootIds.Contains(parameters.ProductRootId))
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
        {
            var rawRows = await db.ProductUrlHistories
                .AsNoTracking()
                .Where(h => h.ProductRootId == parameters.ProductRootId)
                .OrderByDescending(h => h.DateChangedUtc)
                .Select(h => new
                {
                    Entry = h,
                    ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                    CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null
                })
                .ToListAsync(cancellationToken);

            var activeRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                db,
                rawRows.Select(r => r.Entry.PreviousPath),
                cancellationToken);

            var resultList = new List<ProductUrlHistoryItemDto>(rawRows.Count);
            foreach (var r in rawRows)
            {
                var (effectiveResolution, activeRedirect) = ResolveEffectiveHistoryState(r.Entry, activeRedirects);
                if (parameters.Resolution.HasValue && effectiveResolution != parameters.Resolution.Value)
                {
                    continue;
                }

                resultList.Add(MapHistoryToDto(
                    r.Entry,
                    r.ProductName,
                    r.CurrentRootUrl,
                    effectiveResolution,
                    activeRedirect?.Id,
                    activeRedirect?.StatusCode,
                    activeRedirect?.TargetPath));
            }

            return resultList;
        });
        scope.Complete();

        return items ?? [];
    }

    public async Task<ProductUrlHistoryPageDto> QueryUrlHistoryAsync(
        GetPendingUrlChangesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new ProductUrlHistoryPageDto([], 0, page, pageSize);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<ProductUrlHistory> query = db.ProductUrlHistories.AsNoTracking();

            var filterAllowedInMemory = allowedProductRootIds != null && allowedProductRootIds.Count > SqlInChunkSize;
            if (allowedProductRootIds != null && !filterAllowedInMemory)
            {
                var allowedList = allowedProductRootIds.ToList();
                query = query.Where(h => allowedList.Contains(h.ProductRootId));
            }

            if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
            {
                query = query.Where(h => h.ProductRootId == parameters.ProductRootId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(h =>
                    h.PreviousPath.Contains(term) ||
                    h.NewPath.Contains(term) ||
                    (h.ProductRoot != null && h.ProductRoot.RootName != null && h.ProductRoot.RootName.ToLower().Contains(term)));
            }

            if (!parameters.Resolution.HasValue && !filterAllowedInMemory)
            {
                var totalCount = await query.CountAsync(cancellationToken);
                var rawRows = await query
                    .OrderByDescending(h => h.DateChangedUtc)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(h => new
                    {
                        Entry = h,
                        ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                        CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null
                    })
                    .ToListAsync(cancellationToken);

                var activeRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                    db,
                    rawRows.Select(r => r.Entry.PreviousPath),
                    cancellationToken);

                var dtos = rawRows
                    .Select(r =>
                    {
                        var (effectiveResolution, activeRedirect) = ResolveEffectiveHistoryState(r.Entry, activeRedirects);
                        return MapHistoryToDto(
                            r.Entry,
                            r.ProductName,
                            r.CurrentRootUrl,
                            effectiveResolution,
                            activeRedirect?.Id,
                            activeRedirect?.StatusCode,
                            activeRedirect?.TargetPath);
                    })
                    .ToList();

                return new ProductUrlHistoryPageDto(dtos, totalCount, page, pageSize);
            }

            // When filtering by Resolution (or large store allow-list), resolve per-store effective state against
            // active store redirects so another store's activation never hides Pending flags or fakes RedirectActive.
            var candidates = await query
                .OrderByDescending(h => h.DateChangedUtc)
                .Select(h => new
                {
                    h.Id,
                    h.ProductRootId,
                    h.Resolution,
                    h.Culture,
                    h.PreviousPath
                })
                .ToListAsync(cancellationToken);

            if (filterAllowedInMemory)
            {
                candidates = candidates.Where(c => allowedProductRootIds!.Contains(c.ProductRootId)).ToList();
            }

            var allActiveRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                db,
                candidates.Select(c => c.PreviousPath),
                cancellationToken);

            var matchingIds = new List<Guid>(candidates.Count);
            foreach (var c in candidates)
            {
                if (parameters.Resolution.HasValue)
                {
                    var (effectiveRes, _) = ResolveEffectiveHistoryState(c.Resolution, c.Culture, c.PreviousPath, allActiveRedirects);
                    if (effectiveRes != parameters.Resolution.Value)
                    {
                        continue;
                    }
                }

                matchingIds.Add(c.Id);
            }

            var filteredTotal = matchingIds.Count;
            var pageIds = matchingIds.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            if (pageIds.Count == 0)
            {
                return new ProductUrlHistoryPageDto([], filteredTotal, page, pageSize);
            }

            var pageRows = await db.ProductUrlHistories
                .AsNoTracking()
                .Where(h => pageIds.Contains(h.Id))
                .Select(h => new
                {
                    Entry = h,
                    ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                    CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null
                })
                .ToListAsync(cancellationToken);

            var pageOrder = pageIds
                .Select((id, index) => (id, index))
                .ToDictionary(x => x.id, x => x.index);

            var orderedDtos = pageRows
                .OrderBy(r => pageOrder[r.Entry.Id])
                .Select(r =>
                {
                    var (effectiveResolution, activeRedirect) = ResolveEffectiveHistoryState(r.Entry, allActiveRedirects);
                    return MapHistoryToDto(
                        r.Entry,
                        r.ProductName,
                        r.CurrentRootUrl,
                        effectiveResolution,
                        activeRedirect?.Id,
                        activeRedirect?.StatusCode,
                        activeRedirect?.TargetPath);
                })
                .ToList();

            return new ProductUrlHistoryPageDto(orderedDtos, filteredTotal, page, pageSize);
        });
        scope.Complete();

        return result ?? new ProductUrlHistoryPageDto([], 0, page, pageSize);
    }

    public async Task<Dictionary<Guid, int>> GetPendingUrlChangeCountsByProductAsync(
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var idList = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (idList.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var counts = await scope.ExecuteWithContextAsync(async db =>
        {
            var entries = new List<(Guid ProductRootId, ProductUrlChangeResolution Resolution, string? Culture, string PreviousPath)>();
            foreach (var chunk in idList.Chunk(SqlInChunkSize))
            {
                var chunkIds = chunk.ToList();
                var chunkRows = await db.ProductUrlHistories
                    .AsNoTracking()
                    .Where(h => chunkIds.Contains(h.ProductRootId) &&
                                (h.Resolution == ProductUrlChangeResolution.Pending ||
                                 h.Resolution == ProductUrlChangeResolution.RedirectActive))
                    .Select(h => new { h.ProductRootId, h.Resolution, h.Culture, h.PreviousPath })
                    .ToListAsync(cancellationToken);

                foreach (var r in chunkRows)
                {
                    entries.Add((r.ProductRootId, r.Resolution, r.Culture, r.PreviousPath));
                }
            }

            if (entries.Count == 0)
            {
                return new Dictionary<Guid, int>();
            }

            var activeRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                db,
                entries.Select(e => e.PreviousPath),
                cancellationToken);

            var resultCounts = new Dictionary<Guid, int>();
            foreach (var entry in entries)
            {
                var (effectiveResolution, _) = ResolveEffectiveHistoryState(
                    entry.Resolution,
                    entry.Culture,
                    entry.PreviousPath,
                    activeRedirects);

                if (effectiveResolution == ProductUrlChangeResolution.Pending)
                {
                    resultCounts[entry.ProductRootId] = resultCounts.GetValueOrDefault(entry.ProductRootId) + 1;
                }
            }

            return resultCounts;
        });
        scope.Complete();

        return counts ?? [];
    }

    public async Task<CrudResult<int>> DismissProductUrlChangeAsync(
        DismissProductUrlChangeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();

        if (!TryValidateWritableStoreScope(out var stampStoreId, out var isDefaultStore, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        if (!parameters.HistoryId.HasValue && !parameters.ProductRootId.HasValue)
        {
            result.AddErrorMessage("Either HistoryId or ProductRootId is required.");
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (parameters.ProductRootId.HasValue &&
            allowedProductRootIds != null &&
            !allowedProductRootIds.Contains(parameters.ProductRootId.Value))
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        var activeStoreCount = multiStoreService != null
            ? await multiStoreService.GetActiveStoreCountAsync(cancellationToken)
            : 1;
        var isMultiStoreScopedDismiss = activeStoreCount > 1 && storeContext != null && !storeContext.IsAllStoresScope;

        var updatedCount = 0;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                List<ProductUrlHistory> entries;
                if (parameters.HistoryId.HasValue)
                {
                    var single = await db.ProductUrlHistories
                        .FirstOrDefaultAsync(h => h.Id == parameters.HistoryId.Value, cancellationToken);
                    if (single == null || (allowedProductRootIds != null && !allowedProductRootIds.Contains(single.ProductRootId)))
                    {
                        result.AddErrorMessage("URL change history entry not found.");
                        return false;
                    }

                    entries = [single];
                }
                else
                {
                    entries = await db.ProductUrlHistories
                        .Where(h => h.ProductRootId == parameters.ProductRootId!.Value &&
                                    (h.Resolution == ProductUrlChangeResolution.Pending ||
                                     h.Resolution == ProductUrlChangeResolution.RedirectActive))
                        .ToListAsync(cancellationToken);
                }

                var activeRedirects = await LoadStoreActiveRedirectsByKeyAsync(
                    db,
                    entries.Select(e => e.PreviousPath),
                    cancellationToken);

                var nowUtc = DateTime.UtcNow;
                var actor = string.IsNullOrWhiteSpace(parameters.ResolvedBy)
                    ? null
                    : (parameters.ResolvedBy.Trim().Length > 255 ? parameters.ResolvedBy.Trim()[..255] : parameters.ResolvedBy.Trim());

                foreach (var entry in entries)
                {
                    var (effectiveResolution, _) = ResolveEffectiveHistoryState(entry, activeRedirects);
                    if (effectiveResolution != ProductUrlChangeResolution.Pending)
                    {
                        continue;
                    }

                    if (isMultiStoreScopedDismiss)
                    {
                        // Store-scoped dismissal sentinel: preserves Pending state for other stores
                        // without creating any active 301/302 redirect (StatusCode == -1 is filtered out of runtime & UI lists).
                        var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(entry.Culture);
                        var existingSlot = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                            .FirstOrDefaultAsync(r => r.CultureKey == cultureKey && r.SourcePath == entry.PreviousPath, cancellationToken);

                        if (existingSlot == null)
                        {
                            var sentinel = redirectFactory.Create(
                                storeId: stampStoreId,
                                sourcePath: entry.PreviousPath,
                                targetPath: DismissedHistorySentinelTarget,
                                statusCode: DismissedHistorySentinelStatusCode,
                                culture: culture,
                                productRootId: entry.ProductRootId,
                                isFromHistory: true,
                                createdBy: actor);
                            db.UrlRedirects.Add(sentinel);
                            activeRedirects[(cultureKey, entry.PreviousPath)] = new ActiveRedirectSnapshot(
                                sentinel.Id,
                                sentinel.StoreId,
                                sentinel.CultureKey,
                                sentinel.SourcePath,
                                sentinel.TargetPath,
                                sentinel.StatusCode);
                            updatedCount++;
                        }
                    }
                    else
                    {
                        entry.Resolution = ProductUrlChangeResolution.Dismissed;
                        entry.ResolvedAtUtc = nowUtc;
                        entry.ResolvedBy = actor;
                        updatedCount++;
                    }
                }

                if (updatedCount > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return true;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        result.ResultObject = updatedCount;
        return result;
    }

    public async Task<CrudResult<UrlRedirectDto>> ActivateRedirectFromHistoryAsync(
        ActivateRedirectFromHistoryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<UrlRedirectDto>();

        if (parameters.HistoryId == Guid.Empty)
        {
            result.AddErrorMessage("HistoryId is required.");
            return result;
        }

        if (!UrlRedirectPathHelper.IsValidStatusCode(parameters.StatusCode))
        {
            result.AddErrorMessage("Status code must be 301 (Permanent) or 302 (Temporary).");
            return result;
        }

        if (!TryValidateWritableStoreScope(out var stampStoreId, out var isDefaultStore, out var scopeError))
        {
            result.AddErrorMessage(scopeError!);
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);

        UrlRedirectDto? activatedDto = null;
        string? chainFlattenedNote = null;

        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var history = await db.ProductUrlHistories
                        .FirstOrDefaultAsync(h => h.Id == parameters.HistoryId, cancellationToken);
                    if (history == null || (allowedProductRootIds != null && !allowedProductRootIds.Contains(history.ProductRootId)))
                    {
                        result.AddErrorMessage("URL change history entry not found.");
                        return false;
                    }

                    if (!UrlRedirectPathHelper.TryNormalizeSourcePath(history.PreviousPath, out var sourcePath, out var sourceError))
                    {
                        result.AddErrorMessage(sourceError!);
                        return false;
                    }

                    // Determine target path: explicit override -> current live product URL -> recorded history.NewPath
                    var rawTarget = parameters.TargetPathOverride;
                    var productRoot = await db.RootProducts
                        .AsNoTracking()
                        .Where(p => p.Id == history.ProductRootId)
                        .Select(p => new { p.Id, p.RootName, p.RootUrl })
                        .FirstOrDefaultAsync(cancellationToken);

                    if (string.IsNullOrWhiteSpace(rawTarget))
                    {
                        rawTarget = await ResolveCurrentLivePathForHistoryAsync(db, history, productRoot?.RootUrl, cancellationToken)
                            ?? history.NewPath;
                    }

                    if (!UrlRedirectPathHelper.TryNormalizeTargetPath(rawTarget, out var targetPath, out var targetError))
                    {
                        result.AddErrorMessage(targetError!);
                        return false;
                    }

                    if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
                    {
                        result.AddErrorMessage(
                            $"The product is currently back at '{sourcePath}', so a redirect from '{sourcePath}' to '{targetPath}' cannot be activated. Dismiss this entry instead.");
                        return false;
                    }

                    var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(history.Culture);

                    // Upsert: if an active redirect already exists for (store, culture, sourcePath), update it cleanly
                    var existing = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                        .FirstOrDefaultAsync(r => r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);

                    var (finalTarget, loopError) = await ResolveTerminalTargetAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, targetPath, existing?.Id, cancellationToken);
                    if (loopError != null)
                    {
                        result.AddErrorMessage(loopError);
                        return false;
                    }

                    if (!string.Equals(finalTarget, targetPath, StringComparison.Ordinal))
                    {
                        chainFlattenedNote = $"Redirect target was automatically flattened to '{finalTarget}' to avoid a multi-hop chain.";
                    }

                    UrlRedirect redirectEntity;
                    if (existing != null)
                    {
                        existing.TargetPath = finalTarget;
                        existing.StatusCode = parameters.StatusCode;
                        existing.ProductRootId ??= history.ProductRootId;
                        existing.DateUpdatedUtc = DateTime.UtcNow;
                        redirectEntity = existing;
                    }
                    else
                    {
                        redirectEntity = redirectFactory.Create(
                            storeId: stampStoreId,
                            sourcePath: sourcePath,
                            targetPath: finalTarget,
                            statusCode: parameters.StatusCode,
                            culture: culture,
                            productRootId: history.ProductRootId,
                            isFromHistory: true,
                            createdBy: parameters.ActorName);
                        db.UrlRedirects.Add(redirectEntity);
                    }

                    await FlattenUpstreamRedirectsAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, finalTarget, redirectEntity.Id, cancellationToken);

                    var nowUtc = DateTime.UtcNow;
                    var actor = string.IsNullOrWhiteSpace(parameters.ActorName)
                        ? null
                        : (parameters.ActorName.Trim().Length > 255 ? parameters.ActorName.Trim()[..255] : parameters.ActorName.Trim());

                    // Do not overwrite another store's UrlRedirectId link if already populated;
                    // read-side resolution matches each store's own UrlRedirect by (CultureKey, PreviousPath).
                    if (!history.UrlRedirectId.HasValue || existing != null && history.UrlRedirectId == existing.Id)
                    {
                        history.UrlRedirectId = redirectEntity.Id;
                    }

                    history.Resolution = ProductUrlChangeResolution.RedirectActive;
                    history.ResolvedAtUtc = nowUtc;
                    history.ResolvedBy = actor;

                    await db.SaveChangesAsync(cancellationToken);

                    activatedDto = MapToDto(redirectEntity, productRoot?.RootName);
                    return true;
                });

                if (ok)
                {
                    scope.Complete();
                }
            }
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Database conflict activating redirect for URL history entry {HistoryId}.", parameters.HistoryId);
            result.AddErrorMessage("Could not activate redirect due to a conflicting redirect rule.");
            return result;
        }

        if (activatedDto == null)
        {
            return result;
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);

        if (!string.IsNullOrEmpty(chainFlattenedNote))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Success,
                Message = chainFlattenedNote
            });
        }

        result.ResultObject = activatedDto;
        return result;
    }

    private async Task<StoreRedirectLookupTable> GetCachedLookupTableAsync(
        Guid effectiveStoreId,
        bool isDefaultStore,
        CancellationToken cancellationToken)
    {
        var cacheKey = StoreCacheKeyHelper.BuildKey(
            effectiveStoreId,
            "redirects",
            isDefaultStore ? "map-default" : "map");

        var cached = await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var (rows, variantHistoryRedirectIds) = await scope.ExecuteWithContextAsync(async db =>
                {
                    IQueryable<UrlRedirect> query = db.UrlRedirects
                        .AsNoTracking()
                        .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode);
                    if (isDefaultStore)
                    {
                        query = effectiveStoreId == Guid.Empty
                            ? query.Where(r => r.StoreId == null)
                            : query.Where(r => r.StoreId == null || r.StoreId == effectiveStoreId);
                    }
                    else
                    {
                        query = query.Where(r => r.StoreId == effectiveStoreId);
                    }

                    var redirectRows = await query
                        .Select(r => new
                        {
                            r.Id,
                            r.StoreId,
                            r.CultureKey,
                            r.SourcePath,
                            r.TargetPath,
                            r.StatusCode,
                            r.ProductRootId
                        })
                        .ToListAsync(ct);

                    var variantRedirectPaths = await db.ProductUrlHistories
                        .AsNoTracking()
                        .Where(h => h.ChangeKind == ProductUrlChangeKind.VariantUrl &&
                                    h.Resolution == ProductUrlChangeResolution.RedirectActive)
                        .Select(h => new { h.Culture, h.PreviousPath })
                        .ToListAsync(ct);

                    var variantKeys = new HashSet<(string CultureKey, string SourcePath)>();
                    foreach (var vh in variantRedirectPaths)
                    {
                        var (_, ck) = UrlRedirectPathHelper.NormalizeCulture(vh.Culture);
                        variantKeys.Add((ck, vh.PreviousPath));
                    }

                    return (redirectRows, variantKeys);
                });
                scope.Complete();

                var map = new Dictionary<(string CultureKey, string SourcePath), CachedRedirectEntry>();
                // Load legacy null-StoreId rows first so explicit store-specific rows take precedence
                foreach (var row in (rows ?? []).OrderBy(r => r.StoreId.HasValue ? 1 : 0))
                {
                    var resolved = new ResolvedUrlRedirect
                    {
                        TargetPath = row.TargetPath,
                        StatusCode = row.StatusCode,
                        ProductRootId = row.ProductRootId
                    };
                    var isVariantLevel = variantHistoryRedirectIds != null &&
                                         variantHistoryRedirectIds.Contains((row.CultureKey, row.SourcePath));
                    var allowVariantSuffix = row.ProductRootId.HasValue && !isVariantLevel;
                    map[(row.CultureKey, row.SourcePath)] = new CachedRedirectEntry(resolved, allowVariantSuffix);
                }

                return new StoreRedirectLookupTable(map);
            },
            ttl: RedirectCacheTtl,
            tags: [Constants.CacheTags.Redirects],
            cancellationToken: cancellationToken);

        return cached ?? new StoreRedirectLookupTable([]);
    }

    private static bool TryMatchExact(
        Dictionary<(string CultureKey, string SourcePath), CachedRedirectEntry> map,
        string requestedCultureKey,
        string normalizedPath,
        out CachedRedirectEntry match)
    {
        if (!string.IsNullOrEmpty(requestedCultureKey))
        {
            if (map.TryGetValue((requestedCultureKey, normalizedPath), out match!))
            {
                return true;
            }

            var dashIdx = requestedCultureKey.IndexOf('-');
            if (dashIdx > 0)
            {
                var neutral = requestedCultureKey[..dashIdx];
                if (map.TryGetValue((neutral, normalizedPath), out match!))
                {
                    return true;
                }
            }
        }

        return map.TryGetValue((string.Empty, normalizedPath), out match!);
    }

    private static bool TryMatchProductParentWithVariantSuffix(
        Dictionary<(string CultureKey, string SourcePath), CachedRedirectEntry> map,
        string requestedCultureKey,
        string normalizedPath,
        out ResolvedUrlRedirect match)
    {
        match = null!;
        var lastSlash = normalizedPath.LastIndexOf('/');
        if (lastSlash <= 0 || lastSlash >= normalizedPath.Length - 1)
        {
            return false;
        }

        var parentPath = normalizedPath[..lastSlash];
        var variantSegment = normalizedPath[(lastSlash + 1)..];
        if (string.IsNullOrWhiteSpace(variantSegment) ||
            variantSegment is "." or ".." ||
            variantSegment.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryMatchExact(map, requestedCultureKey, parentPath, out var parentEntry) ||
            !parentEntry.AllowVariantSuffixFallback)
        {
            return false;
        }

        var parentRedirect = parentEntry.Redirect;
        var targetBase = parentRedirect.TargetPath.TrimEnd('/');
        if (string.IsNullOrEmpty(targetBase))
        {
            // Never append a variant suffix onto the site root "/"
            return false;
        }

        match = new ResolvedUrlRedirect
        {
            TargetPath = $"{targetBase}/{variantSegment}",
            StatusCode = parentRedirect.StatusCode,
            ProductRootId = parentRedirect.ProductRootId
        };
        return true;
    }

    private static string ApplyLanguagePrefixIfMissing(string targetPath, string leadingLangPrefix)
    {
        if (string.IsNullOrEmpty(leadingLangPrefix) || targetPath == "/")
        {
            return targetPath;
        }

        if (targetPath.Equals(leadingLangPrefix, StringComparison.OrdinalIgnoreCase) ||
            targetPath.StartsWith(leadingLangPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            return targetPath;
        }

        return leadingLangPrefix + targetPath;
    }

    private static ResolvedUrlRedirect? GuardAgainstSelfRedirect(string normalizedRequestPath, ResolvedUrlRedirect match) =>
        string.Equals(normalizedRequestPath, match.TargetPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : match;

    private bool TryValidateWritableStoreScope(out Guid? stampStoreId, out bool isDefaultStore, out string? errorMessage)
    {
        stampStoreId = null;
        isDefaultStore = true;
        errorMessage = null;

        if (storeContext == null)
        {
            return true;
        }

        if (storeContext.IsAllStoresScope)
        {
            errorMessage = "Select a specific store before creating, editing, activating, dismissing, or deleting URL redirects.";
            return false;
        }

        stampStoreId = storeContext.GetStampStoreId();
        isDefaultStore = storeContext.IsDefaultStore;
        return true;
    }

    private static IQueryable<UrlRedirect> BuildStoreSlotQuery(
        MerchelloDbContext db,
        Guid? stampStoreId,
        bool isDefaultStore)
    {
        if (isDefaultStore)
        {
            return stampStoreId.HasValue
                ? db.UrlRedirects.Where(r => r.StoreId == null || r.StoreId == stampStoreId.Value)
                : db.UrlRedirects.Where(r => r.StoreId == null);
        }

        return db.UrlRedirects.Where(r => r.StoreId == stampStoreId);
    }

    private static async Task<(string FinalTarget, string? Error)> ResolveTerminalTargetAsync(
        MerchelloDbContext db,
        Guid? stampStoreId,
        bool isDefaultStore,
        string cultureKey,
        string sourcePath,
        string initialTargetPath,
        Guid? excludeId,
        CancellationToken cancellationToken)
    {
        var storeRules = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
            .AsNoTracking()
            .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode &&
                        (!excludeId.HasValue || r.Id != excludeId.Value))
            .Select(r => new { r.StoreId, r.CultureKey, r.SourcePath, r.TargetPath })
            .ToListAsync(cancellationToken);

        var ruleMap = new Dictionary<(string CultureKey, string SourcePath), string>();
        foreach (var r in storeRules.OrderBy(x => x.StoreId.HasValue ? 1 : 0))
        {
            ruleMap[(r.CultureKey, r.SourcePath)] = r.TargetPath;
        }

        return ResolveTerminalTargetFromMap(ruleMap, cultureKey, sourcePath, initialTargetPath);
    }

    private static (string FinalTarget, string? Error) ResolveTerminalTargetFromMap(
        Dictionary<(string CultureKey, string SourcePath), string> ruleMap,
        string cultureKey,
        string sourcePath,
        string initialTargetPath,
        IReadOnlyCollection<string>? cultureKeys = null)
    {
        // 1. Follow downstream chain using runtime fallback precedence (culture -> neutral -> culture-agnostic)
        var current = initialTargetPath;
        var visited = new HashSet<string>(StringComparer.Ordinal) { sourcePath, current };

        var resolvedDownstream = false;
        for (var hop = 0; hop < MaxChainHops; hop++)
        {
            if (!TryLookupTargetWithFallback(ruleMap, cultureKey, current, out var next))
            {
                resolvedDownstream = true;
                break;
            }

            if (string.Equals(next, sourcePath, StringComparison.Ordinal) || !visited.Add(next))
            {
                return (string.Empty, $"Redirect from '{sourcePath}' to '{initialTargetPath}' would create a redirect loop.");
            }

            current = next;
        }

        if (!resolvedDownstream)
        {
            return (string.Empty, "Redirect chain exceeds the maximum supported depth.");
        }

        var finalTarget = current;

        // 2. Simulate writing (cultureKey, sourcePath -> finalTarget) and verify no descendant culture
        // that falls back to cultureKey (e.g. "da-dk" -> "da" -> "") forms a cross-culture loop.
        var descendantCultures = (cultureKeys ?? ruleMap.Keys.Select(k => k.CultureKey))
            .Where(ck => ck != cultureKey && CultureFallsBackTo(ck, cultureKey))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The written rule itself only counts where no more specific rule for the source path exists.
        bool TryLookupWithWrittenRule(string culture, string path, out string target)
        {
            if (path == sourcePath && !HasMoreSpecificOverrideForPath(ruleMap, culture, cultureKey, sourcePath))
            {
                target = finalTarget;
                return true;
            }

            return TryLookupTargetWithFallback(ruleMap, culture, path, out target);
        }

        foreach (var descCulture in descendantCultures)
        {
            if (!TryLookupWithWrittenRule(descCulture, sourcePath, out var firstHop))
            {
                continue;
            }

            var descVisited = new HashSet<string>(StringComparer.Ordinal) { sourcePath, firstHop };
            var descCurrent = firstHop;
            var terminated = false;

            for (var hop = 0; hop < MaxChainHops; hop++)
            {
                if (!TryLookupWithWrittenRule(descCulture, descCurrent, out var next))
                {
                    terminated = true;
                    break;
                }

                if (!descVisited.Add(next))
                {
                    return (string.Empty, $"Redirect from '{sourcePath}' to '{initialTargetPath}' would create a redirect loop for language '{descCulture}'.");
                }

                descCurrent = next;
            }

            if (!terminated)
            {
                return (string.Empty, "Redirect chain exceeds the maximum supported depth.");
            }
        }

        return (finalTarget, null);
    }

    private static bool TryLookupTargetWithFallback(
        Dictionary<(string CultureKey, string SourcePath), string> ruleMap,
        string cultureKey,
        string path,
        out string target)
    {
        if (!string.IsNullOrEmpty(cultureKey))
        {
            if (ruleMap.TryGetValue((cultureKey, path), out target!))
            {
                return true;
            }

            var dashIdx = cultureKey.IndexOf('-');
            if (dashIdx > 0)
            {
                var neutral = cultureKey[..dashIdx];
                if (ruleMap.TryGetValue((neutral, path), out target!))
                {
                    return true;
                }
            }
        }

        return ruleMap.TryGetValue((string.Empty, path), out target!);
    }

    private static bool CultureFallsBackTo(string specificCultureKey, string generalCultureKey)
    {
        if (string.Equals(specificCultureKey, generalCultureKey, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrEmpty(generalCultureKey))
        {
            return true;
        }

        return specificCultureKey.StartsWith(generalCultureKey + "-", StringComparison.Ordinal);
    }

    private static bool HasMoreSpecificOverrideForPath(
        Dictionary<(string CultureKey, string SourcePath), string> ruleMap,
        string specificCultureKey,
        string writtenCultureKey,
        string path)
    {
        if (string.Equals(specificCultureKey, writtenCultureKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (ruleMap.ContainsKey((specificCultureKey, path)))
        {
            return true;
        }

        var dashIdx = specificCultureKey.IndexOf('-');
        if (dashIdx > 0)
        {
            var neutral = specificCultureKey[..dashIdx];
            if (!string.Equals(neutral, writtenCultureKey, StringComparison.Ordinal) &&
                ruleMap.ContainsKey((neutral, path)))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task FlattenUpstreamRedirectsAsync(
        MerchelloDbContext db,
        Guid? stampStoreId,
        bool isDefaultStore,
        string cultureKey,
        string sourcePath,
        string finalTarget,
        Guid excludeId,
        CancellationToken cancellationToken)
    {
        var allCandidates = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
            .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode &&
                        r.Id != excludeId &&
                        r.TargetPath == sourcePath)
            .ToListAsync(cancellationToken);

        var upstream = allCandidates
            .Where(r => CultureFallsBackTo(r.CultureKey, cultureKey))
            .ToList();

        if (upstream.Count == 0)
        {
            return;
        }

        Dictionary<(string CultureKey, string SourcePath), string>? overridesAtSource = null;
        if (upstream.Any(u => u.CultureKey != cultureKey))
        {
            var sourceRules = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                .AsNoTracking()
                .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode && r.SourcePath == sourcePath)
                .Select(r => new { r.CultureKey, r.SourcePath, r.TargetPath })
                .ToListAsync(cancellationToken);
            overridesAtSource = new Dictionary<(string CultureKey, string SourcePath), string>();
            foreach (var sr in sourceRules)
            {
                overridesAtSource[(sr.CultureKey, sr.SourcePath)] = sr.TargetPath;
            }
        }

        var nowUtc = DateTime.UtcNow;
        foreach (var row in upstream)
        {
            if (overridesAtSource != null &&
                HasMoreSpecificOverrideForPath(overridesAtSource, row.CultureKey, cultureKey, sourcePath))
            {
                continue;
            }

            if (string.Equals(row.SourcePath, finalTarget, StringComparison.Ordinal))
            {
                // Avoid turning an upstream redirect into a self-loop
                var linkedHistory = await db.ProductUrlHistories
                    .Where(h => h.UrlRedirectId == row.Id)
                    .ToListAsync(cancellationToken);
                if (linkedHistory.Count > 0)
                {
                    await UnlinkHistoryFromDeletedRedirectAsync(db, row.Id, linkedHistory, nowUtc, cancellationToken);
                }

                db.UrlRedirects.Remove(row);
            }
            else
            {
                row.TargetPath = finalTarget;
                row.DateUpdatedUtc = nowUtc;
            }
        }
    }

    private async Task<Dictionary<(string CultureKey, string SourcePath), ActiveRedirectSnapshot>> LoadStoreActiveRedirectsByKeyAsync(
        MerchelloDbContext db,
        IEnumerable<string> previousPaths,
        CancellationToken cancellationToken)
    {
        var distinctPaths = previousPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctPaths.Count == 0)
        {
            return [];
        }

        var rows = new List<ActiveRedirectSnapshot>();
        foreach (var chunk in distinctPaths.Chunk(SqlInChunkSize))
        {
            var chunkPaths = chunk.ToList();
            var chunkRows = await db.UrlRedirects
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => chunkPaths.Contains(r.SourcePath))
                .Select(r => new ActiveRedirectSnapshot(
                    r.Id,
                    r.StoreId,
                    r.CultureKey,
                    r.SourcePath,
                    r.TargetPath,
                    r.StatusCode))
                .ToListAsync(cancellationToken);
            rows.AddRange(chunkRows);
        }

        var map = new Dictionary<(string CultureKey, string SourcePath), ActiveRedirectSnapshot>();
        foreach (var row in rows
                     .OrderBy(r => IsDismissedHistorySentinel(r.StatusCode) ? 0 : 1)
                     .ThenBy(r => r.StoreId.HasValue ? 1 : 0))
        {
            map[(row.CultureKey, row.SourcePath)] = row;
        }

        return map;
    }

    private static (ProductUrlChangeResolution EffectiveResolution, ActiveRedirectSnapshot? ActiveRedirect) ResolveEffectiveHistoryState(
        ProductUrlHistory entry,
        Dictionary<(string CultureKey, string SourcePath), ActiveRedirectSnapshot> activeRedirects) =>
        ResolveEffectiveHistoryState(entry.Resolution, entry.Culture, entry.PreviousPath, activeRedirects);

    private static (ProductUrlChangeResolution EffectiveResolution, ActiveRedirectSnapshot? ActiveRedirect) ResolveEffectiveHistoryState(
        ProductUrlChangeResolution storedResolution,
        string? culture,
        string previousPath,
        Dictionary<(string CultureKey, string SourcePath), ActiveRedirectSnapshot> activeRedirects)
    {
        var (_, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(culture);
        if (activeRedirects.TryGetValue((cultureKey, previousPath), out var matched))
        {
            if (IsDismissedHistorySentinel(matched.StatusCode))
            {
                return (ProductUrlChangeResolution.Dismissed, null);
            }

            return (ProductUrlChangeResolution.RedirectActive, matched);
        }

        // If stored as RedirectActive but the active store has NO matching redirect,
        // another store activated it — this store still needs to review/activate or dismiss it.
        if (storedResolution == ProductUrlChangeResolution.RedirectActive)
        {
            return (ProductUrlChangeResolution.Pending, null);
        }

        return (storedResolution, null);
    }

    private static async Task UnlinkHistoryFromDeletedRedirectAsync(
        MerchelloDbContext db,
        Guid deletingRedirectId,
        List<ProductUrlHistory> linkedHistory,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var candidatePaths = linkedHistory
            .Select(h => h.PreviousPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var remainingRedirects = await db.UrlRedirects
            .AsNoTracking()
            .Where(r => r.StatusCode != DismissedHistorySentinelStatusCode &&
                        r.Id != deletingRedirectId &&
                        candidatePaths.Contains(r.SourcePath))
            .Select(r => new { r.Id, r.CultureKey, r.SourcePath })
            .ToListAsync(cancellationToken);

        var remainingByKey = new Dictionary<(string CultureKey, string SourcePath), Guid>();
        foreach (var r in remainingRedirects)
        {
            remainingByKey.TryAdd((r.CultureKey, r.SourcePath), r.Id);
        }

        foreach (var entry in linkedHistory)
        {
            var (_, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(entry.Culture);
            if (remainingByKey.TryGetValue((cultureKey, entry.PreviousPath), out var otherRedirectId))
            {
                entry.UrlRedirectId = otherRedirectId;
                entry.Resolution = ProductUrlChangeResolution.RedirectActive;
            }
            else
            {
                entry.UrlRedirectId = null;
                if (entry.Resolution == ProductUrlChangeResolution.RedirectActive)
                {
                    entry.Resolution = ProductUrlChangeResolution.Dismissed;
                    entry.ResolvedAtUtc = nowUtc;
                }
            }
        }
    }

    private static async Task<string?> ResolveCurrentLivePathForHistoryAsync(
        MerchelloDbContext db,
        ProductUrlHistory history,
        string? currentRootUrl,
        CancellationToken cancellationToken)
    {
        switch (history.ChangeKind)
        {
            case ProductUrlChangeKind.LocalizedUrl when !string.IsNullOrWhiteSpace(history.Culture):
            {
                var translatedSlug = await db.ProductRootTranslations
                    .AsNoTracking()
                    .Where(t => t.ProductRootId == history.ProductRootId && t.Culture == history.Culture)
                    .Select(t => t.RootUrl)
                    .FirstOrDefaultAsync(cancellationToken);
                return UrlRedirectPathHelper.NormalizeSlugPath(translatedSlug);
            }

            case ProductUrlChangeKind.VariantUrl when history.ProductId.HasValue && !string.IsNullOrWhiteSpace(currentRootUrl):
            {
                var variantUrl = await db.Products
                    .AsNoTracking()
                    .Where(p => p.Id == history.ProductId.Value && p.ProductRootId == history.ProductRootId)
                    .Select(p => p.Url)
                    .FirstOrDefaultAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(variantUrl))
                {
                    return UrlRedirectPathHelper.NormalizeSlugPath($"{currentRootUrl.Trim('/')}/{variantUrl.Trim('/')}");
                }

                return UrlRedirectPathHelper.NormalizeSlugPath(currentRootUrl);
            }

            default:
                return UrlRedirectPathHelper.NormalizeSlugPath(currentRootUrl);
        }
    }

    private static UrlRedirectDto MapToDto(UrlRedirect entity, string? productName) =>
        new()
        {
            Id = entity.Id,
            StoreId = entity.StoreId,
            Culture = entity.Culture,
            SourcePath = entity.SourcePath,
            TargetPath = entity.TargetPath,
            StatusCode = entity.StatusCode,
            ProductRootId = entity.ProductRootId,
            ProductName = productName,
            IsFromHistory = entity.IsFromHistory,
            CreatedBy = entity.CreatedBy,
            DateCreatedUtc = entity.DateCreatedUtc,
            DateUpdatedUtc = entity.DateUpdatedUtc
        };

    private static ProductUrlHistoryItemDto MapHistoryToDto(
        ProductUrlHistory entry,
        string? productName,
        string? currentRootUrl,
        ProductUrlChangeResolution effectiveResolution,
        Guid? activeRedirectId,
        int? activeRedirectStatusCode,
        string? activeRedirectTargetPath) =>
        new()
        {
            Id = entry.Id,
            ProductRootId = entry.ProductRootId,
            ProductName = productName,
            CurrentRootUrl = currentRootUrl,
            ProductId = entry.ProductId,
            Culture = entry.Culture,
            PreviousPath = entry.PreviousPath,
            NewPath = entry.NewPath,
            ChangeKind = entry.ChangeKind,
            ChangeKindLabel = GetChangeKindLabel(entry.ChangeKind),
            Resolution = effectiveResolution,
            ResolutionLabel = GetResolutionLabel(effectiveResolution),
            ResolutionCssClass = GetResolutionCssClass(effectiveResolution),
            UrlRedirectId = activeRedirectId,
            ActiveRedirectStatusCode = activeRedirectStatusCode,
            ActiveRedirectTargetPath = activeRedirectTargetPath,
            ChangedBy = entry.ChangedBy,
            DateChangedUtc = entry.DateChangedUtc,
            ResolvedAtUtc = effectiveResolution == ProductUrlChangeResolution.Pending ? null : entry.ResolvedAtUtc,
            ResolvedBy = effectiveResolution == ProductUrlChangeResolution.Pending ? null : entry.ResolvedBy
        };

    private static string GetChangeKindLabel(ProductUrlChangeKind kind) => kind switch
    {
        ProductUrlChangeKind.LocalizedUrl => "Localized URL",
        ProductUrlChangeKind.VariantUrl => "Variant URL",
        _ => "Product URL"
    };

    private static string GetResolutionLabel(ProductUrlChangeResolution resolution) => resolution switch
    {
        ProductUrlChangeResolution.RedirectActive => "Redirect Active",
        ProductUrlChangeResolution.Dismissed => "Dismissed",
        _ => "Pending Review"
    };

    private static string GetResolutionCssClass(ProductUrlChangeResolution resolution) => resolution switch
    {
        ProductUrlChangeResolution.RedirectActive => Constants.StatusLabels.CssClasses.Positive,
        ProductUrlChangeResolution.Dismissed => Constants.StatusLabels.CssClasses.Default,
        _ => Constants.StatusLabels.CssClasses.Warning
    };

    private sealed record CsvRedirectRow(int LineNumber, string SourcePath, string TargetPath, int? StatusCode, string? Culture);
    private sealed record ParsedCsvRecord(int StartLineNumber, List<string> Fields);

    private static async Task<(List<CsvRedirectRow> Rows, string? Error)> ParseCsvRowsAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var boundedStream = new MemoryStream();
        long totalRead = 0;
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            totalRead += bytesRead;
            if (totalRead > MaxCsvUploadBytes)
            {
                return ([], "CSV file exceeds the 2 MB maximum upload size.");
            }

            boundedStream.Write(buffer, 0, bytesRead);
        }

        boundedStream.Position = 0;
        using var reader = new StreamReader(boundedStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken);

        var (records, parseError) = ParseRfc4180Csv(content);
        if (parseError != null)
        {
            return ([], parseError);
        }

        if (records.Count == 0)
        {
            return ([], null);
        }

        var sourceIdx = 0;
        var targetIdx = 1;
        var statusIdx = 2;
        var cultureIdx = 3;
        var startRow = 0;

        var firstRow = records[0].Fields;
        if (firstRow.Count >= 2 && IsHeaderRow(firstRow))
        {
            startRow = 1;
            sourceIdx = FindColumnIndex(firstRow, "sourcepath", "source", "from", "oldurl", "oldpath", "previouspath") ?? 0;
            targetIdx = FindColumnIndex(firstRow, "targetpath", "target", "to", "newurl", "newpath") ?? 1;
            statusIdx = FindColumnIndex(firstRow, "statuscode", "status", "code", "httpstatus") ?? -1;
            cultureIdx = FindColumnIndex(firstRow, "culture", "language", "locale") ?? -1;
        }

        var rows = new List<CsvRedirectRow>();
        for (var i = startRow; i < records.Count; i++)
        {
            var record = records[i];
            var fields = record.Fields;
            if (fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var source = sourceIdx >= 0 && sourceIdx < fields.Count ? fields[sourceIdx].Trim() : string.Empty;
            var target = targetIdx >= 0 && targetIdx < fields.Count ? fields[targetIdx].Trim() : string.Empty;
            int? statusCode = null;
            if (statusIdx >= 0 && statusIdx < fields.Count && !string.IsNullOrWhiteSpace(fields[statusIdx]))
            {
                statusCode = int.TryParse(fields[statusIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : -1;
            }

            var culture = cultureIdx >= 0 && cultureIdx < fields.Count && !string.IsNullOrWhiteSpace(fields[cultureIdx])
                ? fields[cultureIdx].Trim()
                : null;

            rows.Add(new CsvRedirectRow(record.StartLineNumber, source, target, statusCode, culture));
        }

        return (rows, null);
    }

    private static bool IsHeaderRow(List<string> row)
    {
        var normalized = row.Select(c => c.Trim().Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty).ToLowerInvariant()).ToList();
        return normalized.Any(h => h is "sourcepath" or "source" or "from" or "oldurl" or "oldpath" or "previouspath") &&
               normalized.Any(h => h is "targetpath" or "target" or "to" or "newurl" or "newpath");
    }

    private static int? FindColumnIndex(List<string> headerRow, params string[] names)
    {
        for (var i = 0; i < headerRow.Count; i++)
        {
            var normalized = headerRow[i].Trim().Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty).ToLowerInvariant();
            if (names.Contains(normalized, StringComparer.Ordinal))
            {
                return i;
            }
        }

        return null;
    }

    private static (List<ParsedCsvRecord> Records, string? Error) ParseRfc4180Csv(string input)
    {
        var records = new List<ParsedCsvRecord>();
        if (string.IsNullOrEmpty(input))
        {
            return (records, null);
        }

        var currentRow = new List<string>();
        var currentField = new StringBuilder();
        var inQuotes = false;
        var currentLineNumber = 1;
        var rowStartLineNumber = 1;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < input.Length && input[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\r')
                    {
                        if (i + 1 < input.Length && input[i + 1] == '\n')
                        {
                            currentField.Append("\r\n");
                            i++;
                        }
                        else
                        {
                            currentField.Append(ch);
                        }

                        currentLineNumber++;
                    }
                    else if (ch == '\n')
                    {
                        currentField.Append(ch);
                        currentLineNumber++;
                    }
                    else
                    {
                        currentField.Append(ch);
                    }
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                currentRow.Add(currentField.ToString());
                currentField.Clear();
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < input.Length && input[i + 1] == '\n')
                {
                    i++;
                }

                currentRow.Add(currentField.ToString());
                currentField.Clear();
                if (currentRow.Count > 1 || !string.IsNullOrWhiteSpace(currentRow[0]))
                {
                    records.Add(new ParsedCsvRecord(rowStartLineNumber, currentRow));
                }

                currentLineNumber++;
                rowStartLineNumber = currentLineNumber;
                currentRow = [];
            }
            else
            {
                currentField.Append(ch);
            }
        }

        if (inQuotes)
        {
            return ([], $"Malformed CSV: unclosed quoted field starting on line {rowStartLineNumber}.");
        }

        if (currentField.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentField.ToString());
            if (currentRow.Count > 1 || !string.IsNullOrWhiteSpace(currentRow[0]))
            {
                records.Add(new ParsedCsvRecord(rowStartLineNumber, currentRow));
            }
        }

        return (records, null);
    }

    private static void RecordImportError(UrlRedirectCsvImportResultDto summary, int lineNumber, string message)
    {
        summary.ErrorCount++;
        if (summary.Errors.Count < MaxCsvErrorsReturned)
        {
            summary.Errors.Add($"Row {lineNumber}: {message}");
        }
    }
}
