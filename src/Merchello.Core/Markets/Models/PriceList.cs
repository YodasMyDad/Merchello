using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Markets.Models;

/// <summary>
/// Fixed multi-currency or member-tier price list supporting exact per-currency overrides and quantity tiers (P4.2).
/// </summary>
public class PriceList
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid? StoreId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Alias { get; set; } = string.Empty;

    public string CurrencyCode { get; set; } = "USD";

    /// <summary>
    /// Optional tax-inclusive override for entries in this price list. Null inherits Market / Store setting.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    /// <summary>
    /// Priority order when multiple price lists match (lower number wins).
    /// </summary>
    public int Priority { get; set; } = 1000;

    public bool IsActive { get; set; } = true;

    public DateTime? StartsAtUtc { get; set; }

    public DateTime? EndsAtUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<PriceListEntry> Entries { get; set; } = [];

    public ICollection<PriceListAssignment> Assignments { get; set; } = [];
}
