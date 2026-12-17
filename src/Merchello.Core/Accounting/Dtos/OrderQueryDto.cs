using Microsoft.AspNetCore.Mvc;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Query parameters for order list
/// </summary>
public class OrderQueryDto
{
    [FromQuery(Name = "page")]
    public int Page { get; set; } = 1;

    [FromQuery(Name = "pageSize")]
    public int PageSize { get; set; } = 50;

    [FromQuery(Name = "status")]
    public string? Status { get; set; }

    [FromQuery(Name = "paymentStatus")]
    public string? PaymentStatus { get; set; }

    [FromQuery(Name = "fulfillmentStatus")]
    public string? FulfillmentStatus { get; set; }

    [FromQuery(Name = "cancellationStatus")]
    public string? CancellationStatus { get; set; }

    [FromQuery(Name = "archivedStatus")]
    public string? ArchivedStatus { get; set; }

    [FromQuery(Name = "dateFrom")]
    public DateTime? DateFrom { get; set; }

    [FromQuery(Name = "dateTo")]
    public DateTime? DateTo { get; set; }

    [FromQuery(Name = "customOrderStatusId")]
    public Guid? CustomOrderStatusId { get; set; }

    [FromQuery(Name = "channel")]
    public string? Channel { get; set; }

    [FromQuery(Name = "sourceType")]
    public string? SourceType { get; set; }

    [FromQuery(Name = "warehouseId")]
    public Guid? WarehouseId { get; set; }

    [FromQuery(Name = "paymentProvider")]
    public string? PaymentProvider { get; set; }

    [FromQuery(Name = "currency")]
    public string? Currency { get; set; }

    [FromQuery(Name = "tag")]
    public string? Tag { get; set; }

    [FromQuery(Name = "search")]
    public string? Search { get; set; }

    [FromQuery(Name = "sortBy")]
    public string SortBy { get; set; } = "date";

    [FromQuery(Name = "sortDir")]
    public string SortDir { get; set; } = "desc";
}
