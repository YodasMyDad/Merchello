using Merchello.Core.Data;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Notifications;

/// <summary>
/// Notifications that are published again because the site stopped while they were handled. It knows which emails and
/// webhooks were stored the first time. Those are not stored again: the outbox sends them, a webhook with its own event ID.
/// </summary>
internal sealed class RepeatedNotifications
{
    private static readonly AsyncLocal<RepeatedNotifications?> Ambient = new();

    private readonly HashSet<(OutboundDeliveryType Type, Guid ConfigurationId, string Topic, Guid EntityId)> _stored;

    private RepeatedNotifications(HashSet<(OutboundDeliveryType Type, Guid ConfigurationId, string Topic, Guid EntityId)> stored) =>
        _stored = stored;

    /// <summary>Whether the current notification may have been handled before.</summary>
    public static bool IsRunning => Ambient.Value != null;

    /// <summary>Whether the first time stored this email or webhook.</summary>
    public static bool IsStored(OutboundDeliveryType type, Guid configurationId, string topic, Guid? entityId) =>
        entityId is { } id && Ambient.Value?._stored.Contains((type, configurationId, topic, id)) == true;

    /// <summary>Reads what was stored for an invoice, its orders and the subscription that it renews.</summary>
    public static async Task<RepeatedNotifications> LoadAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        DateTime startedAtUtc,
        Guid? subscriptionId = null)
    {
        using var scope = scopes.CreateScope();
        var stored = await scope.ExecuteWithContextAsync(async db =>
        {
            var paymentIds = await db.Payments.Where(p => p.InvoiceId == invoiceId).Select(p => p.Id).ToListAsync();
            List<Guid> entityIds =
            [
                invoiceId,
                .. await db.Orders.Where(o => o.InvoiceId == invoiceId).Select(o => o.Id).ToListAsync(),
                .. paymentIds
            ];
            DateTime? nextRenewalAtUtc = null;
            if (subscriptionId is { } id)
            {
                entityIds.Add(id);
                nextRenewalAtUtc = await db.SubscriptionInvoices
                    .Where(si => si.SubscriptionId == id && si.InvoiceId != invoiceId && si.DateCreated >= startedAtUtc)
                    .OrderBy(si => si.DateCreated)
                    .Select(si => (DateTime?)si.DateCreated)
                    .FirstOrDefaultAsync();
            }

            var rows = await db.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.EntityId != null && entityIds.Contains(d.EntityId.Value) && d.DateCreated >= startedAtUtc)
                .Select(d => new { d.DeliveryType, d.ConfigurationId, d.Topic, EntityId = d.EntityId!.Value, d.DateCreated })
                .ToListAsync();

            // What was stored for the subscription after its next renewal is about that one
            return rows
                .Where(d => d.EntityId != subscriptionId || nextRenewalAtUtc == null || d.DateCreated < nextRenewalAtUtc)
                .Select(d => (d.DeliveryType, d.ConfigurationId, d.Topic, d.EntityId))
                .ToHashSet();
        });
        scope.Complete();
        return new RepeatedNotifications(stored);
    }

    /// <summary>Applies to everything that is published until the result is disposed.</summary>
    public IDisposable Begin()
    {
        Ambient.Value = this;
        return new Running();
    }

    private sealed class Running : IDisposable
    {
        public void Dispose() => Ambient.Value = null;
    }
}
