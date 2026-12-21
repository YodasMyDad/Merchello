using Merchello.Core.Products.Dtos;

namespace Merchello.Core.Products.Services.Parameters;

public class BulkEditProductsParameters
{
    public required BulkEditProductsDto Request { get; init; }
}
