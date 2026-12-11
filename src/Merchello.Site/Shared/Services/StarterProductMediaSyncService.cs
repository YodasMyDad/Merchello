using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Core.Sync;
using Umbraco.Extensions;

namespace Merchello.Site.Shared.Services;

/// <summary>
/// One-time idempotent starter-kit helper that imports bundled starter product and color-variant
/// photography from <c>wwwroot/images/starter/products/</c> into Umbraco Media, upgrades seeded
/// color/size options to swatches/pills when unstyled, and attaches real Umbraco Media keys to
/// seeded product roots and variants that do not yet have images. Once completed, sets a key-value
/// marker so merchants retain full ownership of product media without re-importing on future restarts.
/// </summary>
public class StarterProductMediaSyncService(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    ISeedDataInstallationState seedDataInstallationState,
    IWebHostEnvironment webHostEnvironment,
    ILogger<StarterProductMediaSyncService> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private const string SyncMarkerKey = "Merchello.Site.StarterMediaSynced.v2";
    private const string StarterMediaFolderName = "Starter Products";
    private const string ImageMediaTypeAlias = "Image";
    private const string FolderMediaTypeAlias = "Folder";
    private const string ImagePropertyAlias = "umbracoFile";
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public override void Dispose()
    {
        _syncLock.Dispose();
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(StarterProductMediaSyncService),
                stoppingToken))
        {
            return;
        }

        // Allow startup migrations and initial boot tasks to settle
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while (!stoppingToken.IsCancellationRequested)
        {
            if (seedDataInstallationState.IsInstalling)
            {
                await WaitNextTickAsync(timer, stoppingToken);
                continue;
            }

            try
            {
                var finished = await TryAttachStarterMediaAsync(stoppingToken);
                if (finished)
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Starter product media sync encountered an error and will retry.");
            }

            await WaitNextTickAsync(timer, stoppingToken);
        }
    }

    public async Task<bool> TryAttachStarterMediaAsync(CancellationToken stoppingToken = default)
    {
        await _syncLock.WaitAsync(stoppingToken);
        try
        {
            return await TryAttachStarterMediaCoreAsync(stoppingToken);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<bool> TryAttachStarterMediaCoreAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var keyValueService = scope.ServiceProvider.GetRequiredService<IKeyValueService>();

        if (string.Equals(keyValueService.GetValue(SyncMarkerKey), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        if (!await productService.AnyProductsExistAsync(stoppingToken))
        {
            // Sample data hasn't been installed yet; keep checking gently
            return false;
        }

        var webRoot = webHostEnvironment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webRoot))
        {
            return true;
        }

        // Load default products so we can discover all product root IDs
        var page = await productService.QueryProducts(new ProductQueryParameters
        {
            CurrentPage = 1,
            AmountPerPage = 250,
            NoTracking = true
        }, stoppingToken);

        var rootIds = page.Items
            .Select(p => p.ProductRootId)
            .Distinct()
            .ToList();

        if (rootIds.Count == 0)
        {
            keyValueService.SetValue(SyncMarkerKey, "true");
            return true;
        }

        var mediaService = scope.ServiceProvider.GetRequiredService<IMediaService>();
        var mediaFileManager = scope.ServiceProvider.GetRequiredService<MediaFileManager>();
        var mediaUrlGenerators = scope.ServiceProvider.GetRequiredService<MediaUrlGeneratorCollection>();
        var shortStringHelper = scope.ServiceProvider.GetRequiredService<IShortStringHelper>();
        var contentTypeBaseServiceProvider = scope.ServiceProvider.GetRequiredService<IContentTypeBaseServiceProvider>();

        var folderId = EnsureStarterMediaFolder(mediaService);
        var existingMediaByName = mediaService
            .GetPagedChildren(folderId, 0, 500, out _)
            .GroupBy(m => m.Name ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);

        var mediaCacheByPath = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

        Guid? ResolveOrImportMedia(string? relativeImagePath)
        {
            if (string.IsNullOrWhiteSpace(relativeImagePath))
            {
                return null;
            }

            if (mediaCacheByPath.TryGetValue(relativeImagePath, out var cachedKey))
            {
                return cachedKey;
            }

            var physicalPath = Path.Combine(
                webRoot,
                relativeImagePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

            if (!System.IO.File.Exists(physicalPath))
            {
                return null;
            }

            var createdKey = EnsureMediaFromFile(
                mediaService,
                mediaFileManager,
                mediaUrlGenerators,
                shortStringHelper,
                contentTypeBaseServiceProvider,
                folderId,
                physicalPath,
                existingMediaByName);

            if (createdKey.HasValue)
            {
                mediaCacheByPath[relativeImagePath] = createdKey.Value;
            }

            return createdKey;
        }

        var rootsUpdated = 0;
        var variantsUpdated = 0;
        var optionsUpgraded = 0;

        foreach (var rootId in rootIds)
        {
            stoppingToken.ThrowIfCancellationRequested();

            var root = await productService.GetProductRoot(rootId, includeProducts: true, cancellationToken: stoppingToken);
            if (root == null)
            {
                continue;
            }

            // 1. Upgrade seeded Color/Size dropdown options to color swatches & size pills (preserving IDs so variants stay intact)
            if (TryBuildUpgradedOptions(root.ProductOptions, out var upgradedOptions))
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    async () =>
                    {
                        await productService.SaveProductOptions(root.Id, upgradedOptions, stoppingToken);
                    },
                    logger,
                    $"upgrade starter swatch options on {root.RootName}",
                    stoppingToken);
                optionsUpgraded++;
            }

            // Build lookup of color option value ID -> color name (e.g. "Navy", "White")
            var colorValueLookup = BuildColorOptionValueLookup(root.ProductOptions);

            // 2. Attach root image when missing (matching the default variant color when present)
            if (root.RootImages.Count == 0)
            {
                var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.FirstOrDefault();
                var defaultColor = defaultVariant != null
                    ? ResolveVariantColorName(defaultVariant, colorValueLookup)
                    : null;

                var rootImagePath = StarterProductImageCatalog.GetVariantImagePath(
                    root.RootName,
                    defaultColor,
                    root.ProductType?.Name);

                var rootMediaKey = ResolveOrImportMedia(rootImagePath);
                if (rootMediaKey.HasValue)
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        async () =>
                        {
                            await productService.UpdateProductRoot(
                                root.Id,
                                new UpdateProductRootDto { RootImages = [rootMediaKey.Value] },
                                stoppingToken);
                        },
                        logger,
                        $"attach starter root media to {root.RootName}",
                        stoppingToken);
                    rootsUpdated++;
                }
            }

            // 3. Attach color-specific variant images for multi-color products so selecting swatches swaps photography
            if (colorValueLookup.Count > 1 && root.Products.Count > 1)
            {
                foreach (var variant in root.Products)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    if (variant.Images.Count > 0)
                    {
                        continue;
                    }

                    var colorName = ResolveVariantColorName(variant, colorValueLookup);
                    if (string.IsNullOrWhiteSpace(colorName))
                    {
                        continue;
                    }

                    var variantImagePath = StarterProductImageCatalog.GetVariantImagePath(
                        root.RootName,
                        colorName,
                        root.ProductType?.Name);

                    var variantMediaKey = ResolveOrImportMedia(variantImagePath);
                    if (!variantMediaKey.HasValue)
                    {
                        continue;
                    }

                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        async () =>
                        {
                            await productService.UpdateVariant(
                                root.Id,
                                variant.Id,
                                new UpdateVariantDto
                                {
                                    Images = [variantMediaKey.Value],
                                    ExcludeRootProductImages = true
                                },
                                stoppingToken);
                        },
                        logger,
                        $"attach starter variant media to {root.RootName} ({variant.Name})",
                        stoppingToken);
                    variantsUpdated++;
                }
            }
        }

        keyValueService.SetValue(SyncMarkerKey, "true");
        logger.LogInformation(
            "Starter product media sync completed: {Roots} roots, {Variants} color variants, {Options} option sets upgraded.",
            rootsUpdated,
            variantsUpdated,
            optionsUpgraded);

        return true;
    }

    private static bool TryBuildUpgradedOptions(
        List<ProductOption> existingOptions,
        out List<SaveProductOptionDto> upgradedDtos)
    {
        upgradedDtos = [];
        if (existingOptions.Count == 0)
        {
            return false;
        }

        var changed = false;

        foreach (var opt in existingOptions.OrderBy(o => o.SortOrder))
        {
            var isColorOption = opt.IsVariant &&
                (string.Equals(opt.Alias, "color", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(opt.Alias, "colour", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(opt.OptionTypeAlias, "color", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(opt.OptionTypeAlias, "colour", StringComparison.OrdinalIgnoreCase));

            var isSizeOption = opt.IsVariant &&
                (string.Equals(opt.Alias, "size", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(opt.OptionTypeAlias, "size", StringComparison.OrdinalIgnoreCase));

            var uiAlias = opt.OptionUiAlias;
            if (isColorOption && string.Equals(uiAlias, "dropdown", StringComparison.OrdinalIgnoreCase))
            {
                uiAlias = "colour";
                changed = true;
            }
            else if (isSizeOption && string.Equals(uiAlias, "dropdown", StringComparison.OrdinalIgnoreCase))
            {
                uiAlias = "radiobutton";
                changed = true;
            }

            var valueDtos = new List<SaveOptionValueDto>(opt.ProductOptionValues.Count);
            foreach (var val in opt.ProductOptionValues.OrderBy(v => v.SortOrder))
            {
                var hex = val.HexValue;
                if (isColorOption && string.IsNullOrWhiteSpace(hex))
                {
                    var resolvedHex = StarterProductImageCatalog.GetColorHex(val.Name);
                    if (!string.IsNullOrWhiteSpace(resolvedHex))
                    {
                        hex = resolvedHex;
                        changed = true;
                    }
                }

                valueDtos.Add(new SaveOptionValueDto
                {
                    Id = val.Id,
                    Name = val.Name ?? "",
                    FullName = val.FullName,
                    SortOrder = val.SortOrder,
                    HexValue = hex,
                    MediaKey = val.MediaKey,
                    PriceAdjustment = val.PriceAdjustment,
                    CostAdjustment = val.CostAdjustment,
                    SkuSuffix = val.SkuSuffix,
                    WeightKg = val.WeightKg
                });
            }

            upgradedDtos.Add(new SaveProductOptionDto
            {
                Id = opt.Id,
                Name = opt.Name ?? "",
                Alias = opt.Alias,
                SortOrder = opt.SortOrder,
                OptionTypeAlias = opt.OptionTypeAlias,
                OptionUiAlias = uiAlias,
                IsVariant = opt.IsVariant,
                IsMultiSelect = opt.IsMultiSelect,
                IsRequired = opt.IsRequired,
                Values = valueDtos
            });
        }

        return changed;
    }

    private static Dictionary<string, string> BuildColorOptionValueLookup(List<ProductOption> options)
    {
        var colorOption = options.FirstOrDefault(o =>
            o.IsVariant &&
            (string.Equals(o.Alias, "color", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(o.Alias, "colour", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(o.OptionTypeAlias, "color", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(o.OptionTypeAlias, "colour", StringComparison.OrdinalIgnoreCase) ||
             (o.Name?.Contains("color", StringComparison.OrdinalIgnoreCase) == true) ||
             (o.Name?.Contains("colour", StringComparison.OrdinalIgnoreCase) == true)));

        if (colorOption == null)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return colorOption.ProductOptionValues
            .Where(v => !string.IsNullOrWhiteSpace(v.Name))
            .ToDictionary(v => v.Id.ToString(), v => v.Name!, StringComparer.OrdinalIgnoreCase);
    }

    private static string? ResolveVariantColorName(Product variant, Dictionary<string, string> colorValueLookup)
    {
        if (colorValueLookup.Count == 0 || string.IsNullOrWhiteSpace(variant.VariantOptionsKey))
        {
            return null;
        }

        var parts = variant.VariantOptionsKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (colorValueLookup.TryGetValue(part, out var colorName))
            {
                return colorName;
            }
        }

        return null;
    }

    private static int EnsureStarterMediaFolder(IMediaService mediaService)
    {
        var rootMedia = mediaService.GetRootMedia();
        var existingFolder = rootMedia.FirstOrDefault(m =>
            string.Equals(m.Name, StarterMediaFolderName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.ContentType.Alias, FolderMediaTypeAlias, StringComparison.OrdinalIgnoreCase));

        if (existingFolder != null)
        {
            return existingFolder.Id;
        }

        var folder = mediaService.CreateMedia(StarterMediaFolderName, -1, FolderMediaTypeAlias);
        mediaService.Save(folder);
        return folder.Id;
    }

    private static Guid? EnsureMediaFromFile(
        IMediaService mediaService,
        MediaFileManager mediaFileManager,
        MediaUrlGeneratorCollection mediaUrlGenerators,
        IShortStringHelper shortStringHelper,
        IContentTypeBaseServiceProvider contentTypeBaseServiceProvider,
        int folderId,
        string physicalPath,
        Dictionary<string, Guid> existingMediaByName)
    {
        var fileName = Path.GetFileName(physicalPath);
        var mediaName = Path.GetFileNameWithoutExtension(physicalPath);

        if (existingMediaByName.TryGetValue(mediaName, out var existingKey))
        {
            return existingKey;
        }

        var media = mediaService.CreateMedia(mediaName, folderId, ImageMediaTypeAlias);
        using var stream = System.IO.File.OpenRead(physicalPath);
        media.SetValue(
            mediaFileManager,
            mediaUrlGenerators,
            shortStringHelper,
            contentTypeBaseServiceProvider,
            ImagePropertyAlias,
            fileName,
            stream,
            null,
            null);

        mediaService.Save(media);
        existingMediaByName[mediaName] = media.Key;
        return media.Key;
    }

    private static async Task WaitNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }
}
