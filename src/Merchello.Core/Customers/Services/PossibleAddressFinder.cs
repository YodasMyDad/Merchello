using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Upsells.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Finds what an erasure or delete left alone, because an address in it can also be read as someone else's.
/// </summary>
internal static class PossibleAddressFinder
{
    private const int MaxNamed = 20;

    /// <summary>
    /// Records that are loaded because of a text in them, or that every customer shares. "mary.jo@example.com" in one of
    /// these is Mary. Everything else that an erasure loads is the customer's own.
    /// </summary>
    private static readonly HashSet<Type> SharedTypes =
    [
        typeof(AuditTrailEntry),
        typeof(McpActionProposal),
        typeof(CustomerSegment),
        typeof(Discount),
        typeof(UpsellRule),
        typeof(FulfilmentWebhookLog),
        typeof(ProtocolIdempotencyRecord),
        typeof(ProtocolSession)
    ];

    /// <summary>
    /// For the caller to tell staff, right before the changes are saved. Null when there is nothing to check.
    /// </summary>
    public static string? GetWarning(MerchelloDbContext db, IReadOnlyCollection<string> emails)
    {
        var entries = db.ChangeTracker.Entries().ToList();
        var ownIds = entries
            .Where(e => !SharedTypes.Contains(e.Metadata.ClrType))
            .SelectMany(e => e.Properties.Where(p => p.Metadata.IsPrimaryKey()).Select(p => p.CurrentValue))
            .OfType<Guid>()
            .ToHashSet();
        var holders = entries
            .Where(e => e.State != EntityState.Deleted && MayHoldAddress(e, emails, ownIds))
            .Select(e => $"{e.Metadata.ClrType.Name} {string.Join(' ', e.Properties.Where(p => p.Metadata.IsPrimaryKey()).Select(p => p.CurrentValue))}")
            .Distinct()
            .ToList();
        if (holders.Count == 0)
        {
            return null;
        }

        var more = holders.Count > MaxNamed ? $" and {holders.Count - MaxNamed} more" : string.Empty;
        return $"These may still hold this customer's address, but it can also be read as someone else's, so it was not changed: {string.Join(", ", holders.Take(MaxNamed))}{more}. " +
               "Please check them yourself.";
    }

    private static bool MayHoldAddress(EntityEntry entry, IReadOnlyCollection<string> emails, HashSet<Guid> ownIds)
    {
        var texts = entry.Properties.Select(GetStoredText).Where(text => !string.IsNullOrEmpty(text)).ToList();
        if (texts.Any(text => PersonalDataText.FindEmail(text, emails) == PersonalDataMatch.Possible))
        {
            return true;
        }

        // In the customer's own records "Refund-jo@example.com" is more likely this customer than someone else.
        return texts.Any(text => PersonalDataText.ContainsEmailInsideText(text, emails)) && IsOwn(entry.Entity, ownIds);
    }

    private static bool IsOwn(object entity, HashSet<Guid> ownIds) => entity switch
    {
        AuditTrailEntry audit => ownIds.Contains(audit.EntityId) || (audit.ParentEntityId is { } parentId && ownIds.Contains(parentId)),
        McpActionProposal { TargetIdsJson: { Length: > 0 } targets } => ownIds.Any(id =>
            targets.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            targets.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase)),
        _ => !SharedTypes.Contains(entity.GetType())
    };

    private static string? GetStoredText(PropertyEntry property) => property.CurrentValue switch
    {
        null => null,
        string text => text,
        var value => property.Metadata.GetTypeMapping().Converter?.ConvertToProvider(value) as string
    };
}
