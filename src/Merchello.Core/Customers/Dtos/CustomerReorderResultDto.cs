namespace Merchello.Core.Customers.Dtos;

public class CustomerReorderResultDto
{
    public bool Success { get; set; }
    public Guid? BasketId { get; set; }
    public int AddedItemCount { get; set; }
    public List<string> UnavailableItems { get; set; } = [];
    public string? Message { get; set; }
}
