using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Services.Parameters;

public class DraftOrderQueryParameters
{
    public DraftOrderStatus? Status { get; set; }
    public string? Search { get; set; }
    public bool CanSearchCustomerEmail { get; init; } = true;
    public Guid? CustomerId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}
