using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Security;

namespace Merchello.Core.Seo.Handlers;

/// <summary>
/// Records immutable <see cref="ProductUrlHistory"/> change entries (and flags the product for review)
/// whenever a product's <c>RootUrl</c>, localized translation slug, or variant <c>Url</c> changes,
/// without ever creating silent automatic 301 redirects.
/// Also invalidates cached virtual product sitemaps on product lifecycle events.
/// </summary>
[NotificationHandlerPriority(1650)]
public class ProductUrlHistoryNotificationHandler(
    IUrlRedirectService urlRedirectService,
    ICacheService cacheService,
    ILogger<ProductUrlHistoryNotificationHandler> logger,
    ISeedDataInstallationState? seedDataInstallationState = null,
    IHttpContextAccessor? httpContextAccessor = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null) :
    INotificationAsyncHandler<ProductCreatedNotification>,
    INotificationAsyncHandler<ProductSavedNotification>,
    INotificationAsyncHandler<ProductDeletedNotification>
{
    public async Task HandleAsync(ProductCreatedNotification notification, CancellationToken cancellationToken)
    {
        if (seedDataInstallationState?.IsInstalling == true)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to invalidate sitemap cache after ProductCreatedNotification for {ProductRootId}.", notification.Product.Id);
        }
    }

    public async Task HandleAsync(ProductDeletedNotification notification, CancellationToken cancellationToken)
    {
        if (seedDataInstallationState?.IsInstalling == true)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, cancellationToken);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Redirects, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to invalidate SEO caches after ProductDeletedNotification for {ProductRootId}.", notification.ProductId);
        }
    }

    public async Task HandleAsync(ProductSavedNotification notification, CancellationToken cancellationToken)
    {
        if (seedDataInstallationState?.IsInstalling == true)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, cancellationToken);

            var actorName = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser?.Name
                ?? httpContextAccessor?.HttpContext?.User?.Identity?.Name;

            // 1. RootUrl changed on ProductRoot
            if (TryGetStringState(notification.State, Constants.NotificationStateKeys.PreviousRootUrl, out var previousRootUrl))
            {
                var prevPath = UrlRedirectPathHelper.NormalizeSlugPath(previousRootUrl);
                var currentPath = UrlRedirectPathHelper.NormalizeSlugPath(notification.Product.RootUrl);
                if (!string.IsNullOrEmpty(prevPath) &&
                    !string.IsNullOrEmpty(currentPath) &&
                    !string.Equals(prevPath, currentPath, StringComparison.Ordinal))
                {
                    await urlRedirectService.RecordProductUrlChangeAsync(
                        new RecordProductUrlChangeParameters
                        {
                            ProductRootId = notification.Product.Id,
                            PreviousPath = prevPath,
                            NewPath = currentPath,
                            ChangeKind = ProductUrlChangeKind.RootUrl,
                            ChangedBy = actorName
                        },
                        cancellationToken);
                }
            }

            // 2. Localized RootUrl changed on ProductRootTranslation
            if (TryGetStringState(notification.State, Constants.NotificationStateKeys.LocalizedCulture, out var localizedCulture) &&
                TryGetStringState(notification.State, Constants.NotificationStateKeys.PreviousLocalizedRootUrl, out var previousLocalizedUrl) &&
                TryGetStringState(notification.State, Constants.NotificationStateKeys.CurrentLocalizedRootUrl, out var currentLocalizedUrl))
            {
                var prevPath = UrlRedirectPathHelper.NormalizeSlugPath(previousLocalizedUrl);
                var currentPath = UrlRedirectPathHelper.NormalizeSlugPath(currentLocalizedUrl);
                if (!string.IsNullOrEmpty(prevPath) &&
                    !string.IsNullOrEmpty(currentPath) &&
                    !string.Equals(prevPath, currentPath, StringComparison.Ordinal))
                {
                    await urlRedirectService.RecordProductUrlChangeAsync(
                        new RecordProductUrlChangeParameters
                        {
                            ProductRootId = notification.Product.Id,
                            Culture = localizedCulture,
                            PreviousPath = prevPath,
                            NewPath = currentPath,
                            ChangeKind = ProductUrlChangeKind.LocalizedUrl,
                            ChangedBy = actorName
                        },
                        cancellationToken);
                }
            }

            // 3. Variant Url changed on Product
            if (TryGetStringState(notification.State, Constants.NotificationStateKeys.PreviousVariantUrl, out var previousVariantUrl) &&
                TryGetStringState(notification.State, Constants.NotificationStateKeys.CurrentVariantUrl, out var currentVariantUrl))
            {
                var rootSlug = UrlRedirectPathHelper.NormalizeSlugPath(notification.Product.RootUrl);
                if (!string.IsNullOrEmpty(rootSlug))
                {
                    var prevVarPath = UrlRedirectPathHelper.NormalizeSlugPath($"{rootSlug.Trim('/')}/{previousVariantUrl.Trim('/')}");
                    var curVarPath = UrlRedirectPathHelper.NormalizeSlugPath($"{rootSlug.Trim('/')}/{currentVariantUrl.Trim('/')}");
                    Guid? variantId = notification.State.TryGetValue(Constants.NotificationStateKeys.ChangedVariantId, out var rawId) && rawId is Guid g && g != Guid.Empty
                        ? g
                        : null;

                    if (!string.IsNullOrEmpty(prevVarPath) &&
                        !string.IsNullOrEmpty(curVarPath) &&
                        !string.Equals(prevVarPath, curVarPath, StringComparison.Ordinal))
                    {
                        await urlRedirectService.RecordProductUrlChangeAsync(
                            new RecordProductUrlChangeParameters
                            {
                                ProductRootId = notification.Product.Id,
                                ProductId = variantId,
                                PreviousPath = prevVarPath,
                                NewPath = curVarPath,
                                ChangeKind = ProductUrlChangeKind.VariantUrl,
                                ChangedBy = actorName
                            },
                            cancellationToken);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to record product URL history / invalidate sitemap cache after ProductSavedNotification for {ProductRootId}.",
                notification.Product.Id);
        }
    }

    private static bool TryGetStringState(IDictionary<string, object?> state, string key, out string value)
    {
        if (state.TryGetValue(key, out var raw) && raw is string str && !string.IsNullOrWhiteSpace(str))
        {
            value = str;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
