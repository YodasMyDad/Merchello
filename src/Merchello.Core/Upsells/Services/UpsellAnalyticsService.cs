using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Analytics service with bounded buffered writes for high-volume impression/click events.
/// Clicks and impressions are buffered and drained asynchronously. Conversions are written directly.
/// </summary>
public class UpsellAnalyticsService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<UpsellAnalyticsService> logger,
    IHttpContextAccessor? httpContextAccessor = null) : IUpsellAnalyticsService, IDisposable, IAsyncDisposable
{
    private StoreScopeFilter? ResolveStoreScopeFilter() =>
        StoreContext.TryGetAmbientScopeFilter(httpContextAccessor);
    private readonly ConcurrentQueue<UpsellEvent> _eventBuffer = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private const int FlushIntervalMs = 5000;
    private const int FlushBatchSize = 500;
    private const int MaxQueuedEvents = 10_000;
    private const int MaxConsecutiveTransientRetries = 3;
    private const int RuleIdChunkSize = 500;

    private int _disposed;
    private int _bufferedCount;
    private int _loopStarted;
    private int _consecutiveTransientFailures;
    private Task? _backgroundFlushTask;

    private void EnsureBackgroundFlushLoopStarted()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _loopStarted, 1, 0) == 0)
        {
            _backgroundFlushTask = HostedServiceRuntimeGate.RunIsolatedAsync(
                RunFlushLoopAsync,
                _shutdownCts.Token);
        }
    }

    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(FlushIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await TryFlushAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Periodic upsell analytics flush failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    // =====================================================
    // Event Recording
    // =====================================================

    /// <inheritdoc />
    public Task RecordImpressionAsync(RecordUpsellEventParameters parameters, CancellationToken ct = default)
    {
        return RecordBufferedEventAsync(parameters, UpsellEventType.Impression, ct);
    }

    /// <inheritdoc />
    public Task RecordClickAsync(RecordUpsellEventParameters parameters, CancellationToken ct = default)
    {
        return RecordBufferedEventAsync(parameters, UpsellEventType.Click, ct);
    }

    /// <inheritdoc />
    public async Task RecordConversionAsync(RecordUpsellConversionParameters parameters, CancellationToken ct = default)
    {
        if (parameters.UpsellRuleId == Guid.Empty)
            return;

        var evt = new UpsellEvent
        {
            Id = GuidExtensions.NewSequentialGuid,
            UpsellRuleId = parameters.UpsellRuleId,
            EventType = UpsellEventType.Conversion,
            ProductId = parameters.ProductId,
            CustomerId = parameters.CustomerId,
            InvoiceId = parameters.InvoiceId,
            Amount = parameters.Amount,
            DisplayLocation = parameters.DisplayLocation,
            DateCreated = DateTime.UtcNow
        };

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var ruleExists = await db.UpsellRules
                .AsNoTracking()
                .AnyAsync(r => r.Id == parameters.UpsellRuleId, ct);

            if (!ruleExists)
            {
                logger.LogWarning(
                    "Skipping upsell conversion event for non-existent rule {UpsellRuleId}",
                    parameters.UpsellRuleId);
                return false;
            }

            // The first time can have counted it before the site stopped
            if (RepeatedNotifications.IsRunning && evt.InvoiceId != null &&
                await db.UpsellEvents.AnyAsync(
                    e => e.InvoiceId == evt.InvoiceId &&
                         e.UpsellRuleId == evt.UpsellRuleId &&
                         e.ProductId == evt.ProductId &&
                         e.EventType == UpsellEventType.Conversion,
                    ct))
            {
                return false;
            }

            db.UpsellEvents.Add(evt);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
    }

    private Task RecordBufferedEventAsync(
        RecordUpsellEventParameters parameters,
        UpsellEventType eventType,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || parameters.UpsellRuleId == Guid.Empty)
            return Task.CompletedTask;

        EnsureBackgroundFlushLoopStarted();

        // Enforce hard cap on buffered events by evicting oldest entries if full
        while (Volatile.Read(ref _bufferedCount) >= MaxQueuedEvents && _eventBuffer.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _bufferedCount);
        }

        _eventBuffer.Enqueue(CreateEvent(parameters, eventType));
        var bufferedCount = Interlocked.Increment(ref _bufferedCount);

        if (bufferedCount >= FlushBatchSize)
            return HostedServiceRuntimeGate.RunIsolatedAsync(FlushAsync, _shutdownCts.Token);

        return Task.CompletedTask;
    }

    // =====================================================
    // Reporting
    // =====================================================

    /// <inheritdoc />
    public async Task<UpsellPerformanceDto?> GetPerformanceAsync(GetUpsellPerformanceParameters parameters, CancellationToken ct = default)
    {
        var scopeFilter = ResolveStoreScopeFilter();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var rulesQuery = db.UpsellRules.AsNoTracking();
            if (scopeFilter != null)
            {
                rulesQuery = rulesQuery.ApplyStoreScope(scopeFilter, r => r.StoreId);
            }

            var rule = await rulesQuery
                .FirstOrDefaultAsync(r => r.Id == parameters.UpsellRuleId, ct);

            if (rule == null)
                return null;

            var query = db.UpsellEvents
                .AsNoTracking()
                .Where(e => e.UpsellRuleId == parameters.UpsellRuleId);

            if (parameters.StartDate.HasValue)
                query = query.Where(e => e.DateCreated >= parameters.StartDate.Value);
            if (parameters.EndDate.HasValue)
                query = query.Where(e => e.DateCreated <= parameters.EndDate.Value);

            var countsByType = await query
                .GroupBy(e => e.EventType)
                .Select(g => new { EventType = g.Key, Count = g.Count() })
                .ToListAsync(ct);

            var impressions = countsByType.FirstOrDefault(x => x.EventType == UpsellEventType.Impression)?.Count ?? 0;
            var clicks = countsByType.FirstOrDefault(x => x.EventType == UpsellEventType.Click)?.Count ?? 0;
            var conversions = countsByType.FirstOrDefault(x => x.EventType == UpsellEventType.Conversion)?.Count ?? 0;

            var uniqueCustomersCount = await query
                .Where(e => e.CustomerId.HasValue)
                .Select(e => e.CustomerId!.Value)
                .Distinct()
                .CountAsync(ct);

            var firstImpression = await query
                .Where(e => e.EventType == UpsellEventType.Impression)
                .OrderBy(e => e.DateCreated)
                .Select(e => (DateTime?)e.DateCreated)
                .FirstOrDefaultAsync(ct);

            var lastConversion = await query
                .Where(e => e.EventType == UpsellEventType.Conversion)
                .OrderByDescending(e => e.DateCreated)
                .Select(e => (DateTime?)e.DateCreated)
                .FirstOrDefaultAsync(ct);

            var dailyCounts = await query
                .GroupBy(e => new { e.DateCreated.Year, e.DateCreated.Month, e.DateCreated.Day, e.EventType })
                .Select(g => new
                {
                    g.Key.Year,
                    g.Key.Month,
                    g.Key.Day,
                    g.Key.EventType,
                    Count = g.Count()
                })
                .ToListAsync(ct);

            // Decimal Sum fails on SQLite (ef_sum); load only the small conversion subset
            var conversionRows = await query
                .Where(e => e.EventType == UpsellEventType.Conversion)
                .Select(e => new { e.DateCreated, e.Amount })
                .ToListAsync(ct);

            var revenue = conversionRows.Sum(c => c.Amount ?? 0m);
            var revenueByDate = conversionRows
                .GroupBy(c => DateOnly.FromDateTime(c.DateCreated))
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Amount ?? 0m));

            var eventsByDate = BuildEventsByDate(
                dailyCounts.Select(d => (new DateOnly(d.Year, d.Month, d.Day), d.EventType, d.Count)),
                revenueByDate);

            return new UpsellPerformanceDto
            {
                UpsellRuleId = rule.Id,
                Name = rule.Name,
                TotalImpressions = impressions,
                TotalClicks = clicks,
                TotalConversions = conversions,
                ClickThroughRate = impressions > 0 ? Math.Round((decimal)clicks / impressions * 100, 2) : 0,
                ConversionRate = clicks > 0 ? Math.Round((decimal)conversions / clicks * 100, 2) : 0,
                TotalRevenue = revenue,
                AverageOrderValue = conversions > 0 ? Math.Round(revenue / conversions, 2) : 0,
                UniqueCustomersCount = uniqueCustomersCount,
                FirstImpression = firstImpression,
                LastConversion = lastConversion,
                EventsByDate = eventsByDate
            };
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<UpsellSummaryDto>> GetSummaryAsync(UpsellReportParameters parameters, CancellationToken ct = default)
    {
        var scopeFilter = ResolveStoreScopeFilter();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.UpsellEvents.AsNoTracking().AsQueryable();
            if (scopeFilter != null)
            {
                var scopedRules = db.UpsellRules.AsNoTracking().ApplyStoreScope(scopeFilter, r => r.StoreId);
                query = query.Where(e => scopedRules.Any(r => r.Id == e.UpsellRuleId));
            }

            if (parameters.StartDate.HasValue)
                query = query.Where(e => e.DateCreated >= parameters.StartDate.Value);
            if (parameters.EndDate.HasValue)
                query = query.Where(e => e.DateCreated <= parameters.EndDate.Value);

            var countsByRule = await query
                .GroupBy(e => e.UpsellRuleId)
                .Select(g => new
                {
                    UpsellRuleId = g.Key,
                    Impressions = g.Count(e => e.EventType == UpsellEventType.Impression),
                    Clicks = g.Count(e => e.EventType == UpsellEventType.Click),
                    Conversions = g.Count(e => e.EventType == UpsellEventType.Conversion),
                })
                .ToListAsync(ct);

            var conversions = await query
                .Where(e => e.EventType == UpsellEventType.Conversion)
                .Select(e => new { e.UpsellRuleId, e.Amount })
                .ToListAsync(ct);

            var revenueLookup = conversions
                .GroupBy(e => e.UpsellRuleId)
                .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount ?? 0m));

            var topEntries = countsByRule
                .Select(x => new
                {
                    x.UpsellRuleId,
                    x.Impressions,
                    x.Clicks,
                    x.Conversions,
                    Revenue = revenueLookup.GetValueOrDefault(x.UpsellRuleId, 0m)
                })
                .OrderByDescending(x => x.Revenue)
                .Take(parameters.TopN ?? 20)
                .ToList();

            var ruleIds = topEntries.Select(x => x.UpsellRuleId).ToList();
            var rules = await LoadRuleMetadataAsync(db, ruleIds, ct);

            return topEntries.Select(x =>
            {
                var hasRule = rules.TryGetValue(x.UpsellRuleId, out var rule);
                return new UpsellSummaryDto
                {
                    Id = x.UpsellRuleId,
                    Name = hasRule ? rule.Name : "Unknown",
                    Status = hasRule ? rule.Status : UpsellStatus.Draft,
                    Impressions = x.Impressions,
                    Clicks = x.Clicks,
                    Conversions = x.Conversions,
                    Revenue = x.Revenue,
                    ClickThroughRate = x.Impressions > 0 ? Math.Round((decimal)x.Clicks / x.Impressions * 100, 2) : 0,
                    ConversionRate = x.Clicks > 0 ? Math.Round((decimal)x.Conversions / x.Clicks * 100, 2) : 0
                };
            }).ToList();
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, UpsellSummaryDto>> GetSummariesByRuleIdsAsync(
        List<Guid> ruleIds,
        CancellationToken ct = default)
    {
        var distinctRuleIds = ruleIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (distinctRuleIds.Count == 0)
            return new Dictionary<Guid, UpsellSummaryDto>();

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var summaries = new Dictionary<Guid, UpsellSummaryDto>();

            foreach (var chunk in distinctRuleIds.Chunk(RuleIdChunkSize))
            {
                var chunkList = chunk.ToList();

                var countsByRule = await db.UpsellEvents
                    .AsNoTracking()
                    .Where(e => chunkList.Contains(e.UpsellRuleId))
                    .GroupBy(e => e.UpsellRuleId)
                    .Select(g => new
                    {
                        UpsellRuleId = g.Key,
                        Impressions = g.Count(e => e.EventType == UpsellEventType.Impression),
                        Clicks = g.Count(e => e.EventType == UpsellEventType.Click),
                        Conversions = g.Count(e => e.EventType == UpsellEventType.Conversion),
                    })
                    .ToListAsync(ct);

                var conversions = await db.UpsellEvents
                    .AsNoTracking()
                    .Where(e => chunkList.Contains(e.UpsellRuleId) && e.EventType == UpsellEventType.Conversion)
                    .Select(e => new { e.UpsellRuleId, e.Amount })
                    .ToListAsync(ct);

                var revenueLookup = conversions
                    .GroupBy(e => e.UpsellRuleId)
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount ?? 0m));

                var rules = await LoadRuleMetadataAsync(db, chunkList, ct);

                foreach (var count in countsByRule)
                {
                    var hasRule = rules.TryGetValue(count.UpsellRuleId, out var rule);
                    var revenue = revenueLookup.GetValueOrDefault(count.UpsellRuleId, 0m);

                    summaries[count.UpsellRuleId] = new UpsellSummaryDto
                    {
                        Id = count.UpsellRuleId,
                        Name = hasRule ? rule.Name : "Unknown",
                        Status = hasRule ? rule.Status : UpsellStatus.Draft,
                        Impressions = count.Impressions,
                        Clicks = count.Clicks,
                        Conversions = count.Conversions,
                        Revenue = revenue,
                        ClickThroughRate = count.Impressions > 0
                            ? Math.Round((decimal)count.Clicks / count.Impressions * 100, 2)
                            : 0,
                        ConversionRate = count.Clicks > 0
                            ? Math.Round((decimal)count.Conversions / count.Clicks * 100, 2)
                            : 0
                    };
                }
            }

            return summaries;
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<UpsellDashboardDto> GetDashboardAsync(UpsellDashboardParameters parameters, CancellationToken ct = default)
    {
        var scopeFilter = ResolveStoreScopeFilter();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var rulesQuery = db.UpsellRules.AsNoTracking();
            if (scopeFilter != null)
            {
                rulesQuery = rulesQuery.ApplyStoreScope(scopeFilter, r => r.StoreId);
            }

            var activeRuleCount = await rulesQuery
                .CountAsync(r => r.Status == UpsellStatus.Active, ct);

            var query = db.UpsellEvents.AsNoTracking().AsQueryable();
            if (scopeFilter != null)
            {
                query = query.Where(e => rulesQuery.Any(r => r.Id == e.UpsellRuleId));
            }

            if (parameters.StartDate.HasValue)
                query = query.Where(e => e.DateCreated >= parameters.StartDate.Value);
            if (parameters.EndDate.HasValue)
                query = query.Where(e => e.DateCreated <= parameters.EndDate.Value);

            // SQL aggregation by rule gives both overall totals and top performer counts without a nested scope
            var countsByRule = await query
                .GroupBy(e => e.UpsellRuleId)
                .Select(g => new
                {
                    UpsellRuleId = g.Key,
                    Impressions = g.Count(e => e.EventType == UpsellEventType.Impression),
                    Clicks = g.Count(e => e.EventType == UpsellEventType.Click),
                    Conversions = g.Count(e => e.EventType == UpsellEventType.Conversion),
                })
                .ToListAsync(ct);

            var totalImpressions = countsByRule.Sum(x => x.Impressions);
            var totalClicks = countsByRule.Sum(x => x.Clicks);
            var totalConversions = countsByRule.Sum(x => x.Conversions);

            var conversionRows = await query
                .Where(e => e.EventType == UpsellEventType.Conversion)
                .Select(e => new { e.UpsellRuleId, e.DateCreated, e.Amount })
                .ToListAsync(ct);

            var totalRevenue = conversionRows.Sum(c => c.Amount ?? 0m);
            var revenueByRule = conversionRows
                .GroupBy(c => c.UpsellRuleId)
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Amount ?? 0m));

            var topEntries = countsByRule
                .Select(x => new
                {
                    x.UpsellRuleId,
                    x.Impressions,
                    x.Clicks,
                    x.Conversions,
                    Revenue = revenueByRule.GetValueOrDefault(x.UpsellRuleId, 0m)
                })
                .OrderByDescending(x => x.Revenue)
                .Take(5)
                .ToList();

            var topRuleIds = topEntries.Select(x => x.UpsellRuleId).ToList();
            var topRules = await LoadRuleMetadataAsync(db, topRuleIds, ct);

            var topPerformers = topEntries.Select(x =>
            {
                var hasRule = topRules.TryGetValue(x.UpsellRuleId, out var rule);
                return new UpsellSummaryDto
                {
                    Id = x.UpsellRuleId,
                    Name = hasRule ? rule.Name : "Unknown",
                    Status = hasRule ? rule.Status : UpsellStatus.Draft,
                    Impressions = x.Impressions,
                    Clicks = x.Clicks,
                    Conversions = x.Conversions,
                    Revenue = x.Revenue,
                    ClickThroughRate = x.Impressions > 0 ? Math.Round((decimal)x.Clicks / x.Impressions * 100, 2) : 0,
                    ConversionRate = x.Clicks > 0 ? Math.Round((decimal)x.Conversions / x.Clicks * 100, 2) : 0
                };
            }).ToList();

            var dailyCounts = await query
                .GroupBy(e => new { e.DateCreated.Year, e.DateCreated.Month, e.DateCreated.Day, e.EventType })
                .Select(g => new
                {
                    g.Key.Year,
                    g.Key.Month,
                    g.Key.Day,
                    g.Key.EventType,
                    Count = g.Count()
                })
                .ToListAsync(ct);

            var revenueByDate = conversionRows
                .GroupBy(c => DateOnly.FromDateTime(c.DateCreated))
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Amount ?? 0m));

            var trendByDate = BuildEventsByDate(
                dailyCounts.Select(d => (new DateOnly(d.Year, d.Month, d.Day), d.EventType, d.Count)),
                revenueByDate);

            return new UpsellDashboardDto
            {
                TotalActiveRules = activeRuleCount,
                TotalImpressions = totalImpressions,
                TotalClicks = totalClicks,
                TotalConversions = totalConversions,
                OverallClickThroughRate = totalImpressions > 0
                    ? Math.Round((decimal)totalClicks / totalImpressions * 100, 2)
                    : 0,
                OverallConversionRate = totalClicks > 0
                    ? Math.Round((decimal)totalConversions / totalClicks * 100, 2)
                    : 0,
                TotalRevenue = totalRevenue,
                TopPerformers = topPerformers,
                TrendByDate = trendByDate
            };
        });

        scope.Complete();
        return result;
    }

    private static async Task<Dictionary<Guid, (string Name, UpsellStatus Status)>> LoadRuleMetadataAsync(
        MerchelloDbContext db,
        List<Guid> ruleIds,
        CancellationToken ct)
    {
        if (ruleIds.Count == 0)
            return new Dictionary<Guid, (string Name, UpsellStatus Status)>();

        var result = new Dictionary<Guid, (string Name, UpsellStatus Status)>();
        foreach (var chunk in ruleIds.Distinct().Chunk(RuleIdChunkSize))
        {
            var chunkList = chunk.ToList();
            var rows = await db.UpsellRules
                .AsNoTracking()
                .Where(r => chunkList.Contains(r.Id))
                .Select(r => new { r.Id, r.Name, r.Status })
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                result[row.Id] = (row.Name, row.Status);
            }
        }

        return result;
    }

    private static List<UpsellEventsByDateDto> BuildEventsByDate(
        IEnumerable<(DateOnly Date, UpsellEventType EventType, int Count)> dailyCounts,
        Dictionary<DateOnly, decimal> revenueByDate)
    {
        var buckets = new Dictionary<DateOnly, UpsellEventsByDateDto>();

        foreach (var (date, eventType, count) in dailyCounts)
        {
            if (!buckets.TryGetValue(date, out var entry))
            {
                entry = new UpsellEventsByDateDto { Date = date };
                buckets[date] = entry;
            }

            switch (eventType)
            {
                case UpsellEventType.Impression:
                    entry.Impressions += count;
                    break;
                case UpsellEventType.Click:
                    entry.Clicks += count;
                    break;
                case UpsellEventType.Conversion:
                    entry.Conversions += count;
                    break;
            }
        }

        foreach (var (date, revenue) in revenueByDate)
        {
            if (!buckets.TryGetValue(date, out var entry))
            {
                entry = new UpsellEventsByDateDto { Date = date };
                buckets[date] = entry;
            }

            entry.Revenue = revenue;
        }

        return buckets.Values
            .OrderBy(x => x.Date)
            .ToList();
    }

    // =====================================================
    // Buffer Management
    // =====================================================

    private static UpsellEvent CreateEvent(RecordUpsellEventParameters parameters, UpsellEventType eventType) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            UpsellRuleId = parameters.UpsellRuleId,
            EventType = eventType,
            ProductId = parameters.ProductId,
            BasketId = parameters.BasketId,
            CustomerId = parameters.CustomerId,
            DisplayLocation = parameters.DisplayLocation,
            DateCreated = DateTime.UtcNow
        };

    private Task FlushAsync(CancellationToken ct)
        => FlushCoreAsync(ct, waitForLock: true, allowWhenDisposed: false);

    private Task TryFlushAsync(CancellationToken ct)
        => FlushCoreAsync(ct, waitForLock: false, allowWhenDisposed: false);

    private async Task FlushCoreAsync(CancellationToken ct, bool waitForLock, bool allowWhenDisposed)
    {
        if (!allowWhenDisposed && Volatile.Read(ref _disposed) != 0)
            return;

        var lockTaken = false;
        if (waitForLock)
        {
            await _flushLock.WaitAsync(ct);
            lockTaken = true;
        }
        else
        {
            lockTaken = await _flushLock.WaitAsync(0, ct);
        }

        if (!lockTaken)
            return;

        try
        {
            while (true)
            {
                if (!allowWhenDisposed && Volatile.Read(ref _disposed) != 0)
                    return;

                var events = DequeueBatch();
                if (events.Count == 0)
                    return;

                try
                {
                    await PersistValidEventsAsync(events, ct);
                    Interlocked.Exchange(ref _consecutiveTransientFailures, 0);
                }
                catch (DbUpdateException ex) when (!IsTransientSqliteLockException(ex))
                {
                    // Non-transient DB error (e.g., FK violation after concurrent rule deletion):
                    // Never requeue infinitely — isolate by rule once, dropping any poison rows.
                    logger.LogWarning(
                        ex,
                        "Non-transient database error flushing {Count} upsell analytics events; isolating valid rules and dropping invalid rows",
                        events.Count);
                    await TryIsolateAndPersistByRuleAsync(events, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    RequeueBounded(events);
                    return;
                }
                catch (Exception ex)
                {
                    var failures = Interlocked.Increment(ref _consecutiveTransientFailures);
                    if (failures <= MaxConsecutiveTransientRetries)
                    {
                        RequeueBounded(events);
                        logger.LogWarning(
                            ex,
                            "Transient failure flushing {Count} upsell analytics events (attempt {Attempt}/{MaxAttempts})",
                            events.Count,
                            failures,
                            MaxConsecutiveTransientRetries);
                    }
                    else
                    {
                        logger.LogError(
                            ex,
                            "Dropping {Count} upsell analytics events after {MaxAttempts} consecutive flush failures",
                            events.Count,
                            MaxConsecutiveTransientRetries);
                    }

                    return;
                }
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private async Task PersistValidEventsAsync(List<UpsellEvent> events, CancellationToken ct)
    {
        var candidateRuleIds = events
            .Select(e => e.UpsellRuleId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (candidateRuleIds.Count == 0)
            return;

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existingRuleIds = new HashSet<Guid>();
            foreach (var chunk in candidateRuleIds.Chunk(RuleIdChunkSize))
            {
                var chunkList = chunk.ToList();
                var found = await db.UpsellRules
                    .AsNoTracking()
                    .Where(r => chunkList.Contains(r.Id))
                    .Select(r => r.Id)
                    .ToListAsync(ct);

                foreach (var id in found)
                {
                    existingRuleIds.Add(id);
                }
            }

            var validEvents = events
                .Where(e => existingRuleIds.Contains(e.UpsellRuleId))
                .ToList();

            var droppedCount = events.Count - validEvents.Count;
            if (droppedCount > 0)
            {
                logger.LogDebug(
                    "Filtered out {DroppedCount} upsell analytics event(s) referencing non-existent upsell rules",
                    droppedCount);
            }

            if (validEvents.Count == 0)
                return true;

            db.UpsellEvents.AddRange(validEvents);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
    }

    private async Task TryIsolateAndPersistByRuleAsync(List<UpsellEvent> events, CancellationToken ct)
    {
        var groupedByRule = events.GroupBy(e => e.UpsellRuleId).ToList();
        if (groupedByRule.Count <= 1)
            return;

        foreach (var group in groupedByRule)
        {
            try
            {
                await PersistValidEventsAsync(group.ToList(), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Dropping {Count} poison upsell analytics event(s) for rule {UpsellRuleId}",
                    group.Count(),
                    group.Key);
            }
        }
    }

    private static bool IsTransientSqliteLockException(Exception exception)
    {
        if (exception is DbUpdateException dbUpdateException &&
            dbUpdateException.InnerException is SqliteException dbUpdateSqliteException)
        {
            return dbUpdateSqliteException.SqliteErrorCode is 5 or 6 ||
                   dbUpdateSqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   dbUpdateSqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode is 5 or 6 ||
                   sqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   sqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        return exception.InnerException is not null && IsTransientSqliteLockException(exception.InnerException);
    }

    private List<UpsellEvent> DequeueBatch()
    {
        List<UpsellEvent> events = [];
        while (events.Count < FlushBatchSize && _eventBuffer.TryDequeue(out var evt))
        {
            Interlocked.Decrement(ref _bufferedCount);
            events.Add(evt);
        }

        return events;
    }

    private void RequeueBounded(IEnumerable<UpsellEvent> events)
    {
        foreach (var evt in events)
        {
            if (Volatile.Read(ref _bufferedCount) >= MaxQueuedEvents)
                break;

            _eventBuffer.Enqueue(evt);
            Interlocked.Increment(ref _bufferedCount);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _shutdownCts.CancelAsync();

        if (_backgroundFlushTask != null)
        {
            try
            {
                await _backgroundFlushTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Expected during shutdown
            }
        }

        if (!_eventBuffer.IsEmpty)
        {
            try
            {
                await FlushCoreAsync(CancellationToken.None, waitForLock: true, allowWhenDisposed: true);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to flush remaining upsell events on async dispose");
            }
        }

        _shutdownCts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _shutdownCts.Cancel();

        if (_backgroundFlushTask != null)
        {
            try
            {
                _backgroundFlushTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Expected during shutdown
            }
        }

        if (!_eventBuffer.IsEmpty)
        {
            try
            {
                HostedServiceRuntimeGate.RunIsolatedAsync(
                        ct => FlushCoreAsync(ct, waitForLock: true, allowWhenDisposed: true),
                        CancellationToken.None)
                    .Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to flush remaining upsell events on dispose");
            }
        }

        _shutdownCts.Dispose();
    }
}
