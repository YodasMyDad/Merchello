using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Factories;

public class ProductCollectionFactory
{
    public ProductCollection Create(string name, Guid? id = null)
    {
        return new ProductCollection
        {
            Id = id ?? Guid.NewGuid(),
            Name = name
        };
    }
}
