using Merchello.Core.Products.Models;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// The products that a request of an agent asks for, as they were when the request came in.
/// </summary>
/// <param name="ById">The products that exist.</param>
/// <param name="AllowedRootIds">What this store sells. Null when it sells everything.</param>
internal sealed record RequestedProducts(IReadOnlyDictionary<Guid, Product> ById, IReadOnlySet<Guid>? AllowedRootIds)
{
    public Product? Find(Guid productId) => ById.GetValueOrDefault(productId);
}
