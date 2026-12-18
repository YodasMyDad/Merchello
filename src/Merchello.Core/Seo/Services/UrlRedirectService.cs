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
    private const int MaxCsvErrorsReturned = 50;
    private static readonly TimeSpan RedirectCacheTtl = TimeSpan.FromMinutes(30);

    internal sealed class StoreRedirectLookupTable(
        Dictionary<(string CultureKey, string SourcePath), ResolvedUrlRedirect> exactMap)
    {
        public Dictionary<(string CultureKey, string SourcePath), ResolvedUrlRedirect> ExactMap { get; } = exactMap;
    }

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
            return GuardAgainstSelfRedirect(normalizedPath, directMatch);
        }

        // 2. Leading configured language segment (e.g. "/da/old-slug" or "/da-dk/old-slug")
        string? leadingLangPrefix = null;
        string? strippedLangCultureKey = null;
        string? strippedLangPath = null;

        var firstSlash = normalizedPath.IndexOf('/', 1);
        if (firstSlash > 1 && firstSlash < normalizedPath.Length - 1 && localizationService != null)
        {
            var firstSegment = normalizedPath[1..firstSlash];
            var languagesOverview = await localizationService.GetConfiguredLanguagesAsync(cancellationToken);
            var matchedLang = languagesOverview.Languages.FirstOrDefault(l =>
                string.Equals(l.IsoCode, firstSegment, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.IsoCode.Split('-')[0], firstSegment, StringComparison.OrdinalIgnoreCase));

            if (matchedLang != null)
            {
                leadingLangPrefix = "/" + firstSegment;
                strippedLangCultureKey = matchedLang.IsoCode.ToLowerInvariant();
                strippedLangPath = normalizedPath[firstSlash..];

                if (TryMatchExact(lookup.ExactMap, strippedLangCultureKey, strippedLangPath, out var localizedMatch))
                {
                    var target = ApplyLanguagePrefixIfMissing(localizedMatch.TargetPath, leadingLangPrefix);
                    return GuardAgainstSelfRedirect(normalizedPath, new ResolvedUrlRedirect
                    {
                        TargetPath = target,
                        StatusCode = localizedMatch.StatusCode,
                        ProductRootId = localizedMatch.ProductRootId
                    });
                }
            }
        }

        // 3. Variant suffix fallback: "/old-product/red" -> "/new-product/red" when "/old-product" is a product redirect
        if (TryMatchProductParentWithVariantSuffix(lookup.ExactMap, requestedCultureKey, normalizedPath, out var variantMatch))
        {
            return GuardAgainstSelfRedirect(normalizedPath, variantMatch);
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
                .ApplyStoreScope(storeContext, r => r.StoreId);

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
                .Where(r => r.Id == id)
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

                    // Check duplicate source path in same store slot & culture
                    var duplicateExists = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                        .AnyAsync(r => r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);
                    if (duplicateExists)
                    {
                        result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
                        return false;
                    }

                    // Resolve downstream chain & reject loops
                    var (finalTarget, loopError) = await ResolveTerminalTargetAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, targetPath, excludeId: null, cancellationToken);
                    if (loopError != null)
                    {
                        result.AddErrorMessage(loopError);
                        return false;
                    }

                    if (!string.Equals(finalTarget, targetPath, StringComparison.Ordinal))
                    {
                        chainFlattenedNote = $"Redirect target was automatically flattened to '{finalTarget}' to avoid a multi-hop chain.";
                    }

                    var entity = redirectFactory.Create(
                        storeId: stampStoreId,
                        sourcePath: sourcePath,
                        targetPath: finalTarget,
                        statusCode: parameters.StatusCode,
                        culture: culture,
                        productRootId: validatedProductRootId,
                        isFromHistory: parameters.IsFromHistory,
                        createdBy: parameters.CreatedBy);

                    db.UrlRedirects.Add(entity);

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
                        .FirstOrDefaultAsync(r => r.Id == parameters.Id, cancellationToken);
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

                    var duplicateExists = await BuildStoreSlotQuery(db, effectiveStoreId, isDefaultSlot)
                        .AnyAsync(r => r.Id != existing.Id && r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);
                    if (duplicateExists)
                    {
                        result.AddErrorMessage($"A redirect from '{sourcePath}' already exists for this store and culture.");
                        return false;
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
                    .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
                if (existing == null)
                {
                    result.AddErrorMessage("Redirect not found.");
                    return false;
                }

                // Clear any ProductUrlHistory FK references explicitly (NoAction FK on SQL Server)
                var linkedHistory = await db.ProductUrlHistories
                    .Where(h => h.UrlRedirectId == id)
                    .ToListAsync(cancellationToken);
                foreach (var entry in linkedHistory)
                {
                    entry.UrlRedirectId = null;
                    if (entry.Resolution == ProductUrlChangeResolution.RedirectActive)
                    {
                        entry.Resolution = ProductUrlChangeResolution.Dismissed;
                        entry.ResolvedAtUtc = DateTime.UtcNow;
                    }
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

        var summary = new UrlRedirectCsvImportResultDto();
        var parsedRows = await ParseCsvRowsAsync(parameters.CsvStream, cancellationToken);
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

        var mutated = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var lineNum = 1;
                foreach (var row in parsedRows)
                {
                    lineNum++;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!UrlRedirectPathHelper.TryNormalizeSourcePath(row.SourcePath, out var sourcePath, out var sourceError))
                    {
                        RecordImportError(summary, lineNum, sourceError!);
                        continue;
                    }

                    if (!UrlRedirectPathHelper.TryNormalizeTargetPath(row.TargetPath, out var targetPath, out var targetError))
                    {
                        RecordImportError(summary, lineNum, targetError!);
                        continue;
                    }

                    if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
                    {
                        RecordImportError(summary, lineNum, $"Source and target cannot be identical ('{sourcePath}').");
                        continue;
                    }

                    var statusCode = row.StatusCode ?? 301;
                    if (!UrlRedirectPathHelper.IsValidStatusCode(statusCode))
                    {
                        RecordImportError(summary, lineNum, $"Unsupported status code '{statusCode}'. Use 301 or 302.");
                        continue;
                    }

                    var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(row.Culture);

                    var existing = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                        .FirstOrDefaultAsync(r => r.CultureKey == cultureKey && r.SourcePath == sourcePath, cancellationToken);

                    if (existing != null && !parameters.OverwriteExisting)
                    {
                        summary.SkippedCount++;
                        continue;
                    }

                    var (finalTarget, loopError) = await ResolveTerminalTargetAsync(
                        db, stampStoreId, isDefaultStore, cultureKey, sourcePath, targetPath, existing?.Id, cancellationToken);
                    if (loopError != null)
                    {
                        RecordImportError(summary, lineNum, loopError);
                        continue;
                    }

                    if (existing != null)
                    {
                        existing.TargetPath = finalTarget;
                        existing.StatusCode = statusCode;
                        existing.Culture = culture;
                        existing.CultureKey = cultureKey;
                        existing.DateUpdatedUtc = DateTime.UtcNow;
                        await FlattenUpstreamRedirectsAsync(
                            db, stampStoreId, isDefaultStore, cultureKey, sourcePath, finalTarget, existing.Id, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        summary.UpdatedCount++;
                        mutated = true;
                    }
                    else
                    {
                        var entity = redirectFactory.Create(
                            storeId: stampStoreId,
                            sourcePath: sourcePath,
                            targetPath: finalTarget,
                            statusCode: statusCode,
                            culture: culture,
                            productRootId: null,
                            isFromHistory: false,
                            createdBy: parameters.ActorName);
                        db.UrlRedirects.Add(entity);
                        await FlattenUpstreamRedirectsAsync(
                            db, stampStoreId, isDefaultStore, cultureKey, sourcePath, finalTarget, entity.Id, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        summary.CreatedCount++;
                        mutated = true;
                    }
                }

                return true;
            });
            scope.Complete();
        }

        if (mutated)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);
        }

        result.ResultObject = summary;
        return result;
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
                    .ApplyStoreScope(storeContext, r => r.StoreId);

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
                    query = query.Where(r => r.SourcePath.Contains(term) || r.TargetPath.Contains(term));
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

                if (allowedProductRootIds != null)
                {
                    var allowedList = allowedProductRootIds.ToList();
                    query = query.Where(h => allowedList.Contains(h.ProductRootId));
                }

                if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
                {
                    query = query.Where(h => h.ProductRootId == parameters.ProductRootId.Value);
                }

                if (parameters.HistoryResolution.HasValue)
                {
                    query = query.Where(h => h.Resolution == parameters.HistoryResolution.Value);
                }

                if (!string.IsNullOrWhiteSpace(parameters.Search))
                {
                    var term = parameters.Search.Trim().ToLowerInvariant();
                    query = query.Where(h =>
                        h.PreviousPath.Contains(term) ||
                        h.NewPath.Contains(term) ||
                        (h.ProductRoot != null && h.ProductRoot.RootName != null && h.ProductRoot.RootName.ToLower().Contains(term)));
                }

                return await query
                    .OrderByDescending(h => h.DateChangedUtc)
                    .Select(h => new ProductUrlHistoryItemDto
                    {
                        Id = h.Id,
                        ProductRootId = h.ProductRootId,
                        ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                        Culture = h.Culture,
                        PreviousPath = h.PreviousPath,
                        NewPath = h.NewPath,
                        ChangeKind = h.ChangeKind,
                        Resolution = h.Resolution,
                        ChangedBy = h.ChangedBy,
                        DateChangedUtc = h.DateChangedUtc,
                        ResolvedAtUtc = h.ResolvedAtUtc,
                        ResolvedBy = h.ResolvedBy
                    })
                    .ToListAsync(cancellationToken);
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
                    return MapHistoryToDto(existingRecent, productInfo.RootName, productInfo.RootUrl, null, null);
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

                return MapHistoryToDto(entry, productInfo.RootName, productInfo.RootUrl, null, null);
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
            var query = db.ProductUrlHistories
                .AsNoTracking()
                .Where(h => h.ProductRootId == parameters.ProductRootId);

            if (parameters.Resolution.HasValue)
            {
                query = query.Where(h => h.Resolution == parameters.Resolution.Value);
            }

            var rawRows = await query
                .OrderByDescending(h => h.DateChangedUtc)
                .Select(h => new
                {
                    Entry = h,
                    ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                    CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null,
                    RedirectStoreId = h.UrlRedirect != null ? h.UrlRedirect.StoreId : null,
                    RedirectStatusCode = h.UrlRedirect != null ? (int?)h.UrlRedirect.StatusCode : null,
                    RedirectTargetPath = h.UrlRedirect != null ? h.UrlRedirect.TargetPath : null
                })
                .ToListAsync(cancellationToken);

            var filter = storeContext?.GetScopeFilter();
            return rawRows
                .Select(r =>
                {
                    var redirectVisible = r.Entry.UrlRedirectId.HasValue && r.RedirectStoreId.MatchesStoreScope(filter);
                    return MapHistoryToDto(
                        r.Entry,
                        r.ProductName,
                        r.CurrentRootUrl,
                        redirectVisible ? r.RedirectStatusCode : null,
                        redirectVisible ? r.RedirectTargetPath : null);
                })
                .ToList();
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

            if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                query = query.Where(h => allowedList.Contains(h.ProductRootId));
            }

            if (parameters.ProductRootId.HasValue && parameters.ProductRootId.Value != Guid.Empty)
            {
                query = query.Where(h => h.ProductRootId == parameters.ProductRootId.Value);
            }

            if (parameters.Resolution.HasValue)
            {
                query = query.Where(h => h.Resolution == parameters.Resolution.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(h =>
                    h.PreviousPath.Contains(term) ||
                    h.NewPath.Contains(term) ||
                    (h.ProductRoot != null && h.ProductRoot.RootName != null && h.ProductRoot.RootName.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync(cancellationToken);
            var rawRows = await query
                .OrderByDescending(h => h.DateChangedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(h => new
                {
                    Entry = h,
                    ProductName = h.ProductRoot != null ? h.ProductRoot.RootName : null,
                    CurrentRootUrl = h.ProductRoot != null ? h.ProductRoot.RootUrl : null,
                    RedirectStoreId = h.UrlRedirect != null ? h.UrlRedirect.StoreId : null,
                    RedirectStatusCode = h.UrlRedirect != null ? (int?)h.UrlRedirect.StatusCode : null,
                    RedirectTargetPath = h.UrlRedirect != null ? h.UrlRedirect.TargetPath : null
                })
                .ToListAsync(cancellationToken);

            var filter = storeContext?.GetScopeFilter();
            var dtos = rawRows
                .Select(r =>
                {
                    var redirectVisible = r.Entry.UrlRedirectId.HasValue && r.RedirectStoreId.MatchesStoreScope(filter);
                    return MapHistoryToDto(
                        r.Entry,
                        r.ProductName,
                        r.CurrentRootUrl,
                        redirectVisible ? r.RedirectStatusCode : null,
                        redirectVisible ? r.RedirectTargetPath : null);
                })
                .ToList();

            return new ProductUrlHistoryPageDto(dtos, totalCount, page, pageSize);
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
            await db.ProductUrlHistories
                .AsNoTracking()
                .Where(h => idList.Contains(h.ProductRootId) && h.Resolution == ProductUrlChangeResolution.Pending)
                .GroupBy(h => h.ProductRootId)
                .Select(g => new { ProductRootId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ProductRootId, x => x.Count, cancellationToken));
        scope.Complete();

        return counts ?? [];
    }

    public async Task<CrudResult<int>> DismissProductUrlChangeAsync(
        DismissProductUrlChangeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();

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
                                    h.Resolution == ProductUrlChangeResolution.Pending)
                        .ToListAsync(cancellationToken);
                }

                var nowUtc = DateTime.UtcNow;
                var actor = string.IsNullOrWhiteSpace(parameters.ResolvedBy)
                    ? null
                    : (parameters.ResolvedBy.Trim().Length > 255 ? parameters.ResolvedBy.Trim()[..255] : parameters.ResolvedBy.Trim());

                foreach (var entry in entries)
                {
                    if (entry.Resolution == ProductUrlChangeResolution.Pending)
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

                    history.UrlRedirectId = redirectEntity.Id;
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
                var rows = await scope.ExecuteWithContextAsync(async db =>
                {
                    IQueryable<UrlRedirect> query = db.UrlRedirects.AsNoTracking();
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

                    return await query
                        .Select(r => new
                        {
                            r.StoreId,
                            r.CultureKey,
                            r.SourcePath,
                            r.TargetPath,
                            r.StatusCode,
                            r.ProductRootId
                        })
                        .ToListAsync(ct);
                }) ?? [];
                scope.Complete();

                var map = new Dictionary<(string CultureKey, string SourcePath), ResolvedUrlRedirect>();
                // Load legacy null-StoreId rows first so explicit store-specific rows take precedence
                foreach (var row in rows.OrderBy(r => r.StoreId.HasValue ? 1 : 0))
                {
                    map[(row.CultureKey, row.SourcePath)] = new ResolvedUrlRedirect
                    {
                        TargetPath = row.TargetPath,
                        StatusCode = row.StatusCode,
                        ProductRootId = row.ProductRootId
                    };
                }

                return new StoreRedirectLookupTable(map);
            },
            ttl: RedirectCacheTtl,
            tags: [Constants.CacheTags.Redirects],
            cancellationToken: cancellationToken);

        return cached ?? new StoreRedirectLookupTable([]);
    }

    private static bool TryMatchExact(
        Dictionary<(string CultureKey, string SourcePath), ResolvedUrlRedirect> map,
        string requestedCultureKey,
        string normalizedPath,
        out ResolvedUrlRedirect match)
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
        Dictionary<(string CultureKey, string SourcePath), ResolvedUrlRedirect> map,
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
        if (!TryMatchExact(map, requestedCultureKey, parentPath, out var parentRedirect) ||
            !parentRedirect.ProductRootId.HasValue)
        {
            return false;
        }

        var targetBase = parentRedirect.TargetPath.TrimEnd('/');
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
            errorMessage = "Select a specific store before creating or activating a URL redirect.";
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
        var current = initialTargetPath;
        var visited = new HashSet<string>(StringComparer.Ordinal) { sourcePath, current };

        for (var hop = 0; hop < MaxChainHops; hop++)
        {
            var next = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
                .AsNoTracking()
                .Where(r => r.CultureKey == cultureKey &&
                            r.SourcePath == current &&
                            (!excludeId.HasValue || r.Id != excludeId.Value))
                .Select(r => r.TargetPath)
                .FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrEmpty(next))
            {
                return (current, null);
            }

            if (string.Equals(next, sourcePath, StringComparison.Ordinal) || !visited.Add(next))
            {
                return (string.Empty, $"Redirect from '{sourcePath}' to '{initialTargetPath}' would create a redirect loop.");
            }

            current = next;
        }

        return (string.Empty, "Redirect chain exceeds the maximum supported depth.");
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
        var upstream = await BuildStoreSlotQuery(db, stampStoreId, isDefaultStore)
            .Where(r => r.Id != excludeId &&
                        r.CultureKey == cultureKey &&
                        r.TargetPath == sourcePath)
            .ToListAsync(cancellationToken);

        if (upstream.Count == 0)
        {
            return;
        }

        var nowUtc = DateTime.UtcNow;
        foreach (var row in upstream)
        {
            if (string.Equals(row.SourcePath, finalTarget, StringComparison.Ordinal))
            {
                // Avoid turning an upstream redirect into a self-loop
                var linkedHistory = await db.ProductUrlHistories
                    .Where(h => h.UrlRedirectId == row.Id)
                    .ToListAsync(cancellationToken);
                foreach (var h in linkedHistory)
                {
                    h.UrlRedirectId = null;
                    if (h.Resolution == ProductUrlChangeResolution.RedirectActive)
                    {
                        h.Resolution = ProductUrlChangeResolution.Dismissed;
                        h.ResolvedAtUtc = nowUtc;
                    }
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
            Resolution = entry.Resolution,
            ResolutionLabel = GetResolutionLabel(entry.Resolution),
            ResolutionCssClass = GetResolutionCssClass(entry.Resolution),
            UrlRedirectId = activeRedirectStatusCode.HasValue ? entry.UrlRedirectId : null,
            ActiveRedirectStatusCode = activeRedirectStatusCode,
            ActiveRedirectTargetPath = activeRedirectTargetPath,
            ChangedBy = entry.ChangedBy,
            DateChangedUtc = entry.DateChangedUtc,
            ResolvedAtUtc = entry.ResolvedAtUtc,
            ResolvedBy = entry.ResolvedBy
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

    private sealed record CsvRedirectRow(string SourcePath, string TargetPath, int? StatusCode, string? Culture);

    private static async Task<List<CsvRedirectRow>> ParseCsvRowsAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken);
        var records = ParseRfc4180Csv(content);
        if (records.Count == 0)
        {
            return [];
        }

        var sourceIdx = 0;
        var targetIdx = 1;
        var statusIdx = 2;
        var cultureIdx = 3;
        var startRow = 0;

        var firstRow = records[0];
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
            var fields = records[i];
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

            rows.Add(new CsvRedirectRow(source, target, statusCode, culture));
        }

        return rows;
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

    private static List<List<string>> ParseRfc4180Csv(string input)
    {
        var records = new List<List<string>>();
        if (string.IsNullOrEmpty(input))
        {
            return records;
        }

        var currentRow = new List<string>();
        var currentField = new StringBuilder();
        var inQuotes = false;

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
                    currentField.Append(ch);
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
                    records.Add(currentRow);
                }

                currentRow = [];
            }
            else
            {
                currentField.Append(ch);
            }
        }

        if (currentField.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentField.ToString());
            if (currentRow.Count > 1 || !string.IsNullOrWhiteSpace(currentRow[0]))
            {
                records.Add(currentRow);
            }
        }

        return records;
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
