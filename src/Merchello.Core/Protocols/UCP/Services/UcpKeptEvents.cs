using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Order events that could not be stored with their content, because the order was too busy. A row without content keeps
/// them safe when the application stops. The delivery job adds the content from the order as it is then.
/// The entity type sets such a row apart, so that nobody sends it or waits for it.
/// </summary>
internal sealed class UcpKeptEvents(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext,
    ILogger logger)
{
    public const string InvoiceType = "UcpInvoiceEvent";
    public const string OrderType = "UcpOrderEvent";

    private const int LockTimeoutMilliseconds = 2_000;
    private const int BatchSize = 200;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(1);

    /// <summary>
    /// Stores the event without its content. Waits for nobody who is storing an event of the same order.
    /// </summary>
    public async Task KeepAsync(Guid eventId, UcpEventSource source, Guid? storeId, CancellationToken ct)
    {
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                if (OrderRowLock.IsSqlServer(db))
                {
                    await db.Database.ExecuteSqlRawAsync($"SET LOCK_TIMEOUT {LockTimeoutMilliseconds}", ct);
                }

                // The first try can have been stored although it reported an error, and some events have a fixed ID.
                if (await db.OutboundDeliveries.AnyAsync(d => d.Id == eventId, ct))
                {
                    return;
                }

                db.OutboundDeliveries.Add(new OutboundDelivery
                {
                    Id = eventId,
                    StoreId = storeId,
                    DeliveryType = OutboundDeliveryType.UcpWebhook,
                    ConfigurationId = Guid.Empty,
                    Topic = source.EventType,
                    EntityId = source.InvoiceId ?? source.OrderId,
                    EntityType = source.InvoiceId == null ? OrderType : InvoiceType,
                    Status = OutboundDeliveryStatus.Pending,
                    DateCreated = DateTime.UtcNow
                });
                await db.SaveChangesAsync(ct);
            });
            scope.Complete();
        }, logger, $"Keeping UCP webhook {eventId}", ct, retriesSqliteLocks: false);
    }

    /// <summary>
    /// Adds the content of the kept events. One that keeps failing goes behind the others. An event that is not for an agent after all is removed.
    /// </summary>
    public async Task CompleteAsync(UcpOrderWebhookHandler handler, Func<bool> isOutOfTime, CancellationToken ct)
    {
        using var allStores = storeContext?.BeginAllStoresScope();
        foreach (var kept in await FindAsync(ct))
        {
            if (isOutOfTime())
            {
                return;
            }

            var source = kept.EntityType == OrderType
                ? new UcpEventSource(kept.Topic, OrderId: kept.EntityId)
                : new UcpEventSource(kept.Topic, InvoiceId: kept.EntityId);
            try
            {
                await handler.StoreAsync(source, kept.Id, ct);
                await UpdateAsync(kept.Id, rows => rows.ExecuteDeleteAsync(ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (DateTime.UtcNow - kept.DateCreated < GiveUpAfter)
                {
                    logger.LogWarning(ex, "UCP webhook {DeliveryId} for {Event} still cannot be stored with its content", kept.Id, source);
                    await UpdateAsync(kept.Id, rows => rows.ExecuteUpdateAsync(s => s.SetProperty(d => d.AttemptNumber, d => d.AttemptNumber + 1), ct), ct);
                    continue;
                }

                logger.LogError(ex, "UCP webhook {DeliveryId} for {Event} was given up, because its content could not be stored for a day", kept.Id, source);
                await UpdateAsync(kept.Id, rows => rows.ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, OutboundDeliveryStatus.Abandoned)
                    .SetProperty(d => d.DateCompleted, DateTime.UtcNow)
                    .SetProperty(d => d.ErrorMessage, "The content of this event could not be stored for a day."), ct), ct);
            }
        }
    }

    private async Task<List<OutboundDelivery>> FindAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var kept = await scope.ExecuteWithContextAsync(async db => await OutboundDeliveryRows.NotBeingWritten(db)
            .Where(d => (d.EntityType == InvoiceType || d.EntityType == OrderType) && d.Status == OutboundDeliveryStatus.Pending)
            .OrderBy(d => d.AttemptNumber)
            .ThenBy(d => d.DateCreated)
            .Take(BatchSize)
            .ToListAsync(ct));
        scope.Complete();
        return kept;
    }

    /// <summary>
    /// Does nothing when the event has its content now, because then it has the entity type of every other event.
    /// </summary>
    private async Task UpdateAsync(Guid eventId, Func<IQueryable<OutboundDelivery>, Task<int>> update, CancellationToken ct) =>
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
                await update(db.OutboundDeliveries.Where(d =>
                    d.Id == eventId && (d.EntityType == InvoiceType || d.EntityType == OrderType))));
            scope.Complete();
        }, logger, $"Updating kept UCP webhook {eventId}", ct);
}
