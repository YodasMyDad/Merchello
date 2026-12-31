using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Localization.Services;

public class CatalogLocalizationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    LocalizationTranslationFactory translationFactory,
    ICacheService cacheService,
    ILanguageService? languageService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ICatalogLocalizationService
{
    private static readonly TimeSpan TranslationCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly string[] TranslationCacheTags = [Constants.CacheTags.Translations];

    private sealed record CachedLookup<T>(T? Value);
    private sealed record SlugTranslationCandidate(Guid ProductRootId, string Culture);
    private sealed record RootUrlTranslationRow(string Culture, string RootUrl);
    public async Task<LanguagesOverviewDto> GetConfiguredLanguagesAsync(CancellationToken ct = default)
    {
        if (languageService != null)
        {
            var languages = (await languageService.GetAllAsync()).ToList();
            if (languages.Count > 0)
            {
                var mapped = languages
                    .OrderByDescending(l => l.IsDefault)
                    .ThenBy(l => l.IsoCode, StringComparer.OrdinalIgnoreCase)
                    .Select(l => new ConfiguredLanguageDto
                    {
                        IsoCode = l.IsoCode,
                        CultureName = l.CultureName,
                        IsDefault = l.IsDefault
                    })
                    .ToList();

                return new LanguagesOverviewDto
                {
                    IsMultiLanguage = mapped.Count > 1,
                    DefaultCulture = mapped.FirstOrDefault(l => l.IsDefault)?.IsoCode ?? mapped[0].IsoCode,
                    Languages = mapped
                };
            }
        }

        return new LanguagesOverviewDto
        {
            IsMultiLanguage = false,
            DefaultCulture = "en-US",
            Languages =
            [
                new ConfiguredLanguageDto
                {
                    IsoCode = "en-US",
                    CultureName = "English (United States)",
                    IsDefault = true
                }
            ]
        };
    }

    public async Task<ProductRootTranslationDto?> GetProductRootTranslationAsync(
        Guid productRootId,
        string culture,
        CancellationToken ct = default)
    {
        var normalizedCulture = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (productRootId == Guid.Empty || string.IsNullOrWhiteSpace(normalizedCulture))
        {
            return null;
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, ct))
        {
            return null;
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}product:{productRootId:N}:{normalizedCulture}";
        var dto = await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var loaded = await scope.ExecuteWithContextAsync(async db =>
                {
                    var resolvedCulture = normalizedCulture;
                    var root = await db.ProductRootTranslations
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.ProductRootId == productRootId && t.Culture == normalizedCulture, token);

                    if (root == null)
                    {
                        var neutral = normalizedCulture.Split('-')[0];
                        if (!string.IsNullOrWhiteSpace(neutral))
                        {
                            var neutralPrefix = neutral + "-";
                            root = await db.ProductRootTranslations
                                .AsNoTracking()
                                .Where(t => t.ProductRootId == productRootId &&
                                            (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                                .OrderByDescending(t => t.Culture == neutral)
                                .ThenBy(t => t.Culture)
                                .FirstOrDefaultAsync(token);
                            if (root != null)
                            {
                                resolvedCulture = root.Culture;
                            }
                        }
                    }

                    var options = await db.ProductOptionTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId && t.Culture == resolvedCulture)
                        .ToListAsync(token);

                    var values = await db.ProductOptionValueTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId && t.Culture == resolvedCulture)
                        .ToListAsync(token);

                    if (root == null && options.Count == 0 && values.Count == 0)
                    {
                        var neutral = normalizedCulture.Split('-')[0];
                        if (!string.IsNullOrWhiteSpace(neutral))
                        {
                            var neutralPrefix = neutral + "-";
                            var candidateOptions = await db.ProductOptionTranslations
                                .AsNoTracking()
                                .Where(t => t.ProductRootId == productRootId &&
                                            (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                                .OrderByDescending(t => t.Culture == neutral)
                                .ThenBy(t => t.Culture)
                                .ToListAsync(token);

                            var candidateValues = await db.ProductOptionValueTranslations
                                .AsNoTracking()
                                .Where(t => t.ProductRootId == productRootId &&
                                            (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                                .OrderByDescending(t => t.Culture == neutral)
                                .ThenBy(t => t.Culture)
                                .ToListAsync(token);

                            var winningCulture = candidateOptions.Select(o => o.Culture)
                                .Concat(candidateValues.Select(v => v.Culture))
                                .Distinct(StringComparer.Ordinal)
                                .OrderByDescending(c => string.Equals(c, neutral, StringComparison.Ordinal))
                                .ThenBy(c => c, StringComparer.Ordinal)
                                .FirstOrDefault();

                            if (!string.IsNullOrWhiteSpace(winningCulture))
                            {
                                resolvedCulture = winningCulture;
                                options = candidateOptions.Where(o => string.Equals(o.Culture, winningCulture, StringComparison.Ordinal)).ToList();
                                values = candidateValues.Where(v => string.Equals(v.Culture, winningCulture, StringComparison.Ordinal)).ToList();
                            }
                        }
                    }

                    if (root == null && options.Count == 0 && values.Count == 0)
                    {
                        return null;
                    }

                    return new ProductRootTranslationDto
                    {
                        ProductRootId = productRootId,
                        Culture = resolvedCulture,
                        RootName = root?.RootName,
                        RootUrl = root?.RootUrl,
                        PageTitle = root?.PageTitle,
                        MetaDescription = root?.MetaDescription,
                        Description = root?.Description,
                        ElementPropertyDataJson = root?.ElementPropertyDataJson,
                        OptionTranslations = options.Select(o => new OptionTranslationItemDto
                        {
                            ProductOptionId = o.ProductOptionId,
                            Name = o.Name
                        }).ToList(),
                        OptionValueTranslations = values.Select(v => new OptionValueTranslationItemDto
                        {
                            ProductOptionValueId = v.ProductOptionValueId,
                            Name = v.Name,
                            FullName = v.FullName
                        }).ToList()
                    };
                });
                scope.Complete();
                return loaded;
            },
            ct);

        return dto == null ? null : CloneProductRootTranslationDto(dto);
    }

    public async Task<List<string>> GetTranslatedCulturesForProductRootAsync(
        Guid productRootId,
        CancellationToken ct = default)
    {
        if (productRootId == Guid.Empty)
        {
            return [];
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, ct))
        {
            return [];
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}product-cultures:{productRootId:N}";
        var cultures = await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var rows = await scope.ExecuteWithContextAsync(async db =>
                    await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId)
                        .Select(t => t.Culture)
                        .Distinct()
                        .OrderBy(c => c)
                        .ToListAsync(token));
                scope.Complete();
                return rows;
            },
            ct);

        return cultures == null ? [] : [.. cultures];
    }

    public async Task<CrudResult<ProductRootTranslationDto>> SaveProductRootTranslationAsync(
        ProductRootTranslationDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ProductRootTranslationDto>();
        var culture = LocalizationTranslationFactory.NormalizeCulture(dto.Culture);
        if (dto.ProductRootId == Guid.Empty || string.IsNullOrWhiteSpace(culture))
        {
            result.AddErrorMessage("ProductRootId and Culture are required.");
            return result;
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(dto.ProductRootId, ct))
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        string? previousLocalizedRootUrl = null;
        string? currentLocalizedRootUrl = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var rootInfo = await db.RootProducts
                    .AsNoTracking()
                    .Where(p => p.Id == dto.ProductRootId)
                    .Select(p => new { p.Id, p.ProductOptions })
                    .FirstOrDefaultAsync(ct);
                if (rootInfo == null)
                {
                    result.AddErrorMessage("Product not found.");
                    return false;
                }

                var validOptionIds = (rootInfo.ProductOptions ?? [])
                    .Select(o => o.Id)
                    .ToHashSet();
                var validOptionValueIds = (rootInfo.ProductOptions ?? [])
                    .SelectMany(o => o.ProductOptionValues ?? [])
                    .Select(v => v.Id)
                    .ToHashSet();

                if (dto.OptionTranslations != null)
                {
                    var invalidOption = dto.OptionTranslations.FirstOrDefault(o =>
                        o.ProductOptionId != Guid.Empty && !validOptionIds.Contains(o.ProductOptionId));
                    if (invalidOption != null)
                    {
                        result.AddErrorMessage("One or more product options do not belong to this product.");
                        return false;
                    }
                }

                if (dto.OptionValueTranslations != null)
                {
                    var invalidValue = dto.OptionValueTranslations.FirstOrDefault(v =>
                        v.ProductOptionValueId != Guid.Empty && !validOptionValueIds.Contains(v.ProductOptionValueId));
                    if (invalidValue != null)
                    {
                        result.AddErrorMessage("One or more product option values do not belong to this product.");
                        return false;
                    }
                }

                var existing = await db.ProductRootTranslations
                    .FirstOrDefaultAsync(t => t.ProductRootId == dto.ProductRootId && t.Culture == culture, ct);

                previousLocalizedRootUrl = existing?.RootUrl;
                (currentLocalizedRootUrl, var urlProblem) = await ProductPageUrl.ResolveTranslatedAsync(
                    db, dto.RootUrl, culture, dto.ProductRootId, previousLocalizedRootUrl, ct);
                if (urlProblem.Length > 0)
                {
                    result.AddErrorMessage(urlProblem);
                    return false;
                }

                if (existing == null)
                {
                    existing = translationFactory.CreateProductRootTranslation(dto.ProductRootId, culture);
                    db.ProductRootTranslations.Add(existing);
                }

                existing.RootName = NullIfWhiteSpace(dto.RootName);
                existing.RootUrl = currentLocalizedRootUrl;
                existing.PageTitle = NullIfWhiteSpace(dto.PageTitle);
                existing.MetaDescription = NullIfWhiteSpace(dto.MetaDescription);
                existing.Description = dto.Description;
                existing.ElementPropertyDataJson = dto.ElementPropertyDataJson;
                existing.DateUpdatedUtc = DateTime.UtcNow;

                // Replace option translations for this product + culture (validated against product ownership & deduplicated)
                if (dto.OptionTranslations != null)
                {
                    var existingOptions = await db.ProductOptionTranslations
                        .Where(o => o.ProductRootId == dto.ProductRootId && o.Culture == culture)
                        .ToListAsync(ct);
                    if (existingOptions.Count > 0)
                    {
                        db.ProductOptionTranslations.RemoveRange(existingOptions);
                    }

                    foreach (var opt in dto.OptionTranslations
                        .Where(o => o.ProductOptionId != Guid.Empty && !string.IsNullOrWhiteSpace(o.Name))
                        .GroupBy(o => o.ProductOptionId)
                        .Select(g => g.Last()))
                    {
                        db.ProductOptionTranslations.Add(translationFactory.CreateProductOptionTranslation(
                            dto.ProductRootId, opt.ProductOptionId, culture, opt.Name!.Trim()));
                    }
                }

                if (dto.OptionValueTranslations != null)
                {
                    var existingValues = await db.ProductOptionValueTranslations
                        .Where(v => v.ProductRootId == dto.ProductRootId && v.Culture == culture)
                        .ToListAsync(ct);
                    if (existingValues.Count > 0)
                    {
                        db.ProductOptionValueTranslations.RemoveRange(existingValues);
                    }

                    foreach (var val in dto.OptionValueTranslations
                        .Where(v => v.ProductOptionValueId != Guid.Empty && (!string.IsNullOrWhiteSpace(v.Name) || !string.IsNullOrWhiteSpace(v.FullName)))
                        .GroupBy(v => v.ProductOptionValueId)
                        .Select(g => g.Last()))
                    {
                        db.ProductOptionValueTranslations.Add(translationFactory.CreateProductOptionValueTranslation(
                            dto.ProductRootId,
                            val.ProductOptionValueId,
                            culture,
                            NullIfWhiteSpace(val.Name),
                            NullIfWhiteSpace(val.FullName)));
                    }
                }

                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Translations, ct);

        if (notificationPublisher != null)
        {
            ProductRoot? savedRoot;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                savedRoot = await readScope.ExecuteWithContextAsync(async db =>
                    await db.RootProducts
                        .AsNoTracking()
                        .Include(pr => pr.Products)
                        .FirstOrDefaultAsync(pr => pr.Id == dto.ProductRootId, ct));
                readScope.Complete();
            }

            if (savedRoot != null)
            {
                var savedNotification = new ProductSavedNotification(savedRoot);
                if (!string.IsNullOrWhiteSpace(previousLocalizedRootUrl) &&
                    !string.IsNullOrWhiteSpace(currentLocalizedRootUrl) &&
                    !string.Equals(previousLocalizedRootUrl, currentLocalizedRootUrl, StringComparison.OrdinalIgnoreCase))
                {
                    savedNotification.State[Constants.NotificationStateKeys.LocalizedCulture] = culture;
                    savedNotification.State[Constants.NotificationStateKeys.PreviousLocalizedRootUrl] = previousLocalizedRootUrl;
                    savedNotification.State[Constants.NotificationStateKeys.CurrentLocalizedRootUrl] = currentLocalizedRootUrl;
                }

                await notificationPublisher.PublishAsync(savedNotification, ct);
            }
        }

        result.ResultObject = await GetProductRootTranslationAsync(dto.ProductRootId, culture, ct) ?? dto;
        return result;
    }

    public async Task<Guid?> ResolveProductRootIdByLocalizedUrlAsync(
        string? culture,
        string rootUrl,
        CancellationToken ct = default)
    {
        var normalizedSlug = NormalizeSlug(rootUrl);
        if (string.IsNullOrWhiteSpace(normalizedSlug))
        {
            return null;
        }

        var normalizedCulture = LocalizationTranslationFactory.NormalizeCulture(culture ?? string.Empty);
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            return null;
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}url-slug:{normalizedSlug}";
        var candidates = await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var rows = await scope.ExecuteWithContextAsync(async db =>
                    await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => t.RootUrl == normalizedSlug)
                        .OrderBy(t => t.Culture)
                        .ThenBy(t => t.ProductRootId)
                        .Select(t => new SlugTranslationCandidate(t.ProductRootId, t.Culture))
                        .ToListAsync(token));
                scope.Complete();
                return rows;
            },
            ct);

        if (candidates == null || candidates.Count == 0)
        {
            return null;
        }

        var scopedCandidates = allowedProductRootIds != null
            ? candidates.Where(c => allowedProductRootIds.Contains(c.ProductRootId)).ToList()
            : candidates;

        if (scopedCandidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(normalizedCulture))
        {
            var exact = scopedCandidates.FirstOrDefault(t => string.Equals(t.Culture, normalizedCulture, StringComparison.Ordinal));
            if (exact != null)
            {
                return exact.ProductRootId;
            }

            // Match neutral culture prefix deterministically (exact neutral wins over regional dialects)
            var prefix = normalizedCulture.Split('-')[0];
            if (!string.IsNullOrWhiteSpace(prefix))
            {
                var neutralPrefix = prefix + "-";
                var neutral = scopedCandidates
                    .Where(t => string.Equals(t.Culture, prefix, StringComparison.Ordinal) ||
                                t.Culture.StartsWith(neutralPrefix, StringComparison.Ordinal))
                    .OrderByDescending(t => string.Equals(t.Culture, prefix, StringComparison.Ordinal))
                    .ThenBy(t => t.Culture, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (neutral != null)
                {
                    return neutral.ProductRootId;
                }
            }
        }

        return scopedCandidates[0].ProductRootId;
    }

    public async Task<List<ProductAlternateUrl>> GetAlternateUrlsForProductRootAsync(
        Guid productRootId,
        string? defaultRootUrl,
        CancellationToken ct = default)
    {
        var alternates = new List<ProductAlternateUrl>();
        if (productRootId != Guid.Empty && !await IsProductRootAllowedInActiveStoreAsync(productRootId, ct))
        {
            return alternates;
        }

        var overview = await GetConfiguredLanguagesAsync(ct);

        if (!string.IsNullOrWhiteSpace(defaultRootUrl))
        {
            alternates.Add(new ProductAlternateUrl(
                overview.DefaultCulture,
                $"/{defaultRootUrl.Trim('/')}"));
        }

        if (productRootId == Guid.Empty)
        {
            return alternates;
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}product-urls:{productRootId:N}";
        var rows = await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var loaded = await scope.ExecuteWithContextAsync(async db =>
                    await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId && t.RootUrl != null && t.RootUrl != "")
                        .OrderBy(t => t.Culture)
                        .Select(t => new RootUrlTranslationRow(t.Culture, t.RootUrl!))
                        .ToListAsync(token));
                scope.Complete();
                return loaded;
            },
            ct) ?? [];

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.RootUrl))
            {
                continue;
            }

            var langPrefix = row.Culture.Split('-')[0].ToLowerInvariant();
            var url = string.Equals(row.Culture, overview.DefaultCulture, StringComparison.OrdinalIgnoreCase)
                ? $"/{row.RootUrl.Trim('/')}"
                : $"/{langPrefix}/{row.RootUrl.Trim('/')}";

            if (!alternates.Any(a => string.Equals(a.Culture, row.Culture, StringComparison.OrdinalIgnoreCase)))
            {
                alternates.Add(new ProductAlternateUrl(row.Culture, url));
            }
        }

        // Single-language sites should not emit lone hreflang noise; multi-language sites include x-default.
        if (alternates.Count <= 1)
        {
            return [];
        }

        if (!alternates.Any(a => string.Equals(a.Culture, "x-default", StringComparison.OrdinalIgnoreCase)))
        {
            alternates.Add(new ProductAlternateUrl("x-default", alternates[0].Url));
        }

        return alternates;
    }

    public async Task<SimpleEntityTranslationDto?> GetCollectionTranslationAsync(Guid collectionId, string culture, CancellationToken ct = default)
    {
        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (collectionId == Guid.Empty || string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}collection:{collectionId:N}:{normalized}";
        return await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var row = await scope.ExecuteWithContextAsync(async db =>
                {
                    var exact = await db.ProductCollectionTranslations
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.ProductCollectionId == collectionId && t.Culture == normalized, token);
                    if (exact != null)
                    {
                        return exact;
                    }

                    var neutral = normalized.Split('-')[0];
                    if (string.IsNullOrWhiteSpace(neutral))
                    {
                        return null;
                    }

                    var neutralPrefix = neutral + "-";
                    return await db.ProductCollectionTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductCollectionId == collectionId &&
                                    (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                        .OrderByDescending(t => t.Culture == neutral)
                        .ThenBy(t => t.Culture)
                        .FirstOrDefaultAsync(token);
                });
                scope.Complete();
                return row == null ? null : new SimpleEntityTranslationDto { EntityId = row.ProductCollectionId, Culture = row.Culture, Name = row.Name };
            },
            ct);
    }

    public async Task<Dictionary<Guid, SimpleEntityTranslationDto>> GetCollectionTranslationsAsync(
        IEnumerable<Guid> collectionIds,
        string culture,
        CancellationToken ct = default)
    {
        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return [];
        }

        var ids = collectionIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        async Task<Dictionary<Guid, SimpleEntityTranslationDto>?> LoadBatchAsync(CancellationToken token)
        {
            var neutral = normalized.Split('-')[0];
            var neutralPrefix = neutral + "-";
            var map = new Dictionary<Guid, SimpleEntityTranslationDto>(ids.Count);

            using var scope = efCoreScopeProvider.CreateScope();
            var rows = await scope.ExecuteWithContextAsync(async db =>
            {
                var all = new List<ProductCollectionTranslation>();
                foreach (var chunk in ids.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.ProductCollectionTranslations
                        .AsNoTracking()
                        .Where(t => chunkIds.Contains(t.ProductCollectionId) &&
                                    (t.Culture == normalized ||
                                     t.Culture == neutral ||
                                     t.Culture.StartsWith(neutralPrefix)))
                        .ToListAsync(token);
                    all.AddRange(batch);
                }

                return all;
            });
            scope.Complete();

            foreach (var group in rows.GroupBy(t => t.ProductCollectionId))
            {
                var winner = group.FirstOrDefault(t => string.Equals(t.Culture, normalized, StringComparison.Ordinal))
                    ?? group
                        .OrderByDescending(t => string.Equals(t.Culture, neutral, StringComparison.Ordinal))
                        .ThenBy(t => t.Culture, StringComparer.Ordinal)
                        .First();

                map[group.Key] = new SimpleEntityTranslationDto
                {
                    EntityId = winner.ProductCollectionId,
                    Culture = winner.Culture,
                    Name = winner.Name
                };
            }

            return map;
        }

        if (ids.Count <= 32)
        {
            var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}collections:{normalized}:{string.Join(",", ids.Select(id => id.ToString("N")))}";
            var cached = await GetOrLoadCachedAsync(cacheKey, LoadBatchAsync, ct);
            return cached == null ? [] : new Dictionary<Guid, SimpleEntityTranslationDto>(cached);
        }

        return await LoadBatchAsync(ct) ?? [];
    }

    public async Task<CrudResult<SimpleEntityTranslationDto>> SaveCollectionTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<SimpleEntityTranslationDto>();
        var culture = LocalizationTranslationFactory.NormalizeCulture(dto.Culture);
        if (dto.EntityId == Guid.Empty || string.IsNullOrWhiteSpace(culture))
        {
            result.AddErrorMessage("EntityId and Culture are required.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var exists = await db.ProductCollections
                    .AsNoTracking()
                    .AnyAsync(c => c.Id == dto.EntityId, ct);
                if (!exists)
                {
                    result.AddErrorMessage("Collection not found.");
                    return false;
                }

                var existing = await db.ProductCollectionTranslations
                    .FirstOrDefaultAsync(t => t.ProductCollectionId == dto.EntityId && t.Culture == culture, ct);
                if (existing == null)
                {
                    db.ProductCollectionTranslations.Add(translationFactory.CreateCollectionTranslation(dto.EntityId, culture, NullIfWhiteSpace(dto.Name)));
                }
                else
                {
                    existing.Name = NullIfWhiteSpace(dto.Name);
                    existing.DateUpdatedUtc = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Translations, ct);
        result.ResultObject = new SimpleEntityTranslationDto { EntityId = dto.EntityId, Culture = culture, Name = NullIfWhiteSpace(dto.Name) };
        return result;
    }

    public async Task<SimpleEntityTranslationDto?> GetFilterTranslationAsync(Guid filterId, string culture, CancellationToken ct = default)
    {
        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (filterId == Guid.Empty || string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}filter:{filterId:N}:{normalized}";
        return await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var row = await scope.ExecuteWithContextAsync(async db =>
                {
                    var exact = await db.ProductFilterTranslations
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.ProductFilterId == filterId && t.Culture == normalized, token);
                    if (exact != null)
                    {
                        return exact;
                    }

                    var neutral = normalized.Split('-')[0];
                    if (string.IsNullOrWhiteSpace(neutral))
                    {
                        return null;
                    }

                    var neutralPrefix = neutral + "-";
                    return await db.ProductFilterTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductFilterId == filterId &&
                                    (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                        .OrderByDescending(t => t.Culture == neutral)
                        .ThenBy(t => t.Culture)
                        .FirstOrDefaultAsync(token);
                });
                scope.Complete();
                return row == null ? null : new SimpleEntityTranslationDto { EntityId = row.ProductFilterId, Culture = row.Culture, Name = row.Name };
            },
            ct);
    }

    public async Task<CrudResult<SimpleEntityTranslationDto>> SaveFilterTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<SimpleEntityTranslationDto>();
        var culture = LocalizationTranslationFactory.NormalizeCulture(dto.Culture);
        if (dto.EntityId == Guid.Empty || string.IsNullOrWhiteSpace(culture))
        {
            result.AddErrorMessage("EntityId and Culture are required.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var exists = await db.ProductFilters
                    .AsNoTracking()
                    .AnyAsync(f => f.Id == dto.EntityId, ct);
                if (!exists)
                {
                    result.AddErrorMessage("Filter not found.");
                    return false;
                }

                var existing = await db.ProductFilterTranslations
                    .FirstOrDefaultAsync(t => t.ProductFilterId == dto.EntityId && t.Culture == culture, ct);
                if (existing == null)
                {
                    db.ProductFilterTranslations.Add(translationFactory.CreateFilterTranslation(dto.EntityId, culture, NullIfWhiteSpace(dto.Name)));
                }
                else
                {
                    existing.Name = NullIfWhiteSpace(dto.Name);
                    existing.DateUpdatedUtc = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Translations, ct);
        result.ResultObject = new SimpleEntityTranslationDto { EntityId = dto.EntityId, Culture = culture, Name = NullIfWhiteSpace(dto.Name) };
        return result;
    }

    public async Task<SimpleEntityTranslationDto?> GetShippingOptionTranslationAsync(Guid shippingOptionId, string culture, CancellationToken ct = default)
    {
        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (shippingOptionId == Guid.Empty || string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return null;
        }

        if (allowedWarehouseIds != null)
        {
            using var checkScope = efCoreScopeProvider.CreateScope();
            var warehouseId = await checkScope.ExecuteWithContextAsync(async db =>
                await db.ShippingOptions
                    .AsNoTracking()
                    .Where(so => so.Id == shippingOptionId)
                    .Select(so => (Guid?)so.WarehouseId)
                    .FirstOrDefaultAsync(ct));
            checkScope.Complete();

            if (!warehouseId.HasValue || !allowedWarehouseIds.Contains(warehouseId.Value))
            {
                return null;
            }
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}shipping-option:{shippingOptionId:N}:{normalized}";
        return await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var row = await scope.ExecuteWithContextAsync(async db =>
                {
                    var exact = await db.ShippingOptionTranslations
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.ShippingOptionId == shippingOptionId && t.Culture == normalized, token);
                    if (exact != null)
                    {
                        return exact;
                    }

                    var neutral = normalized.Split('-')[0];
                    if (string.IsNullOrWhiteSpace(neutral))
                    {
                        return null;
                    }

                    var neutralPrefix = neutral + "-";
                    return await db.ShippingOptionTranslations
                        .AsNoTracking()
                        .Where(t => t.ShippingOptionId == shippingOptionId &&
                                    (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                        .OrderByDescending(t => t.Culture == neutral)
                        .ThenBy(t => t.Culture)
                        .FirstOrDefaultAsync(token);
                });
                scope.Complete();
                return row == null ? null : new SimpleEntityTranslationDto { EntityId = row.ShippingOptionId, Culture = row.Culture, Name = row.Name };
            },
            ct);
    }

    public async Task<CrudResult<SimpleEntityTranslationDto>> SaveShippingOptionTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<SimpleEntityTranslationDto>();
        var culture = LocalizationTranslationFactory.NormalizeCulture(dto.Culture);
        if (dto.EntityId == Guid.Empty || string.IsNullOrWhiteSpace(culture))
        {
            result.AddErrorMessage("EntityId and Culture are required.");
            return result;
        }

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        if (allowedWarehouseIds is { Count: 0 })
        {
            result.AddErrorMessage("Shipping option not found.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var warehouseId = await db.ShippingOptions
                    .AsNoTracking()
                    .Where(so => so.Id == dto.EntityId)
                    .Select(so => (Guid?)so.WarehouseId)
                    .FirstOrDefaultAsync(ct);
                if (!warehouseId.HasValue || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(warehouseId.Value)))
                {
                    result.AddErrorMessage("Shipping option not found.");
                    return false;
                }

                var existing = await db.ShippingOptionTranslations
                    .FirstOrDefaultAsync(t => t.ShippingOptionId == dto.EntityId && t.Culture == culture, ct);
                if (existing == null)
                {
                    db.ShippingOptionTranslations.Add(translationFactory.CreateShippingOptionTranslation(dto.EntityId, culture, NullIfWhiteSpace(dto.Name)));
                }
                else
                {
                    existing.Name = NullIfWhiteSpace(dto.Name);
                    existing.DateUpdatedUtc = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Translations, ct);
        result.ResultObject = new SimpleEntityTranslationDto { EntityId = dto.EntityId, Culture = culture, Name = NullIfWhiteSpace(dto.Name) };
        return result;
    }

    public async Task<EmailConfigurationTranslationDto?> GetEmailTranslationAsync(Guid emailConfigurationId, string? culture, CancellationToken ct = default)
    {
        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture ?? string.Empty);
        if (emailConfigurationId == Guid.Empty || string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (storeContext != null)
        {
            using var checkScope = efCoreScopeProvider.CreateScope();
            var emailInScope = await checkScope.ExecuteWithContextAsync(async db =>
                await db.EmailConfigurations
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, e => e.StoreId)
                    .AnyAsync(e => e.Id == emailConfigurationId, ct));
            checkScope.Complete();

            if (!emailInScope)
            {
                return null;
            }
        }

        var cacheKey = $"{Constants.CacheKeys.TranslationsPrefix}email:{emailConfigurationId:N}:{normalized}";
        return await GetOrLoadCachedAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var row = await scope.ExecuteWithContextAsync(async db =>
                {
                    var exact = await db.EmailConfigurationTranslations
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.EmailConfigurationId == emailConfigurationId && t.Culture == normalized, token);
                    if (exact != null)
                    {
                        return exact;
                    }

                    var neutral = normalized.Split('-')[0];
                    if (!string.IsNullOrWhiteSpace(neutral))
                    {
                        var neutralPrefix = neutral + "-";
                        return await db.EmailConfigurationTranslations
                            .AsNoTracking()
                            .Where(t => t.EmailConfigurationId == emailConfigurationId &&
                                        (t.Culture == neutral || t.Culture.StartsWith(neutralPrefix)))
                            .OrderByDescending(t => t.Culture == neutral)
                            .ThenBy(t => t.Culture)
                            .FirstOrDefaultAsync(token);
                    }

                    return null;
                });
                scope.Complete();

                return row == null
                    ? null
                    : new EmailConfigurationTranslationDto
                    {
                        EmailConfigurationId = row.EmailConfigurationId,
                        Culture = row.Culture,
                        SubjectExpression = row.SubjectExpression,
                        TemplatePath = row.TemplatePath,
                        BodyTemplate = row.BodyTemplate
                    };
            },
            ct);
    }

    public async Task<CrudResult<EmailConfigurationTranslationDto>> SaveEmailTranslationAsync(EmailConfigurationTranslationDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<EmailConfigurationTranslationDto>();
        var culture = LocalizationTranslationFactory.NormalizeCulture(dto.Culture);
        if (dto.EmailConfigurationId == Guid.Empty || string.IsNullOrWhiteSpace(culture))
        {
            result.AddErrorMessage("EmailConfigurationId and Culture are required.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                IQueryable<Email.Models.EmailConfiguration> emailQuery = db.EmailConfigurations.AsNoTracking();
                if (storeContext != null)
                {
                    emailQuery = emailQuery.ApplyStoreScope(storeContext, e => e.StoreId);
                }

                var emailExists = await emailQuery.AnyAsync(e => e.Id == dto.EmailConfigurationId, ct);
                if (!emailExists)
                {
                    result.AddErrorMessage("Email configuration not found.");
                    return false;
                }

                var existing = await db.EmailConfigurationTranslations
                    .FirstOrDefaultAsync(t => t.EmailConfigurationId == dto.EmailConfigurationId && t.Culture == culture, ct);
                if (existing == null)
                {
                    existing = translationFactory.CreateEmailTranslation(dto.EmailConfigurationId, culture);
                    db.EmailConfigurationTranslations.Add(existing);
                }

                existing.SubjectExpression = NullIfWhiteSpace(dto.SubjectExpression);
                existing.TemplatePath = NullIfWhiteSpace(dto.TemplatePath);
                existing.BodyTemplate = dto.BodyTemplate;
                existing.DateUpdatedUtc = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Translations, ct);
        result.ResultObject = new EmailConfigurationTranslationDto
        {
            EmailConfigurationId = dto.EmailConfigurationId,
            Culture = culture,
            SubjectExpression = NullIfWhiteSpace(dto.SubjectExpression),
            TemplatePath = NullIfWhiteSpace(dto.TemplatePath),
            BodyTemplate = dto.BodyTemplate
        };
        return result;
    }

    private async Task<T?> GetOrLoadCachedAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T?>> loader,
        CancellationToken ct)
    {
        var cached = await cacheService.GetOrCreateAsync(
            cacheKey,
            async token => new CachedLookup<T>(await loader(token)),
            ttl: TranslationCacheTtl,
            tags: TranslationCacheTags,
            cancellationToken: ct);

        if (cached != null)
        {
            return cached.Value;
        }

        // Fallback when a loose test mock ICacheService returns default(null) without invoking the factory
        return await loader(ct);
    }

    private static ProductRootTranslationDto CloneProductRootTranslationDto(ProductRootTranslationDto source) =>
        new()
        {
            ProductRootId = source.ProductRootId,
            Culture = source.Culture,
            RootName = source.RootName,
            RootUrl = source.RootUrl,
            PageTitle = source.PageTitle,
            MetaDescription = source.MetaDescription,
            Description = source.Description,
            ElementPropertyDataJson = source.ElementPropertyDataJson,
            OptionTranslations = source.OptionTranslations
                .Select(o => new OptionTranslationItemDto { ProductOptionId = o.ProductOptionId, Name = o.Name })
                .ToList(),
            OptionValueTranslations = source.OptionValueTranslations
                .Select(v => new OptionValueTranslationItemDto { ProductOptionValueId = v.ProductOptionValueId, Name = v.Name, FullName = v.FullName })
                .ToList()
        };

    private async Task<bool> IsProductRootAllowedInActiveStoreAsync(Guid productRootId, CancellationToken ct)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        return allowedProductRootIds == null || allowedProductRootIds.Contains(productRootId);
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeSlug(string? slug) =>
        string.IsNullOrWhiteSpace(slug) ? null : slug.Trim().Trim('/').ToLowerInvariant();
}
