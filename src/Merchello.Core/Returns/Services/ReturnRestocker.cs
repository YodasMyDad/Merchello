using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Returns.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Returns.Services;

/// <summary>
/// Puts returned items back into stock. The restocked count and the stock are saved in one transaction, so an error or a
/// cancelled request changes both or neither.
/// </summary>
internal sealed class ReturnRestocker(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger logger)
{
    private const int MaxAttempts = 5;

    private readonly InventoryMovementFactory _movementFactory = new();

    /// <summary>
    /// Restocks the lines whose product is still in the warehouse. Call it with the return lock held and outside a scope.
    /// </summary>
    /// <returns>The lines that could not be restocked, or null when the return was changed by someone else.</returns>
    public async Task<List<ReturnLineItem>?> RestockAsync(
        Return ret,
        IReadOnlyList<(ReturnLineItem Item, int Quantity, Guid WarehouseId)> restocks,
        CancellationToken cancellationToken)
    {
        List<(Guid ProductId, Guid WarehouseId)> stockKeys = [];
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            await readScope.ExecuteWithContextAsync(async db =>
            {
                foreach (var (item, _, warehouseId) in restocks)
                {
                    var components = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, item.ProductId!.Value, cancellationToken);
                    stockKeys.AddRange(components.Count > 0
                        ? components.Select(c => (c.ComponentProductId, warehouseId))
                        : [(item.ProductId.Value, warehouseId)]);
                }

                return true;
            });
            readScope.Complete();
        }

        List<ReturnLineItem>? skipped = null;
        List<StockAdjustedNotification> adjustments = [];
        var stockLocks = InventoryService.GetSortedStockLocks(stockKeys);
        var acquired = 0;
        try
        {
            foreach (var stockLock in stockLocks)
            {
                await stockLock.WaitAsync(cancellationToken);
                acquired++;
            }

            for (var attempt = 1; ; attempt++)
            {
                adjustments.Clear();
                try
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    skipped = await scope.ExecuteWriteWithContextAsync(db =>
                        RestockInScopeAsync(db, ret, restocks, adjustments, cancellationToken));
                    scope.Complete();
                    break;
                }
                catch (DbUpdateConcurrencyException ex) when (attempt < MaxAttempts)
                {
                    logger.LogDebug(ex, "The stock changed while return {ReturnId} was restocked. Trying again.", ret.Id);
                }
            }
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                stockLocks[i].Release();
            }
        }

        foreach (var adjustment in adjustments)
        {
            try
            {
                await notificationPublisher.PublishAsync(adjustment, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A listener failed after return {ReturnId} was restocked. The stock was saved.", ret.Id);
            }
        }

        return skipped;
    }

    private async Task<List<ReturnLineItem>?> RestockInScopeAsync(
        MerchelloDbContext db,
        Return ret,
        IReadOnlyList<(ReturnLineItem Item, int Quantity, Guid WarehouseId)> restocks,
        List<StockAdjustedNotification> adjustments,
        CancellationToken cancellationToken)
    {
        var tracked = await db.Returns
            .Include(r => r.LineItems)
            .FirstOrDefaultAsync(r => r.Id == ret.Id && r.ConcurrencyStamp == ret.ConcurrencyStamp, cancellationToken);
        if (tracked == null)
        {
            return null;
        }

        List<ReturnLineItem> skipped = [];
        foreach (var (item, quantity, warehouseId) in restocks)
        {
            var line = tracked.LineItems?.FirstOrDefault(li => li.Id == item.Id);
            if (line == null || line.QuantityRestocked + quantity > line.QuantityReceived)
            {
                adjustments.Clear();
                return null;
            }

            var changes = await InventoryService.ReverseAllocationInScopeAsync(
                db, _movementFactory, item.ProductId!.Value, warehouseId, quantity, cancellationToken);
            if (changes == null)
            {
                skipped.Add(item);
                continue;
            }

            line.QuantityRestocked += quantity;
            adjustments.AddRange(changes);
        }

        if (skipped.Count < restocks.Count)
        {
            tracked.DateUpdated = DateTime.UtcNow;
            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync(cancellationToken);
        }

        return skipped;
    }
}
