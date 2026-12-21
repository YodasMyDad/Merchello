using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductFeedFactory productFeedFactory,
    SlugHelper slugHelper,
    IGoogleProductFeedGenerator productFeedGenerator,
    IGooglePromotionFeedGenerator promotionFeedGenerator,
    IProductFeedResolverRegistry resolverRegistry,
    ICacheService cacheService,
    ILogger<ProductFeedService> logger,
    IOpenAiProductFeedGenerator? openAiProductFeedGenerator = null,
    IOptions<ProductFeedSettings>? productFeedSettings = null,
    IHostEnvironment? hostEnvironment = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ISocialProductFeedGenerator? socialProductFeedGenerator = null) : IProductFeedService
{
    private const string FeedCacheTagPrefix = "merchello:product-feeds:";
    private const string FeedCacheKeyPrefix = "merchello:product-feeds:";
    private const string AutoDiscountMerchantIdsCacheKey = "merchello:product-feeds:auto-discount-merchant-ids";
    private const string AutoDiscountMerchantIdsCacheTag = "merchello:product-feeds:auto-discount-merchant-ids";
    private static readonly TimeSpan AutoDiscountMerchantIdsCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxGenerationErrorLength = 4000;
    private const int FeedSlugMaxLength = 200;
    private const int FeedSlugPrefixLength = 8;
    private const int FeedSlugCreateMaxAttempts = 10;
    private const long MaxInlineDbFallbackBytes = 1024 * 1024; // 1 MB cap for inline DB fallback snapshots

    private static readonly TimeSpan SupersededArtifactRetention = TimeSpan.FromMinutes(5);
    private static readonly char[] SlugPrefixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> FeedRebuildLocks = new();

    private string? _feedArtifactDirectoryOverride;

    internal string FeedArtifactDirectory
    {
        get => _feedArtifactDirectoryOverride ?? ResolveConfiguredArtifactDirectory();
        set => _feedArtifactDirectoryOverride = value;
    }

    private string ResolveConfiguredArtifactDirectory()
    {
        var configured = productFeedSettings?.Value.ArtifactStoragePath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathRooted(configured))
            {
                return configured;
            }

            if (!string.IsNullOrWhiteSpace(hostEnvironment?.ContentRootPath))
            {
                return Path.Combine(hostEnvironment.ContentRootPath, configured);
            }
        }

        return Path.Combine(Path.GetTempPath(), "merchello", "product-feeds");
    }

    public async Task<List<ProductFeedListItemDto>> GetFeedsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var feeds = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Set<ProductFeed>()
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId);

            return await query
                .OrderBy(x => x.Name)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.Slug,
                    x.IsEnabled,
                    x.Channel,
                    x.Format,
                    x.CountryCode,
                    x.CurrencyCode,
                    x.LanguageCode,
                    x.IncludeTaxInPrice,
                    x.LastGeneratedUtc,
                    HasDbProductSnapshot = x.LastSuccessfulProductFeedXml != null && x.LastSuccessfulProductFeedXml != "",
                    HasDbPromotionsSnapshot = x.LastSuccessfulPromotionsFeedXml != null && x.LastSuccessfulPromotionsFeedXml != "",
                    x.LastGenerationError
                })
                .ToListAsync(cancellationToken);
        });
        scope.Complete();

        return feeds.Select(feed =>
        {
            var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
            var format = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
            var channelDesc = ProductFeedChannelCatalog.GetChannel(channel);
            var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(channel, format);
            var hasProductSnapshot = feed.HasDbProductSnapshot ||
                                     FindLatestArtifactFile(feed.Id, "products", formatDesc.Extension) != null;
            var hasPromotionsSnapshot = channelDesc?.SupportsPromotions == true &&
                                        (feed.HasDbPromotionsSnapshot || FindLatestArtifactFile(feed.Id, "promotions", "xml") != null);

            return new ProductFeedListItemDto
            {
                Id = feed.Id,
                Name = feed.Name,
                Slug = feed.Slug,
                IsEnabled = feed.IsEnabled,
                Channel = channel,
                ChannelLabel = channelDesc?.DisplayName ?? channel,
                Format = format,
                FormatLabel = formatDesc.DisplayName,
                SupportsPromotions = channelDesc?.SupportsPromotions ?? false,
                EndpointPath = ProductFeedChannelCatalog.BuildEndpointPath(feed.Slug, channel, format),
                CountryCode = feed.CountryCode,
                CurrencyCode = feed.CurrencyCode,
                LanguageCode = feed.LanguageCode,
                IncludeTaxInPrice = ResolveIncludeTaxInPrice(feed.CountryCode, feed.IncludeTaxInPrice),
                LastGeneratedUtc = feed.LastGeneratedUtc,
                HasProductSnapshot = hasProductSnapshot,
                HasPromotionsSnapshot = hasPromotionsSnapshot,
                LastGenerationError = feed.LastGenerationError
            };
        }).ToList();
    }

    public async Task<ProductFeedDetailDto?> GetFeedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var feed = await scope.ExecuteWithContextAsync(async db =>
            await db.Set<ProductFeed>()
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == id, cancellationToken));
        scope.Complete();

        return feed == null ? null : MapToDetailDto(feed);
    }

    public async Task<CrudResult<ProductFeedDetailDto>> CreateFeedAsync(CreateProductFeedDto request, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFeedDetailDto>();

        var channel = ProductFeedChannelCatalog.NormalizeChannel(request.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(channel, request.Format);

        if (!ValidateFeedRequest(request.Name, channel, format, request.CountryCode, request.CurrencyCode, request.LanguageCode, request.Options, result))
        {
            return result;
        }

        var baseSlug = BuildSlug(request.Slug, request.Name);
        if (string.IsNullOrWhiteSpace(baseSlug))
        {
            result.AddErrorMessage("Feed slug could not be generated.");
            return result;
        }

        var allowArbitraryOpenAi = request.Options?.OpenAi?.AllowCustomAttributes ?? true;
        var normalizedCustomFields = NormalizeAndValidateCustomFields(channel, request.CustomFields ?? [], allowArbitraryOpenAi, result);
        if (!result.Success)
        {
            return result;
        }

        var mappedOptions = MapOptions(request.Options, channel);

        ProductFeed? created;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            created = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var slug = await BuildCreateSlugAsync(db, baseSlug, cancellationToken);
                if (string.IsNullOrWhiteSpace(slug))
                {
                    result.AddErrorMessage("Feed slug could not be generated.");
                    return (ProductFeed?)null;
                }

                var entity = productFeedFactory.Create(
                    request.Name.Trim(),
                    slug,
                    request.CountryCode.Trim().ToUpperInvariant(),
                    request.CurrencyCode.Trim().ToUpperInvariant(),
                    request.LanguageCode.Trim().ToLowerInvariant(),
                    request.IncludeTaxInPrice ?? GetDefaultIncludeTaxInPrice(request.CountryCode),
                    channel,
                    format);

                entity.StoreId = storeContext?.GetStampStoreId();
                entity.IsEnabled = request.IsEnabled;
                entity.FilterConfigJson = JsonSerializer.Serialize(MapFilterConfig(request.FilterConfig), JsonOptions);
                entity.CustomLabelsJson = JsonSerializer.Serialize(MapCustomLabels(request.CustomLabels ?? []), JsonOptions);
                entity.CustomFieldsJson = JsonSerializer.Serialize(MapCustomFields(normalizedCustomFields), JsonOptions);
                entity.ManualPromotionsJson = JsonSerializer.Serialize(
                    channel == Constants.ProductFeedChannels.GoogleShopping ? MapManualPromotions(request.ManualPromotions ?? []) : [],
                    JsonOptions);
                entity.AutoDiscountConfigJson = JsonSerializer.Serialize(
                    channel == Constants.ProductFeedChannels.GoogleShopping ? MapAutoDiscountConfig(request.AutoDiscountConfig) : new ProductFeedAutoDiscountConfig(),
                    JsonOptions);
                entity.OptionsJson = JsonSerializer.Serialize(mappedOptions, JsonOptions);

                db.Set<ProductFeed>().Add(entity);
                await db.SaveChangesAsync(cancellationToken);
                return entity;
            });
            scope.Complete();
        }

        if (created == null)
        {
            return result;
        }

        await InvalidateAutoDiscountMerchantIdsCacheAsync(cancellationToken);

        result.ResultObject = MapToDetailDto(created);
        return result;
    }

    public async Task<CrudResult<ProductFeedDetailDto>> UpdateFeedAsync(Guid id, UpdateProductFeedDto request, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFeedDetailDto>();

        (string Channel, string Format)? existingChannelFormat;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var existing = await readScope.ExecuteWithContextAsync(async db =>
                await db.Set<ProductFeed>()
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .Where(x => x.Id == id)
                    .Select(x => new { x.Channel, x.Format })
                    .FirstOrDefaultAsync(cancellationToken));
            readScope.Complete();
            existingChannelFormat = existing == null ? null : (existing.Channel, existing.Format);
        }

        if (existingChannelFormat == null)
        {
            result.AddErrorMessage("Feed not found.");
            return result;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(
            string.IsNullOrWhiteSpace(request.Channel) ? existingChannelFormat.Value.Channel : request.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(
            channel,
            string.IsNullOrWhiteSpace(request.Format)
                ? (string.Equals(channel, existingChannelFormat.Value.Channel, StringComparison.OrdinalIgnoreCase)
                    ? existingChannelFormat.Value.Format
                    : null)
                : request.Format);

        if (!ValidateFeedRequest(request.Name, channel, format, request.CountryCode, request.CurrencyCode, request.LanguageCode, request.Options, result))
        {
            return result;
        }

        var allowArbitraryOpenAi = request.Options?.OpenAi?.AllowCustomAttributes ?? true;
        var normalizedCustomFields = NormalizeAndValidateCustomFields(channel, request.CustomFields ?? [], allowArbitraryOpenAi, result);
        if (!result.Success)
        {
            return result;
        }

        var mappedOptions = MapOptions(request.Options, channel);

        ProductFeed? updated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await db.Set<ProductFeed>()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (entity == null)
                {
                    result.AddErrorMessage("Feed not found.");
                    return (ProductFeed?)null;
                }

                var slug = string.IsNullOrWhiteSpace(request.Slug)
                    ? entity.Slug
                    : BuildSlug(request.Slug, request.Name);

                if (string.IsNullOrWhiteSpace(slug))
                {
                    result.AddErrorMessage("Feed slug could not be generated.");
                    return (ProductFeed?)null;
                }

                var slugInUse = await db.Set<ProductFeed>()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .AnyAsync(x => x.Slug == slug && x.Id != id, cancellationToken);
                if (slugInUse)
                {
                    result.AddErrorMessage($"A feed with slug '{slug}' already exists.");
                    return (ProductFeed?)null;
                }

                var formatOrChannelChanged =
                    !string.Equals(entity.Channel, channel, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(entity.Format, format, StringComparison.OrdinalIgnoreCase);

                entity.Name = request.Name.Trim();
                entity.Slug = slug;
                entity.IsEnabled = request.IsEnabled;
                entity.Channel = channel;
                entity.Format = format;
                entity.CountryCode = request.CountryCode.Trim().ToUpperInvariant();
                entity.CurrencyCode = request.CurrencyCode.Trim().ToUpperInvariant();
                entity.LanguageCode = request.LanguageCode.Trim().ToLowerInvariant();
                entity.IncludeTaxInPrice = request.IncludeTaxInPrice
                    ?? entity.IncludeTaxInPrice
                    ?? GetDefaultIncludeTaxInPrice(entity.CountryCode);
                entity.FilterConfigJson = JsonSerializer.Serialize(MapFilterConfig(request.FilterConfig), JsonOptions);
                entity.CustomLabelsJson = JsonSerializer.Serialize(MapCustomLabels(request.CustomLabels ?? []), JsonOptions);
                entity.CustomFieldsJson = JsonSerializer.Serialize(MapCustomFields(normalizedCustomFields), JsonOptions);
                entity.ManualPromotionsJson = JsonSerializer.Serialize(
                    channel == Constants.ProductFeedChannels.GoogleShopping ? MapManualPromotions(request.ManualPromotions ?? []) : [],
                    JsonOptions);
                entity.AutoDiscountConfigJson = JsonSerializer.Serialize(
                    channel == Constants.ProductFeedChannels.GoogleShopping ? MapAutoDiscountConfig(request.AutoDiscountConfig) : new ProductFeedAutoDiscountConfig(),
                    JsonOptions);
                entity.OptionsJson = JsonSerializer.Serialize(mappedOptions, JsonOptions);

                if (formatOrChannelChanged)
                {
                    // Invalidate stale snapshots of the old channel/format so fallback never serves mismatched syntax.
                    entity.LastSuccessfulProductFeedXml = null;
                    entity.LastSuccessfulPromotionsFeedXml = null;
                }

                entity.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsync(cancellationToken);
                return entity;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            return result;
        }

        await InvalidateFeedCacheAsync(updated.Id, cancellationToken);
        await InvalidateAutoDiscountMerchantIdsCacheAsync(cancellationToken);

        result.ResultObject = MapToDetailDto(updated);
        return result;
    }

    public async Task<CrudResult<bool>> DeleteFeedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await db.Set<ProductFeed>()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (entity == null)
                {
                    result.AddErrorMessage("Feed not found.");
                    return false;
                }

                db.Set<ProductFeed>().Remove(entity);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        if (!deleted)
        {
            return result;
        }

        await InvalidateFeedCacheAsync(id, cancellationToken);
        await InvalidateAutoDiscountMerchantIdsCacheAsync(cancellationToken);
        CleanupAllFeedArtifacts(id);
        result.ResultObject = true;
        return result;
    }

    public async Task<ProductFeedRebuildResultDto?> RebuildAsync(Guid id, CancellationToken cancellationToken = default)
    {
        ProductFeed? feed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            feed = await readScope.ExecuteWithContextAsync(async db =>
                await db.Set<ProductFeed>()
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == id, cancellationToken));
            readScope.Complete();
        }

        if (feed == null)
        {
            return null;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var supportsPromotions = ProductFeedChannelCatalog.GetChannel(channel)?.SupportsPromotions == true;

        try
        {
            var storeScopeTarget = await ResolveFeedStoreScopeTargetAsync(feed, cancellationToken);
            ProductFeedGenerationResult productResult;
            string productsFilePath;
            long productFileBytes;
            ProductPromotionFeedGenerationResult? promotionResult = null;

            using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
            {
                (productResult, productsFilePath, productFileBytes) = await GenerateProductsArtifactAsync(feed, cancellationToken);

                if (supportsPromotions)
                {
                    promotionResult = await promotionFeedGenerator.GenerateAsync(feed, productResult, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(promotionResult.Xml))
                    {
                        await WriteTextArtifactAtomicallyAsync(feed.Id, "promotions", "xml", promotionResult.Xml, cancellationToken);
                    }
                }
            }

            var inlineProductContent = productFileBytes <= MaxInlineDbFallbackBytes
                ? await File.ReadAllTextAsync(productsFilePath, Encoding.UTF8, cancellationToken)
                : null;
            var generatedAtUtc = DateTime.UtcNow;

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var tracked = await db.Set<ProductFeed>().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                    if (tracked == null)
                    {
                        return false;
                    }

                    tracked.LastSuccessfulProductFeedXml = inlineProductContent;

                    tracked.LastSuccessfulPromotionsFeedXml = promotionResult?.Xml;
                    tracked.LastGeneratedUtc = generatedAtUtc;
                    tracked.LastGenerationError = null;
                    tracked.DateUpdated = generatedAtUtc;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });
                writeScope.Complete();
            }

            await InvalidateFeedCacheAsync(feed.Id, cancellationToken);

            var allWarnings = promotionResult != null
                ? new List<string>([.. productResult.Warnings, .. promotionResult.Warnings])
                : productResult.Warnings;

            return new ProductFeedRebuildResultDto
            {
                Success = true,
                GeneratedAtUtc = generatedAtUtc,
                ProductItemCount = productResult.ItemCount,
                PromotionCount = promotionResult?.PromotionCount ?? 0,
                WarningCount = allWarnings.Count,
                Warnings = allWarnings
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Product feed rebuild failed for feed {FeedId}", id);
            var truncatedError = TruncateError(ex.Message);

            await PersistGenerationErrorAsync(id, truncatedError);

            return new ProductFeedRebuildResultDto
            {
                Success = false,
                GeneratedAtUtc = DateTime.UtcNow,
                ProductItemCount = 0,
                PromotionCount = 0,
                WarningCount = 0,
                Error = truncatedError
            };
        }
    }

    public async Task<ProductFeedPreviewDto?> PreviewAsync(Guid id, CancellationToken cancellationToken = default)
    {
        ProductFeed? feed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            feed = await scope.ExecuteWithContextAsync(async db =>
                await db.Set<ProductFeed>()
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == id, cancellationToken));
            scope.Complete();
        }

        if (feed == null)
        {
            return null;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var supportsPromotions = ProductFeedChannelCatalog.GetChannel(channel)?.SupportsPromotions == true;

        try
        {
            var storeScopeTarget = await ResolveFeedStoreScopeTargetAsync(feed, cancellationToken);
            ProductFeedGenerationResult productResult;
            ProductPromotionFeedGenerationResult? promotionResult;

            using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
            {
                // Stream to Stream.Null so PreviewAsync never buffers multi-MB feed strings on the LOH.
                productResult = await GenerateToStreamAsync(feed, Stream.Null, cancellationToken);
                promotionResult = supportsPromotions
                    ? await promotionFeedGenerator.GenerateAsync(feed, productResult, cancellationToken)
                    : null;
            }

            var sampleGeneratedItems = productResult.Items.Take(25).ToList();
            Dictionary<Guid, (string Name, string? Sku)>? fallbackMetaById = null;
            var missingMetaIds = sampleGeneratedItems
                .Where(x => x.ProductId != Guid.Empty && string.IsNullOrWhiteSpace(x.Name))
                .Select(x => x.ProductId)
                .Distinct()
                .ToList();
            if (missingMetaIds.Count > 0)
            {
                using var metaScope = efCoreScopeProvider.CreateScope();
                fallbackMetaById = await metaScope.ExecuteWithContextAsync(async db =>
                    await db.Products
                        .AsNoTracking()
                        .Where(p => missingMetaIds.Contains(p.Id))
                        .Select(p => new
                        {
                            p.Id,
                            Name = p.ShoppingFeedTitle ?? p.ProductRoot.RootName ?? p.Name ?? p.Sku ?? "Product",
                            p.Sku
                        })
                        .ToDictionaryAsync(x => x.Id, x => (x.Name, x.Sku), cancellationToken));
                metaScope.Complete();
            }

            var sampleProducts = sampleGeneratedItems
                .Select(x =>
                {
                    (string Name, string? Sku) fallback = default;
                    var hasFallback = fallbackMetaById != null && fallbackMetaById.TryGetValue(x.ProductId, out fallback);
                    var resolvedName = !string.IsNullOrWhiteSpace(x.Name)
                        ? x.Name
                        : (hasFallback && !string.IsNullOrWhiteSpace(fallback.Name)
                            ? fallback.Name
                            : (!string.IsNullOrWhiteSpace(x.Sku) ? x.Sku : "Product"));
                    var resolvedSku = !string.IsNullOrWhiteSpace(x.Sku)
                        ? x.Sku
                        : (hasFallback ? fallback.Sku : null);
                    return new ProductFeedPreviewItemDto
                    {
                        Id = x.ProductId,
                        Name = resolvedName,
                        Sku = resolvedSku,
                        FeedId = !string.IsNullOrWhiteSpace(x.ItemId) ? x.ItemId : x.ProductId.ToString()
                    };
                })
                .ToList();

            return new ProductFeedPreviewDto
            {
                ProductItemCount = productResult.ItemCount,
                PromotionCount = promotionResult?.PromotionCount ?? 0,
                Warnings = promotionResult != null
                    ? [.. productResult.Warnings, .. promotionResult.Warnings]
                    : productResult.Warnings,
                SampleProductIds = sampleGeneratedItems
                    .Select(x => x.ProductId.ToString())
                    .ToList(),
                SampleProducts = sampleProducts
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Product feed preview failed for feed {FeedId}", id);
            return new ProductFeedPreviewDto
            {
                Error = ex.Message,
                ProductItemCount = 0,
                PromotionCount = 0,
                Warnings = ["Preview failed"],
                SampleProductIds = [],
                SampleProducts = []
            };
        }
    }

    public async Task<ProductFeedValidationDto?> ValidateAsync(
        Guid id,
        ValidateProductFeedDto request,
        CancellationToken cancellationToken = default)
    {
        request ??= new ValidateProductFeedDto();

        ProductFeed? feed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            feed = await scope.ExecuteWithContextAsync(async db =>
                await db.Set<ProductFeed>()
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == id, cancellationToken));
            scope.Complete();
        }

        if (feed == null)
        {
            return null;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
        var supportsPromotions = ProductFeedChannelCatalog.GetChannel(channel)?.SupportsPromotions == true;

        var maxIssues = Math.Clamp(request.MaxIssues ?? 200, 1, 1000);
        var requestedPreviewProductIds = (request.PreviewProductIds ?? [])
            .Where(x => x != Guid.Empty)
            .Distinct()
            .Take(20)
            .Select(x => x.ToString())
            .ToList();

        try
        {
            var storeScopeTarget = await ResolveFeedStoreScopeTargetAsync(feed, cancellationToken);
            ProductFeedGenerationResult productResult;
            ProductPromotionFeedGenerationResult? promotionResult;

            Directory.CreateDirectory(FeedArtifactDirectory);
            var tempValidationPath = Path.Combine(FeedArtifactDirectory, $"validate-{feed.Id:N}-{Guid.NewGuid():N}.tmp");
            await using var tempValidationStream = new FileStream(
                tempValidationPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);

            using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
            {
                productResult = await GenerateToStreamAsync(feed, tempValidationStream, cancellationToken);
                promotionResult = supportsPromotions
                    ? await promotionFeedGenerator.GenerateAsync(feed, productResult, cancellationToken)
                    : null;
            }

            await tempValidationStream.FlushAsync(cancellationToken);
            tempValidationStream.Position = 0;

            return await ProductFeedValidator.ValidateStreamAsync(
                feed,
                tempValidationStream,
                productResult,
                promotionResult,
                requestedPreviewProductIds,
                maxIssues,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Product feed validation failed for feed {FeedId}", id);
            return new ProductFeedValidationDto
            {
                Channel = channel,
                Format = format,
                ProductItemCount = 0,
                PromotionCount = 0,
                WarningCount = 0,
                ErrorCount = 1,
                Issues =
                [
                    new ProductFeedValidationIssueDto
                    {
                        Severity = "error",
                        Code = "validation_failed",
                        Message = ex.Message
                    }
                ],
                MissingRequestedProductIds = requestedPreviewProductIds
            };
        }
    }

    public async Task<ProductFeedFileResult?> GetFeedFileAsync(
        string slug,
        string expectedFormat,
        CancellationToken cancellationToken = default)
    {
        var feed = await GetFeedBySlugAsync(slug, cancellationToken);
        if (feed == null || !feed.IsEnabled)
        {
            return null;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var configuredFormat = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
        var requestedFormat = ProductFeedChannelCatalog.NormalizeFormat(channel, expectedFormat);

        if (!string.Equals(configuredFormat, requestedFormat, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(channel, configuredFormat);
        var cacheKey = BuildCacheKey(feed.Id, $"products-file:{formatDesc.Extension}");
        var cacheTag = BuildCacheTag(feed.Id);

        var generatedFresh = false;
        var filePath = await cacheService.GetOrCreateAsync<string?>(
            cacheKey,
            async ct =>
            {
                generatedFresh = true;
                return await GenerateProductsFileWithFallbackAsync(feed.Id, ct);
            },
            ttl: TimeSpan.FromHours(1),
            tags: [cacheTag],
            cancellationToken: cancellationToken);

        // Only retry once if a cached (non-fresh) path was deleted from disk externally — never double-rebuild a fresh failure (S09-09).
        if (!generatedFresh && (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)))
        {
            await cacheService.RemoveAsync(cacheKey, cancellationToken);
            filePath = await GenerateProductsFileWithFallbackAsync(feed.Id, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        return new ProductFeedFileResult
        {
            FilePath = filePath,
            ContentType = formatDesc.ContentType,
            FileExtension = formatDesc.Extension,
            FileName = $"{feed.Slug}.{formatDesc.Extension}"
        };
    }

    public async Task<string?> GetProductsXmlFilePathAsync(string slug, CancellationToken cancellationToken = default)
    {
        var file = await GetFeedFileAsync(slug, Constants.ProductFeedFormats.Xml, cancellationToken);
        return file?.FilePath;
    }

    public async Task<string?> GetPromotionsXmlFilePathAsync(string slug, CancellationToken cancellationToken = default)
    {
        var feed = await GetFeedBySlugAsync(slug, cancellationToken);
        if (feed == null || !feed.IsEnabled)
        {
            return null;
        }

        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        if (ProductFeedChannelCatalog.GetChannel(channel)?.SupportsPromotions != true)
        {
            return null;
        }

        var cacheKey = BuildCacheKey(feed.Id, "promotions-file");
        var cacheTag = BuildCacheTag(feed.Id);

        var generatedFresh = false;
        var filePath = await cacheService.GetOrCreateAsync<string?>(
            cacheKey,
            async ct =>
            {
                generatedFresh = true;
                return await GeneratePromotionsFileWithFallbackAsync(feed.Id, ct);
            },
            ttl: TimeSpan.FromHours(1),
            tags: [cacheTag],
            cancellationToken: cancellationToken);

        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            return filePath;
        }

        if (generatedFresh)
        {
            return null;
        }

        await cacheService.RemoveAsync(cacheKey, cancellationToken);
        filePath = await GeneratePromotionsFileWithFallbackAsync(feed.Id, cancellationToken);
        return !string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath) ? filePath : null;
    }

    public async Task<string?> GetProductsXmlAsync(string slug, CancellationToken cancellationToken = default)
    {
        var filePath = await GetProductsXmlFilePathAsync(slug, cancellationToken);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        var xml = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
        return string.IsNullOrWhiteSpace(xml) ? null : xml;
    }

    public async Task<string?> GetPromotionsXmlAsync(string slug, CancellationToken cancellationToken = default)
    {
        var filePath = await GetPromotionsXmlFilePathAsync(slug, cancellationToken);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        var xml = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
        return string.IsNullOrWhiteSpace(xml) ? null : xml;
    }

    public Task<List<ProductFeedResolverDescriptorDto>> GetResolversAsync(CancellationToken cancellationToken = default)
    {
        var resolvers = resolverRegistry.GetResolvers()
            .Select(r => new ProductFeedResolverDescriptorDto
            {
                Alias = r.Alias,
                Description = r.Description,
                DisplayName = r is IProductFeedResolverMetadata metadata
                    ? metadata.DisplayName
                    : r.Alias,
                HelpText = (r as IProductFeedResolverMetadata)?.HelpText,
                SupportsArgs = (r as IProductFeedResolverMetadata)?.SupportsArgs ?? false,
                ArgsHelpText = (r as IProductFeedResolverMetadata)?.ArgsHelpText,
                ArgsExampleJson = (r as IProductFeedResolverMetadata)?.ArgsExampleJson
            })
            .OrderBy(r => r.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult(resolvers);
    }

    public async Task<ProductFeedMetadataDto> GetMetadataAsync(CancellationToken cancellationToken = default)
    {
        var resolvers = await GetResolversAsync(cancellationToken);
        return new ProductFeedMetadataDto
        {
            Channels = [.. ProductFeedChannelCatalog.GetChannels()],
            Resolvers = resolvers
        };
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefaultStore)?> ResolveFeedStoreScopeTargetAsync(
        ProductFeed feed,
        CancellationToken cancellationToken)
    {
        if (storeContext == null)
        {
            return null;
        }

        Guid? targetStoreId = feed.StoreId;
        if ((!targetStoreId.HasValue || targetStoreId.Value == Guid.Empty) &&
            storeContext.IsAllStoresScope &&
            multiStoreService != null)
        {
            var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
            targetStoreId = defaultStore?.Id;
        }

        return await storeContext.ResolveStoreScopeTargetAsync(targetStoreId, multiStoreService, cancellationToken);
    }

    private async Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken)
    {
        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        if (channel == Constants.ProductFeedChannels.OpenAi)
        {
            if (openAiProductFeedGenerator == null)
            {
                throw new InvalidOperationException("OpenAI product feed generator is not registered.");
            }

            return await openAiProductFeedGenerator.GenerateToStreamAsync(feed, outputStream, cancellationToken);
        }

        if (ProductFeedChannelCatalog.IsSocialChannel(channel))
        {
            if (socialProductFeedGenerator == null)
            {
                throw new InvalidOperationException($"Social product feed generator is not registered for channel '{channel}'.");
            }

            return await socialProductFeedGenerator.GenerateToStreamAsync(feed, outputStream, cancellationToken);
        }

        return await productFeedGenerator.GenerateToStreamAsync(feed, outputStream, cancellationToken);
    }

    private async Task<string?> GenerateProductsFileWithFallbackAsync(Guid feedId, CancellationToken cancellationToken)
    {
        // Single-flight gate per feed so concurrent cold-cache requests do not trigger parallel DB scans (S09-09).
        var feedLock = FeedRebuildLocks.GetOrAdd(feedId, _ => new SemaphoreSlim(1, 1));
        await feedLock.WaitAsync(cancellationToken);
        try
        {
            ProductFeed? feed;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                feed = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Set<ProductFeed>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == feedId, cancellationToken));
                readScope.Complete();
            }

            if (feed == null)
            {
                return null;
            }

            var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(feed.Channel, feed.Format);

            try
            {
                var storeScopeTarget = await ResolveFeedStoreScopeTargetAsync(feed, cancellationToken);
                string filePath;
                long fileBytes;
                using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
                {
                    (_, filePath, fileBytes) = await GenerateProductsArtifactAsync(feed, cancellationToken);
                }
                var inlineContent = fileBytes <= MaxInlineDbFallbackBytes
                    ? await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken)
                    : null;
                var generatedAtUtc = DateTime.UtcNow;

                using (var writeScope = efCoreScopeProvider.CreateScope())
                {
                    await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        var tracked = await db.Set<ProductFeed>().FirstOrDefaultAsync(x => x.Id == feedId, cancellationToken);
                        if (tracked == null)
                        {
                            return false;
                        }

                        // Always overwrite inline fallback (clears stale <1MB snapshot once catalog grows past threshold)
                        tracked.LastSuccessfulProductFeedXml = inlineContent;

                        tracked.LastGeneratedUtc = generatedAtUtc;
                        tracked.LastGenerationError = null;
                        tracked.DateUpdated = generatedAtUtc;
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    writeScope.Complete();
                }

                return filePath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Product feed generation failed for feed {FeedId}", feedId);
                await PersistGenerationErrorAsync(feedId, TruncateError(ex.Message));

                var latestFile = FindLatestArtifactFile(feedId, "products", formatDesc.Extension);
                if (latestFile != null)
                {
                    return latestFile;
                }

                if (!string.IsNullOrWhiteSpace(feed.LastSuccessfulProductFeedXml))
                {
                    return await WriteTextArtifactAtomicallyAsync(feedId, "products", formatDesc.Extension, feed.LastSuccessfulProductFeedXml, CancellationToken.None);
                }

                return null;
            }
        }
        finally
        {
            feedLock.Release();
        }
    }

    private async Task<string?> GeneratePromotionsFileWithFallbackAsync(Guid feedId, CancellationToken cancellationToken)
    {
        ProductFeed? feed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            feed = await readScope.ExecuteWithContextAsync(async db =>
                await db.Set<ProductFeed>()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == feedId, cancellationToken));
            readScope.Complete();
        }

        if (feed == null)
        {
            return null;
        }

        try
        {
            var storeScopeTarget = await ResolveFeedStoreScopeTargetAsync(feed, cancellationToken);
            ProductFeedGenerationResult productResult;
            string productsFilePath;
            long productFileBytes;
            ProductPromotionFeedGenerationResult promotionResult;
            string? promotionsFilePath;

            using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
            {
                (productResult, productsFilePath, productFileBytes) = await GenerateProductsArtifactAsync(feed, cancellationToken);
                promotionResult = await promotionFeedGenerator.GenerateAsync(feed, productResult, cancellationToken);
                promotionsFilePath = !string.IsNullOrWhiteSpace(promotionResult.Xml)
                    ? await WriteTextArtifactAtomicallyAsync(feed.Id, "promotions", "xml", promotionResult.Xml, cancellationToken)
                    : null;
            }
            var inlineProductXml = productFileBytes <= MaxInlineDbFallbackBytes
                ? await File.ReadAllTextAsync(productsFilePath, Encoding.UTF8, cancellationToken)
                : null;
            var generatedAtUtc = DateTime.UtcNow;

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var tracked = await db.Set<ProductFeed>().FirstOrDefaultAsync(x => x.Id == feedId, cancellationToken);
                    if (tracked == null)
                    {
                        return false;
                    }

                    if (inlineProductXml != null)
                    {
                        tracked.LastSuccessfulProductFeedXml = inlineProductXml;
                    }

                    tracked.LastSuccessfulPromotionsFeedXml = promotionResult.Xml;
                    tracked.LastGeneratedUtc = generatedAtUtc;
                    tracked.LastGenerationError = null;
                    tracked.DateUpdated = generatedAtUtc;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });
                writeScope.Complete();
            }

            return promotionsFilePath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Promotion feed generation failed for feed {FeedId}", feedId);
            await PersistGenerationErrorAsync(feedId, TruncateError(ex.Message));

            var latestFile = FindLatestArtifactFile(feedId, "promotions", "xml");
            if (latestFile != null)
            {
                return latestFile;
            }

            if (!string.IsNullOrWhiteSpace(feed.LastSuccessfulPromotionsFeedXml))
            {
                return await WriteTextArtifactAtomicallyAsync(feedId, "promotions", "xml", feed.LastSuccessfulPromotionsFeedXml, CancellationToken.None);
            }

            return null;
        }
    }

    private async Task<(ProductFeedGenerationResult Result, string FilePath, long FileBytes)> GenerateProductsArtifactAsync(
        ProductFeed feed,
        CancellationToken cancellationToken)
    {
        var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(feed.Channel, feed.Format);
        Directory.CreateDirectory(FeedArtifactDirectory);
        var finalPath = BuildVersionedArtifactPath(feed.Id, "products", formatDesc.Extension);
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            ProductFeedGenerationResult generationResult;
            long fileBytes;
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true))
            {
                generationResult = await GenerateToStreamAsync(feed, fs, cancellationToken);
                await fs.FlushAsync(cancellationToken);
                fileBytes = fs.Length;
            }

            File.Move(tempPath, finalPath, overwrite: true);
            CleanupFeedArtifacts(feed.Id, "products", formatDesc.Extension, keepFilePath: finalPath);
            return (generationResult, finalPath, fileBytes);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private async Task<string> WriteTextArtifactAtomicallyAsync(
        Guid feedId,
        string kind,
        string extension,
        string content,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(FeedArtifactDirectory);
        var finalPath = BuildVersionedArtifactPath(feedId, kind, extension);
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await File.WriteAllTextAsync(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            File.Move(tempPath, finalPath, overwrite: true);
            CleanupFeedArtifacts(feedId, kind, extension, keepFilePath: finalPath);
            return finalPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private string BuildVersionedArtifactPath(Guid feedId, string kind, string extension) =>
        Path.Combine(FeedArtifactDirectory, $"{feedId:N}-{kind}-{DateTime.UtcNow.Ticks:D19}-{Guid.NewGuid():N}.{extension}");

    private string? FindLatestArtifactFile(Guid feedId, string kind, string extension)
    {
        if (!Directory.Exists(FeedArtifactDirectory))
        {
            return null;
        }

        try
        {
            return Directory
                .EnumerateFiles(FeedArtifactDirectory, $"{feedId:N}-{kind}-*.{extension}")
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void CleanupFeedArtifacts(Guid feedId, string kind, string extension, string? keepFilePath)
    {
        if (!Directory.Exists(FeedArtifactDirectory))
        {
            return;
        }

        try
        {
            var deleteBeforeUtc = DateTime.UtcNow - SupersededArtifactRetention;
            var keepGzPath = !string.IsNullOrEmpty(keepFilePath) ? $"{keepFilePath}.gz" : null;
            var patterns = new[]
            {
                $"{feedId:N}-{kind}-*.{extension}",
                $"{feedId:N}-{kind}-*.{extension}.gz"
            };

            foreach (var pattern in patterns)
            {
                foreach (var file in Directory.EnumerateFiles(FeedArtifactDirectory, pattern))
                {
                    if (!string.IsNullOrEmpty(keepFilePath))
                    {
                        if (string.Equals(file, keepFilePath, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(keepGzPath) &&
                             string.Equals(file, keepGzPath, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        if (File.GetLastWriteTimeUtc(file) > deleteBeforeUtc)
                        {
                            continue;
                        }
                    }

                    TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of superseded feed artifacts.
        }
    }

    private void CleanupAllFeedArtifacts(Guid feedId)
    {
        if (!Directory.Exists(FeedArtifactDirectory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(FeedArtifactDirectory, $"{feedId:N}-*"))
            {
                TryDeleteFile(file);
            }
        }
        catch
        {
            // Best-effort cleanup on feed deletion.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore transient sharing violations on Windows.
        }
    }

    private async Task PersistGenerationErrorAsync(Guid feedId, string truncatedError)
    {
        try
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var tracked = await db.Set<ProductFeed>().FirstOrDefaultAsync(x => x.Id == feedId, CancellationToken.None);
                if (tracked == null)
                {
                    return false;
                }

                tracked.LastGenerationError = truncatedError;
                tracked.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            });
            writeScope.Complete();
        }
        catch (Exception persistEx)
        {
            logger.LogWarning(persistEx, "Failed to persist generation error for feed {FeedId}", feedId);
        }
    }

    private static string TruncateError(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        return message.Length <= MaxGenerationErrorLength
            ? message
            : message[..MaxGenerationErrorLength];
    }

    private async Task<ProductFeed?> GetFeedBySlugAsync(string slug, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var normalizedSlug = slug.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        var feed = await scope.ExecuteWithContextAsync(async db =>
            await db.Set<ProductFeed>()
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Slug == normalizedSlug, cancellationToken));
        scope.Complete();

        return feed;
    }

    private static bool ValidateFeedRequest(
        string name,
        string channel,
        string format,
        string countryCode,
        string currencyCode,
        string languageCode,
        ProductFeedOptionsDto? options,
        CrudResult<ProductFeedDetailDto> result)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            result.AddErrorMessage("Feed name is required.");
        }

        if (!ProductFeedChannelCatalog.IsValidChannel(channel))
        {
            result.AddErrorMessage($"Unsupported feed channel '{channel}'.");
        }
        else if (!ProductFeedChannelCatalog.IsFormatSupportedForChannel(channel, format))
        {
            result.AddErrorMessage($"Format '{format}' is not supported for channel '{channel}'.");
        }

        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Trim().Length != 2)
        {
            result.AddErrorMessage("Country code must be a 2-letter ISO code.");
        }

        if (string.IsNullOrWhiteSpace(currencyCode) || currencyCode.Trim().Length != 3)
        {
            result.AddErrorMessage("Currency code must be a 3-letter ISO code.");
        }

        if (string.IsNullOrWhiteSpace(languageCode))
        {
            result.AddErrorMessage("Language code is required.");
        }

        if (options != null)
        {
            if (options.MaxAdditionalImages is < 0 or > 10)
            {
                result.AddErrorMessage("Max additional images must be between 0 and 10.");
            }

            if (options.DefaultMinHandlingDays is < 0 || options.DefaultMaxHandlingDays is < 0)
            {
                result.AddErrorMessage("Handling days cannot be negative.");
            }

            if (options.DefaultMinHandlingDays.HasValue &&
                options.DefaultMaxHandlingDays.HasValue &&
                options.DefaultMaxHandlingDays.Value < options.DefaultMinHandlingDays.Value)
            {
                result.AddErrorMessage("Max handling days cannot be less than min handling days.");
            }

            if (options.OpenAi?.ReturnDeadlineInDays is <= 0)
            {
                result.AddErrorMessage("Return deadline in days must be greater than zero.");
            }

            if (options.OpenAi?.TargetCountries != null)
            {
                foreach (var targetCountry in options.OpenAi.TargetCountries)
                {
                    if (!string.IsNullOrWhiteSpace(targetCountry) && targetCountry.Trim().Length != 2)
                    {
                        result.AddErrorMessage($"Target country '{targetCountry}' must be a 2-letter ISO code.");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(options.OpenAi?.StoreCountry) && options.OpenAi.StoreCountry.Trim().Length != 2)
            {
                result.AddErrorMessage("Store country must be a 2-letter ISO code.");
            }
        }

        return result.Success;
    }

    private static List<ProductFeedCustomFieldDto> NormalizeAndValidateCustomFields(
        string channel,
        List<ProductFeedCustomFieldDto> customFields,
        bool allowArbitraryForOpenAi,
        CrudResult<ProductFeedDetailDto> result)
    {
        List<ProductFeedCustomFieldDto> normalized = [];

        foreach (var field in customFields)
        {
            var normalizedKey = ProductFeedChannelCatalog.NormalizeAttributeName(field.Attribute);
            if (string.IsNullOrWhiteSpace(normalizedKey))
            {
                result.AddErrorMessage("Custom field attribute cannot be empty.");
                continue;
            }

            if (!ProductFeedChannelCatalog.IsAllowedCustomAttribute(channel, normalizedKey, allowArbitraryForOpenAi))
            {
                var channelName = ProductFeedChannelCatalog.GetChannel(channel)?.DisplayName ?? channel;
                result.AddErrorMessage($"Custom field '{normalizedKey}' is not allowed for {channelName}.");
                continue;
            }

            normalized.Add(new ProductFeedCustomFieldDto
            {
                Attribute = normalizedKey,
                SourceType = string.IsNullOrWhiteSpace(field.SourceType) ? "static" : field.SourceType.Trim().ToLowerInvariant(),
                StaticValue = field.StaticValue,
                ResolverAlias = field.ResolverAlias,
                Args = field.Args ?? []
            });
        }

        return normalized;
    }

    private string BuildSlug(string? requestedSlug, string name)
    {
        var candidate = string.IsNullOrWhiteSpace(requestedSlug) ? name : requestedSlug;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return string.Empty;
        }

        var slug = slugHelper.GenerateSlug(candidate);
        return TrimSlug(slug, FeedSlugMaxLength);
    }

    private async Task<string?> BuildCreateSlugAsync(
        MerchelloDbContext db,
        string baseSlug,
        CancellationToken cancellationToken)
    {
        var normalizedBaseSlug = TrimSlug(baseSlug, FeedSlugMaxLength - FeedSlugPrefixLength - 1);
        if (string.IsNullOrWhiteSpace(normalizedBaseSlug))
        {
            return null;
        }

        for (var attempt = 0; attempt < FeedSlugCreateMaxAttempts; attempt++)
        {
            var candidate = $"{GenerateSlugPrefix()}-{normalizedBaseSlug}";
            var exists = await db.Set<ProductFeed>()
                .AnyAsync(x => x.Slug == candidate, cancellationToken);
            if (!exists)
            {
                return candidate;
            }
        }

        return null;
    }

    private static string GenerateSlugPrefix()
    {
        Span<byte> bytes = stackalloc byte[FeedSlugPrefixLength];
        RandomNumberGenerator.Fill(bytes);

        Span<char> chars = stackalloc char[FeedSlugPrefixLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = SlugPrefixAlphabet[bytes[i] % SlugPrefixAlphabet.Length];
        }

        return new string(chars);
    }

    private static string TrimSlug(string? slug, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(slug) || maxLength <= 0)
        {
            return string.Empty;
        }

        var normalized = slug.Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    private async Task InvalidateFeedCacheAsync(Guid feedId, CancellationToken cancellationToken) =>
        await cacheService.RemoveByTagAsync(BuildCacheTag(feedId), cancellationToken);

    private async Task InvalidateAutoDiscountMerchantIdsCacheAsync(CancellationToken cancellationToken) =>
        await cacheService.RemoveByTagAsync(AutoDiscountMerchantIdsCacheTag, cancellationToken);

    private static string BuildCacheTag(Guid feedId) => $"{FeedCacheTagPrefix}{feedId}";

    private static string BuildCacheKey(Guid feedId, string endpoint) => $"{FeedCacheKeyPrefix}{feedId}:{endpoint}";

    private ProductFeedDetailDto MapToDetailDto(ProductFeed feed)
    {
        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
        var channelDesc = ProductFeedChannelCatalog.GetChannel(channel);
        var formatDesc = ProductFeedChannelCatalog.GetFormatDescriptor(channel, format);
        var options = Deserialize(feed.OptionsJson, new ProductFeedOptions());
        options.Google ??= new ProductFeedGoogleOptions();
        options.OpenAi ??= new ProductFeedOpenAiOptions();

        var hasProductSnapshot = !string.IsNullOrWhiteSpace(feed.LastSuccessfulProductFeedXml) ||
                                 FindLatestArtifactFile(feed.Id, "products", formatDesc.Extension) != null;
        var hasPromotionsSnapshot = channelDesc?.SupportsPromotions == true &&
                                    (!string.IsNullOrWhiteSpace(feed.LastSuccessfulPromotionsFeedXml) ||
                                     FindLatestArtifactFile(feed.Id, "promotions", "xml") != null);

        return new ProductFeedDetailDto
        {
            Id = feed.Id,
            Name = feed.Name,
            Slug = feed.Slug,
            IsEnabled = feed.IsEnabled,
            Channel = channel,
            ChannelLabel = channelDesc?.DisplayName ?? channel,
            Format = format,
            FormatLabel = formatDesc.DisplayName,
            SupportsPromotions = channelDesc?.SupportsPromotions ?? false,
            EndpointPath = ProductFeedChannelCatalog.BuildEndpointPath(feed.Slug, channel, format),
            GzipEndpointPath = formatDesc.SupportsGzip ? ProductFeedChannelCatalog.BuildGzipEndpointPath(feed.Slug, channel, format) : null,
            PromotionsEndpointPath = ProductFeedChannelCatalog.BuildPromotionsEndpointPath(feed.Slug, channel),
            CountryCode = feed.CountryCode,
            CurrencyCode = feed.CurrencyCode,
            LanguageCode = feed.LanguageCode,
            IncludeTaxInPrice = ResolveIncludeTaxInPrice(feed.CountryCode, feed.IncludeTaxInPrice),
            FilterConfig = MapFilterConfigDto(Deserialize(feed.FilterConfigJson, new ProductFeedFilterConfig())),
            CustomLabels = MapCustomLabelDtos(Deserialize(feed.CustomLabelsJson, new List<ProductFeedCustomLabelConfig>())),
            CustomFields = MapCustomFieldDtos(Deserialize(feed.CustomFieldsJson, new List<ProductFeedCustomFieldConfig>())),
            ManualPromotions = MapManualPromotionDtos(Deserialize(feed.ManualPromotionsJson, new List<ProductFeedManualPromotion>())),
            AutoDiscountConfig = MapAutoDiscountConfigDto(Deserialize(feed.AutoDiscountConfigJson, new ProductFeedAutoDiscountConfig())),
            Options = MapOptionsDto(options),
            LastGeneratedUtc = feed.LastGeneratedUtc,
            LastGenerationError = feed.LastGenerationError,
            HasProductSnapshot = hasProductSnapshot,
            HasPromotionsSnapshot = hasPromotionsSnapshot
        };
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

    private static bool GetDefaultIncludeTaxInPrice(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return true;
        }

        return countryCode.Trim().ToUpperInvariant() is not ("US" or "CA");
    }

    private static bool ResolveIncludeTaxInPrice(string? countryCode, bool? includeTaxInPrice) =>
        includeTaxInPrice ?? GetDefaultIncludeTaxInPrice(countryCode);

    private static ProductFeedFilterConfig MapFilterConfig(ProductFeedFilterConfigDto? dto)
    {
        if (dto == null)
        {
            return new ProductFeedFilterConfig();
        }

        var groupedFilters = (dto.FilterValueGroups ?? [])
            .Where(g => g.FilterGroupId != Guid.Empty)
            .GroupBy(g => g.FilterGroupId)
            .Select(g => new ProductFeedFilterValueGroup
            {
                FilterGroupId = g.Key,
                FilterIds = g
                    .SelectMany(x => x.FilterIds ?? [])
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToList()
            })
            .Where(g => g.FilterIds.Count > 0)
            .ToList();

        return new ProductFeedFilterConfig
        {
            ProductTypeIds = (dto.ProductTypeIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList(),
            CollectionIds = (dto.CollectionIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList(),
            FilterValueGroups = groupedFilters,
            WarehouseIds = (dto.WarehouseIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList(),
            ExcludeOutOfStock = dto.ExcludeOutOfStock,
            ExcludeDigitalProducts = dto.ExcludeDigitalProducts,
            ExcludeHiddenFromSearch = dto.ExcludeHiddenFromSearch,
            OnlyOnSale = dto.OnlyOnSale,
            MinPrice = dto.MinPrice,
            MaxPrice = dto.MaxPrice
        };
    }

    private static ProductFeedFilterConfigDto MapFilterConfigDto(ProductFeedFilterConfig? model)
    {
        if (model == null)
        {
            return new ProductFeedFilterConfigDto();
        }

        return new ProductFeedFilterConfigDto
        {
            ProductTypeIds = model.ProductTypeIds ?? [],
            CollectionIds = model.CollectionIds ?? [],
            FilterValueGroups = (model.FilterValueGroups ?? [])
                .Select(g => new ProductFeedFilterValueGroupDto
                {
                    FilterGroupId = g.FilterGroupId,
                    FilterIds = g.FilterIds ?? []
                })
                .ToList(),
            WarehouseIds = model.WarehouseIds ?? [],
            ExcludeOutOfStock = model.ExcludeOutOfStock,
            ExcludeDigitalProducts = model.ExcludeDigitalProducts,
            ExcludeHiddenFromSearch = model.ExcludeHiddenFromSearch,
            OnlyOnSale = model.OnlyOnSale,
            MinPrice = model.MinPrice,
            MaxPrice = model.MaxPrice
        };
    }

    private static List<ProductFeedCustomLabelConfig> MapCustomLabels(List<ProductFeedCustomLabelDto> labels)
    {
        return labels
            .Where(l => l.Slot >= 0 && l.Slot <= 4)
            .GroupBy(l => l.Slot)
            .Select(g => g.First())
            .Select(l => new ProductFeedCustomLabelConfig
            {
                Slot = l.Slot,
                Key = string.IsNullOrWhiteSpace(l.Key) ? null : ProductFeedChannelCatalog.NormalizeAttributeName(l.Key),
                SourceType = string.IsNullOrWhiteSpace(l.SourceType) ? "static" : l.SourceType.Trim().ToLowerInvariant(),
                StaticValue = l.StaticValue,
                ResolverAlias = l.ResolverAlias,
                Args = l.Args ?? []
            })
            .OrderBy(l => l.Slot)
            .ToList();
    }

    private static List<ProductFeedCustomLabelDto> MapCustomLabelDtos(List<ProductFeedCustomLabelConfig> models)
    {
        return models
            .Select(m => new ProductFeedCustomLabelDto
            {
                Slot = m.Slot,
                Key = m.Key,
                SourceType = m.SourceType,
                StaticValue = m.StaticValue,
                ResolverAlias = m.ResolverAlias,
                Args = m.Args ?? []
            })
            .ToList();
    }

    private static List<ProductFeedCustomFieldConfig> MapCustomFields(List<ProductFeedCustomFieldDto> fields)
    {
        return fields
            .Select(f => new ProductFeedCustomFieldConfig
            {
                Attribute = ProductFeedChannelCatalog.NormalizeAttributeName(f.Attribute),
                SourceType = string.IsNullOrWhiteSpace(f.SourceType) ? "static" : f.SourceType.Trim().ToLowerInvariant(),
                StaticValue = f.StaticValue,
                ResolverAlias = f.ResolverAlias,
                Args = f.Args ?? []
            })
            .ToList();
    }

    private static List<ProductFeedCustomFieldDto> MapCustomFieldDtos(List<ProductFeedCustomFieldConfig> models)
    {
        return models
            .Select(m => new ProductFeedCustomFieldDto
            {
                Attribute = m.Attribute,
                SourceType = m.SourceType,
                StaticValue = m.StaticValue,
                ResolverAlias = m.ResolverAlias,
                Args = m.Args ?? []
            })
            .ToList();
    }

    private static List<ProductFeedManualPromotion> MapManualPromotions(List<ProductFeedManualPromotionDto> promotions)
    {
        return promotions
            .Where(p => !string.IsNullOrWhiteSpace(p.PromotionId) && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => new ProductFeedManualPromotion
            {
                PromotionId = p.PromotionId.Trim(),
                Name = p.Name.Trim(),
                RequiresCouponCode = p.RequiresCouponCode,
                CouponCode = p.CouponCode,
                Description = p.Description,
                StartsAtUtc = p.StartsAtUtc,
                EndsAtUtc = p.EndsAtUtc,
                Priority = p.Priority,
                PercentOff = p.PercentOff,
                AmountOff = p.AmountOff,
                FilterConfig = MapFilterConfig(p.FilterConfig ?? new ProductFeedFilterConfigDto())
            })
            .ToList();
    }

    private static List<ProductFeedManualPromotionDto> MapManualPromotionDtos(List<ProductFeedManualPromotion> models)
    {
        return models
            .Select(m => new ProductFeedManualPromotionDto
            {
                PromotionId = m.PromotionId,
                Name = m.Name,
                RequiresCouponCode = m.RequiresCouponCode,
                CouponCode = m.CouponCode,
                Description = m.Description,
                StartsAtUtc = m.StartsAtUtc,
                EndsAtUtc = m.EndsAtUtc,
                Priority = m.Priority,
                PercentOff = m.PercentOff,
                AmountOff = m.AmountOff,
                FilterConfig = MapFilterConfigDto(m.FilterConfig)
            })
            .ToList();
    }

    private static ProductFeedAutoDiscountConfig MapAutoDiscountConfig(ProductFeedAutoDiscountConfigDto? dto)
    {
        if (dto == null)
        {
            return new ProductFeedAutoDiscountConfig();
        }

        return new ProductFeedAutoDiscountConfig
        {
            IsEnabled = dto.IsEnabled,
            MinProfitMarginPercent = dto.MinProfitMarginPercent,
            GoogleMerchantId = dto.GoogleMerchantId?.Trim()
        };
    }

    private static ProductFeedAutoDiscountConfigDto MapAutoDiscountConfigDto(ProductFeedAutoDiscountConfig model) => new()
    {
        IsEnabled = model.IsEnabled,
        MinProfitMarginPercent = model.MinProfitMarginPercent,
        GoogleMerchantId = model.GoogleMerchantId
    };

    private static ProductFeedOptions MapOptions(ProductFeedOptionsDto? dto, string channel)
    {
        if (dto == null)
        {
            return new ProductFeedOptions
            {
                IncludeShippingRates = channel == Constants.ProductFeedChannels.OpenAi
            };
        }

        return new ProductFeedOptions
        {
            ProductIdSource = string.IsNullOrWhiteSpace(dto.ProductIdSource) ? "productId" : dto.ProductIdSource.Trim(),
            MpnSource = string.IsNullOrWhiteSpace(dto.MpnSource) ? "supplierSku" : dto.MpnSource.Trim(),
            TitleFormat = string.IsNullOrWhiteSpace(dto.TitleFormat) ? "rootAndVariant" : dto.TitleFormat.Trim(),
            TitlePrefix = string.IsNullOrWhiteSpace(dto.TitlePrefix) ? null : dto.TitlePrefix.Trim(),
            TitleSuffix = string.IsNullOrWhiteSpace(dto.TitleSuffix) ? null : dto.TitleSuffix.Trim(),
            StripHtmlFromDescription = dto.StripHtmlFromDescription,
            TruncateLongFields = dto.TruncateLongFields,
            DefaultBrand = string.IsNullOrWhiteSpace(dto.DefaultBrand) ? null : dto.DefaultBrand.Trim(),
            FallbackBrandToStoreName = dto.FallbackBrandToStoreName,
            DefaultCondition = string.IsNullOrWhiteSpace(dto.DefaultCondition) ? "new" : dto.DefaultCondition.Trim().ToLowerInvariant(),
            DefaultProductCategory = string.IsNullOrWhiteSpace(dto.DefaultProductCategory) ? null : dto.DefaultProductCategory.Trim(),
            IncludeAdditionalImages = dto.IncludeAdditionalImages,
            MaxAdditionalImages = Math.Clamp(dto.MaxAdditionalImages, 0, 10),
            UtmSource = string.IsNullOrWhiteSpace(dto.UtmSource) ? null : dto.UtmSource.Trim(),
            UtmMedium = string.IsNullOrWhiteSpace(dto.UtmMedium) ? null : dto.UtmMedium.Trim(),
            UtmCampaign = string.IsNullOrWhiteSpace(dto.UtmCampaign) ? null : dto.UtmCampaign.Trim(),
            IncludeSalePrice = dto.IncludeSalePrice,
            IncludeInventoryQuantity = dto.IncludeInventoryQuantity,
            ScopeStockToTargetCountry = dto.ScopeStockToTargetCountry,
            IncludeShippingRates = dto.IncludeShippingRates,
            IncludeTaxInShipping = dto.IncludeTaxInShipping,
            IncludeShippingLabel = dto.IncludeShippingLabel,
            IncludeShippingWeight = dto.IncludeShippingWeight,
            WeightUnit = ProductFeedValueHelpers.NormalizeWeightUnit(dto.WeightUnit),
            IncludeDimensions = dto.IncludeDimensions,
            DimensionUnit = ProductFeedValueHelpers.NormalizeDimensionUnit(dto.DimensionUnit),
            DefaultMinHandlingDays = dto.DefaultMinHandlingDays,
            DefaultMaxHandlingDays = dto.DefaultMaxHandlingDays,
            HandlingCutoffTime = string.IsNullOrWhiteSpace(dto.HandlingCutoffTime) ? null : dto.HandlingCutoffTime.Trim(),
            Google = new ProductFeedGoogleOptions
            {
                IncludeProductType = dto.Google?.IncludeProductType ?? true,
                IdentifierExistsMode = string.IsNullOrWhiteSpace(dto.Google?.IdentifierExistsMode) ? "auto" : dto.Google.IdentifierExistsMode.Trim(),
                PromotionDestinations = (dto.Google?.PromotionDestinations ?? ["Shopping_ads", "Free_listings"])
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => d.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                ReturnPolicyLabel = string.IsNullOrWhiteSpace(dto.Google?.ReturnPolicyLabel) ? null : dto.Google.ReturnPolicyLabel.Trim()
            },
            OpenAi = new ProductFeedOpenAiOptions
            {
                SellerName = string.IsNullOrWhiteSpace(dto.OpenAi?.SellerName) ? null : dto.OpenAi.SellerName.Trim(),
                SellerUrl = string.IsNullOrWhiteSpace(dto.OpenAi?.SellerUrl) ? null : dto.OpenAi.SellerUrl.Trim(),
                SellerPrivacyPolicyUrl = string.IsNullOrWhiteSpace(dto.OpenAi?.SellerPrivacyPolicyUrl) ? null : dto.OpenAi.SellerPrivacyPolicyUrl.Trim(),
                SellerTosUrl = string.IsNullOrWhiteSpace(dto.OpenAi?.SellerTosUrl) ? null : dto.OpenAi.SellerTosUrl.Trim(),
                StoreCountry = string.IsNullOrWhiteSpace(dto.OpenAi?.StoreCountry) ? null : dto.OpenAi.StoreCountry.Trim().ToUpperInvariant(),
                TargetCountries = (dto.OpenAi?.TargetCountries ?? [])
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                IsEligibleSearch = dto.OpenAi?.IsEligibleSearch ?? true,
                IsEligibleCheckout = dto.OpenAi?.IsEligibleCheckout ?? false,
                IsAdsEligible = dto.OpenAi?.IsAdsEligible,
                AcceptsReturns = dto.OpenAi?.AcceptsReturns,
                ReturnDeadlineInDays = dto.OpenAi?.ReturnDeadlineInDays,
                ReturnPolicyUrl = string.IsNullOrWhiteSpace(dto.OpenAi?.ReturnPolicyUrl) ? null : dto.OpenAi.ReturnPolicyUrl.Trim(),
                ShippingFormat = string.IsNullOrWhiteSpace(dto.OpenAi?.ShippingFormat) ? "both" : dto.OpenAi.ShippingFormat.Trim(),
                IncludeVariantDict = dto.OpenAi?.IncludeVariantDict ?? true,
                IncludeAdsMetadata = dto.OpenAi?.IncludeAdsMetadata ?? true,
                AllowCustomAttributes = dto.OpenAi?.AllowCustomAttributes ?? true
            }
        };
    }

    private static ProductFeedOptionsDto MapOptionsDto(ProductFeedOptions model) => new()
    {
        ProductIdSource = model.ProductIdSource,
        MpnSource = model.MpnSource,
        TitleFormat = model.TitleFormat,
        TitlePrefix = model.TitlePrefix,
        TitleSuffix = model.TitleSuffix,
        StripHtmlFromDescription = model.StripHtmlFromDescription,
        TruncateLongFields = model.TruncateLongFields,
        DefaultBrand = model.DefaultBrand,
        FallbackBrandToStoreName = model.FallbackBrandToStoreName,
        DefaultCondition = model.DefaultCondition,
        DefaultProductCategory = model.DefaultProductCategory,
        IncludeAdditionalImages = model.IncludeAdditionalImages,
        MaxAdditionalImages = model.MaxAdditionalImages,
        UtmSource = model.UtmSource,
        UtmMedium = model.UtmMedium,
        UtmCampaign = model.UtmCampaign,
        IncludeSalePrice = model.IncludeSalePrice,
        IncludeInventoryQuantity = model.IncludeInventoryQuantity,
        ScopeStockToTargetCountry = model.ScopeStockToTargetCountry,
        IncludeShippingRates = model.IncludeShippingRates,
        IncludeTaxInShipping = model.IncludeTaxInShipping,
        IncludeShippingLabel = model.IncludeShippingLabel,
        IncludeShippingWeight = model.IncludeShippingWeight,
        WeightUnit = model.WeightUnit,
        IncludeDimensions = model.IncludeDimensions,
        DimensionUnit = model.DimensionUnit,
        DefaultMinHandlingDays = model.DefaultMinHandlingDays,
        DefaultMaxHandlingDays = model.DefaultMaxHandlingDays,
        HandlingCutoffTime = model.HandlingCutoffTime,
        Google = new ProductFeedGoogleOptionsDto
        {
            IncludeProductType = model.Google?.IncludeProductType ?? true,
            IdentifierExistsMode = model.Google?.IdentifierExistsMode ?? "auto",
            PromotionDestinations = model.Google?.PromotionDestinations ?? ["Shopping_ads", "Free_listings"],
            ReturnPolicyLabel = model.Google?.ReturnPolicyLabel
        },
        OpenAi = new ProductFeedOpenAiOptionsDto
        {
            SellerName = model.OpenAi?.SellerName,
            SellerUrl = model.OpenAi?.SellerUrl,
            SellerPrivacyPolicyUrl = model.OpenAi?.SellerPrivacyPolicyUrl,
            SellerTosUrl = model.OpenAi?.SellerTosUrl,
            StoreCountry = model.OpenAi?.StoreCountry,
            TargetCountries = model.OpenAi?.TargetCountries ?? [],
            IsEligibleSearch = model.OpenAi?.IsEligibleSearch ?? true,
            IsEligibleCheckout = model.OpenAi?.IsEligibleCheckout ?? false,
            IsAdsEligible = model.OpenAi?.IsAdsEligible,
            AcceptsReturns = model.OpenAi?.AcceptsReturns,
            ReturnDeadlineInDays = model.OpenAi?.ReturnDeadlineInDays,
            ReturnPolicyUrl = model.OpenAi?.ReturnPolicyUrl,
            ShippingFormat = model.OpenAi?.ShippingFormat ?? "both",
            IncludeVariantDict = model.OpenAi?.IncludeVariantDict ?? true,
            IncludeAdsMetadata = model.OpenAi?.IncludeAdsMetadata ?? true,
            AllowCustomAttributes = model.OpenAi?.AllowCustomAttributes ?? true
        }
    };

    public async Task<List<string>> GetAutoDiscountMerchantIdsAsync(CancellationToken cancellationToken = default)
    {
        var filter = storeContext?.GetScopeFilter();
        var cacheKey = filter is { IsAllStores: false } && filter.Value.StoreId != Guid.Empty
            ? StoreCacheKeyHelper.BuildKey(filter.Value.StoreId, "product-feeds", "auto-discount-merchant-ids")
            : AutoDiscountMerchantIdsCacheKey;
        var cached = await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var feeds = await scope.ExecuteWithContextAsync(async db =>
                    await db.Set<ProductFeed>()
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, f => f.StoreId)
                        .Where(f => f.IsEnabled &&
                                    f.Channel == Constants.ProductFeedChannels.GoogleShopping &&
                                    f.AutoDiscountConfigJson != null)
                        .Select(f => f.AutoDiscountConfigJson)
                        .ToListAsync(ct));
                scope.Complete();

                var merchantIds = new List<string>();
                foreach (var json in feeds)
                {
                    if (string.IsNullOrWhiteSpace(json))
                    {
                        continue;
                    }

                    try
                    {
                        var config = JsonSerializer.Deserialize<ProductFeedAutoDiscountConfig>(json, JsonOptions);
                        if (config is { IsEnabled: true } && !string.IsNullOrWhiteSpace(config.GoogleMerchantId))
                        {
                            merchantIds.Add(config.GoogleMerchantId);
                        }
                    }
                    catch (JsonException ex)
                    {
                        logger.LogWarning(ex, "Failed to deserialize auto discount config JSON.");
                    }
                }

                return merchantIds
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            },
            ttl: AutoDiscountMerchantIdsCacheTtl,
            tags: [AutoDiscountMerchantIdsCacheTag],
            cancellationToken: cancellationToken);

        return cached ?? [];
    }
}
