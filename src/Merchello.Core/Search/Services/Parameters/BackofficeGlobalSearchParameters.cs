namespace Merchello.Core.Search.Services.Parameters;

/// <summary>
/// Parameters for executing an RBAC- and store-scoped backoffice global search across Merchello entities.
/// </summary>
public class BackofficeGlobalSearchParameters
{
    /// <summary>
    /// Free-text search query (matches names, SKUs, invoice/draft numbers, emails, discount codes, or exact GUIDs).
    /// </summary>
    public string Query { get; init; } = string.Empty;

    /// <summary>
    /// Zero-based pagination offset.
    /// </summary>
    public int Skip { get; init; }

    /// <summary>
    /// Maximum number of items to return (clamped to 1..50, default 20).
    /// </summary>
    public int Take { get; init; } = 20;

    /// <summary>
    /// Optional subset of entity types to search (empty/null searches all permitted entity types).
    /// </summary>
    public IReadOnlyCollection<string>? EntityTypes { get; init; }

    public bool CanSearchProducts { get; init; }
    public bool CanSearchOrders { get; init; }
    public bool CanSearchCustomers { get; init; }
    public bool CanSearchDiscounts { get; init; }
    public bool CanSearchDraftOrders { get; init; }
}
