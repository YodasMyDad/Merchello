namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for querying paginated customers.
/// </summary>
public class CustomerQueryParameters
{
    /// <summary>
    /// Optional search term for email/name filtering.
    /// </summary>
    public string? Search { get; set; }

    /// <summary>
    /// Page number (1-based).
    /// </summary>
    public int Page { get; set; } = 1;

    /// <summary>
    /// Items per page.
    /// </summary>
    public int PageSize { get; set; } = 50;

    /// <summary>
    /// Optional set of customer IDs to exclude from results (applied before pagination).
    /// </summary>
    public HashSet<Guid>? ExcludeIds { get; set; }

    /// <summary>
    /// Whether to include GDPR-anonymized customer stubs in results. Defaults to <see langword="false"/>.
    /// </summary>
    public bool IncludeAnonymized { get; set; }

    /// <summary>
    /// Optional marketing consent filter ("subscribed", "confirmed", "single", "pending", "unsubscribed").
    /// </summary>
    public string? MarketingStatus { get; set; }

    /// <summary>
    /// Optional exact tag filter (case-insensitive).
    /// </summary>
    public string? Tag { get; set; }

    /// <summary>
    /// Optional filter by flagged status.
    /// </summary>
    public bool? IsFlagged { get; set; }

    /// <summary>
    /// Optional filter by tax-exempt status.
    /// </summary>
    public bool? TaxExempt { get; set; }

    /// <summary>
    /// Optional filter by account payment terms status.
    /// </summary>
    public bool? HasAccountTerms { get; set; }

    /// <summary>
    /// Optional filter by whether the customer has a linked Umbraco member account
    /// (<c>true</c> = linked member account, <c>false</c> = guest / migrated unlinked customer).
    /// </summary>
    public bool? HasMemberAccount { get; set; }

    /// <summary>
    /// Optional ISO 2-letter country code filter (e.g. "GB", "US").
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Optional customer segment ID filter (supports both Manual and Automated segments).
    /// </summary>
    public Guid? SegmentId { get; set; }

    /// <summary>
    /// Sort column ("dateCreated", "name", "email", "orders", "totalSpend", "lastOrderDate").
    /// </summary>
    public string? SortBy { get; set; }

    /// <summary>
    /// Sort direction ("desc" or "asc"). Defaults to "desc".
    /// </summary>
    public string? SortDir { get; set; }
}
