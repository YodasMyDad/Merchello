using System.Collections.Concurrent;
using System.Net.Mail;
using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Factories;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.BackInStock.Services;

/// <summary>
/// Manages store-scoped Back-in-Stock Waitlist ("Notify Me") subscriptions and batched restock notifications.
/// </summary>
public class BackInStockService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    BackInStockSubscriptionFactory subscriptionFactory,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloNotificationPublisher notificationPublisher,
    ICurrencyService currencyService,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<BackInStockService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IProductBundleService? productBundleService = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    ITaxService? taxService = null) : IBackInStockService
{
    private const string UnsubscribeProtectorPurpose = "Merchello.BackInStock.Unsubscribe.v1";
    private const int MaxNotificationAttempts = 3;
    private const string EmailsQueuedStateKey = "EmailsQueued";
    private const string WebhooksQueuedStateKey = "WebhooksQueued";
    private const string BackInStockHandledStateKey = "BackInStockHandled";

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> StoreProcessLocks = new();

    private readonly IDataProtector _unsubscribeProtector = dataProtectionProvider.CreateProtector(UnsubscribeProtectorPurpose);

    /// <inheritdoc />
    public async Task<CrudResult<BackInStockSubscribeResultDto>> SubscribeAsync(
        SubscribeBackInStockParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BackInStockSubscribeResultDto>();

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (!runtimeSettings.BackInStock.Enabled)
        {
            result.ResultObject = new BackInStockSubscribeResultDto
            {
                Success = false,
                IsWaitlistEnabled = false,
                Message = "Back-in-stock notifications are currently disabled for this store."
            };
            result.AddErrorMessage(result.ResultObject.Message);
            return result;
        }

        if (parameters.ProductId == Guid.Empty)
        {
            result.AddErrorMessage("Product is required.");
            return result;
        }

        var email = parameters.Email?.Trim() ?? string.Empty;
        if (!IsValidEmail(email))
        {
            result.AddErrorMessage("Please enter a valid email address.");
            return result;
        }

        var normalizedEmail = email.ToLowerInvariant();
        var activeStoreId = storeContext?.CurrentStoreId;
        var allowedProductRoots = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedProductRootIdsAsync(activeStoreId.Value, ct)
            : null;
        var allowedWarehouses = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(activeStoreId.Value, ct)
            : null;

        Product? product;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            product = await readScope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr.ProductRootWarehouses)
                    .Include(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(p => p.Id == parameters.ProductId, ct));
            readScope.Complete();
        }

        if (product == null || product.ProductRoot == null || !product.ProductRoot.IsCurrentlyPublished(DateTime.UtcNow))
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        if (allowedProductRoots != null && !allowedProductRoots.Contains(product.ProductRootId))
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        if (!product.AvailableForPurchase || !product.CanPurchase)
        {
            result.AddErrorMessage("This product is not available for restock notifications.");
            return result;
        }

        var (availableStock, allowsBackorder) = await EvaluateProductAvailabilityAsync(product, allowedWarehouses, ct);
        if (availableStock > 0 || allowsBackorder)
        {
            result.AddErrorMessage("This product is currently available to purchase.");
            return result;
        }

        // Check if an active subscription already exists for this store/product/email
        var stampStoreId = storeContext?.GetStampStoreId();
        var culture = NormalizeCulture(parameters.Culture);
        try
        {
            var outcome = await UpsertActiveSubscriptionAsync(
                stampStoreId,
                product.ProductRootId,
                product.Id,
                email,
                normalizedEmail,
                parameters.CustomerId,
                culture,
                ct);

            result.ResultObject = new BackInStockSubscribeResultDto
            {
                Success = true,
                IsWaitlistEnabled = true,
                AlreadySubscribed = outcome.AlreadyExists,
                Message = outcome.AlreadyExists
                    ? "You're already on the waitlist. We'll email you as soon as it's back in stock."
                    : "You're on the waitlist! We'll email you as soon as this item is back in stock."
            };
            result.AddSuccessMessage(result.ResultObject.Message);
            return result;
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Concurrent duplicate subscription race -> treat as idempotent success
            result.ResultObject = new BackInStockSubscribeResultDto
            {
                Success = true,
                IsWaitlistEnabled = true,
                AlreadySubscribed = true,
                Message = "You're already on the waitlist. We'll email you as soon as it's back in stock."
            };
            result.AddSuccessMessage(result.ResultObject.Message);
            return result;
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> UnsubscribeByTokenAsync(string token, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (!TryUnprotectUnsubscribeToken(token, out var payload))
        {
            result.AddErrorMessage("This unsubscribe link is invalid or has expired.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var found = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var sub = await db.BackInStockSubscriptions
                .FirstOrDefaultAsync(s => s.Id == payload.SubscriptionId, ct);

            if (sub == null || !string.Equals(sub.UnsubscribeNonce, payload.Nonce, StringComparison.Ordinal))
            {
                return false;
            }

            if (sub.Status is BackInStockSubscriptionStatus.Active or BackInStockSubscriptionStatus.Notified)
            {
                sub.Status = BackInStockSubscriptionStatus.Unsubscribed;
                sub.UnsubscribedAtUtc = DateTime.UtcNow;
                sub.UnsubscribeNonce = BackInStockSubscriptionFactory.GenerateNonce();
                await db.SaveChangesAsync(ct);
            }

            return true;
        });
        scope.Complete();

        if (!found)
        {
            result.AddErrorMessage("This unsubscribe link is invalid or has already been used.");
            return result;
        }

        result.ResultObject = true;
        result.AddSuccessMessage("You have been unsubscribed from back-in-stock notifications for this item.");
        return result;
    }

    /// <inheritdoc />
    public async Task<BackInStockSubscriptionDto?> ValidateUnsubscribeTokenAsync(string token, CancellationToken ct = default)
    {
        if (!TryUnprotectUnsubscribeToken(token, out var payload))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var sub = await scope.ExecuteWithContextAsync(async db =>
            await db.BackInStockSubscriptions
                .AsNoTracking()
                .Include(s => s.Product)
                .Include(s => s.ProductRoot)
                .FirstOrDefaultAsync(s => s.Id == payload.SubscriptionId, ct));
        scope.Complete();

        if (sub == null || !string.Equals(sub.UnsubscribeNonce, payload.Nonce, StringComparison.Ordinal))
        {
            return null;
        }

        return MapToDto(sub);
    }

    /// <inheritdoc />
    public async Task<BackInStockProductStatusDto> GetProductStatusAsync(Guid productId, CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (!runtimeSettings.BackInStock.Enabled || productId == Guid.Empty)
        {
            return new BackInStockProductStatusDto
            {
                ProductId = productId,
                IsWaitlistEnabled = runtimeSettings.BackInStock.Enabled,
                CanSubscribe = false,
                IsInStock = false
            };
        }

        var activeStoreId = storeContext?.CurrentStoreId;
        var allowedProductRoots = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedProductRootIdsAsync(activeStoreId.Value, ct)
            : null;
        var allowedWarehouses = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(activeStoreId.Value, ct)
            : null;

        Product? product;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            product = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr.ProductRootWarehouses)
                    .Include(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(p => p.Id == productId, ct));
            scope.Complete();
        }

        if (product == null ||
            product.ProductRoot == null ||
            !product.ProductRoot.IsCurrentlyPublished(DateTime.UtcNow) ||
            (allowedProductRoots != null && !allowedProductRoots.Contains(product.ProductRootId)))
        {
            return new BackInStockProductStatusDto
            {
                ProductId = productId,
                IsWaitlistEnabled = true,
                CanSubscribe = false,
                IsInStock = false
            };
        }

        var (availableStock, allowsBackorder) = await EvaluateProductAvailabilityAsync(product, allowedWarehouses, ct);
        var isInStock = availableStock > 0 || allowsBackorder;

        return new BackInStockProductStatusDto
        {
            ProductId = productId,
            IsWaitlistEnabled = true,
            IsInStock = isInStock,
            CanSubscribe = product.AvailableForPurchase && product.CanPurchase && !isInStock
        };
    }

    /// <inheritdoc />
    public async Task<int> ProcessRestockNotificationsAsync(CancellationToken ct = default)
    {
        if (storeContext?.IsAllStoresScope == true && multiStoreService != null)
        {
            var scopeFilter = storeContext.GetScopeFilter();
            var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
            if (!scopeFilter.IsUnrestrictedAllStores && scopeFilter.AllowedStoreIds != null)
            {
                var allowedStoreIds = scopeFilter.AllowedStoreIds;
                stores = stores
                    .Where(s => allowedStoreIds.Contains(s.Id) || (scopeFilter.AllowedIncludesDefault && s.IsDefault))
                    .ToList();

                if (stores.Count == 0)
                {
                    return 0;
                }
            }

            if (stores.Count > 0)
            {
                var totalNotified = 0;
                foreach (var store in stores)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault, isMultiStoreActive: true))
                    {
                        totalNotified += await ProcessRestockNotificationsForCurrentStoreAsync(ct);
                    }
                }

                return totalNotified;
            }
        }

        return await ProcessRestockNotificationsForCurrentStoreAsync(ct);
    }

    private async Task<int> ProcessRestockNotificationsForCurrentStoreAsync(CancellationToken ct)
    {
        var lockKey = storeContext?.CurrentStoreId ?? Guid.Empty;
        var storeLock = StoreProcessLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await storeLock.WaitAsync(ct);
        try
        {
            return await ProcessRestockNotificationsCoreAsync(ct);
        }
        finally
        {
            storeLock.Release();
        }
    }

    public async Task<int> PurgeFinishedSubscriptionsAsync(
        TimeSpan retentionPeriod,
        CancellationToken ct = default)
    {
        if (retentionPeriod <= TimeSpan.Zero)
        {
            return 0;
        }

        var cutoffUtc = DateTime.UtcNow - retentionPeriod;

        var deletedCount = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var deleted = await scope.ExecuteWriteWithContextAsync(db => db.BackInStockSubscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s =>
                    (s.Status == BackInStockSubscriptionStatus.Notified &&
                     (s.NotifiedAtUtc ?? s.DateCreatedUtc) < cutoffUtc) ||
                    (s.Status == BackInStockSubscriptionStatus.Unsubscribed &&
                     (s.UnsubscribedAtUtc ?? s.DateCreatedUtc) < cutoffUtc) ||
                    (s.Status == BackInStockSubscriptionStatus.Expired &&
                     (s.ExpiredAtUtc ?? s.DateCreatedUtc) < cutoffUtc))
                .ExecuteDeleteAsync(ct));
            scope.Complete();
            return deleted;
        }, logger, "purge finished back-in-stock subscriptions", ct);

        if (deletedCount > 0)
        {
            logger.LogInformation(
                "Purged {Count} finished back-in-stock subscription(s) older than {CutoffUtc:O}",
                deletedCount,
                cutoffUtc);
        }

        return deletedCount;
    }

    private async Task<int> ProcessRestockNotificationsCoreAsync(CancellationToken ct)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var backInStockSettings = runtimeSettings.BackInStock;

        // Purge old finished waitlist entries even when new signups/alerts are disabled
        // so finished customer email addresses do not accumulate indefinitely.
        if (backInStockSettings.FinishedRetentionDays > 0)
        {
            try
            {
                await PurgeFinishedSubscriptionsAsync(
                    TimeSpan.FromDays(Math.Clamp(backInStockSettings.FinishedRetentionDays, 0, 3650)),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error purging finished back-in-stock subscriptions.");
            }
        }

        if (!backInStockSettings.Enabled)
        {
            return 0;
        }

        bool hasEnabledEmailTemplate;
        using (var tplScope = efCoreScopeProvider.CreateScope())
        {
            hasEnabledEmailTemplate = await tplScope.ExecuteWithContextAsync(async db =>
                await db.EmailConfigurations
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, e => e.StoreId)
                    .AnyAsync(e => e.Enabled && e.Topic == Constants.EmailTopics.InventoryBackInStock, ct));
            tplScope.Complete();
        }

        var nowUtc = DateTime.UtcNow;
        var minAvailable = Math.Max(1, backInStockSettings.MinimumAvailableStock);
        var batchSize = Math.Clamp(backInStockSettings.NotificationBatchSize, 1, 1000);
        var maxPerRun = Math.Clamp(backInStockSettings.MaxNotificationsPerRun, 1, 5000);

        // 1. Expire old active subscriptions past retention window
        if (backInStockSettings.ExpireAfterDays > 0)
        {
            var cutoffUtc = nowUtc.AddDays(-backInStockSettings.ExpireAfterDays);
            using var expireScope = efCoreScopeProvider.CreateScope();
            await expireScope.ExecuteWriteWithContextAsync(async db =>
            {
                var expired = await db.BackInStockSubscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Where(s => s.Status == BackInStockSubscriptionStatus.Active && s.DateCreatedUtc < cutoffUtc)
                    .ToListAsync(ct);

                if (expired.Count > 0)
                {
                    foreach (var sub in expired)
                    {
                        sub.Status = BackInStockSubscriptionStatus.Expired;
                        sub.ExpiredAtUtc = nowUtc;
                    }

                    await db.SaveChangesAsync(ct);
                }

                return expired.Count;
            });
            expireScope.Complete();
        }

        // 2. Find distinct products with active waitlist subscribers in this store
        List<Guid> waitingProductIds;
        using (var idsScope = efCoreScopeProvider.CreateScope())
        {
            waitingProductIds = await idsScope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Where(s => s.Status == BackInStockSubscriptionStatus.Active &&
                                s.NotificationAttempts < MaxNotificationAttempts)
                    .Select(s => s.ProductId)
                    .Distinct()
                    .ToListAsync(ct));
            idsScope.Complete();
        }

        if (waitingProductIds.Count == 0)
        {
            return 0;
        }

        var activeStoreId = storeContext?.CurrentStoreId;
        var allowedProductRoots = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedProductRootIdsAsync(activeStoreId.Value, ct)
            : null;
        var allowedWarehouses = activeStoreId.HasValue && multiStoreService != null
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(activeStoreId.Value, ct)
            : null;

        // 3. Load candidate products in bounded chunks and check live availability
        var loadedProducts = new List<Product>();
        foreach (var chunk in waitingProductIds.Chunk(250))
        {
            var chunkIds = chunk.ToList();
            using var prodScope = efCoreScopeProvider.CreateScope();
            var batchProducts = await prodScope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.Id))
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr.ProductRootWarehouses)
                    .Include(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct));
            prodScope.Complete();
            loadedProducts.AddRange(batchProducts);
        }

        var restockedProducts = new List<Product>();
        foreach (var product in loadedProducts)
        {
            if (product.ProductRoot == null ||
                !product.ProductRoot.IsCurrentlyPublished(nowUtc) ||
                !product.AvailableForPurchase ||
                !product.CanPurchase)
            {
                continue;
            }

            if (allowedProductRoots != null && !allowedProductRoots.Contains(product.ProductRootId))
            {
                continue;
            }

            var (availableStock, _) = await EvaluateProductAvailabilityAsync(product, allowedWarehouses, ct);
            if (availableStock >= minAvailable)
            {
                restockedProducts.Add(product);
            }
        }

        if (restockedProducts.Count == 0)
        {
            return 0;
        }

        // Resolve store base URL and optional path prefix once per store batch
        var (baseUrl, storePathPrefix) = await ResolveStorePublicBaseAsync(runtimeSettings, ct);
        var currencyCode = string.IsNullOrWhiteSpace(runtimeSettings.Merchello.StoreCurrencyCode)
            ? "USD"
            : runtimeSettings.Merchello.StoreCurrencyCode;
        var currency = currencyService.GetCurrency(currencyCode);

        // The price that somebody who opens the shop sees first
        var displayContext = new StorefrontDisplayContext(
            currencyCode,
            currency.Symbol,
            currency.DecimalPlaces,
            ExchangeRate: 1m,
            currencyCode,
            DisplayPricesIncTax: runtimeSettings.Merchello.DisplayPricesIncTax || runtimeSettings.Merchello.PricesIncludeTax,
            TaxCountryCode: runtimeSettings.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode,
            TaxRegionCode: null)
        {
            CatalogPricesIncludeTax = runtimeSettings.Merchello.PricesIncludeTax
        };

        var totalNotified = 0;

        foreach (var product in restockedProducts)
        {
            if (ct.IsCancellationRequested || totalNotified >= maxPerRun)
            {
                break;
            }

            var takeCount = Math.Min(batchSize, maxPerRun - totalNotified);
            List<BackInStockSubscription> dueSubscriptions;
            using (var subScope = efCoreScopeProvider.CreateScope())
            {
                dueSubscriptions = await subScope.ExecuteWithContextAsync(async db =>
                    await db.BackInStockSubscriptions
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .Where(s => s.ProductId == product.Id &&
                                    s.Status == BackInStockSubscriptionStatus.Active &&
                                    s.NotificationAttempts < MaxNotificationAttempts)
                        .OrderBy(s => s.DateCreatedUtc)
                        .Take(takeCount)
                        .ToListAsync(ct));
                subScope.Complete();
            }

            if (dueSubscriptions.Count == 0)
            {
                continue;
            }

            var effectivePrice = taxService != null
                ? (await product.GetDisplayPriceAsync(displayContext, taxService, currencyService, ct)).Amount
                : product.GetEffectiveSalePricing(nowUtc).EffectivePrice;
            var formattedPrice = currencyService.FormatAmount(effectivePrice, currencyCode);
            var productName = product.ProductRoot.RootName ?? product.Name ?? "Product";
            var variantName = string.Equals(product.Name, productName, StringComparison.OrdinalIgnoreCase)
                ? null
                : product.Name;
            var productUrl = BuildPublicProductUrl(baseUrl, storePathPrefix, product.ProductRoot.RootUrl, product.Url, product.Default);
            var imageRef = product.Images.FirstOrDefault() ?? product.ProductRoot.RootImages.FirstOrDefault();
            var imageUrl = ResolveAbsoluteImageUrl(baseUrl, imageRef);

            foreach (var subscription in dueSubscriptions)
            {
                if (ct.IsCancellationRequested || totalNotified >= maxPerRun)
                {
                    break;
                }

                var unsubToken = GenerateUnsubscribeToken(subscription);
                var unsubUrl = BuildUnsubscribeUrl(baseUrl, storePathPrefix, unsubToken);

                var notification = new BackInStockNotification(
                    subscription.Id,
                    product.Id,
                    product.ProductRootId,
                    productName,
                    variantName,
                    product.Sku,
                    productUrl,
                    imageUrl,
                    formattedPrice,
                    subscription.Email,
                    subscription.Culture,
                    unsubUrl,
                    subscription.StoreId ?? activeStoreId);

                // Atomically claim the subscription in DB BEFORE external notification dispatch so retries
                // or transient SQLite lock failures after dispatch can NEVER send duplicate customer emails (S01-05).
                var claimedAtUtc = DateTime.UtcNow;
                bool claimed;
                try
                {
                    claimed = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
                    {
                        using var claimScope = efCoreScopeProvider.CreateScope();
                        var updated = await claimScope.ExecuteWriteWithContextAsync(async db =>
                            await db.BackInStockSubscriptions
                                .Where(s => s.Id == subscription.Id &&
                                            s.Status == BackInStockSubscriptionStatus.Active &&
                                            s.NotificationAttempts < MaxNotificationAttempts)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(s => s.Status, BackInStockSubscriptionStatus.Notified)
                                    .SetProperty(s => s.NotifiedAtUtc, claimedAtUtc)
                                    .SetProperty(s => s.NotificationAttempts, s => s.NotificationAttempts + 1)
                                    .SetProperty(s => s.LastError, (string?)null), ct));
                        claimScope.Complete();
                        return updated == 1;
                    }, logger, $"claim back-in-stock subscription {subscription.Id}", ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception claimEx)
                {
                    logger.LogWarning(
                        claimEx,
                        "Failed to claim BackInStockSubscription {SubscriptionId} before dispatch; skipping to avoid duplicates.",
                        subscription.Id);
                    continue;
                }

                if (!claimed)
                {
                    continue;
                }

                try
                {
                    // Publish strictly outside any EFCoreScope
                    await notificationPublisher.PublishAsync(notification, CancellationToken.None);

                    var emailsQueued = notification.State.TryGetValue(EmailsQueuedStateKey, out var eq) && eq is int eqCount ? eqCount : 0;
                    var webhooksQueued = notification.State.TryGetValue(WebhooksQueuedStateKey, out var wq) && wq is int wqCount ? wqCount : 0;
                    var customHandled = notification.State.TryGetValue(BackInStockHandledStateKey, out var bh) && bh is bool handled && handled;

                    if (emailsQueued <= 0 && webhooksQueued <= 0 && !customHandled)
                    {
                        if (!hasEnabledEmailTemplate)
                        {
                            logger.LogWarning(
                                "Skipping marking BackInStockSubscription {SubscriptionId} as Notified because no enabled '{Topic}' email configuration or notification handler dispatched a message. Enable the Back in Stock email template under Merchello > Emails.",
                                subscription.Id,
                                Constants.EmailTopics.InventoryBackInStock);

                            // Revert pre-dispatch claim without burning NotificationAttempts when template is disabled.
                            await TryRevertUnnotifiedClaimAsync(
                                subscription.Id,
                                claimedAtUtc,
                                decrementAttempt: true,
                                lastError: null);
                            break;
                        }

                        // Template is enabled but failed to queue an email -> revert to Active keeping incremented NotificationAttempts so retries happen cleanly.
                        await TryRevertUnnotifiedClaimAsync(
                            subscription.Id,
                            claimedAtUtc,
                            decrementAttempt: false,
                            lastError: "No email delivery was queued for the configured back-in-stock template.");
                        continue;
                    }

                    totalNotified++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to dispatch BackInStockNotification for subscription {SubscriptionId} (product {ProductId}).",
                        subscription.Id,
                        product.Id);

                    var emailsQueued = notification.State.TryGetValue(EmailsQueuedStateKey, out var eq) && eq is int eqCount ? eqCount : 0;
                    var webhooksQueued = notification.State.TryGetValue(WebhooksQueuedStateKey, out var wq) && wq is int wqCount ? wqCount : 0;
                    var customHandled = notification.State.TryGetValue(BackInStockHandledStateKey, out var bh) && bh is bool handled && handled;
                    var errText = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;

                    if (emailsQueued > 0 || webhooksQueued > 0 || customHandled)
                    {
                        // A delivery already occurred before a later handler failed: keep Status = Notified to prevent duplicate emails.
                        totalNotified++;
                        await TryRecordPostDispatchWarningAsync(subscription.Id, errText);
                    }
                    else
                    {
                        await TryRevertUnnotifiedClaimAsync(
                            subscription.Id,
                            claimedAtUtc,
                            decrementAttempt: false,
                            lastError: errText);
                    }
                }
            }
        }

        if (totalNotified > 0)
        {
            logger.LogInformation(
                "BackInStockService dispatched {Count} restock notification(s) across {ProductCount} restocked product(s).",
                totalNotified,
                restockedProducts.Count);
        }

        return totalNotified;
    }

    private async Task TryRevertUnnotifiedClaimAsync(
        Guid subscriptionId,
        DateTime claimedAtUtc,
        bool decrementAttempt,
        string? lastError)
    {
        try
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var revertScope = efCoreScopeProvider.CreateScope();
                await revertScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.BackInStockSubscriptions
                        .FirstOrDefaultAsync(
                            s => s.Id == subscriptionId &&
                                 s.Status == BackInStockSubscriptionStatus.Notified &&
                                 s.NotifiedAtUtc == claimedAtUtc,
                            CancellationToken.None);
                    if (tracked != null)
                    {
                        tracked.Status = BackInStockSubscriptionStatus.Active;
                        tracked.NotifiedAtUtc = null;
                        if (decrementAttempt && tracked.NotificationAttempts > 0)
                        {
                            tracked.NotificationAttempts -= 1;
                        }

                        tracked.LastError = lastError;
                        await db.SaveChangesAsync(CancellationToken.None);
                    }

                    return true;
                });
                revertScope.Complete();
            }, logger, $"revert back-in-stock claim {subscriptionId}", CancellationToken.None);
        }
        catch (Exception dbEx)
        {
            logger.LogWarning(
                dbEx,
                "Failed to revert BackInStockSubscription {SubscriptionId} after non-dispatched notification; isolating from outer job retry.",
                subscriptionId);
        }
    }

    private async Task TryRecordPostDispatchWarningAsync(Guid subscriptionId, string errorText)
    {
        try
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var warnScope = efCoreScopeProvider.CreateScope();
                await warnScope.ExecuteWriteWithContextAsync(async db =>
                {
                    await db.BackInStockSubscriptions
                        .Where(s => s.Id == subscriptionId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.LastError, errorText), CancellationToken.None);
                    return true;
                });
                warnScope.Complete();
            }, logger, $"record back-in-stock post-dispatch warning {subscriptionId}", CancellationToken.None);
        }
        catch (Exception dbEx)
        {
            logger.LogWarning(
                dbEx,
                "Failed to record post-dispatch warning on BackInStockSubscription {SubscriptionId}; keeping Notified status to prevent duplicates.",
                subscriptionId);
        }
    }

    /// <inheritdoc />
    public async Task<BackInStockSubscriptionPageDto> QuerySubscriptionsAsync(
        BackInStockQueryParameters parameters,
        CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var (items, totalCount) = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.BackInStockSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Include(s => s.Product)
                .Include(s => s.ProductRoot)
                .AsQueryable();

            if (parameters.Status.HasValue)
            {
                query = query.Where(s => s.Status == parameters.Status.Value);
            }

            if (parameters.ProductId.HasValue)
            {
                query = query.Where(s => s.ProductId == parameters.ProductId.Value);
            }

            if (parameters.ProductRootId.HasValue)
            {
                query = query.Where(s => s.ProductRootId == parameters.ProductRootId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                var searchEmail = parameters.CanSearchCustomerEmail;
                query = query.Where(s =>
                    (searchEmail && s.NormalizedEmail.Contains(term)) ||
                    (s.Product.Sku != null && s.Product.Sku.ToLower().Contains(term)) ||
                    (s.Product.Name != null && s.Product.Name.ToLower().Contains(term)) ||
                    (s.ProductRoot.RootName != null && s.ProductRoot.RootName.ToLower().Contains(term)));
            }

            var total = await query.CountAsync(ct);
            var rows = await query
                .OrderByDescending(s => s.DateCreatedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return (rows, total);
        });
        scope.Complete();

        var dtos = items.Select(MapToDto).ToList();
        return new BackInStockSubscriptionPageDto(dtos, totalCount, page, pageSize);
    }

    /// <inheritdoc />
    public async Task<BackInStockSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var since30DaysUtc = DateTime.UtcNow.AddDays(-30);

        using var scope = efCoreScopeProvider.CreateScope();
        var summary = await scope.ExecuteWithContextAsync(async db =>
        {
            var baseQuery = db.BackInStockSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId);

            // Load minimal columns for active rows and aggregate in memory (SQLite-safe: avoids ef_min on DateTime)
            var activeRows = await baseQuery
                .Where(s => s.Status == BackInStockSubscriptionStatus.Active)
                .Select(s => new { s.ProductId, s.ProductRootId, s.DateCreatedUtc })
                .ToListAsync(ct);

            var notifiedLast30Days = await baseQuery
                .Where(s => s.Status == BackInStockSubscriptionStatus.Notified &&
                            s.NotifiedAtUtc != null &&
                            s.NotifiedAtUtc >= since30DaysUtc)
                .CountAsync(ct);

            var grouped = activeRows
                .GroupBy(r => new { r.ProductId, r.ProductRootId })
                .Select(g => new
                {
                    g.Key.ProductId,
                    g.Key.ProductRootId,
                    Count = g.Count(),
                    OldestUtc = g.Min(x => x.DateCreatedUtc)
                })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.OldestUtc)
                .ToList();

            var topEntries = grouped.Take(10).ToList();
            var topProductIds = topEntries.Select(e => e.ProductId).ToList();

            var productLookup = topProductIds.Count > 0
                ? await db.Products
                    .AsNoTracking()
                    .Where(p => topProductIds.Contains(p.Id))
                    .Select(p => new
                    {
                        p.Id,
                        p.Name,
                        p.Sku,
                        RootName = p.ProductRoot.RootName
                    })
                    .ToDictionaryAsync(p => p.Id, ct)
                : [];

            var topWaiting = topEntries.Select(e =>
            {
                productLookup.TryGetValue(e.ProductId, out var prod);
                var rootName = prod?.RootName ?? prod?.Name ?? "Product";
                var variantName = prod != null && !string.Equals(prod.Name, rootName, StringComparison.OrdinalIgnoreCase)
                    ? prod.Name
                    : null;
                return new BackInStockWaitingProductDto
                {
                    ProductId = e.ProductId,
                    ProductRootId = e.ProductRootId,
                    ProductName = rootName,
                    VariantName = variantName,
                    Sku = prod?.Sku,
                    ActiveSubscriberCount = e.Count,
                    OldestSubscriptionUtc = e.OldestUtc
                };
            }).ToList();

            var hasEnabledTemplate = await db.EmailConfigurations
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId)
                .AnyAsync(e => e.Enabled && e.Topic == Constants.EmailTopics.InventoryBackInStock, ct);

            return new BackInStockSummaryDto
            {
                IsEnabled = runtimeSettings.BackInStock.Enabled,
                HasEnabledEmailTemplate = hasEnabledTemplate,
                ActiveCount = activeRows.Count,
                NotifiedLast30DaysCount = notifiedLast30Days,
                UniqueProductsWaitingCount = grouped.Count,
                TopWaitingProducts = topWaiting
            };
        });
        scope.Complete();

        return summary;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteSubscriptionAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var sub = await db.BackInStockSubscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);

            if (sub == null)
            {
                return false;
            }

            db.BackInStockSubscriptions.Remove(sub);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        if (!deleted)
        {
            result.AddErrorMessage("Waitlist subscription not found.");
            return result;
        }

        result.ResultObject = true;
        result.AddSuccessMessage("Waitlist subscription removed.");
        return result;
    }

    /// <inheritdoc />
    public string GenerateUnsubscribeToken(BackInStockSubscription subscription)
    {
        var payload = new UnsubscribeTokenPayload(subscription.Id, subscription.UnsubscribeNonce);
        return _unsubscribeProtector.Protect(JsonSerializer.Serialize(payload));
    }

    private bool TryUnprotectUnsubscribeToken(string? token, out UnsubscribeTokenPayload payload)
    {
        payload = default!;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        try
        {
            var json = _unsubscribeProtector.Unprotect(token.Trim());
            var deserialized = JsonSerializer.Deserialize<UnsubscribeTokenPayload>(json);
            if (deserialized == null || deserialized.SubscriptionId == Guid.Empty || string.IsNullOrWhiteSpace(deserialized.Nonce))
            {
                return false;
            }

            payload = deserialized;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(bool AlreadyExists, BackInStockSubscription Subscription)> UpsertActiveSubscriptionAsync(
        Guid? stampStoreId,
        Guid productRootId,
        Guid productId,
        string email,
        string normalizedEmail,
        Guid? customerId,
        string? culture,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var outcome = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var existing = await db.BackInStockSubscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s =>
                    s.ProductId == productId &&
                    s.NormalizedEmail == normalizedEmail &&
                    s.Status == BackInStockSubscriptionStatus.Active, ct);

            if (existing != null)
            {
                var changed = false;
                if (!existing.CustomerId.HasValue && customerId.HasValue)
                {
                    existing.CustomerId = customerId;
                    changed = true;
                }

                if (!string.IsNullOrWhiteSpace(culture) && !string.Equals(existing.Culture, culture, StringComparison.OrdinalIgnoreCase))
                {
                    existing.Culture = culture;
                    changed = true;
                }

                if (changed)
                {
                    await db.SaveChangesAsync(ct);
                }

                return (AlreadyExists: true, Subscription: existing);
            }

            var created = subscriptionFactory.Create(
                stampStoreId,
                productRootId,
                productId,
                email,
                customerId,
                culture);
            db.BackInStockSubscriptions.Add(created);
            await db.SaveChangesAsync(ct);
            return (AlreadyExists: false, Subscription: created);
        });
        scope.Complete();
        return outcome;
    }

    private async Task<(int AvailableStock, bool AllowsBackorder)> EvaluateProductAvailabilityAsync(
        Product product,
        HashSet<Guid>? allowedWarehouses,
        CancellationToken ct)
    {
        if (product.ProductRoot.IsDigitalProduct)
        {
            return (int.MaxValue, false);
        }

        if (product.IsBundle &&
            product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var rootWarehouseIds = product.ProductRoot.ProductRootWarehouses
                .Select(prw => prw.WarehouseId)
                .Where(wid => allowedWarehouses == null || allowedWarehouses.Contains(wid))
                .Distinct()
                .ToList();

            if (rootWarehouseIds.Count == 0)
            {
                return (0, false);
            }

            var totalImmediate = 0;
            var anyBackorder = false;
            foreach (var warehouseId in rootWarehouseIds)
            {
                var capacity = await productBundleService.CalculateBundleStockCapacityAsync(product.Id, warehouseId, ct: ct);
                if (capacity.ImmediateAvailable == int.MaxValue)
                {
                    return (int.MaxValue, false);
                }

                if (capacity.ImmediateAvailable > 0)
                {
                    totalImmediate += capacity.ImmediateAvailable;
                }

                if (capacity.AllowsBackorder)
                {
                    anyBackorder = true;
                }
            }

            return (totalImmediate, anyBackorder);
        }

        // Without a stock record that checkout can use, the variant is out of stock.
        var productWarehouseIds = product.ProductRoot.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToHashSet();
        var relevantWarehouses = product.ProductWarehouses
            .Where(pw => (allowedWarehouses == null || allowedWarehouses.Contains(pw.WarehouseId)) &&
                         SellableStockRule.IsWarehouseOfProduct(pw.WarehouseId, productWarehouseIds))
            .ToList();

        if (relevantWarehouses.Any(pw => !pw.TrackStock))
        {
            return (int.MaxValue, false);
        }

        var available = 0;
        var allowsBackorder = false;
        foreach (var pw in relevantWarehouses)
        {
            var warehouseAvailable = pw.Stock - pw.ReservedStock;
            if (warehouseAvailable > 0)
            {
                available += warehouseAvailable;
            }

            if (pw.AllowBackorder)
            {
                var backordered = Math.Max(0, pw.ReservedStock - pw.Stock);
                if (!pw.BackorderLimit.HasValue || backordered < pw.BackorderLimit.Value)
                {
                    allowsBackorder = true;
                }
            }
        }

        return (available, allowsBackorder);
    }

    private async Task<(string BaseUrl, string PathPrefix)> ResolveStorePublicBaseAsync(
        MerchelloStoreRuntimeSettings runtimeSettings,
        CancellationToken ct)
    {
        var baseUrl = (runtimeSettings.Merchello.Store.WebsiteUrl ?? string.Empty).Trim().TrimEnd('/');
        var pathPrefix = string.Empty;

        if (storeContext?.CurrentStoreId is Guid currentStoreId &&
            currentStoreId != Guid.Empty &&
            multiStoreService != null)
        {
            var store = await multiStoreService.GetStoreByIdAsync(currentStoreId, ct);
            var primaryDomain = store?.Domains?
                .OrderByDescending(d => d.IsPrimary)
                .FirstOrDefault();

            if (primaryDomain != null)
            {
                if (!storeContext.IsDefaultStore && !string.IsNullOrWhiteSpace(primaryDomain.PathPrefix))
                {
                    pathPrefix = "/" + primaryDomain.PathPrefix.Trim().Trim('/');
                }

                if (string.IsNullOrWhiteSpace(baseUrl) &&
                    !string.IsNullOrWhiteSpace(primaryDomain.Hostname) &&
                    primaryDomain.Hostname != "*")
                {
                    baseUrl = $"https://{primaryDomain.Hostname.Trim().TrimEnd('/')}";
                }
            }
        }

        return (baseUrl, pathPrefix);
    }

    private static string BuildPublicProductUrl(
        string baseUrl,
        string storePathPrefix,
        string? rootUrl,
        string? variantUrl,
        bool isDefaultVariant = false)
    {
        var cleanRoot = (rootUrl ?? string.Empty).Trim();
        var cleanVariant = (variantUrl ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(cleanVariant) && IsAbsoluteHttpUrl(cleanVariant))
        {
            return cleanVariant;
        }

        if (string.IsNullOrEmpty(cleanVariant) && IsAbsoluteHttpUrl(cleanRoot))
        {
            return cleanRoot;
        }

        var trimmedRoot = cleanRoot.Trim('/');
        var trimmedVariant = cleanVariant.Trim('/');
        string normalizedSlug;
        if (!string.IsNullOrEmpty(trimmedRoot))
        {
            if (!isDefaultVariant && !string.IsNullOrEmpty(trimmedVariant))
            {
                normalizedSlug = trimmedVariant.StartsWith(trimmedRoot + "/", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(trimmedVariant, trimmedRoot, StringComparison.OrdinalIgnoreCase)
                    ? "/" + trimmedVariant
                    : $"/{trimmedRoot}/{trimmedVariant}";
            }
            else
            {
                normalizedSlug = "/" + trimmedRoot;
            }
        }
        else
        {
            normalizedSlug = "/" + trimmedVariant;
        }

        var path = string.IsNullOrEmpty(storePathPrefix) ||
                   normalizedSlug.StartsWith(storePathPrefix + "/", StringComparison.OrdinalIgnoreCase)
            ? normalizedSlug
            : storePathPrefix + normalizedSlug;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return path;
        }

        return StoreUrlHelper.TryBuildStorefrontUrl(baseUrl, path) ?? (baseUrl + path);
    }

    private static string BuildUnsubscribeUrl(string baseUrl, string storePathPrefix, string token)
    {
        var path = $"{storePathPrefix}/waitlist/unsubscribe?token={Uri.EscapeDataString(token)}";
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return path;
        }

        return StoreUrlHelper.TryBuildStorefrontUrl(baseUrl, path) ?? (baseUrl + path);
    }

    private string? ResolveAbsoluteImageUrl(string baseUrl, string? imageRef)
    {
        if (string.IsNullOrWhiteSpace(imageRef))
        {
            return null;
        }

        var resolved = mediaUrlResolver?.ResolveMediaUrl(imageRef) ?? imageRef.Trim();
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return null;
        }

        if (IsAbsoluteHttpUrl(resolved))
        {
            return resolved;
        }

        return StoreUrlHelper.BuildOriginRootUrl(baseUrl, resolved);
    }

    private static bool IsAbsoluteHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static BackInStockSubscriptionDto MapToDto(BackInStockSubscription sub)
    {
        var productName = sub.ProductRoot?.RootName ?? sub.Product?.Name ?? "Product";
        var variantName = sub.Product != null &&
                          !string.Equals(sub.Product.Name, productName, StringComparison.OrdinalIgnoreCase)
            ? sub.Product.Name
            : null;

        var (statusLabel, statusCss) = sub.Status switch
        {
            BackInStockSubscriptionStatus.Active => ("Waiting", "warning"),
            BackInStockSubscriptionStatus.Notified => ("Notified", "positive"),
            BackInStockSubscriptionStatus.Unsubscribed => ("Unsubscribed", "default"),
            BackInStockSubscriptionStatus.Expired => ("Expired", "default"),
            _ => ("Unknown", "default")
        };

        return new BackInStockSubscriptionDto
        {
            Id = sub.Id,
            ProductRootId = sub.ProductRootId,
            ProductId = sub.ProductId,
            ProductName = productName,
            VariantName = variantName,
            Sku = sub.Product?.Sku,
            Email = sub.Email,
            CustomerId = sub.CustomerId,
            Culture = sub.Culture,
            Status = sub.Status,
            StatusLabel = statusLabel,
            StatusCssClass = statusCss,
            DateCreatedUtc = sub.DateCreatedUtc,
            NotifiedAtUtc = sub.NotifiedAtUtc,
            UnsubscribedAtUtc = sub.UnsubscribedAtUtc,
            ExpiredAtUtc = sub.ExpiredAtUtc,
            NotificationAttempts = sub.NotificationAttempts,
            LastError = sub.LastError
        };
    }

    private static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || email.Contains('\r') || email.Contains('\n'))
        {
            return false;
        }

        try
        {
            var addr = new MailAddress(email);
            return string.Equals(addr.Address, email, StringComparison.OrdinalIgnoreCase) &&
                   addr.Host.Contains('.', StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string? NormalizeCulture(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return null;
        }

        var trimmed = culture.Trim();
        return trimmed.Length > 20 ? trimmed[..20] : trimmed;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        return msg.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Cannot insert duplicate key", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record UnsubscribeTokenPayload(Guid SubscriptionId, string Nonce);
}
