namespace Merchello.Core.Customers.Dtos;

public class CustomerOrderHistoryDto
{
    public List<CustomerOrderListItemDto> Orders { get; set; } = [];
    public int TotalOrders { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}
