namespace Merchello.Core.Search.Dtos;

/// <summary>
/// Single entity match returned by Merchello's backoffice global search endpoint.
/// </summary>
public class BackofficeGlobalSearchItemDto
{
    public Guid Id { get; set; }

    /// <summary>
    /// Canonical entity type alias (e.g., <c>merchello-product</c>, <c>merchello-order</c>).
    /// </summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>
    /// Primary display title shown in the Umbraco global search modal.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Secondary context line (e.g., SKU/vendor, customer email + total, discount code).
    /// </summary>
    public string? Subtitle { get; set; }

    /// <summary>
    /// Umbraco icon alias for the item (e.g., <c>icon-box</c>, <c>icon-receipt-dollar</c>).
    /// </summary>
    public string Icon { get; set; } = "icon-box";

    /// <summary>
    /// Optional human-readable status label computed on the backend.
    /// </summary>
    public string? StatusLabel { get; set; }

    /// <summary>
    /// Optional CSS status token matching Merchello's shared badge styles
    /// (<c>positive</c>, <c>warning</c>, <c>danger</c>, <c>info</c>, <c>default</c>, <c>paid</c>, etc.).
    /// </summary>
    public string? StatusCssClass { get; set; }

    /// <summary>
    /// Relevance score used to order cross-domain matches.
    /// </summary>
    public double Score { get; set; }
}
