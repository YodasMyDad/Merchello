namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Result of a basket operation (add, update, remove)
/// </summary>
public class BasketOperationResultDto
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public int ItemCount { get; set; }
    public decimal Total { get; set; }
    public string? FormattedTotal { get; set; }
    public decimal DisplayTotal { get; set; }
    public string? FormattedDisplayTotal { get; set; }
    public string? DisplayCurrencyCode { get; set; }
    public string? DisplayCurrencySymbol { get; set; }
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    /// Optional shareable discount code captured via <c>/discount/{code}</c> or <c>?discount=</c>
    /// that is still queued waiting for an eligible basket after this operation.
    /// </summary>
    public string? PendingDiscountCode { get; set; }
}
