using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Email.Dtos;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

public class AbandonedCheckoutService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<AbandonedCheckoutSettings> settings,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<AbandonedCheckoutService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null,
    IExchangeRateCache? exchangeRateCache = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    AuditTrailEntryFactory? auditTrailEntryFactory = null,
    ITaxProviderManager? taxProviderManager = null) : IAbandonedCheckoutService
{
    public const string LineItemsSnapshotExtendedDataKey = "LineItemsSnapshotJson";
    private const string UnsubscribeProtectorPurpose = "Merchello.AbandonedCheckout.Unsubscribe.v1";
    private const string NotificationsPublishedKey = "NotificationsPublished";
    private const string EmailsQueuedStateKey = "EmailsQueued";
    private const string LastEmailDeliveryIdStateKey = "LastEmailDeliveryId";
    private const string WebhooksQueuedStateKey = "WebhooksQueued";
    private const string RecoveryHandledStateKey = "RecoveryHandled";

    // How many checkouts the background job reads at a time.
    private const int JobBatchSize = 100;

    private static readonly string[] RecoveryEmailStageTopics =
    [
        Constants.EmailTopics.CheckoutAbandonedFirst,
        Constants.EmailTopics.CheckoutAbandonedReminder,
        Constants.EmailTopics.CheckoutAbandonedFinal
    ];

    private static readonly string[] AllRecoveryEmailTopics =
    [
        Constants.EmailTopics.CheckoutAbandoned,
        Constants.EmailTopics.CheckoutAbandonedFirst,
        Constants.EmailTopics.CheckoutAbandonedReminder,
        Constants.EmailTopics.CheckoutAbandonedFinal
    ];

    private readonly AbandonedCheckoutSettings _settings = settings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    // =====================================================
    // Activity Tracking
    // =====================================================

    public async Task TrackCheckoutActivityAsync(Guid basketId, CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        if (!abandonedSettings.Enabled)
        {
            return;
        }

        Basket? basket;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var (hasExisting, loadedBasket) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var exists = await db.AbandonedCheckouts
                    .AsNoTracking()
                    .AnyAsync(ac => ac.BasketId == basketId, ct);

                if (!exists)
                {
                    return (false, (Basket?)null);
                }

                var foundBasket = await db.Baskets
                    .AsNoTracking()
                    .FirstOrDefaultAsync(b => b.Id == basketId, ct);

                return (true, foundBasket);
            });
            readScope.Complete();

            if (!hasExisting)
            {
                return;
            }

            basket = loadedBasket;
        }

        var displaySnapshot = basket != null
            ? await ResolveBasketCurrencyAndTotalAsync(basket, ct)
            : ((decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol, decimal ConversionRate)?)null;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await db.AbandonedCheckouts
                    .FirstOrDefaultAsync(ac => ac.BasketId == basketId, ct);

                if (existing == null)
                {
                    return true;
                }

                UpdateCheckoutFromBasket(existing, basket, email: null, acceptsMarketing: null, displaySnapshot);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }
    }

    public Task TrackCheckoutActivityAsync(Basket basket, string? email = null, CancellationToken ct = default)
        => TrackCheckoutActivityAsync(basket, email, acceptsMarketing: null, ct);

    public async Task TrackCheckoutActivityAsync(
        Basket basket,
        string? email,
        bool? acceptsMarketing,
        CancellationToken ct = default)
    {
        if (AgentBasket.IsAgentBasket(basket))
        {
            // Its buyer hears from the agent. This is the only place where a record starts.
            return;
        }

        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        if (!abandonedSettings.Enabled)
        {
            return;
        }

        var displaySnapshot = await ResolveBasketCurrencyAndTotalAsync(basket, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existing = await db.AbandonedCheckouts
                .FirstOrDefaultAsync(ac => ac.BasketId == basket.Id, ct);

            if (existing != null)
            {
                UpdateCheckoutFromBasket(existing, basket, email, acceptsMarketing, displaySnapshot);
                await db.SaveChangesAsync(ct);
                return true;
            }

            if (string.IsNullOrWhiteSpace(email))
            {
                return true;
            }

            // Create new record only if we have an email
            var abandoned = CreateCheckoutSnapshot(basket, email.Trim(), acceptsMarketing ?? false, displaySnapshot);
            db.AbandonedCheckouts.Add(abandoned);

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                // Another request created the row concurrently; update that row instead.
                db.ChangeTracker.Clear();

                var concurrent = await db.AbandonedCheckouts
                    .FirstOrDefaultAsync(ac => ac.BasketId == basket.Id, ct);

                if (concurrent == null)
                {
                    throw;
                }

                UpdateCheckoutFromBasket(concurrent, basket, email, acceptsMarketing, displaySnapshot);
                await db.SaveChangesAsync(ct);
            }

            return true;
        });
        scope.Complete();
    }

    // =====================================================
    // Query
    // =====================================================

    public async Task<AbandonedCheckoutPageDto> GetPagedAsync(
        AbandonedCheckoutQueryParameters parameters,
        CancellationToken ct = default)
    {
        var (storeCode, storeSymbol) = await ResolveStoreCurrencyAsync(ct);
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var maxRecoveryEmails = Math.Clamp(abandonedSettings.MaxRecoveryEmails, 0, 3);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.AbandonedCheckouts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .WithoutOptOutRecords();
            var isSqlite = db.Database.IsSqlite();

            // Apply filters
            if (parameters.Status.HasValue)
            {
                query = query.Where(ac => ac.Status == parameters.Status.Value);
            }

            if (parameters.FromDate.HasValue)
            {
                query = query.Where(ac => (ac.DateAbandoned ?? ac.DateCreated) >= parameters.FromDate.Value);
            }

            if (parameters.ToDate.HasValue)
            {
                query = query.Where(ac => (ac.DateAbandoned ?? ac.DateCreated) <= parameters.ToDate.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var search = parameters.Search.Trim().ToLower();
                if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(ac =>
                        (ac.Email != null && ac.Email.ToLower().Contains(search)) ||
                        (ac.CustomerName != null && ac.CustomerName.ToLower().Contains(search)));
                }
                else if (Guid.TryParse(search, out var parsedCheckoutId))
                {
                    query = query.Where(ac => ac.Id == parsedCheckoutId);
                }
                else
                {
                    query = query.Where(_ => false);
                }
            }

            if (parameters.MinValue.HasValue)
            {
                // SQLite decimal comparisons can translate to ef_compare, which may be unavailable
                // in some runtime configurations. Cast to double for provider-safe translation.
                if (isSqlite)
                {
                    var minValue = (double)parameters.MinValue.Value;
                    query = query.Where(ac => (double)(ac.BasketTotalInStoreCurrency ?? ac.BasketTotal) >= minValue);
                }
                else
                {
                    query = query.Where(ac => (ac.BasketTotalInStoreCurrency ?? ac.BasketTotal) >= parameters.MinValue.Value);
                }
            }

            // Count before paging
            var totalItems = await query.CountAsync(ct);

            // Apply ordering
            query = parameters.OrderBy switch
            {
                AbandonedCheckoutOrderBy.LastActivity => parameters.Descending
                    ? query.OrderByDescending(ac => ac.LastActivityUtc)
                    : query.OrderBy(ac => ac.LastActivityUtc),
                AbandonedCheckoutOrderBy.Total => parameters.Descending
                    ? (isSqlite
                        ? query.OrderByDescending(ac => (double)(ac.BasketTotalInStoreCurrency ?? ac.BasketTotal))
                        : query.OrderByDescending(ac => ac.BasketTotalInStoreCurrency ?? ac.BasketTotal))
                    : (isSqlite
                        ? query.OrderBy(ac => (double)(ac.BasketTotalInStoreCurrency ?? ac.BasketTotal))
                        : query.OrderBy(ac => ac.BasketTotalInStoreCurrency ?? ac.BasketTotal)),
                AbandonedCheckoutOrderBy.Email => parameters.Descending
                    ? query.OrderByDescending(ac => ac.Email)
                    : query.OrderBy(ac => ac.Email),
                _ => parameters.Descending
                    ? query.OrderByDescending(ac => ac.DateAbandoned ?? ac.DateCreated)
                    : query.OrderBy(ac => ac.DateAbandoned ?? ac.DateCreated)
            };

            // Apply paging
            var skip = (parameters.Page - 1) * parameters.PageSize;
            var items = await query
                .Skip(skip)
                .Take(parameters.PageSize)
                .ToListAsync(ct);

            var dtos = items.Select(item => MapToListItemDto(item, storeCode, storeSymbol, maxRecoveryEmails)).ToList();

            return new AbandonedCheckoutPageDto
            {
                Items = dtos,
                TotalItems = totalItems,
                TotalPages = (int)Math.Ceiling(totalItems / (double)parameters.PageSize),
                CurrentPage = parameters.Page,
                PageSize = parameters.PageSize
            };
        });
        scope.Complete();

        return result;
    }

    public async Task<AbandonedCheckout?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .FirstOrDefaultAsync(ac => ac.Id == id, ct));
        scope.Complete();
        return result;
    }

    public async Task<AbandonedCheckout?> GetDetailByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .Include(ac => ac.Basket)
                .AsNoTracking()
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .FirstOrDefaultAsync(ac => ac.Id == id, ct));
        scope.Complete();
        return result;
    }

    public async Task<AbandonedCheckout?> GetByBasketIdAsync(Guid basketId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .AsNoTracking()
                .FirstOrDefaultAsync(ac => ac.BasketId == basketId, ct));
        scope.Complete();
        return result;
    }

    public async Task<AbandonedCheckout?> GetByRecoveryTokenAsync(string token, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .FirstOrDefaultAsync(ac => ac.RecoveryToken == token, ct));
        scope.Complete();
        return result;
    }

    public async Task<bool> HasValidBasketAsync(Guid basketId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var basket = await scope.ExecuteWithContextAsync(async db =>
            await db.Baskets
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == basketId, ct));
        scope.Complete();

        return basket != null && CountBasketItems(basket) > 0;
    }

    public async Task<List<EmailDeliveryDto>> GetDeliveriesForCheckoutAsync(
        Guid abandonedCheckoutId,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var deliveries = await db.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email &&
                            d.EntityType == "AbandonedCheckout" &&
                            d.EntityId == abandonedCheckoutId)
                .OrderByDescending(d => d.DateCreated)
                .Take(50)
                .ToListAsync(ct);

            if (deliveries.Count == 0)
            {
                return [];
            }

            var configIds = deliveries.Select(d => d.ConfigurationId).Distinct().ToList();
            var configNames = await db.EmailConfigurations
                .AsNoTracking()
                .Where(c => configIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

            return deliveries.Select(d => MapToEmailDeliveryDto(d, configNames.GetValueOrDefault(d.ConfigurationId))).ToList();
        });
        scope.Complete();
        return result;
    }

    // =====================================================
    // Status Management
    // =====================================================

    public async Task MarkAsRecoveredAsync(Guid id, CancellationToken ct = default)
    {
        AbandonedCheckout? abandoned;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            abandoned = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Once only, and an order or an expired link stays what it is.
                var now = DateTime.UtcNow;
                var updated = await db.AbandonedCheckouts
                    .Where(ac => ac.Id == id &&
                                 (ac.Status == AbandonedCheckoutStatus.Active || ac.Status == AbandonedCheckoutStatus.Abandoned))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(ac => ac.Status, AbandonedCheckoutStatus.Recovered)
                        .SetProperty(ac => ac.DateRecovered, ac => ac.DateRecovered ?? now), ct);
                return updated == 0
                    ? null
                    : await db.AbandonedCheckouts.AsNoTracking().FirstOrDefaultAsync(ac => ac.Id == id, ct);
            });
            scope.Complete();
        }

        if (abandoned != null)
        {
            await notificationPublisher.PublishAsync(
                new CheckoutRecoveredNotification(
                    abandoned.Id,
                    abandoned.BasketId,
                    abandoned.Email,
                    abandoned.BasketTotal,
                    abandoned.DateAbandoned ?? abandoned.DateCreated,
                    abandoned.CurrencyCode),
                ct);
        }
    }

    public async Task MarkAsConvertedAsync(Guid id, Guid invoiceId, CancellationToken ct = default)
    {
        var statusChanged = false;

        AbandonedCheckout? abandoned;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            abandoned = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var record = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.Id == id, ct);
                if (record == null) return null;

                if (record.Status == AbandonedCheckoutStatus.Converted)
                {
                    if (record.RecoveredInvoiceId != invoiceId)
                    {
                        logger.LogWarning(
                            "Abandoned checkout {CheckoutId} already converted to invoice {ExistingInvoiceId}. Ignoring duplicate conversion to {NewInvoiceId}.",
                            id,
                            record.RecoveredInvoiceId,
                            invoiceId);
                    }

                    return record;
                }

                record.Status = AbandonedCheckoutStatus.Converted;
                record.DateConverted = DateTime.UtcNow;
                record.RecoveredInvoiceId = invoiceId;

                await db.SaveChangesAsync(ct);
                statusChanged = true;
                return record;
            });
            scope.Complete();
        }

        if (abandoned != null && statusChanged)
        {
            await notificationPublisher.PublishAsync(
                new CheckoutRecoveryConvertedNotification(
                    abandoned.Id,
                    invoiceId,
                    abandoned.Email,
                    abandoned.BasketTotal,
                    abandoned.DateAbandoned ?? abandoned.DateCreated,
                    abandoned.DateRecovered ?? DateTime.UtcNow,
                    abandoned.CurrencyCode),
                ct);
        }
    }

    public async Task CompleteCheckoutForBasketAsync(
        Guid? basketId,
        Guid invoiceId,
        Guid? customerId,
        string? email,
        CancellationToken ct = default)
    {
        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        if (!basketId.HasValue && !customerId.HasValue && normalizedEmail == null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        CheckoutRecoveryConvertedNotification? conversionNotification = await TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                CheckoutRecoveryConvertedNotification? localNotification = null;
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var openRecords = await db.AbandonedCheckouts
                        .ApplyStoreScope(storeContext, ac => ac.StoreId)
                        .Where(ac =>
                            (ac.Status == AbandonedCheckoutStatus.Active ||
                             ac.Status == AbandonedCheckoutStatus.Abandoned ||
                             ac.Status == AbandonedCheckoutStatus.Recovered) &&
                            ((basketId.HasValue && ac.BasketId == basketId.Value) ||
                             (customerId.HasValue && ac.CustomerId == customerId.Value) ||
                             (normalizedEmail != null && ac.Email != null && ac.Email.ToLower() == normalizedEmail)))
                        .ToListAsync(ct);

                    if (openRecords.Count == 0)
                    {
                        return true;
                    }

                    // Identify the single primary genuinely abandoned checkout to attribute this conversion to
                    // (preferring exact basketId, otherwise the most recently abandoned match for this buyer)
                    // so sibling abandoned carts are suppressed without double-counting conversions or value.
                    var abandonedCandidates = openRecords
                        .Where(r => r.DateAbandoned.HasValue ||
                                    r.Status is AbandonedCheckoutStatus.Abandoned or AbandonedCheckoutStatus.Recovered)
                        .ToList();

                    var primaryConverted = (basketId.HasValue
                            ? abandonedCandidates.FirstOrDefault(r => r.BasketId == basketId.Value)
                            : null)
                        ?? abandonedCandidates
                            .OrderByDescending(r => r.DateAbandoned ?? r.DateCreated)
                            .FirstOrDefault();

                    foreach (var record in openRecords)
                    {
                        var wasEverAbandoned = record.DateAbandoned.HasValue ||
                                               record.Status is AbandonedCheckoutStatus.Abandoned or AbandonedCheckoutStatus.Recovered;

                        if (!wasEverAbandoned)
                        {
                            // Never abandoned: delete tracking row so normal completed orders never pollute abandonment stats
                            // or fire CheckoutRecoveryConvertedNotification. An opt-out on it stays.
                            var openRecord = db.AbandonedCheckouts.Where(ac => ac.Id == record.Id);
                            if (await openRecord.WhereOptedOut().ReduceToOptOutAsync(now, ct) == 0)
                            {
                                db.AbandonedCheckouts.Remove(record);
                            }

                            continue;
                        }

                        if (primaryConverted != null && record.Id == primaryConverted.Id)
                        {
                            record.Status = AbandonedCheckoutStatus.Converted;
                            record.DateConverted = now;
                            record.RecoveredInvoiceId = invoiceId;
                        }
                        else
                        {
                            // Suppress sibling abandoned carts for the same customer/email so they stop sending
                            // recovery emails without double-counting conversions or recovered value.
                            record.Status = AbandonedCheckoutStatus.Expired;
                            record.DateExpired = now;
                            record.RecoveryToken = null;
                            record.RecoveryTokenExpiresUtc = null;
                        }
                    }

                    await db.SaveChangesAsync(ct);

                    if (primaryConverted != null)
                    {
                        localNotification = new CheckoutRecoveryConvertedNotification(
                            primaryConverted.Id,
                            invoiceId,
                            primaryConverted.Email,
                            primaryConverted.BasketTotal,
                            primaryConverted.DateAbandoned ?? primaryConverted.DateCreated,
                            primaryConverted.DateRecovered ?? now,
                            primaryConverted.CurrencyCode);
                    }

                    return true;
                });
                scope.Complete();
                return localNotification;
            }, logger, "complete abandoned checkout for basket", ct);

        if (conversionNotification != null)
        {
            await notificationPublisher.PublishAsync(conversionNotification, ct);
        }
    }

    public async Task<CrudResult<bool>> ExpireAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var record = await db.AbandonedCheckouts
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .FirstOrDefaultAsync(ac => ac.Id == id, ct);
            if (record == null)
            {
                result.AddErrorMessage("Abandoned checkout not found.");
                return false;
            }

            if (record.Status == AbandonedCheckoutStatus.Converted)
            {
                result.AddErrorMessage("Cannot expire a checkout that has already been converted.");
                return false;
            }

            if (record.Status == AbandonedCheckoutStatus.Expired)
            {
                result.ResultObject = true;
                return true;
            }

            record.Status = AbandonedCheckoutStatus.Expired;
            record.DateExpired = DateTime.UtcNow;
            record.RecoveryToken = null;
            record.RecoveryTokenExpiresUtc = null;

            await db.SaveChangesAsync(ct);
            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    public async Task<bool> MarkRecoveryEmailSentAsync(Guid id, DateTime? sentUtc = null, CancellationToken ct = default)
    {
        var when = sentUtc ?? DateTime.UtcNow;

        return await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var record = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.Id == id, ct);
                if (record == null) return false;

                record.RecoveryEmailsSent++;
                record.LastRecoveryEmailSentUtc = when;
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();

            return updated;
        }, logger, $"mark recovery email sent {id}", ct);
    }

    public async Task<CrudResult<ResendRecoveryEmailResultDto>> ResendRecoveryEmailAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<ResendRecoveryEmailResultDto>();

        // Authorize the lookup under the caller's scope first (a restricted All Stores user must not reach other stores).
        var checkout = await GetDetailByIdAsync(id, ct);
        if (checkout == null)
        {
            result.AddErrorMessage("Abandoned checkout not found.");
            return result;
        }

        // Then enter the checkout's own store scope (synchronously, in this method) so settings, currency,
        // the email configuration check and the recovery/unsubscribe links never come from the All Stores anchor store.
        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(checkout.StoreId, multiStoreService, ct);
        using var checkoutStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        var (storeCode, storeSymbol) = await ResolveStoreCurrencyAsync(ct);
        var maxRecoveryEmails = Math.Clamp(abandonedSettings.MaxRecoveryEmails, 0, 3);

        if (checkout.Status != AbandonedCheckoutStatus.Abandoned)
        {
            result.AddErrorMessage("Can only resend recovery emails for abandoned checkouts.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(checkout.Email))
        {
            result.AddErrorMessage("No email address is associated with this checkout.");
            return result;
        }

        var suppressionReason = await EvaluateRecoverySuppressionAsync(checkout, abandonedSettings, ct);
        if (suppressionReason != null)
        {
            result.AddErrorMessage(suppressionReason);
            return result;
        }

        if (checkout.BasketId == null)
        {
            result.AddErrorMessage("The basket for this checkout no longer exists.");
            return result;
        }

        if ((await LoadOrdersOfBuyersAsync([checkout], ct)).FirstOrDefault(o => o.IsFrom(checkout)) is { } order)
        {
            await CompleteCheckoutForBasketAsync(checkout.BasketId, order.InvoiceId, checkout.CustomerId, checkout.Email, ct);
            result.AddErrorMessage("This customer has already placed an order.");
            return result;
        }

        if ((await LoadQuoteProblemsAsync([checkout], ct)).GetValueOrDefault(checkout.Id) is { } quoteProblem)
        {
            result.AddErrorMessage(quoteProblem);
            return result;
        }

        if (maxRecoveryEmails <= 0 || checkout.RecoveryEmailsSent >= maxRecoveryEmails)
        {
            result.AddErrorMessage($"Maximum recovery emails ({maxRecoveryEmails}) have already been sent for this checkout.");
            return result;
        }

        var stageTopic = GetStageTopicForSentCount(checkout.RecoveryEmailsSent);

        bool hasEnabledConfig;
        using (var configScope = efCoreScopeProvider.CreateScope())
        {
            hasEnabledConfig = await configScope.ExecuteWithContextAsync(async db =>
                await db.EmailConfigurations
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, c => c.StoreId)
                    .AnyAsync(c => c.Enabled && c.Topic == stageTopic, ct));
            configScope.Complete();
        }

        if (!hasEnabledConfig)
        {
            result.AddErrorMessage(
                $"No enabled email configuration found for topic '{stageTopic}'. Create or enable one under Merchello > Emails.");
            return result;
        }

        var recoveryLink = await GenerateRecoveryLinkAsync(id, forceRegenerate: false, ct);
        var sequenceNumber = Math.Min(checkout.RecoveryEmailsSent + 1, 3);

        CheckoutAbandonedNotificationBase notification = checkout.RecoveryEmailsSent switch
        {
            0 => BuildNotification<CheckoutAbandonedFirstNotification>(checkout, 1, abandonedSettings, storeSettings, storeCode, storeSymbol, recoveryLink),
            1 => BuildNotification<CheckoutAbandonedReminderNotification>(checkout, 2, abandonedSettings, storeSettings, storeCode, storeSymbol, recoveryLink),
            _ => BuildNotification<CheckoutAbandonedFinalNotification>(checkout, sequenceNumber, abandonedSettings, storeSettings, storeCode, storeSymbol, recoveryLink)
        };

        if (await SendRecoveryStageAsync(checkout, notification, isTopicConfigured: true, ct) == null)
        {
            result.AddErrorMessage("This checkout has just changed, or its email was already sent. Reload it and try again.");
            return result;
        }

        Guid? deliveryId = notification.State.TryGetValue(LastEmailDeliveryIdStateKey, out var idObj) && idObj is Guid g
            ? g
            : null;

        result.ResultObject = new ResendRecoveryEmailResultDto
        {
            Success = true,
            Message = "Recovery email queued.",
            RecoveryEmailsSent = checkout.RecoveryEmailsSent + 1,
            DeliveryId = deliveryId
        };
        return result;
    }

    // =====================================================
    // Recovery & Unsubscribe
    // =====================================================

    public async Task<(bool Found, Guid? StoreId)> TryGetStoreIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var match = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .AsNoTracking()
                .Where(ac => ac.Id == id)
                .Select(ac => new { ac.StoreId })
                .FirstOrDefaultAsync(ct));
        scope.Complete();

        return match != null ? (true, match.StoreId) : (false, null);
    }

    /// <summary>
    /// Resolves the owning store of an abandoned checkout the CALLER is allowed to see
    /// (unlike <see cref="TryGetStoreIdAsync"/>, this applies the ambient store scope filter).
    /// </summary>
    private async Task<(bool Found, Guid? StoreId)> TryGetScopedStoreIdAsync(Guid id, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var match = await scope.ExecuteWithContextAsync(async db =>
            await db.AbandonedCheckouts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .Where(ac => ac.Id == id)
                .Select(ac => new { ac.StoreId })
                .FirstOrDefaultAsync(ct));
        scope.Complete();

        return match != null ? (true, match.StoreId) : (false, null);
    }

    public async Task<string?> GetExistingRecoveryLinkAsync(Guid id, CancellationToken ct = default)
    {
        string? token;
        Guid? checkoutStoreId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (token, checkoutStoreId) = await scope.ExecuteWithContextAsync(async db =>
            {
                var record = await db.AbandonedCheckouts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .Where(ac => ac.Id == id)
                    .Select(ac => new
                    {
                        ac.StoreId,
                        ac.Status,
                        ac.BasketId,
                        ac.RecoveryToken,
                        ac.RecoveryTokenExpiresUtc
                    })
                    .FirstOrDefaultAsync(ct);

                if (record == null ||
                    record.Status is AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired ||
                    !record.BasketId.HasValue ||
                    string.IsNullOrWhiteSpace(record.RecoveryToken) ||
                    !record.RecoveryTokenExpiresUtc.HasValue ||
                    record.RecoveryTokenExpiresUtc.Value <= DateTime.UtcNow)
                {
                    return ((string?)null, (Guid?)null);
                }

                return (record.RecoveryToken, record.StoreId);
            });
            scope.Complete();
        }

        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        // Build the link on the checkout's own store (All Stores mode anchors the ambient context on another store).
        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(checkoutStoreId, multiStoreService, ct);
        using var checkoutStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        return BuildRecoveryLink(token, abandonedSettings, storeSettings);
    }

    public Task<string> GenerateRecoveryLinkAsync(Guid id, CancellationToken ct = default)
        => GenerateRecoveryLinkAsync(id, forceRegenerate: false, ct);

    public async Task<string> GenerateRecoveryLinkAsync(Guid id, bool forceRegenerate, CancellationToken ct = default)
    {
        // In All Stores mode, authorize the lookup under the caller's scope first, then enter the checkout's own store
        // scope (synchronously, in this method) so the expiry, URL base and website URL are that store's. A single-store
        // scope already is the checkout's store (the scoped query below cannot see any other store's checkout).
        (Guid StoreId, string? StoreKey, bool IsDefault)? storeScopeTarget = null;
        if (storeContext?.IsAllStoresScope == true)
        {
            var (found, checkoutStoreId) = await TryGetScopedStoreIdAsync(id, ct);
            if (!found)
            {
                throw new InvalidOperationException($"Abandoned checkout {id} not found");
            }

            storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(checkoutStoreId, multiStoreService, ct);
        }

        using var checkoutStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var (token, invalidReason) = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var record = await db.AbandonedCheckouts
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .FirstOrDefaultAsync(ac => ac.Id == id, ct);
            if (record == null)
            {
                return ((string?)null, (string?)null);
            }

            if (forceRegenerate)
            {
                if (record.Status is AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired)
                {
                    return ((string?)null, $"Cannot regenerate recovery link for a {record.Status.ToString().ToLowerInvariant()} checkout.");
                }

                if (record.BasketId == null)
                {
                    return ((string?)null, "Cannot regenerate recovery link because the basket no longer exists.");
                }
            }

            // Rotate token and extend expiry when forced, missing, missing expiry, or expired
            if (forceRegenerate ||
                string.IsNullOrEmpty(record.RecoveryToken) ||
                !record.RecoveryTokenExpiresUtc.HasValue ||
                record.RecoveryTokenExpiresUtc.Value < DateTime.UtcNow)
            {
                record.RecoveryToken = GenerateRecoveryToken();
                record.RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(abandonedSettings.RecoveryExpiryDays);
                await db.SaveChangesAsync(ct);
            }

            return (record.RecoveryToken, (string?)null);
        });
        scope.Complete();

        if (!string.IsNullOrEmpty(invalidReason))
        {
            throw new InvalidOperationException(invalidReason);
        }

        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException($"Abandoned checkout {id} not found");
        }

        return BuildRecoveryLink(token, abandonedSettings, storeSettings);
    }

    public async Task<CrudResult<Basket>> ValidateRecoveryTokenAsync(string token, CancellationToken ct = default)
    {
        var result = new CrudResult<Basket>();

        Basket? basket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            basket = await scope.ExecuteWithContextAsync(async db =>
            {
                var abandoned = await db.AbandonedCheckouts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .FirstOrDefaultAsync(ac => ac.RecoveryToken == token, ct);

                if (abandoned == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Invalid recovery link",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (abandoned.RecoveryTokenExpiresUtc < DateTime.UtcNow ||
                    abandoned.Status == AbandonedCheckoutStatus.Expired)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This recovery link has expired",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (abandoned.Status == AbandonedCheckoutStatus.Converted)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This checkout has already been completed",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                var existingBasket = abandoned.BasketId.HasValue
                    ? await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == abandoned.BasketId.Value, ct)
                    : null;

                if (existingBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "The basket for this checkout no longer exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (await GetQuoteProblemAsync(db, existingBasket, ct) is { } quoteProblem)
                {
                    result.AddErrorMessage(quoteProblem);
                    return null;
                }

                // Apply address/currency snapshots in-memory only (read-only preview — no DB mutation or status flip)
                RestoreAddressAndCurrencySnapshots(abandoned, existingBasket);
                return existingBasket;
            });
            scope.Complete();
        }

        if (basket != null)
        {
            result.ResultObject = basket;
        }

        return result;
    }

    public async Task<CrudResult<Basket>> RestoreBasketFromRecoveryAsync(string token, CancellationToken ct = default)
    {
        var result = new CrudResult<Basket>();
        CheckoutRecoveredNotification? recoveredNotification = null;

        Basket? basket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            basket = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var abandoned = await db.AbandonedCheckouts
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .FirstOrDefaultAsync(ac => ac.RecoveryToken == token, ct);

                if (abandoned == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Invalid recovery link",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (abandoned.RecoveryTokenExpiresUtc < DateTime.UtcNow ||
                    abandoned.Status == AbandonedCheckoutStatus.Expired)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This recovery link has expired",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (abandoned.Status == AbandonedCheckoutStatus.Converted)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This checkout has already been completed",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                var existingBasket = abandoned.BasketId.HasValue
                    ? await db.Baskets.FirstOrDefaultAsync(b => b.Id == abandoned.BasketId.Value, ct)
                    : null;

                if (existingBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "The basket for this checkout no longer exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (await GetQuoteProblemAsync(db, existingBasket, ct) is { } quoteProblem)
                {
                    result.AddErrorMessage(quoteProblem);
                    return null;
                }

                // Restore addresses and currency from the abandoned checkout snapshot. What an agent filled in stays.
                if (!AgentBasket.IsAgentBasket(existingBasket))
                {
                    RestoreAddressAndCurrencySnapshots(abandoned, existingBasket);
                }

                // Mark as recovered once (idempotent when link is reopened) while preserving DateAbandoned & RecoveryEmailsSent
                if (abandoned.Status != AbandonedCheckoutStatus.Recovered)
                {
                    abandoned.Status = AbandonedCheckoutStatus.Recovered;
                    abandoned.DateRecovered ??= DateTime.UtcNow;
                    recoveredNotification = new CheckoutRecoveredNotification(
                        abandoned.Id,
                        abandoned.BasketId,
                        abandoned.Email,
                        abandoned.BasketTotal,
                        abandoned.DateAbandoned ?? abandoned.DateCreated,
                        abandoned.CurrencyCode);
                }

                abandoned.LastActivityUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                return existingBasket;
            });
            scope.Complete();
        }

        if (basket != null)
        {
            result.ResultObject = basket;

            if (recoveredNotification != null)
            {
                await notificationPublisher.PublishAsync(recoveredNotification, ct);
            }
        }

        return result;
    }

    private static async Task<string?> GetQuoteProblemAsync(MerchelloDbContext db, Basket basket, CancellationToken ct) =>
        QuotedBasket.IsQuote(basket)
            ? QuoteAvailability.GetProblem(
                await db.DraftOrders.AsNoTracking().FirstOrDefaultAsync(d => d.Id == QuotedBasket.GetDraftOrderId(basket), ct))
            : null;

    public async Task<AbandonedCheckoutUnsubscribeResult> UnsubscribeAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new AbandonedCheckoutUnsubscribeResult
            {
                Success = false,
                Status = AbandonedCheckoutUnsubscribeStatus.MissingToken,
                Message = "This unsubscribe link is missing a valid token."
            };
        }

        if (dataProtectionProvider == null)
        {
            return new AbandonedCheckoutUnsubscribeResult
            {
                Success = false,
                Status = AbandonedCheckoutUnsubscribeStatus.Invalid,
                Message = "Invalid or expired unsubscribe link."
            };
        }

        Guid? checkoutId;
        string? email;
        try
        {
            var protector = dataProtectionProvider.CreateProtector(UnsubscribeProtectorPurpose);
            var json = protector.Unprotect(token.Trim());
            using var doc = JsonDocument.Parse(json);
            checkoutId = doc.RootElement.TryGetProperty("checkoutId", out var idEl) &&
                         Guid.TryParse(idEl.GetString(), out var parsedId)
                ? parsedId
                : null;
            email = doc.RootElement.TryGetProperty("email", out var emailEl)
                ? emailEl.GetString()?.Trim().ToLowerInvariant()
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            logger.LogWarning("Rejected invalid abandoned-checkout unsubscribe token.");
            return new AbandonedCheckoutUnsubscribeResult
            {
                Success = false,
                Status = AbandonedCheckoutUnsubscribeStatus.Invalid,
                Message = "Invalid or expired unsubscribe link."
            };
        }

        if (!checkoutId.HasValue && string.IsNullOrWhiteSpace(email))
        {
            return new AbandonedCheckoutUnsubscribeResult
            {
                Success = false,
                Status = AbandonedCheckoutUnsubscribeStatus.Invalid,
                Message = "Invalid or expired unsubscribe link."
            };
        }

        var now = DateTime.UtcNow;
        var updatedCount = 0;
        List<Customer> optedOutCustomers = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updatedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var matches = await db.AbandonedCheckouts
                    .Where(ac =>
                        (checkoutId.HasValue && ac.Id == checkoutId.Value) ||
                        (!string.IsNullOrWhiteSpace(email) && ac.Email != null && ac.Email.ToLower() == email))
                    .ToListAsync(ct);

                var count = 0;
                var hasChanges = false;
                var matchedCustomerIds = new HashSet<Guid>();
                var matchedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(email))
                {
                    matchedEmails.Add(email);
                }

                if (!string.IsNullOrWhiteSpace(email) && !matches.Exists(record => EmailAddressMatch.IsSame(record.Email, email)))
                {
                    // The cart is gone, but the confirmation has to be true for the next one
                    db.AbandonedCheckouts.Add(CartEmailOptOuts.Create(email, storeContext?.GetStampStoreId(), now));
                    count++;
                    hasChanges = true;
                }

                foreach (var record in matches)
                {
                    if (record.CustomerId.HasValue)
                    {
                        matchedCustomerIds.Add(record.CustomerId.Value);
                    }

                    if (!string.IsNullOrWhiteSpace(record.Email))
                    {
                        matchedEmails.Add(record.Email.Trim().ToLowerInvariant());
                    }

                    if (!record.IsUnsubscribed)
                    {
                        record.IsUnsubscribed = true;
                        record.DateUnsubscribedUtc = now;
                        record.AcceptsMarketing = false;
                        count++;
                        hasChanges = true;
                    }
                    else if (record.AcceptsMarketing)
                    {
                        record.AcceptsMarketing = false;
                        hasChanges = true;
                    }
                }

                // Propagate cart-recovery unsubscribe to matching non-anonymized Customer records
                // so GDPR marketing consent stays consistent across the system.
                if (matchedCustomerIds.Count > 0 || matchedEmails.Count > 0)
                {
                    var customerIdList = matchedCustomerIds.ToList();
                    var normalizedEmailList = matchedEmails.Select(e => e.ToLowerInvariant()).ToList();

                    var matchingCustomers = await db.Customers
                        .Where(c => !c.IsAnonymized &&
                                    ((customerIdList.Count > 0 && customerIdList.Contains(c.Id)) ||
                                     (normalizedEmailList.Count > 0 && normalizedEmailList.Contains(c.Email.ToLower()))))
                        .ToListAsync(ct);

                    foreach (var customer in matchingCustomers)
                    {
                        if (customer.AcceptsMarketing || customer.MarketingOptInLevel != MarketingOptInLevel.Unknown)
                        {
                            var prevAccepts = customer.AcceptsMarketing;
                            var prevLevel = customer.MarketingOptInLevel;
                            var consentNow = customer.AcceptsMarketingUpdatedAtUtc.HasValue &&
                                             now.Ticks <= customer.AcceptsMarketingUpdatedAtUtc.Value.Ticks
                                ? new DateTime(customer.AcceptsMarketingUpdatedAtUtc.Value.Ticks + TimeSpan.TicksPerMillisecond, DateTimeKind.Utc)
                                : now;

                            customer.AcceptsMarketing = false;
                            customer.AcceptsMarketingUpdatedAtUtc = consentNow;
                            customer.MarketingConsentSource = Constants.MarketingConsentSources.AbandonedCheckoutUnsubscribe;
                            customer.MarketingOptInLevel = MarketingOptInLevel.Unknown;
                            customer.DateUpdated = consentNow;
                            optedOutCustomers.Add(customer);
                            hasChanges = true;

                            if (auditTrailEntryFactory != null)
                            {
                                var auditStoreId = matches.FirstOrDefault(r => r.StoreId.HasValue)?.StoreId
                                    ?? storeContext?.GetStampStoreId();
                                db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                                {
                                    StoreId = auditStoreId,
                                    EntityType = "Customer",
                                    EntityId = customer.Id,
                                    EntityReference = customer.Email,
                                    Action = AuditAction.Updated,
                                    ActionDescription = $"Marketing consent withdrawn via abandoned-cart unsubscribe: {prevAccepts} ({prevLevel}) -> False (Unknown).",
                                    Source = "MarketingConsent",
                                    ExtendedData = new Dictionary<string, object>
                                    {
                                        ["previousAcceptsMarketing"] = prevAccepts,
                                        ["newAcceptsMarketing"] = false,
                                        ["previousOptInLevel"] = prevLevel.ToString(),
                                        ["newOptInLevel"] = MarketingOptInLevel.Unknown.ToString(),
                                        ["consentSource"] = Constants.MarketingConsentSources.AbandonedCheckoutUnsubscribe
                                    }
                                }));
                            }
                        }
                    }
                }

                if (hasChanges)
                {
                    await db.SaveChangesAsync(ct);
                }

                return count;
            });
            scope.Complete();
        }

        foreach (var optedOutCustomer in optedOutCustomers)
        {
            try
            {
                await notificationPublisher.PublishAsync(new CustomerSavedNotification(optedOutCustomer), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to publish CustomerSavedNotification after cart-recovery unsubscribe for customer {CustomerId}.",
                    optedOutCustomer.Id);
            }
        }

        return new AbandonedCheckoutUnsubscribeResult
        {
            Success = true,
            Status = AbandonedCheckoutUnsubscribeStatus.Unsubscribed,
            Email = email,
            MaskedEmail = MaskEmail(email),
            UpdatedCount = updatedCount,
            Message = "You have been unsubscribed from cart reminder emails."
        };
    }

    // =====================================================
    // Analytics
    // =====================================================

    public async Task<AbandonedCheckoutStatsDto> GetStatsAsync(
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        var (currencyCode, currencySymbol) = await ResolveStoreCurrencyAsync(ct);
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var maxRecoveryEmails = Math.Clamp(abandonedSettings.MaxRecoveryEmails, 0, 3);

        List<(AbandonedCheckoutStatus Status, decimal BasketTotal, decimal? BasketTotalInStoreCurrency, string? CurrencyCode)> rows = [];
        var hasEnabledRecoveryEmails = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.AbandonedCheckouts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .WithoutOptOutRecords();

                if (from.HasValue)
                {
                    query = query.Where(ac => (ac.DateAbandoned ?? ac.DateCreated) >= from.Value);
                }

                if (to.HasValue)
                {
                    query = query.Where(ac => (ac.DateAbandoned ?? ac.DateCreated) <= to.Value);
                }

                // Include Abandoned, Recovered, Converted (genuinely abandoned/recovered), AND Expired in denominator
                // so historical conversion rates remain accurate after the 30-day expiry window.
                var projected = await query
                    .Where(ac =>
                        ac.Status == AbandonedCheckoutStatus.Abandoned ||
                        ac.Status == AbandonedCheckoutStatus.Recovered ||
                        ac.Status == AbandonedCheckoutStatus.Expired ||
                        (ac.Status == AbandonedCheckoutStatus.Converted &&
                         (ac.DateAbandoned != null || ac.DateRecovered != null)))
                    .Select(ac => new
                    {
                        ac.Status,
                        ac.BasketTotal,
                        ac.BasketTotalInStoreCurrency,
                        ac.CurrencyCode
                    })
                    .ToListAsync(ct);

                rows = projected
                    .Select(x => (x.Status, x.BasketTotal, x.BasketTotalInStoreCurrency, x.CurrencyCode))
                    .ToList();

                hasEnabledRecoveryEmails = await db.EmailConfigurations
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, c => c.StoreId)
                    .AnyAsync(c => c.Enabled && AllRecoveryEmailTopics.Contains(c.Topic), ct);

                return true;
            });
            scope.Complete();
        }

        // Resolve exchange rates once per distinct legacy currency lacking BasketTotalInStoreCurrency
        var legacyRates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (exchangeRateCache != null)
        {
            var legacyCurrencies = rows
                .Where(r => !r.BasketTotalInStoreCurrency.HasValue &&
                            !string.IsNullOrWhiteSpace(r.CurrencyCode) &&
                            !string.Equals(r.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.CurrencyCode!.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var foreignCode in legacyCurrencies)
            {
                var rate = await exchangeRateCache.GetRateAsync(foreignCode, currencyCode, ct);
                if (rate is > 0m)
                {
                    legacyRates[foreignCode] = rate.Value;
                }
            }
        }

        decimal ResolveStoreAmount((AbandonedCheckoutStatus Status, decimal BasketTotal, decimal? BasketTotalInStoreCurrency, string? CurrencyCode) row)
        {
            if (row.BasketTotalInStoreCurrency.HasValue)
            {
                return row.BasketTotalInStoreCurrency.Value;
            }

            if (string.IsNullOrWhiteSpace(row.CurrencyCode) ||
                string.Equals(row.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
            {
                return row.BasketTotal;
            }

            if (legacyRates.TryGetValue(row.CurrencyCode.Trim(), out var rate))
            {
                var converted = row.BasketTotal * rate;
                return currencyService != null
                    ? currencyService.Round(converted, currencyCode)
                    : Math.Round(converted, 2, MidpointRounding.AwayFromZero);
            }

            return 0m;
        }

        var abandoned = rows.Count;
        var recovered = rows.Count(r => r.Status == AbandonedCheckoutStatus.Recovered ||
                                        r.Status == AbandonedCheckoutStatus.Converted);
        var convertedCount = rows.Count(r => r.Status == AbandonedCheckoutStatus.Converted);
        var valueAbandoned = rows.Sum(ResolveStoreAmount);
        var valueRecovered = rows
            .Where(r => r.Status == AbandonedCheckoutStatus.Converted)
            .Sum(ResolveStoreAmount);

        if (currencyService != null)
        {
            valueAbandoned = currencyService.Round(valueAbandoned, currencyCode);
            valueRecovered = currencyService.Round(valueRecovered, currencyCode);
        }

        return new AbandonedCheckoutStatsDto
        {
            TotalAbandoned = abandoned,
            TotalRecovered = recovered,
            TotalConverted = convertedCount,
            RecoveryRate = abandoned > 0 ? Math.Round((decimal)recovered / abandoned * 100, 2) : 0,
            ConversionRate = abandoned > 0 ? Math.Round((decimal)convertedCount / abandoned * 100, 2) : 0,
            TotalValueAbandoned = valueAbandoned,
            TotalValueRecovered = valueRecovered,
            FormattedValueAbandoned = FormatAmount(valueAbandoned, currencyCode, currencySymbol, currencyCode, currencySymbol),
            FormattedValueRecovered = FormatAmount(valueRecovered, currencyCode, currencySymbol, currencyCode, currencySymbol),
            CurrencyCode = currencyCode,
            CurrencySymbol = currencySymbol,
            MaxRecoveryEmails = maxRecoveryEmails,
            IsEnabled = abandonedSettings.Enabled,
            HasEnabledRecoveryEmails = hasEnabledRecoveryEmails
        };
    }

    // =====================================================
    // Background Job Support
    // =====================================================

    public async Task DetectAbandonedCheckoutsAsync(TimeSpan abandonmentThreshold, CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        if (!abandonedSettings.Enabled)
        {
            return;
        }

        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        var (storeCode, storeSymbol) = await ResolveStoreCurrencyAsync(ct);
        var cutoffTime = DateTime.UtcNow - abandonmentThreshold;
        var count = 0;
        while (true)
        {
            // Every checkout that is read leaves the Active state, here or on another server, so each batch is a new one.
            var (abandonedCheckouts, readCount) = await MarkAbandonedAsync(cutoffTime, abandonedSettings, storeCode, storeSymbol, ct);
            await PublishAbandonedAsync(abandonedCheckouts, abandonedSettings, storeSettings, storeCode, storeSymbol, ct);
            count += abandonedCheckouts.Count;
            if (readCount < JobBatchSize)
            {
                break;
            }
        }

        if (count > 0)
        {
            logger.LogInformation("Detected {Count} abandoned checkouts", count);
        }
    }

    private Task<(List<AbandonedCheckout> Abandoned, int ReadCount)> MarkAbandonedAsync(
        DateTime cutoffTime,
        AbandonedCheckoutSettings abandonedSettings,
        string storeCode,
        string storeSymbol,
        CancellationToken ct) =>
        TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            var abandoned = new List<AbandonedCheckout>();
            using var scope = efCoreScopeProvider.CreateScope();
            var readCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var candidates = await db.AbandonedCheckouts
                    .Include(ac => ac.Basket)
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .Where(ac => ac.Status == AbandonedCheckoutStatus.Active && ac.LastActivityUtc < cutoffTime)
                    .OrderBy(ac => ac.LastActivityUtc)
                    .ThenBy(ac => ac.Id)
                    .Take(JobBatchSize)
                    .ToListAsync(ct);

                var now = DateTime.UtcNow;
                foreach (var checkout in candidates)
                {
                    // Another server may have the same checkout, or the shopper may be back. Only one update finds it like this.
                    var stillActive = db.AbandonedCheckouts.Where(ac =>
                        ac.Id == checkout.Id &&
                        ac.Status == AbandonedCheckoutStatus.Active &&
                        ac.LastActivityUtc < cutoffTime);

                    var basketItemCount = checkout.Basket != null ? CountBasketItems(checkout.Basket) : 0;
                    if (checkout.Basket == null || basketItemCount <= 0 || string.IsNullOrWhiteSpace(checkout.Email))
                    {
                        // Clean up stale/empty Active rows without marking them abandoned
                        if (await stillActive.WhereOptedOut().ReduceToOptOutAsync(now, ct) == 0)
                        {
                            await stillActive.ExecuteDeleteAsync(ct);
                        }

                        continue;
                    }

                    if (await stillActive.ExecuteUpdateAsync(
                            s => s.SetProperty(ac => ac.Status, AbandonedCheckoutStatus.Abandoned), ct) == 0)
                    {
                        continue;
                    }

                    checkout.ItemCount = basketItemCount;
                    var conversionRate = ResolveLineItemConversionRate(checkout);
                    StoreLineItemSnapshots(checkout, checkout.Basket, conversionRate, storeCode, storeSymbol);

                    checkout.Status = AbandonedCheckoutStatus.Abandoned;
                    checkout.DateAbandoned = now;
                    checkout.RecoveryToken = GenerateRecoveryToken();
                    checkout.RecoveryTokenExpiresUtc = now.AddDays(abandonedSettings.RecoveryExpiryDays);
                    abandoned.Add(checkout);
                }

                await db.SaveChangesAsync(ct);
                return candidates.Count;
            });
            scope.Complete();
            return (abandoned, readCount);
        }, logger, "detect abandoned checkouts", ct);

    private async Task PublishAbandonedAsync(
        List<AbandonedCheckout> abandonedCheckouts,
        AbandonedCheckoutSettings abandonedSettings,
        StoreSettings storeSettings,
        string storeCode,
        string storeSymbol,
        CancellationToken ct)
    {
        // Publish notifications AFTER transaction completes for webhooks/integrations,
        // respecting opt-out, marketing consent policy, live customer opt-outs, and GDPR anonymization.
        if (abandonedCheckouts.Count > 0)
        {
            var (unsubscribedEmails, customerStates) = await LoadSuppressionContextForCheckoutsAsync(abandonedCheckouts, ct);
            var customerStateById = customerStates.ToDictionary(c => c.Id);
            var customerStatesByEmail = customerStates
                .GroupBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyCollection<CustomerMarketingSnapshot>)g.ToList(), StringComparer.OrdinalIgnoreCase);
            var quoteProblems = await LoadQuoteProblemsAsync(abandonedCheckouts, ct);

            foreach (var checkout in abandonedCheckouts)
            {
                var suppressionReason = EvaluateRecoverySuppressionForBatchCheckout(
                    checkout,
                    abandonedSettings,
                    unsubscribedEmails,
                    customerStateById,
                    customerStatesByEmail) ?? quoteProblems.GetValueOrDefault(checkout.Id);
                if (suppressionReason != null)
                {
                    logger.LogDebug(
                        "Suppressed CheckoutAbandonedNotification for checkout {AbandonedCheckoutId}: {Reason}",
                        checkout.Id,
                        suppressionReason);
                    continue;
                }

                var recoveryLink = !string.IsNullOrEmpty(checkout.RecoveryToken)
                    ? BuildRecoveryLink(checkout.RecoveryToken, abandonedSettings, storeSettings)
                    : null;
                var unsubscribeLink = BuildUnsubscribeLink(checkout, storeSettings);
                var formattedTotal = FormatAmount(checkout.BasketTotal, checkout.CurrencyCode, checkout.CurrencySymbol, storeCode, storeSymbol);
                var lineItems = DeserializeLineItemSnapshots(checkout.ExtendedData);

                await notificationPublisher.PublishAsync(
                    new CheckoutAbandonedNotification(
                        checkout.Id,
                        checkout.BasketId,
                        checkout.Email,
                        checkout.CustomerName,
                        checkout.BasketTotal,
                        checkout.CurrencyCode,
                        recoveryLink,
                        formattedTotal,
                        lineItems,
                        unsubscribeLink,
                        checkout.ItemCount)
                    {
                        BasketTotalInStoreCurrency = checkout.BasketTotalInStoreCurrency
                    },
                    ct);
            }
        }
    }

    public async Task SendScheduledRecoveryEmailsAsync(CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var maxRecoveryEmails = Math.Clamp(abandonedSettings.MaxRecoveryEmails, 0, 3);
        if (!abandonedSettings.Enabled || maxRecoveryEmails <= 0)
        {
            return;
        }

        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        var (storeCode, storeSymbol) = await ResolveStoreCurrencyAsync(ct);

        var dueCheckoutIds = await LoadDueCheckoutIdsAsync(abandonedSettings, maxRecoveryEmails, ct);
        if (dueCheckoutIds.Count == 0)
        {
            return;
        }

        var configuredTopics = await LoadConfiguredRecoveryTopicsAsync(ct);
        var unconfiguredTopicCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var batchIds in dueCheckoutIds.Chunk(JobBatchSize))
        {
            var checkouts = await LoadCheckoutsWithBasketAsync(batchIds, ct);
            var orders = await LoadOrdersOfBuyersAsync(checkouts, ct);
            var (unsubscribedEmails, customerStates) = await LoadSuppressionContextForCheckoutsAsync(checkouts, ct);
            var customerStateById = customerStates.ToDictionary(c => c.Id);
            var customerStatesByEmail = customerStates
                .GroupBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyCollection<CustomerMarketingSnapshot>)g.ToList(), StringComparer.OrdinalIgnoreCase);
            var quoteProblems = await LoadQuoteProblemsAsync(checkouts, ct);

            foreach (var checkout in checkouts)
            {
                if (checkout.Basket == null || CountBasketItems(checkout.Basket) <= 0)
                {
                    continue;
                }

                // Respect opt-out, marketing consent policy, live customer opt-outs, and GDPR anonymization
                if (EvaluateRecoverySuppressionForBatchCheckout(
                    checkout,
                    abandonedSettings,
                    unsubscribedEmails,
                    customerStateById,
                    customerStatesByEmail) != null)
                {
                    continue;
                }

                // Suppress if customer already completed an order after abandonment
                if (orders.FirstOrDefault(o => o.IsFrom(checkout)) is { } matchingOrder)
                {
                    await CompleteCheckoutForBasketAsync(
                        checkout.BasketId,
                        matchingOrder.InvoiceId,
                        checkout.CustomerId,
                        checkout.Email,
                        ct);
                    continue;
                }

                if (quoteProblems.ContainsKey(checkout.Id))
                {
                    continue;
                }

                var (shouldSend, stageTopic, notification) =
                    GetNextEmailIfDue(checkout, abandonedSettings, storeSettings, storeCode, storeSymbol);
                if (!shouldSend || stageTopic == null || notification == null)
                {
                    continue;
                }

                try
                {
                    if (await SendRecoveryStageAsync(checkout, notification, configuredTopics.Contains(stageTopic), ct) is not { } wasSent)
                    {
                        continue;
                    }

                    if (wasSent)
                    {
                        logger.LogInformation(
                            "Processed recovery email stage {EmailNumber} ({Topic}) for abandoned checkout {CheckoutId}",
                            checkout.RecoveryEmailsSent + 1, stageTopic, checkout.Id);
                    }
                    else
                    {
                        unconfiguredTopicCounts[stageTopic] = unconfiguredTopicCounts.GetValueOrDefault(stageTopic) + 1;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogError(ex,
                        "Failed to send recovery email {EmailNumber} for abandoned checkout {CheckoutId}",
                        checkout.RecoveryEmailsSent + 1, checkout.Id);
                }
            }
        }

        foreach (var (topic, skippedCount) in unconfiguredTopicCounts)
        {
            logger.LogWarning(
                "Skipped incrementing RecoveryEmailsSent for {Count} abandoned checkout(s) on topic '{Topic}' because no enabled email configuration or webhook subscription exists. Configure recovery emails under Merchello > Emails.",
                skippedCount, topic);
        }
    }

    /// <summary>
    /// Sends one recovery stage at most once, also when two servers run the job. Returns null when somebody else has it
    /// or the shopper came back, and false when nothing is set up to send it.
    /// </summary>
    private async Task<bool?> SendRecoveryStageAsync(
        AbandonedCheckout checkout,
        CheckoutAbandonedNotificationBase notification,
        bool isTopicConfigured,
        CancellationToken ct)
    {
        await ShowPricesOfCheckoutAsync(checkout, notification, ct);

        // A store that has nothing set up keeps every checkout due forever, so its checkouts are not written to each time.
        // Only a custom handler can send this stage then, and it is counted afterwards.
        if (!isTopicConfigured)
        {
            await PublishRecoveryNotificationAsync(notification, ct);
            return WasDispatched(notification) && await TryClaimRecoveryStageAsync(checkout, DateTime.UtcNow, CancellationToken.None);
        }

        var claimedUtc = DateTime.UtcNow;
        if (!await TryClaimRecoveryStageAsync(checkout, claimedUtc, ct))
        {
            return null;
        }

        try
        {
            await PublishRecoveryNotificationAsync(notification, ct);
        }
        catch when (!WasDispatched(notification))
        {
            await ReleaseRecoveryStageAsync(checkout, claimedUtc);
            throw;
        }

        return true;
    }

    private async Task ShowPricesOfCheckoutAsync(
        AbandonedCheckout checkout,
        CheckoutAbandonedNotificationBase notification,
        CancellationToken ct)
    {
        if (currencyService == null || checkout.Basket is not { } basket)
        {
            return;
        }

        var (storeCode, _) = await ResolveStoreCurrencyAsync(ct);
        if (currencyService.Round(basket.Total, storeCode) != (checkout.BasketTotalInStoreCurrency ?? checkout.BasketTotal))
        {
            return; // The total in this email is of an earlier state of the basket
        }

        var merchello = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : _merchelloSettings;
        var currency = currencyService.GetCurrency(string.IsNullOrWhiteSpace(checkout.CurrencyCode) ? storeCode : checkout.CurrencyCode);
        var (countryCode, regionCode) = (basket.ShippingAddress.CountryCode ?? string.Empty, basket.ShippingAddress.CountyState.RegionCode);
        var shippingTax = taxProviderManager != null && countryCode.Length > 0
            ? await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, ct)
            : null;
        AbandonedCartPrices.Apply(
            notification,
            basket,
            new StorefrontDisplayContext(
                currency.Code,
                currency.Symbol,
                currency.DecimalPlaces,
                ResolveLineItemConversionRate(checkout),
                storeCode,
                DisplayPricesIncTax: merchello.DisplayPricesIncTax || merchello.PricesIncludeTax,
                countryCode,
                regionCode,
                IsShippingTaxable: shippingTax?.Mode != ShippingTaxMode.NotTaxed,
                ShippingTaxRate: shippingTax?.Mode == ShippingTaxMode.FixedRate ? shippingTax.Rate : null)
            {
                CatalogPricesIncludeTax = merchello.PricesIncludeTax,
                ShippingPricesIncludeTax = merchello.ShippingPricesIncludeTax
            },
            currencyService);
    }

    private static bool WasDispatched(CheckoutAbandonedNotificationBase notification) =>
        notification.State.TryGetValue(EmailsQueuedStateKey, out var emails) && emails is > 0 ||
        notification.State.TryGetValue(WebhooksQueuedStateKey, out var webhooks) && webhooks is > 0 ||
        notification.State.TryGetValue(RecoveryHandledStateKey, out var handled) && handled is true;

    /// <summary>
    /// Counts the next recovery email before it is sent. Fails when it was counted already, or when the shopper came
    /// back, ordered or opted out in the meantime.
    /// </summary>
    private Task<bool> TryClaimRecoveryStageAsync(AbandonedCheckout checkout, DateTime claimedUtc, CancellationToken ct) =>
        UpdateRecoveryStageAsync(
            checkouts => checkouts
                .Where(ac => ac.Id == checkout.Id &&
                             ac.Status == AbandonedCheckoutStatus.Abandoned &&
                             ac.RecoveryEmailsSent == checkout.RecoveryEmailsSent &&
                             !ac.IsUnsubscribed)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(ac => ac.RecoveryEmailsSent, checkout.RecoveryEmailsSent + 1)
                        .SetProperty(ac => ac.LastRecoveryEmailSentUtc, claimedUtc),
                    ct),
            $"claim recovery email {checkout.Id}",
            ct);

    private Task<bool> ReleaseRecoveryStageAsync(AbandonedCheckout checkout, DateTime claimedUtc) =>
        UpdateRecoveryStageAsync(
            checkouts => checkouts
                .Where(ac => ac.Id == checkout.Id &&
                             ac.RecoveryEmailsSent == checkout.RecoveryEmailsSent + 1 &&
                             ac.LastRecoveryEmailSentUtc == claimedUtc)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(ac => ac.RecoveryEmailsSent, checkout.RecoveryEmailsSent)
                        .SetProperty(ac => ac.LastRecoveryEmailSentUtc, checkout.LastRecoveryEmailSentUtc),
                    CancellationToken.None),
            $"release recovery email {checkout.Id}",
            CancellationToken.None);

    private Task<bool> UpdateRecoveryStageAsync(
        Func<IQueryable<AbandonedCheckout>, Task<int>> update,
        string operation,
        CancellationToken ct) =>
        TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var updated = await scope.ExecuteWriteWithContextAsync(db =>
                update(db.AbandonedCheckouts.ApplyStoreScope(storeContext, ac => ac.StoreId)));
            scope.Complete();
            return updated > 0;
        }, logger, operation, ct);

    private Task<List<Guid>> LoadDueCheckoutIdsAsync(
        AbandonedCheckoutSettings abandonedSettings,
        int maxRecoveryEmails,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var firstDue = now.AddHours(-abandonedSettings.FirstEmailDelayHours);
        var reminderDue = now.AddHours(-abandonedSettings.ReminderEmailDelayHours);
        var finalDue = now.AddHours(-abandonedSettings.FinalEmailDelayHours);

        return ReadAsync(db => db.AbandonedCheckouts
            .AsNoTracking()
            .ApplyStoreScope(storeContext, ac => ac.StoreId)
            .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned &&
                         ac.RecoveryEmailsSent < maxRecoveryEmails &&
                         !ac.IsUnsubscribed &&
                         ac.Email != null &&
                         ac.BasketId != null &&
                         ((ac.RecoveryEmailsSent == 0 && ac.DateAbandoned <= firstDue) ||
                          (ac.RecoveryEmailsSent == 1 && ac.LastRecoveryEmailSentUtc <= reminderDue) ||
                          (ac.RecoveryEmailsSent == 2 && ac.LastRecoveryEmailSentUtc <= finalDue)))
            .OrderBy(ac => ac.DateAbandoned)
            .Select(ac => ac.Id)
            .ToListAsync(ct), "load due recovery emails", ct);
    }

    private Task<List<AbandonedCheckout>> LoadCheckoutsWithBasketAsync(Guid[] ids, CancellationToken ct) =>
        ReadAsync(db => db.AbandonedCheckouts
            .AsNoTracking()
            .Include(ac => ac.Basket)
            .ApplyStoreScope(storeContext, ac => ac.StoreId)
            .Where(ac => ids.Contains(ac.Id) && ac.Status == AbandonedCheckoutStatus.Abandoned)
            .OrderBy(ac => ac.DateAbandoned)
            .ToListAsync(ct), "load abandoned checkouts", ct);

    private Task<HashSet<string>> LoadConfiguredRecoveryTopicsAsync(CancellationToken ct) =>
        ReadAsync(async db =>
        {
            var emailTopics = await db.EmailConfigurations
                .AsNoTracking()
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Where(c => c.Enabled && RecoveryEmailStageTopics.Contains(c.Topic))
                .Select(c => c.Topic)
                .ToListAsync(ct);
            var webhookTopics = await db.WebhookSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s => s.IsActive && RecoveryEmailStageTopics.Contains(s.Topic))
                .Select(s => s.Topic)
                .ToListAsync(ct);
            return emailTopics.Concat(webhookTopics).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }, "load configured recovery topics", ct);

    /// <summary>
    /// Why a checkout gets no recovery email because of its basket, by checkout id: the basket is of an agent, or a quote that
    /// can no longer be paid.
    /// </summary>
    private async Task<Dictionary<Guid, string>> LoadQuoteProblemsAsync(
        IReadOnlyCollection<AbandonedCheckout> checkouts,
        CancellationToken ct)
    {
        var problems = checkouts
            .Where(checkout => AgentBasket.IsAgentBasket(checkout.Basket))
            .ToDictionary(checkout => checkout.Id, _ => "This is the checkout of a shopping agent. The agent keeps its buyer informed.");
        var quotes = checkouts
            .Where(checkout => QuotedBasket.IsQuote(checkout.Basket))
            .Select(checkout => (checkout.Id, DraftOrderId: QuotedBasket.GetDraftOrderId(checkout.Basket)))
            .ToList();
        if (quotes.Count == 0)
        {
            return problems;
        }

        var draftOrderIds = quotes.Where(quote => quote.DraftOrderId.HasValue).Select(quote => quote.DraftOrderId!.Value).Distinct().ToList();
        var drafts = await ReadAsync(db => db.DraftOrders
            .AsNoTracking()
            .Where(draft => draftOrderIds.Contains(draft.Id))
            .ToDictionaryAsync(draft => draft.Id, ct), "load quotes of abandoned checkouts", ct);

        foreach (var (checkoutId, draftOrderId) in quotes)
        {
            var draft = draftOrderId is { } id ? drafts.GetValueOrDefault(id) : null;
            if (QuoteAvailability.GetProblem(draft) is { } problem)
            {
                problems[checkoutId] = problem;
            }
        }

        return problems;
    }

    /// <summary>
    /// The confirmed orders of these buyers: from the abandoned basket itself, or placed after it was abandoned.
    /// </summary>
    private async Task<List<BuyerOrder>> LoadOrdersOfBuyersAsync(
        IReadOnlyCollection<AbandonedCheckout> checkouts,
        CancellationToken ct)
    {
        if (checkouts.Count == 0)
        {
            return [];
        }

        var earliestAbandon = checkouts.Min(c => c.DateAbandoned ?? c.DateCreated);
        var basketIds = checkouts.Where(c => c.BasketId.HasValue).Select(c => c.BasketId!.Value).Distinct().ToList();
        var customerIds = checkouts.Where(c => c.CustomerId.HasValue).Select(c => c.CustomerId!.Value).Distinct().ToList();
        var emails = checkouts
            .Where(c => !string.IsNullOrWhiteSpace(c.Email))
            .Select(c => c.Email!.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        var invoices = await ReadAsync(db => db.Invoices
            .AsNoTracking()
            .ApplyStoreScope(storeContext, i => i.StoreId)
            .Where(i => !i.IsDeleted &&
                        !i.IsCancelled &&
                        ((i.BasketId != null && basketIds.Contains(i.BasketId.Value)) ||
                         (i.DateCreated >= earliestAbandon &&
                          (customerIds.Contains(i.CustomerId) ||
                           (i.BillingAddress.Email != null && emails.Contains(i.BillingAddress.Email.Trim().ToLower()))))))
            .Select(i => new
            {
                i.Id,
                i.BasketId,
                i.CustomerId,
                i.BillingAddress.Email,
                i.DateCreated,
                IsPaid = i.Payments!.Any(p => p.PaymentSuccess && p.PaymentType == Payments.Models.PaymentType.Payment),
                i.PurchaseOrder,
                i.Total,
                i.ExtendedData
            })
            .ToListAsync(ct), "load orders of abandoned checkout buyers", ct);

        return invoices
            .Where(i => i.IsPaid ||
                        !string.IsNullOrWhiteSpace(i.PurchaseOrder) ||
                        i.Total <= 0m ||
                        i.ExtendedData.ContainsKey(NotificationsPublishedKey))
            .Select(i => new BuyerOrder(i.Id, i.BasketId, i.CustomerId, i.Email?.Trim().ToLowerInvariant(), i.DateCreated))
            .ToList();
    }

    private sealed record BuyerOrder(Guid InvoiceId, Guid? BasketId, Guid CustomerId, string? Email, DateTime DateCreated)
    {
        public bool IsFrom(AbandonedCheckout checkout) =>
            (BasketId.HasValue && BasketId == checkout.BasketId) ||
            (DateCreated >= (checkout.DateAbandoned ?? checkout.DateCreated) &&
             (CustomerId == checkout.CustomerId ||
              (Email != null && string.Equals(Email, checkout.Email?.Trim(), StringComparison.OrdinalIgnoreCase))));
    }

    private Task<T> ReadAsync<T>(Func<MerchelloDbContext, Task<T>> read, string operation, CancellationToken ct) =>
        TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var result = await scope.ExecuteWithContextAsync(read);
            scope.Complete();
            return result;
        }, logger, operation, ct);

    public async Task ExpireOldRecoveriesAsync(TimeSpan expiryThreshold, CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var cutoffTime = utcNow - expiryThreshold;

        var count = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var expiredCount = await scope.ExecuteWriteWithContextAsync(db => db.AbandonedCheckouts
                .ApplyStoreScope(storeContext, ac => ac.StoreId)
                .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned ||
                             ac.Status == AbandonedCheckoutStatus.Recovered)
                .Where(ac =>
                    (ac.RecoveryTokenExpiresUtc != null && ac.RecoveryTokenExpiresUtc < utcNow) ||
                    (ac.RecoveryTokenExpiresUtc == null && ac.DateAbandoned != null && ac.DateAbandoned < cutoffTime))
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(ac => ac.Status, AbandonedCheckoutStatus.Expired)
                        .SetProperty(ac => ac.DateExpired, utcNow),
                    ct));
            scope.Complete();
            return expiredCount;
        }, logger, "expire old abandoned recoveries", ct);

        if (count > 0)
        {
            logger.LogInformation("Expired {Count} old abandoned checkouts", count);
        }
    }

    public async Task<int> PurgeFinishedCheckoutsAsync(TimeSpan retentionPeriod, CancellationToken ct = default)
    {
        if (retentionPeriod <= TimeSpan.Zero)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        var cutoffUtc = now - retentionPeriod;

        var (deletedCount, reducedCount) = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var counts = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var finished = db.AbandonedCheckouts
                    .ApplyStoreScope(storeContext, ac => ac.StoreId)
                    .Where(ac =>
                        (ac.Status == AbandonedCheckoutStatus.Converted &&
                         (ac.DateConverted ?? ac.LastActivityUtc) < cutoffUtc) ||
                        (ac.Status == AbandonedCheckoutStatus.Expired &&
                         (ac.DateExpired ?? ac.DateAbandoned ?? ac.LastActivityUtc) < cutoffUtc));
                var reduced = await finished.WhereOptedOut().WithoutOptOutRecords().ReduceToOptOutAsync(now, ct);
                var deleted = await finished.Where(ac => !ac.IsUnsubscribed || ac.Email == null).ExecuteDeleteAsync(ct);
                return (deleted, reduced);
            });
            scope.Complete();
            return counts;
        }, logger, "purge finished abandoned checkouts", ct);

        if (deletedCount > 0 || reducedCount > 0)
        {
            logger.LogInformation(
                "Purged {Count} finished abandoned checkout(s) older than {CutoffUtc:O}, and reduced {OptOutCount} to the opt-out from cart emails",
                deletedCount,
                cutoffUtc,
                reducedCount);
        }

        return deletedCount;
    }

    // =====================================================
    // Shared Static Mapping & Formatting Helpers
    // =====================================================

    public static string GetStatusDisplay(AbandonedCheckoutStatus status) => status switch
    {
        AbandonedCheckoutStatus.Active => "Active",
        AbandonedCheckoutStatus.Abandoned => "Abandoned",
        AbandonedCheckoutStatus.Recovered => "Recovered",
        AbandonedCheckoutStatus.Converted => "Converted",
        AbandonedCheckoutStatus.Expired => "Expired",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(AbandonedCheckoutStatus status) => status switch
    {
        AbandonedCheckoutStatus.Active => "badge-default",
        AbandonedCheckoutStatus.Abandoned => "badge-warning",
        AbandonedCheckoutStatus.Recovered => "badge-info",
        AbandonedCheckoutStatus.Converted => "badge-positive",
        AbandonedCheckoutStatus.Expired => "badge-danger",
        _ => "badge-default"
    };

    public static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var trimmed = email.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex >= trimmed.Length - 1)
        {
            return "***";
        }

        var local = trimmed[..atIndex];
        var domain = trimmed[(atIndex + 1)..];
        var maskedLocal = local.Length == 1 ? "*" : $"{local[0]}***";
        return $"{maskedLocal}@{domain}";
    }

    public static List<AbandonedCheckoutLineItemSnapshot> DeserializeLineItemSnapshots(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null)
        {
            return [];
        }

        var json = GetExtendedDataString(extendedData, LineItemsSnapshotExtendedDataKey);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<AbandonedCheckoutLineItemSnapshot>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // =====================================================
    // Private Helpers
    // =====================================================

    private async Task<AbandonedCheckoutSettings> GetEffectiveAbandonedSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings;
        }

        return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).AbandonedCheckout;
    }

    private async Task<StoreSettings> GetEffectiveStoreSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _merchelloSettings.Store ?? new StoreSettings();
        }

        return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store ?? new StoreSettings();
    }

    private static string GetStageTopicForSentCount(int recoveryEmailsSent) => recoveryEmailsSent switch
    {
        0 => Constants.EmailTopics.CheckoutAbandonedFirst,
        1 => Constants.EmailTopics.CheckoutAbandonedReminder,
        _ => Constants.EmailTopics.CheckoutAbandonedFinal
    };

    private (bool ShouldSend, string? StageTopic, CheckoutAbandonedNotificationBase? Notification) GetNextEmailIfDue(
        AbandonedCheckout checkout,
        AbandonedCheckoutSettings settings,
        StoreSettings storeSettings,
        string storeCode,
        string storeSymbol)
    {
        var now = DateTime.UtcNow;

        return checkout.RecoveryEmailsSent switch
        {
            // First email: X hours after DateAbandoned
            0 when checkout.DateAbandoned?.AddHours(settings.FirstEmailDelayHours) <= now
                => (true,
                    Constants.EmailTopics.CheckoutAbandonedFirst,
                    BuildNotification<CheckoutAbandonedFirstNotification>(checkout, 1, settings, storeSettings, storeCode, storeSymbol)),

            // Reminder: X hours after first email was sent
            1 when checkout.LastRecoveryEmailSentUtc?.AddHours(settings.ReminderEmailDelayHours) <= now
                => (true,
                    Constants.EmailTopics.CheckoutAbandonedReminder,
                    BuildNotification<CheckoutAbandonedReminderNotification>(checkout, 2, settings, storeSettings, storeCode, storeSymbol)),

            // Final: X hours after reminder was sent
            2 when checkout.LastRecoveryEmailSentUtc?.AddHours(settings.FinalEmailDelayHours) <= now
                => (true,
                    Constants.EmailTopics.CheckoutAbandonedFinal,
                    BuildNotification<CheckoutAbandonedFinalNotification>(checkout, 3, settings, storeSettings, storeCode, storeSymbol)),

            _ => (false, null, null)
        };
    }

    private TNotification BuildNotification<TNotification>(
        AbandonedCheckout checkout,
        int sequenceNumber,
        AbandonedCheckoutSettings abandonedSettings,
        StoreSettings storeSettings,
        string storeCode,
        string storeSymbol,
        string? recoveryLinkOverride = null)
        where TNotification : CheckoutAbandonedNotificationBase, new()
    {
        var recoveryLink = recoveryLinkOverride ?? (!string.IsNullOrEmpty(checkout.RecoveryToken)
            ? BuildRecoveryLink(checkout.RecoveryToken, abandonedSettings, storeSettings)
            : null);

        var lineItems = DeserializeLineItemSnapshots(checkout.ExtendedData);
        if (lineItems.Count == 0 && checkout.Basket != null)
        {
            lineItems = BuildLineItemSnapshots(
                checkout.Basket,
                ResolveLineItemConversionRate(checkout),
                checkout.CurrencyCode,
                checkout.CurrencySymbol,
                storeCode,
                storeSymbol);
        }

        return new TNotification
        {
            AbandonedCheckoutId = checkout.Id,
            BasketId = checkout.BasketId,
            CustomerEmail = checkout.Email,
            CustomerName = checkout.CustomerName,
            BasketTotal = checkout.BasketTotal,
            BasketTotalInStoreCurrency = checkout.BasketTotalInStoreCurrency,
            CurrencyCode = checkout.CurrencyCode,
            CurrencySymbol = checkout.CurrencySymbol,
            FormattedTotal = FormatAmount(checkout.BasketTotal, checkout.CurrencyCode, checkout.CurrencySymbol, storeCode, storeSymbol),
            RecoveryLink = recoveryLink,
            UnsubscribeLink = BuildUnsubscribeLink(checkout, storeSettings),
            EmailSequenceNumber = sequenceNumber,
            ItemCount = checkout.ItemCount > 0 ? checkout.ItemCount : lineItems.Sum(i => i.Quantity),
            AcceptsMarketing = checkout.AcceptsMarketing,
            LineItems = lineItems
        };
    }

    private string? BuildUnsubscribeLink(AbandonedCheckout checkout, StoreSettings storeSettings)
    {
        if (dataProtectionProvider == null || string.IsNullOrWhiteSpace(checkout.Email))
        {
            return null;
        }

        var payload = JsonSerializer.Serialize(new
        {
            checkoutId = checkout.Id,
            email = checkout.Email.Trim().ToLowerInvariant()
        });

        var protector = dataProtectionProvider.CreateProtector(UnsubscribeProtectorPurpose);
        var protectedToken = protector.Protect(payload);
        var relativePath = $"/checkout/recovery/unsubscribe?token={Uri.EscapeDataString(protectedToken)}";
        return StoreUrlHelper.BuildStorefrontUrl(storeSettings.WebsiteUrl, relativePath);
    }

    private Task PublishRecoveryNotificationAsync(
        CheckoutAbandonedNotificationBase notification,
        CancellationToken ct)
    {
        return notification switch
        {
            CheckoutAbandonedFirstNotification first => notificationPublisher.PublishAsync(first, ct),
            CheckoutAbandonedReminderNotification reminder => notificationPublisher.PublishAsync(reminder, ct),
            CheckoutAbandonedFinalNotification final => notificationPublisher.PublishAsync(final, ct),
            _ => throw new InvalidOperationException(
                $"Unsupported recovery notification type: {notification.GetType().Name}")
        };
    }

    private static string GenerateRecoveryToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private AbandonedCheckoutListItemDto MapToListItemDto(
        AbandonedCheckout checkout,
        string storeCode,
        string storeSymbol,
        int maxRecoveryEmails)
    {
        return new AbandonedCheckoutListItemDto
        {
            Id = checkout.Id,
            CustomerEmail = checkout.Email,
            CustomerName = checkout.CustomerName,
            BasketTotal = checkout.BasketTotal,
            FormattedTotal = FormatAmount(checkout.BasketTotal, checkout.CurrencyCode, checkout.CurrencySymbol, storeCode, storeSymbol),
            ItemCount = checkout.ItemCount,
            Status = checkout.Status,
            StatusDisplay = GetStatusDisplay(checkout.Status),
            StatusCssClass = GetStatusCssClass(checkout.Status),
            LastActivityUtc = checkout.LastActivityUtc,
            DateAbandoned = checkout.DateAbandoned,
            RecoveryEmailsSent = checkout.RecoveryEmailsSent,
            MaxRecoveryEmails = maxRecoveryEmails,
            AcceptsMarketing = checkout.AcceptsMarketing,
            IsUnsubscribed = checkout.IsUnsubscribed,
            DateUnsubscribedUtc = checkout.DateUnsubscribedUtc,
            CurrencyCode = checkout.CurrencyCode
        };
    }

    private static EmailDeliveryDto MapToEmailDeliveryDto(
        Webhooks.Models.OutboundDelivery delivery,
        string? configurationName)
    {
        var attachmentCount = 0;
        if (delivery.ExtendedData.TryGetValue("attachmentNames", out var attVal) && attVal != null)
        {
            var unwrapped = attVal.UnwrapJsonElement();
            if (unwrapped is JsonElement { ValueKind: JsonValueKind.Array } arr)
            {
                attachmentCount = arr.GetArrayLength();
            }
            else if (unwrapped is IEnumerable<object> list)
            {
                attachmentCount = list.Count();
            }
        }
        else if (delivery.ExtendedData.TryGetValue("attachments", out var attPathsVal) && attPathsVal != null)
        {
            var unwrapped = attPathsVal.UnwrapJsonElement();
            if (unwrapped is JsonElement { ValueKind: JsonValueKind.Array } arr)
            {
                attachmentCount = arr.GetArrayLength();
            }
            else if (unwrapped is IEnumerable<object> list)
            {
                attachmentCount = list.Count();
            }
        }

        return new EmailDeliveryDto
        {
            Id = delivery.Id,
            ConfigurationId = delivery.ConfigurationId,
            ConfigurationName = configurationName,
            Topic = delivery.Topic,
            EntityId = delivery.EntityId,
            EntityType = delivery.EntityType,
            Status = delivery.Status,
            StatusDisplay = delivery.Status.ToString(),
            StatusCssClass = delivery.Status switch
            {
                OutboundDeliveryStatus.Succeeded => "badge-positive",
                OutboundDeliveryStatus.Pending or OutboundDeliveryStatus.Sending => "badge-info",
                OutboundDeliveryStatus.Retrying => "badge-warning",
                OutboundDeliveryStatus.Failed or OutboundDeliveryStatus.Abandoned => "badge-danger",
                _ => "badge-default"
            },
            EmailRecipients = delivery.EmailRecipients,
            EmailSubject = delivery.EmailSubject,
            EmailFrom = delivery.EmailFrom,
            ErrorMessage = delivery.ErrorMessage,
            DateCreated = delivery.DateCreated,
            DateSent = delivery.DateSent,
            DateCompleted = delivery.DateCompleted,
            NextRetryUtc = delivery.NextRetryUtc,
            DurationMs = delivery.DurationMs,
            AttemptNumber = delivery.AttemptNumber,
            AttachmentCount = attachmentCount
        };
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var text = $"{ex.Message} {ex.InnerException?.Message}".ToLowerInvariant();
        return text.Contains("unique") || text.Contains("duplicate");
    }

    /// <summary>
    /// Updates status on checkout activity without wiping DateAbandoned or RecoveryEmailsSent.
    /// An abandoned checkout returning directly transitions to Recovered; a Recovered checkout stays Recovered.
    /// Converted and Expired records are terminal and never resurrected.
    /// </summary>
    private static void UpdateStatusOnActivity(AbandonedCheckout checkout)
    {
        if (checkout.Status == AbandonedCheckoutStatus.Abandoned)
        {
            checkout.Status = AbandonedCheckoutStatus.Recovered;
            checkout.DateRecovered ??= DateTime.UtcNow;
        }
    }

    private AbandonedCheckout CreateCheckoutSnapshot(
        Basket basket,
        string email,
        bool acceptsMarketing,
        (decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol, decimal ConversionRate) displaySnapshot)
    {
        var snapshot = new AbandonedCheckout
        {
            StoreId = basket.StoreId ?? storeContext?.GetStampStoreId(),
            BasketId = basket.Id,
            CustomerId = basket.CustomerId,
            Email = email,
            BasketTotal = displaySnapshot.BasketTotal,
            BasketTotalInStoreCurrency = displaySnapshot.BasketTotalInStoreCurrency,
            CurrencyCode = displaySnapshot.CurrencyCode,
            CurrencySymbol = displaySnapshot.CurrencySymbol,
            ItemCount = CountBasketItems(basket),
            CustomerName = basket.BillingAddress?.Name,
            AcceptsMarketing = acceptsMarketing,
            Status = AbandonedCheckoutStatus.Active
        };

        StoreAddressSnapshots(snapshot, basket);
        StoreLineItemSnapshots(snapshot, basket, displaySnapshot.ConversionRate, displaySnapshot.CurrencyCode, displaySnapshot.CurrencySymbol);
        return snapshot;
    }

    private void UpdateCheckoutFromBasket(
        AbandonedCheckout checkout,
        Basket? basket,
        string? email,
        bool? acceptsMarketing,
        (decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol, decimal ConversionRate)? displaySnapshot)
    {
        // Never mutate terminal records (Converted / Expired)
        if (checkout.Status is AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired)
        {
            return;
        }

        checkout.LastActivityUtc = DateTime.UtcNow;
        UpdateStatusOnActivity(checkout);

        if (!string.IsNullOrWhiteSpace(email))
        {
            var trimmedEmail = email.Trim();
            if (!string.Equals(checkout.Email, trimmedEmail, StringComparison.OrdinalIgnoreCase))
            {
                checkout.Email = trimmedEmail;
            }
        }

        if (acceptsMarketing.HasValue)
        {
            checkout.AcceptsMarketing = acceptsMarketing.Value;
            if (acceptsMarketing.Value && checkout.IsUnsubscribed)
            {
                // Customer explicitly re-opted in on this checkout
                checkout.IsUnsubscribed = false;
                checkout.DateUnsubscribedUtc = null;
            }
        }

        if (basket == null || displaySnapshot == null)
        {
            return;
        }

        if (basket.CustomerId.HasValue && checkout.CustomerId != basket.CustomerId)
        {
            checkout.CustomerId = basket.CustomerId;
        }

        checkout.BasketTotal = displaySnapshot.Value.BasketTotal;
        checkout.BasketTotalInStoreCurrency = displaySnapshot.Value.BasketTotalInStoreCurrency;
        checkout.ItemCount = CountBasketItems(basket);
        checkout.CurrencyCode = displaySnapshot.Value.CurrencyCode;
        checkout.CurrencySymbol = displaySnapshot.Value.CurrencySymbol;
        checkout.CustomerName = basket.BillingAddress?.Name ?? checkout.CustomerName;
        StoreAddressSnapshots(checkout, basket);
        StoreLineItemSnapshots(checkout, basket, displaySnapshot.Value.ConversionRate, displaySnapshot.Value.CurrencyCode, displaySnapshot.Value.CurrencySymbol);
    }

    private static int CountBasketItems(Basket basket)
    {
        return basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
            .Sum(li => li.Quantity);
    }

    private static decimal ResolveLineItemConversionRate(AbandonedCheckout checkout)
    {
        if (checkout.BasketTotalInStoreCurrency is > 0m && checkout.BasketTotal > 0m)
        {
            return checkout.BasketTotal / checkout.BasketTotalInStoreCurrency.Value;
        }

        return 1m;
    }

    private void StoreLineItemSnapshots(
        AbandonedCheckout checkout,
        Basket basket,
        decimal conversionRate,
        string fallbackCode,
        string fallbackSymbol)
    {
        var snapshots = BuildLineItemSnapshots(
            basket,
            conversionRate,
            checkout.CurrencyCode,
            checkout.CurrencySymbol,
            fallbackCode,
            fallbackSymbol);

        checkout.ExtendedData[LineItemsSnapshotExtendedDataKey] = JsonSerializer.Serialize(snapshots);
    }

    private List<AbandonedCheckoutLineItemSnapshot> BuildLineItemSnapshots(
        Basket basket,
        decimal conversionRate,
        string? currencyCode,
        string? currencySymbol,
        string fallbackCode,
        string fallbackSymbol)
    {
        var code = !string.IsNullOrWhiteSpace(currencyCode) ? currencyCode : fallbackCode;
        var symbol = !string.IsNullOrWhiteSpace(currencySymbol) ? currencySymbol : fallbackSymbol;

        return basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard)
            .Select(li =>
            {
                var hasMatchingOverride = Checkout.Extensions.DisplayCurrencyExtensions.HasMatchingPresentmentOverride(li, code);
                var rawUnit = hasMatchingOverride
                    ? li.PresentmentUnitPriceOverride!.Value
                    : (conversionRate == 1m ? li.Amount : li.Amount * conversionRate);
                var unitPrice = currencyService != null
                    ? currencyService.Round(rawUnit, code)
                    : Math.Round(rawUnit, 2, MidpointRounding.AwayFromZero);
                var lineTotal = currencyService != null
                    ? currencyService.Round(li.Quantity * unitPrice, code)
                    : Math.Round(li.Quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
                var imageUrl = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ImageUrl, out var imgVal)
                    ? imgVal.UnwrapJsonElement()?.ToString()
                    : null;

                return new AbandonedCheckoutLineItemSnapshot
                {
                    Id = li.Id,
                    ProductId = li.ProductId,
                    Sku = li.Sku,
                    Name = li.Name,
                    ProductRootName = li.GetProductRootName(),
                    SelectedOptions = li.GetSelectedOptions()
                        .Select(o => new SelectedOptionDto { OptionName = o.OptionName, ValueName = o.ValueName })
                        .ToList(),
                    Quantity = li.Quantity,
                    UnitPrice = unitPrice,
                    LineTotal = lineTotal,
                    FormattedUnitPrice = FormatAmount(unitPrice, code, symbol, fallbackCode, fallbackSymbol),
                    FormattedLineTotal = FormatAmount(lineTotal, code, symbol, fallbackCode, fallbackSymbol),
                    ImageUrl = imageUrl
                };
            })
            .ToList();
    }

    private async Task<(decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol, decimal ConversionRate)> ResolveBasketCurrencyAndTotalAsync(
        Basket basket,
        CancellationToken ct)
    {
        var (storeCurrencyCode, storeCurrencySymbol) = await ResolveStoreCurrencyAsync(ct);
        var storeTotal = currencyService != null
            ? currencyService.Round(basket.Total, storeCurrencyCode)
            : basket.Total;

        var targetCurrencyCode = !string.IsNullOrWhiteSpace(basket.Currency)
            ? basket.Currency.Trim().ToUpperInvariant()
            : storeCurrencyCode;

        if (string.Equals(targetCurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return (storeTotal, storeTotal, storeCurrencyCode, storeCurrencySymbol, 1m);
        }

        // Basket.Total is always in store currency; convert to the customer's display currency
        // only when a valid exchange rate is available.
        if (exchangeRateCache != null)
        {
            var rate = await exchangeRateCache.GetRateAsync(storeCurrencyCode, targetCurrencyCode, ct);
            if (rate is > 0m)
            {
                var converted = basket.Total * rate.Value;
                var displayTotal = currencyService != null
                    ? currencyService.Round(converted, targetCurrencyCode)
                    : Math.Round(converted, 2, MidpointRounding.AwayFromZero);
                var targetCurrencySymbol = currencyService?.GetCurrency(targetCurrencyCode).Symbol
                    ?? (!string.IsNullOrWhiteSpace(basket.CurrencySymbol) ? basket.CurrencySymbol : storeCurrencySymbol);
                return (displayTotal, storeTotal, targetCurrencyCode, targetCurrencySymbol, rate.Value);
            }
        }

        return (storeTotal, storeTotal, storeCurrencyCode, storeCurrencySymbol, 1m);
    }

    private async Task<(string CurrencyCode, string CurrencySymbol)> ResolveStoreCurrencyAsync(CancellationToken ct = default)
    {
        var effectiveMerchello = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : _merchelloSettings;

        var code = !string.IsNullOrWhiteSpace(effectiveMerchello.StoreCurrencyCode)
            ? effectiveMerchello.StoreCurrencyCode.Trim().ToUpperInvariant()
            : _merchelloSettings.StoreCurrencyCode;
        var symbol = !string.IsNullOrWhiteSpace(effectiveMerchello.CurrencySymbol)
            ? effectiveMerchello.CurrencySymbol
            : currencyService?.GetCurrency(code).Symbol ?? code;
        return (code, symbol);
    }

    private string FormatAmount(
        decimal amount,
        string? currencyCode,
        string? currencySymbol,
        string storeCode,
        string storeSymbol)
    {
        var code = !string.IsNullOrWhiteSpace(currencyCode)
            ? currencyCode
            : storeCode;

        if (currencyService != null)
        {
            var formatted = currencyService.FormatAmount(amount, code);
            if (!string.IsNullOrEmpty(formatted))
            {
                return formatted;
            }
        }

        var symbol = !string.IsNullOrWhiteSpace(currencySymbol)
            ? currencySymbol
            : storeSymbol;
        return $"{symbol}{amount:N2}";
    }

    private string BuildRecoveryLink(string token, AbandonedCheckoutSettings abandonedSettings, StoreSettings storeSettings)
    {
        var configured = !string.IsNullOrWhiteSpace(abandonedSettings.RecoveryUrlBase)
            ? abandonedSettings.RecoveryUrlBase
            : _settings.RecoveryUrlBase;
        var baseUrl = string.IsNullOrWhiteSpace(configured)
            ? "/checkout/recover"
            : configured.Trim();

        var tokenPath = $"{baseUrl.TrimEnd('/')}/{token}";
        if (Uri.TryCreate(tokenPath, UriKind.Absolute, out var absolute)
            && absolute.Scheme is "http" or "https")
        {
            return absolute.ToString();
        }

        return StoreUrlHelper.BuildStorefrontUrl(storeSettings.WebsiteUrl, tokenPath);
    }

    private static void StoreAddressSnapshots(AbandonedCheckout abandonedCheckout, Basket basket)
    {
        if (!string.IsNullOrWhiteSpace(basket.BillingAddress?.Email) ||
            !string.IsNullOrWhiteSpace(basket.BillingAddress?.Name))
        {
            abandonedCheckout.ExtendedData["BillingAddressJson"] = JsonSerializer.Serialize(basket.BillingAddress);
        }

        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode) ||
            !string.IsNullOrWhiteSpace(basket.ShippingAddress?.Name))
        {
            abandonedCheckout.ExtendedData["ShippingAddressJson"] = JsonSerializer.Serialize(basket.ShippingAddress);
        }
    }

    private void RestoreAddressAndCurrencySnapshots(AbandonedCheckout abandonedCheckout, Basket basket)
    {
        if (!string.IsNullOrEmpty(abandonedCheckout.CurrencyCode))
        {
            basket.Currency = abandonedCheckout.CurrencyCode;
            basket.CurrencySymbol = abandonedCheckout.CurrencySymbol ?? "";
            logger.LogDebug(
                "Restored currency {CurrencyCode} for basket {BasketId} from abandoned checkout",
                abandonedCheckout.CurrencyCode, basket.Id);
        }

        var billingStr = GetExtendedDataString(abandonedCheckout.ExtendedData, "BillingAddressJson");
        if (!string.IsNullOrEmpty(billingStr))
        {
            try
            {
                var billingAddress = JsonSerializer.Deserialize<Address>(billingStr);
                if (billingAddress != null)
                {
                    basket.BillingAddress = billingAddress;
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex,
                    "Failed to deserialize billing address from abandoned checkout {AbandonedCheckoutId}",
                    abandonedCheckout.Id);
            }
        }

        var shippingStr = GetExtendedDataString(abandonedCheckout.ExtendedData, "ShippingAddressJson");
        if (!string.IsNullOrEmpty(shippingStr))
        {
            try
            {
                var shippingAddress = JsonSerializer.Deserialize<Address>(shippingStr);
                if (shippingAddress != null)
                {
                    basket.ShippingAddress = shippingAddress;
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex,
                    "Failed to deserialize shipping address from abandoned checkout {AbandonedCheckoutId}",
                    abandonedCheckout.Id);
            }
        }
    }

    public async Task<string?> GetEmailSuppressionReasonAsync(
        Guid abandonedCheckoutId,
        string? fallbackEmail = null,
        CancellationToken ct = default)
    {
        AbandonedCheckout? checkout = null;
        if (abandonedCheckoutId != Guid.Empty)
        {
            using var readScope = efCoreScopeProvider.CreateScope();
            checkout = await readScope.ExecuteWithContextAsync(async db =>
                await db.AbandonedCheckouts
                    .AsNoTracking()
                    .FirstOrDefaultAsync(ac => ac.Id == abandonedCheckoutId, ct));
            readScope.Complete();
        }

        if (checkout != null)
        {
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(checkout.StoreId, multiStoreService, ct);
            using var checkoutStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
            return await EvaluateRecoverySuppressionAsync(checkout, abandonedSettings, ct);
        }

        var fallbackSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var normalizedEmail = fallbackEmail?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            return null;
        }

        using var fallbackScope = efCoreScopeProvider.CreateScope();
        var (hasEmailOptOut, matchedCustomers) = await fallbackScope.ExecuteWithContextAsync(async db =>
        {
            var optedOut = await db.AbandonedCheckouts
                .AsNoTracking()
                .AnyAsync(ac => ac.IsUnsubscribed && ac.Email != null && ac.Email.ToLower() == normalizedEmail, ct);

            var customers = await db.Customers
                .AsNoTracking()
                .Where(c => c.Email.ToLower() == normalizedEmail)
                .Select(c => new
                {
                    c.Id,
                    c.Email,
                    c.AcceptsMarketing,
                    c.AcceptsMarketingUpdatedAtUtc,
                    c.IsAnonymized
                })
                .ToListAsync(ct);

            var snapshots = customers
                .Select(c => new CustomerMarketingSnapshot(
                    c.Id,
                    c.Email.Trim().ToLowerInvariant(),
                    c.AcceptsMarketing,
                    c.AcceptsMarketingUpdatedAtUtc,
                    c.IsAnonymized))
                .ToList();

            return (optedOut, snapshots);
        });
        fallbackScope.Complete();

        if (hasEmailOptOut)
        {
            return "This email address has unsubscribed from cart recovery emails.";
        }

        if (matchedCustomers.Any(c => c.IsAnonymized))
        {
            return "This customer has been anonymized and cannot receive recovery emails.";
        }

        if (fallbackSettings.RequireMarketingConsent && !matchedCustomers.Any(c => c.AcceptsMarketing))
        {
            return "Marketing consent is required to send cart recovery emails for this store.";
        }

        if (matchedCustomers.Any(c => !c.AcceptsMarketing && c.AcceptsMarketingUpdatedAtUtc.HasValue))
        {
            return "This customer has opted out of marketing communications.";
        }

        return null;
    }

    private readonly record struct CustomerMarketingSnapshot(
        Guid Id,
        string Email,
        bool AcceptsMarketing,
        DateTime? AcceptsMarketingUpdatedAtUtc,
        bool IsAnonymized);

    private async Task<string?> EvaluateRecoverySuppressionAsync(
        AbandonedCheckout checkout,
        AbandonedCheckoutSettings abandonedSettings,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(checkout.Email))
        {
            return "No email address is associated with this checkout.";
        }

        if (checkout.IsUnsubscribed)
        {
            return "This customer has unsubscribed from cart recovery emails.";
        }

        if (abandonedSettings.RequireMarketingConsent && !checkout.AcceptsMarketing)
        {
            return "Marketing consent is required to send cart recovery emails for this store.";
        }

        var normalizedEmail = checkout.Email.Trim().ToLowerInvariant();
        var customerId = checkout.CustomerId;

        using var scope = efCoreScopeProvider.CreateScope();
        var (hasEmailOptOut, matchedCustomers) = await scope.ExecuteWithContextAsync(async db =>
        {
            var optedOut = await db.AbandonedCheckouts
                .AsNoTracking()
                .AnyAsync(ac => ac.IsUnsubscribed && ac.Email != null && ac.Email.ToLower() == normalizedEmail, ct);

            var customers = await db.Customers
                .AsNoTracking()
                .Where(c =>
                    (customerId.HasValue && c.Id == customerId.Value) ||
                    c.Email.ToLower() == normalizedEmail)
                .Select(c => new
                {
                    c.Id,
                    c.Email,
                    c.AcceptsMarketing,
                    c.AcceptsMarketingUpdatedAtUtc,
                    c.IsAnonymized
                })
                .ToListAsync(ct);

            var snapshots = customers
                .Select(c => new CustomerMarketingSnapshot(
                    c.Id,
                    c.Email.Trim().ToLowerInvariant(),
                    c.AcceptsMarketing,
                    c.AcceptsMarketingUpdatedAtUtc,
                    c.IsAnonymized))
                .ToList();

            return (optedOut, snapshots);
        });
        scope.Complete();

        return EvaluateRecoverySuppressionReason(checkout, abandonedSettings, hasEmailOptOut, matchedCustomers);
    }

    [CrossStoreQuery("An opt-out from recovery emails in one store counts in every store. It can only stop an email of the current store's checkouts.")]
    private async Task<(HashSet<string> UnsubscribedEmails, List<CustomerMarketingSnapshot> CustomerStates)>
        LoadSuppressionContextForCheckoutsAsync(IReadOnlyCollection<AbandonedCheckout> checkouts, CancellationToken ct)
    {
        var candidateCustomerIds = checkouts
            .Where(c => c.CustomerId.HasValue)
            .Select(c => c.CustomerId!.Value)
            .Distinct()
            .ToList();
        var candidateEmails = checkouts
            .Where(c => !string.IsNullOrWhiteSpace(c.Email))
            .Select(c => c.Email!.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var optedOut = candidateEmails.Count > 0
                ? await db.AbandonedCheckouts
                    .AsNoTracking()
                    .Where(ac => ac.IsUnsubscribed && ac.Email != null && candidateEmails.Contains(ac.Email.ToLower()))
                    .Select(ac => ac.Email!.ToLower())
                    .Distinct()
                    .ToListAsync(ct)
                : [];

            var customerStates = new List<CustomerMarketingSnapshot>();
            if (candidateCustomerIds.Count > 0 || candidateEmails.Count > 0)
            {
                var matchingCustomers = await db.Customers
                    .AsNoTracking()
                    .Where(c =>
                        (candidateCustomerIds.Count > 0 && candidateCustomerIds.Contains(c.Id)) ||
                        (candidateEmails.Count > 0 && candidateEmails.Contains(c.Email.ToLower())))
                    .Select(c => new
                    {
                        c.Id,
                        c.Email,
                        c.AcceptsMarketing,
                        c.AcceptsMarketingUpdatedAtUtc,
                        c.IsAnonymized
                    })
                    .ToListAsync(ct);

                customerStates.AddRange(matchingCustomers.Select(c => new CustomerMarketingSnapshot(
                    c.Id,
                    c.Email.Trim().ToLowerInvariant(),
                    c.AcceptsMarketing,
                    c.AcceptsMarketingUpdatedAtUtc,
                    c.IsAnonymized)));
            }

            return (new HashSet<string>(optedOut, StringComparer.OrdinalIgnoreCase), customerStates);
        });
        scope.Complete();
        return result;
    }

    private static string? EvaluateRecoverySuppressionForBatchCheckout(
        AbandonedCheckout checkout,
        AbandonedCheckoutSettings abandonedSettings,
        HashSet<string> unsubscribedEmails,
        Dictionary<Guid, CustomerMarketingSnapshot> customerStateById,
        Dictionary<string, IReadOnlyCollection<CustomerMarketingSnapshot>> customerStatesByEmail)
    {
        if (string.IsNullOrWhiteSpace(checkout.Email))
        {
            return "No email address is associated with this checkout.";
        }

        var normalizedEmail = checkout.Email.Trim().ToLowerInvariant();
        var hasEmailOptOut = unsubscribedEmails.Contains(normalizedEmail);

        List<CustomerMarketingSnapshot>? matched = null;
        if (checkout.CustomerId.HasValue && customerStateById.TryGetValue(checkout.CustomerId.Value, out var byId))
        {
            matched = [byId];
        }

        if (customerStatesByEmail.TryGetValue(normalizedEmail, out var byEmail))
        {
            if (matched == null)
            {
                matched = [.. byEmail];
            }
            else
            {
                foreach (var item in byEmail)
                {
                    if (matched.All(m => m.Id != item.Id))
                    {
                        matched.Add(item);
                    }
                }
            }
        }

        return EvaluateRecoverySuppressionReason(
            checkout,
            abandonedSettings,
            hasEmailOptOut,
            matched ?? (IReadOnlyCollection<CustomerMarketingSnapshot>)[]);
    }

    private static string? EvaluateRecoverySuppressionReason(
        AbandonedCheckout checkout,
        AbandonedCheckoutSettings abandonedSettings,
        bool hasEmailOptOut,
        IReadOnlyCollection<CustomerMarketingSnapshot> matchedCustomers)
    {
        if (string.IsNullOrWhiteSpace(checkout.Email))
        {
            return "No email address is associated with this checkout.";
        }

        if (checkout.IsUnsubscribed)
        {
            return "This customer has unsubscribed from cart recovery emails.";
        }

        if (hasEmailOptOut && !checkout.AcceptsMarketing)
        {
            return "This email address has unsubscribed from cart recovery emails.";
        }

        if (abandonedSettings.RequireMarketingConsent && !checkout.AcceptsMarketing)
        {
            return "Marketing consent is required to send cart recovery emails for this store.";
        }

        foreach (var customer in matchedCustomers)
        {
            if (customer.IsAnonymized)
            {
                return "This customer has been anonymized and cannot receive recovery emails.";
            }

            if (!customer.AcceptsMarketing &&
                (abandonedSettings.RequireMarketingConsent ||
                 (customer.AcceptsMarketingUpdatedAtUtc.HasValue &&
                  customer.AcceptsMarketingUpdatedAtUtc.Value >= checkout.DateCreated)))
            {
                return "This customer has opted out of marketing communications.";
            }
        }

        return null;
    }

    private static string? GetExtendedDataString(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value) || value == null)
            return null;
        return value.UnwrapJsonElement()?.ToString();
    }
}
