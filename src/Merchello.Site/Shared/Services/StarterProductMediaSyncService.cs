using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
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
/// Imports the bundled photos from <c>wwwroot/images/starter/products/</c> into Umbraco Media and gives them to the
/// sample products, once. It works only from <see cref="StarterProductLedger"/>: a product that the sample data did not
/// make, or that anyone has saved since, is never touched.
/// </summary>
public class StarterProductMediaSyncService(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    ISeedDataInstallationState seedDataInstallationState,
    IWebHostEnvironment webHostEnvironment,
    StarterProductLedger starterProducts,
    ILogger<StarterProductMediaSyncService> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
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
                if (starterProducts.MayHaveWaitingProducts)
                {
                    await TryAttachStarterMediaAsync(stoppingToken);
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

    public async Task TryAttachStarterMediaAsync(CancellationToken stoppingToken = default)
    {
        await _syncLock.WaitAsync(stoppingToken);
        try
        {
            await TryAttachStarterMediaCoreAsync(stoppingToken);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task TryAttachStarterMediaCoreAsync(CancellationToken stoppingToken)
    {
        var rootIds = starterProducts.GetWaiting();
        var webRoot = webHostEnvironment.WebRootPath;
        if (rootIds.Count == 0 || string.IsNullOrWhiteSpace(webRoot))
        {
            return;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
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

        foreach (var rootId in rootIds)
        {
            stoppingToken.ThrowIfCancellationRequested();

            try
            {
                var root = await productService.GetProductRoot(rootId, includeProducts: true, cancellationToken: stoppingToken);
                if (root == null)
                {
                    starterProducts.Close(rootId);
                    continue;
                }

                // Import the photos first: that takes a while, and the merchant may save the product meanwhile
                var rootMediaKey = ResolveOrImportMedia(GetRootImagePath(root));
                var variantMediaKeys = GetVariantImagePaths(root)
                    .Select(v => (v.Variant, MediaKey: ResolveOrImportMedia(v.ImagePath)))
                    .Where(v => v.MediaKey.HasValue)
                    .ToList();

                // Close the product before writing to it. It then gets its photos at most once, also after a crash,
                // and not at all when someone has changed it.
                var current = await productService.GetProductRoot(rootId, includeProducts: true, cancellationToken: stoppingToken);
                if (current == null || !starterProducts.TryTake(rootId, StarterProductTracker.GetDefaultVariantId(current)))
                {
                    continue;
                }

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

                foreach (var (variant, mediaKey) in variantMediaKeys)
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        async () =>
                        {
                            await productService.UpdateVariant(
                                root.Id,
                                variant.Id,
                                new UpdateVariantDto
                                {
                                    Images = [mediaKey!.Value],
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
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not attach the starter photos to product {ProductRootId}.", rootId);
            }
        }

        logger.LogInformation(
            "Starter product media sync completed: {Roots} roots, {Variants} color variants.",
            rootsUpdated,
            variantsUpdated);
    }

    /// <summary>The photo for the product itself, in the color of its default variant. Null when it has a picture.</summary>
    private static string? GetRootImagePath(ProductRoot root)
    {
        if (root.RootImages.Count > 0)
        {
            return null;
        }

        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.FirstOrDefault();
        var defaultColor = defaultVariant != null
            ? ResolveVariantColorName(defaultVariant, BuildColorOptionValueLookup(root.ProductOptions))
            : null;
        return StarterProductImageCatalog.GetVariantImagePath(root.RootName, defaultColor, root.ProductType?.Name);
    }

    /// <summary>A photo per color, so that choosing a swatch changes the picture. Skips variants that have a picture.</summary>
    private static List<(Product Variant, string? ImagePath)> GetVariantImagePaths(ProductRoot root)
    {
        var colorValueLookup = BuildColorOptionValueLookup(root.ProductOptions);
        if (colorValueLookup.Count <= 1 || root.Products.Count <= 1)
        {
            return [];
        }

        return root.Products
            .Where(variant => variant.Images.Count == 0)
            .Select(variant => (Variant: variant, Color: ResolveVariantColorName(variant, colorValueLookup)))
            .Where(v => !string.IsNullOrWhiteSpace(v.Color))
            .Select(v => (
                v.Variant,
                StarterProductImageCatalog.GetVariantImagePath(root.RootName, v.Color, root.ProductType?.Name)))
            .ToList();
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
