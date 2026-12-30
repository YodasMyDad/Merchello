using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Tracks UCP order lifecycle mutations (session completion, order status changes, shipments, refunds, and refund
/// failures) on the UCP invoice inside the committing write transaction so that if the process crashes before
/// <see cref="UcpOrderWebhookHandler"/> stores the outbound webhook, <see cref="UnfinishedOrderJob"/> replays it.
/// </summary>
internal sealed class UcpOrderEventFollowUp(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IServiceProvider serviceProvider,
    ILogger logger)
{
    private const int MaxTokens = 12;

    private const string GivenUpNote =
        "The site stopped before Merchello could queue a UCP order webhook for this order. It tried several times; inspect UCP webhook deliveries.";

    public static string Token(string eventType, Guid? deliveredShipmentId = null) =>
        deliveredShipmentId is { } id ? $"{eventType}:{id:N}" : eventType;

    /// <summary>
    /// Stamps the UCP order event mark inside an active write transaction (e.g. <see cref="Protocols.Services.ProtocolSessionStore.TryCompleteAsync"/>).
    /// </summary>
    public static async Task StartAsync(MerchelloDbContext db, Guid invoiceId, string token, CancellationToken ct)
    {
        if (invoiceId == Guid.Empty || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, ct);
        if (invoice == null || !IsUcpInvoiceWithWebhook(invoice))
        {
            return;
        }

        StartOnTrackedInvoice(invoice, [token]);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Inspects tracked <see cref="Order"/>, <see cref="Shipment"/>, and refund <see cref="Payment"/> mutations inside
    /// <see cref="MerchelloDbContext.SaveChangesAsync"/> (before <c>KeepEntriesOfOthersAsync</c>) and stamps
    /// <see cref="UnfinishedWork.UcpOrderEventKey"/> on any affected UCP invoice that has a configured webhook URL.
    /// Zero database queries run for non-matching saves.
    /// </summary>
    public static async Task MarkTrackedChangesAsync(MerchelloDbContext db, CancellationToken ct)
    {
        List<(Guid InvoiceId, string Token)> invoiceEvents = [];
        List<(Guid OrderId, string Token)> shipmentOrderEvents = [];

        foreach (var entry in db.ChangeTracker.Entries<Order>())
        {
            if (entry.State != EntityState.Modified)
            {
                continue;
            }

            var statusProp = entry.Property(o => o.Status);
            if (statusProp.OriginalValue != statusProp.CurrentValue)
            {
                invoiceEvents.Add((entry.Entity.InvoiceId, UcpOrderWebhookHandler.MapOrderStatusToEventType(entry.Entity.Status)));
            }
        }

        foreach (var entry in db.ChangeTracker.Entries<Shipment>())
        {
            string? eventType = null;
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.Status != ShipmentStatus.Cancelled)
                {
                    eventType = entry.Entity.Status switch
                    {
                        ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup => "order.processing",
                        ShipmentStatus.Delivered or ShipmentStatus.PickedUp => "order.delivered",
                        _ => "order.shipped"
                    };
                }
            }
            else if (entry.State == EntityState.Modified)
            {
                var statusProp = entry.Property(s => s.Status);
                if (statusProp.OriginalValue != statusProp.CurrentValue)
                {
                    eventType = entry.Entity.Status switch
                    {
                        ShipmentStatus.Shipped => "order.shipped",
                        ShipmentStatus.ReadyForPickup => "order.processing",
                        ShipmentStatus.Delivered or ShipmentStatus.PickedUp => "order.delivered",
                        ShipmentStatus.Cancelled => "order.canceled",
                        _ => null
                    };
                }
            }

            if (eventType == null)
            {
                continue;
            }

            var token = Token(eventType, eventType == "order.delivered" ? entry.Entity.Id : null);
            if (entry.Entity.Order != null)
            {
                invoiceEvents.Add((entry.Entity.Order.InvoiceId, token));
            }
            else
            {
                shipmentOrderEvents.Add((entry.Entity.OrderId, token));
            }
        }

        foreach (var entry in db.ChangeTracker.Entries<Payment>())
        {
            if (entry.Entity.PaymentType is not (PaymentType.Refund or PaymentType.PartialRefund))
            {
                continue;
            }

            if (entry.State == EntityState.Added)
            {
                invoiceEvents.Add((entry.Entity.InvoiceId, "order.adjusted"));
            }
            else if (entry.State == EntityState.Modified)
            {
                var successProp = entry.Property(p => p.PaymentSuccess);
                if (successProp.OriginalValue && !successProp.CurrentValue)
                {
                    invoiceEvents.Add((entry.Entity.InvoiceId, "order.adjusted"));
                }
            }
        }

        if (invoiceEvents.Count == 0 && shipmentOrderEvents.Count == 0)
        {
            return;
        }

        if (shipmentOrderEvents.Count > 0)
        {
            var trackedOrders = db.ChangeTracker.Entries<Order>()
                .ToDictionary(e => e.Entity.Id, e => e.Entity.InvoiceId);
            var missingOrderIds = shipmentOrderEvents
                .Select(x => x.OrderId)
                .Where(id => id != Guid.Empty && !trackedOrders.ContainsKey(id))
                .Distinct()
                .ToList();

            if (missingOrderIds.Count > 0)
            {
                var dbOrders = await db.Orders
                    .AsNoTracking()
                    .Where(o => missingOrderIds.Contains(o.Id))
                    .Select(o => new { o.Id, o.InvoiceId })
                    .ToListAsync(ct);
                foreach (var o in dbOrders)
                {
                    trackedOrders[o.Id] = o.InvoiceId;
                }
            }

            foreach (var (orderId, token) in shipmentOrderEvents)
            {
                if (trackedOrders.TryGetValue(orderId, out var invId))
                {
                    invoiceEvents.Add((invId, token));
                }
            }
        }

        if (invoiceEvents.Count == 0)
        {
            return;
        }

        var trackedInvoices = db.ChangeTracker.Entries<Invoice>()
            .ToDictionary(e => e.Entity.Id);

        var candidateIds = invoiceEvents
            .Select(x => x.InvoiceId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Where(id => !trackedInvoices.TryGetValue(id, out var e) ||
                         e.State is not (EntityState.Added or EntityState.Deleted))
            .ToList();

        if (candidateIds.Count == 0)
        {
            return;
        }

        HashSet<Guid> ucpInvoiceIds = [];
        List<Guid> untrackedIds = [];
        foreach (var id in candidateIds)
        {
            if (trackedInvoices.TryGetValue(id, out var entry))
            {
                if (!entry.Entity.IsDeleted && IsUcpInvoiceWithWebhook(entry.Entity))
                {
                    ucpInvoiceIds.Add(id);
                }
            }
            else
            {
                untrackedIds.Add(id);
            }
        }

        if (untrackedIds.Count > 0)
        {
            var untrackedSources = await db.Invoices
                .AsNoTracking()
                .Where(i => untrackedIds.Contains(i.Id) && !i.IsDeleted)
                .Select(i => new { i.Id, i.Source })
                .ToListAsync(ct);

            foreach (var row in untrackedSources)
            {
                if (IsUcpSourceWithWebhook(row.Source))
                {
                    ucpInvoiceIds.Add(row.Id);
                }
            }
        }

        if (ucpInvoiceIds.Count == 0)
        {
            return;
        }

        var tokensByInvoice = invoiceEvents
            .Where(x => ucpInvoiceIds.Contains(x.InvoiceId))
            .GroupBy(x => x.InvoiceId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Token).Distinct(StringComparer.Ordinal).ToList());

        foreach (var (invoiceId, tokens) in tokensByInvoice.OrderBy(kvp => kvp.Key))
        {
            Invoice? invoice;
            if (trackedInvoices.TryGetValue(invoiceId, out var existingEntry))
            {
                invoice = existingEntry.Entity;
            }
            else
            {
                invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, ct);
            }

            if (invoice != null)
            {
                StartOnTrackedInvoice(invoice, tokens);
            }
        }
    }

    /// <summary>
    /// Replays interrupted UCP order lifecycle webhooks from the current order state.
    /// </summary>
    public async Task RepeatAsync(Guid invoiceId, UnfinishedWork seen, CancellationToken ct)
    {
        if (await UnfinishedWorkStore.TryTakeOverAsync(
                efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, seen, ct) is not { } mine)
        {
            return;
        }

        var tokens = mine.GetEntries();
        var deliveredEventIds = tokens
            .Select(token => ParseSource(invoiceId, token))
            .Where(source => source.DeliveredShipmentId != null)
            .Select(source => source.CreateEventId())
            .ToList();
        bool isDeletedOrAnonymized;
        HashSet<(string Topic, Guid Id)> existingDeliveries = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            isDeletedOrAnonymized = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoice = await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == invoiceId)
                    .Select(i => new { i.Id, i.IsDeleted, i.CustomerId, i.Source })
                    .FirstOrDefaultAsync(CancellationToken.None);

                if (invoice == null || invoice.IsDeleted || !IsUcpSourceWithWebhook(invoice.Source))
                {
                    return true;
                }

                if (await db.Customers.AnyAsync(c => c.Id == invoice.CustomerId && c.IsAnonymized, CancellationToken.None))
                {
                    return true;
                }

                var deliveries = await db.OutboundDeliveries
                    .AsNoTracking()
                    .Where(d => d.DeliveryType == OutboundDeliveryType.UcpWebhook &&
                                d.EntityId == invoiceId &&
                                // The event of a delivery has the same ID every time
                                (d.DateCreated >= mine.StartedAtUtc || deliveredEventIds.Contains(d.Id)))
                    .Select(d => new { d.Topic, d.Id })
                    .ToListAsync(CancellationToken.None);

                foreach (var d in deliveries)
                {
                    existingDeliveries.Add((d.Topic, d.Id));
                }

                return false;
            });
            scope.Complete();
        }

        if (isDeletedOrAnonymized)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, logger, mine);
            return;
        }

        if (seen.IsGivenUp)
        {
            if (await UnfinishedWorkStore.StopAsync(
                    efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, mine, GivenUpNote, CancellationToken.None))
            {
                logger.LogWarning("The interrupted UCP order webhook for invoice {InvoiceId} was given up after repeated attempts.", invoiceId);
            }

            return;
        }

        if (tokens.Count == 0)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, logger, mine);
            return;
        }

        var handler = ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(serviceProvider);
        List<string> queued = [];
        foreach (var token in tokens)
        {
            var source = ParseSource(invoiceId, token);
            var eventId = source.CreateEventId();
            var alreadyStored = existingDeliveries.Any(d =>
                d.Id == eventId ||
                (source.DeliveredShipmentId == null &&
                 string.Equals(d.Topic, source.EventType, StringComparison.Ordinal)));

            if (alreadyStored)
            {
                continue;
            }

            await handler.StoreAsync(source, eventId, CancellationToken.None, clearUnfinishedMark: false);
            queued.Add(token);
        }

        await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, logger, mine);
        if (queued.Count > 0)
        {
            logger.LogWarning(
                "The site stopped before queuing UCP order webhook(s) ({Tokens}) for invoice {InvoiceId}. They were queued now.",
                string.Join(',', queued),
                invoiceId);
        }
    }

    private static void StartOnTrackedInvoice(Invoice invoice, IEnumerable<string> newTokens)
    {
        var now = DateTime.UtcNow;
        var data = new Dictionary<string, object>(invoice.ExtendedData);
        var existing = UnfinishedWork.Get(data, UnfinishedWork.UcpOrderEventKey);
        var tokens = existing?.GetEntries() ?? [];

        foreach (var token in newTokens)
        {
            if (!string.IsNullOrWhiteSpace(token) &&
                !tokens.Contains(token, StringComparer.Ordinal) &&
                tokens.Count < MaxTokens)
            {
                tokens.Add(token);
            }
        }

        if (tokens.Count == 0)
        {
            return;
        }

        var detail = string.Join(',', tokens);
        var next = existing != null
            ? existing with { LastTryAtUtc = now, Detail = detail }
            : UnfinishedWork.Start(now, detail);
        next.Set(data, UnfinishedWork.UcpOrderEventKey);
        invoice.ExtendedData = data;
        invoice.DateUpdated = now;
    }

    private static UcpEventSource ParseSource(Guid invoiceId, string token)
    {
        var colon = token.IndexOf(':');
        if (colon > 0 && Guid.TryParseExact(token.AsSpan(colon + 1), "N", out var shipmentId))
        {
            return new UcpEventSource(token[..colon], InvoiceId: invoiceId, DeliveredShipmentId: shipmentId);
        }

        return new UcpEventSource(token, InvoiceId: invoiceId);
    }

    private static bool IsUcpInvoiceWithWebhook(Invoice invoice) =>
        IsUcpSourceWithWebhook(invoice.Source);

    private static bool IsUcpSourceWithWebhook(InvoiceSource? source)
    {
        if (!string.Equals(source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase) ||
            source?.Metadata == null)
        {
            return false;
        }

        return source.Metadata.TryGetValue(Constants.UcpMetadataKeys.WebhookUrl, out var urlObj) &&
               !string.IsNullOrWhiteSpace(urlObj.UnwrapJsonElement()?.ToString());
    }
}
