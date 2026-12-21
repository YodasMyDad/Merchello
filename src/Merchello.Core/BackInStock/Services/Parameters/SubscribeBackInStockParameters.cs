namespace Merchello.Core.BackInStock.Services.Parameters;

public class SubscribeBackInStockParameters
{
    public Guid ProductId { get; init; }
    public string Email { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? Culture { get; init; }
}
