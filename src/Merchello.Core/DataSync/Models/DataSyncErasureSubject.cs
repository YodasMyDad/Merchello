namespace Merchello.Core.DataSync.Models;

/// <summary>
/// The customer whose data is removed from DataSync.
/// </summary>
internal sealed record DataSyncErasureSubject
{
    /// <summary>
    /// The customer, and the customers that were merged into it.
    /// </summary>
    public required IReadOnlyCollection<Guid> CustomerIds { get; init; }

    /// <summary>
    /// Invoices and reviews of the customer. An import that wrote one holds the customer's data.
    /// </summary>
    public IReadOnlyCollection<Guid> RelatedEntityIds { get; init; } = [];

    /// <summary>
    /// Every address the customer used, in lower case.
    /// </summary>
    public required IReadOnlyCollection<string> Emails { get; init; }

    public required string FullName { get; init; }

    /// <summary>
    /// Phone numbers and street addresses.
    /// </summary>
    public IReadOnlyCollection<string> OtherValues { get; init; } = [];

    /// <summary>
    /// Replaces the customer's own key on import records. Null removes those records.
    /// </summary>
    public string? ReplacementKey { get; init; }
}
