namespace Merchello.Core.Products.Services.Parameters;

public class GetProductVendorsParameters
{
    public string? Search { get; init; }
    public int Limit { get; init; } = 50;
}
