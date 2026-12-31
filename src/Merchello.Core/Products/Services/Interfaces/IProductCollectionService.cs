using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Services.Interfaces;

public interface IProductCollectionService
{
    Task<CrudResult<ProductCollection>> CreateProductCollection(string name, CancellationToken cancellationToken = default);
    Task<CrudResult<ProductCollection>> CreateProductCollection(string name, Guid? id, CancellationToken cancellationToken = default);
    Task<CrudResult<ProductCollection>> UpdateProductCollection(Guid id, string name, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> DeleteProductCollection(Guid id, CancellationToken cancellationToken = default);
    Task<List<ProductCollection>> GetProductCollections(CancellationToken cancellationToken = default);
    Task<List<ProductCollectionDto>> GetProductCollectionsWithCounts(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all collections, and counts only the products a shopper can see and buy: published, and available for purchase.
    /// Use it on shop pages. <see cref="GetProductCollectionsWithCounts"/> also counts drafts and hidden products.
    /// </summary>
    Task<List<ProductCollectionDto>> GetProductCollectionsWithShopCountsAsync(CancellationToken cancellationToken = default) =>
        GetProductCollectionsWithCounts(cancellationToken);
    Task<ProductCollection?> GetCollection(Guid collectionId, CancellationToken cancellationToken = default);
    Task<List<ProductCollection>> GetCollectionsByIds(IEnumerable<Guid> collectionIds, CancellationToken cancellationToken = default);

    Task<ProductCollectionDetailDto?> GetCollectionDetailAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("GetCollectionDetailAsync is not implemented by this IProductCollectionService.");

    Task<ProductCollection?> GetCollectionBySlugAsync(string slug, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("GetCollectionBySlugAsync is not implemented by this IProductCollectionService.");

    Task<CrudResult<ProductCollection>> CreateCollectionAsync(
        CreateProductCollectionParameters parameters,
        CancellationToken cancellationToken = default) =>
        CreateProductCollection(parameters.Name, parameters.Id, cancellationToken);

    Task<CrudResult<ProductCollection>> UpdateCollectionAsync(
        UpdateProductCollectionParameters parameters,
        CancellationToken cancellationToken = default) =>
        UpdateProductCollection(parameters.Id, parameters.Name, cancellationToken);

    Task<CollectionProductsPageDto?> GetCollectionProductsAsync(
        CollectionProductsQueryParameters parameters,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("GetCollectionProductsAsync is not implemented by this IProductCollectionService.");

    Task<CrudResult<CollectionProductMutationResultDto>> AddProductsToCollectionAsync(
        Guid collectionId,
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("AddProductsToCollectionAsync is not implemented by this IProductCollectionService.");

    Task<CrudResult<CollectionProductMutationResultDto>> RemoveProductsFromCollectionAsync(
        Guid collectionId,
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("RemoveProductsFromCollectionAsync is not implemented by this IProductCollectionService.");

    Task<CrudResult<bool>> ReorderCollectionProductsAsync(
        Guid collectionId,
        IReadOnlyList<Guid> orderedProductRootIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ReorderCollectionProductsAsync is not implemented by this IProductCollectionService.");

    Task<int> BackfillMissingSlugsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
}
