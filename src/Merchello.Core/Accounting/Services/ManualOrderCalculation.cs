using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// A manual order that is worked out and not saved.
/// </summary>
internal sealed record ManualOrderCalculation
{
    /// <summary>The invoice with its totals.</summary>
    public required Invoice Invoice { get; init; }

    /// <summary>One order for each of <see cref="Groups"/>, in the same order.</summary>
    public required List<Order> Orders { get; init; }

    public required List<ManualOrderGroup> Groups { get; init; }

    /// <summary>The tax groups of the items that exist.</summary>
    public required IReadOnlySet<Guid> TaxGroupIds { get; init; }
}
