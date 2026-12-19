namespace Merchello.Core.BackInStock.Dtos;

public class BackInStockProductStatusDto
{
    public Guid ProductId { get; set; }
    public bool IsWaitlistEnabled { get; set; }
    public bool CanSubscribe { get; set; }
    public bool IsInStock { get; set; }
}
