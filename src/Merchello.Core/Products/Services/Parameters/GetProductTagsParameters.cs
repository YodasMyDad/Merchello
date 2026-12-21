namespace Merchello.Core.Products.Services.Parameters;

public class GetProductTagsParameters
{
    public string? Search { get; init; }
    public int Limit { get; init; } = 50;
}
