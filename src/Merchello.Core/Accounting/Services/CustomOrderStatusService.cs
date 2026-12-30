using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Service managing merchant-defined custom order sub-statuses and order status assignments.
/// </summary>
public partial class CustomOrderStatusService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomOrderStatusFactory customOrderStatusFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<CustomOrderStatusService> logger,
    IStoreContext? storeContext = null,
    IOrderStatusHandler? orderStatusHandler = null,
    IInvoiceService? invoiceService = null) : ICustomOrderStatusService
{
    [GeneratedRegex("^[a-z0-9][a-z0-9\\-_]{0,99}$", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    /// <inheritdoc />
    public async Task<List<CustomOrderStatus>> GetAllAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.CustomOrderStatuses
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId);

            return await query
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.Name)
                .ToListAsync(ct);
        });
        scope.Complete();
        return items;
    }

    /// <inheritdoc />
    public async Task<CustomOrderStatus?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var item = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomOrderStatuses
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == id, ct));
        scope.Complete();
        return item;
    }

    /// <inheritdoc />
    public async Task<CustomOrderStatus?> GetByAliasAsync(string alias, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        var normalized = alias.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var item = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.CustomOrderStatuses
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s => s.Alias == normalized);

            return await query.FirstOrDefaultAsync(ct);
        });
        scope.Complete();
        return item;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomOrderStatus>> CreateAsync(
        CreateCustomOrderStatusParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomOrderStatus>();
        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedColor = CustomOrderStatusFactory.NormalizeColorHex(parameters.ColorHex);

        if (!ValidateFields(normalizedAlias, parameters.Name, normalizedColor, result))
        {
            return result;
        }

        var entity = customOrderStatusFactory.Create(
            normalizedAlias,
            parameters.Name,
            normalizedColor,
            parameters.MappedOrderStatus,
            parameters.SortOrder,
            parameters.IsActive,
            parameters.TriggerEmailTopic,
            parameters.TriggerWebhookTopic);

        entity.StoreId = storeContext?.GetStampStoreId();

        using var scope = efCoreScopeProvider.CreateScope();
        var created = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var exists = await db.CustomOrderStatuses
                .AnyAsync(s => s.Alias == entity.Alias && s.StoreId == entity.StoreId, ct);
            if (exists)
            {
                result.AddErrorMessage($"A custom order status with alias '{entity.Alias}' already exists.");
                return (CustomOrderStatus?)null;
            }

            db.CustomOrderStatuses.Add(entity);
            await db.SaveChangesAsync(ct);
            return entity;
        });
        scope.Complete();

        if (created != null)
        {
            result.ResultObject = created;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomOrderStatus>> UpdateAsync(
        UpdateCustomOrderStatusParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomOrderStatus>();
        var normalizedAlias = (parameters.Alias ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedColor = CustomOrderStatusFactory.NormalizeColorHex(parameters.ColorHex);

        if (!ValidateFields(normalizedAlias, parameters.Name, normalizedColor, result))
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var entity = await db.CustomOrderStatuses
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == parameters.Id, ct);
            if (entity == null)
            {
                result.AddErrorMessage("Custom order status not found.");
                return (CustomOrderStatus?)null;
            }

            var duplicate = await db.CustomOrderStatuses
                .Where(s => s.StoreId == entity.StoreId)
                .AnyAsync(s => s.Alias == normalizedAlias && s.Id != parameters.Id, ct);
            if (duplicate)
            {
                result.AddErrorMessage($"A custom order status with alias '{normalizedAlias}' already exists.");
                return (CustomOrderStatus?)null;
            }

            entity.Alias = normalizedAlias;
            entity.Name = parameters.Name.Trim();
            entity.ColorHex = normalizedColor;
            entity.MappedOrderStatus = parameters.MappedOrderStatus;
            entity.SortOrder = parameters.SortOrder;
            entity.IsActive = parameters.IsActive;
            entity.TriggerEmailTopic = string.IsNullOrWhiteSpace(parameters.TriggerEmailTopic)
                ? null
                : parameters.TriggerEmailTopic.Trim();
            entity.TriggerWebhookTopic = string.IsNullOrWhiteSpace(parameters.TriggerWebhookTopic)
                ? null
                : parameters.TriggerWebhookTopic.Trim();
            entity.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
            return entity;
        });
        scope.Complete();

        if (updated != null)
        {
            result.ResultObject = updated;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var entity = await db.CustomOrderStatuses
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == id, ct);
            if (entity == null)
            {
                result.AddErrorMessage("Custom order status not found.");
                return false;
            }

            // Clear any referencing orders explicitly as well as relying on FK SetNull
            var linkedOrders = await db.Orders
                .Where(o => o.CustomOrderStatusId == id)
                .ToListAsync(ct);
            foreach (var order in linkedOrders)
            {
                order.CustomOrderStatusId = null;
                order.DateUpdated = DateTime.UtcNow;
            }

            db.CustomOrderStatuses.Remove(entity);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        result.ResultObject = deleted;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Order>> AssignToOrderAsync(
        AssignCustomOrderStatusParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Order>();

        // Phase 1 (short read scope): load order + previous status + target status
        Order? orderSnapshot;
        CustomOrderStatus? previousStatus;
        CustomOrderStatus? targetStatus = null;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (orderSnapshot, previousStatus, targetStatus) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var order = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.CustomOrderStatus)
                    .Include(o => o.Invoice)
                    .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, ct);
                if (order == null)
                {
                    return ((Order?)null, (CustomOrderStatus?)null, (CustomOrderStatus?)null);
                }

                CustomOrderStatus? target = null;
                if (parameters.CustomOrderStatusId.HasValue)
                {
                    target = await db.CustomOrderStatuses
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .FirstOrDefaultAsync(s => s.Id == parameters.CustomOrderStatusId.Value, ct);
                }
                else if (!string.IsNullOrWhiteSpace(parameters.CustomOrderStatusAlias))
                {
                    var normalizedAlias = parameters.CustomOrderStatusAlias.Trim().ToLowerInvariant();
                    target = await db.CustomOrderStatuses
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, s => s.StoreId)
                        .FirstOrDefaultAsync(s => s.Alias == normalizedAlias, ct);
                }

                return (order, order.CustomOrderStatus, target);
            });
            readScope.Complete();
        }

        if (orderSnapshot == null)
        {
            result.AddErrorMessage($"Order '{parameters.OrderId}' not found.");
            return result;
        }

        var wantsAssignment = parameters.CustomOrderStatusId.HasValue || !string.IsNullOrWhiteSpace(parameters.CustomOrderStatusAlias);
        if (wantsAssignment && targetStatus == null)
        {
            result.AddErrorMessage("Specified custom order status was not found.");
            return result;
        }

        if (parameters is { SyncMappedOrderStatus: true, ExpectedOrderStatus: { } expectedStatus } &&
            orderSnapshot.Status != expectedStatus)
        {
            result.AddErrorMessage(
                $"The order changed since you opened it: it is now {orderSnapshot.Status.ToLabel()}. Reload it and check it again.");
            return result;
        }

        // Phase 2 (no DB scope): publish cancelable notification
        var changingNotification = new OrderCustomStatusChangingNotification(
            orderSnapshot,
            previousStatus,
            targetStatus,
            parameters.Reason);
        if (await notificationPublisher.PublishCancelableAsync(changingNotification, ct))
        {
            result.AddErrorMessage(changingNotification.CancelReason ?? "Custom order status change was cancelled by a handler.");
            return result;
        }

        // Phase 2b (no DB scope): if syncing the mapped core OrderStatus, enforce IOrderStatusHandler transitions
        // and delegate lifecycle mutations (timestamps, stock release, invoice auto-cancellation) to IInvoiceService.
        // A status that means "on hold" also turns a hold that would end by itself into a lasting one.
        var makesHoldLast = targetStatus?.MappedOrderStatus == OrderStatus.OnHold && orderSnapshot.IsOnTemporaryHold();
        // Ending a hold needs the checks of a release, so a held order only gets the label, unless it is cancelled.
        var staysOnHold = parameters.SyncMappedOrderStatus &&
                          orderSnapshot.Status == OrderStatus.OnHold &&
                          targetStatus?.MappedOrderStatus is not (null or OrderStatus.OnHold or OrderStatus.Cancelled);
        var wantsCoreStatusSync = makesHoldLast ||
                                  (parameters.SyncMappedOrderStatus &&
                                   !staysOnHold &&
                                   targetStatus != null &&
                                   orderSnapshot.Status != targetStatus.MappedOrderStatus);
        var coreStatusHandledByInvoiceService = false;

        if (wantsCoreStatusSync)
        {
            if (orderStatusHandler != null &&
                !await orderStatusHandler.CanTransitionAsync(orderSnapshot, targetStatus!.MappedOrderStatus, ct))
            {
                result.AddErrorMessage(
                    $"Cannot transition order from {orderSnapshot.Status} to {targetStatus.MappedOrderStatus}.");
                return result;
            }

            if (invoiceService != null)
            {
                // The name of a custom status and the reason for it are internal, and a reason for the order status
                // reaches customers and suppliers. The timeline gets both with the custom status itself.
                if (targetStatus!.MappedOrderStatus == OrderStatus.Cancelled)
                {
                    var cancelResult = await invoiceService.CancelOrderAsync(orderSnapshot.Id, "Order cancelled", ct);

                    if (!cancelResult.Success || !cancelResult.ResultObject)
                    {
                        foreach (var message in cancelResult.Messages)
                        {
                            result.Messages.Add(message);
                        }

                        if (result.Success)
                        {
                            result.AddErrorMessage("Failed to cancel order while syncing mapped custom status.");
                        }

                        return result;
                    }
                }
                else
                {
                    var updateResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
                    {
                        OrderId = orderSnapshot.Id,
                        NewStatus = targetStatus.MappedOrderStatus,
                        HoldDetails = new OrderHoldDetails(
                            new[] { parameters.StaffReason, parameters.Reason }.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                                ?? $"Custom status assigned: {targetStatus.Name}",
                            StaffName: null),
                        // Placing a hold is always safe. Any other change must not end one that was placed just now.
                        ExpectedCurrentStatus = targetStatus.MappedOrderStatus == OrderStatus.OnHold
                            ? parameters.SyncMappedOrderStatus ? parameters.ExpectedOrderStatus : null
                            : orderSnapshot.Status
                    }, ct);

                    if (!updateResult.Success || !updateResult.ResultObject)
                    {
                        foreach (var message in updateResult.Messages)
                        {
                            result.Messages.Add(message);
                        }

                        if (result.Success)
                        {
                            result.AddErrorMessage(
                                $"Failed to transition order to {targetStatus.MappedOrderStatus} while syncing mapped custom status.");
                        }

                        return result;
                    }

                    result.Messages.AddRange(updateResult.Messages);
                }

                coreStatusHandledByInvoiceService = true;
            }
        }

        // Phase 3 (short write scope): persist custom status assignment (and core status fallback if invoiceService is absent)
        var oldCoreStatus = orderSnapshot.Status;
        var coreStatusChangedLocally = false;
        Order? updatedOrder;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            updatedOrder = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var order = await db.Orders
                    .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, ct);
                if (order == null)
                {
                    result.AddErrorMessage($"Order '{parameters.OrderId}' not found.");
                    return (Order?)null;
                }

                order.CustomOrderStatusId = targetStatus?.Id;
                order.CustomOrderStatus = targetStatus;
                if (wantsCoreStatusSync && !coreStatusHandledByInvoiceService && targetStatus != null &&
                    order.Status == orderSnapshot.Status && order.Status != targetStatus.MappedOrderStatus)
                {
                    oldCoreStatus = order.Status;
                    if (orderStatusHandler != null)
                    {
                        await orderStatusHandler.OnStatusChangingAsync(order, oldCoreStatus, targetStatus.MappedOrderStatus, ct);
                    }

                    await OrderHoldState.SetStatusAsync(db, order, targetStatus.MappedOrderStatus, ct: ct);
                    if (orderStatusHandler != null)
                    {
                        await orderStatusHandler.OnStatusChangedAsync(order, oldCoreStatus, targetStatus.MappedOrderStatus, ct);
                    }

                    coreStatusChangedLocally = true;
                    await PaidOrderSubmission.StartAfterWaitAsync(db, order, oldCoreStatus, ct);
                }

                order.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return order;
            });
            writeScope.Complete();
        }

        if (updatedOrder == null)
        {
            return result;
        }

        // Phase 4 (outside write scope): publish post-save notifications
        try
        {
            await notificationPublisher.PublishAsync(
                new OrderCustomStatusChangedNotification(updatedOrder, previousStatus, targetStatus, parameters.Reason)
                {
                    StaffReason = parameters.StaffReason
                },
                ct);

            if (coreStatusChangedLocally)
            {
                await notificationPublisher.PublishAsync(
                    new OrderStatusChangedNotification(updatedOrder, oldCoreStatus, updatedOrder.Status),
                    ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing custom order status notifications for order {OrderId}.", updatedOrder.Id);
        }

        if (staysOnHold && updatedOrder.IsHeldDespiteCustomStatus())
        {
            // Callers without a screen, like an automation, do not show the warning.
            logger.LogWarning("Order {OrderId} got a new custom status, but it stays on hold until somebody releases it.", updatedOrder.Id);
            result.AddWarningMessage("Only the custom status changed. The order is still on hold until somebody releases it.");
        }

        result.ResultObject = updatedOrder;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> ReorderAsync(List<Guid> orderedIds, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (orderedIds == null || orderedIds.Count == 0)
        {
            result.AddErrorMessage("At least one custom order status ID is required to reorder.");
            return result;
        }

        var distinctIds = orderedIds.Distinct().ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var reordered = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var statuses = await db.CustomOrderStatuses
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.Name)
                .ToListAsync(ct);

            var byId = statuses.ToDictionary(s => s.Id);
            var orderedList = new List<CustomOrderStatus>(statuses.Count);
            var seen = new HashSet<Guid>();

            foreach (var id in distinctIds)
            {
                if (byId.TryGetValue(id, out var status) && seen.Add(id))
                {
                    orderedList.Add(status);
                }
            }

            foreach (var remaining in statuses)
            {
                if (seen.Add(remaining.Id))
                {
                    orderedList.Add(remaining);
                }
            }

            var now = DateTime.UtcNow;
            for (var i = 0; i < orderedList.Count; i++)
            {
                orderedList[i].SortOrder = (i + 1) * 10;
                orderedList[i].DateUpdated = now;
            }

            await db.SaveChangesAsync(ct);
            return true;
        });

        scope.Complete();
        result.ResultObject = reordered;
        return result;
    }

    private static bool ValidateFields(
        string normalizedAlias,
        string? name,
        string normalizedColor,
        CrudResult<CustomOrderStatus> result)
    {
        var isValid = true;
        if (string.IsNullOrWhiteSpace(normalizedAlias) || !AliasRegex().IsMatch(normalizedAlias))
        {
            result.AddErrorMessage("Alias is required and may only contain lowercase letters, numbers, hyphens, and underscores.");
            isValid = false;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            result.AddErrorMessage("Name is required.");
            isValid = false;
        }

        if (!HexColorRegex().IsMatch(normalizedColor))
        {
            result.AddErrorMessage("ColorHex must be a valid 6-digit hex color (e.g. #3b82f6).");
            isValid = false;
        }

        return isValid;
    }
}
