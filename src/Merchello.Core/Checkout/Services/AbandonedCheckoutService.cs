using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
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
    IExchangeRateCache? exchangeRateCache = null) : IAbandonedCheckoutService
{
    private readonly AbandonedCheckoutSettings _settings = settings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    // =====================================================
    // Activity Tracking
    // =====================================================

    public async Task TrackCheckoutActivityAsync(Guid basketId, CancellationToken ct = default)
    {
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
            : ((decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol)?)null;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync<bool>(async db =>
            {
                var existing = await db.AbandonedCheckouts
                    .FirstOrDefaultAsync(ac => ac.BasketId == basketId, ct);

                if (existing == null)
                {
                    return true;
                }

                UpdateCheckoutFromBasket(existing, basket, email: null, displaySnapshot);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }
    }

    public async Task TrackCheckoutActivityAsync(Basket basket, string? email = null, CancellationToken ct = default)
    {
        var displaySnapshot = await ResolveBasketCurrencyAndTotalAsync(basket, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var existing = await db.AbandonedCheckouts
                .FirstOrDefaultAsync(ac => ac.BasketId == basket.Id, ct);

            if (existing != null)
            {
                UpdateCheckoutFromBasket(existing, basket, email, displaySnapshot);
                await db.SaveChangesAsync(ct);
                return true;
            }

            if (string.IsNullOrWhiteSpace(email))
            {
                return true;
            }

            // Create new record only if we have an email
            var abandoned = CreateCheckoutSnapshot(basket, email, displaySnapshot);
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

                UpdateCheckoutFromBasket(concurrent, basket, email, displaySnapshot);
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

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.AbandonedCheckouts.AsNoTracking().AsQueryable();
            var isSqlite = db.Database.IsSqlite();

            // Apply filters
            if (parameters.Status.HasValue)
            {
                query = query.Where(ac => ac.Status == parameters.Status.Value);
            }

            if (parameters.FromDate.HasValue)
            {
                query = query.Where(ac => ac.DateCreated >= parameters.FromDate.Value);
            }

            if (parameters.ToDate.HasValue)
            {
                query = query.Where(ac => ac.DateCreated <= parameters.ToDate.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var search = parameters.Search.ToLower();
                query = query.Where(ac =>
                    (ac.Email != null && ac.Email.ToLower().Contains(search)) ||
                    (ac.CustomerName != null && ac.CustomerName.ToLower().Contains(search)));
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

            var dtos = items.Select(item => MapToListItemDto(item, storeCode, storeSymbol)).ToList();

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
                .FirstOrDefaultAsync(ac => ac.RecoveryToken == token, ct));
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
            abandoned = await scope.ExecuteWithContextAsync(async db =>
            {
                var record = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.Id == id, ct);
                if (record == null) return null;

                record.Status = AbandonedCheckoutStatus.Recovered;
                record.DateRecovered = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                return record;
            });
            scope.Complete();
        }

        if (abandoned != null)
        {
            // Publish notification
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
            abandoned = await scope.ExecuteWithContextAsync(async db =>
            {
                var record = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.Id == id, ct);
                if (record == null) return null;

                if (record.Status == AbandonedCheckoutStatus.Converted)
                {
                    // Idempotent behavior: do not re-convert or emit duplicate notifications.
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
            // Publish notification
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

    public async Task<bool> MarkRecoveryEmailSentAsync(Guid id, DateTime? sentUtc = null, CancellationToken ct = default)
    {
        var when = sentUtc ?? DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWithContextAsync(async db =>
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
    }

    // =====================================================
    // Recovery
    // =====================================================

    public Task<string> GenerateRecoveryLinkAsync(Guid id, CancellationToken ct = default)
        => GenerateRecoveryLinkAsync(id, forceRegenerate: false, ct);

    public async Task<string> GenerateRecoveryLinkAsync(Guid id, bool forceRegenerate, CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var token = await scope.ExecuteWithContextAsync(async db =>
        {
            var record = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.Id == id, ct);
            if (record == null) return null;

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

            return record.RecoveryToken;
        });
        scope.Complete();

        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException($"Abandoned checkout {id} not found");
        }

        return BuildRecoveryLink(token, storeSettings);
    }

    public async Task<CrudResult<Basket>> RestoreBasketFromRecoveryAsync(string token, CancellationToken ct = default)
    {
        var result = new CrudResult<Basket>();
        CheckoutRecoveredNotification? recoveredNotification = null;

        Basket? basket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            basket = await scope.ExecuteWithContextAsync(async db =>
            {
                // Find the abandoned checkout by token
                var abandoned = await db.AbandonedCheckouts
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

                // Check if token is expired
                if (abandoned.RecoveryTokenExpiresUtc < DateTime.UtcNow)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This recovery link has expired",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                // Check if already converted
                if (abandoned.Status == AbandonedCheckoutStatus.Converted)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This checkout has already been completed",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                if (abandoned.Status == AbandonedCheckoutStatus.Expired)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This recovery link has expired",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                // Find the basket
                var existingBasket = await db.Baskets
                    .FirstOrDefaultAsync(b => b.Id == abandoned.BasketId, ct);

                if (existingBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "The basket for this checkout no longer exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return null;
                }

                // Restore addresses and currency from the abandoned checkout snapshot
                // This is critical because HTTP session may have expired or user may be on a different device
                RestoreAddressAndCurrencySnapshots(abandoned, existingBasket);

                // Mark as recovered once (idempotent when link is reopened)
                if (abandoned.Status != AbandonedCheckoutStatus.Recovered)
                {
                    abandoned.Status = AbandonedCheckoutStatus.Recovered;
                    abandoned.DateRecovered = DateTime.UtcNow;
                    recoveredNotification = new CheckoutRecoveredNotification(
                        abandoned.Id,
                        abandoned.BasketId,
                        abandoned.Email,
                        abandoned.BasketTotal,
                        abandoned.DateAbandoned ?? abandoned.DateCreated,
                        abandoned.CurrencyCode);
                }

                // Save the tracked basket with restored addresses
                await db.SaveChangesAsync(ct);

                return existingBasket;
            });
            scope.Complete();
        }

        if (basket != null)
        {
            result.ResultObject = basket;

            // Publish recovered notification AFTER scope disposal to avoid nested scopes
            if (recoveredNotification != null)
            {
                await notificationPublisher.PublishAsync(recoveredNotification, ct);
            }
        }

        return result;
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

        List<(AbandonedCheckoutStatus Status, decimal BasketTotal, decimal? BasketTotalInStoreCurrency, string? CurrencyCode)> rows = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.AbandonedCheckouts.AsNoTracking().AsQueryable();

                if (from.HasValue)
                {
                    query = query.Where(ac => ac.DateCreated >= from.Value);
                }

                if (to.HasValue)
                {
                    query = query.Where(ac => ac.DateCreated <= to.Value);
                }

                var projected = await query
                    .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned ||
                                 ac.Status == AbandonedCheckoutStatus.Recovered ||
                                 ac.Status == AbandonedCheckoutStatus.Converted)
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
            CurrencySymbol = currencySymbol
        };
    }

    // =====================================================
    // Background Job Support
    // =====================================================

    public async Task DetectAbandonedCheckoutsAsync(TimeSpan abandonmentThreshold, CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        var cutoffTime = DateTime.UtcNow - abandonmentThreshold;
        var abandonedCheckouts = new List<AbandonedCheckout>();

        int count;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            count = await scope.ExecuteWithContextAsync(async db =>
            {
                var checkoutsToAbandon = await db.AbandonedCheckouts
                    .Where(ac => ac.Status == AbandonedCheckoutStatus.Active)
                    .Where(ac => ac.LastActivityUtc < cutoffTime)
                    .ToListAsync(ct);

                foreach (var checkout in checkoutsToAbandon)
                {
                    checkout.Status = AbandonedCheckoutStatus.Abandoned;
                    checkout.DateAbandoned = DateTime.UtcNow;

                    // Generate recovery token
                    checkout.RecoveryToken = GenerateRecoveryToken();
                    checkout.RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(abandonedSettings.RecoveryExpiryDays);
                }

                await db.SaveChangesAsync(ct);
                abandonedCheckouts.AddRange(checkoutsToAbandon);
                return checkoutsToAbandon.Count;
            });
            scope.Complete();
        }

        // Publish notifications AFTER transaction completes for webhooks/integrations
        foreach (var checkout in abandonedCheckouts)
        {
            var recoveryLink = !string.IsNullOrEmpty(checkout.RecoveryToken)
                ? BuildRecoveryLink(checkout.RecoveryToken, storeSettings)
                : null;

            await notificationPublisher.PublishAsync(
                new CheckoutAbandonedNotification(
                    checkout.Id,
                    checkout.BasketId,
                    checkout.Email,
                    checkout.CustomerName,
                    checkout.BasketTotal,
                    checkout.CurrencyCode,
                    recoveryLink),
                ct);
        }

        if (count > 0)
        {
            logger.LogInformation("Detected {Count} abandoned checkouts", count);
        }
    }

    public async Task SendScheduledRecoveryEmailsAsync(CancellationToken ct = default)
    {
        var abandonedSettings = await GetEffectiveAbandonedSettingsAsync(ct);
        var storeSettings = await GetEffectiveStoreSettingsAsync(ct);
        var (storeCode, storeSymbol) = await ResolveStoreCurrencyAsync(ct);

        // Phase 1 (read scope): Load candidate abandoned checkouts outside email publishing
        List<AbandonedCheckout> checkouts;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            checkouts = await readScope.ExecuteWithContextAsync(async db =>
                await db.AbandonedCheckouts
                    .AsNoTracking()
                    .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned)
                    .Where(ac => ac.RecoveryEmailsSent < abandonedSettings.MaxRecoveryEmails)
                    .ToListAsync(ct));
            readScope.Complete();
        }

        var dueNotifications = new List<(Guid CheckoutId, int NextEmailNumber, CheckoutAbandonedNotificationBase Notification)>();
        foreach (var checkout in checkouts)
        {
            var (shouldSend, notification) = GetNextEmailIfDue(checkout, abandonedSettings, storeSettings, storeCode, storeSymbol);
            if (shouldSend && notification != null)
            {
                dueNotifications.Add((checkout.Id, checkout.RecoveryEmailsSent + 1, notification));
            }
        }

        // Phase 2 (no scope): Publish recovery email notifications without holding DB locks
        foreach (var (checkoutId, nextEmailNumber, notification) in dueNotifications)
        {
            try
            {
                await PublishRecoveryNotificationAsync(notification, ct);
                await MarkRecoveryEmailSentAsync(checkoutId, DateTime.UtcNow, ct);

                logger.LogInformation(
                    "Sent recovery email {EmailNumber} for abandoned checkout {CheckoutId}",
                    nextEmailNumber, checkoutId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Failed to send recovery email {EmailNumber} for abandoned checkout {CheckoutId}",
                    nextEmailNumber, checkoutId);
            }
        }
    }

    public async Task ExpireOldRecoveriesAsync(TimeSpan expiryThreshold, CancellationToken ct = default)
    {
        var cutoffTime = DateTime.UtcNow - expiryThreshold;

        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            var checkoutsToExpire = await db.AbandonedCheckouts
                .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned)
                .Where(ac => ac.DateAbandoned < cutoffTime)
                .ToListAsync(ct);

            foreach (var checkout in checkoutsToExpire)
            {
                checkout.Status = AbandonedCheckoutStatus.Expired;
                checkout.DateExpired = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);
            return checkoutsToExpire.Count;
        });
        scope.Complete();

        if (count > 0)
        {
            logger.LogInformation("Expired {Count} old abandoned checkouts", count);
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

        try
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            return runtime.AbandonedCheckout;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed abandoned checkout settings, falling back to appsettings defaults.");
            return _settings;
        }
    }

    private async Task<StoreSettings> GetEffectiveStoreSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _merchelloSettings.Store ?? new StoreSettings();
        }

        try
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            return runtime.Merchello.Store ?? _merchelloSettings.Store ?? new StoreSettings();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed store settings, falling back to appsettings defaults.");
            return _merchelloSettings.Store ?? new StoreSettings();
        }
    }

    private (bool ShouldSend, CheckoutAbandonedNotificationBase? Notification) GetNextEmailIfDue(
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
                => (true, BuildNotification<CheckoutAbandonedFirstNotification>(checkout, 1, storeSettings, storeCode, storeSymbol)),

            // Reminder: X hours after first email was sent
            1 when checkout.LastRecoveryEmailSentUtc?.AddHours(settings.ReminderEmailDelayHours) <= now
                => (true, BuildNotification<CheckoutAbandonedReminderNotification>(checkout, 2, storeSettings, storeCode, storeSymbol)),

            // Final: X hours after reminder was sent
            2 when checkout.LastRecoveryEmailSentUtc?.AddHours(settings.FinalEmailDelayHours) <= now
                => (true, BuildNotification<CheckoutAbandonedFinalNotification>(checkout, 3, storeSettings, storeCode, storeSymbol)),

            _ => (false, null)
        };
    }

    private TNotification BuildNotification<TNotification>(
        AbandonedCheckout checkout,
        int sequenceNumber,
        StoreSettings storeSettings,
        string storeCode,
        string storeSymbol)
        where TNotification : CheckoutAbandonedNotificationBase, new()
    {
        var recoveryLink = !string.IsNullOrEmpty(checkout.RecoveryToken)
            ? BuildRecoveryLink(checkout.RecoveryToken, storeSettings)
            : null;

        return new TNotification
        {
            AbandonedCheckoutId = checkout.Id,
            BasketId = checkout.BasketId,
            CustomerEmail = checkout.Email,
            CustomerName = checkout.CustomerName,
            BasketTotal = checkout.BasketTotal,
            CurrencyCode = checkout.CurrencyCode,
            CurrencySymbol = checkout.CurrencySymbol,
            FormattedTotal = FormatAmount(checkout.BasketTotal, checkout.CurrencyCode, checkout.CurrencySymbol, storeCode, storeSymbol),
            RecoveryLink = recoveryLink,
            EmailSequenceNumber = sequenceNumber,
            ItemCount = checkout.ItemCount
        };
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
        string storeSymbol)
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
            CurrencyCode = checkout.CurrencyCode
        };
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var text = $"{ex.Message} {ex.InnerException?.Message}".ToLowerInvariant();
        return text.Contains("unique") || text.Contains("duplicate");
    }

    private static void ResetRecoveredOrAbandonedToActive(AbandonedCheckout checkout)
    {
        // This allows re-abandonment if the customer leaves again.
        if (checkout.Status == AbandonedCheckoutStatus.Recovered ||
            checkout.Status == AbandonedCheckoutStatus.Abandoned)
        {
            checkout.Status = AbandonedCheckoutStatus.Active;
            checkout.RecoveryEmailsSent = 0;
            checkout.DateAbandoned = null;
        }
    }

    private AbandonedCheckout CreateCheckoutSnapshot(
        Basket basket,
        string email,
        (decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol) displaySnapshot)
    {
        var snapshot = new AbandonedCheckout
        {
            BasketId = basket.Id,
            CustomerId = basket.CustomerId,
            Email = email,
            BasketTotal = displaySnapshot.BasketTotal,
            BasketTotalInStoreCurrency = displaySnapshot.BasketTotalInStoreCurrency,
            CurrencyCode = displaySnapshot.CurrencyCode,
            CurrencySymbol = displaySnapshot.CurrencySymbol,
            ItemCount = CountBasketItems(basket),
            CustomerName = basket.BillingAddress?.Name,
            Status = AbandonedCheckoutStatus.Active
        };

        StoreAddressSnapshots(snapshot, basket);
        return snapshot;
    }

    private void UpdateCheckoutFromBasket(
        AbandonedCheckout checkout,
        Basket? basket,
        string? email,
        (decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol)? displaySnapshot)
    {
        checkout.LastActivityUtc = DateTime.UtcNow;
        ResetRecoveredOrAbandonedToActive(checkout);

        if (!string.IsNullOrWhiteSpace(email) && checkout.Email != email)
        {
            checkout.Email = email;
        }

        if (basket == null || displaySnapshot == null)
        {
            return;
        }

        checkout.BasketTotal = displaySnapshot.Value.BasketTotal;
        checkout.BasketTotalInStoreCurrency = displaySnapshot.Value.BasketTotalInStoreCurrency;
        checkout.ItemCount = CountBasketItems(basket);
        checkout.CurrencyCode = displaySnapshot.Value.CurrencyCode;
        checkout.CurrencySymbol = displaySnapshot.Value.CurrencySymbol;
        checkout.CustomerName = basket.BillingAddress?.Name;
        StoreAddressSnapshots(checkout, basket);
    }

    private static int CountBasketItems(Basket basket)
    {
        return basket.LineItems
            .Where(li => li.LineItemType is Accounting.Models.LineItemType.Product or Accounting.Models.LineItemType.Custom)
            .Sum(li => li.Quantity);
    }

    private async Task<(decimal BasketTotal, decimal BasketTotalInStoreCurrency, string CurrencyCode, string CurrencySymbol)> ResolveBasketCurrencyAndTotalAsync(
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
            return (storeTotal, storeTotal, storeCurrencyCode, storeCurrencySymbol);
        }

        // Basket.Total is always in store currency; convert to the customer's display currency
        // only when a valid exchange rate is available. Otherwise fall back to store currency
        // so store amounts are never labeled with a foreign currency code/symbol.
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
                return (displayTotal, storeTotal, targetCurrencyCode, targetCurrencySymbol);
            }
        }

        return (storeTotal, storeTotal, storeCurrencyCode, storeCurrencySymbol);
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

    private string BuildRecoveryLink(string token, StoreSettings storeSettings)
    {
        var configured = _settings.RecoveryUrlBase;
        var baseUrl = string.IsNullOrWhiteSpace(configured)
            ? "/checkout/recover"
            : configured.Trim();

        var tokenPath = $"{baseUrl.TrimEnd('/')}/{token}";
        if (Uri.TryCreate(tokenPath, UriKind.Absolute, out var absolute)
            && absolute.Scheme is "http" or "https")
        {
            return absolute.ToString();
        }

        if (Uri.TryCreate(storeSettings.WebsiteUrl, UriKind.Absolute, out var websiteUri))
        {
            var relative = tokenPath.StartsWith('/') ? tokenPath : $"/{tokenPath}";
            return new Uri(websiteUri, relative).ToString();
        }

        return tokenPath;
    }

    private static string GetStatusDisplay(AbandonedCheckoutStatus status) => status switch
    {
        AbandonedCheckoutStatus.Active => "Active",
        AbandonedCheckoutStatus.Abandoned => "Abandoned",
        AbandonedCheckoutStatus.Recovered => "Recovered",
        AbandonedCheckoutStatus.Converted => "Converted",
        AbandonedCheckoutStatus.Expired => "Expired",
        _ => "Unknown"
    };

    private static string GetStatusCssClass(AbandonedCheckoutStatus status) => status switch
    {
        AbandonedCheckoutStatus.Active => "default",
        AbandonedCheckoutStatus.Abandoned => "warning",
        AbandonedCheckoutStatus.Recovered => "positive",
        AbandonedCheckoutStatus.Converted => "positive",
        AbandonedCheckoutStatus.Expired => "cancelled",
        _ => "default"
    };

    /// <summary>
    /// Stores billing and shipping address snapshots in the abandoned checkout's ExtendedData.
    /// This ensures addresses can be recovered even if the HTTP session expires.
    /// </summary>
    private static void StoreAddressSnapshots(AbandonedCheckout abandonedCheckout, Basket basket)
    {
        // Only store addresses if they have meaningful data (at least email for billing)
        if (!string.IsNullOrWhiteSpace(basket.BillingAddress?.Email) ||
            !string.IsNullOrWhiteSpace(basket.BillingAddress?.Name))
        {
            abandonedCheckout.ExtendedData["BillingAddressJson"] = JsonSerializer.Serialize(basket.BillingAddress);
        }

        // Store shipping address if it has meaningful data
        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode) ||
            !string.IsNullOrWhiteSpace(basket.ShippingAddress?.Name))
        {
            abandonedCheckout.ExtendedData["ShippingAddressJson"] = JsonSerializer.Serialize(basket.ShippingAddress);
        }
    }

    /// <summary>
    /// Restores address snapshots from the abandoned checkout's ExtendedData to the basket.
    /// Also restores currency from the abandoned checkout record.
    /// </summary>
    private void RestoreAddressAndCurrencySnapshots(AbandonedCheckout abandonedCheckout, Basket basket)
    {
        // Restore currency from the abandoned checkout record
        if (!string.IsNullOrEmpty(abandonedCheckout.CurrencyCode))
        {
            basket.Currency = abandonedCheckout.CurrencyCode;
            basket.CurrencySymbol = abandonedCheckout.CurrencySymbol ?? "";
            logger.LogDebug(
                "Restored currency {CurrencyCode} for basket {BasketId} from abandoned checkout",
                abandonedCheckout.CurrencyCode, basket.Id);
        }

        // Restore billing address from snapshot
        var billingStr = GetExtendedDataString(abandonedCheckout.ExtendedData, "BillingAddressJson");
        if (!string.IsNullOrEmpty(billingStr))
        {
            try
            {
                var billingAddress = JsonSerializer.Deserialize<Address>(billingStr);
                if (billingAddress != null)
                {
                    basket.BillingAddress = billingAddress;
                    logger.LogDebug(
                        "Restored billing address for basket {BasketId} from abandoned checkout",
                        basket.Id);
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex,
                    "Failed to deserialize billing address from abandoned checkout {AbandonedCheckoutId}",
                    abandonedCheckout.Id);
            }
        }

        // Restore shipping address from snapshot
        var shippingStr = GetExtendedDataString(abandonedCheckout.ExtendedData, "ShippingAddressJson");
        if (!string.IsNullOrEmpty(shippingStr))
        {
            try
            {
                var shippingAddress = JsonSerializer.Deserialize<Address>(shippingStr);
                if (shippingAddress != null)
                {
                    basket.ShippingAddress = shippingAddress;
                    logger.LogDebug(
                        "Restored shipping address for basket {BasketId} from abandoned checkout",
                        basket.Id);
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

    /// <summary>
    /// Helper to get a string value from ExtendedData, handling both string and JsonElement types.
    /// When EF Core deserializes JSON columns, values may be JsonElement instead of string.
    /// </summary>
    private static string? GetExtendedDataString(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value) || value == null)
            return null;
        return value.UnwrapJsonElement()?.ToString();
    }
}
